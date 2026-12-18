using GridGate.Launcher.Core;
using GridGate.Launcher.Core.Grid;
using GridGate.Launcher.Core.Security;
using GridGate.Launcher.Core.Logs;
using GridGate.Launcher.Core.Money;
using GridGate.Launcher.Core.Settings;
using GridGate.Launcher.Money;
using GridGate.Launcher.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using RegionState = GridGate.Launcher.Core.Money.RegionState;
using RegionStatus = GridGate.Launcher.Core.Money.RegionStatus;

namespace GridGate.Launcher.Pages.RegionServers;

/// <summary>
/// The grid's Region Servers (<c>/region-servers</c>; search plan 2): a pairing code to hand to a Region Server, the servers
/// paired now, and the regions waiting for the owner (confirm, or approve a move). Shown on a Grid Asset Server whatever
/// its money mode, while the link to Region Servers runs. Admins only (the default rule for pages outside the staff folders);
/// confirming a server's waiting regions and settling a moved region are the owner's. Every change is audited.
/// </summary>
public sealed class IndexModel(IGridController grid, MoneyGate gate, MoneyStatus status, AuditLog audit, MoneyPairing pairing, IMoneyRegions regions,
    IMoneyAlerts alerts) : PageModel
{
    /// <summary>The settings the page was drawn from: names of servers and regions.</summary>
    public LauncherSettings Current { get; private set; } = null!;

    /// <summary>Only the owner confirms a server's waiting regions and settles a moved region.</summary>
    public bool IsOwner { get; private set; }

    /// <summary>The grid's money is on, so the servers' money status means something.</summary>
    public bool MoneyOn { get; private set; }

    /// <summary>The link to Region Servers runs in this run of GridGate.</summary>
    public bool LinkRunning { get; private set; }

    public IReadOnlyList<PairedServer> Servers { get; private set; } = [];
    public DateTimeOffset? PairingUntil { get; private set; }

    /// <summary>A pairing code just made: shown once, on this answer only.</summary>
    public string? NewCode { get; private set; }

    /// <summary>Every region Robust lists, with its pairing state; the page shows the waiting and moved ones.</summary>
    public IReadOnlyList<RegionState> Regions { get; private set; } = [];
    public bool RegionsDown { get; private set; }

    /// <summary>Each key's last health call.</summary>
    public IReadOnlyDictionary<string, KeyHeard> KeysHeard { get; private set; } = new Dictionary<string, KeyHeard>();

    public string? Error { get; private set; }
    public string? Notice { get; private set; }

    public bool CanChange => Admin;

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (grid.CurrentSettings().Plan != OwnerPlan.GridAsset) return NotFound();
        if (!status.ServiceRunning) Error = NotRunning;
        await ShowAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostPairingCodeAsync(CancellationToken ct)
    {
        if (!Admin) return StatusCode(StatusCodes.Status403Forbidden);
        if (!await GuardAsync(ct)) return Page();
        var (code, _) = pairing.Issue();
        NewCode = PairingCode.Show(code);
        audit.Write(User, Ip, "money-pairing-code", "money", "ok");
        await ShowAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostPairingCancelAsync(CancellationToken ct)
    {
        if (!Admin) return StatusCode(StatusCodes.Status403Forbidden);
        if (!await GuardAsync(ct)) return Page();
        pairing.Cancel();
        audit.Write(User, Ip, "money-pairing-cancel", "money", "ok");
        Notice = "The pairing code was cancelled.";
        await ShowAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostRemoveServerAsync(Guid server, CancellationToken ct)
    {
        if (!Admin) return StatusCode(StatusCodes.Status403Forbidden);
        if (!await GuardAsync(ct)) return Page();
        var gone = grid.CurrentSettings().Money.PairedServers?.FirstOrDefault(p => p.Id == server);
        if (gone is null)
        {
            Error = "That Region Server isn't paired.";
        }
        else
        {
            grid.UpdateSettings(s => s with { Money = s.Money with { PairedServers = (s.Money.PairedServers ?? []).Where(p => p.Id != server).ToList() } },
                writeConfig: false);
            audit.Write(User, Ip, "money-pairing-remove", LogText.Clean(gone.Host), "ok");
            // Its pins stay: a region of it that another server lists shows as a move for the owner to decide.
            Notice = "Removed. Its key no longer works: its regions stop updating the grid's search, and can't take payments, until it's paired again.";
        }
        await ShowAsync(ct);
        return Page();
    }

    /// <summary>
    /// Approves a moved region: it is pinned to the Region Server Robust now lists it at, and its move notice is
    /// cleared. Owner only; audited.
    /// </summary>
    public async Task<IActionResult> OnPostApproveMoveAsync(Guid region, Guid server, CancellationToken ct)
    {
        if (!Owner) return StatusCode(StatusCodes.Status403Forbidden);
        if (!await GuardAsync(ct)) return Page();
        var s = grid.CurrentSettings();
        try
        {
            var to = s.Money.PairedServers?.FirstOrDefault(p => p.Id == server);
            var moved = to is null ? null : await MovedAsync(s, region, ct);
            if (to is null || moved is null || moved.KeyId != MoneyVerifyText.KeyOf(to))
            {
                Error = "That region isn't waiting for a move to that Region Server any more.";
            }
            else
            {
                await regions.ApproveMoveAsync(region, server, ct);
                // The approval is audited as soon as the pin moved, whatever follows.
                audit.Write(User, Ip, "money-region-move", LogText.Clean(moved.Name), "approved");
                Notice = $"Approved: {moved.Name} now belongs to the {MoneyVerifyText.ServerName(to)}. Money works there once its module checks in.";
                try
                {
                    await ClearMovedAsync(region, ct);
                }
                catch (MoneyUnavailableException)
                {
                    Notice += " Its move notice couldn't be cleared: clear it under Alerts on the Money page later.";
                }
            }
        }
        catch (MoneyUnavailableException)
        {
            Error = MoneyPageRules.Words(MoneyOutcome.Unavailable);
        }
        await ShowAsync(ct);
        return Page();
    }

    /// <summary>
    /// Confirms the regions that were already listed at a Region Server when it paired: from now on its key covers them
    /// for payments. Owner only; audited.
    /// </summary>
    public async Task<IActionResult> OnPostConfirmRegionsAsync(Guid server, CancellationToken ct)
    {
        if (!Owner) return StatusCode(StatusCodes.Status403Forbidden);
        if (!await GuardAsync(ct)) return Page();
        try
        {
            var settings = grid.CurrentSettings();
            var paired = settings.Money.PairedServers?.FirstOrDefault(p => p.Id == server);
            var own = settings.Regions.Select(r => r.Uuid).ToHashSet();
            int toPort(PairedServer p) => RegionKeyRing.NextFirstPort(settings.Money.PairedServers!, p);
            if (paired is null)
            {
                Error = "That Region Server isn't paired.";
            }
            else if ((await regions.WaitingAsync(paired, paired.FirstPort, toPort(paired), own, ct)).Count == 0)
            {
                Error = "No region is waiting for you to confirm at that Region Server.";
            }
            else
            {
                var confirmed = await regions.ConfirmWaitingAsync(paired, paired.FirstPort, toPort(paired), own, ct);
                audit.Write(User, Ip, "money-region-confirm", LogText.Clean(paired.Host), confirmed == 1 ? "1 region" : $"{confirmed} regions");
                Notice = $"Confirmed: {(confirmed == 1 ? "its region now belongs" : $"its {confirmed} regions now belong")} to the {MoneyVerifyText.ServerName(paired)}. Money works there once its module checks in.";
            }
        }
        catch (MoneyUnavailableException)
        {
            Error = MoneyPageRules.Words(MoneyOutcome.Unavailable);
        }
        await ShowAsync(ct);
        return Page();
    }

    /// <summary>
    /// Keeps a moved region off: no pin changes, so money comes back if the server it belongs to registers
    /// it again. Clears its move notice, which comes back at most once a day while the other server lists it. Owner only; audited.
    /// </summary>
    public async Task<IActionResult> OnPostKeepOffAsync(Guid region, CancellationToken ct)
    {
        if (!Owner) return StatusCode(StatusCodes.Status403Forbidden);
        if (!await GuardAsync(ct)) return Page();
        try
        {
            if (await MovedAsync(grid.CurrentSettings(), region, ct) is not { } moved)
            {
                Error = "That region isn't waiting for a move any more.";
            }
            else
            {
                await ClearMovedAsync(region, ct);
                audit.Write(User, Ip, "money-region-move", LogText.Clean(moved.Name), "kept off");
                Notice = $"Kept off: money stays off in {moved.Name}. It comes back if the server it belongs to registers it again.";
            }
        }
        catch (MoneyUnavailableException)
        {
            Error = MoneyPageRules.Words(MoneyOutcome.Unavailable);
        }
        await ShowAsync(ct);
        return Page();
    }

    private const string NotRunning = "The link to Region Servers isn't running; see the launcher log.";

    /// <summary><paramref name="region"/>'s state when Robust lists it as moved, else null.</summary>
    private async Task<RegionState?> MovedAsync(LauncherSettings s, Guid region, CancellationToken ct) =>
        (await regions.AllAsync(s, ct)).FirstOrDefault(r => r.RegionId == region && r.Status == RegionStatus.Moved);

    private async Task ClearMovedAsync(Guid region, CancellationToken ct)
    {
        foreach (var a in (await alerts.OpenAsync(ct)).Where(a => a.Kind == AlertKind.RegionMoved && a.RegionId == region))
            await alerts.ClearAsync(a.Id, StaffName, ct);
    }

    /// <summary>A Grid Asset Server whose link to Region Servers runs; else says why not and shows the page as it is.</summary>
    private async Task<bool> GuardAsync(CancellationToken ct)
    {
        if (grid.CurrentSettings().Plan != OwnerPlan.GridAsset) Error = "Region Servers pair only with a Grid Asset Server.";
        else if (!status.ServiceRunning) Error = NotRunning;
        else return true;
        await ShowAsync(ct);
        return false;
    }

    private bool Admin => StaffSignIn.RoleOf(User) >= StaffRole.Admin;

    private bool Owner => StaffSignIn.RoleOf(User) == StaffRole.Owner;

    private string? Ip => HttpContext.Connection.RemoteIpAddress?.ToString();

    private string StaffName => User.Identity?.Name ?? "staff";

    private async Task ShowAsync(CancellationToken ct)
    {
        var current = grid.CurrentSettings();
        Current = current;
        IsOwner = Owner;
        MoneyOn = gate.ServiceHere;
        LinkRunning = status.ServiceRunning;
        Servers = current.Money.PairedServers ?? [];
        PairingUntil = pairing.PendingUntil;
        if (current.Plan != OwnerPlan.GridAsset || !LinkRunning) return;
        try
        {
            Regions = await regions.AllAsync(current, ct);
            KeysHeard = await regions.KeysAsync(ct);
        }
        catch (MoneyUnavailableException)
        {
            RegionsDown = true;
        }
    }
}
