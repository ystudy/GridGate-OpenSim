using System.Text.Json;
using GridGate.Search.Wire;
using Xunit;

namespace GridGate.Launcher.Tests;

public sealed class SearchFeedWireTests
{
    private static ParcelFeed Parcel(int n, string name = "The Pub") => new(
        new Guid(n, 0, 0, new byte[8]), name, "A friendly place", 0x1000, 3, 512, 100,
        Guid.Empty, new Guid(n, 1, 0, new byte[8]), Guid.Empty, false, 128.5f, 64f, 22.25f,
        new Guid(n, 2, 0, new byte[8]), false, new Guid(n, 3, 0, new byte[8]));

    private static ObjectFeed Obj(int n, string name = "Chair") => new(
        new Guid(n, 0, 1, new byte[8]), new Guid(n, 0, 0, new byte[8]), name, "Sit here",
        new Guid(n, 1, 0, new byte[8]), 1.5f, 2.5f, 3.5f, 10);

    private static RegionFeed Feed(IReadOnlyList<ParcelFeed> parcels, IReadOnlyList<ObjectFeed> objects) =>
        new(new Guid(9, 0, 0, new byte[8]), "Café", 1, false, true, parcels, objects);

    [Fact]
    public void Round_trip_keeps_every_field()
    {
        var feed = Feed([Parcel(1), Parcel(2, "Café")], [Obj(1), Obj(2)]);
        var json = JsonSerializer.Serialize(feed, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var back = JsonSerializer.Deserialize<RegionFeed>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(feed.RegionId, back.RegionId);
        Assert.Equal(feed.Name, back.Name);
        Assert.Equal(feed.Maturity, back.Maturity);
        Assert.Equal(feed.BlockSearch, back.BlockSearch);
        Assert.Equal(feed.PublicAccess, back.PublicAccess);
        Assert.Equal(feed.Parcels, back.Parcels);
        Assert.Equal(feed.Objects, back.Objects);
        Assert.Contains("\"regionId\"", json);
    }

    [Fact]
    public void Checksum_ignores_order()
    {
        var a = Feed([Parcel(1), Parcel(2)], [Obj(1), Obj(2)]);
        var b = Feed([Parcel(2), Parcel(1)], [Obj(2), Obj(1)]);
        var sum = FeedChecksum.Of(a);
        Assert.Equal(sum, FeedChecksum.Of(b));
        Assert.Matches("^[0-9a-f]{64}$", sum);
    }

    [Fact]
    public void Checksum_changes_with_a_name()
    {
        var a = Feed([Parcel(1)], [Obj(1)]);
        var b = Feed([Parcel(1, "The Bar")], [Obj(1)]);
        var c = Feed([Parcel(1)], [Obj(1, "Table")]);
        Assert.NotEqual(FeedChecksum.Of(a), FeedChecksum.Of(b));
        Assert.NotEqual(FeedChecksum.Of(a), FeedChecksum.Of(c));
    }

    [Fact]
    public void Limits_have_the_agreed_values()
    {
        Assert.Equal(8 * 1024 * 1024, FeedLimits.MaxBodyBytes);
        Assert.Equal(20_000, FeedLimits.MaxParcels);
        Assert.Equal(50_000, FeedLimits.MaxObjects);
        Assert.Equal(255, FeedLimits.MaxName);
        Assert.Equal(255, FeedLimits.MaxDescription);
    }
}
