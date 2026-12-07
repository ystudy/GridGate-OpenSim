using GridGate.Launcher.Core.Grid;
using GridGate.Launcher.Core.Logs;
using GridGate.Launcher.Core.Money;
using GridGate.Launcher.Core.Security;
using GridGate.Launcher.Core.Settings;
using GridGate.Launcher.Endpoints;
using GridGate.Launcher.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace GridGate.Launcher.Pages.Advanced;

/// <summary>
/// A Region Server's money (<c>/advanced/money</c>; money design §7.7, money plan 3): the mode its Grid Asset Server
/// publishes, and the Gloebit app (pairing is on <c>/advanced/pairing</c>). Region Servers only; admins only (the
/// Advanced folder's rule), and only the owner saves the Gloebit app, and only with a current two-factor code of theirs (kept on this
/// computer, so the grid's staff can't reset it) in the same form. The code and the key are never shown or audited.
/// </summary>
public sealed class MoneyModel(IGridController grid, MoneyGate gate, AuditLog audit, RegionActions regions,
    TwoFactorStore twoFactor, LoginThrottle throttle, ILogger<MoneyModel> log) : PageModel
{
    public MoneyMode GridMode { get; private set; }

    /// <summary>The grid runs Gloebit: this Region Server enters its own Gloebit app instead of pairing (money plan 4).</summary>
    public bool Gloebit { get; private set; }
    public GloebitSettings? App { get; private set; }

    /// <summary>Only this computer's owner saves its Gloebit app (money design §9.1).</summary>
    public bool IsOwner => StaffSignIn.RoleOf(User) == StaffRole.Owner;

    /// <summary>The owner has two-factor on here; saving the Gloebit app needs a code from it.</summary>
    public bool TwoFactorOn { get; private set; }

    /// <summary>Why two-factor can't be asked for, when it can't: it isn't on, or this computer's two-factor file can't be read.</summary>
    public OwnerCodeResult TwoFactorStatus { get; private set; }
    public string? Error { get; private set; }
    public string? Notice { get; private set; }

    public string ModeText => GridMode switch
    {
        MoneyMode.Play => "The grid's money is Play coins.",
        MoneyMode.Real => "The grid's money is real coins.",
        MoneyMode.Gloebit => "The grid uses Gloebit.",
        _ => "The grid's money is off.",
    };

    public IActionResult OnGet() => Show() ? Page() : NotFound();

    public IActionResult OnPostGloebit(string? environment, string? key, string? secret, string? ownerName, string? ownerEmail, string? twoFactorCode)
    {
        if (!Show()) return NotFound();
        // Residents' dollars go through this app: only this computer's owner sets it.
        if (!IsOwner)
        {
            audit.Write(User, Ip, "money-gloebit", "money", "refused: the owner's");
            return StatusCode(StatusCodes.Status403Forbidden);
        }
        if (!Gloebit)
        {
            Error = "The grid doesn't use Gloebit.";
            return Page();
        }
        // The owner on a Region Server is a grid account, which the Grid Asset Server's admins can reset: so a current two-factor code
        // of this computer's own is needed too.
        if (OwnerCodeStep.CanAsk(twoFactor, User) is var asked and not OwnerCodeResult.Ok)
        {
            audit.Write(User, Ip, "money-gloebit", "money", OwnerCodeStep.AuditResult(asked));
            Error = OwnerCodeStep.Words(asked);
            Show();
            return Page();
        }
        (var app, Error) = GridGate.Launcher.Money.MoneyPageRules.GloebitFromForm(grid.CurrentSettings().Money.Gloebit, environment, key, secret, ownerName, ownerEmail);
        if (Error is null)
        {
            // Checked after the form, so a mistyped form doesn't use up a code.
            var code = OwnerCodeStep.Check(twoFactor, throttle, log, User, HttpContext.Connection.RemoteIpAddress, twoFactorCode);
            if (code != OwnerCodeResult.Ok)
            {
                audit.Write(User, Ip, "money-gloebit", "money", OwnerCodeStep.AuditResult(code));
                Error = OwnerCodeStep.Words(code);
                Show();
                return Page();
            }
            grid.UpdateSettings(s => s with { Money = s.Money with { Gloebit = app } }, writeConfig: true);
            GloebitAppNotice.Saved(audit, User, Ip, app!.Key);
            // Gloebit's module reads its app when its region program starts: the running ones restart now.
            Notice = regions.RestartRunning("Gloebit app saved").Count == 0
                ? "Saved. This server's regions start Gloebit when they start."
                : "Saved. Restarting this server's regions so they start Gloebit. This takes a few minutes, and anyone in them is disconnected.";
        }
        audit.Write(User, Ip, "money-gloebit", "money", Error is null ? "ok" : "refused");
        Show();
        return Page();
    }

    private string? Ip => HttpContext.Connection.RemoteIpAddress?.ToString();

    /// <summary>Fills the page from the settings; false on any plan but Region Server.</summary>
    private bool Show()
    {
        var s = grid.CurrentSettings();
        if (s.Plan != OwnerPlan.RegionServer) return false;
        GridMode = gate.Effective();
        Gloebit = GridMode == MoneyMode.Gloebit;
        App = s.Money.Gloebit;
        TwoFactorStatus = OwnerCodeStep.CanAsk(twoFactor, User);
        TwoFactorOn = TwoFactorStatus == OwnerCodeResult.Ok;
        return true;
    }
}
