using System.Diagnostics;

namespace PosApi.Features.Backups;

/// <summary>
/// Finds pg_dump / pg_restore (Backup:PgBin, then PATH, then C:\Program Files\PostgreSQL\&lt;newest&gt;\bin) and runs
/// them with the password in the environment, never on the command line.
/// </summary>
public static class PgTools
{
    public sealed record Found(string? Dump, string? Restore, string? Version, string? Problem);

    public static Found Find(IConfiguration config)
    {
        var exe = OperatingSystem.IsWindows() ? ".exe" : "";
        var folders = new List<string>();
        if (config["Backup:PgBin"] is { Length: > 0 } configured) folders.Add(configured);
        folders.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
        if (OperatingSystem.IsWindows())
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PostgreSQL");
            if (Directory.Exists(root))
                folders.AddRange(Directory.GetDirectories(root).OrderByDescending(d => int.TryParse(Path.GetFileName(d), out var v) ? v : 0).Select(d => Path.Combine(d, "bin")));
        }
        else folders.AddRange(Directory.Exists("/usr/lib/postgresql")
            ? Directory.GetDirectories("/usr/lib/postgresql").OrderByDescending(d => int.TryParse(Path.GetFileName(d), out var v) ? v : 0).Select(d => Path.Combine(d, "bin"))
            : []);
        var dir = folders.FirstOrDefault(f => File.Exists(Path.Combine(f, "pg_dump" + exe)) && File.Exists(Path.Combine(f, "pg_restore" + exe)));
        if (dir is null) return new(null, null, null, "pg_dump and pg_restore were not found. Install the PostgreSQL client tools on the server, or set Backup:PgBin to their folder.");
        var dump = Path.Combine(dir, "pg_dump" + exe);
        string? version = null;
        try
        {
            using var p = Process.Start(new ProcessStartInfo(dump, "--version") { RedirectStandardOutput = true, UseShellExecute = false })!;
            version = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(5000);
        }
        catch { /* reported as unknown */ }
        return new(dump, Path.Combine(dir, "pg_restore" + exe), version, null);
    }

    public static Task DumpAsync(string pgDump, string connectionString, string outFile, CancellationToken ct)
    {
        var b = new Npgsql.NpgsqlConnectionStringBuilder(connectionString);
        return RunAsync(pgDump, b, ["--format=custom", "--compress=6", "--no-owner", "--no-privileges", "--file", outFile, "--dbname", b.Database!], TimeSpan.FromMinutes(30), ct);
    }

    public static Task RestoreAsync(string pgRestore, string connectionString, string file, CancellationToken ct)
    {
        var b = new Npgsql.NpgsqlConnectionStringBuilder(connectionString);
        return RunAsync(pgRestore, b, ["--no-owner", "--no-privileges", "--exit-on-error", "--dbname", b.Database!, file], TimeSpan.FromMinutes(30), ct);
    }

    private static async Task RunAsync(string exe, Npgsql.NpgsqlConnectionStringBuilder b, string[] args, TimeSpan limit, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add("--host"); psi.ArgumentList.Add(b.Host ?? "localhost");
        psi.ArgumentList.Add("--port"); psi.ArgumentList.Add(b.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("--username"); psi.ArgumentList.Add(b.Username ?? "postgres");
        psi.ArgumentList.Add("--no-password");
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["PGPASSWORD"] = b.Password ?? "";
        psi.Environment["PGCONNECT_TIMEOUT"] = "15";
        using var p = Process.Start(psi) ?? throw new BackupException($"Could not start {Path.GetFileName(exe)}.");
        var err = p.StandardError.ReadToEndAsync(ct);
        var outp = p.StandardOutput.ReadToEndAsync(ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(limit);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { /* gone */ }
            throw new BackupException($"{Path.GetFileName(exe)} took longer than {limit.TotalMinutes:0} minutes on {b.Database}.");
        }
        await outp;
        if (p.ExitCode != 0)
        {
            var text = (await err).Trim();
            throw new BackupException($"{Path.GetFileNameWithoutExtension(exe)} failed on {b.Database}: {(text.Length > 600 ? text[..600] : text)}");
        }
    }
}
