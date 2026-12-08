using System.Globalization;
using System.Text.RegularExpressions;
using GridGate.Launcher.Core.Grid;
using GridGate.Launcher.Core.Ini;
using GridGate.Launcher.Core.Money;
using GridGate.Launcher.Core.Plans;
using GridGate.Launcher.Core.Search;
using GridGate.Launcher.Core.Security;
using GridGate.Launcher.Core.Settings;

namespace GridGate.Launcher.Core.Config;

/// <summary>
/// Turns the prototype INIs in the staged runtime into the Robust and region INIs. <paramref name="effective"/> is the
/// money gate (<see cref="MoneyRelease.Effective(MoneySettings)"/> unless a test opens it).
/// </summary>
public sealed class GridConfigWriter(LauncherPaths paths, Func<MoneySettings, MoneyMode>? effective = null)
{
    /// <summary>The region module's name, as OpenSim's <c>[Economy] EconomyModule</c> chooses it.</summary>
    public const string MoneyModuleName = "GridGateMoneyModule";

    /// <summary>GridGate's parcel traffic counter (addon-modules/GridGateTraffic), OpenSim's dwell module in every region.</summary>
    public const string TrafficModuleName = "GridGateTraffic";

    private static readonly string[] ThirdParties = ["outworldz.com", "hyperica.com", "gloebit.com"];

    // What a preset grid's own OpenSim.ini decides for the regions: these whole sections, and these single keys.
    private static readonly string[] PresetSections = ["Groups", "UserProfiles", "XBakes", "Search"];
    private static readonly (string Section, string Key)[] PresetKeys =
        [
            ("Messaging", "OfflineMessageURL"), ("Messaging", "MuteListModule"), ("Messaging", "MuteListURL"),
            ("SimulatorFeatures", "MapTileURL"), ("ClientStack.LindenCaps", "Cap_GetTexture"),
        ];

    // The keys in GridCommon.ini that name the grid's gatekeeper and home address.
    private static readonly (string Section, string Key)[] GatekeeperKeys =
    [
        ("Hypergrid", "HomeURI"), ("Hypergrid", "GatekeeperURI"), ("GridService", "Gatekeeper"), ("Messaging", "Gatekeeper"),
        ("HGInventoryAccessModule", "HomeURI"), ("HGInventoryAccessModule", "Gatekeeper"), ("HGAssetService", "HomeURI"),
        ("UserAgentService", "UserAgentServerURI"),
    ];

