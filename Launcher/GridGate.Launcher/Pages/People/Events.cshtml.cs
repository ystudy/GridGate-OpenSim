using GridGate.Launcher.Core;
using GridGate.Launcher.Core.Database;
using GridGate.Launcher.Core.Logs;
using GridGate.Launcher.Core.OpenSim;
using GridGate.Launcher.Core.Search;
using GridGate.Launcher.Pages.Guest;
using GridGate.Launcher.Search;
using GridGate.Launcher.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace GridGate.Launcher.Pages.People;

/// <summary>One line of the staff events list: the event, who posted it, where, when in grid time, and what became of it.</summary>
public sealed record StaffEventLine(uint Id, string Title, string Poster, string Place, string When, string State, bool CanTakeDown);

/// <summary>
/// The events that have not ended (<c>/people/events</c>): everyone on staff can read the list, and the owner and admins can take an
/// event down with a reason. A taken-down event leaves search at once, the poster sees "Taken down by staff", and the audit log gets
/// <c>takedown-event</c>.
/// </summary>
public sealed class EventsModel(IEventStore store, IPeopleDirectory people, EventReloads reloads, AuditLog audit, TimeProvider time,
    ILogger<EventsModel> log) : PageModel
{
    public const int ReasonMax = 255;

    [BindProperty] public uint Id { get; set; }
    [BindProperty] public string Reason { get; set; } = "";

    public IReadOnlyList<StaffEventLine> Lines { get; private set; } = [];

    /// <summary>True when the search database could not be reached: the page then says so, instead of failing.</summary>
    public bool Unavailable { get; private set; }

    public string? Error { get; private set; }

    [TempData] public string? Notice { get; set; }

    public bool MayTakeDown => TakedownAccess.MayUse(User);

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        try { await LoadAsync(ct); }
        catch (Exception e) when (SearchDown.Is(e) && !ct.IsCancellationRequested)
        {
            log.LogWarning(e, "The staff events list could not be read.");
            Unavailable = true;
        }
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (!MayTakeDown) return StatusCode(StatusCodes.Status403Forbidden);
        try
        {
            var reason = (Reason ?? "").Trim();
            if (reason.Length == 0) return await RefuseAsync("Say why, in a few words.", ct);
            if (reason.Length > ReasonMax) return await RefuseAsync($"The reason can be at most {ReasonMax} characters.", ct);

            // Only a listed event can be taken down: an already taken-down one keeps its first name and reason.
            if (await store.GetAsync(Id, ct) is not { } row) return await RefuseAsync("There is no such event.", ct);
            if (!row.Listed) return await RefuseAsync("That event is already cancelled or taken down.", ct);

            var (who, _, _) = AuditActor.Of(User);
            if (!await store.TakeDownAsync(row.Id, LogText.Clean(who, 80), reason, ct))
                return await RefuseAsync("That event is already cancelled or taken down.", ct);
            // "Name: ..." as other entries about a person, so it shows in the poster's history; their id when the name can't be read.
            string? poster;
            try { poster = await FullNameAsync(row.PosterId, ct); }
            catch (PeopleDirectoryUnavailableException) { poster = null; }
            poster ??= row.PosterId.ToString();
            audit.Write(User, HttpContext.Connection.RemoteIpAddress?.ToString(), "takedown-event",
                $"{LogText.Clean(poster, 80)}: event {row.Id} \"{LogText.Clean(row.Title, 60)}\"", LogText.Clean(reason, ReasonMax));
            await ReloadAsync(ct);
            Notice = $"\"{row.Title}\" is taken down.";
            return Redirect("/people/events");
        }
        catch (Exception e) when (SearchDown.Is(e) && !ct.IsCancellationRequested)
        {
            log.LogWarning(e, "An event could not be taken down.");
            Unavailable = true;
            return Page();
        }
    }

    private async Task<IActionResult> RefuseAsync(string message, CancellationToken ct)
    {
        Error = message;
        await LoadAsync(ct);
        return Page();
    }

    /// <summary>The event is taken down once the row says so; if search can't be reloaded now, the reload that runs every minute does it.</summary>
    private async Task ReloadAsync(CancellationToken ct)
    {
        try { await reloads.ReloadAsync(ct); }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            log.LogWarning(e, "Search could not be reloaded after an event was taken down; the next scheduled reload will do it.");
        }
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        var rows = (await store.AllNotPurgedAsync(ct)).Where(r => r.EndUtc > now).OrderBy(r => r.StartUtc).ThenBy(r => r.Id).ToList();
        var names = new Dictionary<Guid, string>();
        var peopleDown = false;
        foreach (var poster in rows.Select(r => r.PosterId).Distinct())
        {
            // Once the people database fails, the rest are not asked: each try would wait for it again.
            if (!peopleDown)
            {
                try
                {
                    names[poster] = await FullNameAsync(poster, ct) ?? "(no longer a resident)";
                    continue;
                }
                catch (PeopleDirectoryUnavailableException) { peopleDown = true; }
            }
            names[poster] = "(name unavailable)";
        }
        var may = MayTakeDown;
        Lines = [.. rows.Select(r => new StaffEventLine(r.Id, r.Title, names[r.PosterId], r.ParcelName,
            GridTime.ToGrid(DateTimeOffset.FromUnixTimeSeconds(r.StartUtc)).ToString("ddd d MMM yyyy HH:mm", System.Globalization.CultureInfo.InvariantCulture)
                + $", {r.Minutes} min",
            r.TakenDownBy is not null ? $"Taken down by {r.TakenDownBy}: {r.TakenDownReason}" : r.Cancelled ? "Cancelled by the poster" : "Listed",
            may && r.Listed))];
    }

    /// <summary>The resident's "First Last", or null when there is no such account; throws when the people database can't be asked.</summary>
    private async Task<string?> FullNameAsync(Guid principal, CancellationToken ct) => (await people.GetAsync(principal, ct))?.Account.FullName();
}
