using System.Text;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using PosApi.Features.Notifications;
using PosApi.Features.Reports.Engine;

namespace PosApi.Features.Reports;

/// <summary>A client's report schedule as the screen sends it.</summary>
public sealed record ScheduleBody(
    string ReportKind, string ReportKey, string? Name, string Frequency, int? EveryHours, string? RunTime, int[]? DaysOfWeek, int? DayOfMonth,
    string? TimeZone, DateOnly? StartsOn, DateOnly? EndsOn, string? Period, long? BranchId, Dictionary<string, string>? Quick,
    string[] Recipients, string? Format, string? Lang);

/// <summary>When a schedule runs next: every N hours, daily, weekly on chosen days, or monthly on a date, in its own time zone.</summary>
public static class ScheduleClock
{
    private static readonly Regex Email = new(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.Compiled);

    public static (int H, int M) Time(string? hhmm)
    {
        if (string.IsNullOrWhiteSpace(hhmm)) return (0, 0);
        var p = hhmm.Split(':');
        return p.Length == 2 && int.TryParse(p[0], out var h) && int.TryParse(p[1], out var m) && h is >= 0 and < 24 && m is >= 0 and < 60
            ? (h, m) : throw new ReportProblem("bad_time", "Enter the time as HH:mm.", "أدخل الوقت بصيغة HH:mm.");
    }

    public static IReadOnlyList<string> Check(ScheduleBody b)
    {
        var freq = b.Frequency;
        if (freq is not ("hours" or "daily" or "weekly" or "monthly"))
            throw new ReportProblem("bad_frequency", "Choose how often the report runs.", "اختر عدد مرات تشغيل التقرير.");
        if (freq == "hours" && b.EveryHours is not (>= 1 and <= 168))
            throw new ReportProblem("bad_hours", "Run every 1 to 168 hours.", "التشغيل كل 1 إلى 168 ساعة.");
        if (freq == "weekly" && (b.DaysOfWeek is not { Length: > 0 } || b.DaysOfWeek.Any(d => d is < 0 or > 6)))
            throw new ReportProblem("bad_days", "Choose at least one day of the week.", "اختر يوماً واحداً على الأقل من الأسبوع.");
        if (freq == "monthly" && b.DayOfMonth is not (>= 1 and <= 31))
            throw new ReportProblem("bad_day", "Choose a day of the month (1–31).", "اختر يوماً من الشهر (1–31).");
        Time(b.RunTime);
        if (b.EndsOn is { } e && b.StartsOn is { } s && e < s)
            throw new ReportProblem("bad_dates", "The end date is before the start date.", "تاريخ الانتهاء قبل تاريخ البدء.");
        if (b.Format is not (null or "pdf" or "xlsx" or "csv"))
            throw new ReportProblem("bad_format", "Choose PDF, Excel or CSV.", "اختر PDF أو Excel أو CSV.");
        if (b.Period is not null && !ReportService.Periods.Contains(b.Period))
            throw new ReportProblem("bad_period", "Choose the period each run covers.", "اختر الفترة التي يغطيها كل تشغيل.");
        if (b.TimeZone is not null && !Tz.Supported.Contains(b.TimeZone))
            throw new ReportProblem("bad_zone", "Choose a supported time zone.", "اختر منطقة زمنية مدعومة.");
        var to = (b.Recipients ?? []).Select(r => r.Trim().ToLowerInvariant()).Where(r => r.Length > 0).Distinct().ToList();
        if (to.Count == 0) throw new ReportProblem("no_recipients", "Add at least one email address.", "أضف بريداً إلكترونياً واحداً على الأقل.");
        if (to.Count > 20) throw new ReportProblem("many_recipients", "Up to 20 recipients.", "حتى 20 مستلماً.");
        var bad = to.FirstOrDefault(r => r.Length > 160 || !Email.IsMatch(r));
        if (bad is not null) throw new ReportProblem("bad_email", $"'{bad}' is not a valid email address.", $"'{bad}' ليس بريداً إلكترونياً صحيحاً.");
        return to;
    }

