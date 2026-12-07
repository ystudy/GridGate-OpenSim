using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using GridGate.Search.Wire;
using log4net;
using Mono.Addins;
using Nini.Config;
using OpenMetaverse;
using OpenSim.Framework;
using OpenSim.Region.Framework.Interfaces;
using OpenSim.Region.Framework.Scenes;

namespace GridGate.Region.Search
{
    /// <summary>
    /// GridGate's region search feed (search design §6.2): about 10 minutes after the region is loaded, then every 10
    /// minutes, it sends the region's parcels and its "Show in search" objects to the launcher's search service, only when
    /// they changed since the last send that arrived or that send is 6 hours old. On only when
    /// <c>[GridGateSearch] ServiceURI</c> and <c>RegionKey</c> are both set (the launcher writes them), and the address is
    /// plain http to this computer or https with <c>ServiceFingerprint</c>, the certificate to trust (a Region Server).
    /// </summary>
    /// <remarks>
    /// The objects come from <see cref="FlaggedObjects"/>, kept from the scene's own events (objects loaded, added, arriving,
    /// removed, and the viewer's "Show in search" checkbox): no wake walks every object in the region.
    /// </remarks>
    [Extension(Path = "/OpenSim/RegionModules", NodeName = "RegionModule", Id = ModuleName)]
    public sealed class GridGateSearchModule : INonSharedRegionModule
    {
        public const string ModuleName = "GridGateSearch";

        private static readonly ILog Log = LogManager.GetLogger(MethodBase.GetCurrentMethod()!.DeclaringType);
        private static readonly TimeSpan FirstWake = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan FirstWakeSpread = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan Period = TimeSpan.FromMinutes(10);

        /// <summary>An unchanged copy is sent again this long after the last one that arrived, in case the service lost it.</summary>
        internal static readonly TimeSpan ResendUnchangedAfter = TimeSpan.FromHours(6);
        private const uint AccessLimitedFlags = (uint)(ParcelFlags.UseAccessList | ParcelFlags.UseAccessGroup);

        private readonly FlaggedObjects _flagged = new FlaggedObjects();
        private Scene? _scene;
        private ITimer? _timer;
        private string _regionName = "";
        private string? _lastSent;
        private DateTimeOffset _lastSentAt;
        private int _busy;
        private bool _warnedCounts;
        private bool _warnedSize;
        private bool _warnedInfoId;

        public bool Enabled { get; private set; }

        /// <summary>The clock the timer runs on; tests set their own.</summary>
        internal TimeProvider Time { get; set; } = TimeProvider.System;

        /// <summary>Where copies go: the HTTP client once the module is on, unless a test set its own first.</summary>
        internal ISearchSender? Sender { get; set; }

        public string Name => ModuleName;

        public Type? ReplaceableInterface => null;

        public void Initialise(IConfigSource source)
        {
            var config = source.Configs["GridGateSearch"];
            var uri = config?.GetString("ServiceURI", "")?.Trim() ?? "";
            var key = config?.GetString("RegionKey", "")?.Trim() ?? "";
            if (uri.Length == 0 || key.Length == 0)
            {
                Log.Info("[GRIDGATE SEARCH]: [GridGateSearch] ServiceURI and RegionKey are not both set; the search feed is off.");
                return;
            }
            if (!Uri.TryCreate(uri, UriKind.Absolute, out var serviceUri))
            {
                Log.WarnFormat("[GRIDGATE SEARCH]: [GridGateSearch] ServiceURI {0} is not an address; the search feed is off.", uri);
                return;
            }
            var fingerprint = config!.GetString("ServiceFingerprint", "")?.Trim();
            if (SearchFeedClient.Refusal(serviceUri, fingerprint) is { } refused)
            {
                Log.WarnFormat("[GRIDGATE SEARCH]: [GridGateSearch] ServiceURI {0} can't be used ({1}); the search feed is off.", uri, refused);
                return;
            }
            Sender ??= new SearchFeedClient(serviceUri, key, fingerprint,
                why => Log.WarnFormat("[GRIDGATE SEARCH]: Region {0} could not send its search copy ({1}); it tries again every 10 minutes.", _regionName, why));
            Enabled = true;
        }

        public void AddRegion(Scene scene)
        {
            if (!Enabled) return;
            _scene = scene;
            _regionName = scene.RegionInfo.RegionName;
        }

        public void RegionLoaded(Scene scene)
        {
            if (!Enabled) return;
            var events = scene.EventManager;
            events.OnSceneObjectLoaded += _flagged.Check;
            events.OnObjectAddedToScene += _flagged.Check;
            events.OnIncomingSceneObject += _flagged.Check;
            events.OnObjectBeingRemovedFromScene += _flagged.Remove;
            events.OnNewClient += OnNewClient;
            var first = FirstWake + TimeSpan.FromMilliseconds(Random.Shared.NextDouble() * FirstWakeSpread.TotalMilliseconds);
            _timer = Time.CreateTimer(_ => WakeSafely(), null, first, Period);
        }

