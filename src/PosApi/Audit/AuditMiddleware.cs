using System.Diagnostics;
using PosApi.Auth;

namespace PosApi.Audit;

/// <summary>
/// Times every request and audits the ones that change something.
///
/// Sits high in the pipeline so the measurement includes authentication,
/// authorization and model binding — the caller waits for all of it, so all of
/// it belongs in the number. Measuring only the handler produces a figure that
/// looks healthy while the user waits.
/// </summary>
public sealed class AuditMiddleware
{
    private readonly RequestDelegate _next;
    private readonly IAuditWriter _audit;

    /* Reads are not audited by default. Auditing every GET buries the writes
       that matter under thousands of list refreshes; these are the reads worth
       recording because they expose money or personal data. */
    private static readonly string[] AuditedReads =
    [
        "/api/finance/ledger",
        "/api/finance/payroll",
        "/api/customers/receivables",
        "/api/users",
        "/api/audit"
    ];

    public AuditMiddleware(RequestDelegate next, IAuditWriter audit)
    {
        _next = next;
        _audit = audit;
    }

    public async Task InvokeAsync(HttpContext context, ICurrentUser current)
    {
        var path = context.Request.Path.Value ?? string.Empty;

        // Static assets and the health checks would swamp the table.
        /* The order light polls every few seconds; logging each poll would bury the real activity. */
        if (!path.StartsWith("/api", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(PosApi.Features.OrderLight.OrderLightEndpoints.Path, StringComparison.OrdinalIgnoreCase)
            /* Front ends reporting errors and screens are not something the client did. */
            || path.StartsWith("/api/telemetry", StringComparison.OrdinalIgnoreCase))
        {
            await _next(context);
            return;
        }

        var correlationId = Guid.NewGuid().ToString("N")[..16];
        context.Items["CorrelationId"] = correlationId;
        context.Response.Headers["X-Correlation-Id"] = correlationId;

        /* The page the user came from, for the navigation trail. Sent by the
           client; the Referer header is unreliable and often stripped. */
        var currentPage = context.Request.Headers["X-Current-Page"].ToString();
        var previousPage = context.Request.Headers["X-Previous-Page"].ToString();

        /* Sign-in requests come before anyone is signed in: take the name typed into the form, so the attempt says who. */
        string? typedName = null;
        if (path.StartsWith("/api/auth/", StringComparison.OrdinalIgnoreCase) && HttpMethods.IsPost(context.Request.Method)
            && (context.Request.ContentLength ?? 0) is > 0 and < 8192)
        {
            context.Request.EnableBuffering();
            try
            {
                using var doc = await System.Text.Json.JsonDocument.ParseAsync(context.Request.Body);
                foreach (var key in new[] { "identifier", "username", "email", "mobile" })
                    if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                        && doc.RootElement.TryGetProperty(key, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String && v.GetString() is { Length: > 0 } name)
                    { typedName = name.Length > 120 ? name[..120] : name; break; }
            }
            catch (System.Text.Json.JsonException) { /* not JSON: nothing to read */ }
            finally { context.Request.Body.Position = 0; }
            if (typedName is not null) context.Items["TypedName"] = typedName;
        }

        var stopwatch = Stopwatch.StartNew();
        string? error = null;
        var queries = new PosApi.Data.Profiling.RequestQueryLog();
        PosApi.Data.Profiling.RequestQueryLog.Current = queries;

        try
        {
            await _next(context);
        }
        catch (Exception ex)
        {
            /* Record the failure, then let it propagate. Swallowing it here
               would turn a 500 into a silent success. */
            error = ex.Message;
            Audit(context, current, path, correlationId, currentPage, previousPage, ex.Message, 500, queries);
            throw;
        }
        finally
        {
            stopwatch.Stop();

            _audit.RecordTiming(new RequestTiming
            {
                CorrelationId = correlationId,
                UserId = NullIfEmpty(current.UserId),
                Username = NullIfEmpty(current.Username) ?? typedName,
                ApiPath = path,
                HttpMethod = context.Request.Method,
                CurrentPage = NullIfEmpty(currentPage),
                PreviousPage = NullIfEmpty(previousPage),
                TotalMs = (int)stopwatch.ElapsedMilliseconds,
                DatabaseMs = (int)Math.Round(queries.TotalMs),
                QueryCount = queries.Entries.Count,
                Queries = queries.Entries,
                StatusCode = context.Response.StatusCode,
                Succeeded = context.Response.StatusCode < 400 && error is null,
                ErrorMessage = error
            });
        }

        if (error is null)
        {
            Audit(context, current, path, correlationId, currentPage, previousPage,
                  null, context.Response.StatusCode, queries);
        }
    }

    private void Audit(
        HttpContext context, ICurrentUser current, string path, string correlationId,
        string currentPage, string previousPage, string? error, int status, PosApi.Data.Profiling.RequestQueryLog? queries = null)
    {
        var method = context.Request.Method;
        var isWrite = method is "POST" or "PUT" or "PATCH" or "DELETE";
        var isAuditedRead = AuditedReads.Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase));

