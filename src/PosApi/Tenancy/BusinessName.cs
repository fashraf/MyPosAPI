using System.Data.Common;
using System.Text.Json;
using PosApi.Data;
using SqlKata.Execution;

namespace PosApi.Tenancy;

/// <summary>
/// The restaurant's own name, as the client typed it on Company profile. In hybrid mode that profile lives in the
/// server store (core.tenant_store, slice "company"); otherwise in core.company. Ayn shows this name, never the
/// internal tenant label (e.g. "Main (this server)").
/// </summary>
public static class BusinessName
{
    public static async Task<(string? En, string? Ar)> ReadAsync(IDb db, DbConnection conn, CancellationToken ct)
    {
        var q = db.Query(conn);
        try
        {
            var json = (await q.Query("core.tenant_store").Where("slice_name", "company").Select("data_json").GetAsync(cancellationToken: ct))
                .Cast<IDictionary<string, object?>>().FirstOrDefault()?["data_json"] as string;
            if (!string.IsNullOrEmpty(json))
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("profile", out var p))
                {
                    string? S(string k) => p.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String && v.GetString()!.Trim().Length > 0 ? v.GetString()!.Trim() : null;
                    if (S("nameEn") is not null || S("nameAr") is not null) return (S("nameEn") ?? S("nameAr"), S("nameAr") ?? S("nameEn"));
                }
            }
        }
        catch { /* no store table, or a malformed slice: fall back */ }
        try
        {
            var row = (await q.Query("core.company").Select("name_en", "name_ar").OrderBy("company_id").Limit(1).GetAsync(cancellationToken: ct))
                .Cast<IDictionary<string, object?>>().FirstOrDefault();
            string? T(string k) => row?[k] is string s && s.Trim().Length > 0 ? s.Trim() : null;
            if (T("name_en") is not null || T("name_ar") is not null) return (T("name_en") ?? T("name_ar"), T("name_ar") ?? T("name_en"));
        }
        catch { }
        return (null, null);
    }
}
