using System.Net;
using System.Reflection;
using GridGate.Region.Search;
using GridGate.Search.Wire;
using Microsoft.Extensions.Time.Testing;
using Nini.Config;
using OpenMetaverse;
using OpenSim.Framework;
using OpenSim.Region.CoreModules.World.Land;
using OpenSim.Region.Framework.Scenes;
using OpenSim.Tests.Common;
using Xunit;

namespace GridGate.Search.Tests;

/// <summary>OpenSim's test helpers share statics (the console, the scene manager), so these never run alongside each other.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SceneCollection
{
    public const string Name = "OpenSim test region";
}

/// <summary>The module on a test region: when it sends, what it sends, and that it never walks all objects (search design §6.2).</summary>
[Collection(SceneCollection.Name)]
public sealed class SearchModuleTests
{
    private static readonly UUID Owner = TestHelpers.ParseTail(0x31);
    private static readonly UUID RegionId = TestHelpers.ParseTail(0x300);
    private static readonly TimeSpan FirstWake = TimeSpan.FromMinutes(11); // 10 minutes and up to a minute more
    private static readonly TimeSpan Period = TimeSpan.FromMinutes(10);

    private static IniConfigSource Config(string? serviceUri = "http://127.0.0.1:9000/search/v1/", string? key = "region-key")
    {
        var source = new IniConfigSource();
        var section = source.AddConfig("GridGateSearch");
        if (serviceUri is not null) section.Set("ServiceURI", serviceUri);
        if (key is not null) section.Set("RegionKey", key);
        return source;
    }

    private sealed class FakeSender : ISearchSender
    {
        public List<RegionFeed> Sent { get; } = new();
        public Queue<bool> Answers { get; } = new();

        public Task<bool> SendAsync(RegionFeed feed, CancellationToken ct)
        {
            Sent.Add(feed);
            return Task.FromResult(Answers.Count > 0 ? Answers.Dequeue() : true);
        }
    }

    private sealed record Region(Scene Scene, GridGateSearchModule Module, ILandObject Parcel, FakeTimeProvider Time, FakeSender Sender);

    /// <summary>One parcel over the whole region, named "Home", with OpenSim's land module and this one.</summary>
    private static Region Build()
    {
        var config = Config();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var sender = new FakeSender();
        var module = new GridGateSearchModule { Time = time, Sender = sender };
        var lmm = new LandManagementModule();
        var scene = new SceneHelpers().SetupScene("Search test region", RegionId, 1000, 1000, config);
        SceneHelpers.SetupSceneModules(scene, config, lmm, module);
        scene.loadAllLandObjectsFromStorage(scene.RegionInfo.RegionID);
        var parcel = lmm.GetLandObject(128, 128);
        parcel.LandData.Name = "Home";
        parcel.LandData.OwnerID = Owner;
        return new Region(scene, module, parcel, time, sender);
    }

    /// <summary>An object added to the region the usual way, with "Show in search" ticked when <paramref name="flagged"/>.</summary>
    private static SceneObjectGroup Add(Region r, string name, int tail, bool flagged = true)
    {
        var sog = SceneHelpers.CreateSceneObject(1, Owner, name, tail);
        sog.Name = name;
        sog.Description = name + " description";
        if (flagged) sog.RootPart.AddFlag(PrimFlags.JointWheel);
        sog.AbsolutePosition = new Vector3(100, 120, 25);
        r.Scene.AddNewSceneObject(sog, false);
        return sog;
    }

    /// <summary>What the viewer's "Show in search" checkbox sends, through OpenSim's own handler first.</summary>
    private static void TickInSearch(Region r, SceneObjectGroup sog, bool include)
    {
        var sp = r.Scene.GetScenePresence(Owner) ?? SceneHelpers.AddScenePresence(r.Scene, Owner);
        var client = (TestClient)sp.ControllingClient;
        var field = typeof(TestClient).GetField(nameof(TestClient.OnObjectIncludeInSearch), BindingFlags.Instance | BindingFlags.NonPublic)!;
        var handler = (ObjectIncludeInSearch)field.GetValue(client)!;
        handler(client, include, sog.RootPart.LocalId);
    }

