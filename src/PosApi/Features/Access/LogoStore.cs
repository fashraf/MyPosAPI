using System.Data.Common;
using System.Text.RegularExpressions;
using PosApi.Data;
using SqlKata.Execution;

namespace PosApi.Features.Access;

/// <summary>Reads and writes core.business_logo (falls back to the older core.company.logo_url).</summary>
public static class LogoStore
{
    public static async Task<(string Type, byte[] Bytes)?> ReadAsync(IDb db, DbConnection conn, CancellationToken ct)
    {
        var q = db.Query(conn);
        try
        {
            var r = (await q.Query("core.business_logo").Where("logo_id", 1).Select("content_type", "data_base64").GetAsync(cancellationToken: ct))
                .Cast<IDictionary<string, object?>>().FirstOrDefault();
            if (r is not null) return ((string)r["content_type"]!, Convert.FromBase64String((string)r["data_base64"]!));
        }
        catch { /* table not there yet */ }
        try
        {
            var url = (await q.Query("core.company").Select("logo_url").OrderBy("company_id").Limit(1).GetAsync(cancellationToken: ct))
                .Cast<IDictionary<string, object?>>().FirstOrDefault()?["logo_url"] as string;
            var m = Regex.Match(url ?? "", @"^data:(image/(png|jpeg|webp));base64,(.+)$");
            if (m.Success) return (m.Groups[1].Value, Convert.FromBase64String(m.Groups[3].Value));
        }
        catch { }
        return null;
    }

    public static async Task SaveAsync(IDb db, DbConnection conn, string? dataUrl, string? who, CancellationToken ct)
    {
        var q = db.Query(conn);
        await q.Query("core.business_logo").Where("logo_id", 1).DeleteAsync(cancellationToken: ct);
        if (string.IsNullOrEmpty(dataUrl)) return;
        var m = Regex.Match(dataUrl, @"^data:(image/(png|jpeg|webp));base64,([A-Za-z0-9+/=]+)$");
        await q.Query("core.business_logo").InsertAsync(new Dictionary<string, object?>
        {
            ["logo_id"] = 1, ["content_type"] = m.Groups[1].Value, ["data_base64"] = m.Groups[3].Value,
            ["updated_at_utc"] = DateTime.UtcNow, ["updated_by"] = who,
        }, cancellationToken: ct);
    }
}
