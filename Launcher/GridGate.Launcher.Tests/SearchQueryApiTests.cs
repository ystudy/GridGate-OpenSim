using Microsoft.AspNetCore.Builder;
using System.Net;
using System.Text;
using System.Xml.Linq;
using GridGate.Launcher.Core.Search;
using GridGate.Launcher.Core.Settings;
using GridGate.Launcher.Economy;
using GridGate.Search.Wire;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace GridGate.Launcher.Tests;

/// <summary>The viewer's places, land and classifieds answers, in the XML-RPC shape OpenSimSearch reads (search design §6.4).</summary>
public sealed class SearchQueryApiTests
{
    private const string Path = "/search/v1/query";
    private static readonly Guid Region = Guid.Parse("a1000000-0000-0000-0000-0000000000a1");
    private static readonly Guid PubId = Guid.Parse("30000000-0000-0000-0000-000000000001");
    private static readonly Guid LandId = Guid.Parse("30000000-0000-0000-0000-000000000002");
    private static readonly Guid PubInfo = Guid.Parse("00000000-0000-0300-8000-000080000000");
    private static readonly Guid LandInfo = Guid.Parse("00000000-0000-0300-c000-0000c0000000");
    private static readonly Guid AdId = Guid.Parse("40000000-0000-0000-0000-000000000001");
    private const uint Maturity = DirFlags.IncludePG | DirFlags.IncludeMature | DirFlags.IncludeAdult;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static LauncherFactory Rig(IPAddress? caller = null, FakeTimeProvider? time = null, SearchRateLimiter? limiter = null)
    {
        var f = new LauncherFactory(s => s with
        {
            SetupToken = null,
            Setup = s.Setup with { OwnerCreated = true, Finished = true },
        })
        {
            Before = app => app.Use((ctx, next) =>
            {
                ctx.Connection.RemoteIpAddress = caller;
                return next(ctx);
            }),
            ExtraServices = services =>
            {
                if (limiter is not null)
                {
                    services.RemoveAll<SearchRateLimiter>();
                    services.AddSingleton(limiter);
                }
            },
        };
        var index = f.Services.GetRequiredService<SearchIndex>();
        index.ReplaceRegion(Region, new RegionFeed(Region, "One", 0, false, true,
        [
            new ParcelFeed(PubId, "The Pub", "good beer", 0x1000, 0, 512, 0, Guid.Empty, Guid.NewGuid(), Guid.Empty, false, 1, 2, 3, Guid.Empty, false, PubInfo),
            new ParcelFeed(LandId, "Hill <&> Lot", "", 0x4, 0, 1024, 750, Guid.Empty, Guid.NewGuid(), Guid.Empty, false, 12.5f, 20, 30, Guid.Empty, false, LandInfo),
        ], []));
        index.SetOnline(new HashSet<Guid> { Region });
        index.ReplaceClassifieds(
        [
            new ClassifiedEntry(AdId, Guid.Parse("50000000-0000-0000-0000-000000000005"), 1700000000, 1800000000, 3, "Fresh Bread",
                "Baked daily", PubId, 1, Guid.Parse("60000000-0000-0000-0000-000000000006"), "One", "<256012, 256034, 22>", "The Pub", 4, 50),
        ]);
        index.ReplaceEvents(
        [
            new EventRow(7, EventPoster, "Barn <Dance>", "Fiddles & reels", "Club", 23, EventStart(f), 90, Region, PubId, "The Pub",
                12.7f, 20.2f, 30.9f, 0, false, null, null),
        ]);
        return f;
    }

    /// <summary>The test event starts an hour after the test clock's now.</summary>
    private static long EventStart(LauncherFactory f) => f.Time.GetUtcNow().ToUnixTimeSeconds() + 3600;

    private static readonly Guid EventPoster = Guid.Parse("70000000-0000-0000-0000-000000000007");