    /// <summary>
    /// Writes Robust's INIs and every program's. <paramref name="held"/> are regions stopped for now: their program
    /// runs without them until a world start.
    /// </summary>
    public void Write(LauncherSettings s, IReadOnlyList<IIniContributor> contributors, IReadOnlySet<Guid>? held = null)
    {
        var host = HostAddress.Effective(s.Hostname);
        var rt = paths.RuntimeOpenSim;
        var hypergrid = PlanCatalog.HypergridOn(s);
        var extra = s.Overrides.Concat(contributors.SelectMany(c => c.Contribute(s))).ToList();
        // Money and its helper belong to the grid that runs Robust; a server joined to another grid gets them by pairing
        // (money plan 3).
        var moneyHere = PlanCatalog.RunsRobust(s);
        var gate = effective ?? MoneyRelease.Effective;
        var money = MoneyPlace.ServiceHere(s, gate) ? MoneyFor(s) : RegionServerMoney(s, gate);
        var mode = MoneyPlace.GridMode(s, gate);
        // Gloebit (money plan 4): its own module, or, without a complete app on this computer, GridGate's module refusing
        // payments, so nothing runs free by accident.
        var gloebit = MoneyPlace.GloebitHere(s, gate) ? s.Money.Gloebit : null;
        if (gloebit is null && mode == MoneyMode.Gloebit && s.Plan != OwnerPlan.Connected
            && (moneyHere ? WebsiteAddress.Economy(s) : JoinedHelper(s)) is { Length: > 0 } refusingHelper)
            money = new MoneyIni(null, null, refusingHelper, Paired: false);

        // 1. Robust.HG.ini
        var robust = LoadProto(Path.Combine(rt, "Robust.HG.ini.proto"));
        robust.Set("Const", "GridName", GridNameFor(s));
        robust.Set("Const", "http_listener_port", s.RobustPublicPort.ToString());
        robust.Set("Const", "BaseURL", $"http://{host}");
        robust.Set("Const", "PrivURL", "http://127.0.0.1");
        robust.Set("Const", "PublicPort", s.RobustPublicPort.ToString());
        robust.Set("Const", "PrivatePort", s.RobustPrivatePort.ToString());
        robust.Set("Const", "DiagnosticsPort", s.WebPort.ToString());
        robust.Set("Const", "MachineID", s.MachineId);
        robust.Set("DatabaseService", "StorageProvider", "\"OpenSim.Data.MySQL.dll\"");
        robust.Set("DatabaseService", "ConnectionString", $"\"{DbConn(s, "robust", "robustuser", s.Db.RobustPassword)}\"");
        SetNetwork(robust, s, "ConsolePort", s.RobustConsolePort);
        SetFsAssetsDirectories(robust);
        SetSmartStart(robust, s);
        robust.Set("GatekeeperService", "ForeignAgentsAllowed", Bool(hypergrid));
        robust.Set("GridInfoService", "welcome", WebsiteAddress.Welcome(s));
        // The viewer's "forgot password" link: the website's page. Robust's own setpassword (AllowSetPassword) stays
        // off: the website writes the new password itself.
        // The viewer's "create account" link: the website's sign-up page (it says so when sign-up is closed).
        if (AdminRule.HasStaffPages(s))
        {
            robust.Set("GridInfoService", "password", WebsiteAddress.ForgotPassword(s));
            robust.Set("GridInfoService", "register", WebsiteAddress.SignUp(s));
            // The grid's Terms at login (patched LLLoginService): Robust asks the launcher on this machine, and a viewer that
            // must accept them first is shown the public Terms page in its Terms window.
            robust.Set("LoginService", "TermsCheckURL", $"http://127.0.0.1:{s.WebPort}/gridgate/terms");
            robust.Set("LoginService", "TermsPageURL", $"http://{host}:{s.WebPort}/terms");
            // The viewer's web search tab: the grid's /search page. The viewer swaps [QUERY] for the typed words.
            robust.Set("LoginService", "SearchURL", $"http://{host}:{s.WebPort}/search?q=[QUERY]");
        }
        // Where people land when their home or last region can't take them (2.14). A Region Server's grid decides that.
        if (PlanCatalog.RunsRobust(s))
            robust.ReplaceBlock(Landing.Section, Landing.SlotStart, Landing.SlotEnd, Landing.Lines(s));
        robust.Set("GridInfoService", "gridname", GridNameFor(s));
        // What a Region Server reads to join this grid.
        robust.Set("GridInfoService", GridInfoKeys.Version, LauncherVersion.Current);
        robust.Set("GridInfoService", GridInfoKeys.PrivatePort, s.RobustPrivatePort.ToString());
        robust.Set("GridInfoService", GridInfoKeys.Hypergrid, Bool(hypergrid));
        robust.Set("GridInfoService", GridInfoKeys.RegionPorts, RegionPorts(s));
        robust.Set("GridInfoService", GridInfoKeys.Plan, s.Plan is { } plan ? PlanCatalog.Get(plan).Id : "");
        // Where a Region Server's regions ask this grid's search (search plan 2).
        if (s.Plan == OwnerPlan.GridAsset)
            robust.Set("GridInfoService", GridInfoKeys.WebPort, s.WebPort.ToString(CultureInfo.InvariantCulture));
        // The economy helper, in every mode: with money Off it still tells Firestorm free land costs nothing (money design §8.4).
        if (moneyHere) robust.Set("GridInfoService", "economy", WebsiteAddress.Economy(s));
        // What a Region Server's regions need to follow this grid's money and to pair with it (money plan 3). No secret.
        // The link's port and fingerprint wherever it runs: with money on, and on a Grid Asset Server whatever its money
        // mode (search plan 2).
        if (moneyHere)
        {
            robust.Set("GridInfoService", GridInfoKeys.Money, MoneyPlace.GridMode(s, gate).ToString().ToLowerInvariant());
            var linkFingerprint = money is { Fingerprint: not null } ? money.Fingerprint
                : MoneyPlace.LinkHere(s, gate) ? LinkFingerprint() : null;
            if (linkFingerprint is not null)
            {
                robust.Set("GridInfoService", GridInfoKeys.MoneyPort, s.MoneyPort.ToString(CultureInfo.InvariantCulture));
                robust.Set("GridInfoService", GridInfoKeys.MoneyFingerprint, linkFingerprint);
            }
        }
        // Re-checked here as well as on the Money page: a hand-edited settings file must not break Robust's INI line.
        // The viewer's currency name at login: the owner's symbol for coins, Gloebit's own in Gloebit mode, and nothing in
        // Off (the prototype's "G$" was an upstream Gloebit leftover, shown even with no money; money plan 4).
        if (moneyHere)
        {
            if (mode is MoneyMode.Play or MoneyMode.Real)
                robust.Set("LoginService", "Currency", MoneySymbolRule.Valid(s.Money.CurrencySymbol) ? s.Money.CurrencySymbol : MoneySymbolRule.Fallback);
            else if (mode == MoneyMode.Gloebit)
                robust.Set("LoginService", "Currency", "G$");
            else
                robust.CommentOut("LoginService", "Currency");
        }
        Finish(robust, "robust", extra, Path.Combine(rt, "Robust.HG.ini"));

        // 2. GridCommon.ini. A preset grid's own names each of its services; every other builds them from [Const].
        var preset = GridEndpoints.Preset(s);
        var common = LoadProto(Path.Combine(rt, "config-include", "Proto", preset?.ProtoFolder ?? "Robust", "GridCommon.ini"));
        common.Set("DatabaseService", "StorageProvider", "\"OpenSim.Data.MySQL.dll\"");
        common.Set("DatabaseService", "ConnectionString", $"\"{DbConn(s, "opensim", "opensimuser", s.Db.OpensimPassword)}\"");
        common.Set("GridService", "AllowHypergridMapSearch", Bool(hypergrid));
        if (preset is null) SetOtherGatekeeper(common, s);
        // A region advertises this as currency-base-uri when no money module sets one (Scene.AllModulesLoaded).
        if (moneyHere) common.Set("GridInfo", "economy", WebsiteAddress.Economy(s));
        // A Region Server's regions advertise its grid's helper, so visitors' Buy windows reach the right grid (money plan 3).
        else if (s.Plan == OwnerPlan.RegionServer && JoinedHelper(s) is { } gridHelper) common.Set("GridInfo", "economy", gridHelper);
        Finish(common, "region", extra, Path.Combine(rt, "config-include", "GridCommon.ini"), applyExtra: false);

        // 3. FlotsamCache.ini
        var flotsam = LoadProto(Path.Combine(rt, "config-include", "FlotsamCache.ini.example"));
        flotsam.Set("AssetCache", "CacheDirectory", Fwd(paths.AssetCache));
        Finish(flotsam, "region", extra, Path.Combine(rt, "config-include", "FlotsamCache.ini"), applyExtra: false);

        foreach (var program in s.Programs)
            WriteProgram(s, program, RegionModel.Loadable(s, program.Instance, held ?? NoRegions).ToList(), host, extra, hypergrid, money, gloebit);

        // A deleted region whose program went keeps that folder; its region file goes off too.
        foreach (var r in s.Regions.Where(r => r.DeletedAt is not null && RegionModel.ProgramOf(s, r) is null))
        {
            var file = Path.Combine(paths.RegionDefinitionDir(r.Instance), r.Name + ".ini");
            if (File.Exists(file)) File.Move(file, file + ".off", overwrite: true);
        }
    }

