using GridGate.Launcher.Core.Security;
using GridGate.Launcher.Core.Settings;
using GridGate.Launcher.Search;

namespace GridGate.Launcher.Security;

/// <summary>
/// When the owner has set <see cref="SecuritySettings.AdminNetworks"/>, a caller outside those networks gets an empty 404 for
/// every request to the staff side: the sign-in page, the pages, the APIs and the port-8001 command routes alike, so the site
/// does not say it is there or whether a cookie is valid. Static files are served before this runs, and the paths
/// <see cref="Exempt"/> names are never hidden: a caller outside the list who asks for one passes with
/// <see cref="OutsideKey"/> set, which makes <see cref="StaffPrincipalValidator"/> ignore the staff cookie. Loopback is always
/// inside (<see cref="NetworkList.Allows"/>). Runs before authentication on purpose.
/// </summary>
public sealed class AdminNetworkFilter(RequestDelegate next, Func<LauncherSettings> settings)
{
    /// <summary>The <c>HttpContext.Items</c> key set (to true) for a caller outside the list on an exempt path.</summary>
    public const string OutsideKey = "GridGate.OutsideAdminNetworks";

    /// <summary>
    /// Whether the request is open to every address whatever the list says: the setup pages (their own gate guards them; the
    /// list is empty during setup anyway) and, only on a plan with a guest side (<see cref="AdminRule.HasStaffPages"/>), the
    /// pages guests and the public use: the front page ("/" itself, a GET without the port-8001 keys, and "/home"), the guest
    /// pages, the legal and contact pages, sign-up, the support-ticket pages, the bot-protection endpoints, the front page's pictures ("/front") the world map with its data ("/map", "/world") the Featured places with their pictures ("/featured"), the Music streams page ("/streaming"), the Residents pages with theirs ("/residents") and the
    /// regions' search queries (exactly <see cref="SearchQueryApi.Path"/>, and the public search page at exactly "/search": Region Servers ask from other computers; the web
    /// port's search feed stays behind the list).
    /// </summary>
    public static bool Exempt(HttpRequest r)
    {
        var path = r.Path;
        if (path.StartsWithSegments("/setup")) return true;
        if (!AdminRule.HasStaffPages(r.HttpContext.RequestServices.GetRequiredService<Func<LauncherSettings>>()())) return false;
        return SetupGate.IsFrontPageRequest(r) || PublicPaths.Any(p => path.StartsWithSegments(p))
            || string.Equals(path.Value, SearchQueryApi.Path, StringComparison.OrdinalIgnoreCase)
            || string.Equals(path.Value, SearchPagePath, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The public search page. Exactly this path, never by segment prefix: <c>/search/v1/feed</c> stays behind the list.</summary>
    private const string SearchPagePath = "/search";

    private static readonly string[] PublicPaths =
        ["/home", "/guest", "/terms", "/privacy", "/cookies", "/contact", "/signup", "/api/bots", "/welcome", "/theme", "/support", "/language", "/economy", "/coins", "/front", "/map", "/world", "/featured", "/streaming", "/residents"];

    public Task InvokeAsync(HttpContext ctx)
    {
        var networks = settings().Security.AdminNetworks;
        if (networks is not { Count: > 0 }
            || (ctx.Connection.RemoteIpAddress is { } caller && NetworkList.Allows(networks, caller)))
            return next(ctx);

        // No address to judge counts as outside (Kestrel always knows it).
        if (!Exempt(ctx.Request))
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }
        ctx.Items[OutsideKey] = true;
        return next(ctx);
    }
}
