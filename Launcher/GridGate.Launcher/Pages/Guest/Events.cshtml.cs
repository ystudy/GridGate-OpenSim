using GridGate.Launcher.Core.Search;
using GridGate.Launcher.Core.Settings;
using GridGate.Launcher.Guests;
using GridGate.Launcher.Search;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace GridGate.Launcher.Pages.Guest;

/// <summary>One line of the poster's list. <see cref="State"/> is already in the page's language.</summary>
public sealed record MyEventRow(uint Id, string Title, string Kind, DateTimeOffset Start, DateTimeOffset End, string Place, string State,
    bool Editable, bool Copyable);

/// <summary>
/// A resident's own events: what is coming up, and what ended in the last 30 days, with cancel and copy forward. Everything is
/// the poster's own: another person's event id is a 404, whatever the form said.
/// </summary>
public sealed class MyEventsModel(IEventStore store, EventReloads reloads, Func<LauncherSettings> settings, TimeProvider time, ILogger<MyEventsModel> log,
    IStringLocalizer<ResidentText> t) : PageModel
{
    /// <summary>How long the poster's list keeps an event after it ended: until search maintenance deletes it.</summary>
    public static readonly TimeSpan KeepEnded = SearchMaintenance.KeepEvents;

    public IReadOnlyList<MyEventRow> Upcoming { get; private set; } = [];
    public IReadOnlyList<MyEventRow> Ended { get; private set; } = [];

    /// <summary>How many listed events have not ended, and how many a resident may have.</summary>
    public int UpcomingCount { get; private set; }
    public int Limit { get; private set; }

    /// <summary>The search database could not be read, so the list is not shown.</summary>
    public bool Unavailable { get; private set; }

    [TempData] public string? Notice { get; set; }

    /// <summary>Why the last cancel or copy did not happen, shown as an error.</summary>
    [TempData] public string? Problem { get; set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (GuestSignIn.Read(User) is not { } guest) return Challenge();
        var now = time.GetUtcNow();
        IReadOnlyList<EventRow> rows;
        Limit = EventLimits.Of(settings());
        try { rows = await store.ByPosterAsync(guest.Principal, ct); }
        catch (Exception e) when (SearchDown.Is(e) && !ct.IsCancellationRequested)
        {
            log.LogWarning(e, "The events list could not be read.");
            Unavailable = true;
            return Page();
        }
        UpcomingCount = rows.Count(r => r.Listed && r.EndUtc > now.ToUnixTimeSeconds());

        MyEventRow Line(EventRow r)
        {
            var ended = r.EndUtc <= now.ToUnixTimeSeconds();
            var state = r.TakenDownBy is not null ? t["Events.StateTakenDown"].Value
                : r.Cancelled ? t["Events.StateCancelled"].Value
                : ended ? t["Events.StateEnded"].Value
                : t["Events.StateListed"].Value;
            return new MyEventRow(r.Id, r.Title, r.Kind, DateTimeOffset.FromUnixTimeSeconds(r.StartUtc), DateTimeOffset.FromUnixTimeSeconds(r.EndUtc),
                r.ParcelName, state, r.Listed && !ended, r.TakenDownBy is null);
        }

        var cutoff = now.Subtract(KeepEnded).ToUnixTimeSeconds();
        Upcoming = rows.Where(r => r.EndUtc > now.ToUnixTimeSeconds()).OrderBy(r => r.StartUtc).ThenBy(r => r.Id).Select(Line).ToList();
        Ended = rows.Where(r => r.EndUtc <= now.ToUnixTimeSeconds() && r.EndUtc >= cutoff).OrderByDescending(r => r.StartUtc).ThenBy(r => r.Id).Select(Line).ToList();
        return Page();
    }

    public async Task<IActionResult> OnPostCancelAsync(uint id, CancellationToken ct)
    {
        if (GuestSignIn.Read(User) is not { } guest) return Challenge();
        try
        {
            if (await store.GetAsync(id, ct) is not { } row || row.PosterId != guest.Principal || row.TakenDownBy is not null) return NotFound();
            if (await store.CancelAsync(id, guest.Principal, ct))
            {
                await ReloadAsync(ct);
                Notice = t["Events.Cancelled", row.Title];
            }
        }
        catch (Exception e) when (SearchDown.Is(e) && !ct.IsCancellationRequested)
        {
            log.LogWarning(e, "An event could not be cancelled.");
            Problem = t["Events.Unavailable"];
        }
        return Redirect("/guest/events");
    }

    /// <summary>Copy forward: the edit form, filled with the same details a week later and not saved.</summary>
    public async Task<IActionResult> OnPostCopyAsync(uint id, CancellationToken ct)
    {
        if (GuestSignIn.Read(User) is not { } guest) return Challenge();
        try
        {
            if (await store.GetAsync(id, ct) is not { } row || row.PosterId != guest.Principal || row.TakenDownBy is not null) return NotFound();
        }
        catch (Exception e) when (SearchDown.Is(e) && !ct.IsCancellationRequested)
        {
            log.LogWarning(e, "An event could not be read to copy.");
            Problem = t["Events.Unavailable"];
            return Redirect("/guest/events");
        }
        return Redirect("/guest/events/edit?copy=" + id);
    }

    /// <summary>
    /// Search catches up on a saved change at once; if that read fails the change is still saved, and the reload that runs every
    /// minute puts it in search, so the resident is not told it failed.
    /// </summary>
    private async Task ReloadAsync(CancellationToken ct)
    {
        try { await reloads.ReloadAsync(ct); }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            log.LogWarning(e, "Search could not be reloaded after an event changed; the next scheduled reload will do it.");
        }
    }
}

/// <summary>The most upcoming events one resident may have.</summary>
public static class EventLimits
{
    /// <summary>The setting, or 10 when it is below 1.</summary>
    public static int Of(LauncherSettings s) => s.Search.EventLimit < 1 ? 10 : s.Search.EventLimit;
}

/// <summary>Tells "the search database can't be reached" from a bug: a database or timeout failure, never a cancelled request.</summary>
public static class SearchDown
{
    public static bool Is(Exception e) => e is MySqlConnector.MySqlException or TimeoutException or System.Net.Sockets.SocketException or IOException;
}
