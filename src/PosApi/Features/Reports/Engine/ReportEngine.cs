using System.Globalization;

namespace PosApi.Features.Reports.Engine;

/// <summary>One line of a result: data, a subtotal under a group, or the grand total.</summary>
public sealed record ResultRow(string Kind, object?[] Cells, string? Group = null);

public sealed record ResultColumn(string Key, string Label, string Type, string? Agg);

public sealed record ReportResult(IReadOnlyList<ResultColumn> Columns, IReadOnlyList<ResultRow> Rows, object?[]? Totals, int RowCount, bool Truncated);

/// <summary>
/// Runs a report spec over rows a data source loaded: filter (AND/OR groups), group with aggregates, sort, subtotals
/// and grand totals. Everything is checked against the source's approved fields first; nothing from the spec reaches a
/// database. Values: text as string, money as long halalas, numbers as decimal, dates as DateOnly, times as local DateTime.
/// </summary>
public static class ReportEngine
{
    public const int MaxRows = 50_000;
    public static readonly string[] Ops = ["eq", "neq", "contains", "not_contains", "starts_with", "gt", "gte", "lt", "lte", "between", "in", "is_empty", "not_empty", "is_true", "is_false"];
    public static readonly string[] Aggs = ["sum", "count", "count_distinct", "avg", "min", "max"];

    public static void Validate(ReportSpec spec, DataSource source, bool orderTypes)
    {
        FieldDef F(string key, string where)
        {
            var f = source.Field(key);
            if (f is null || (f.OrderTypeOnly && !orderTypes))
                throw new ReportProblem("bad_field", $"{where}: '{key}' is not a field of {source.En}.", $"{where}: '{key}' ليس حقلاً في {source.Ar}.");
            return f;
        }
        if (spec.Columns is null || spec.Columns.Count == 0) throw new ReportProblem("no_columns", "Pick at least one column.", "اختر عموداً واحداً على الأقل.");
        if (spec.Columns.Count > 40) throw new ReportProblem("too_many_columns", "At most 40 columns.", "40 عموداً كحد أقصى.");
        foreach (var c in spec.Columns)
        {
            F(c.Field, "Column");
            if (c.Label is { Length: > 80 }) throw new ReportProblem("label_long", "A heading is at most 80 characters.", "العنوان 80 حرفاً كحد أقصى.");
            if (c.Agg is not null && !Aggs.Contains(c.Agg)) throw new ReportProblem("bad_agg", $"Unknown total '{c.Agg}'.", $"نوع إجمالي غير معروف '{c.Agg}'.");
            var cf = F(c.Field, "Column");
            if (c.Agg is "sum" or "avg" && !cf.Numeric)
                throw new ReportProblem("bad_agg", $"{cf.En}: SUM and AVG need a number or amount.", $"{cf.Ar}: المجموع والمتوسط للأرقام والمبالغ فقط.");
            /* NREP-01: order numbers, hours, unit prices, percentages and balances do not add up. */
            if (c.Agg == "sum" && !cf.Additive)
                throw new ReportProblem("bad_agg", $"{cf.En} cannot be added up. Use count, average, lowest or highest.", $"لا يمكن جمع {cf.Ar}. استخدم العدد أو المتوسط أو الأدنى أو الأعلى.");
            if (c.Agg == "avg" && cf.Role is FieldKind.Identifier or FieldKind.Dimension)
                throw new ReportProblem("bad_agg", $"{cf.En} has no average. Count it instead.", $"لا يوجد متوسط لـ {cf.Ar}. استخدم العدد.");
        }
        foreach (var g in spec.GroupBy ?? []) F(g, "Group by");
        if ((spec.GroupBy?.Count ?? 0) > 4) throw new ReportProblem("too_many_groups", "Group by at most 4 fields.", "التجميع بـ 4 حقول كحد أقصى.");
        foreach (var s in spec.Sort ?? [])
        {
            F(s.Field, "Sort");
            if (spec.GroupBy is { Count: > 0 } && !spec.Columns.Any(c => c.Field == s.Field))
                throw new ReportProblem("bad_sort", "In a grouped report, sort by one of its columns.", "في التقرير المجمّع، رتّب حسب أحد أعمدته.");
        }
        if (spec.SubtotalBy is not null)
        {
            F(spec.SubtotalBy, "Subtotal by");
            if (spec.GroupBy is { Count: > 0 } && !spec.GroupBy.Contains(spec.SubtotalBy))
                throw new ReportProblem("bad_subtotal", "In a grouped report, subtotal by one of the grouping fields.", "في التقرير المجمّع، المجموع الفرعي حسب أحد حقول التجميع.");
        }
        if (spec.Limit is < 1 or > MaxRows) throw new ReportProblem("bad_limit", $"Row limit between 1 and {MaxRows}.", $"حد الصفوف بين 1 و{MaxRows}.");
        void Check(ReportCondition c, int depth)
        {
            if (depth > 3) throw new ReportProblem("filter_deep", "Filters nest at most three levels.", "الفلاتر ثلاثة مستويات كحد أقصى.");
            if (c.Items is not null)
            {
                if (c.Logic is not (null or "and" or "or")) throw new ReportProblem("bad_logic", "Join conditions with AND or OR.", "اربط الشروط بـ و أو أو.");
                if (c.Items.Count > 30) throw new ReportProblem("filter_many", "At most 30 conditions in a group.", "30 شرطاً كحد أقصى في المجموعة.");
                foreach (var i in c.Items) Check(i, depth + 1);
                return;
            }
            var f = F(c.Field ?? "", "Filter");
            if (c.Op is null || !Ops.Contains(c.Op)) throw new ReportProblem("bad_op", $"Filter on {f.En}: unknown condition '{c.Op}'.", $"فلتر {f.Ar}: شرط غير معروف.");
            if (c.Op is "gt" or "gte" or "lt" or "lte" or "between" && f.Type is FieldType.Text or FieldType.Bool)
                throw new ReportProblem("bad_op", $"Filter on {f.En}: greater/less than needs a number, amount or date.", $"فلتر {f.Ar}: أكبر/أصغر للأرقام والتواريخ فقط.");
        }
        if (spec.Filter is not null) Check(spec.Filter, 1);
    }

