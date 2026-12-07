using System.Net;
using System.Text.Json;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using GridGate.Launcher.Core.Search;
using GridGate.Launcher.Core.Settings;
using GridGate.Search.Wire;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace GridGate.Launcher.Tests;

/// <summary>The staff Events page (<c>/people/events</c>): the list, and Owner and Admin taking an event down.</summary>
public sealed class StaffEventsTests : IAsyncLifetime
{
    private static readonly Guid Poster = Guid.Parse("07000000-0000-0000-0000-0000000000bb");
    private static readonly Guid Region = Guid.Parse("50000000-0000-0000-0000-000000000001");
    private static readonly Guid Parcel = Guid.Parse("a0000000-0000-0000-0000-000000000001");

    // Noon in Los Angeles (UTC-8) on 10 December 2030.
    private static readonly DateTimeOffset Now = new(2030, 12, 10, 20, 0, 0, TimeSpan.Zero);

    private readonly FakeEventStore _store;
    private readonly LauncherFactory _f;

    public StaffEventsTests()
    {
        _store = new FakeEventStore(() => _f!.Time.GetUtcNow());
        _f = new LauncherFactory(s => s with { SetupToken = null, Setup = s.Setup with { OwnerCreated = true, Finished = true } })
        {
            Before = TestAuth.Apply,
            ExtraServices = services =>
            {
                services.RemoveAll<IEventStore>();
                services.AddSingleton<IEventStore>(_store);
            },
        };
    }