    private static string Call(string method, params (string Name, string Value)[] members)
    {
        var sb = new StringBuilder($"<?xml version=\"1.0\"?><methodCall><methodName>{method}</methodName><params><param><value><struct>");
        foreach (var (name, value) in members)
            sb.Append("<member><name>").Append(name).Append("</name><value><string>")
                .Append(System.Security.SecurityElement.Escape(value)).Append("</string></value></member>");
        return sb.Append("</struct></value></param></params></methodCall>").ToString();
    }

    private static async Task<(HttpResponseMessage Response, string Xml)> Post(HttpClient client, string body)
    {
        var r = await client.PostAsync(Path, new StringContent(body, Encoding.UTF8, "text/xml"), Ct);
        return (r, await r.Content.ReadAsStringAsync(Ct));
    }

    private static XElement Answer(string xml) =>
        XDocument.Parse(xml).Root!.Element("params")!.Element("param")!.Element("value")!.Element("struct")!;

    private static XElement Value(XElement s, string name) =>
        Assert.Single(s.Elements("member"), m => m.Element("name")!.Value == name).Element("value")!;

    private static List<XElement> Rows(XElement s) =>
        Value(s, "data").Element("array")!.Element("data")!.Elements("value").Select(v => v.Element("struct")!).ToList();

    private static void Is(XElement s, string name, string type, string text)
    {
        var v = Value(s, name);
        var typed = Assert.Single(v.Elements());
        Assert.Equal(type, typed.Name.LocalName);
        Assert.Equal(text, typed.Value);
    }

    private static readonly IPAddress Remote = IPAddress.Parse("198.18.0.7");

    [Fact]
    public async Task Places_answer_has_the_fields_the_module_reads()
    {
        await using var f = Rig(Remote);

        var (r, xml) = await Post(f.CreateClient(), Call("dir_places_query",
            ("text", "pub"), ("flags", Maturity.ToString()), ("category", "0"), ("sim_name", ""), ("query_start", "0")));

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var s = Answer(xml);
        Is(s, "success", "boolean", "1");
        Is(s, "errorMessage", "string", "");
        var row = Assert.Single(Rows(s));
        // The id the viewer asks ParcelInfoRequest with: the region handle and a point in the parcel, not the parcel's own id.
        Is(row, "parcel_id", "string", PubInfo.ToString());
        Is(row, "name", "string", "The Pub");
        Is(row, "for_sale", "boolean", "0");
        Is(row, "auction", "boolean", "0");
        Is(row, "dwell", "double", "0");
    }

    [Fact]
    public async Task Land_answer_has_landing_point_with_slashes()
    {
        await using var f = Rig(Remote);

        var (_, xml) = await Post(f.CreateClient(), Call("dir_land_query",
            ("flags", Maturity.ToString()), ("type", "4294967295"), ("price", "0"), ("area", "0"), ("query_start", "0")));

        var s = Answer(xml);
        Is(s, "success", "boolean", "1");
        var row = Assert.Single(Rows(s));
        Is(row, "parcel_id", "string", LandInfo.ToString());
        Is(row, "name", "string", "Hill <&> Lot");
        Is(row, "auction", "boolean", "0");
        Is(row, "for_sale", "boolean", "1");
        Is(row, "sale_price", "int", "750");
        Is(row, "area", "int", "1024");
        Is(row, "region_UUID", "string", Region.ToString());
        Is(row, "landing_point", "string", "12.5/20/30");
    }

    [Fact]
    public async Task Classified_list_has_the_fields_the_module_reads()
    {
        await using var f = Rig(Remote);

        var (_, xml) = await Post(f.CreateClient(), Call("dir_classified_query",
            ("text", "bread"), ("flags", Maturity.ToString()), ("category", "0"), ("query_start", "0")));

        var row = Assert.Single(Rows(Answer(xml)));
        Is(row, "classifiedid", "string", AdId.ToString());
        Is(row, "name", "string", "Fresh Bread");
        Is(row, "classifiedflags", "int", "4");
        Is(row, "creation_date", "int", "1700000000");
        Is(row, "expiration_date", "int", "1800000000");
        Is(row, "priceforlisting", "int", "50");
    }