    public static ReportResult Run(ReportSpec spec, DataSource source, IReadOnlyList<Dictionary<string, object?>> rows, bool orderTypes, Func<FieldDef, string> label)
    {
        Validate(spec, source, orderTypes);
        IEnumerable<Dictionary<string, object?>> data = rows;
        if (spec.Filter is not null) data = data.Where(r => Match(spec.Filter, r, source));
        var list = data.ToList();

        var columns = spec.Columns.Select(c =>
        {
            var f = source.Field(c.Field)!;
            var grouped = spec.GroupBy is { Count: > 0 };
            var agg = grouped && !spec.GroupBy!.Contains(c.Field) ? c.Agg ?? DefaultAgg(f) : null;
            var type = agg is "count" or "count_distinct" ? "number" : f.TypeName;
            return (Def: f, Col: new ResultColumn(c.Field, string.IsNullOrWhiteSpace(c.Label) ? label(f) : c.Label!.Trim(), type, agg), Agg: agg);
        }).ToList();

        List<object?[]> table;
        List<List<Dictionary<string, object?>>> groups = [];
        Dictionary<object?[], List<Dictionary<string, object?>>> groupOf = new(new RowRef());
        if (spec.GroupBy is { Count: > 0 } groupBy)
        {
            groups = list.GroupBy(r => string.Join("\u001f", groupBy.Select(g => Key(r.GetValueOrDefault(g))))).Select(g => g.ToList()).ToList();
            table = groups.Select(gr => columns.Select(c => c.Agg is null ? gr[0].GetValueOrDefault(c.Def.Key) : Aggregate(c.Agg, c.Def, gr, source)).ToArray()).ToList();
            groupOf = table.Select((r, n) => (r, n)).ToDictionary(x => x.r, x => groups[x.n]);
        }
        else table = list.Select(r => columns.Select(c => r.GetValueOrDefault(c.Def.Key)).ToArray()).ToList();
        /* Each shown row and the source row it came from (detail reports), for sorting or subtotalling by a hidden field.
           Arrays compare by reference, so the map survives sorting. */
        var origin = spec.GroupBy is { Count: > 0 } ? null : table.Select((r, n) => (r, n)).ToDictionary(x => x.r, x => list[x.n], new RowRef());

        /* Sort: the requested order, then the subtotal field first so its groups sit together. */
        var sorts = (spec.Sort ?? []).ToList();
        if (spec.SubtotalBy is not null)
        {
            var dir = sorts.FirstOrDefault(s => s.Field == spec.SubtotalBy)?.Dir ?? "asc";
            sorts.RemoveAll(s => s.Field == spec.SubtotalBy);
            sorts.Insert(0, new ReportSort(spec.SubtotalBy, dir));
        }
        IOrderedEnumerable<object?[]>? ordered = null;
        foreach (var s in sorts)
        {
            var i = columns.FindIndex(c => c.Def.Key == s.Field);
            Func<object?[], object?> key;
            if (i >= 0) key = r => r[i];
            else
            {
                /* Sort by a field that is not shown: look it up on the source row (or the group's first row). */
                var field = s.Field;
                key = r => (origin is not null ? origin[r] : groupOf[r][0]).GetValueOrDefault(field);
            }
            var desc = string.Equals(s.Dir, "desc", StringComparison.OrdinalIgnoreCase);
            ordered = ordered is null
                ? (desc ? table.OrderByDescending(key, Comparer.Instance) : table.OrderBy(key, Comparer.Instance))
                : (desc ? ordered.ThenByDescending(key, Comparer.Instance) : ordered.ThenBy(key, Comparer.Instance));
        }
        if (ordered is not null) table = ordered.ToList();

        var limit = Math.Min(spec.Limit ?? MaxRows, MaxRows);
        var truncated = table.Count > limit;
        if (truncated) table = table.Take(limit).ToList();

        /* NREP-01: totals are worked out again from the underlying records, never by adding or averaging the lines shown:
           a grand average order is all sales / all orders (395.00 / 17 = 23.24, not the mean of daily averages 21.25), a
           count of distinct items is counted again, and hours, order numbers, unit prices and balances get no total. */
        List<Dictionary<string, object?>> SourceOf(IEnumerable<object?[]> part) =>
            spec.GroupBy is { Count: > 0 } ? part.SelectMany(r => groupOf[r]).ToList() : part.Select(r => origin![r]).ToList();
        object?[]? Totals(List<Dictionary<string, object?>> rowsIn)
        {
            var cells = columns.Select(c => c.Agg is not null ? Aggregate(c.Agg, c.Def, rowsIn, source)
                : spec.GroupBy is { Count: > 0 } ? null
                : c.Def.Additive ? Aggregate("sum", c.Def, rowsIn, source)
                : c.Def.Role == FieldKind.Ratio ? Aggregate("avg", c.Def, rowsIn, source)
                : null).ToArray();
            return cells.Any(x => x is not null) || columns.Any(c => c.Def.Additive || c.Agg is not null) ? cells : null;
        }

        var outRows = new List<ResultRow>();
        var sub = spec.SubtotalBy is not null ? columns.FindIndex(c => c.Def.Key == spec.SubtotalBy && c.Agg is null) : -1;
        if (spec.SubtotalBy is not null && table.Count > 0)
        {
            /* NREP-03: subtotals also in grouped reports (daily collections: each day's methods, then the day). A field
               that is not shown is read from the source rows. */
            object? By(object?[] r) => sub >= 0 ? r[sub] : (origin is not null ? origin[r] : groupOf[r][0]).GetValueOrDefault(spec.SubtotalBy);
            foreach (var gr in table.GroupBy(r => Key(By(r))))
            {
                var part = gr.ToList();
                outRows.AddRange(part.Select(r => new ResultRow("data", r)));
                var t = Totals(SourceOf(part));
                if (t is not null) outRows.Add(new ResultRow("subtotal", t, Display(By(part[0]))));
            }
        }
        else outRows.AddRange(table.Select(r => new ResultRow("data", r)));

        /* The grand total covers every record that matched, also when only the first rows are shown. */
        return new ReportResult(columns.Select(c => c.Col).ToList(), outRows, list.Count == 0 ? null : Totals(list), table.Count, truncated);
    }

