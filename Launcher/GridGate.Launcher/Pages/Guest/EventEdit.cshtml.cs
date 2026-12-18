using System.Globalization;
using GridGate.Launcher.Core.Groups;
using GridGate.Launcher.Core.Search;
using GridGate.Launcher.Core.Settings;
using GridGate.Launcher.Guests;
using GridGate.Launcher.Search;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace GridGate.Launcher.Pages.Guest;

/// <summary>
/// The form to post an event, change one that has not ended, or start a new one from an old one (<c>?copy=</c>). Times are typed in
/// grid time. Everything is checked again on the server: the kind, the time, the length and the place come from the poster's list as
/// it is now, whatever the form says.
/// </summary>
public sealed class EventEditModel(IEventStore store, IGridGroups groups, EventReloads reloads, SearchIndex index,
    Func<LauncherSettings> settings, TimeProvider time, ILogger<EventEditModel> log, IStringLocalizer<ResidentText> t) : PageModel
{
    /// <summary>The viewer's event times and our start times come in steps of this many minutes.</summary>
    private const int StepMinutes = 15;

    [BindProperty] public string Title { get; set; } = "";
    [BindProperty] public string Description { get; set; } = "";
    [BindProperty] public string Kind { get; set; } = "";
    [BindProperty] public string Date { get; set; } = "";
    [BindProperty] public string Time { get; set; } = "18:00";
    [BindProperty] public int Hours { get; set; } = 1;
    [BindProperty] public int Minutes { get; set; }
    [BindProperty] public Guid? ParcelId { get; set; }

    /// <summary>The id of the event being changed, or null for a new one.</summary>
    public uint? EditingId { get; private set; }

    public IReadOnlyList<EventPlace> Places { get; private set; } = [];

    /// <summary>With more places than this, the form shows a box that narrows the list as the poster types.</summary>
    public const int PlaceFilterFrom = 50;

    /// <summary>The places, a group per region, in the order they were read (region name, then parcel name).</summary>
    public IEnumerable<IGrouping<(Guid Id, string Name), EventPlace>> PlacesByRegion => Places.GroupBy(p => (p.RegionId, p.RegionName));

    public IReadOnlyList<EventKind> Kinds { get; private set; } = [];

    /// <summary>The groups service could not be read, so only the poster's own parcels are listed.</summary>
    public bool GroupsDown { get; private set; }

    public string? Error { get; private set; }

    [TempData] public string? Notice { get; set; }

    /// <summary>The 15-minute steps of a day, "00:00" to "23:45".</summary>
    public static IEnumerable<string> TimeSteps { get; } =
        Enumerable.Range(0, 24 * 60 / StepMinutes).Select(i => TimeSpan.FromMinutes(i * StepMinutes).ToString(@"hh\:mm", CultureInfo.InvariantCulture)).ToList();

    /// <summary>True when the search database could not be reached: the page then says so, instead of failing.</summary>
    public bool Unavailable { get; private set; }

    public async Task<IActionResult> OnGetAsync(int? id, int? copy, CancellationToken ct)
    {
        try { return await GetCoreAsync(id, copy, ct); }
        catch (Exception e) when (SearchDown.Is(e) && !ct.IsCancellationRequested)
        {
            log.LogWarning(e, "The event form could not be prepared.");
            Unavailable = true;
            return Page();
        }
    }

    public async Task<IActionResult> OnPostAsync(int? id, CancellationToken ct)
    {
        try { return await PostCore(id, ct); }
        catch (Exception e) when (SearchDown.Is(e) && !ct.IsCancellationRequested)
        {
            log.LogWarning(e, "An event could not be saved.");
            Unavailable = true;
            return Page();
        }
    }

    /// <summary>
    /// Search catches up on a saved change at once; if that read fails the event is still saved, and the reload that runs every
    /// minute puts it in search, so the resident is not asked to save it again.
    /// </summary>
    private async Task ReloadAsync(CancellationToken ct)
    {
        try { await reloads.ReloadAsync(ct); }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            log.LogWarning(e, "Search could not be reloaded after an event was saved; the next scheduled reload will do it.");
        }
    }

    private async Task<IActionResult> GetCoreAsync(int? id, int? copy, CancellationToken ct)
    {
        if (GuestSignIn.Read(User) is not { } guest) return Challenge();
        Kinds = settings().Search.Kinds;
        await LoadPlacesAsync(guest.Principal, ct);
        var now = time.GetUtcNow();

        if (id is not null || copy is not null)
        {
            var wanted = id ?? copy!.Value;
            if (wanted <= 0 || await store.GetAsync((uint)wanted, ct) is not { } row || row.PosterId != guest.Principal || row.TakenDownBy is not null)
                return NotFound();
            // Only an event that is still coming up can be changed; the list says what became of the others.
            if (id is not null && (row.Cancelled || row.EndUtc <= now.ToUnixTimeSeconds())) return Redirect("/guest/events");
            Fill(row, copy is not null, now);
            if (id is not null) EditingId = row.Id;
            return Page();
        }

        var tomorrow = DateOnly.FromDateTime(GridTime.ToGrid(now).DateTime).AddDays(1);
        (Kind, Date, Time, Hours, Minutes) = (Kinds[0].Name, tomorrow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "18:00", 1, 0);
        ParcelId = Places.FirstOrDefault()?.ParcelId;
        return Page();
    }

    private async Task<IActionResult> PostCore(int? id, CancellationToken ct)
    {
        if (GuestSignIn.Read(User) is not { } guest) return Challenge();
        var me = guest.Principal;
        Kinds = settings().Search.Kinds;
        var now = time.GetUtcNow();

        EventRow? existing = null;
        if (id is not null)
        {
            if (id <= 0 || await store.GetAsync((uint)id.Value, ct) is not { } row || row.PosterId != me || row.TakenDownBy is not null) return NotFound();
            if (row.Cancelled || row.EndUtc <= now.ToUnixTimeSeconds()) return Redirect("/guest/events");
            existing = row;
            EditingId = row.Id;
        }
        await LoadPlacesAsync(me, ct);

        var text = EventText.Check(Title, Description);
        var kind = Kinds.FirstOrDefault(k => k.Name == Kind);
        var minutes = (long)Hours * 60 + Minutes;
        var start = Start();
        var place = ParcelId is { } p ? Places.FirstOrDefault(x => x.ParcelId == p) : null;

        string? error = null;
        if (!text.Ok) error = t[text.ErrorKey!].Value;
        else if (kind is null) error = t["Events.BadKind"].Value;
        else if (start is null) error = t[StartFailure].Value;
        else if (Hours < 0 || Minutes < 0 || minutes < EventLength.MinMinutes || minutes > EventLength.MaxMinutes) error = t["Events.LengthRange"].Value;
        // An event already under way may still be edited; its start is only checked when the poster moves it.
        else if (existing?.StartUtc != start.Value.ToUnixTimeSeconds() && start.Value < now) error = t["Events.StartPast"].Value;
        else if (existing?.StartUtc != start.Value.ToUnixTimeSeconds() && start.Value > now.AddYears(1)) error = t["Events.StartTooFar"].Value;
        else if (place is null || !index.IsOnline(place.RegionId)) error = t["Events.PlaceGone"].Value;
        else if (existing is null)
        {
            var limit = EventLimits.Of(settings());
            if (await store.UpcomingCountAsync(me, now.ToUnixTimeSeconds(), ct) >= limit) error = t["Events.LimitReached", limit].Value;
        }
        if (error is not null)
        {
            Error = error;
            return Page();
        }

        var row2 = new EventRow(existing?.Id ?? 0, me, text.Title, text.Description, kind!.Name, kind.Category, start!.Value.ToUnixTimeSeconds(), (int)minutes,
            place!.RegionId, place.ParcelId, place.ParcelName, place.X, place.Y, place.Z, existing?.PostedAt ?? 0, false, null, null);
        if (existing is null) await store.AddAsync(row2, ct);
        else if (!await store.UpdateAsync(row2, ct)) return NotFound();
        await ReloadAsync(ct);
        Notice = t["Events.Saved", text.Title];
        return Redirect("/guest/events");
    }

    // Why the typed date and time were not an instant (set by Start).
    private string StartFailure = "Events.BadTime";

    /// <summary>The instant the typed date and time (grid time, in steps of 15 minutes) mean; null, with <see cref="StartFailure"/> set, when they are not one.</summary>
    private DateTimeOffset? Start()
    {
        if (!DateOnly.TryParseExact(Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
            !TimeOnly.TryParseExact(Time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) || at.Minute % StepMinutes != 0)
        {
            StartFailure = "Events.BadTime";
            return null;
        }
        var start = GridTime.FromGrid(date, at);
        if (start is null) StartFailure = "Events.NoSuchTime";
        return start;
    }

    /// <summary>The places the poster may hold an event on now: their own parcels and their groups' land, on regions that are online.</summary>
    private async Task LoadPlacesAsync(Guid me, CancellationToken ct)
    {
        IReadOnlyList<Guid> land = [];
        try
        {
            land = await groups.LandGroupsOfAsync(me, ct);
        }
        catch (GroupsUnavailableException)
        {
            GroupsDown = true;
        }
        Places = (await store.PlacesAsync(me, land, ct)).Where(p => index.IsOnline(p.RegionId)).ToList();
    }

    /// <summary>
    /// Fills the form from an event. A copy is a week on at the same grid time of day, and more weeks on when that has passed
    /// (a copy of an event from weeks ago), so it starts still to come.
    /// </summary>
    private void Fill(EventRow row, bool weekLater, DateTimeOffset now)
    {
        var start = GridTime.ToGrid(DateTimeOffset.FromUnixTimeSeconds(row.StartUtc));
        var date = DateOnly.FromDateTime(start.DateTime);
        var at = new TimeOnly(start.Hour, start.Minute / StepMinutes * StepMinutes);
        if (weekLater)
        {
            var gridNow = GridTime.ToGrid(now).DateTime;
            do date = date.AddDays(7);
            while (date.ToDateTime(at) <= gridNow);
        }
        (Title, Description, Kind) = (row.Title, row.Description, row.Kind);
        Date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        Time = at.ToString("HH:mm", CultureInfo.InvariantCulture);
        (Hours, Minutes) = (row.Minutes / 60, row.Minutes % 60);
        ParcelId = row.ParcelId;
    }
}