    [Fact]
    public async Task Classified_info_row()
    {
        await using var f = Rig(Remote);

        var (_, xml) = await Post(f.CreateClient(), Call("classifieds_info_query", ("classifiedID", AdId.ToString())));

        var s = Answer(xml);
        Is(s, "success", "boolean", "1");
        var row = Assert.Single(Rows(s));
        Is(row, "classifieduuid", "string", AdId.ToString());
        Is(row, "creatoruuid", "string", "50000000-0000-0000-0000-000000000005");
        Is(row, "creationdate", "int", "1700000000");
        Is(row, "expirationdate", "int", "1800000000");
        Is(row, "category", "int", "3");
        Is(row, "name", "string", "Fresh Bread");
        Is(row, "description", "string", "Baked daily");
        Is(row, "parceluuid", "string", PubId.ToString());
        Is(row, "parentestate", "int", "1");
        Is(row, "snapshotuuid", "string", "60000000-0000-0000-0000-000000000006");
        Is(row, "simname", "string", "One");
        Is(row, "posglobal", "string", "<256012, 256034, 22>");
        Is(row, "parcelname", "string", "The Pub");
        Is(row, "classifiedflags", "int", "4");
        Is(row, "priceforlisting", "int", "50");

        var (_, unknown) = await Post(f.CreateClient(), Call("classifieds_info_query", ("classifiedID", Guid.NewGuid().ToString())));
        Is(Answer(unknown), "success", "boolean", "1");
        Assert.Empty(Rows(Answer(unknown)));
        var (_, junk) = await Post(f.CreateClient(), Call("classifieds_info_query", ("classifiedID", "nope")));
        Assert.Empty(Rows(Answer(junk)));
    }

    [Theory]
    [InlineData("dir_popular_query")]
    public async Task Popular_answers_empty(string method)
    {
        await using var f = Rig(Remote);

        var (r, xml) = await Post(f.CreateClient(), Call(method, ("flags", "0"), ("text", ""), ("eventID", "1")));

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var s = Answer(xml);
        Is(s, "success", "boolean", "1");
        Is(s, "errorMessage", "string", "");
        Assert.Empty(Rows(s));
    }

    [Fact]
    public async Task Events_list_has_the_fields_the_module_reads()
    {
        await using var f = Rig(Remote);

        var (r, xml) = await Post(f.CreateClient(), Call("dir_events_query", ("text", "u|0|"), ("flags", Maturity.ToString()), ("query_start", "0")));

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var s = Answer(xml);
        Is(s, "success", "boolean", "1");
        var row = Assert.Single(Rows(s));
        Is(row, "owner_id", "string", EventPoster.ToString());
        Is(row, "name", "string", "Barn <Dance>");
        Is(row, "event_id", "int", "7");
        Is(row, "date", "string", GridTime.ViewerDate(EventStart(f)));
        Is(row, "unix_time", "int", EventStart(f).ToString());
        Is(row, "event_flags", "int", "0");
        Is(row, "landing_point", "string", "12,20,30");
    }

    [Fact]
    public async Task Event_markers_get_a_comma_landing_point()
    {
        await using var f = Rig(Remote);

        var (_, xml) = await Post(f.CreateClient(), Call("dir_events_query", ("text", "u|0"), ("flags", (0x1000000u | 163840u).ToString()), ("query_start", "0")));

        var row = Assert.Single(Rows(Answer(xml)));
        var point = Assert.Single(row.Elements("member"), m => m.Element("name")!.Value == "landing_point").Element("value")!.Value;
        Assert.Equal(3, point.Split(',').Length);
        Assert.All(point.Split(','), part => Assert.True(uint.TryParse(part, out _)));
    }