    /// <summary>How a column adds up in a grouped report when the person did not choose.</summary>
    public static string DefaultAgg(FieldDef f) => f.Role switch
    {
        FieldKind.Measure or FieldKind.Strict => "sum",
        FieldKind.Ratio or FieldKind.NonAdditive => "avg",
        FieldKind.Identifier => "count_distinct",
        _ => f.Numeric ? "count_distinct" : "count",
    };

    private static decimal? Num(object? v) => v is null || v is "" ? null : Convert.ToDecimal(v, CultureInfo.InvariantCulture);
    private static object Out(FieldDef f, decimal v) => f.Type == FieldType.Money ? (long)Math.Round(v, MidpointRounding.AwayFromZero) : Math.Round(v, 2, MidpointRounding.AwayFromZero);

    /// <summary>One aggregate over source records (a group, a subtotal part or everything).</summary>
    public static object? Aggregate(string agg, FieldDef f, IReadOnlyList<Dictionary<string, object?>> rows, DataSource source)
    {
        var v = rows.Select(r => r.GetValueOrDefault(f.Key)).ToList();
        switch (agg)
        {
            case "count": return (decimal)v.Count(x => x is not null && x is not "");
            case "count_distinct": return (decimal)v.Where(x => x is not null && x is not "").Select(Key).Distinct().Count();
        }
        /* A ratio is its numerator over its denominator at every level (weighted), times its scale (100 for a percent). */
        if (f.Role == FieldKind.Ratio && f.Num is not null && f.Den is not null && agg is "avg" or "sum")
        {
            var den = rows.Sum(r => Num(r.GetValueOrDefault(f.Den)) ?? 0);
            if (den == 0) return null;
            /* A part that is unknown (no cost recorded) makes the ratio unknown, not a made-up 100%. */
            if (rows.Any(r => r.GetValueOrDefault(f.Num) is null && (Num(r.GetValueOrDefault(f.Den)) ?? 0) != 0)) return null;
            var num = rows.Sum(r => Num(r.GetValueOrDefault(f.Num)) ?? 0);
            return Out(f, num * f.Scale / den);
        }
        if (f.Numeric)
        {
            if (agg == "sum" && f.Role == FieldKind.Strict && v.Any(x => x is null)) return null;
            var d = v.Select(Num).Where(x => x is not null).Select(x => x!.Value).ToList();
            if (d.Count == 0) return null;
            return agg switch { "sum" => Out(f, d.Sum()), "avg" => Out(f, d.Average()), "min" => Out(f, d.Min()), "max" => Out(f, d.Max()), _ => null };
        }
        var sorted = v.Where(x => x is not null && x is not "").OrderBy(x => x, Comparer.Instance).ToList();
        if (sorted.Count == 0) return null;
        return agg switch { "min" => sorted.First(), "max" => sorted.Last(), _ => null };
    }

