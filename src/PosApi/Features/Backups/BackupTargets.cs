using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace PosApi.Features.Backups;

/// <summary>Where a backup copy goes: one place, as set in Ayn → Backups → Destinations.</summary>
public interface IBackupTarget
{
    string Describe { get; }
    Task PutAsync(string name, string localFile, string sha256Hex, CancellationToken ct);
    Task<byte[]> GetAsync(string name, CancellationToken ct);
    Task DownloadAsync(string name, string localFile, CancellationToken ct);
    Task DeleteAsync(string name, CancellationToken ct);
    /// <summary>Objects under the target's prefix: name relative to the prefix, last modified (UTC), size.</summary>
    Task<List<(string Name, DateTime Modified, long Bytes)>> ListAsync(string under, CancellationToken ct);
}

/// <summary>
/// Any S3-compatible store: Google Cloud Storage (HMAC keys, endpoint https://storage.googleapis.com, region "auto"),
/// AWS S3, stc cloud OBS, Cloudflare R2, Wasabi. Path-style addresses and AWS Signature V4, signed here so no extra
/// headers are sent that some stores refuse. One request per file (up to 5 GB).
/// </summary>
public sealed class S3Target(HttpClient http, string endpoint, string region, string bucket, string prefix, string accessKey, string secret) : IBackupTarget
{
    private readonly Uri _base = new(endpoint.TrimEnd('/') + "/");
    public string Describe => $"{_base.Host}/{bucket}/{prefix}".TrimEnd('/');

    private string Key(string name) => string.IsNullOrEmpty(prefix) ? name : prefix.Trim('/') + "/" + name;

    public async Task PutAsync(string name, string localFile, string sha256Hex, CancellationToken ct)
    {
        await using var file = File.OpenRead(localFile);
        using var content = new StreamContent(file);
        content.Headers.ContentLength = file.Length;
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        using var res = await SendAsync(HttpMethod.Put, Key(name), "", content, sha256Hex, ct);
        await Ensure(res, "upload", name, ct);
    }

    public async Task<byte[]> GetAsync(string name, CancellationToken ct)
    {
        using var res = await SendAsync(HttpMethod.Get, Key(name), "", null, EmptyHash, ct);
        await Ensure(res, "read", name, ct);
        return await res.Content.ReadAsByteArrayAsync(ct);
    }

    public async Task DownloadAsync(string name, string localFile, CancellationToken ct)
    {
        using var res = await SendAsync(HttpMethod.Get, Key(name), "", null, EmptyHash, ct, HttpCompletionOption.ResponseHeadersRead);
        await Ensure(res, "read", name, ct);
        await using var to = File.Create(localFile);
        await res.Content.CopyToAsync(to, ct);
    }

    public async Task DeleteAsync(string name, CancellationToken ct)
    {
        using var res = await SendAsync(HttpMethod.Delete, Key(name), "", null, EmptyHash, ct);
        if (res.StatusCode != HttpStatusCode.NotFound) await Ensure(res, "delete", name, ct);
    }

