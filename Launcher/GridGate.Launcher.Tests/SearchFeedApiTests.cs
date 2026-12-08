using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using GridGate.Launcher.Core.Plans;
using GridGate.Launcher.Core.Search;
using GridGate.Launcher.Core.Settings;
using GridGate.Launcher.Search;
using GridGate.Search.Wire;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace GridGate.Launcher.Tests;

/// <summary>The feed endpoint: a region program's whole-region copy, with its search key (search design §6.3).</summary>
public sealed class SearchFeedApiTests
{
    private const string Key = "search-key-for-region-one-0000000000000000000000";
    private const string OtherKey = "search-key-for-region-two-0000000000000000000000";
    private static readonly Guid Mine = Guid.Parse("a1000000-0000-0000-0000-0000000000a1");
    private static readonly Guid Theirs = Guid.Parse("b2000000-0000-0000-0000-0000000000b2");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeSearchStore : ISearchStore
    {
        public List<(string KeyId, RegionFeed Feed, string Checksum)> Saved { get; } = [];
        public List<CancellationToken> Tokens { get; } = [];

        public Task SaveRegionAsync(string keyId, RegionFeed feed, string checksum, CancellationToken ct)
        {
            Saved.Add((keyId, feed, checksum));
            Tokens.Add(ct);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<(RegionFeed Feed, long LastOnline)>> LoadAllAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<(RegionFeed, long)>>([]);

        public Task MarkOnlineAsync(IReadOnlyCollection<Guid> online, CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<Guid>> DropRegionsOfflineSinceAsync(long cutoffUnix, CancellationToken ct) => Task.FromResult<IReadOnlyList<Guid>>([]);

        public Task<IReadOnlyList<(Guid RegionId, string Name, long ReceivedAt)>> SendsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<(Guid, string, long)>>([]);
    }

    private static IReadOnlyDictionary<string, int> Refused(LauncherFactory f) => f.Services.GetRequiredService<SearchFeedStats>().Counts;

    private static (LauncherFactory F, FakeSearchStore Store) Rig(OwnerPlan? plan = null)
    {
        var store = new FakeSearchStore();
        var f = new LauncherFactory(s => s with
        {
            SetupToken = null,
            Setup = s.Setup with { OwnerCreated = true, Finished = true },
            Plan = plan,
            Programs = [new ProgramSettings("p1", 9001, 9101), new ProgramSettings("p2", 9002, 9102)],
            Regions =
            [
                new RegionSettings("p1", "One", Mine),
                new RegionSettings("p2", "Two", Theirs),
            ],
            Search = new SearchSettings(new() { ["p1"] = Key, ["p2"] = OtherKey }),
        })
        {
            ExtraServices = services =>
            {
                services.RemoveAll<ISearchStore>();
                services.AddSingleton<ISearchStore>(store);
            },
        };
        f.Services.GetRequiredService<SearchIndex>().SetOnline(new HashSet<Guid> { Mine, Theirs });
        return (f, store);
    }

    private static ParcelFeed Parcel(Guid id, string name = "The Pub") =>
        new(id, name, "good beer", 0x1000, 0, 512, 0, Guid.Empty, Guid.NewGuid(), Guid.Empty, false, 1, 2, 3, Guid.Empty, false, Guid.NewGuid());

    private static RegionFeed Feed(Guid region, params ParcelFeed[] parcels) =>
        new(region, "One", 0, false, true, parcels, []);

    private static HttpRequestMessage Post(RegionFeed feed, string? key = Key) => PostRaw(JsonSerializer.Serialize(feed, JsonSerializerOptions.Web), key);

    private static HttpRequestMessage PostRaw(string json, string? key = Key)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, SearchFeedPath)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        if (key is not null) req.Headers.Authorization = new AuthenticationHeaderValue("GridGateRegion", key);
        return req;
    }

    private const string SearchFeedPath = "/search/v1/feed";

    private static int Hits(LauncherFactory f, string text) =>
        f.Services.GetRequiredService<SearchIndex>().Places(text, DirFlags.IncludePG, 0, 0).Count;

