using System.Text.RegularExpressions;

namespace PosApi.Observability;

/// <summary>
/// Where a request came from, read from its User-Agent: the Nazad app (Android, it adds "NazadPOSApp/x.y.z"), or the
/// web on a phone, tablet or computer, with the device in plain words (e.g. "SUNMI V2s", "iPhone", "Windows").
/// </summary>
public sealed partial record RequestChannel(string Source, string Device, string? AppVersion)
{
    public static RequestChannel Of(string? ua)
    {
        if (string.IsNullOrWhiteSpace(ua)) return new("unknown", "Unknown", null);
        var app = AppRx().Match(ua);
        var device = DeviceOf(ua);
        if (app.Success) return new("app", device, app.Groups[1].Value);
        var tablet = ua.Contains("iPad", StringComparison.Ordinal) || (ua.Contains("Android", StringComparison.Ordinal) && !ua.Contains("Mobile", StringComparison.Ordinal));
        var phone = !tablet && (ua.Contains("Mobile", StringComparison.Ordinal) || ua.Contains("iPhone", StringComparison.Ordinal));
        return new(tablet ? "web-tablet" : phone ? "web-phone" : "web-computer", device, null);
    }

    private static string DeviceOf(string ua)
    {
        var sunmi = SunmiRx().Match(ua);
        if (sunmi.Success) return "SUNMI " + Regex.Replace(sunmi.Groups[1].Value, @"\s+Build/.*$", "").Replace("SUNMI", "", StringComparison.OrdinalIgnoreCase).Trim();
        if (ua.Contains("iPhone", StringComparison.Ordinal)) return "iPhone";
        if (ua.Contains("iPad", StringComparison.Ordinal)) return "iPad";
        var android = AndroidModelRx().Match(ua);
        if (android.Success) return android.Groups[1].Value.Trim();
        if (ua.Contains("Windows", StringComparison.Ordinal)) return "Windows";
        if (ua.Contains("Mac OS X", StringComparison.Ordinal)) return "Mac";
        if (ua.Contains("Linux", StringComparison.Ordinal)) return "Linux";
        return "Other";
    }

    [GeneratedRegex(@"NazadPOSApp/([\w.\-]+)")] private static partial Regex AppRx();
    [GeneratedRegex(@";\s*((?:SUNMI\s*)?(?:V2s?|V2 PRO|V3|P2|P3|T2|D2|L2|M2|SUNMI)[^;)]*)", RegexOptions.IgnoreCase)] private static partial Regex SunmiRx();
    [GeneratedRegex(@"Android [\d.]+;\s*([^;)]+?)(?:\s+Build/[^;)]*)?[;)]")] private static partial Regex AndroidModelRx();
}
