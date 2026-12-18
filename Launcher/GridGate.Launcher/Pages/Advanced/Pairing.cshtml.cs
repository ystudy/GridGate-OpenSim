using GridGate.Launcher.Core.Grid;
using GridGate.Launcher.Core.Logs;
using GridGate.Launcher.Core.Money;
using GridGate.Launcher.Core.Settings;
using GridGate.Launcher.Endpoints;
using GridGate.Launcher.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace GridGate.Launcher.Pages.Advanced;

/// <summary>
/// A Region Server's pairing (<c>/advanced/pairing</c>; search plan 2): pairing with its Grid Asset Server's link by a
/// one-time code, whatever the grid's money mode, so the grid can list this server's regions in search and, when its
/// money is on, take payments. Region Servers only; admins only (the Advanced folder's rule). The code and the key are
/// never shown or audited.
/// </summary>
public sealed class PairingModel(IGridController grid, IMoneyPairClient pair, AuditLog audit, RegionActions regions) : PageModel
{
    public enum PairState { NotPaired, Paired, CertificateChanged }

    [BindProperty] public string? Code { get; set; }

    public PairState State { get; private set; }
    public DateTimeOffset? PairedAt { get; private set; }
    public string? Error { get; private set; }
    public string? Notice { get; private set; }

    public IActionResult OnGet() => Show() ? Page() : NotFound();

    public async Task<IActionResult> OnPostPairAsync(CancellationToken ct)
    {
        if (!Show()) return NotFound();
        var outcome = await pair.PairAsync(grid.CurrentSettings(), Code ?? "", ct);
        // The join may have been pointed at another Grid Asset Server while pairing ran (another tab): then neither the
        // pairing nor what was read belongs to it.
        if (outcome.Pairing is { } moved && !string.Equals(grid.CurrentSettings().Join?.Host, moved.GridHost, StringComparison.OrdinalIgnoreCase))
        {
            audit.Write(User, Ip, "money-pair", "money", "refused");
            Error = "The Grid Asset Server changed while pairing. Pair again.";
            Show();
            return Page();
        }
        if (outcome.Pairing is { } pairing)
        {
            // With the grid information pairing just read: the saved join is only refreshed when the grid service starts.
            grid.UpdateSettings(s => s with
            {
                Money = s.Money with { Pairing = pairing },
                Join = outcome.Grid is { } fresh && s.Join is { } current && current.Host == fresh.Host && current.PublicPort == fresh.PublicPort
                    ? fresh with { Host = current.Host, PublicPort = current.PublicPort }
                    : s.Join,
                GridName = outcome.Grid is { } named && s.Join is { } here && here.Host == named.Host ? named.GridName : s.GridName,
            }, writeConfig: true);
            audit.Write(User, Ip, "money-pair", "money", "ok");
            // A region program reads its key only when it starts: the running ones restart now, so payments work without
            // a step the owner could miss.
            Notice = regions.RestartRunning("money pairing").Count == 0
                ? "Paired. This server's regions are listed in the grid's search once they start, and take payments when the grid's money is on."
                : "Paired. Restarting this server's regions so the grid lists them in its search, and they take payments when the grid's money is on. This takes a few minutes, and anyone in them is disconnected.";
        }
        else
        {
            audit.Write(User, Ip, "money-pair", "money", "refused");
            Error = outcome.Error;
        }
        Show();
        return Page();
    }

    public async Task<IActionResult> OnPostCheckAsync(CancellationToken ct)
    {
        if (!Show()) return NotFound();
        var health = await pair.CheckAsync(grid.CurrentSettings(), ct);
        var words = health switch
        {
            PairingHealth.Ok => "The grid accepts this server's key.",
            PairingHealth.Refused => "The grid no longer accepts this server's key. Pair again.",
            PairingHealth.CertificateChanged => "The grid's certificate changed: pair again.",
            PairingHealth.NotPaired => "This server isn't paired.",
            PairingHealth.SomeRegions => "The grid has confirmed only some of this server's regions. If the others are running, they're in the grid's search already; the grid's owner confirms them on its Region Servers page, which payments need. If the owner has confirmed them, pair again so the grid knows this server's ports.",
            PairingHealth.NoRegions => "The grid accepts this server's key but hasn't confirmed any of its regions. If they're running, they're in the grid's search already; the grid's owner confirms them on its Region Servers page, which payments need. If the owner has confirmed them, check that this computer's address and first region port haven't changed since pairing.",
            _ => "Couldn't reach the grid. Is the Grid Asset Server running?",
        };
        Show();
        if (health == PairingHealth.Ok) Notice = words;
        else Error = words;
        return Page();
    }

    public IActionResult OnPostUnpair()
    {
        if (!Show()) return NotFound();
        grid.UpdateSettings(s => s with { Money = s.Money with { Pairing = null } }, writeConfig: true);
        audit.Write(User, Ip, "money-unpair", "money", "ok");
        // The running region programs still hold the key until they restart.
        Notice = regions.RestartRunning("money unpairing").Count == 0
            ? "Unpaired; remove it on the Grid Asset Server's Region Servers page too, so its key ends there."
            : "Unpaired. Restarting this server's regions so they stop using its key; remove it on the Grid Asset Server's Region Servers page too, so its key ends there.";
        Show();
        return Page();
    }

    private string? Ip => HttpContext.Connection.RemoteIpAddress?.ToString();

    /// <summary>Fills the page from the settings; false on any plan but Region Server.</summary>
    private bool Show()
    {
        var s = grid.CurrentSettings();
        if (s.Plan != OwnerPlan.RegionServer) return false;
        var p = s.Money.Pairing;
        PairedAt = p?.PairedAt;
        State = p is null || s.Join is not { } join || !string.Equals(p.GridHost, join.Host, StringComparison.OrdinalIgnoreCase) ? PairState.NotPaired
            : join.MoneyFingerprint is { } published && !string.Equals(published, p.Fingerprint, StringComparison.OrdinalIgnoreCase) ? PairState.CertificateChanged
            : PairState.Paired;
        return true;
    }
}