    public ValueTask InitializeAsync()
    {
        TestAuth.AddStaff(_f.Robust);
        _f.Robust.Add("Pat", "Poster", 0, "pass-word1", Poster, email: "pat@example.com");
        _f.Time.SetUtcNow(Now);
        var index = _f.Services.GetRequiredService<SearchIndex>();
        index.ReplaceRegion(Region, new RegionFeed(Region, "R", 0, false, true, [], []));
        index.SetOnline(new HashSet<Guid> { Region });
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => _f.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private EventRow Event(string title = "Dance night", long? start = null, bool cancelled = false, string? takenDownBy = null) =>
        new(0, Poster, title, "About it", "Club", 23, start ?? Now.AddDays(1).ToUnixTimeSeconds(), 60, Region, Parcel, "Cottage",
            10, 20, 30, 0, cancelled, takenDownBy, takenDownBy is null ? null : "first reason");

    private long Listed() => _f.Services.GetRequiredService<SearchIndex>().Events("u||", DirFlags.IncludePG, Now.ToUnixTimeSeconds(), 0).Count;

    private async Task<HttpClient> SignedInAsync(string role)
    {
        var client = _f.CreateClient(new() { AllowAutoRedirect = false });
        using var r = await client.GetAsync("/__test/signin?role=" + role, Ct);
        Assert.Equal(HttpStatusCode.NoContent, r.StatusCode);
        return client;
    }

    private static async Task<IHtmlDocument> DocAsync(HttpClient client, string url) =>
        new HtmlParser().ParseDocument(await client.GetStringAsync(url, Ct));

    private static async Task<HttpResponseMessage> TakeDownAsync(HttpClient client, uint id, string reason)
    {
        var doc = await DocAsync(client, "/people/events");
        var token = doc.QuerySelector("input[name=__RequestVerificationToken]")!.GetAttribute("value")!;
        return await client.PostAsync("/people/events", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Id"] = id.ToString(), ["Reason"] = reason, ["__RequestVerificationToken"] = token,
        }), Ct);
    }

    private List<JsonElement> Audit(string action)
    {
        var path = Path.Combine(_f.Paths.Logs, "audit.log");
        if (!File.Exists(path)) return [];
        using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new StreamReader(s).ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone()).Where(e => e.GetProperty("action").GetString() == action).ToList();
    }

    [Fact]
    public async Task Staff_take_down_hides_the_event_and_is_audited()
    {
        var row = _store.Seed(Event("Dance night"));
        await _f.Services.GetRequiredService<GridGate.Launcher.Search.EventReloads>().ReloadAsync(Ct);
        Assert.Equal(1, Listed());
        using var admin = await SignedInAsync("admin");

        var doc = await DocAsync(admin, "/people/events");
        Assert.Contains("Pat Poster", doc.Body!.TextContent);
        Assert.Contains("Dance night", doc.Body.TextContent);
        Assert.NotNull(doc.QuerySelector("#takedown-" + row.Id));

        using var r = await TakeDownAsync(admin, row.Id, "Not allowed here");
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);

        var after = (await _store.GetAsync(row.Id, Ct))!;
        Assert.Equal("Test Admin", after.TakenDownBy);
        Assert.Equal("Not allowed here", after.TakenDownReason);
        Assert.Equal(0, Listed());
        var entry = Assert.Single(Audit("takedown-event"));
        // Named like the other entries about a person, so it shows in the poster's history on their People page.
        var target = entry.GetProperty("target").GetString();
        Assert.Equal($"Pat Poster: event {row.Id} \"Dance night\"", target);
        Assert.True(GridGate.Launcher.Pages.People.PersonModel.IsAbout(target, "Pat Poster"));
        Assert.Equal("Not allowed here", entry.GetProperty("result").GetString());
        Assert.Contains("Taken down", (await DocAsync(admin, "/people/events")).Body!.TextContent);
    }

    [Fact]
    public async Task A_reason_is_required_and_at_most_255_characters()
    {
        var row = _store.Seed(Event());
        using var admin = await SignedInAsync("admin");

        using var blank = await TakeDownAsync(admin, row.Id, "  ");
        Assert.Equal(HttpStatusCode.OK, blank.StatusCode);
        using var tooLong = await TakeDownAsync(admin, row.Id, new string('x', 256));
        Assert.Equal(HttpStatusCode.OK, tooLong.StatusCode);

        Assert.Null((await _store.GetAsync(row.Id, Ct))!.TakenDownBy);
        Assert.Empty(Audit("takedown-event"));
    }

    [Fact]
    public async Task An_event_that_is_not_listed_is_refused_and_the_first_take_down_stays()
    {
        var down = _store.Seed(Event("Down", takenDownBy: "First Staff"));
        var cancelled = _store.Seed(Event("Cancelled", cancelled: true));
        using var owner = await SignedInAsync("owner");

        using var a = await TakeDownAsync(owner, down.Id, "second try");
        using var b = await TakeDownAsync(owner, cancelled.Id, "too late");

        Assert.Equal(HttpStatusCode.OK, a.StatusCode);
        Assert.Equal(HttpStatusCode.OK, b.StatusCode);
        var kept = (await _store.GetAsync(down.Id, Ct))!;
        Assert.Equal("First Staff", kept.TakenDownBy);
        Assert.Equal("first reason", kept.TakenDownReason);
        Assert.Null((await _store.GetAsync(cancelled.Id, Ct))!.TakenDownBy);
        Assert.Empty(Audit("takedown-event"));
    }

    [Fact]
    public async Task Moderator_sees_no_take_down_button()
    {
        var row = _store.Seed(Event("Dance night"));
        using var moderator = await SignedInAsync("supervisor");

        var doc = await DocAsync(moderator, "/people/events");

        Assert.Contains("Dance night", doc.Body!.TextContent);
        Assert.Null(doc.QuerySelector("#takedown-" + row.Id));
        Assert.Null(doc.QuerySelector("#staff-events form"));
    }

    [Fact]
    public async Task Moderator_cannot_take_an_event_down()
    {
        var row = _store.Seed(Event());
        using var moderator = await SignedInAsync("supervisor");
        var token = (await DocAsync(moderator, "/people/events")).QuerySelector("input[name=__RequestVerificationToken]")?.GetAttribute("value");

        // The page has no form for a moderator, so the token comes from another staff page.
        token ??= (await DocAsync(moderator, "/people/tickets")).QuerySelector("input[name=__RequestVerificationToken]")?.GetAttribute("value") ?? "";
        using var r = await moderator.PostAsync("/people/events", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Id"] = row.Id.ToString(), ["Reason"] = "no", ["__RequestVerificationToken"] = token,
        }), Ct);

        Assert.NotEqual(HttpStatusCode.Redirect, r.StatusCode);
        Assert.Null((await _store.GetAsync(row.Id, Ct))!.TakenDownBy);
    }

    [Fact]
    public async Task Residents_cannot_open_the_staff_page()
    {
        _store.Seed(Event("Dance night"));
        var client = _f.CreateClient(new() { AllowAutoRedirect = false });
        using var signIn = await client.GetAsync("/__test/guest-signin", Ct);

        using var r = await client.GetAsync("/people/events", Ct);

        Assert.NotEqual(HttpStatusCode.OK, r.StatusCode);
        Assert.DoesNotContain("Dance night", await r.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task The_page_says_so_when_the_search_database_is_down()
    {
        _store.Down = new TimeoutException("down");
        using var admin = await SignedInAsync("admin");

        using var r = await admin.GetAsync("/people/events", Ct);

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("The search database can't be reached", await r.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Names_are_asked_once_when_the_people_database_is_down()
    {
        _f.Robust.Add("Sam", "Second", 0, "pass-word1", Guid.Parse("07000000-0000-0000-0000-0000000000cc"), email: "sam@example.com");
        _store.Seed(Event("First"));
        _store.Seed(Event("Second") with { PosterId = Guid.Parse("07000000-0000-0000-0000-0000000000cc") });
        _store.Seed(Event("Third") with { PosterId = Guid.Parse("07000000-0000-0000-0000-0000000000dd") });
        using var admin = await SignedInAsync("admin");
        _f.People.Down = true;
        var before = _f.People.GetCalls;

        var doc = await DocAsync(admin, "/people/events");

        Assert.Equal(1, _f.People.GetCalls - before);
        Assert.Equal(3, doc.QuerySelectorAll("#staff-events tbody tr").Count(tr => tr.Children[1].TextContent == "(name unavailable)"));
    }
}
