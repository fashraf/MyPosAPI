using Microsoft.Extensions.Options;
using PosApi.Data;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.Zatca;

/// <summary>
/// Every 30 seconds, for every client: sends signed documents that are due (new ones, and retries after ZATCA or the
/// connection failed), in each branch's ICV order. Once a day it trims the ZATCA log to the last 180 days.
/// </summary>
public sealed class ZatcaWorker(IServiceProvider services, IOptions<TenancyOptions> options, ILogger<ZatcaWorker> logger) : BackgroundService
{
    private DateTime _lastTrim = DateTime.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RoundAsync(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning(ex, "ZATCA worker round failed"); }
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
        }
    }

    private async Task RoundAsync(CancellationToken ct)
    {
        var zatca = services.GetRequiredService<ZatcaService>();
        var trim = DateTime.UtcNow - _lastTrim > TimeSpan.FromHours(24);
        if (!options.Value.IsMulti)
        {
            await OneAsync(zatca, null, trim, ct);
        }
        else
        {
            var control = services.GetRequiredService<ControlStore>();
            foreach (var tenant in (await control.AllAsync(ct)).Where(t => t.Status is not ("deleted" or "provisioning")))
            {
                if (ct.IsCancellationRequested) break;
                TenantContext.Current = tenant;
                try { await OneAsync(zatca, tenant.Slug, trim, ct); }
                finally { TenantContext.Current = null; }
            }
        }
        if (trim) _lastTrim = DateTime.UtcNow;
    }

    private async Task OneAsync(ZatcaService zatca, string? slug, bool trim, CancellationToken ct)
    {
        try
        {
            var sent = await zatca.SendDueAsync(ct);
            if (sent > 0) logger.LogInformation("ZATCA: sent {Count} document(s) for {Client}", sent, slug ?? "this business");
            if (trim)
            {
                var db = services.GetRequiredService<IDb>();
                await using var conn = await db.OpenAsync(ct);
                await db.Query(conn).Query("core.zatca_log").Where("at_utc", "<", DateTime.UtcNow.AddDays(-180)).DeleteAsync(cancellationToken: ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            /* A client whose database is not reachable or not migrated yet must not stop the others. */
            logger.LogDebug(ex, "ZATCA round skipped for {Client}", slug ?? "this business");
        }
    }
}