    private static readonly IReadOnlySet<Guid> NoRegions = new HashSet<Guid>();

    /// <summary>
    /// What every program's money section shares: the service's address, its fingerprint and the helper's. A Region Server
    /// gives every program its one <paramref name="SharedKey"/>; this computer's own programs each have their own key.
    /// Not <paramref name="Paired"/>: a Region Server that hasn't paired yet, whose regions refuse payments (money plan 3).
    /// </summary>
    private sealed record MoneyIni(string? ServiceUri, string? Fingerprint, string HelperUri, string? SharedKey = null, bool Paired = true)
    {
        // What this record holds is never printed, so a log line or an exception that shows it can't leak it.
        private bool PrintMembers(System.Text.StringBuilder sb)
        {
            sb.Append($"ServiceUri = {ServiceUri}, Fingerprint = {Fingerprint}, HelperUri = {HelperUri}, SharedKey = hidden, Paired = {Paired}");
            return true;
        }

        public override string ToString()
        {
            var sb = new System.Text.StringBuilder("MoneyIni { ");
            PrintMembers(sb);
            return sb.Append(" }").ToString();
        }
    }

    private MoneyIni MoneyFor(LauncherSettings s) =>
        new($"https://127.0.0.1:{s.MoneyPort}/money/v1/", LinkFingerprint(), WebsiteAddress.Economy(s));

    /// <summary>The fingerprint of the link's certificate (money's), made the first time it is needed.</summary>
    private string LinkFingerprint()
    {
        using var cert = MoneyCertificate.LoadOrCreate(Path.Combine(paths.Security, MoneyCertificate.FileName), TimeProvider.System);
        return MoneyCertificate.Fingerprint(cert);
    }

    /// <summary>The file Gloebit's module merges from its config directory (money plan 4).</summary>
    private const string GloebitAddonFile = "Gloebit.ini";