    [Fact]
    public void Nothing_sent_before_ten_minutes()
    {
        var r = Build();
        Add(r, "Lamp", 0x41);

        r.Time.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));

        Assert.Empty(r.Sender.Sent);
    }

    [Fact]
    public void First_wake_sends_parcels_and_flagged_objects()
    {
        var r = Build();
        r.Scene.RegionInfo.RegionSettings.Maturity = 1;
        r.Parcel.LandData.Description = "A quiet place";
        r.Parcel.LandData.Flags |= (uint)(ParcelFlags.ShowDirectory | ParcelFlags.ForSale);
        r.Parcel.LandData.SalePrice = 500;
        var lamp = Add(r, "Lamp", 0x41);
        lamp.RootPart.ObjectSaleType = (byte)SaleType.Copy;
        lamp.RootPart.SalePrice = 25;
        var chair = Add(r, "Chair", 0x42);

        r.Time.Advance(FirstWake);

        var feed = Assert.Single(r.Sender.Sent);
        Assert.Equal(RegionId.Guid, feed.RegionId);
        Assert.Equal("Search test region", feed.Name);
        Assert.Equal(1, feed.Maturity);
        Assert.False(feed.BlockSearch);
        var parcel = Assert.Single(feed.Parcels);
        Assert.Equal(r.Parcel.LandData.GlobalID.Guid, parcel.ParcelId);
        Assert.Equal("Home", parcel.Name);
        Assert.Equal("A quiet place", parcel.Description);
        Assert.Equal(r.Parcel.LandData.Flags, parcel.Flags);
        Assert.Equal(500, parcel.SalePrice);
        Assert.Equal(Owner.Guid, parcel.OwnerId);
        Assert.Equal(256 * 256, parcel.Area);
        Assert.False(parcel.AccessLimited);
        Assert.Equal(2, feed.Objects.Count);
        var sentLamp = Assert.Single(feed.Objects, o => o.ObjectId == lamp.UUID.Guid);
        Assert.Equal("Lamp", sentLamp.Name);
        Assert.Equal("Lamp description", sentLamp.Description);
        Assert.Equal(Owner.Guid, sentLamp.OwnerId);
        Assert.Equal(parcel.ParcelId, sentLamp.ParcelId);
        Assert.Equal((100f, 120f, 25f), (sentLamp.X, sentLamp.Y, sentLamp.Z));
        Assert.Equal(25, sentLamp.SalePrice);
        Assert.Equal(0, Assert.Single(feed.Objects, o => o.ObjectId == chair.UUID.Guid).SalePrice);
    }

    /// <summary>
    /// The viewer opens a search result with ParcelInfoRequest, which OpenSim only answers for an id holding the region's handle
    /// and a point in the parcel; the parcel's own id finds nothing.
    /// </summary>
    [Fact]
    public void Each_parcel_carries_the_id_the_viewer_opens_it_with()
    {
        var r = Build();

        r.Time.Advance(FirstWake);

        var parcel = Assert.Single(Assert.Single(r.Sender.Sent).Parcels);
        var info = new UUID(parcel.InfoId);
        Assert.NotEqual(Guid.Empty, parcel.InfoId);
        Assert.NotEqual(parcel.ParcelId, parcel.InfoId);
        Assert.True(Util.ParseFakeParcelID(info, out var handle, out var x, out var y));
        Assert.Equal(r.Scene.RegionInfo.RegionHandle, handle);
        Assert.Same(r.Parcel, r.Scene.LandChannel.GetLandObject((float)x, (float)y));
        // The launcher reads the point back from the id's hex text (an event on a parcel with no landing point lands there):
        // the hex digits are the id's bytes in order, x in bytes 8-9 and y in 12-13, low byte first, in metres.
        var bytes = Convert.FromHexString(parcel.InfoId.ToString("N"));
        Assert.Equal(info.GetBytes(), bytes);
        Assert.Equal(x, (uint)(bytes[8] | bytes[9] << 8));
        Assert.Equal(y, (uint)(bytes[12] | bytes[13] << 8));
        Assert.Equal(0u, x % 4);
        Assert.Equal(0u, y % 4);
    }

    [Fact]
    public void Access_list_or_group_access_limits_the_parcel()
    {
        var r = Build();
        r.Parcel.LandData.Flags |= (uint)ParcelFlags.UseAccessGroup;
        r.Scene.RegionInfo.RegionSettings.BlockShowInSearch = true;
        r.Scene.RegionInfo.EstateSettings.PublicAccess = false;

        r.Time.Advance(FirstWake);

        var feed = Assert.Single(r.Sender.Sent);
        Assert.True(Assert.Single(feed.Parcels).AccessLimited);
        Assert.True(feed.BlockSearch);
        Assert.False(feed.PublicAccess);
    }

    [Fact]
    public void Unflagged_object_is_not_sent()
    {
        var r = Build();
        Add(r, "Rock", 0x43, flagged: false);

        r.Time.Advance(FirstWake);

        Assert.Empty(Assert.Single(r.Sender.Sent).Objects);
    }

    [Fact]
    public void Ticking_adds_the_object()
    {
        var r = Build();
        var rock = Add(r, "Rock", 0x43, flagged: false);

        TickInSearch(r, rock, include: true);
        r.Time.Advance(FirstWake);

        Assert.Equal(rock.UUID.Guid, Assert.Single(Assert.Single(r.Sender.Sent).Objects).ObjectId);
    }

    [Fact]
    public void Unticking_removes_the_object()
    {
        var r = Build();
        var lamp = Add(r, "Lamp", 0x41);
        r.Time.Advance(FirstWake);

        TickInSearch(r, lamp, include: false);
        r.Time.Advance(Period);

        Assert.Equal(2, r.Sender.Sent.Count);
        Assert.Single(r.Sender.Sent[0].Objects);
        Assert.Empty(r.Sender.Sent[1].Objects);
    }

    [Fact]
    public void Deleted_object_is_dropped()
    {
        var r = Build();
        var lamp = Add(r, "Lamp", 0x41);
        r.Time.Advance(FirstWake);

        r.Scene.DeleteSceneObject(lamp, false);
        r.Time.Advance(Period);

        Assert.Equal(2, r.Sender.Sent.Count);
        Assert.Empty(r.Sender.Sent[1].Objects);
    }

    [Fact]
    public void Second_wake_unchanged_sends_nothing()
    {
        var r = Build();
        Add(r, "Lamp", 0x41);
        r.Time.Advance(FirstWake);

        r.Time.Advance(Period);
        r.Time.Advance(Period);

        Assert.Single(r.Sender.Sent);
    }

    /// <summary>A service that lost its copy gets it back within 6 hours, even when nothing in the region changed.</summary>
    [Fact]
    public void Unchanged_copy_is_resent_after_six_hours()
    {
        var r = Build();
        Add(r, "Lamp", 0x41);
        r.Time.Advance(FirstWake);
        Assert.Single(r.Sender.Sent);

        for (var wake = 1; wake < 36; wake++) // 10-minute wakes up to 5 h 50 min after the send
        {
            r.Time.Advance(Period);
            Assert.Single(r.Sender.Sent);
        }

        r.Time.Advance(Period); // 6 h after the last send that arrived
        Assert.Equal(2, r.Sender.Sent.Count);
        Assert.Equal(FeedChecksum.Of(r.Sender.Sent[0]), FeedChecksum.Of(r.Sender.Sent[1]));

        r.Time.Advance(Period);
        Assert.Equal(2, r.Sender.Sent.Count);
    }

    [Fact]
    public void Changed_parcel_name_sends_again()
    {
        var r = Build();
        r.Time.Advance(FirstWake);

        r.Parcel.LandData.Name = "Harbour";
        r.Time.Advance(Period);

        Assert.Equal(2, r.Sender.Sent.Count);
        Assert.Equal("Harbour", Assert.Single(r.Sender.Sent[1].Parcels).Name);
    }

    [Fact]
    public void Failed_send_is_retried_next_wake()
    {
        var r = Build();
        r.Sender.Answers.Enqueue(false);
        r.Time.Advance(FirstWake);

        r.Time.Advance(Period); // the same copy again, since the first didn't arrive
        r.Time.Advance(Period); // now nothing: the second did

        Assert.Equal(2, r.Sender.Sent.Count);
        Assert.Equal(FeedChecksum.Of(r.Sender.Sent[0]), FeedChecksum.Of(r.Sender.Sent[1]));
    }

    [Fact]
    public void A_wake_that_throws_does_not_stop_the_timer()
    {
        var r = Build();
        var sender = new ThrowingOnceSender();
        r.Module.Sender = sender;

        r.Time.Advance(FirstWake);
        r.Time.Advance(Period);

        Assert.Equal(2, sender.Calls);
    }

    [Theory]
    [InlineData(null, "region-key")]
    [InlineData("http://127.0.0.1:9000/search/v1/", null)]
    [InlineData("", "region-key")]
    [InlineData(null, null)]
    public void Off_without_settings(string? serviceUri, string? key)
    {
        var module = new GridGateSearchModule();

        module.Initialise(Config(serviceUri, key));

        Assert.False(module.Enabled);
        module.AddRegion(null!); // off: never touches the scene
        module.RegionLoaded(null!);
        module.RemoveRegion(null!);
    }

    [Fact]
    public void On_with_both_settings()
    {
        var module = new GridGateSearchModule();

        module.Initialise(Config());

        Assert.True(module.Enabled);
        Assert.Equal("GridGateSearch", module.Name);
        Assert.Null(module.ReplaceableInterface);
        Assert.IsType<SearchFeedClient>(module.Sender);
    }

    /// <summary>
    /// The flagged list is the only source of objects: one whose flag is set without any event the module hears (so only a
    /// walk over every object could find it) is not sent.
    /// </summary>
    [Fact]
    public void Feed_never_walks_all_objects()
    {
        var r = Build();
        var rock = Add(r, "Rock", 0x43, flagged: false);

        rock.RootPart.AddFlag(PrimFlags.JointWheel);
        r.Time.Advance(FirstWake);

        Assert.Empty(Assert.Single(r.Sender.Sent).Objects);
    }

    [Fact]
    public void Attachment_is_not_sent()
    {
        var r = Build();
        var sog = SceneHelpers.CreateSceneObject(1, Owner, "Hat", 0x44);
        sog.RootPart.AddFlag(PrimFlags.JointWheel);
        sog.AttachmentPoint = (byte)AttachmentPoint.Skull;
        r.Scene.AddNewSceneObject(sog, false);

        r.Time.Advance(FirstWake);

        Assert.Empty(Assert.Single(r.Sender.Sent).Objects);
    }

    /// <summary>
    /// Temporary objects are never listed: one rezzed temporary with "Show in search" kept, and one made temporary later
    /// (a script does that without any event the module hears).
    /// </summary>
    [Fact]
    public void Temporary_object_is_not_sent()
    {
        var r = Build();
        var bubble = SceneHelpers.CreateSceneObject(1, Owner, "Bubble", 0x45);
        bubble.RootPart.AddFlag(PrimFlags.JointWheel);
        bubble.RootPart.AddFlag(PrimFlags.TemporaryOnRez);
        r.Scene.AddNewSceneObject(bubble, false);
        var lamp = Add(r, "Lamp", 0x41);

        lamp.RootPart.AddFlag(PrimFlags.TemporaryOnRez);
        r.Time.Advance(FirstWake);

        Assert.Empty(Assert.Single(r.Sender.Sent).Objects);
    }

    [Fact]
    public void Long_text_is_trimmed_to_the_limits()
    {
        var r = Build();
        r.Parcel.LandData.Name = new string('n', 300);
        r.Parcel.LandData.Description = new string('d', 300);
        var lamp = Add(r, "Lamp", 0x41);
        lamp.Name = new string('o', 300);
        lamp.Description = new string('e', 300);

        r.Time.Advance(FirstWake);

        var feed = Assert.Single(r.Sender.Sent);
        Assert.Equal(FeedLimits.MaxName, feed.Parcels[0].Name.Length);
        Assert.Equal(FeedLimits.MaxDescription, feed.Parcels[0].Description.Length);
        Assert.Equal(FeedLimits.MaxName, feed.Objects[0].Name.Length);
        Assert.InRange(feed.Objects[0].Description.Length, 1, FeedLimits.MaxDescription); // OpenSim keeps it to 127 bytes itself
    }

    /// <summary>
    /// A parcel with no id to open it by (a region at grid 0,0 can make one) would make the service refuse the whole copy:
    /// it is left out, the rest is sent, and the region's log says so once.
    /// </summary>
    [Fact]
    public void Parcel_without_info_id_is_skipped_not_the_copy()
    {
        var r = Build();
        r.Parcel.LandData.FakeID = UUID.Zero;
        var lamp = Add(r, "Lamp", 0x41);

        r.Time.Advance(FirstWake);

        var feed = Assert.Single(r.Sender.Sent);
        Assert.Empty(feed.Parcels);
        Assert.Single(feed.Objects);
        Assert.Equal(lamp.UUID.Guid, feed.Objects[0].ObjectId);
    }

    /// <summary>JSON has no NaN or infinity: one such number would make every send fail, so it goes as 0.</summary>
    [Fact]
    public void A_number_that_is_not_finite_is_sent_as_zero()
    {
        var r = Build();
        r.Parcel.LandData.UserLocation = new Vector3(float.NaN, float.PositiveInfinity, float.NegativeInfinity);
        var lamp = Add(r, "Lamp", 0x41);
        lamp.RootPart.GroupPosition = new Vector3(float.NaN, 120, float.PositiveInfinity);

        r.Time.Advance(FirstWake);

        var feed = Assert.Single(r.Sender.Sent);
        var parcel = Assert.Single(feed.Parcels);
        Assert.Equal((0f, 0f, 0f), (parcel.LandingX, parcel.LandingY, parcel.LandingZ));
        var sent = Assert.Single(feed.Objects);
        Assert.Equal((0f, 120f, 0f), (sent.X, sent.Y, sent.Z));
        Assert.NotEmpty(FeedChecksum.Of(feed));
    }

    [Fact]
    public void Trimming_never_splits_a_surrogate_pair()
    {
        var text = new string('a', FeedLimits.MaxName - 1) + "\U0001F600";

        var trimmed = GridGateSearchModule.Trim(text, FeedLimits.MaxName);

        Assert.Equal(FeedLimits.MaxName - 1, trimmed.Length);
    }

    private static ObjectFeed Obj(int i, string text = "x") =>
        new(new Guid(i, 0, 0, new byte[8]), Guid.Empty, text, text, Guid.Empty, 0, 0, 0, 0);

    private static ParcelFeed Parcel(int i) =>
        new(new Guid(i, 0, 0, new byte[8]), "p", "", 0, 0, 16, 0, Guid.Empty, Guid.Empty, Guid.Empty, false, 0, 0, 0, Guid.Empty, false, Guid.Empty);

    /// <summary>More objects or parcels than the service takes: the first ones by ID are sent, never a copy it refuses.</summary>
    [Fact]
    public void Too_many_entries_keeps_the_first_by_id()
    {
        var feed = new RegionFeed(Guid.NewGuid(), "r", 0, false, true,
            Enumerable.Range(1, 5).Reverse().Select(Parcel).ToList(),
            Enumerable.Range(1, 7).Reverse().Select(i => Obj(i)).ToList());

        var fitted = GridGateSearchModule.Fit(feed, maxParcels: 3, maxObjects: 4, maxBytes: FeedLimits.MaxBodyBytes);

        Assert.Equal(new[] { 1, 2, 3 }, fitted.Parcels.Select(p => p.ParcelId.ToByteArray()[0]).Select(b => (int)b));
        Assert.Equal(new[] { 1, 2, 3, 4 }, fitted.Objects.Select(o => o.ObjectId.ToByteArray()[0]).Select(b => (int)b));
    }

    [Fact]
    public void Too_big_a_copy_drops_objects_until_it_fits()
    {
        var feed = new RegionFeed(Guid.NewGuid(), "r", 0, false, true, new[] { Parcel(1) },
            Enumerable.Range(1, 100).Select(i => Obj(i, new string('z', 200))).ToList());
        var max = SearchFeedClient.Serialize(feed with { Objects = feed.Objects.Take(40).ToList() }).Length + 10;

        var fitted = GridGateSearchModule.Fit(feed, FeedLimits.MaxParcels, FeedLimits.MaxObjects, max);

        Assert.Equal(40, fitted.Objects.Count);
        Assert.True(SearchFeedClient.Serialize(fitted).Length <= max);
        Assert.Equal(Enumerable.Range(1, 40), fitted.Objects.Select(o => (int)o.ObjectId.ToByteArray()[0]));
    }

    private sealed class ThrowingOnceSender : ISearchSender
    {
        public int Calls { get; private set; }

        public Task<bool> SendAsync(RegionFeed feed, CancellationToken ct)
        {
            Calls++;
            if (Calls == 1) throw new InvalidOperationException("boom");
            return Task.FromResult(true);
        }
    }
}