        public void RemoveRegion(Scene scene)
        {
            if (!Enabled) return;
            _timer?.Dispose();
            _timer = null;
            var events = scene.EventManager;
            events.OnSceneObjectLoaded -= _flagged.Check;
            events.OnObjectAddedToScene -= _flagged.Check;
            events.OnIncomingSceneObject -= _flagged.Check;
            events.OnObjectBeingRemovedFromScene -= _flagged.Remove;
            events.OnNewClient -= OnNewClient;
            (Sender as IDisposable)?.Dispose();
            Sender = null;
            _scene = null;
        }

        public void Close()
        {
        }

        // The scene's own handler subscribed first (Scene.SubscribeToClientEvents runs before OnNewClient), so the flag is
        // already applied, or refused, when this runs.
        private void OnNewClient(IClientAPI client) => client.OnObjectIncludeInSearch += OnObjectIncludeInSearch;

        private void OnObjectIncludeInSearch(IClientAPI client, bool include, uint localId) =>
            _flagged.Check(_scene?.GetGroupByPrim(localId));

        // Runs on the timer's thread; a thread-pool exception would end the region process.
        private void WakeSafely()
        {
            try
            {
                _ = WakeAsync().ContinueWith(
                    t => Log.WarnFormat("[GRIDGATE SEARCH]: The search send failed: {0}", t.Exception?.GetBaseException().Message),
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            }
            catch (Exception e)
            {
                Log.WarnFormat("[GRIDGATE SEARCH]: The search wake failed: {0}", e.Message);
            }
        }

        /// <summary>
        /// Builds the region's copy and sends it when it differs from the last one that arrived, or when that one arrived
        /// <see cref="ResendUnchangedAfter"/> ago or more.
        /// </summary>
        internal async Task WakeAsync()
        {
            var scene = _scene;
            var sender = Sender;
            if (scene is null || sender is null) return;
            // A send still waiting (at most its 30-second timeout) is never overlapped.
            if (Interlocked.Exchange(ref _busy, 1) == 1) return;
            try
            {
                var feed = Fitted(Build(scene));
                var checksum = FeedChecksum.Of(feed);
                var now = Time.GetUtcNow();
                if (checksum == _lastSent && now - _lastSentAt < ResendUnchangedAfter) return;
                if (await sender.SendAsync(feed, CancellationToken.None).ConfigureAwait(false))
                {
                    _lastSent = checksum;
                    _lastSentAt = now;
                }
            }
            finally
            {
                Volatile.Write(ref _busy, 0);
            }
        }

        private RegionFeed Build(Scene scene)
        {
            var land = scene.LandChannel;
            var parcels = new List<ParcelFeed>();
            if (land is not null)
            {
                foreach (var parcel in land.AllParcels())
                {
                    if (parcel?.LandData is not { } d) continue;
                    var infoId = parcel.LandData.FakeID.Guid;
                    if (infoId == Guid.Empty)
                    {
                        // The service refuses a whole copy that holds a parcel without one, so this parcel stays out.
                        if (!_warnedInfoId)
                        {
                            _warnedInfoId = true;
                            Log.WarnFormat("[GRIDGATE SEARCH]: Region {0} has a parcel ({1}) with no id to open it by; it is left out of the search copy.",
                                scene.RegionInfo.RegionName, d.Name);
                        }
                        continue;
                    }
                    parcels.Add(new ParcelFeed(
                        d.GlobalID.Guid,
                        Trim(d.Name, FeedLimits.MaxName),
                        Trim(d.Description, FeedLimits.MaxDescription),
                        d.Flags,
                        (int)d.Category,
                        d.Area,
                        d.SalePrice,
                        d.AuthBuyerID.Guid,
                        d.OwnerID.Guid,
                        d.GroupID.Guid,
                        d.IsGroupOwned,
                        Finite(d.UserLocation.X),
                        Finite(d.UserLocation.Y),
                        Finite(d.UserLocation.Z),
                        d.SnapshotID.Guid,
                        (d.Flags & AccessLimitedFlags) != 0,
                        infoId));
                }
            }

            var objects = new List<ObjectFeed>();
            foreach (var group in _flagged.Current())
            {
                var root = group.RootPart;
                var abs = group.AbsolutePosition;
                var pos = new Vector3(Finite(abs.X), Finite(abs.Y), Finite(abs.Z));
                var parcelId = land?.GetLandObjectClippedXY(pos.X, pos.Y)?.LandData?.GlobalID.Guid ?? Guid.Empty;
                objects.Add(new ObjectFeed(
                    group.UUID.Guid,
                    parcelId,
                    Trim(group.Name, FeedLimits.MaxName),
                    Trim(group.Description, FeedLimits.MaxDescription),
                    group.OwnerID.Guid,
                    pos.X,
                    pos.Y,
                    pos.Z,
                    root.ObjectSaleType != (byte)SaleType.Not ? root.SalePrice : 0));
            }

            var info = scene.RegionInfo;
            return new RegionFeed(
                info.RegionID.Guid,
                Trim(info.RegionName, FeedLimits.MaxName),
                info.RegionSettings.Maturity,
                info.RegionSettings.BlockShowInSearch,
                info.EstateSettings.PublicAccess,
                parcels,
                objects);
        }

        /// <summary>The copy within the service's limits, with a warning the first time each limit cuts it.</summary>
        private RegionFeed Fitted(RegionFeed feed)
        {
            var fitted = Fit(feed, FeedLimits.MaxParcels, FeedLimits.MaxObjects, FeedLimits.MaxBodyBytes);
            if (feed.Parcels.Count > FeedLimits.MaxParcels || feed.Objects.Count > FeedLimits.MaxObjects)
            {
                if (!_warnedCounts)
                {
                    _warnedCounts = true;
                    Log.WarnFormat("[GRIDGATE SEARCH]: Region {0} has {1} parcels and {2} objects for search, over the limits of {3} and {4}; the first by ID are sent.",
                        feed.Name, feed.Parcels.Count, feed.Objects.Count, FeedLimits.MaxParcels, FeedLimits.MaxObjects);
                }
            }
            else if (fitted.Parcels.Count < feed.Parcels.Count || fitted.Objects.Count < feed.Objects.Count)
            {
                if (!_warnedSize)
                {
                    _warnedSize = true;
                    Log.WarnFormat("[GRIDGATE SEARCH]: Region {0}'s search copy is over {1} bytes; {2} of {3} parcels and {4} of {5} objects, the first by ID, are sent.",
                        feed.Name, FeedLimits.MaxBodyBytes, fitted.Parcels.Count, feed.Parcels.Count, fitted.Objects.Count, feed.Objects.Count);
                }
            }
            return fitted;
        }

        /// <summary>
        /// Keeps a copy within what the service takes: at most <paramref name="maxParcels"/> parcels and
        /// <paramref name="maxObjects"/> objects, the first by ID, then as many objects (and if need be parcels) as fit in
        /// <paramref name="maxBytes"/>.
        /// </summary>
        internal static RegionFeed Fit(RegionFeed feed, int maxParcels, int maxObjects, int maxBytes)
        {
            var parcels = feed.Parcels.OrderBy(p => p.ParcelId).Take(maxParcels).ToList();
            var objects = feed.Objects.OrderBy(o => o.ObjectId).Take(maxObjects).ToList();
            var fitted = feed with { Parcels = parcels, Objects = objects };
            if (Fits(fitted, maxBytes)) return fitted;

            var keep = Largest(objects.Count, n => Fits(fitted with { Objects = objects.GetRange(0, n) }, maxBytes));
            fitted = fitted with { Objects = objects.GetRange(0, keep) };
            if (Fits(fitted, maxBytes)) return fitted;

            keep = Largest(parcels.Count, n => Fits(fitted with { Parcels = parcels.GetRange(0, n) }, maxBytes));
            return fitted with { Parcels = parcels.GetRange(0, keep) };
        }

        private static bool Fits(RegionFeed feed, int maxBytes) => SearchFeedClient.Serialize(feed).Length <= maxBytes;

        /// <summary>The largest n in 0..<paramref name="count"/> that <paramref name="fits"/> (0 when none do).</summary>
        private static int Largest(int count, Func<int, bool> fits)
        {
            int low = 0, high = count;
            while (low < high)
            {
                var mid = low + (high - low + 1) / 2;
                if (fits(mid)) low = mid;
                else high = mid - 1;
            }
            return low;
        }

        /// <summary>The number, or 0 for NaN or an infinity: JSON has neither, and one would make every send fail.</summary>
        internal static float Finite(float value) => float.IsFinite(value) ? value : 0f;

        /// <summary>Text cut to <paramref name="max"/> characters, never between the halves of a surrogate pair.</summary>
        internal static string Trim(string? text, int max)
        {
            if (string.IsNullOrEmpty(text)) return "";
            if (text.Length <= max) return text;
            var cut = char.IsHighSurrogate(text[max - 1]) ? max - 1 : max;
            return text.Substring(0, cut);
        }
    }
}