    public static bool Match(ReportCondition c, Dictionary<string, object?> row, DataSource source)
    {
        if (c.Items is not null)
        {
            if (c.Items.Count == 0) return true;
            return c.Logic == "or" ? c.Items.Any(i => Match(i, row, source)) : c.Items.All(i => Match(i, row, source));
        }
        var f = source.Field(c.Field!)!;
        var v = row.GetValueOrDefault(f.Key);
        switch (c.Op)
        {
            case "is_empty": return v is null || v is "";
            case "not_empty": return !(v is null || v is "");
            case "is_true": return v is true;
            case "is_false": return v is false or null;
        }
        if (c.Op == "in")
        {
            var wanted = c.Value is { ValueKind: System.Text.Json.JsonValueKind.Array } arr
                ? arr.EnumerateArray().Select(e => SpecJson.Text(e)).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : SpecJson.Text(c.Value).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return wanted.Contains(Display(v));
        }
        if (c.Op == "between")
        {
            var parts = c.Value is { ValueKind: System.Text.Json.JsonValueKind.Array } a ? a.EnumerateArray().Select(e => (System.Text.Json.JsonElement?)e).ToList() : [];
            if (parts.Count != 2) return false;
            return Compare(f, v, parts[0]) >= 0 && Compare(f, v, parts[1]) <= 0;
        }
        if (f.Type is FieldType.Text or FieldType.Bool)
        {
            var s = Display(v); var want = SpecJson.Text(c.Value);
            return c.Op switch
            {
                "eq" => string.Equals(s, want, StringComparison.OrdinalIgnoreCase),
                "neq" => !string.Equals(s, want, StringComparison.OrdinalIgnoreCase),
                "contains" => s.Contains(want, StringComparison.OrdinalIgnoreCase),
                "not_contains" => !s.Contains(want, StringComparison.OrdinalIgnoreCase),
                "starts_with" => s.StartsWith(want, StringComparison.OrdinalIgnoreCase),
                _ => false,
            };
        }
        if (c.Op is "contains" or "not_contains" or "starts_with")
        {
            var s = Display(v); var want = SpecJson.Text(c.Value);
            return c.Op == "contains" ? s.Contains(want, StringComparison.OrdinalIgnoreCase)
                : c.Op == "not_contains" ? !s.Contains(want, StringComparison.OrdinalIgnoreCase) : s.StartsWith(want, StringComparison.OrdinalIgnoreCase);
        }
        if (v is null) return c.Op == "neq";
        var cmp = Compare(f, v, c.Value);
        return c.Op switch { "eq" => cmp == 0, "neq" => cmp != 0, "gt" => cmp > 0, "gte" => cmp >= 0, "lt" => cmp < 0, "lte" => cmp <= 0, _ => false };
    }

