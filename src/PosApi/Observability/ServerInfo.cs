using System.Runtime.InteropServices;
using Npgsql;

namespace PosApi.Observability;

/// <summary>
/// "This server" for Ayn: who hosts it (provider, instance, region), the machine (CPU, memory, disk, OS) and the
/// software (API, .NET, PostgreSQL). Cloud details come from the provider's metadata address when it answers
/// (Alibaba Cloud / SCCC: 100.100.100.200; AWS-style: 169.254.169.254) and can be named in configuration
/// (Server__Provider, Server__Name, Server__Location). Read once, then kept for 10 minutes. Never holds secrets.
/// </summary>
public sealed class ServerInfo(IConfiguration config, IHttpClientFactory http, ILogger<ServerInfo> logger)
{
    private object? _cached;
    private DateTime _at;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<object> ReadAsync(CancellationToken ct)
    {
        if (_cached != null && DateTime.UtcNow - _at < TimeSpan.FromMinutes(10)) return _cached;
        await _gate.WaitAsync(ct);
        try
        {
            if (_cached != null && DateTime.UtcNow - _at < TimeSpan.FromMinutes(10)) return _cached;
            _cached = await BuildAsync(ct);
            _at = DateTime.UtcNow;
            return _cached;
        }
        finally { _gate.Release(); }
    }

    private async Task<object> BuildAsync(CancellationToken ct)
    {
        var cloud = await CloudAsync(ct);
        var os = HostOs();
        var (memTotal, swapTotal) = Memory();
        var disk = Disk();
        var cores = Environment.ProcessorCount;
        var cpuModel = Read("/proc/cpuinfo")?.Split('\n').FirstOrDefault(l => l.StartsWith("model name"))?.Split(':', 2)[1].Trim();
        var uptime = Read("/proc/uptime") is { } u && double.TryParse(u.Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture, out var s) ? s : (double?)null;
        var kernel = Read("/proc/sys/kernel/osrelease")?.Trim();
        return new
        {
            at = DateTime.UtcNow,
            name = config["Server:Name"] ?? cloud.Hostname ?? Environment.MachineName,
            environment = config["Server:Environment"] ?? config["ASPNETCORE_ENVIRONMENT"] ?? "",
            provider = new
            {
                name = config["Server:Provider"] ?? cloud.Provider,
                location = config["Server:Location"] ?? cloud.Region,
                region = cloud.Region,
                zone = cloud.Zone,
                instanceId = cloud.InstanceId,
                instanceType = cloud.InstanceType,
                imageId = cloud.ImageId,
                fromMetadata = cloud.Provider != null,
            },
            machine = new
            {
                cpuCores = cores,
                cpuModel,
                memoryTotalBytes = memTotal,
                swapTotalBytes = swapTotal,
                diskTotalBytes = disk.total,
                diskFreeBytes = disk.free,
                os,
                kernel,
                architecture = RuntimeInformation.OSArchitecture.ToString(),
                uptimeSeconds = uptime,
                inContainer = File.Exists("/.dockerenv"),
            },
            software = new
            {
                api = config["APP_VERSION"] is { Length: > 0 } v ? v : typeof(ServerInfo).Assembly.GetName().Version?.ToString(),
                dotnet = RuntimeInformation.FrameworkDescription,
                database = await DatabaseAsync(ct),
            },
            addresses = new
            {
                pos = config["App:PublicUrl"],
                ayn = config["Tenancy:AdminHost"] is { Length: > 0 } a ? $"https://{a}" : null,
                rootDomain = config["Tenancy:RootDomain"],
            },
        };
    }

    private sealed record Cloud(string? Provider, string? Region, string? Zone, string? InstanceId, string? InstanceType, string? ImageId, string? Hostname);

    private async Task<Cloud> CloudAsync(CancellationToken ct)
    {
        var client = http.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(1.5);
        async Task<string?> Get(string url)
        {
            try
            {
                using var r = await client.GetAsync(url, ct);
                return r.IsSuccessStatusCode ? (await r.Content.ReadAsStringAsync(ct)).Trim() : null;
            }
            catch { return null; }
        }
        // Alibaba Cloud ECS (SCCC runs on it).
        const string ali = "http://100.100.100.200/latest/meta-data/";
        var id = await Get(ali + "instance-id");
        if (!string.IsNullOrEmpty(id))
        {
            var region = await Get(ali + "region-id");
            return new Cloud(region?.StartsWith("me-central") == true || region?.Contains("sa") == true ? "SCCC (Alibaba Cloud)" : "Alibaba Cloud",
                region, await Get(ali + "zone-id"), id, await Get(ali + "instance/instance-type"), await Get(ali + "image-id"), await Get(ali + "hostname"));
        }
        // AWS-style metadata (also many other clouds).
        const string aws = "http://169.254.169.254/latest/meta-data/";
        id = await Get(aws + "instance-id");
        if (!string.IsNullOrEmpty(id))
            return new Cloud("Cloud (EC2-style)", await Get(aws + "placement/region"), await Get(aws + "placement/availability-zone"), id,
                await Get(aws + "instance-type"), await Get(aws + "ami-id"), await Get(aws + "hostname"));
        logger.LogDebug("No cloud metadata address answered");
        return new Cloud(null, null, null, null, null, null, null);
    }

    private async Task<string?> DatabaseAsync(CancellationToken ct)
    {
        var cs = config.GetConnectionString("Control");
        if (string.IsNullOrEmpty(cs)) return null;
        try
        {
            await using var conn = new NpgsqlConnection(cs);
            await conn.OpenAsync(ct);
            await using var cmd = new NpgsqlCommand("SHOW server_version", conn);
            return "PostgreSQL " + (await cmd.ExecuteScalarAsync(ct))?.ToString()?.Split(' ')[0];
        }
        catch { return null; }
    }

    private static string? HostOs()
    {
        // The host's /etc/os-release is mounted at /host/os-release by the deploy kit; inside a container /etc/os-release is the image's.
        foreach (var path in new[] { "/host/os-release", "/etc/os-release" })
        {
            var text = Read(path);
            var line = text?.Split('\n').FirstOrDefault(l => l.StartsWith("PRETTY_NAME="));
            if (line != null) return line[13..].Trim('"') + (path == "/etc/os-release" && File.Exists("/.dockerenv") ? " (container)" : "");
        }
        return RuntimeInformation.OSDescription;
    }

    private static (long? mem, long? swap) Memory()
    {
        var text = Read("/proc/meminfo");
        if (text == null) return (null, null);
        long? Kb(string key) => text.Split('\n').FirstOrDefault(l => l.StartsWith(key + ":")) is { } l
            && long.TryParse(l.Split(':')[1].Trim().Split(' ')[0], out var v) ? v * 1024 : null;
        return (Kb("MemTotal"), Kb("SwapTotal"));
    }

    private static (long? total, long? free) Disk()
    {
        try
        {
            var d = new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(AppContext.BaseDirectory)! : "/");
            return (d.TotalSize, d.AvailableFreeSpace);
        }
        catch { return (null, null); }
    }

    private static string? Read(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; } catch { return null; }
    }
}