    /// <summary>
    /// Gloebit's settings for one program (money plan 4), written last like the money section. GloebitHere already checked
    /// every value is safe on an INI line (GloebitRules).
    /// </summary>
    private static Action<IniDocument> GloebitSection(GloebitSettings g, string addonDir) => doc =>
    {
        doc.Set("Economy", "economymodule", "Gloebit");
        // Gloebit's module reads "economymodule" case-sensitively, which the [Economy] key above ("EconomyModule" in
        // the proto) isn't; [Startup] has it spelled its way.
        doc.Set("Startup", "economymodule", "Gloebit");
        // Gloebit's module merges <ConfigDirectory>/Gloebit.ini over these settings (and makes one from its example, then
        // stops, when there is none): it reads the program's own empty file instead (GloebitAddonFile).
        doc.Set("Startup", "ConfigDirectory", Fwd(addonDir));
        doc.Set("Gloebit", "Enabled", "true");
        doc.Set("Gloebit", "GLBEnvironment", g.Environment);
        doc.Set("Gloebit", "GLBKey", g.Key);
        doc.Set("Gloebit", "GLBSecret", g.Secret);
        doc.Set("Gloebit", "GLBOwnerName", g.OwnerName);
        if (g.OwnerEmail.Length > 0) doc.Set("Gloebit", "GLBOwnerEmail", g.OwnerEmail);
        doc.Set("Gloebit", "GLBShowNewSessionAuthIM", "true");
        doc.Set("Gloebit", "GLBShowNewSessionPurchaseIM", "false");
        doc.Set("Gloebit", "GLBShowWelcomeMessage", "true");
        // Gloebit uses the program's own [DatabaseService]; an old specific connection would point it elsewhere.
        doc.CommentOut("Gloebit", "GLBSpecificStorageProvider");
        doc.CommentOut("Gloebit", "GLBSpecificConnectionString");
    };

    /// <summary>
    /// Outside Gloebit mode (money plan 4): Gloebit's module starts enabled unless a [Gloebit] section says otherwise, so a
    /// Gloebit.dll still in the runtime (a running region held it when the mode changed) would run beside the money module.
    /// </summary>
    private static void GloebitOff(IniDocument doc) => doc.Set("Gloebit", "Enabled", "false");

    /// <summary>
    /// A Region Server's money (money plan 3): its grid's service, when its grid has GridGate coins on. The pairing counts
    /// only for the Grid Asset Server it joined and the certificate that server still publishes; otherwise the regions run
    /// unpaired. Null when there is nothing to write (another plan, the grid's money off or Gloebit, or no helper known).
    /// </summary>
    private static MoneyIni? RegionServerMoney(LauncherSettings s, Func<MoneySettings, MoneyMode> gate)
    {
        if (s.Plan != OwnerPlan.RegionServer || s.Join is not { } join || JoinedHelper(s) is not { } helper) return null;
        if (MoneyPlace.GridMode(s, gate) is not (MoneyMode.Play or MoneyMode.Real)) return null;
        return PairedWith(s, join) is { } p && join.MoneyPort is { } port
            ? new MoneyIni($"https://{join.Host}:{port}/money/v1/", p.Fingerprint, helper, p.Key)
            : new MoneyIni(null, null, helper, Paired: false);
    }

    /// <summary>
    /// A Region Server's pairing, when it counts for the grid it joined (money and search alike): it has a key, it is for
    /// that Grid Asset Server, and that server still publishes its link with the certificate the pairing pinned. Null
    /// otherwise.
    /// </summary>
    private static ServerPairing? PairedWith(LauncherSettings s, JoinedGrid join) =>
        s.Money.Pairing is { } p && p.Key.Length > 0 && string.Equals(p.GridHost, join.Host, StringComparison.OrdinalIgnoreCase)
        && join.MoneyPort is not null && join.MoneyFingerprint is { } published && string.Equals(p.Fingerprint, published, StringComparison.OrdinalIgnoreCase)
            ? p
            : null;

    /// <summary>
    /// The program's money settings (money plan 2, task 2), written last so the economymodule blanking and the owner's
    /// overrides can't undo them. A program without a key stays on OpenSim's own module.
    /// </summary>
    private static Action<IniDocument>? MoneySection(LauncherSettings s, string instance, MoneyIni? money)
    {
        if (money is null) return null;
        if (!money.Paired)
            return doc =>
            {
                doc.Set("Economy", "EconomyModule", MoneyModuleName);
                doc.Set("GridGateMoney", "Paired", "false");
                doc.Set("GridGateMoney", "HelperURI", money.HelperUri);
            };
        var key = money.SharedKey ?? (s.Money.Keys.TryGetValue(instance, out var own) ? own : null);
        if (string.IsNullOrEmpty(key) || money.ServiceUri is null || money.Fingerprint is null) return null;
        return doc =>
        {
            doc.Set("Economy", "EconomyModule", MoneyModuleName);
            doc.Set("GridGateMoney", "ServiceURI", money.ServiceUri);
            doc.Set("GridGateMoney", "RegionKey", key);
            doc.Set("GridGateMoney", "ServiceFingerprint", money.Fingerprint);
            doc.Set("GridGateMoney", "HelperURI", money.HelperUri);
        };
    }

