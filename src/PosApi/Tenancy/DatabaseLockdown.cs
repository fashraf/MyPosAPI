using Dapper;

namespace PosApi.Tenancy;

/// <summary>
/// Every client database (and the control database) may be opened only by its own login and the platform's login:
/// "connect" is taken away from everyone else (PostgreSQL PUBLIC). With that, a client's own database login
/// (new clients get one) cannot open any other client's database. Runs once at start-up; safe to run again.
/// </summary>
public sealed class DatabaseLockdown(ControlStore control, ILogger<DatabaseLockdown> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (control.Provider.Name != "postgres") return;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            var login = control.ServerLogin().User;
            await using var c = await control.OpenAsync(stoppingToken);
            var controlDb = await c.ExecuteScalarAsync<string>("SELECT current_database()");
            var rows = (await c.QueryAsync<(string Db, string User)>("SELECT db_name, db_user FROM control.tenant WHERE db_name IS NOT NULL AND db_user IS NOT NULL")).ToList();
            var targets = rows.Append((controlDb!, login)).DistinctBy(r => r.Item1).ToList();
            var done = 0;
            foreach (var (db, user) in targets)
            {
                if (!Safe(db) || !Safe(user)) continue;
                try
                {
                    await c.ExecuteAsync($"REVOKE CONNECT, TEMPORARY ON DATABASE \"{db}\" FROM PUBLIC");
                    await c.ExecuteAsync($"GRANT CONNECT, TEMPORARY ON DATABASE \"{db}\" TO \"{user}\"");
                    if (user != login) await c.ExecuteAsync($"GRANT CONNECT, TEMPORARY ON DATABASE \"{db}\" TO \"{login}\"");
                    done++;
                }
                catch (Exception ex) { logger.LogWarning("Could not lock database {Db} to its own login: {Message}", db, ex.Message); }
            }
            logger.LogInformation("Database lockdown: {Done} of {Total} databases open only to their own login.", done, targets.Count);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { logger.LogWarning(ex, "Database lockdown did not run."); }
    }

    /// <summary>Names as the platform makes them (letters, digits, underscore, dash); anything else is left alone.</summary>
    private static bool Safe(string name) => name.Length is > 0 and < 64 && name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-');
}
