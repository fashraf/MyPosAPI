using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PosApi.Features.Reports.Engine;

/// <summary>A column of a report: a field of the data source, its heading, and how it adds up when rows are grouped.</summary>
public sealed record ReportColumn(string Field, string? Label = null, string? Agg = null);

/// <summary>
/// A filter: either one condition (field, op, value) or a group of conditions joined with AND / OR (logic + items).
/// Groups can hold groups, at most three levels deep.
/// </summary>
public sealed record ReportCondition(string? Field = null, string? Op = null, JsonElement? Value = null, string? Logic = null, List<ReportCondition>? Items = null);

public sealed record ReportSort(string Field, string? Dir = "asc");

/// <summary>
/// What a report shows. Only names of approved fields travel in it; the server turns it into its own queries and
/// in-memory steps. No SQL from users, ever.
/// </summary>
public sealed record ReportSpec(
    string Source,
    List<ReportColumn> Columns,
    ReportCondition? Filter = null,
    List<string>? GroupBy = null,
    List<ReportSort>? Sort = null,
    string? SubtotalBy = null,
    int? Limit = null);

/// <summary>Values a run is asked for: the period and the branch.</summary>
public sealed record ReportParams(DateTime? From = null, DateTime? To = null, long? BranchId = null, string? Period = null);

public enum FieldType { Text, Number, Money, Date, DateTime, Bool }

public sealed record FieldDef(string Key, string En, string Ar, FieldType Type, bool OrderTypeOnly = false)
{
    public string TypeName => Type switch
    {
        FieldType.Money => "money", FieldType.Number => "number", FieldType.Date => "date", FieldType.DateTime => "datetime", FieldType.Bool => "bool", _ => "text",
    };
    public bool Numeric => Type is FieldType.Number or FieldType.Money;
}

/// <summary>A report the caller can't run as asked: says which part and why, in both languages.</summary>
public sealed class ReportProblem(string code, string en, string ar) : Exception(en)
{
    public string Code { get; } = code;
    public string Ar { get; } = ar;
}

public static class SpecJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Write(ReportSpec spec) => JsonSerializer.Serialize(spec, Options);
    public static ReportSpec Read(string json) => JsonSerializer.Deserialize<ReportSpec>(json, Options)
        ?? throw new ReportProblem("bad_spec", "The report could not be read.", "تعذر قراءة التقرير.");

    public static string Text(JsonElement? v) => v is null ? "" : v.Value.ValueKind switch
    {
        JsonValueKind.String => v.Value.GetString() ?? "",
        JsonValueKind.Number => v.Value.GetRawText(),
        JsonValueKind.True => "true", JsonValueKind.False => "false",
        _ => "",
    };

    public static decimal? Number(JsonElement? v)
    {
        if (v is null) return null;
        if (v.Value.ValueKind == JsonValueKind.Number) return v.Value.GetDecimal();
        return decimal.TryParse(Text(v), NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;
    }
}
