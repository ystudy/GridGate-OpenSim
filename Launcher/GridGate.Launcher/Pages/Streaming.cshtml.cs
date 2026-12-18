using System.Security.Claims;
using GridGate.Launcher.Core.Settings;
using GridGate.Launcher.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace GridGate.Launcher.Pages;

/// <summary>A stream host the page links to: its name, its site, and the key of its one-line description.</summary>
public sealed record StreamHost(string Name, string Url, string Key);

/// <summary>
/// The public Music streams page: how music streams reach a parcel, how to listen, how a DJ streams their own music, and links
/// to stream hosts. Open to every address (<c>AdminNetworkFilter</c>); not there on a Region Server or a Connected Server
/// (<c>GuestSideOnly</c>).
/// </summary>
public sealed class StreamingModel(Func<LauncherSettings> settings) : PageModel
{
    /// <summary>
    /// Hosts that rent SHOUTcast and Icecast streams, first six of the owner's list (2026-12-04). GridGate has no ties to any
    /// of them; the page says so.
    /// </summary>
    public static readonly IReadOnlyList<StreamHost> Hosts =
    [
        new("Shoutcast Net", "https://www.shoutcastnet.com/", "Streaming.HostShoutcastNet"),
        new("YesStreaming", "https://www.yesstreaming.com/", "Streaming.HostYesStreaming"),
        new("ShoutCheap", "https://www.shoutcheap.com/", "Streaming.HostShoutCheap"),
        new("Streamerr", "https://streamerr.co/", "Streaming.HostStreamerr"),
        new("Ucartz", "https://www.ucartz.com/shoutcast-hosting", "Streaming.HostUcartz"),
        new("Gecko Host", "https://geckohost.nz/internet-radio/unlimited-icecast/", "Streaming.HostGeckoHost"),
    ];

    public string GridName { get; private set; } = "";

    public async Task OnGetAsync()
    {
        GridName = settings().GridName;
        // Forms in this page's frame (the top bar's sign-out) post to pages that see the guest cookie's user (or nobody), never
        // the staff one, so the page takes that same user first, as the front page does.
        var guest = await HttpContext.AuthenticateAsync(AuthSchemes.Guest);
        HttpContext.User = guest.Succeeded ? guest.Principal! : new ClaimsPrincipal(new ClaimsIdentity());
    }
}