    /// <summary>
    /// The program's search settings: OpenSimSearch pointed at the launcher's search service, with this program's key.
    /// Only for a grid that runs Robust and isn't a preset grid, whose own <c>[Search]</c> stays as it is. A Region Server
    /// points its regions at the grid it joined (search plan 2): viewers' searches at the grid's web port, once the grid
    /// publishes it, and, while paired, the regions' copies over the pinned link with the pairing's key. Unpaired, its
    /// regions send nothing.
    /// </summary>
    private static Action<IniDocument>? SearchSection(LauncherSettings s, string instance)
    {
        if (s.Plan == OwnerPlan.RegionServer)
        {
            if (s.Join is not { } join) return null;
            var paired = PairedWith(s, join);
            return doc =>
            {
                if (join.WebPort is { } webPort)
                {
                    doc.Set("Search", "Module", "OpenSimSearch");
                    doc.Set("Search", "SearchURL", $"http://{join.Host}:{webPort}/search/v1/query");
                }
                if (paired is not null && join.MoneyPort is { } linkPort)
                {
                    doc.Set("GridGateSearch", "ServiceURI", $"https://{join.Host}:{linkPort}/search/v1/");
                    doc.Set("GridGateSearch", "RegionKey", paired.Key);
                    doc.Set("GridGateSearch", "ServiceFingerprint", paired.Fingerprint);
                }
                doc.Set("DataSnapshot", "index_sims", "false");
            };
        }
        if (!PlanCatalog.RunsRobust(s) || GridEndpoints.Preset(s) is not null) return null;
        if (!s.Search.Keys.TryGetValue(instance, out var key) || string.IsNullOrEmpty(key)) return null;
        return doc =>
        {
            doc.Set("Search", "Module", "OpenSimSearch");
            doc.Set("Search", "SearchURL", $"http://127.0.0.1:{s.WebPort}/search/v1/query");
            doc.Set("GridGateSearch", "ServiceURI", $"http://127.0.0.1:{s.WebPort}/search/v1/");
            doc.Set("GridGateSearch", "RegionKey", key);
            doc.Set("DataSnapshot", "index_sims", "false");
        };
    }

