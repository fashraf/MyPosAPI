using System.Globalization;

namespace PosApi.Common;

/// <summary>
/// The API contract version, separate from the build number: MAJOR.MINOR.
/// - MINOR (1.0 → 1.1 → 1.2): an addition or fix that every existing client keeps working with — a new field,
///   a new endpoint, a clearer message. Bump it for small changes.
/// - MAJOR (1.x → 2.0): a change an old client cannot handle — a field removed or renamed, a different meaning, a
///   new required field. Bump it only for big changes, and keep the previous major working for a while.
///
/// Every response carries X-Api-Version. A client says which major it was built for with X-Api-Major. A client
/// below <see cref="MinClientMajor"/> gets 426 "upgrade_required" (its data is not touched, so an offline till keeps
/// its queued orders until it is updated). A client newer than this server gets 426 "server_older".
/// </summary>
public static class ApiContract
{
    public const int Major = 1;
    public const int Minor = 1;
    /// <summary>The oldest client major still served. Raise it only after every till has updated.</summary>
    public const int MinClientMajor = 1;
    /// <summary>The oldest mobile app (MyPOSAPP) that works with this server; older ones are asked to update.</summary>
    public const string MinMobileApp = "2.0.0";

    public static string Version => $"{Major}.{Minor}";

    public static object Describe() => new
    {
        api = Version, major = Major, minor = Minor, minClientMajor = MinClientMajor, minMobileApp = MinMobileApp,
        build = AppVersion.Number,
    };

    /// <summary>Middleware: version headers on every /api response, and the major check on requests that send one.</summary>
    public static async Task Middleware(HttpContext http, Func<Task> next)
    {
        http.Response.OnStarting(() =>
        {
            http.Response.Headers["X-Api-Version"] = Version;
            http.Response.Headers["X-Api-Min-Client-Major"] = MinClientMajor.ToString(CultureInfo.InvariantCulture);
            return Task.CompletedTask;
        });
        if (http.Request.Path.StartsWithSegments("/api")
            && !http.Request.Path.StartsWithSegments("/api/version")
            && int.TryParse(http.Request.Headers["X-Api-Major"].ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var wanted))
        {
            string? problem = wanted < MinClientMajor ? "upgrade_required" : wanted > Major ? "server_older" : null;
            if (problem is not null)
            {
                http.Response.StatusCode = StatusCodes.Status426UpgradeRequired;
                await http.Response.WriteAsJsonAsync(new
                {
                    code = problem,
                    messageEn = problem == "upgrade_required"
                        ? "This app is too old for the server. Update the app; orders waiting on this device are kept."
                        : "The server is older than this app. Ask support to update the server; orders waiting on this device are kept.",
                    messageAr = problem == "upgrade_required"
                        ? "هذا التطبيق قديم بالنسبة للخادم. حدّث التطبيق؛ الطلبات المنتظرة على هذا الجهاز محفوظة."
                        : "الخادم أقدم من هذا التطبيق. اطلب من الدعم تحديث الخادم؛ الطلبات المنتظرة على هذا الجهاز محفوظة.",
                    api = Version, clientMajor = wanted,
                });
                return;
            }
        }
        await next();
    }
}
