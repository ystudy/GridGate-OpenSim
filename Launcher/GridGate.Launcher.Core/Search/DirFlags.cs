using GridGate.Launcher.Core.Grid;

namespace GridGate.Launcher.Core.Search;

/// <summary>
/// The bits the viewer's search queries and OpenSim's parcels carry, copied from OpenMetaverse (bin/OpenMetaverse.dll):
/// <c>DirectoryManager.DirFindFlags</c>, <c>.SearchTypeFlags</c>, <c>.ClassifiedQueryFlags</c>, <c>.ClassifiedFlags</c>
/// and <c>ParcelFlags</c>. The launcher has no OpenMetaverse reference; a test pins every value.
/// </summary>
public static class DirFlags
{
    // DirFindFlags: the flags of dir_places_query and dir_land_query.
    public const uint DateEvents = 0x20;
    public const uint ForSale = 0x80;
    public const uint SortAsc = 0x8000;
    public const uint PricesSort = 0x10000;
    public const uint PerMeterSort = 0x20000;
    public const uint AreaSort = 0x40000;
    public const uint NameSort = 0x80000;
    public const uint LimitByPrice = 0x100000;
    public const uint LimitByArea = 0x200000;
    public const uint IncludePG = 0x1000000;
    public const uint IncludeMature = 0x2000000;
    public const uint IncludeAdult = 0x4000000;

    // SearchTypeFlags: dir_land_query's type. Any is -1 (all bits).
    public const uint TypeAuction = 0x2;
    public const uint TypeMainland = 0x8;
    public const uint TypeEstate = 0x10;

    // ClassifiedQueryFlags: dir_classified_query's flags.
    public const uint ClassifiedPG = 0x4;
    public const uint ClassifiedMature = 0x8;
    public const uint ClassifiedAdult = 0x40;

    /// <summary>ClassifiedFlags.Mature: the poster marked the classified mature.</summary>
    public const int ClassifiedMatureFlag = 0x2;

    // ParcelFlags.
    public const uint ShowInSearch = ListedParcels.ShowInSearch;
    public const uint MatureContent = ListedParcels.MatureContent;
    public const uint ForSaleParcel = 0x4;

    /// <summary>A parcel's rating, 0 General, 1 Moderate, 2 Adult: <see cref="ListedParcels.RatingOf"/>.</summary>
    public static int RatingOf(int maturity, int category, uint flags) => ListedParcels.RatingOf(maturity, category, flags);

    /// <summary>
    /// Whether a place or land query's maturity bits allow <paramref name="rating"/>. A viewer that sends none of the three
    /// bits (an old one) gets General only.
    /// </summary>
    public static bool Allows(uint queryFlags, int rating) =>
        Allows(queryFlags, rating, IncludePG, IncludeMature, IncludeAdult);

    /// <summary>The same for a classified query's bits; a classified marked mature counts as Moderate.</summary>
    public static bool AllowsClassified(uint queryFlags, int classifiedFlags) =>
        Allows(queryFlags, (classifiedFlags & ClassifiedMatureFlag) != 0 ? 1 : 0, ClassifiedPG, ClassifiedMature, ClassifiedAdult);

    private static bool Allows(uint queryFlags, int rating, uint pg, uint mature, uint adult)
    {
        if ((queryFlags & (pg | mature | adult)) == 0) queryFlags = pg;
        return rating switch
        {
            0 => (queryFlags & pg) != 0,
            1 => (queryFlags & mature) != 0,
            _ => (queryFlags & adult) != 0,
        };
    }
}