    /// <summary>
    /// The program's OpenSim.ini and one region file per loadable region. Any other region file in its Region folder
    /// becomes <c>.off</c>, so OpenSim never loads a region the launcher holds back (parked, stopped or deleted).
    /// </summary>
    private void WriteProgram(LauncherSettings s, ProgramSettings program, List<RegionSettings> regions, string host, List<IniOverride> extra, bool hypergrid,
        MoneyIni? money, GloebitSettings? gloebit)
    {
        var rt = paths.RuntimeOpenSim;
        var instance = program.Instance;

        // 4. region OpenSim.ini
        var os = LoadProto(Path.Combine(rt, "config-include", "Proto", "Robust", "OpenSim.ini"));
        os.Set("Architecture", "Include-Architecture", hypergrid ? "\"config-include/GridHypergrid.ini\"" : "\"config-include/Grid.ini\"");
        os.Set("Const", "BaseHostname", host);
        // On a Region Server BaseURL and PublicPort are the grid's published login address, PrivURL and PrivatePort the
        // Grid Asset Server's typed address; on a Connected Server they are the other grid's login and services
        // addresses. BaseHostname stays this computer.
        var (baseUrl, publicPort) = GridEndpoints.Advertised(s);
        os.Set("Const", "BaseURL", baseUrl);
        os.Set("Const", "PublicPort", publicPort.ToString());
        os.Set("Const", "PrivatePort", GridEndpoints.PrivatePort(s).ToString());
        os.Set("Const", "PrivURL", GridEndpoints.PrivateUrl(s));
        os.Set("Const", "http_listener_port", program.HttpPort.ToString());
        os.Set("Const", "RegionFolderName", instance);
        os.Set("Const", "DiagnosticsPort", s.WebPort.ToString());
        if (GridEndpoints.Preset(s) is { } preset)
            CopyFromPreset(os, LoadProto(Path.Combine(rt, "config-include", "Proto", preset.ProtoFolder, "OpenSim.ini")));
        os.Set("Startup", "regionload_regionsdir", Fwd(paths.RegionDefinitionDir(instance)) + "/");
        os.Set("Startup", "PIDFile", Fwd(Path.Combine(paths.Pids, instance + ".pid")));
        os.Set("Startup", "ConsoleHistoryFile", Fwd(Path.Combine(paths.RegionDir(instance), "ConsoleHistory.txt")));
        var physics = RegionSettingsRules.EffectivePhysics(s, program);
        os.Set("Startup", "physics", physics == "ubODE" ? "ubODE" : "BulletSim");
        os.Set("Startup", "meshing", physics == "ubODE" ? "ubODEMeshmerizer" : "Meshmerizer");
        if (physics != "ubODE") os.Set("BulletSim", "UseSeparatePhysicsThread", physics == "BulletSimThreaded" ? "true" : "false");
        // Rapier is a third engine under BulletSim; without this key BulletSim keeps its default, BulletUnmanaged.
        if (physics == "Rapier") os.Set("BulletSim", "BulletEngine", "Rapier");
        WriteProgramOptions(os, s, program, regions);
        // The region reads [Network] console_port (OpenSim.cs), unlike Robust's ConsolePort.
        SetNetwork(os, s, "console_port", program.ConsolePort);
        if (s.Setup.OwnerCreated && s.Setup.Owner is { } owner)
        {
            os.Set("Estates", "DefaultEstateName", $"{GridNameFor(s)} Estate");
            os.Set("Estates", "DefaultEstateOwnerName", $"{owner.FirstName} {owner.LastName}");
            // The owner's id is the grid's to know; only an install running its own Robust carries it.
            if (!PlanCatalog.RunsRobust(s)) os.CommentOut("Estates", "DefaultEstateOwnerUUID");
            else os.Set("Estates", "DefaultEstateOwnerUUID", owner.PrincipalId.ToString());
        }
        else
        {
            // No owner yet: OpenSim asks for estate details when these are absent, so none may be active.
            os.CommentOut("Estates", "DefaultEstateOwnerName");
            os.CommentOut("Estates", "DefaultEstateOwnerUUID");
        }
        os.Set("RegionReady", "enabled", "true");
        os.Set("RegionReady", "alert_uri", $"http://127.0.0.1:{s.WebPort}/gridgate/regionready");
        // Each parcel's recent visits (spec 2026-11-21-featured-places-design): About Land's Traffic and the Featured page.
        os.Set("Dwell", "DwellModule", TrafficModuleName);
        SetSmartStart(os, s);
        os.Set("YEngine", "ScriptEnginesPath", Fwd(paths.ScriptEngines));
        var moneySection = MoneySection(s, instance, money);
        var searchSection = SearchSection(s, instance);
        // Gloebit's module merges <ConfigDirectory>/Gloebit.ini over the program's settings before it reads them, and
        // when there is none it copies its example there and stops the program. Every program has its own file, in every
        // mode: a Gloebit.dll left in the runtime outside Gloebit mode reads it too.
        var regionDir = paths.RegionDir(instance);
        Directory.CreateDirectory(regionDir);
        var nl = Environment.NewLine;
        File.WriteAllText(Path.Combine(regionDir, GloebitAddonFile), gloebit is not null
            ? "; GridGate writes Gloebit's settings in this folder's OpenSim.ini. This file stays empty so Gloebit's" + nl +
              "; module, which merges it over them, finds nothing to change." + nl
            : "; Gloebit isn't this grid's money now. GridGate keeps its module off, should its DLL still be here." + nl +
              "[Gloebit]" + nl + "Enabled=false" + nl);
        Finish(os, "region", extra, Path.Combine(regionDir, "OpenSim.ini"),
            last: doc =>
            {
                if (gloebit is not null) GloebitSection(gloebit, regionDir)(doc);
                else
                {
                    moneySection?.Invoke(doc);
                    GloebitOff(doc);
                    doc.Set("Startup", "ConfigDirectory", Fwd(regionDir));
                }
                searchSection?.Invoke(doc);
            });

        // 5. region definition files. Every other region file goes off first, by its exact name: after a rename that
        // only changes letter case ("home" to "Home") the old file must go off on Linux, and on Windows the new file
        // must not be written into the old one, which would keep the old name.
        var dir = paths.RegionDefinitionDir(instance);
        Directory.CreateDirectory(dir);
        var keep = regions.Select(r => r.Name + ".ini").ToHashSet(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(dir, "*.ini").ToList())
            if (!keep.Contains(Path.GetFileName(file)))
                File.Move(file, file + ".off", overwrite: true);
        foreach (var r in regions)
        {
            var def = IniDocument.Parse("");
            def.Set(r.Name, "RegionUUID", r.Uuid.ToString());
            def.Set(r.Name, "Location", $"{r.X},{r.Y}");
            def.Set(r.Name, "InternalAddress", "0.0.0.0");
            def.Set(r.Name, "InternalPort", r.UdpPort.ToString());
            def.Set(r.Name, "ExternalHostName", host);
            def.Set(r.Name, "SizeX", (256 * r.Size).ToString());
            def.Set(r.Name, "SizeY", (256 * r.Size).ToString());
            var ro = r.Options ?? new RegionOptions();
            if (ro.MaxAgents is { } agents) def.Set(r.Name, "MaxAgents", Num(agents));
            if (ro.MaxPrims is { } prims) def.Set(r.Name, "MaxPrims", Num(prims));
            if (ro.MaxNonPhysicalSize is { } nonPhys) def.Set(r.Name, "NonPhysicalPrimMax", Num(nonPhys));
            if (ro.MaxPhysicalSize is { } phys) def.Set(r.Name, "PhysicalPrimMax", Num(phys));
            if (ro.ClampSize) def.Set(r.Name, "ClampPrimSize", "True");
            Finish(def, "region", extra, Path.Combine(dir, r.Name + ".ini"), applyExtra: false);
        }
    }