    [Fact]
    public async Task Event_info_row()
    {
        await using var f = Rig(Remote);

        var (_, xml) = await Post(f.CreateClient(), Call("event_info_query", ("eventID", "7")));

        var s = Answer(xml);
        Is(s, "success", "boolean", "1");
        var row = Assert.Single(Rows(s));
        Is(row, "event_id", "int", "7");
        Is(row, "creator", "string", EventPoster.ToString());
        Is(row, "name", "string", "Barn <Dance>");
        Is(row, "category", "string", "Nightlife/Entertainment");
        Is(row, "description", "string", "Fiddles & reels");
        Is(row, "date", "string", GridTime.ViewerDate(EventStart(f)));
        Is(row, "dateUTC", "int", EventStart(f).ToString());
        Is(row, "duration", "int", "90");
        Is(row, "covercharge", "int", "0");
        Is(row, "coveramount", "int", "0");
        Is(row, "simname", "string", "One");
        Is(row, "globalposition", "string", "<12.7, 20.2, 30.9>");
        Is(row, "eventflags", "int", "0");
    }

    [Theory]
    [InlineData("8")]
    [InlineData("abc")]
    [InlineData("")]
    [InlineData("-1")]
    public async Task Unknown_event_is_empty(string id)
    {
        await using var f = Rig(Remote);

        var (_, xml) = await Post(f.CreateClient(), Call("event_info_query", ("eventID", id)));

        Is(Answer(xml), "success", "boolean", "1");
        Assert.Empty(Rows(Answer(xml)));
    }

    [Fact]
    public async Task Ended_event_is_empty()
    {
        await using var f = Rig(Remote);
        f.Time.Advance(TimeSpan.FromHours(3));

        var (_, xml) = await Post(f.CreateClient(), Call("event_info_query", ("eventID", "7")));

        Assert.Empty(Rows(Answer(xml)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("x|y")]
    [InlineData("|||")]
    [InlineData("999999999|0|")]
    [InlineData("-999999999|0|")]
    [InlineData("367|0|")]
    public async Task Odd_event_text_answers_empty_not_a_fault(string text)
    {
        await using var f = Rig(Remote);

        var (r, xml) = await Post(f.CreateClient(), Call("dir_events_query", ("text", text), ("flags", "x"), ("query_start", "q")));

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Is(Answer(xml), "success", "boolean", "1");
        Assert.Empty(Rows(Answer(xml)));
    }

    [Fact]
    public async Task The_same_query_with_upcoming_or_today_finds_the_event()
    {
        await using var f = Rig(Remote);

        foreach (var text in new[] { "u|0|", "0|0|" })
        {
            var (_, xml) = await Post(f.CreateClient(), Call("dir_events_query", ("text", text), ("flags", "x"), ("query_start", "q")));
            Assert.Single(Rows(Answer(xml)));
        }
    }

    [Fact]
    public async Task Unknown_method_is_not_success()
    {
        await using var f = Rig(Remote);

        var (r, xml) = await Post(f.CreateClient(), Call("dir_nothing_query"));

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var s = Answer(xml);
        Is(s, "success", "boolean", "0");
        Is(s, "errorMessage", "string", "Unknown search request");
        Assert.Empty(Rows(s));
    }

    [Fact]
    public async Task Unreadable_body_is_400()
    {
        await using var f = Rig(Remote);

        var (r, _) = await Post(f.CreateClient(), "not xml at all");

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact]
    public async Task Odd_input_answers_empty()
    {
        await using var f = Rig(Remote);
        var client = f.CreateClient();

        foreach (var body in new[]
        {
            Call("dir_places_query", ("text", "pub"), ("flags", "abc"), ("category", "x"), ("sim_name", ""), ("query_start", "-5")),
            Call("dir_places_query", ("text", ""), ("flags", Maturity.ToString()), ("category", "0"), ("sim_name", ""), ("query_start", "9999999999")),
            Call("dir_places_query"),
            Call("dir_land_query", ("flags", "abc"), ("type", "?"), ("price", "1.5"), ("area", ""), ("query_start", "-1")),
            Call("dir_classified_query", ("text", ""), ("flags", "abc"), ("category", "-3"), ("query_start", "-5")),
        })
        {
            var (r, xml) = await Post(client, body);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Is(Answer(xml), "success", "boolean", "1");
            _ = Rows(Answer(xml));
        }

        // A bad number counts as 0: flags "abc" is no maturity bit (General only), a negative start is the first page.
        var (_, first) = await Post(client, Call("dir_places_query", ("text", "pub"), ("flags", "abc"), ("category", "0"), ("sim_name", ""), ("query_start", "-5")));
        Assert.Single(Rows(Answer(first)));
        var (_, empty) = await Post(client, Call("dir_places_query", ("text", ""), ("flags", Maturity.ToString()), ("category", "0"), ("sim_name", ""), ("query_start", "9999999999")));
        Assert.Empty(Rows(Answer(empty)));
    }

    [Fact]
    public async Task Remote_address_is_rate_limited_loopback_is_not()
    {
        var time = new FakeTimeProvider();
        var limiter = new SearchRateLimiter(time);
        var body = Call("dir_popular_query");

        await using (var remote = Rig(Remote, limiter: limiter))
        {
            var client = remote.CreateClient();
            for (var i = 0; i < 100; i++) Assert.Equal(HttpStatusCode.OK, (await Post(client, body)).Response.StatusCode);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await Post(client, body)).Response.StatusCode);
        }

        await using var local = Rig(IPAddress.Loopback, limiter: new SearchRateLimiter(time));
        var lc = local.CreateClient();
        for (var i = 0; i < 300; i++) Assert.Equal(HttpStatusCode.OK, (await Post(lc, body)).Response.StatusCode);
    }

