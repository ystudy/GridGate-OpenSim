// The wire format of the search feed, shared by the region module (sender) and the
// launcher (receiver). BCL types only: both projects compile this one file.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GridGate.Search.Wire;

public sealed record RegionFeed(
    Guid RegionId,
    string Name,
    int Maturity,
    bool BlockSearch,
    bool PublicAccess,
    IReadOnlyList<ParcelFeed> Parcels,
    IReadOnlyList<ObjectFeed> Objects);

public sealed record ParcelFeed(
    Guid ParcelId,
    string Name,
    string Description,
    uint Flags,
    int Category,
    int Area,
    int SalePrice,
    Guid AuthBuyerId,
    Guid OwnerId,
    Guid GroupId,
    bool IsGroupOwned,
    float LandingX,
    float LandingY,
    float LandingZ,
    Guid SnapshotId,
    bool AccessLimited,
    Guid InfoId);

public sealed record ObjectFeed(
    Guid ObjectId,
    Guid ParcelId,
    string Name,
    string Description,
    Guid OwnerId,
    float X,
    float Y,
    float Z,
    int SalePrice);

public static class FeedLimits
{
    public const int MaxBodyBytes = 8 * 1024 * 1024;
    public const int MaxParcels = 20_000;
    public const int MaxObjects = 50_000;
    public const int MaxName = 255;
    public const int MaxDescription = 255;
}

public static class FeedChecksum
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>Lowercase hex SHA-256 of the feed's JSON, parcels and objects sorted by ID first.</summary>
    public static string Of(RegionFeed f)
    {
        var sorted = f with
        {
            Parcels = f.Parcels.OrderBy(p => p.ParcelId).ToList(),
            Objects = f.Objects.OrderBy(o => o.ObjectId).ToList(),
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(sorted, Options);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }
}
