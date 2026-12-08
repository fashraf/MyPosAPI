using System.Diagnostics;
using PosApi.Auth;
using PosApi.Data;
using SqlKata.Execution;

namespace PosApi.Tenancy;

/// <summary>
/// Speed after start-up and after a quiet spell. Measured locally: the first sign-in after a start took ~1.2 s and the
/// dashboard's first calls 2–10× their warm time (code compiled on first use, database connections opened on first
/// use); after 5 quiet minutes the connection pools close their idle connections and the next page pays again.
/// 1. At start: open the control database and every client's database once, read a client's figures (the same query
///    paths the dashboard uses) and hash a password once, so the first real person does not pay for it.
/// 2. Every 4 minutes: touch each open client's database so its pooled connection never idles out.
/// </summary>
public sealed class WarmKeeper(IServiceProvider services, ILogger<WarmKeeper> logger) : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(4);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken); } catch (OperationCanceledException) { return; }
        var watch = Stopwatch.StartNew();
        await SelfRequestAsync(stoppingToken);
        await PassAsync(first: true, stoppingToken);
        logger.LogInformation("Warm-up done in {Ms} ms.", watch.ElapsedMilliseconds);
        using var timer = new PeriodicTimer(Every);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken)) await PassAsync(first: false, stoppingToken);
        }
        catch (OperationCanceledException) { /* stopping */ }
    }

    /// <summary>
    /// The very first request through the web pipeline costs ~0.7 s (measured); send it ourselves to /health on the
    /// address the server listens on (under IIS: the API site's own 127.0.0.1 binding).
    /// </summary>
    private async Task SelfRequestAsync(CancellationToken ct)
    {
        try
        {
            var server = services.GetService<Microsoft.AspNetCore.Hosting.Server.IServer>();
            var addresses = server?.Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()?.Addresses;
            var address = addresses?.FirstOrDefault(a => a.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) ?? addresses?.FirstOrDefault();
            if (address is null) return;
            var url = address.Replace("://+", "://127.0.0.1").Replace("://*", "://127.0.0.1").Replace("://[::]", "://127.0.0.1").Replace("://0.0.0.0", "://127.0.0.1").TrimEnd('/');
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true } })
            { Timeout = TimeSpan.FromSeconds(20) };
            using var res = await http.GetAsync(url + "/health", ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogDebug(ex, "Warm-up request failed."); }
    }

    private async Task PassAsync(bool first, CancellationToken ct)
    {
        try
        {
            using var scope = services.CreateScope();
            var control = scope.ServiceProvider.GetService<ControlStore>();
            var db = scope.ServiceProvider.GetRequiredService<IDb>();
            if (first) _ = scope.ServiceProvider.GetService<IPasswordHasher>()?.Hash("warm-up only");
            if (control is null || !control.Options.IsMulti || control.Configuration.GetConnectionString("Control") is null)
            {
                /* One database (no client list): keep that one warm. */
                try { await using var c = await db.OpenAsync(ct); await Dapper.SqlMapper.ExecuteScalarAsync<int>(c, "SELECT 1"); } catch (Exception) { /* not configured */ }
                return;
            }
            List<TenantInfo> tenants;
            await using (var c = await control.OpenAsync(ct))
                tenants = (await control.Query(c).Query("control.tenant").WhereIn("status", new[] { "active", "trial" }).GetAsync(cancellationToken: ct))
                    .Cast<IDictionary<string, object?>>().Select(control.ToTenant).ToList();
            await Parallel.ForEachAsync(tenants, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (t, token) =>
            {
                TenantContext.Current = t;
                try
                {
                    await using var c = await db.OpenAsync(token);
                    await Dapper.SqlMapper.ExecuteScalarAsync<int>(c, "SELECT 1");
                }
                catch (Exception) { /* an unreachable client is reported by Ayn, not here */ }
                finally { TenantContext.Current = null; }
            });
            /* The dashboard's own query paths (SqlKata, Dapper, JSON), once, for every client. */
            if (first) await scope.ServiceProvider.GetRequiredService<ClientMetrics>().ForAllAsync(tenants, fresh: true, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { logger.LogDebug(ex, "Warm-up pass failed."); }
    }
}