    /// <summary>The first run strictly after <paramref name="afterUtc"/>; null when the schedule has ended.</summary>
    public static DateTime? Next(string frequency, int? everyHours, string? runTime, string? days, int? dayOfMonth, string tz, DateOnly? startsOn, DateOnly? endsOn, DateTime afterUtc)
    {
        var zone = Tz.Find(tz);
        var (h, m) = Time(runTime);
        var after = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(afterUtc, DateTimeKind.Unspecified), zone);
        if (startsOn is { } s && after < s.ToDateTime(TimeOnly.MinValue)) after = s.ToDateTime(TimeOnly.MinValue).AddTicks(-1);
        DateTime? local = null;
        switch (frequency)
        {
            case "hours":
            {
                var step = Math.Clamp(everyHours ?? 1, 1, 168);
                /* Anchored to the chosen time, so "every 6 hours from 06:00" runs 06, 12, 18, 00. */
                var c = after.Date.AddHours(h).AddMinutes(m);
                if (c > after) while (c.AddHours(-step) > after) c = c.AddHours(-step);
                while (c <= after) c = c.AddHours(step);
                local = c;
                break;
            }
            case "daily":
            {
                var c = after.Date.AddHours(h).AddMinutes(m);
                local = c > after ? c : c.AddDays(1);
                break;
            }
            case "weekly":
            {
                var set = (days ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => int.TryParse(x, out var d) ? d : -1).ToHashSet();
                for (var i = 0; i <= 7 && local is null; i++)
                {
                    var c = after.Date.AddDays(i).AddHours(h).AddMinutes(m);
                    if (set.Contains((int)c.DayOfWeek) && c > after) local = c;
                }
                break;
            }
            case "monthly":
            {
                var dom = Math.Clamp(dayOfMonth ?? 1, 1, 31);
                for (var i = 0; i <= 13 && local is null; i++)
                {
                    var first = new DateTime(after.Year, after.Month, 1).AddMonths(i);
                    /* The 31st in a 30-day month runs on its last day. */
                    var c = first.AddDays(Math.Min(dom, DateTime.DaysInMonth(first.Year, first.Month)) - 1).AddHours(h).AddMinutes(m);
                    if (c > after) local = c;
                }
                break;
            }
        }
        if (local is null) return null;
        if (endsOn is { } e && DateOnly.FromDateTime(local.Value) > e) return null;
        try { return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local.Value, DateTimeKind.Unspecified), zone); }
        catch (ArgumentException) { return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local.Value.AddHours(1), DateTimeKind.Unspecified), zone); }
    }

    public static string Describe(string frequency, int? everyHours, string? runTime, string? days, int? dom, string lang)
    {
        var ar = lang == "ar";
        string[] en = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"], arD = ["الأحد", "الاثنين", "الثلاثاء", "الأربعاء", "الخميس", "الجمعة", "السبت"];
        var at = string.IsNullOrWhiteSpace(runTime) ? "" : (ar ? $" الساعة {runTime}" : $" at {runTime}");
        return frequency switch
        {
            "hours" => ar ? $"كل {everyHours} ساعة" : $"Every {everyHours} hour{(everyHours == 1 ? "" : "s")}",
            "daily" => (ar ? "يومياً" : "Daily") + at,
            "weekly" => (ar ? "أسبوعياً: " : "Weekly: ") + string.Join(ar ? "، " : ", ",
                (days ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(d => int.TryParse(d, out var i) && i is >= 0 and <= 6 ? (ar ? arD[i] : en[i]) : d)) + at,
            "monthly" => (ar ? $"شهرياً يوم {dom}" : $"Monthly on day {dom}") + at,
            _ => frequency,
        };
    }
}

/// <summary>
/// The email that carries a report: a summary card in the style of the platform report (business · report, title,
/// period and time zone, then the figures as tiles), the PDF / Excel / CSV attached, and always "Powered by Nazad".
/// </summary>
public static class ReportEmail
{
    private static string E(string? s) => WebUtility.HtmlEncode(s ?? "");

    /// <summary>The headline figures of a report: its record count, then every total that adds up (money, counts,
    /// averages worked out from the records). Shared by the email and the screen.</summary>
    public static List<(string Label, string Value, string? Sub)> Tiles(ReportOutput o, int max = 12)
    {
        var r = o.Result;
        var tiles = new List<(string, string, string?)> { ("Records", r.RowCount.ToString("#,0", CultureInfo.InvariantCulture), o.Header.Filters) };
        if (r.Totals is not null && r.RowCount > 0)
            for (var i = 0; i < r.Columns.Count && tiles.Count < max; i++)
            {
                var c = r.Columns[i];
                if (c.Type is not ("money" or "number") || r.Totals[i] is null) continue;
                var v = ReportFiles.Cell(r.Totals[i], c.Type);
                tiles.Add((c.Label, c.Type == "money" ? "SAR " + v : v, null));
            }
        return tiles;
    }

