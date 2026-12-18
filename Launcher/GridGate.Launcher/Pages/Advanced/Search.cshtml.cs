using System.Globalization;
using GridGate.Launcher.Core;
using GridGate.Launcher.Core.Grid;
using GridGate.Launcher.Core.Logs;
using GridGate.Launcher.Core.Plans;
using GridGate.Launcher.Core.Search;
using GridGate.Launcher.Core.Settings;
using GridGate.Launcher.Search;
using GridGate.Launcher.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace GridGate.Launcher.Pages.Advanced;

/// <summary>
/// The Search settings (<c>/advanced/search</c>; search plan 4): the kinds an event can have and how many upcoming events a
/// resident may have, and a card on what search holds and which regions send to it. Owner and Admin (the Advanced folder's
/// rule); only where this computer runs Robust, since the index lives there. A save goes through the launcher's settings update;
/// it never rewrites events (they keep the kind they were saved with, and the category name they show comes from the viewer category).
/// </summary>
public sealed class SearchModel(IGridController grid, SearchIndex index, ISearchStore store, SearchFeedStats feedStats,
    AuditLog audit, TimeProvider time, ILogger<SearchModel> log) : PageModel
{
    /// <summary>Blank rows offered under the kinds for adding more.</summary>
    public const int BlankRows = 3;

    /// <summary>One row of the kinds list as the form sends it. <paramref name="Was"/> is the name the row had when the page was made.</summary>
    public sealed class KindRow
    {
        public string? Name { get; set; }
        public int Category { get; set; } = 29;
        public string? Was { get; set; }
        public bool Remove { get; set; }
    }

    /// <summary>A region and when its copy last arrived.</summary>
    public sealed record SendingRegion(string Name, DateTimeOffset? LastSend);

    [BindProperty] public List<KindRow> Rows { get; set; } = [];
    [BindProperty] public int? Limit { get; set; } = 10;

    public string? Error { get; private set; }
    public string? Notice { get; private set; }

    public SearchCounts Counts { get; private set; } = new(0, 0, 0, 0, 0);
    public IReadOnlyList<SendingRegion> Sending { get; private set; } = [];
    public IReadOnlyList<string> NotSending { get; private set; } = [];

    /// <summary>False when the store could not be read for the last send times.</summary>
    public bool SendTimesKnown { get; private set; } = true;

    public bool IsGridAsset { get; private set; }
    public IReadOnlyDictionary<string, int> Refused { get; private set; } = new Dictionary<string, int>();
    public DateTimeOffset? LastRefused { get; private set; }

    public IReadOnlyList<(int Id, string Name)> Categories => ViewerEventCategories.All;

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        var s = grid.CurrentSettings();
        if (!PlanCatalog.RunsRobust(s)) return NotFound();
        Limit = s.Search.EventLimit;
        Rows = RowsOf(s.Search.Kinds);
        await FillStatusAsync(s, ct);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        var s = grid.CurrentSettings();
        if (!PlanCatalog.RunsRobust(s)) return NotFound();
        Rows ??= [];
        // A new row with no name is a blank one to add into; to drop a kind, tick Remove.
        var kept = Rows.Where(r => !r.Remove && !string.IsNullOrWhiteSpace(r.Name)).ToList();
        var result = EventKindRules.Check([.. kept.Select(r => (r.Name!, r.Category))],
            // A box left empty or holding something that is not a number leaves the bound value at its default, so ModelState says so.
            ModelState.GetFieldValidationState(nameof(Limit)) == ModelValidationState.Valid ? Limit ?? 0 : 0);
        var cleared = Rows.Any(r => !r.Remove && string.IsNullOrWhiteSpace(r.Name) && !string.IsNullOrWhiteSpace(r.Was));
        if (cleared || !result.Ok)
        {
            // What was typed stays in the form.
            Error = cleared ? "A kind needs a name. To drop a kind, tick Remove." : result.Error;
            await FillStatusAsync(s, ct);
            return Page();
        }

        var limit = Limit!.Value;
        string change = "";
        var saved = grid.UpdateSettings(current =>
        {
            change = Describe(current.Search, kept, result.Kinds, limit);
            return current with { Search = current.Search with { EventKinds = [.. result.Kinds], EventLimit = limit } };
        }, writeConfig: false);
        if (change != "") audit.Write(User, HttpContext.Connection.RemoteIpAddress?.ToString(), "search-settings", change);

        Notice = change == "" ? "Saved. Nothing changed." : "Saved.";
        Limit = saved.Search.EventLimit;
        Rows = RowsOf(saved.Search.Kinds);
        ModelState.Clear();
        await FillStatusAsync(saved, ct);
        return Page();
    }

    private static List<KindRow> RowsOf(IReadOnlyList<EventKind> kinds) =>
    [
        .. kinds.Select(k => new KindRow { Name = k.Name, Category = k.Category, Was = k.Name }),
        .. Enumerable.Range(0, BlankRows).Select(_ => new KindRow()),
    ];

    /// <summary>What changed, for the audit entry: <c>kinds: Club → Dance club, +Workshop, -Other; limit 10 → 5</c>; empty when nothing did.</summary>
    private static string Describe(SearchSettings old, IReadOnlyList<KindRow> rows, IReadOnlyList<EventKind> kinds, int limit)
    {
        var before = old.Kinds;
        var parts = new List<string>();
        var carried = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < kinds.Count; i++)
        {
            var now = kinds[i];
            var was = before.FirstOrDefault(k => k.Name == rows[i].Was?.Trim() && carried.Add(k.Name));
            if (was is null) parts.Add("+" + now.Name);
            else
            {
                var text = was.Name == now.Name ? "" : $"{was.Name} → {now.Name}";
                if (was.Category != now.Category)
                    text = (text == "" ? now.Name : text) + $" ({was.CategoryName} → {now.CategoryName})";
                if (text != "") parts.Add(text);
            }
        }
        parts.AddRange(before.Where(k => !carried.Contains(k.Name)).Select(k => "-" + k.Name));
        var text2 = new List<string>();
        if (parts.Count > 0) text2.Add("kinds: " + string.Join(", ", parts));
        if (limit != old.EventLimit) text2.Add($"limit {old.EventLimit.ToString(CultureInfo.InvariantCulture)} → {limit.ToString(CultureInfo.InvariantCulture)}");
        return LogText.Clean(string.Join("; ", text2), 400);
    }

    private async Task FillStatusAsync(LauncherSettings s, CancellationToken ct)
    {
        IsGridAsset = s.Plan == OwnerPlan.GridAsset;
        var now = time.GetUtcNow();
        Counts = index.Counts(now.ToUnixTimeSeconds());
        Refused = feedStats.Counts;
        LastRefused = feedStats.Last;

        var sends = new Dictionary<Guid, long>();
        try
        {
            foreach (var (id, _, receivedAt) in await store.SendsAsync(ct)) sends[id] = receivedAt;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            SendTimesKnown = false;
            log.LogWarning(e, "The regions' last send times could not be read for the Search settings page.");
        }

        var regions = index.Regions().Where(r => r.Online).OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
        Sending = [.. regions.Where(r => r.HasCopy).Select(r =>
            new SendingRegion(r.Name, sends.TryGetValue(r.Id, out var at) ? DateTimeOffset.FromUnixTimeSeconds(at) : null))];
        NotSending = [.. regions.Where(r => !r.HasCopy).Select(r => r.Name)];
    }

    /// <summary>A time as grid time, to the minute.</summary>
    public static string GridText(DateTimeOffset at) => GridTime.ToGrid(at).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " grid time";
}