    [Fact]
    public async Task Good_send_is_indexed()
    {
        var (f, store) = Rig();
        await using var _ = f;
        var feed = Feed(Mine, Parcel(Guid.NewGuid()));

        using var resp = await f.CreateClient().SendAsync(Post(feed), Ct);

        Assert.Equal(HttpStatusCode.NoContent, resp.StatusCode);
        Assert.Equal(1, Hits(f, "pub"));
        var saved = Assert.Single(store.Saved);
        Assert.Equal("p1", saved.KeyId);
        Assert.Equal(FeedChecksum.Of(saved.Feed), saved.Checksum);
    }

    [Fact]
    public async Task No_key_is_401()
    {
        var (f, store) = Rig();
        await using var _ = f;
        var client = f.CreateClient();

        using var none = await client.SendAsync(Post(Feed(Mine, Parcel(Guid.NewGuid())), key: null), Ct);
        using var wrong = await client.SendAsync(Post(Feed(Mine, Parcel(Guid.NewGuid())), key: "not-a-key"), Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Empty(store.Saved);
        Assert.Equal(0, Hits(f, "pub"));
        Assert.Equal(2, Refused(f)["key"]);
    }

    [Fact]
    public async Task Other_programs_region_is_refused()
    {
        var (f, store) = Rig();
        await using var _ = f;

        using var resp = await f.CreateClient().SendAsync(Post(Feed(Theirs, Parcel(Guid.NewGuid()))), Ct);

        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        Assert.Empty(store.Saved);
        Assert.Equal(0, Hits(f, "pub"));
        Assert.Contains(f.Logs, l => l.Level == LogLevel.Warning && l.Message.Contains("p1") && l.Message.Contains(Theirs.ToString()));
        Assert.DoesNotContain(f.Logs, l => l.Message.Contains(Key));
        Assert.Equal(1, Refused(f)["region"]);
    }

    [Fact]
    public async Task Oversized_send_is_refused()
    {
        var (f, store) = Rig();
        await using var _ = f;
        var big = new string('x', FeedLimits.MaxBodyBytes);

        // With a Content-Length over the cap.
        using var withLength = await f.CreateClient().SendAsync(PostRaw($$"""{"regionId":"{{Mine}}","name":"{{big}}"}"""), Ct);
        // Without one: chunked, so only the bytes actually read can show the size.
        var chunked = PostRaw("{}");
        chunked.Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes($$"""{"regionId":"{{Mine}}","name":"{{big}}"}""")));
        chunked.Headers.TransferEncodingChunked = true;
        using var withoutLength = await f.CreateClient().SendAsync(chunked, Ct);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, withLength.StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, withoutLength.StatusCode);
        Assert.Empty(store.Saved);
        Assert.Equal(2, Refused(f)["too-large"]);
    }

    [Fact]
    public async Task Too_many_parcels_is_refused()
    {
        var (f, store) = Rig();
        await using var _ = f;
        var parcels = Enumerable.Range(0, FeedLimits.MaxParcels + 1).Select(_ => Parcel(Guid.NewGuid(), "p")).ToArray();

        using var resp = await f.CreateClient().SendAsync(Post(Feed(Mine, parcels)), Ct);

        Assert.True(resp.StatusCode is HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.BadRequest, resp.StatusCode.ToString());
        Assert.Empty(store.Saved);
        Assert.Equal(0, Hits(f, "p"));
    }

    [Fact]
    public async Task Long_names_are_refused()
    {
        var (f, store) = Rig();
        await using var _ = f;

        using var resp = await f.CreateClient().SendAsync(Post(Feed(Mine, Parcel(Guid.NewGuid(), new string('n', FeedLimits.MaxName + 1)))), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Empty(store.Saved);
        Assert.Equal(1, Refused(f)["invalid"]);
    }

    [Fact]
    public async Task Missing_lists_are_400()
    {
        var (f, store) = Rig();
        await using var _ = f;
        var client = f.CreateClient();

        using var noParcels = await client.SendAsync(PostRaw($$"""{"regionId":"{{Mine}}","name":"One","objects":[]}"""), Ct);
        using var noObjects = await client.SendAsync(PostRaw($$"""{"regionId":"{{Mine}}","name":"One","parcels":[]}"""), Ct);
        using var nulls = await client.SendAsync(PostRaw($$"""{"regionId":"{{Mine}}","name":"One","parcels":null,"objects":null}"""), Ct);
        using var junk = await client.SendAsync(PostRaw("not json"), Ct);

        Assert.All(new[] { noParcels, noObjects, nulls, junk }, r => Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode));
        Assert.Empty(store.Saved);
    }

    [Fact]
    public async Task Duplicate_ids_are_400()
    {
        var (f, store) = Rig();
        await using var _ = f;
        var client = f.CreateClient();
        var id = Guid.NewGuid();
        var o = new ObjectFeed(id, Guid.Empty, "Chair", "", Guid.Empty, 1, 2, 3, 10);

        using var parcels = await client.SendAsync(Post(Feed(Mine, Parcel(id), Parcel(id, "Other"))), Ct);
        using var objects = await client.SendAsync(Post(Feed(Mine) with { Objects = [o, o with { Name = "Chair 2" }] }), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, parcels.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, objects.StatusCode);
        Assert.Empty(store.Saved);
    }

    [Fact]
    public async Task A_parcel_without_its_info_id_is_400()
    {
        var (f, store) = Rig();
        await using var _ = f;
        var client = f.CreateClient();
        var json = JsonSerializer.Serialize(Feed(Mine, Parcel(Guid.NewGuid())), JsonSerializerOptions.Web);
        var withoutMember = json.Replace($",\"infoId\":\"{JsonSerializer.Deserialize<RegionFeed>(json, JsonSerializerOptions.Web)!.Parcels[0].InfoId}\"", "");
        Assert.NotEqual(json, withoutMember);

        using var empty = await client.SendAsync(Post(Feed(Mine, Parcel(Guid.NewGuid()) with { InfoId = Guid.Empty })), Ct);
        using var missing = await client.SendAsync(PostRaw(withoutMember), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Empty(store.Saved);
    }

    /// <summary>A big region's save may outlast the sender's wait; it still finishes, and only the launcher stopping cuts it short.</summary>
    [Fact]
    public async Task Save_runs_until_the_launcher_stops_not_until_the_sender_gives_up()
    {
        var (f, store) = Rig();
        await using var _ = f;

        using var resp = await f.CreateClient().SendAsync(Post(Feed(Mine, Parcel(Guid.NewGuid()))), Ct);

        Assert.Equal(HttpStatusCode.NoContent, resp.StatusCode);
        var stopping = f.Services.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>().ApplicationStopping;
        Assert.Equal(stopping, Assert.Single(store.Tokens));
    }

    [Fact]
    public async Task Sent_checksum_is_never_used()
    {
        var (f, store) = Rig();
        await using var _ = f;
        var json = JsonSerializer.Serialize(Feed(Mine, Parcel(Guid.NewGuid())), JsonSerializerOptions.Web).TrimEnd('}') + ",\"checksum\":\"" + new string('0', 64) + "\"}";

        using var resp = await f.CreateClient().SendAsync(PostRaw(json), Ct);

        Assert.Equal(HttpStatusCode.NoContent, resp.StatusCode);
        var saved = Assert.Single(store.Saved);
        Assert.Equal(FeedChecksum.Of(saved.Feed), saved.Checksum);
    }

    [Fact]
    public async Task Region_server_plan_has_no_feed()
    {
        var (f, store) = Rig(OwnerPlan.RegionServer);
        await using var _ = f;

        using var resp = await f.CreateClient().SendAsync(Post(Feed(Mine, Parcel(Guid.NewGuid()))), Ct);

        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        Assert.Empty(store.Saved);
        Assert.Equal(0, Hits(f, "pub"));
    }

    [Fact]
    public async Task Two_regions_sending_the_same_parcel_id_are_both_indexed()
    {
        var (f, store) = Rig();
        await using var _ = f;
        var same = Parcel(Guid.NewGuid());
        var client = f.CreateClient();

        using var first = await client.SendAsync(Post(Feed(Mine, same)), Ct);
        using var second = await client.SendAsync(Post(Feed(Theirs, same), OtherKey), Ct);

        Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, second.StatusCode);
        Assert.Equal(2, Hits(f, "pub"));
        Assert.Equal(2, store.Saved.Count);
    }
}