    /// <summary>A row value against a filter value. Amounts are typed in riyals; dates as yyyy-MM-dd (a time matches its day).</summary>
    private static int Compare(FieldDef f, object? v, System.Text.Json.JsonElement? want)
    {
        if (v is null) return -1;
        switch (f.Type)
        {
            case FieldType.Money:
                return ((decimal)Convert.ToInt64(v, CultureInfo.InvariantCulture)).CompareTo(Math.Round((SpecJson.Number(want) ?? 0) * 100));
            case FieldType.Number:
                return Convert.ToDecimal(v, CultureInfo.InvariantCulture).CompareTo(SpecJson.Number(want) ?? 0);
            case FieldType.Date:
            case FieldType.DateTime:
                var day = v is DateOnly d ? d : DateOnly.FromDateTime((DateTime)v);
                return DateOnly.TryParse(SpecJson.Text(want), CultureInfo.InvariantCulture, out var w) ? day.CompareTo(w) : 1;
            default:
                return string.Compare(Display(v), SpecJson.Text(want), StringComparison.OrdinalIgnoreCase);
        }
    }

    public static string Key(object? v) => v switch { null => "", DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), _ => Display(v) };

    public static string Display(object? v) => v switch
    {
        null => "",
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime t => t.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
        bool b => b ? "Yes" : "No",
        IFormattable n => n.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? "",
    };

    /// <summary>Shown rows are arrays: keyed by the array itself, so the map survives sorting.</summary>
    private sealed class RowRef : IEqualityComparer<object?[]>
    {
        public bool Equals(object?[]? a, object?[]? b) => ReferenceEquals(a, b);
        public int GetHashCode(object?[] o) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o);
    }

    private sealed class Comparer : IComparer<object?>
    {
        public static readonly Comparer Instance = new();
        public int Compare(object? a, object? b)
        {
            if (a is null) return b is null ? 0 : -1;
            if (b is null) return 1;
            if (a is IComparable ca && a.GetType() == b.GetType()) return ca.CompareTo(b);
            if (IsNum(a) && IsNum(b)) return Convert.ToDecimal(a, CultureInfo.InvariantCulture).CompareTo(Convert.ToDecimal(b, CultureInfo.InvariantCulture));
            return string.Compare(Display(a), Display(b), StringComparison.OrdinalIgnoreCase);
        }
        private static bool IsNum(object o) => o is long or int or decimal or double;
    }
}