    /// <summary>
    /// Copies what a preset grid decides for its regions from its <paramref name="preset"/> OpenSim.ini: each of
    /// <see cref="PresetSections"/> as a whole (a key the preset lacks goes off) and each of <see cref="PresetKeys"/>.
    /// </summary>
    private static void CopyFromPreset(IniDocument os, IniDocument preset)
    {
        foreach (var section in PresetSections)
        {
            var theirs = preset.ActiveEntries().Where(e => e.Section.Equals(section, StringComparison.OrdinalIgnoreCase)).ToList();
            var ours = os.ActiveEntries().Where(e => e.Section.Equals(section, StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var (_, key, _) in ours.Where(o => !theirs.Any(t => t.Key.Equals(o.Key, StringComparison.OrdinalIgnoreCase))))
                os.CommentOut(section, key);
            foreach (var (_, key, value) in theirs)
                os.Set(section, key, value);
        }
        foreach (var (section, key) in PresetKeys)
        {
            if (preset.Get(section, key) is { } value) os.Set(section, key, value);
            else os.CommentOut(section, key);
        }
    }

    /// <summary>
    /// The grid's name as an INI value. On a Region Server or Connected Server it is the other grid's, and an older GridGate
    /// saved it unchecked, so it is checked again here (<see cref="IniSafe"/>; money review 2026-11-15, H-1).
    /// </summary>
    private static string GridNameFor(LauncherSettings s) => IniSafe.Name(s.GridName) ?? "GridGate";

    /// <summary>
    /// A Region Server's grid helper address, from its grid's plain-HTTP grid information. Checked again here because an
    /// older GridGate saved it unchecked, and OpenSim would expand <c>${Section|Key}</c> in it (money review 2026-11-15, H-1).
    /// </summary>
    private static string? JoinedHelper(LauncherSettings s) => IniSafe.Address(s.Join?.Economy);

    /// <summary>
    /// On a Connected Server whose grid's gatekeeper is not its login address, points the hypergrid keys at that
    /// gatekeeper instead of <c>BaseURL:PublicPort</c>.
    /// </summary>
    private static void SetOtherGatekeeper(IniDocument common, LauncherSettings s)
    {
        if (s.Plan != OwnerPlan.Connected || IniSafe.Address(s.Connected?.GatekeeperUri) is not { } uri) return;
        var gatekeeper = uri.TrimEnd('/');
        var (baseUrl, publicPort) = GridEndpoints.Advertised(s);
        if (SameAddress(gatekeeper, $"{baseUrl}:{publicPort}")) return;
        foreach (var (section, key) in GatekeeperKeys)
            common.Set(section, key, $"\"{gatekeeper}\"");
    }

    private static bool SameAddress(string a, string b) =>
        Uri.TryCreate(a, UriKind.Absolute, out var x) && Uri.TryCreate(b, UriKind.Absolute, out var y)
            ? x == y
            : a.Equals(b, StringComparison.OrdinalIgnoreCase);

    /// <summary>The lowest and highest of every program's HTTP port and every live region's UDP port as "from-to"; empty without programs.</summary>
    private static string RegionPorts(LauncherSettings s)
    {
        var ports = s.Programs.Select(p => p.HttpPort).Concat(RegionModel.Live(s).Select(r => r.UdpPort)).ToList();
        return ports.Count == 0 ? "" : $"{ports.Min()}-{ports.Max()}";
    }

    private static string Num(int v) => v.ToString(CultureInfo.InvariantCulture);

    private static string Bool(bool v) => v ? "true" : "false";

    /// <summary>Scripts, timers, frame rate, map, permissions, access and Concierge for one program.</summary>
    private static void WriteProgramOptions(IniDocument os, LauncherSettings s, ProgramSettings program, List<RegionSettings> regions)
    {
        var o = program.Options ?? new ProgramOptions();
        os.Set("YEngine", "Enabled", Bool(RegionSettingsRules.EffectiveScripts(s, program)));
        if (o.MinTimerInterval is { } timer) os.Set("YEngine", "MinTimerInterval", timer.ToString(CultureInfo.InvariantCulture));
        if (o.FramesPerSecond is { } fps) os.Set("Startup", "FrameTime", (1.0 / fps).ToString("0.0000", CultureInfo.InvariantCulture));

        // Every map key is written, so no prototype value leaks through.
        var map = o.Map;
        os.Set("Map", "GenerateMaptiles", Bool(map != MapQuality.None));
        if (map != MapQuality.None)
            os.Set("Map", "MapImageModule", map == MapQuality.Simple ? "\"MapImageModule\"" : "\"Warp3DImageModule\"");
        os.Set("Map", "TextureOnMapTile", Bool(map >= MapQuality.Better));
        os.Set("Map", "DrawPrimOnMapTile", Bool(map >= MapQuality.Better));
        os.Set("Map", "TexturePrims", Bool(map >= MapQuality.Best));
        os.Set("Map", "RenderMeshes", Bool(map >= MapQuality.Best));

        os.Set("Permissions", "allow_grid_gods", Bool(o.AllowGods));
        os.Set("Permissions", "region_owner_is_god", Bool(o.OwnerIsGod));
        os.Set("Permissions", "region_manager_is_god", Bool(o.ManagerIsGod));

        foreach (var r in regions.Where(r => r.Options?.KeepResidentsOut == true))
            os.Set("AuthorizationService", "Region_" + r.Name.Replace(' ', '_'), "DisallowResidents");

        var announced = regions.Where(r => r.Options?.AnnounceVisitors == true).Select(r => Regex.Escape(r.Name)).ToList();
        os.Set("Concierge", "enabled", Bool(announced.Count > 0));
        if (announced.Count > 0) os.Set("Concierge", "regions", $"\"^(?:{string.Join('|', announced)})$\"");
    }

    /// <summary>
    /// Loads a prototype, commenting out every line Nini cannot parse (not blank, a comment, a section or
    /// key=value). Robust.HG.ini.proto starts with a stray "3; *" that would abort Robust's boot.
    /// </summary>
    private static IniDocument LoadProto(string path)
    {
        var text = File.ReadAllText(path);
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var t = lines[i].Trim();
            var ok = t.Length == 0 || t[0] is ';' or '#' || (t[0] == '[' && t.IndexOf(']') > 0) || t.IndexOf('=') > 0;
            if (!ok) lines[i] = "; " + lines[i];
        }
        return IniDocument.Parse(string.Join('\n', lines));
    }