    public static (string Subject, string Html) Build(ReportOutput o, string fileName, bool logo, string? scheduleName)
    {
        var h = o.Header;
        static string Tile((string Label, string Value, string? Sub) t) =>
            "<td style=\"padding:10px 12px;border:1px solid #e5e7eb;border-radius:8px;vertical-align:top;width:25%\">"
            + "<div style=\"font-size:11px;color:#6b7280;text-transform:uppercase\">" + E(t.Label) + "</div>"
            + "<div style=\"font-size:20px;font-weight:700;color:#111827;margin-top:2px\">" + E(t.Value) + "</div>"
            + (t.Sub is null ? "" : "<div style=\"font-size:11.5px;color:#6b7280\">" + E(t.Sub) + "</div>") + "</td>";
        var tiles = Tiles(o);
        var grid = new StringBuilder("<table width=\"100%\" cellpadding=\"0\" cellspacing=\"6\">");
        for (var i = 0; i < tiles.Count; i += 4)
        {
            grid.Append("<tr>").Append(string.Concat(tiles.Skip(i).Take(4).Select(Tile)));
            for (var pad = tiles.Skip(i).Take(4).Count(); pad < 4; pad++) grid.Append("<td style=\"width:25%\"></td>");
            grid.Append("</tr>");
        }
        grid.Append("</table>");
        var file = E(fileName);
        var sb = new StringBuilder();
        sb.Append("<!doctype html><html><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width\"></head>")
          .Append("<body style=\"margin:0;background:#f3f4f6;font-family:Segoe UI,Tahoma,Arial,sans-serif;color:#111827\">")
          .Append("<div style=\"display:none;max-height:0;overflow:hidden;opacity:0\">").Append(E($"{h.Title} · {h.Period}")).Append("</div>")
          .Append("<table width=\"100%\" cellpadding=\"0\" cellspacing=\"0\"><tr><td align=\"center\" style=\"padding:20px 10px\">")
          .Append("<table width=\"720\" cellpadding=\"0\" cellspacing=\"0\" style=\"max-width:720px;background:#fff;border-radius:12px;overflow:hidden\">")
          .Append("<tr><td style=\"background:#1e3a8a;color:#fff;padding:18px 22px\">")
          .Append(logo ? "<img src=\"cid:logo\" alt=\"\" style=\"float:right;max-height:44px;max-width:120px;background:#fff;border-radius:6px;padding:3px\">" : "")
          .Append("<div style=\"font-size:12px;opacity:.8\">").Append(E(h.Business)).Append(" · report</div>")
          .Append("<div style=\"font-size:20px;font-weight:700\">").Append(E(h.Title)).Append("</div>")
          .Append("<div style=\"font-size:12.5px;opacity:.85\">").Append(E(h.Branch)).Append(" · ").Append(E(h.Period)).Append(" · ").Append(E(h.Zone)).Append("</div></td></tr>")
          .Append("<tr><td style=\"padding:16px 18px\">").Append(grid)
          .Append("<div style=\"font-size:13px;margin:12px 4px 2px\">Attached: <b>").Append(file).Append("</b>")
          .Append(scheduleName is null ? "" : " · Schedule: " + E(scheduleName)).Append("</div>")
          .Append("<div dir=\"rtl\" style=\"font-size:13px;margin:2px 4px;text-align:right\">مرفق تقرير <b>").Append(E(h.Title)).Append("</b> للفترة ").Append(E(h.Period))
          .Append(" في الملف <b>").Append(file).Append("</b>").Append(scheduleName is null ? "" : " · الجدولة: " + E(scheduleName)).Append("</div>")
          .Append("<div style=\"font-size:11px;color:#9ca3af;margin:12px 4px 0\">Generated ").Append(E($"{h.GeneratedLocal:yyyy-MM-dd HH:mm}")).Append(" ").Append(E(h.Zone))
          .Append(h.RunId is { } id ? " · run #" + id.ToString(CultureInfo.InvariantCulture) : "").Append("</div>")
          .Append("</td></tr>")
          .Append("<tr><td style=\"background:#f9fafb;padding:14px 22px;font-size:12px;color:#6b7280;text-align:center\">").Append(E(h.Business))
          .Append("<br><a href=\"https://nazadapp.com\" style=\"color:#6b7280;text-decoration:none\">Powered by <b>Nazad</b> · مقدم من نزاد</a></td></tr>")
          .Append("</table></td></tr></table></body></html>");
        return ($"{h.Title} · {h.Period} · {h.Business}", sb.ToString());
    }
}