    public async Task<List<(string Name, DateTime Modified, long Bytes)>> ListAsync(string under, CancellationToken ct)
    {
        var list = new List<(string, DateTime, long)>();
        var root = string.IsNullOrEmpty(prefix) ? "" : prefix.Trim('/') + "/";
        string? token = null;
        do
        {
            var q = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["list-type"] = "2", ["prefix"] = root + under };
            if (token is not null) q["continuation-token"] = token;
            var query = string.Join("&", q.Select(kv => $"{Enc(kv.Key)}={Enc(kv.Value)}"));
            using var res = await SendAsync(HttpMethod.Get, "", query, null, EmptyHash, ct);
            await Ensure(res, "list", root + under, ct);
            var xml = XDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            XNamespace ns = xml.Root!.Name.Namespace;
            foreach (var c in xml.Root.Elements(ns + "Contents"))
            {
                var key = c.Element(ns + "Key")!.Value;
                list.Add((key[root.Length..], DateTime.Parse(c.Element(ns + "LastModified")!.Value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal),
                    long.Parse(c.Element(ns + "Size")?.Value ?? "0", CultureInfo.InvariantCulture)));
            }
            token = xml.Root.Element(ns + "IsTruncated")?.Value == "true" ? xml.Root.Element(ns + "NextContinuationToken")?.Value : null;
        }
        while (token is not null);
        return list;
    }

    public const string EmptyHash = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string key, string query, HttpContent? content, string payloadHash, CancellationToken ct,
        HttpCompletionOption option = HttpCompletionOption.ResponseContentRead)
    {
        var path = "/" + Enc(bucket) + (key.Length == 0 ? "/" : "/" + string.Join("/", key.Split('/').Select(Enc)));
        var basePath = _base.AbsolutePath.TrimEnd('/');
        var tail = query.Length > 0 ? "?" + query : "";
        var uri = new Uri($"{_base.Scheme}://{_base.Authority}{basePath}{path}{tail}");
        using var req = new HttpRequestMessage(method, uri) { Content = content };
        var now = DateTime.UtcNow;
        var headers = Sign(method.Method, _base.IsDefaultPort ? _base.Host : _base.Authority, basePath + path, query, payloadHash, now, region, accessKey, secret);
        foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
        return await http.SendAsync(req, option, ct);
    }

    /// <summary>AWS Signature V4 headers (host, x-amz-date, x-amz-content-sha256, Authorization). Public for the test.</summary>
    public static List<(string, string)> Sign(string method, string host, string canonicalPath, string canonicalQuery, string payloadHash, DateTime utc,
        string region, string accessKey, string secret, IEnumerable<(string Name, string Value)>? extra = null)
    {
        var amzDate = utc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var day = utc.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var signed = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["host"] = host, ["x-amz-content-sha256"] = payloadHash, ["x-amz-date"] = amzDate,
        };
        foreach (var (n, v) in extra ?? []) signed[n.ToLowerInvariant()] = v.Trim();
        var signedNames = string.Join(";", signed.Keys);
        var headerLines = string.Concat(signed.Select(kv => kv.Key + ":" + kv.Value + "\n"));
        var canonical = $"{method}\n{canonicalPath}\n{canonicalQuery}\n{headerLines}\n{signedNames}\n{payloadHash}";
        var scope = $"{day}/{region}/s3/aws4_request";
        var toSign = $"AWS4-HMAC-SHA256\n{amzDate}\n{scope}\n{Hex(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))}";
        var key = Hmac(Encoding.UTF8.GetBytes("AWS4" + secret), day);
        key = Hmac(key, region); key = Hmac(key, "s3"); key = Hmac(key, "aws4_request");
        var signature = Hex(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(toSign)));
        var result = signed.Where(kv => kv.Key != "host").Select(kv => (kv.Key, kv.Value)).ToList();
        result.Add(("Authorization", $"AWS4-HMAC-SHA256 Credential={accessKey}/{scope}, SignedHeaders={signedNames}, Signature={signature}"));
        return result;
    }

    private static byte[] Hmac(byte[] key, string data) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(data));
    private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    /// <summary>RFC 3986 encoding as S3 expects it (unreserved characters kept, everything else %XX).</summary>
    public static string Enc(string s)
    {
        var sb = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(s))
        {
            var c = (char)b;
            if (c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_' or '.' or '~') sb.Append(c);
            else sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    private static async Task Ensure(HttpResponseMessage res, string what, string name, CancellationToken ct)
    {
        if (res.IsSuccessStatusCode) return;
        var body = await res.Content.ReadAsStringAsync(ct);
        string? code = null, message = null;
        try { var x = XDocument.Parse(body); code = x.Root?.Element("Code")?.Value; message = x.Root?.Element("Message")?.Value; } catch { /* not XML */ }
        var hint = code switch
        {
            "SignatureDoesNotMatch" => " Check the secret key (and, for AWS, the region).",
            "InvalidAccessKeyId" or "AccessDenied" => " Check the access key and that it may write to this bucket.",
            "NoSuchBucket" => " Check the bucket name.",
            _ => "",
        };
        throw new BackupException($"Could not {what} {name}: {(int)res.StatusCode} {code ?? res.ReasonPhrase} {message}".Trim() + hint);
    }
}

/// <summary>A folder on this server or a mounted network drive (e.g. \\nas\backups or a second disk).</summary>
public sealed class FolderTarget(string folder) : IBackupTarget
{
    public string Describe => folder;
    private string PathOf(string name) => Path.Combine(folder, name.Replace('/', Path.DirectorySeparatorChar));

    public async Task PutAsync(string name, string localFile, string sha256Hex, CancellationToken ct)
    {
        var to = PathOf(name);
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        var part = to + ".part";
        await using (var src = File.OpenRead(localFile))
        await using (var dst = File.Create(part))
            await src.CopyToAsync(dst, ct);
        File.Move(part, to, overwrite: true);
    }

    public Task<byte[]> GetAsync(string name, CancellationToken ct) => File.ReadAllBytesAsync(PathOf(name), ct);

    public async Task DownloadAsync(string name, string localFile, CancellationToken ct)
    {
        await using var src = File.OpenRead(PathOf(name));
        await using var dst = File.Create(localFile);
        await src.CopyToAsync(dst, ct);
    }

    public Task DeleteAsync(string name, CancellationToken ct)
    {
        var p = PathOf(name);
        if (File.Exists(p)) File.Delete(p);
        return Task.CompletedTask;
    }

    public Task<List<(string Name, DateTime Modified, long Bytes)>> ListAsync(string under, CancellationToken ct)
    {
        var list = new List<(string, DateTime, long)>();
        if (!Directory.Exists(folder)) return Task.FromResult(list);
        foreach (var f in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(folder, f).Replace(Path.DirectorySeparatorChar, '/');
            if (rel.EndsWith(".part", StringComparison.Ordinal) || !rel.StartsWith(under, StringComparison.Ordinal)) continue;
            var info = new FileInfo(f);
            list.Add((rel, info.LastWriteTimeUtc, info.Length));
        }
        return Task.FromResult(list);
    }
}

public sealed class BackupException(string message) : Exception(message);