    private static string DbConn(LauncherSettings s, string db, string user, string pw) =>
        $"Data Source=127.0.0.1;Database={db};Port={s.MariaDbPort};User ID={user};Password={pw};Old Guids=true;Allow Zero Datetime=true;Connect Timeout=60;";

    private static string Fwd(string path) => path.Replace('\\', '/');

    private static void SetNetwork(IniDocument doc, LauncherSettings s, string portKey, int consolePort)
    {
        doc.Set("Network", "ConsoleUser", s.Console.User);
        doc.Set("Network", "ConsolePass", s.Console.Password);
        doc.Set("Network", portKey, consolePort.ToString());
    }

    private static void SetSmartStart(IniDocument doc, LauncherSettings s)
    {
        doc.Set("SmartStart", "Enabled", "False");
        doc.Set("SmartStart", "URL", $"http://127.0.0.1:{s.WebPort}");
        doc.Set("SmartStart", "MachineID", s.MachineId);
    }

    /// <summary>Sets the FSAssets directories in the section whose BaseDirectory points at fsassets, leaving the bakes one alone.</summary>
    private void SetFsAssetsDirectories(IniDocument doc)
    {
        var section = doc.ActiveEntries()
            .Where(e => e.Key.Equals("BaseDirectory", StringComparison.OrdinalIgnoreCase)
                        && e.Value.Contains("fsassets", StringComparison.OrdinalIgnoreCase))
            .Select(e => e.Section)
            .LastOrDefault() ?? "AssetService";
        doc.Set(section, "BaseDirectory", Fwd(paths.FsAssetsData));
        doc.Set(section, "SpoolDirectory", Fwd(paths.FsAssetsSpool));
    }

    private static void Finish(IniDocument doc, string target, List<IniOverride> extra, string path, bool applyExtra = true,
        Action<IniDocument>? last = null)
    {
        foreach (var (section, key, value) in doc.ActiveEntries().ToList())
        {
            if (key.Equals("economymodule", StringComparison.OrdinalIgnoreCase))
                doc.Set(section, key, "");
            else if (ThirdParties.Any(t => value.Contains(t, StringComparison.OrdinalIgnoreCase)))
                doc.CommentOut(section, key);
        }
        if (applyExtra)
            foreach (var o in extra.Where(o => o.Target.Equals(target, StringComparison.OrdinalIgnoreCase)))
                doc.Set(o.Section, o.Key, o.Value);
        last?.Invoke(doc);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        doc.Save(path);
    }
}
