using System.Globalization;
using System.Security.Claims;
using System.Text.RegularExpressions;
using GridGate.Launcher.Core.Search;
using GridGate.Launcher.Core.Security;
using GridGate.Launcher.Core.Settings;
using GridGate.Launcher.Endpoints;
using GridGate.Launcher.Guests;
using GridGate.Launcher.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace GridGate.Launcher.Pages;

/// <summary>
/// The public text search (search plan 4): places, land for sale, events, classifieds and objects, 25 rows a page. Land and events can also be listed without words. This is also the
/// page the viewer's web search tab opens (<c>[LoginService] SearchURL</c>), so a <c>q</c> that is only the viewer's unreplaced
/// placeholder counts as empty. Maturity (spec section 9): signed out General only, a resident their own preference, staff every
/// rating, and General only when the preference can't be read. A plain GET form, so it works without script. Open to every
/// address on exactly this path (<c>AdminNetworkFilter</c>); not there on a Region Server or a Connected Server (<c>GuestSideOnly</c>).
/// </summary>
public sealed partial class SearchModel(Func<LauncherSettings> settings, SearchIndex index, IMaturityPrefs prefs, TimeProvider time,
    ILogger<SearchModel> log) : PageModel
{
    public const int PageSize = 25;
    public const int MaxQueryLength = 100;
    private const int MaxPage = 400;

    /// <summary>The kinds in tab order; the first is the default.</summary>
    public static readonly (string Name, WebKind Kind, string Key)[] Kinds =
    [
        ("places", WebKind.Places, "Search.KindPlaces"), ("land", WebKind.Land, "Search.KindLand"),
        ("events", WebKind.Events, "Search.KindEvents"), ("classifieds", WebKind.Classifieds, "Search.KindClassifieds"),
        ("objects", WebKind.Objects, "Search.KindObjects"),
    ];

    /// <summary>The words searched for, as shown back in the box (trimmed, capped); empty when there is nothing to search for.</summary>
    public string Q { get; private set; } = "";

    public string KindName { get; private set; } = Kinds[0].Name;

    public int PageNumber { get; private set; } = 1;

    public bool HasNext { get; private set; }

    /// <summary>Null when nothing was asked; otherwise this page's rows (possibly none).</summary>
    public IReadOnlyList<WebHit>? Hits { get; private set; }

    private string _teleport = "";

    [GeneratedRegex(@"^\[[A-Za-z_]+\]$")]
    private static partial Regex PlaceholderPattern();

    /// <summary>
    /// The text to search for: control characters dropped, trimmed, cut at <see cref="MaxQueryLength"/>; a viewer's unreplaced
    /// placeholder such as <c>[QUERY]</c> is empty.
    /// </summary>
    public static string CleanQuery(string? q)
    {
        if (string.IsNullOrWhiteSpace(q)) return "";
        var text = new string([.. q.Where(c => !char.IsControl(c))]).Trim();
        if (PlaceholderPattern().IsMatch(text)) return "";
        if (text.Length > MaxQueryLength) text = text[..MaxQueryLength].TrimEnd();
        return text;
    }

    public async Task OnGetAsync(string? q, string? kind)
    {
        var rating = await MaxRatingAsync();

        // Forms in this page's frame (the top bar's sign-out) post to pages that see the guest cookie's user (or nobody), never
        // the staff one, so the page takes that same user, as Featured does.
        var guest = await HttpContext.AuthenticateAsync(AuthSchemes.Guest);
        HttpContext.User = guest.Succeeded ? guest.Principal! : new ClaimsPrincipal(new ClaimsIdentity());

        // The page number is read from the query itself: a handler parameter called page would take Razor Pages' own route value.
        var chosen = Kinds.FirstOrDefault(k => string.Equals(k.Name, kind, StringComparison.OrdinalIgnoreCase));
        if (chosen.Name is null) chosen = Kinds[0];
        KindName = chosen.Name;
        Q = CleanQuery(q);
        PageNumber = int.TryParse(Request.Query["page"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? Math.Clamp(n, 1, MaxPage) : 1;
        _teleport = WorldMapApi.TeleportStart(settings());
        // Land for sale and events can be listed without words (the viewer's default order); the other kinds need something to match.
        var browse = chosen.Kind is WebKind.Land or WebKind.Events && string.Equals(kind, chosen.Name, StringComparison.OrdinalIgnoreCase);
        if (Q.Length == 0 && !browse) return;

        // One row more than the page shows tells whether there is a next page.
        var rows = index.Web(chosen.Kind, Q, rating, time.GetUtcNow().ToUnixTimeSeconds(), (PageNumber - 1) * PageSize, PageSize + 1);
        HasNext = rows.Count > PageSize && PageNumber < MaxPage;
        Hits = rows.Take(PageSize).ToList();
    }

    /// <summary>0 General for a visitor; staff 2; a resident their own setting, General when it can't be read.</summary>
    private async Task<int> MaxRatingAsync()
    {
        var staff = (await HttpContext.AuthenticateAsync(AuthSchemes.Admin)).Principal;
        if (staff is not null && StaffSignIn.RoleOf(staff) != StaffRole.None) return 2;

        var resident = (await HttpContext.AuthenticateAsync(AuthSchemes.Guest)).Principal;
        if (resident is null || GuestSignIn.Read(resident) is not { } who || TermsGate.MustAccept(HttpContext, who.Principal)) return 0;
        try
        {
            return Math.Clamp(await prefs.MaxRatingAsync(who.Principal, HttpContext.RequestAborted), 0, 2);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogWarning(e, "A resident's maturity setting could not be read; the search shows General only.");
            return 0;
        }
    }

    /// <summary>The row's <c>hop://</c> link, to whole metres in its region.</summary>
    public string TeleportOf(WebHit h) =>
        _teleport + Uri.EscapeDataString(h.RegionName)
        // A parcel that never had a landing point is sent as 0,0,0: the link then names the region alone, as the Featured page does.
        + (h.X == 0 && h.Y == 0 && h.Z == 0 ? "" : string.Create(CultureInfo.InvariantCulture, $"/{(int)h.X}/{(int)h.Y}/{(int)h.Z}"));

    /// <summary>The description cut at 200 characters (never in the middle of a surrogate pair).</summary>
    public static string Short(string text)
    {
        text = text.Trim();
        if (text.Length <= 200) return text;
        var cut = char.IsHighSurrogate(text[199]) ? 199 : 200;
        return text[..cut].TrimEnd() + "…";
    }

    /// <summary>This page's address with the choices and <paramref name="page"/>, for Previous, Next and the kind tabs.</summary>
    public string Link(int page, string? kind = null)
    {
        var parts = new List<string>();
        if (Q.Length > 0) parts.Add("q=" + Uri.EscapeDataString(Q));
        var k = kind ?? KindName;
        if (k != Kinds[0].Name) parts.Add("kind=" + k);
        if (page > 1) parts.Add("page=" + page.ToString(CultureInfo.InvariantCulture));
        return parts.Count == 0 ? "/search" : "/search?" + string.Join("&", parts);
    }
}