    [Fact]
    public async Task Search_query_is_reachable_outside_admin_networks()
    {
        // Region Servers ask from other computers; the owner's staff networks don't cover them.
        await using var f = Rig(Remote);
        f.Store.Save(f.Store.LoadOrCreate() with { Security = f.Store.LoadOrCreate().Security with { AdminNetworks = ["10.0.0.0/8"] } });
        var client = f.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await Post(client, Call("dir_popular_query"))).Response.StatusCode);
        var upper = await client.PostAsync("/SEARCH/v1/Query", new StringContent(Call("dir_popular_query"), Encoding.UTF8, "text/xml"), Ct);
        Assert.Equal(HttpStatusCode.OK, upper.StatusCode);

        // Only the query itself: the web port's feed, and anything under the query's path, stay behind the list.
        foreach (var other in new[] { "/search/v1/feed", "/search/v1/query/more", "/search/v1/queryx" })
        {
            var r = await client.PostAsync(other, new StringContent("{}", Encoding.UTF8, "application/json"), Ct);
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
            Assert.Empty(await r.Content.ReadAsByteArrayAsync(Ct));
        }
    }

    [Fact]
    public async Task Missing_address_counts_as_remote()
    {
        await using var f = Rig(caller: null, limiter: new SearchRateLimiter(new FakeTimeProvider()));
        var client = f.CreateClient();
        var body = Call("dir_popular_query");

        for (var i = 0; i < 100; i++) Assert.Equal(HttpStatusCode.OK, (await Post(client, body)).Response.StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await Post(client, body)).Response.StatusCode);
    }

    [Fact]
    public void Limiter_refills_fifty_a_second_and_keeps_addresses_apart()
    {
        var time = new FakeTimeProvider();
        var limiter = new SearchRateLimiter(time);
        var a = IPAddress.Parse("198.18.0.1");
        var b = IPAddress.Parse("198.18.0.2");

        for (var i = 0; i < 100; i++) Assert.True(limiter.Allow(a));
        Assert.False(limiter.Allow(a));
        Assert.True(limiter.Allow(b));
        time.Advance(TimeSpan.FromSeconds(1));
        for (var i = 0; i < 50; i++) Assert.True(limiter.Allow(a));
        Assert.False(limiter.Allow(a));
        time.Advance(TimeSpan.FromMinutes(5));
        for (var i = 0; i < 100; i++) Assert.True(limiter.Allow(a));
        Assert.False(limiter.Allow(a));
    }

    /// <summary>One IPv6 home or server is given a whole /64, so every address in it shares one limit; IPv4 stays per address.</summary>
    [Fact]
    public void Limiter_counts_an_ipv6_slash_64_as_one_caller()
    {
        var limiter = new SearchRateLimiter(new FakeTimeProvider());
        var one = IPAddress.Parse("2001:db8:1:2::1");
        var sameNetwork = IPAddress.Parse("2001:db8:1:2:ffff:abcd:0:7");
        var otherNetwork = IPAddress.Parse("2001:db8:1:3::1");

        for (var i = 0; i < 100; i++) Assert.True(limiter.Allow(i % 2 == 0 ? one : IPAddress.Parse($"2001:db8:1:2::{i + 2:x}")));

        Assert.False(limiter.Allow(one));
        Assert.False(limiter.Allow(sameNetwork));
        Assert.True(limiter.Allow(otherNetwork));
        Assert.True(limiter.Allow(IPAddress.Parse("::ffff:198.18.0.9")));
        Assert.True(limiter.Allow(IPAddress.IPv6Loopback));
        Assert.Equal(3, limiter.Count);
    }

    [Fact]
    public void Limiter_remembers_at_most_4096_addresses_dropping_the_oldest()
    {
        var limiter = new SearchRateLimiter(new FakeTimeProvider());
        var first = IPAddress.Parse("10.0.0.1");
        for (var i = 0; i < 100; i++) limiter.Allow(first);
        Assert.False(limiter.Allow(first));

        for (var i = 0; i < 4096; i++) limiter.Allow(new IPAddress([10, 1, (byte)(i / 256), (byte)(i % 256)]));

        Assert.True(limiter.Count <= 4096);
        // The first address was the oldest: it was dropped, so it starts with a full burst again.
        Assert.True(limiter.Allow(first));
    }

    [Fact]
    public void Economy_response_unchanged()
    {
        var xml = XmlRpc.Response(
        [
            ("success", true),
            ("errorMessage", ""),
            ("errorURI", "https://x/"),
            ("membership", new (string, object)[] { ("upgrade", false), ("action", ""), ("levels", Array.Empty<(string, object)>()) }),
            ("currency", new (string, object)[] { ("estimatedCost", 250) }),
        ]);

        Assert.Equal(
            "<?xml version=\"1.0\"?><methodResponse><params><param><value><struct>"
            + "<member><name>success</name><value><boolean>1</boolean></value></member>"
            + "<member><name>errorMessage</name><value><string></string></value></member>"
            + "<member><name>errorURI</name><value><string>https://x/</string></value></member>"
            + "<member><name>membership</name><value><struct>"
            + "<member><name>upgrade</name><value><boolean>0</boolean></value></member>"
            + "<member><name>action</name><value><string></string></value></member>"
            + "<member><name>levels</name><value><struct></struct></value></member>"
            + "</struct></value></member>"
            + "<member><name>currency</name><value><struct><member><name>estimatedCost</name><value><int>250</int></value></member></struct></value></member>"
            + "</struct></value></param></params></methodResponse>", xml);
    }

    [Fact]
    public void Response_writes_an_array_of_structs()
    {
        var rows = new List<IEnumerable<(string, object)>>
        {
            new (string, object)[] { ("a", 1), ("d", 0.5) },
            new (string, object)[] { ("a", 2) },
        };

        var xml = XmlRpc.Response([("data", rows), ("none", new List<IEnumerable<(string, object)>>())]);

        Assert.Equal(
            "<?xml version=\"1.0\"?><methodResponse><params><param><value><struct>"
            + "<member><name>data</name><value><array><data>"
            + "<value><struct><member><name>a</name><value><int>1</int></value></member><member><name>d</name><value><double>0.5</double></value></member></struct></value>"
            + "<value><struct><member><name>a</name><value><int>2</int></value></member></struct></value>"
            + "</data></array></value></member>"
            + "<member><name>none</name><value><array><data></data></array></value></member>"
            + "</struct></value></param></params></methodResponse>", xml);
    }
}