/// <summary>The HTTP sender: the address, the key, and what counts as arrived.</summary>
public sealed class SearchFeedClientTests
{
    private static readonly RegionFeed Feed = new(Guid.NewGuid(), "r", 0, false, true, Array.Empty<ParcelFeed>(), Array.Empty<ObjectFeed>());

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string Body)> Seen { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add((request, await request.Content!.ReadAsStringAsync(ct)));
            return answer(request);
        }
    }

    [Fact]
    public async Task Posts_the_feed_with_the_key()
    {
        var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        using var client = new SearchFeedClient(new Uri("http://127.0.0.1:9000/search/v1/"), "k1", handler);

        Assert.True(await client.SendAsync(Feed, TestContext.Current.CancellationToken));

        var (request, body) = Assert.Single(handler.Seen);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("http://127.0.0.1:9000/search/v1/feed", request.RequestUri!.ToString());
        Assert.Equal("GridGateRegion k1", request.Headers.GetValues("Authorization").Single());
        Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
        Assert.Contains(Feed.RegionId.ToString(), body);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Only_no_content_counts_as_arrived(HttpStatusCode status)
    {
        var failures = new List<string>();
        using var client = new SearchFeedClient(new Uri("http://127.0.0.1:9000/search/v1/"), "k1",
            new Handler(_ => new HttpResponseMessage(status)), failures.Add);

        Assert.False(await client.SendAsync(Feed, TestContext.Current.CancellationToken));
        Assert.Single(failures);
    }

    [Fact]
    public async Task A_failure_to_connect_never_throws_and_is_logged_once_an_hour()
    {
        var failures = new List<string>();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var client = new SearchFeedClient(new Uri("http://127.0.0.1:9000/search/v1/"), "secret-key",
            new Handler(_ => throw new HttpRequestException("refused")), failures.Add, time);

        Assert.False(await client.SendAsync(Feed, TestContext.Current.CancellationToken));
        time.Advance(TimeSpan.FromMinutes(30));
        Assert.False(await client.SendAsync(Feed, TestContext.Current.CancellationToken));
        time.Advance(TimeSpan.FromMinutes(31));
        Assert.False(await client.SendAsync(Feed, TestContext.Current.CancellationToken));

        Assert.Equal(2, failures.Count);
        Assert.DoesNotContain(failures, f => f.Contains("secret-key"));
    }
}