        if (!isWrite && !isAuditedRead) return;

        _audit.Record(new AuditEntry
        {
            UserId = NullIfEmpty(current.UserId),
            Username = NullIfEmpty(current.Username) ?? context.Items["TypedName"] as string,
            RoleId = NullIfEmpty(current.RoleId),
            Action = ActionFor(path, method, status),
            Module = ModuleFor(path),
            EntityType = EntityTypeFor(path),
            EntityId = context.Items["AuditEntityId"] as string ?? RouteId(context),
            ApiPath = path,
            HttpMethod = method,
            CurrentPage = NullIfEmpty(currentPage),
            PreviousPage = NullIfEmpty(previousPage),
            NewValue = context.Items["AuditNewValue"] as string,
            OldValue = context.Items["AuditOldValue"] as string,
            Result = status switch
            {
                403 => "denied",
                >= 400 => "failure",
                _ => "success"
            },
            StatusCode = status,
            ErrorMessage = error,
            IpAddress = context.Connection.RemoteIpAddress?.ToString(),
            UserAgent = Truncate(context.Request.Headers.UserAgent.ToString(), 400),
            CorrelationId = correlationId,
            Changes = ChangeRecorder.Existing(context)?.Changes is { Count: > 0 } recorded ? recorded : WritesOf(queries)
        });
    }

    /// <summary>The record a call was about, from its route ({id}, {itemId}, {saleId}…), when the endpoint did not say.</summary>
    private static string? RouteId(HttpContext context)
    {
        foreach (var (key, value) in context.Request.RouteValues)
            if (key.EndsWith("id", StringComparison.OrdinalIgnoreCase) && value is not null && value.ToString() is { Length: > 0 and <= 64 } v) return v;
        return null;
    }

    private static readonly System.Text.RegularExpressions.Regex WriteSql = new(
        @"^\s*(?:WITH\b.*?\)\s*)?(INSERT\s+INTO|UPDATE|DELETE\s+FROM|MERGE\s+INTO)\s+""?([A-Za-z_][\w]*)""?\s*\.\s*""?([A-Za-z_][\w]*)""?",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// NQA-16: what a call wrote, from the statements it actually ran, when the endpoint recorded nothing itself, so a
    /// create is never described as "only read data". One line per table and operation, with the rows affected; values
    /// are not copied (they may be personal or secret).
    /// </summary>
    private static IReadOnlyList<AuditChange> WritesOf(PosApi.Data.Profiling.RequestQueryLog? queries)
    {
        if (queries is null) return [];
        return queries.Entries
            .Select(q => (Q: q, M: WriteSql.Match(q.CommandText)))
            .Where(x => x.M.Success && !x.M.Groups[2].Value.Equals("audit", StringComparison.OrdinalIgnoreCase))
            .GroupBy(x => (Op: x.M.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0].ToUpperInvariant(), Schema: x.M.Groups[2].Value, Table: x.M.Groups[3].Value))
            .Select(g => new AuditChange
            {
                SchemaName = g.Key.Schema, TableName = g.Key.Table, Operation = g.Key.Op,
                RowsAffected = g.Sum(x => Math.Max(0, x.Q.RowsAffected)),
            }).ToList();
    }

    private static string ActionFor(string path, string method, int status)
    {
        if (path.Contains("/auth/verify") || path.Contains("/auth/login") || path.Contains("/auth/passkey"))
            return status < 400 ? AuditAction.Login : AuditAction.LoginFailed;

        if (path.Contains("/auth/logout")) return AuditAction.Logout;
        if (path.Contains("/void")) return AuditAction.Void;
        if (path.Contains("/reverse")) return AuditAction.Reverse;
        if (path.Contains("/collect") || path.Contains("/pay")) return AuditAction.Payment;
        if (path.Contains("/status")) return AuditAction.StatusChange;
        if (path.Contains("/api/sales") && method == "POST") return AuditAction.Payment;

        return method switch
        {
            "POST" => AuditAction.Create,
            "PUT" or "PATCH" => AuditAction.Update,
            "DELETE" => AuditAction.Delete,
            _ => AuditAction.View
        };
    }

    private static string ModuleFor(string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? parts[1] : "unknown";
    }

    private static string? EntityTypeFor(string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? parts[1].TrimEnd('s') : null;
    }

    private static string? NullIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;

    private static string? Truncate(string? value, int max) =>
        string.IsNullOrWhiteSpace(value) ? null
        : value.Length <= max ? value : value[..max];
}

public static class AuditMiddlewareExtensions
{
    public static IApplicationBuilder UseAuditTrail(this IApplicationBuilder app)
        => app.UseMiddleware<AuditMiddleware>();
}
