using System.Net;
using GridGate.Launcher.Core;
using GridGate.Launcher.Core.Config;
using GridGate.Launcher.Core.Ini;
using GridGate.Launcher.Core.Money;
using GridGate.Launcher.Core.Plans;
using GridGate.Launcher.Core.Settings;
using Xunit;

namespace GridGate.Launcher.Tests;

public sealed class GridConfigWriterTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gg-cfg-" + Guid.NewGuid().ToString("N"));
    private LauncherPaths _paths;

    public GridConfigWriterTests() => _paths = MakePaths("data");

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private static string RepoBin()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "GridGate.sln"))) dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new InvalidOperationException("GridGate.sln not found"), "bin");
    }

    private LauncherPaths MakePaths(string dataName)
    {
        var paths = new LauncherPaths(Path.Combine(_root, dataName), Path.Combine(_root, "program"), null);
        var bin = RepoBin();
        var rt = paths.RuntimeOpenSim;
        Directory.CreateDirectory(Path.Combine(rt, "config-include", "Proto", "Robust"));
        File.Copy(Path.Combine(bin, "Robust.HG.ini.proto"), Path.Combine(rt, "Robust.HG.ini.proto"));
        File.Copy(Path.Combine(bin, "config-include", "FlotsamCache.ini.example"),
            Path.Combine(rt, "config-include", "FlotsamCache.ini.example"));
        foreach (var f in new[] { "GridCommon.ini", "OpenSim.ini" })
            File.Copy(Path.Combine(bin, "config-include", "Proto", "Robust", f),
                Path.Combine(rt, "config-include", "Proto", "Robust", f));
        // A Connected Server joined to a preset grid reads that grid's own prototypes.
        var osgrid = Path.Combine(rt, "config-include", "Proto", "OsGrid");
        Directory.CreateDirectory(osgrid);
        foreach (var f in Directory.EnumerateFiles(Path.Combine(bin, "config-include", "Proto", "OsGrid")))
            File.Copy(f, Path.Combine(osgrid, Path.GetFileName(f)));
        return paths;
    }

    private static LauncherSettings Make(
        string physics = "ubODE", bool owner = false, string regionName = "Welcome Area",
        List<IniOverride>? overrides = null, OwnerPlan? plan = null, bool hypergrid = false,
        string hostname = "192.168.1.50") => new()
    {
        Hostname = hostname,
        Plan = plan,
        Hypergrid = hypergrid,
        Db = new DatabaseSecrets("rootpw", "GENROBUSTPW", "GENOPENSIMPW"),
        Console = new ConsoleSecrets("conuser", "conpass32chars"),
        MachineId = "machine-1",
        Programs = TestSettings.ProgramFor(new RegionSettings("Region1", regionName, Guid.Empty), physics),
        Regions = [new RegionSettings("Region1", regionName, Guid.Parse("11111111-2222-3333-4444-555555555555"), 1000, 1001, UdpPort: 8004)],
        Setup = owner
            ? new SetupState(OwnerCreated: true, Owner: new OwnerInfo("Ada", "Lovelace", Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee")))
            : new SetupState(),
        Overrides = overrides ?? new(),
    };

    private void Write(LauncherSettings s, params IIniContributor[] c) => new GridConfigWriter(_paths).Write(s, c);

    private IniDocument Robust() => IniDocument.Load(Path.Combine(_paths.RuntimeOpenSim, "Robust.HG.ini"));
    private IniDocument Region() => IniDocument.Load(Path.Combine(_paths.RegionDir("Region1"), "OpenSim.ini"));
    private IniDocument Grid() => IniDocument.Load(Path.Combine(_paths.RuntimeOpenSim, "config-include", "GridCommon.ini"));
    private IniDocument Flotsam() => IniDocument.Load(Path.Combine(_paths.RuntimeOpenSim, "config-include", "FlotsamCache.ini"));

    [Fact]
    public void Written_robust_ini_keeps_default_avatar_entries()
    {
        // Starter avatars need it: without it Robust ignores create user's model (spec 2026-11-11-starter-avatars-design §5.4).
        Write(Make());
        Assert.Equal("true", Robust().Get("UserAccountService", "CreateDefaultAvatarEntries")?.Trim().ToLowerInvariant());
    }

    [Fact]
    public void Hypergrid_off_by_default_uses_grid_architecture_and_closes_the_gatekeeper()
    {
        Write(Make());
        AssertHypergrid(false);
    }

    [Fact]
    public void Hypergrid_on_for_a_public_simple_server()
    {
        Write(Make(plan: OwnerPlan.SimplePublic, hypergrid: true, hostname: "203.0.113.7"));
        AssertHypergrid(true);
    }

    [Fact]
    public void Hypergrid_switch_ignored_on_a_lan_address()
    {
        Write(Make(plan: OwnerPlan.GridAsset, hypergrid: true, hostname: "192.168.1.50"));
        AssertHypergrid(false);
    }

    [Fact]
    public void Migrated_public_install_keeps_hypergrid_config()
    {
        Write(Make(plan: OwnerPlan.SimplePublic, hypergrid: true, hostname: "203.0.113.7"));
        var proto = IniDocument.Load(Path.Combine(_paths.RuntimeOpenSim, "config-include", "Proto", "Robust", "OpenSim.ini"));
        Assert.Equal(proto.Get("Architecture", "Include-Architecture"), Region().Get("Architecture", "Include-Architecture"));
    }

    private void AssertHypergrid(bool on)
    {
        var arch = Region().Get("Architecture", "Include-Architecture")!;
        Assert.Contains(on ? "config-include/GridHypergrid.ini" : "config-include/Grid.ini", arch);
        Assert.Equal(on ? "true" : "false", Robust().Get("GatekeeperService", "ForeignAgentsAllowed"));
        Assert.Equal(on ? "true" : "false", Grid().Get("GridService", "AllowHypergridMapSearch"));
    }

    [Fact]
    public void Robust_ini_has_private_db_port_and_generated_password()
    {
        Write(Make());
        var conn = Robust().Get("DatabaseService", "ConnectionString")!;
        Assert.Contains("Port=3307", conn);
        Assert.Contains("GENROBUSTPW", conn);
        Assert.DoesNotContain("robustpassword", conn);
        Assert.Contains("Database=robust;", conn);

        var gc = Grid().Get("DatabaseService", "ConnectionString")!;
        Assert.Contains("Database=opensim;", gc);
        Assert.Contains("GENOPENSIMPW", gc);

        var r = Robust();
        Assert.Equal("My World", r.Get("Const", "GridName"));
        Assert.Equal("http://192.168.1.50", r.Get("Const", "BaseURL"));
        Assert.Equal("8001", r.Get("Const", "DiagnosticsPort"));
        Assert.Equal("8010", r.Get("Network", "ConsolePort"));
        Assert.Equal("http://192.168.1.50:8001/welcome", r.Get("GridInfoService", "welcome"));
    }

    [Fact]
    public void Viewer_password_link_points_to_forgot_password()
    {
        Write(Make(plan: OwnerPlan.SimplePublic, hostname: "203.0.113.7"));
        Assert.Equal("http://203.0.113.7:8001/guest/forgot-password", Robust().Get("GridInfoService", "password"));
    }

    /// <summary>Featured places (spec 2026-11-21-featured-places-design): every region counts parcel traffic with GridGate's module.</summary>
    [Fact]
    public void Region_ini_turns_on_the_traffic_counter()
    {
        Write(Make());
        Assert.Equal("GridGateTraffic", Region().Get("Dwell", "DwellModule"));
    }

    /// <summary>Featured places' pictures: Robust loads GridGate's snapshot converter on its private port.</summary>
    [Fact]
    public void Robust_lists_the_snapshot_converter()
    {
        Write(Make());
        Assert.Equal("${Const|PrivatePort}/GridGateSnapshots.dll:GridGateSnapshotsConnector",
            Robust().Get("ServiceList", "GridGateSnapshotsConnector"));
    }

    [Fact]
    public void Region_ready_reports_to_the_gridgate_route_and_templates_name_the_grid_GridGate()
    {
        Write(Make());
        Assert.Equal("http://127.0.0.1:8001/gridgate/regionready", Region().Get("RegionReady", "alert_uri"));
        Assert.Equal("GridGate", IniDocument.Load(Path.Combine(_paths.RuntimeOpenSim, "Robust.HG.ini.proto")).Get("Const", "GridName"));
        Assert.Equal("GridGate", IniDocument.Load(Path.Combine(_paths.RuntimeOpenSim, "config-include", "Proto", "OsGrid", "OpenSim.ini")).Get("Const", "GridName"));
    }

    [Fact]
    public void Login_asks_the_launcher_about_the_terms_and_shows_the_terms_page()
    {
        Write(Make(plan: OwnerPlan.SimplePublic, hostname: "203.0.113.7"));
        var r = Robust();
        Assert.Equal("http://127.0.0.1:8001/gridgate/terms", r.Get("LoginService", "TermsCheckURL"));
        // Firestorm loads the reply as a page only when it contains "http://".
        Assert.Equal("http://203.0.113.7:8001/terms", r.Get("LoginService", "TermsPageURL"));
    }

    [Fact]
    public void Robust_login_search_url_points_at_the_search_page()
    {
        Write(Make(plan: OwnerPlan.SimplePublic, hostname: "203.0.113.7"));
        // The viewer replaces [QUERY] with the typed words, so the brackets stay unencoded.
        Assert.Equal("http://203.0.113.7:8001/search?q=[QUERY]", Robust().Get("LoginService", "SearchURL"));
    }

    [Fact]
    public void No_login_search_url_without_a_guest_side()
    {
        // A Region Server has no staff pages, so the proto's third-party SearchURL stays commented out.
        Write(Make(plan: OwnerPlan.RegionServer, hostname: "203.0.113.7"));
        Assert.Null(Robust().Get("LoginService", "SearchURL"));
    }

    [Fact]
    public void Register_points_at_sign_up()
    {
        Write(Make(plan: OwnerPlan.SimplePublic, hostname: "203.0.113.7"));
        Assert.Equal("http://203.0.113.7:8001/signup", Robust().Get("GridInfoService", "register"));
    }

    [Fact]
    public void Register_and_password_point_at_the_website()
    {
        var settings = Make();
        Write(settings);
        Assert.EndsWith("/signup", Robust().Get("GridInfoService", "register"));
        Assert.Equal(WebsiteAddress.ForgotPassword(settings), Robust().Get("GridInfoService", "password"));
    }

    [Fact]
    public void Region_profiles_point_at_robust()
    {
        var settings = Make();
        Write(settings);
        var url = Region().Get("UserProfiles", "ProfileServiceURL");
        Assert.False(string.IsNullOrWhiteSpace(url));
        // The profile URL is "${Const|BaseURL}:${Const|PublicPort}"; the region file's PublicPort is Robust's.
        Assert.EndsWith(":${Const|PublicPort}", url);
        Assert.Equal(settings.RobustPublicPort.ToString(), Region().Get("Const", "PublicPort"));
    }

    [Fact]
    public void Allow_set_password_never_on()
    {
        Write(Make());
        Assert.Null(Robust().Get("AuthenticationService", "AllowSetPassword"));
        var text = File.ReadAllText(Path.Combine(_paths.RuntimeOpenSim, "Robust.HG.ini"));
        Assert.DoesNotMatch(@"(?im)^\s*AllowSetPassword\s*=\s*true", text);
    }

    private static LauncherSettings JoinMake(OwnerPlan plan, bool programs) => Make(plan: plan, hypergrid: true, hostname: "203.0.113.7") with
    {
        RobustPrivatePort = 8003,
        Programs = programs ? [new ProgramSettings("Region1", 8004, 8011), new ProgramSettings("Region2", 8006, 8012)] : [],
        Regions = programs
            ?
            [
                new RegionSettings("Region1", "A", Guid.NewGuid(), UdpPort: 8004),
                new RegionSettings("Region1", "B", Guid.NewGuid(), 1001, 1000, UdpPort: 8005),
                new RegionSettings("Region2", "C", Guid.NewGuid(), 1002, 1000, UdpPort: 8006),
            ]
            : [],
    };

    [Fact]
    public void Robust_grid_info_publishes_the_join_keys()
    {
        Write(JoinMake(OwnerPlan.GridAsset, programs: true));
        var r = Robust();
        Assert.Equal("8003", r.Get("GridInfoService", "gridgate_private_port"));
        Assert.Equal("true", r.Get("GridInfoService", "gridgate_hypergrid"));
        Assert.Equal("8004-8006", r.Get("GridInfoService", "gridgate_region_ports"));
        Assert.Equal("grid-asset", r.Get("GridInfoService", "gridgate_plan"));
        Assert.Equal(LauncherVersion.Current, r.Get("GridInfoService", "gridgate_version"));
    }

    [Fact]
    public void Robust_grid_info_region_ports_are_empty_without_programs()
    {
        Write(JoinMake(OwnerPlan.GridAsset, programs: false));
        Assert.Equal("", Robust().Get("GridInfoService", "gridgate_region_ports") ?? "");
    }

    [Fact]
    public void Robust_grid_info_names_the_local_plan()
    {
        Write(Make(plan: OwnerPlan.Local));
        Assert.Equal("local", Robust().Get("GridInfoService", "gridgate_plan"));
    }

    [Fact]
    public void Region_ini_points_state_dirs_outside_runtime()
    {
        Write(Make());
        var r = Region();
        var values = new[]
        {
            r.Get("Startup", "regionload_regionsdir")!, r.Get("Startup", "PIDFile")!,
            r.Get("YEngine", "ScriptEnginesPath")!, Flotsam().Get("AssetCache", "CacheDirectory")!,
        };
        var data = _paths.Data.Replace('\\', '/');
        foreach (var v in values)
        {
            Assert.StartsWith(data, v);
            Assert.DoesNotContain("runtime", v.Substring(data.Length));
            Assert.DoesNotContain('\\', v);
        }
        Assert.EndsWith("/", values[0]);
    }

    [Fact]
    public void FsAssets_directories_set_in_assets_section_and_bakes_left_alone()
    {
        Write(Make());
        var r = Robust();
        Assert.Equal(_paths.FsAssetsData.Replace('\\', '/'), r.Get("AssetService", "BaseDirectory"));
        Assert.Equal(_paths.FsAssetsSpool.Replace('\\', '/'), r.Get("AssetService", "SpoolDirectory"));
        Assert.Equal("./bakes", r.Get("BakedTextureService", "BaseDirectory"));
    }

    [Theory]
    [InlineData("BulletSim", "Meshmerizer")]
    [InlineData("ubODE", "ubODEMeshmerizer")]
    public void BulletSim_gets_Meshmerizer_and_ubODE_gets_ubODEMeshmerizer(string physics, string meshing)
    {
        Write(Make(physics));
        var r = Region();
        Assert.Equal(physics, r.Get("Startup", "physics"));
        Assert.Equal(meshing, r.Get("Startup", "meshing"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void No_active_third_party_urls_in_any_generated_file(bool moneyOn)
    {
        var s = Make(owner: true);
        if (moneyOn)
            new GridConfigWriter(_paths, Core.Money.MoneyGate.Open).Write(s with
            {
                Money = new Core.Money.MoneySettings(Mode: Core.Money.MoneyMode.Play, ProgramKeys: new() { ["Region1"] = "k" }),
            }, []);
        else
            Write(s);
        var docs = new[] { Robust(), Region(), Grid(), Flotsam(),
            IniDocument.Load(Path.Combine(_paths.RegionDefinitionDir("Region1"), "Welcome Area.ini")) };
        foreach (var doc in docs)
            foreach (var (section, key, value) in doc.ActiveEntries())
            {
                foreach (var bad in new[] { "outworldz.com", "hyperica.com", "gloebit.com" })
                    Assert.False(value.Contains(bad, StringComparison.OrdinalIgnoreCase), $"[{section}] {key}={value}");
                // Only GridGate's own module may be named, and only in [Economy] while money is on.
                if (key.Equals("economymodule", StringComparison.OrdinalIgnoreCase))
                    Assert.Equal(moneyOn && section == "Economy" ? "GridGateMoneyModule" : "", value);
            }
        // the prototype on disk is untouched
        Assert.Contains("outworldz.com", File.ReadAllText(Path.Combine(_paths.RuntimeOpenSim, "Robust.HG.ini.proto")));
    }

    /// <summary>
    /// Nini rejects any line that is not blank, a comment, a section or key=value ("Expected assignment operator").
    /// Robust.HG.ini.proto starts with a stray "3; *", which stopped Robust from booting (found in Task 10).
    /// </summary>
    [Fact]
    public void Generated_files_contain_only_lines_Nini_can_parse()
    {
        Write(Make(owner: true));
        var files = new[]
        {
            Path.Combine(_paths.RuntimeOpenSim, "Robust.HG.ini"),
            Path.Combine(_paths.RuntimeOpenSim, "config-include", "GridCommon.ini"),
            Path.Combine(_paths.RuntimeOpenSim, "config-include", "FlotsamCache.ini"),
            Path.Combine(_paths.RegionDir("Region1"), "OpenSim.ini"),
            Path.Combine(_paths.RegionDefinitionDir("Region1"), "Welcome Area.ini"),
        };
        foreach (var file in files)
            foreach (var (line, n) in File.ReadAllLines(file).Select((l, i) => (l.Trim(), i + 1)))
                Assert.True(line.Length == 0 || line[0] is ';' or '#' || (line[0] == '[' && line.IndexOf(']') > 0) || line.IndexOf('=') > 0,
                    $"{Path.GetFileName(file)}:{n}: {line}");
    }

    /// <summary>
    /// Robust reads [Network] ConsolePort (HttpServerBase) but the region reads [Network] console_port
    /// (OpenSim.cs); the proto's console_port=${Const|http_listener_port} put the region console on the region
    /// HTTP port (found in Task 10).
    /// </summary>
    [Fact]
    public void Region_console_listens_on_console_port_key()
    {
        Write(Make());
        Assert.Equal("8011", Region().Get("Network", "console_port"));
        Assert.Equal("conuser", Region().Get("Network", "ConsoleUser"));
        Assert.Equal("conpass32chars", Region().Get("Network", "ConsolePass"));
        Assert.Equal("8010", Robust().Get("Network", "ConsolePort"));
    }

    [Fact]
    public void SmartStart_disabled_in_both()
    {
        Write(Make());
        foreach (var doc in new[] { Robust(), Region() })
        {
            Assert.Equal("False", doc.Get("SmartStart", "Enabled"));
            Assert.Equal("http://127.0.0.1:8001", doc.Get("SmartStart", "URL"));
            Assert.Equal("machine-1", doc.Get("SmartStart", "MachineID"));
        }
    }

    [Fact]
    public void Region_definition_file_named_after_region_with_matching_section()
    {
        Write(Make());
        var path = Path.Combine(_paths.RegionDefinitionDir("Region1"), "Welcome Area.ini");
        Assert.True(File.Exists(path));
        var d = IniDocument.Load(path);
        Assert.Equal("11111111-2222-3333-4444-555555555555", d.Get("Welcome Area", "RegionUUID"));
        Assert.Equal("1000,1001", d.Get("Welcome Area", "Location"));
        Assert.Equal("8004", d.Get("Welcome Area", "InternalPort"));
        Assert.Equal("192.168.1.50", d.Get("Welcome Area", "ExternalHostName"));
        Assert.Equal("256", d.Get("Welcome Area", "SizeX"));
        Assert.All(d.ActiveEntries(), e => Assert.Equal("Welcome Area", e.Section));
    }

    [Fact]
    public void No_region_means_no_region_files()
    {
        Write(Make() with { Programs = [], Regions = [] });
        Assert.True(File.Exists(Path.Combine(_paths.RuntimeOpenSim, "Robust.HG.ini")));
        Assert.False(Directory.Exists(_paths.RegionsRoot));
    }

    [Fact]
    public void Estates_keys_present_only_after_owner_created()
    {
        Write(Make());
        Assert.True(string.IsNullOrWhiteSpace(Region().Get("Estates", "DefaultEstateOwnerName")));
        Assert.True(string.IsNullOrWhiteSpace(Region().Get("Estates", "DefaultEstateOwnerUUID")));

        Write(Make(owner: true));
        var r = Region();
        Assert.Equal("My World Estate", r.Get("Estates", "DefaultEstateName"));
        Assert.Equal("Ada Lovelace", r.Get("Estates", "DefaultEstateOwnerName"));
        Assert.Equal("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", r.Get("Estates", "DefaultEstateOwnerUUID"));
    }

    private sealed class Contributor : IIniContributor
    {
        public IEnumerable<IniOverride> Contribute(LauncherSettings s) =>
            [new IniOverride("robust", "Hypergrid", "Foo", "bar"), new IniOverride("region", "Startup", "physics", "Contributed")];
    }

    [Fact]
    public void Overrides_and_contributors_win_over_generated_values()
    {
        Write(Make(overrides: [new IniOverride("region", "Startup", "physics", "BulletSim"),
                               new IniOverride("robust", "Const", "GridName", "Overridden")]));
        Assert.Equal("BulletSim", Region().Get("Startup", "physics"));
        Assert.Equal("Overridden", Robust().Get("Const", "GridName"));

        Write(Make(), new Contributor());
        Assert.Equal("Contributed", Region().Get("Startup", "physics"));
        Assert.Equal("bar", Robust().Get("Hypergrid", "Foo"));
        Assert.Null(Region().Get("Hypergrid", "Foo"));
    }

    [Fact]
    public void Paths_with_spaces_and_non_ascii_survive()
    {
        _paths = MakePaths("Gríd Gate");
        Write(Make());
        var expected = _paths.AssetCache.Replace('\\', '/');
        Assert.Contains("Gríd Gate", expected);
        Assert.Equal(expected, Flotsam().Get("AssetCache", "CacheDirectory"));
        Assert.StartsWith(_paths.Data.Replace('\\', '/'), Region().Get("Startup", "PIDFile"));
    }

    [Fact]
    public void HostAddress_detects_a_parseable_IPv4_address()
    {
        var ip = HostAddress.Detect();
        Assert.True(IPAddress.TryParse(ip, out var parsed));
        Assert.Equal(System.Net.Sockets.AddressFamily.InterNetwork, parsed!.AddressFamily);
    }

    [Fact]
    public void Writer_omits_estate_owner_keys_without_owner()
    {
        // A prototype that carries active owner keys must not leak them into a grid with no owner yet.
        var proto = Path.Combine(_paths.RuntimeOpenSim, "config-include", "Proto", "Robust", "OpenSim.ini");
        File.AppendAllText(proto, "\n[Estates]\nDefaultEstateOwnerName=Old Owner\nDefaultEstateOwnerUUID=00000000-0000-0000-0000-000000000001\n");

        Write(Make(owner: false));

        var active = Region().ActiveEntries().Where(e => e.Section == "Estates").Select(e => e.Key).ToList();
        Assert.DoesNotContain("DefaultEstateOwnerName", active);
        Assert.DoesNotContain("DefaultEstateOwnerUUID", active);
    }

    [Fact]
    public void Effective_whitespace_hostname_falls_back_to_detected() =>
        Assert.Equal(HostAddress.Detect(), HostAddress.Effective("   "));

    [Fact]
    public void Effective_trims_valid_hostname() =>
        Assert.Equal("host.lan", HostAddress.Effective(" host.lan "));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a host")]
    public void Effective_falls_back_to_detected_for_missing_or_invalid(string? configured) =>
        Assert.Equal(HostAddress.Detect(), HostAddress.Effective(configured));

    // ---- programs and regions (plan 4a) ----

    private static readonly Guid HomeId = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid BeachId = Guid.Parse("10000000-0000-0000-0000-000000000002");

    /// <summary>Home and Beach sharing program "Home" (8004/8011), Isle on its own (8006/8012).</summary>
    private static LauncherSettings TwoPrograms(bool beachParked = false, bool beachDeleted = false) => Make() with
    {
        Programs = [new ProgramSettings("Home", 8004, 8011), new ProgramSettings("Isle", 8006, 8012, "BulletSim")],
        Regions =
        [
            new RegionSettings("Home", "Home", HomeId, 1000, 1000, UdpPort: 8004),
            new RegionSettings("Home", "Beach", BeachId, 1001, 1000, UdpPort: 8005, Parked: beachParked,
                DeletedAt: beachDeleted ? DateTimeOffset.UnixEpoch : null),
            new RegionSettings("Isle", "Isle", Guid.NewGuid(), 1010, 1010, Size: 4, UdpPort: 8006),
        ],
    };

    private IniDocument ProgramIni(string instance) => IniDocument.Load(Path.Combine(_paths.RegionDir(instance), "OpenSim.ini"));

    private string RegionFile(string instance, string name) => Path.Combine(_paths.RegionDefinitionDir(instance), name + ".ini");

    [Fact]
    public void Writes_one_opensim_ini_per_program_with_its_ports()
    {
        Write(TwoPrograms());

        Assert.Equal("8004", ProgramIni("Home").Get("Const", "http_listener_port"));
        Assert.Equal("8011", ProgramIni("Home").Get("Network", "console_port"));
        Assert.Equal("8006", ProgramIni("Isle").Get("Const", "http_listener_port"));
        Assert.Equal("8012", ProgramIni("Isle").Get("Network", "console_port"));
        Assert.Equal("BulletSim", ProgramIni("Isle").Get("Startup", "physics"));
        Assert.EndsWith("/Isle.pid", ProgramIni("Isle").Get("Startup", "PIDFile"));
    }

    [Fact]
    public void Shared_program_gets_one_region_file_per_region()
    {
        Write(TwoPrograms());

        Assert.Equal("8004", IniDocument.Load(RegionFile("Home", "Home")).Get("Home", "InternalPort"));
        Assert.Equal("8005", IniDocument.Load(RegionFile("Home", "Beach")).Get("Beach", "InternalPort"));
        Assert.Equal("1001,1000", IniDocument.Load(RegionFile("Home", "Beach")).Get("Beach", "Location"));
    }

    [Fact]
    public void Region_size_sets_SizeX_and_SizeY()
    {
        Write(TwoPrograms());

        var isle = IniDocument.Load(RegionFile("Isle", "Isle"));
        Assert.Equal("1024", isle.Get("Isle", "SizeX"));
        Assert.Equal("1024", isle.Get("Isle", "SizeY"));
    }

    [Fact]
    public void Parked_held_and_deleted_regions_are_set_aside()
    {
        Write(TwoPrograms());
        Assert.True(File.Exists(RegionFile("Home", "Beach")));

        foreach (var (settings, held) in new[]
                 {
                     (TwoPrograms(beachParked: true), (IReadOnlySet<Guid>?)null),
                     (TwoPrograms(), new HashSet<Guid> { BeachId }),
                     (TwoPrograms(beachDeleted: true), null),
                 })
        {
            Write(TwoPrograms());
            new GridConfigWriter(_paths).Write(settings, [], held);

            Assert.False(File.Exists(RegionFile("Home", "Beach")));
            Assert.True(File.Exists(RegionFile("Home", "Beach") + ".off"));
            Assert.True(File.Exists(RegionFile("Home", "Home")));
        }
    }

    [Fact]
    public void Case_only_rename_leaves_one_region_file_in_the_new_case()
    {
        // The region was "home" before a rename to "Home": its old file is still there.
        var dir = _paths.RegionDefinitionDir("Home");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "home.ini"), "[home]\nRegionUUID = " + HomeId + "\n");

        Write(TwoPrograms());

        var active = Directory.EnumerateFiles(dir).Select(Path.GetFileName)
            .Where(n => n!.EndsWith(".ini", StringComparison.Ordinal)
                        && n.Equals("Home.ini", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.Equal(["Home.ini"], active);
        Assert.Equal("8004", IniDocument.Load(RegionFile("Home", "Home")).Get("Home", "InternalPort"));
    }

    // ---- region and program options (plan 4d) ----

    private static LauncherSettings WithOptions(ProgramOptions? po = null, string? physics = null, string? defaultPhysics = null,
        params (string Name, RegionOptions Opt)[] regions)
    {
        var list = regions.Length == 0 ? [("Home", new RegionOptions())] : regions;
        return Make() with
        {
            DefaultPhysics = defaultPhysics ?? "ubODE",
            Programs = [new ProgramSettings("Home", 8004, 8011, physics, po)],
            Regions = list.Select((r, i) => new RegionSettings("Home", r.Name, Guid.NewGuid(), 1000 + i, 1000,
                UdpPort: 8004 + i, Options: r.Opt)).ToList(),
        };
    }

    [Fact]
    public void Region_file_gets_only_the_options_that_are_set()
    {
        Write(WithOptions(regions: [("Home", new RegionOptions(MaxAgents: 20, MaxPrims: 5000, MaxNonPhysicalSize: 128, MaxPhysicalSize: 64, ClampSize: true)),
                                    ("Beach", new RegionOptions(MaxAgents: 5))]));

        var home = IniDocument.Load(RegionFile("Home", "Home"));
        Assert.Equal("20", home.Get("Home", "MaxAgents"));
        Assert.Equal("5000", home.Get("Home", "MaxPrims"));
        Assert.Equal("128", home.Get("Home", "NonPhysicalPrimMax"));
        Assert.Equal("64", home.Get("Home", "PhysicalPrimMax"));
        Assert.Equal("True", home.Get("Home", "ClampPrimSize"));

        var beach = IniDocument.Load(RegionFile("Home", "Beach"));
        Assert.Equal("5", beach.Get("Beach", "MaxAgents"));
        foreach (var k in new[] { "MaxPrims", "NonPhysicalPrimMax", "PhysicalPrimMax", "ClampPrimSize" })
            Assert.Null(beach.Get("Beach", k));
    }

    [Theory]
    [InlineData("ubODE", null, "ubODE", "ubODEMeshmerizer", null)]
    [InlineData("BulletSim", null, "BulletSim", "Meshmerizer", "false")]
    [InlineData("BulletSimThreaded", null, "BulletSim", "Meshmerizer", "true")]
    [InlineData(null, "BulletSimThreaded", "BulletSim", "Meshmerizer", "true")]
    public void Physics_rows_match_the_table(string? own, string? def, string physics, string meshing, string? separate)
    {
        Write(WithOptions(physics: own, defaultPhysics: def));

        var os = ProgramIni("Home");
        Assert.Equal(physics, os.Get("Startup", "physics"));
        Assert.Equal(meshing, os.Get("Startup", "meshing"));
        if (separate is not null) Assert.Equal(separate, os.Get("BulletSim", "UseSeparatePhysicsThread"));
    }

    [Fact]
    public void GridConfigWriter_Rapier_WritesBulletSimWithRapierEngine()
    {
        Write(WithOptions(physics: "Rapier"));

        var os = ProgramIni("Home");
        Assert.Equal("BulletSim", os.Get("Startup", "physics"));
        Assert.Equal("Meshmerizer", os.Get("Startup", "meshing"));
        Assert.Equal("Rapier", os.Get("BulletSim", "BulletEngine"));
        Assert.Equal("false", os.Get("BulletSim", "UseSeparatePhysicsThread"));
    }

    [Theory]
    [InlineData("BulletSim")]
    [InlineData("BulletSimThreaded")]
    [InlineData("ubODE")]
    public void GridConfigWriter_BulletSim_DoesNotWriteRapierEngine(string physics)
    {
        Write(WithOptions(physics: physics));

        var engine = ProgramIni("Home").Get("BulletSim", "BulletEngine");
        Assert.True(engine is null or "BulletUnmanaged", $"BulletEngine was {engine}");
    }

    [Fact]
    public void Scripts_off_disables_yengine()
    {
        Write(WithOptions(new ProgramOptions(Scripts: false)));
        Assert.Equal("false", ProgramIni("Home").Get("YEngine", "Enabled"));

        Write(WithOptions(new ProgramOptions(Scripts: true)));
        Assert.Equal("true", ProgramIni("Home").Get("YEngine", "Enabled"));

        Write(WithOptions() with { DefaultScripts = false });
        Assert.Equal("false", ProgramIni("Home").Get("YEngine", "Enabled"));
    }

    [Fact]
    public void Frame_rate_writes_frame_time()
    {
        Write(WithOptions(new ProgramOptions(MinTimerInterval: 0.2, FramesPerSecond: 20)));
        var os = ProgramIni("Home");
        Assert.Equal("0.2", os.Get("YEngine", "MinTimerInterval"));
        Assert.Equal("0.0500", os.Get("Startup", "FrameTime"));
    }

    [Fact]
    public void Numbers_use_the_invariant_culture()
    {
        var old = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
        try
        {
            Write(WithOptions(new ProgramOptions(MinTimerInterval: 0.25, FramesPerSecond: 40)));
            Assert.Equal("0.0250", ProgramIni("Home").Get("Startup", "FrameTime"));
            Assert.Equal("0.25", ProgramIni("Home").Get("YEngine", "MinTimerInterval"));
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = old; }
    }

    [Theory]
    [InlineData(MapQuality.None)]
    [InlineData(MapQuality.Simple)]
    [InlineData(MapQuality.Good)]
    [InlineData(MapQuality.Better)]
    [InlineData(MapQuality.Best)]
    public void Map_levels_write_every_map_key(MapQuality q)
    {
        Write(WithOptions(new ProgramOptions(Map: q)));

        var os = ProgramIni("Home");
        Assert.Equal(q != MapQuality.None ? "true" : "false", os.Get("Map", "GenerateMaptiles"));
        if (q != MapQuality.None)
            Assert.Equal(q == MapQuality.Simple ? "MapImageModule" : "Warp3DImageModule", os.Get("Map", "MapImageModule"));
        Assert.Equal(q >= MapQuality.Better ? "true" : "false", os.Get("Map", "TextureOnMapTile"));
        Assert.Equal(q >= MapQuality.Better ? "true" : "false", os.Get("Map", "DrawPrimOnMapTile"));
        Assert.Equal(q == MapQuality.Best ? "true" : "false", os.Get("Map", "TexturePrims"));
        Assert.Equal(q == MapQuality.Best ? "true" : "false", os.Get("Map", "RenderMeshes"));
    }

    [Fact]
    public void Permissions_are_written()
    {
        Write(WithOptions(new ProgramOptions(AllowGods: false, OwnerIsGod: false, ManagerIsGod: true)));

        var os = ProgramIni("Home");
        Assert.Equal("false", os.Get("Permissions", "allow_grid_gods"));
        Assert.Equal("false", os.Get("Permissions", "region_owner_is_god"));
        Assert.Equal("true", os.Get("Permissions", "region_manager_is_god"));
    }

    [Fact]
    public void Access_keys_use_underscored_names()
    {
        Write(WithOptions(regions: [("My Place", new RegionOptions(KeepResidentsOut: true)), ("Open", new RegionOptions())]));

        var os = ProgramIni("Home");
        Assert.Equal("DisallowResidents", os.Get("AuthorizationService", "Region_My_Place"));
        Assert.Null(os.Get("AuthorizationService", "Region_Open"));
    }

    [Fact]
    public void Concierge_regex_escapes_names()
    {
        Write(WithOptions(regions: [("Joe's (Beach)", new RegionOptions(AnnounceVisitors: true)),
                                    ("Home", new RegionOptions(AnnounceVisitors: true)),
                                    ("Quiet", new RegionOptions())]));

        var os = ProgramIni("Home");
        Assert.Equal("true", os.Get("Concierge", "enabled"));
        var value = os.Get("Concierge", "regions")!;
        Assert.Equal("^(?:Joe's\\ \\(Beach\\)|Home)$", value);
        // On disk the value stays quoted with its backslashes as written.
        Assert.Contains("regions = \"^(?:Joe's\\ \\(Beach\\)|Home)$\"",
            File.ReadAllText(Path.Combine(_paths.RegionDir("Home"), "OpenSim.ini")).Replace("regions=", "regions = "));
        var re = new System.Text.RegularExpressions.Regex(value,System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        Assert.Matches(re, "Joe's (Beach)");
        Assert.Matches(re, "Home");
        Assert.DoesNotMatch(re, "Homestead");
        Assert.DoesNotMatch(re, "Quiet");
    }

    [Fact]
    public void Concierge_is_off_when_nobody_announces()
    {
        Write(WithOptions());
        Assert.Equal("false", ProgramIni("Home").Get("Concierge", "enabled"));
    }

    [Fact]
    public void Programs_get_only_their_own_regions_access_keys()
    {
        var s = TwoPrograms() with
        {
            Regions =
            [
                new RegionSettings("Home", "Home", HomeId, 1000, 1000, UdpPort: 8004, Options: new RegionOptions(KeepResidentsOut: true)),
                new RegionSettings("Isle", "Isle", Guid.NewGuid(), 1010, 1010, UdpPort: 8006, Options: new RegionOptions(AnnounceVisitors: true)),
            ],
        };
        Write(s);

        Assert.Equal("DisallowResidents", ProgramIni("Home").Get("AuthorizationService", "Region_Home"));
        Assert.Null(ProgramIni("Isle").Get("AuthorizationService", "Region_Home"));
        Assert.Null(ProgramIni("Home").Get("AuthorizationService", "Region_Isle"));
        Assert.Equal("false", ProgramIni("Home").Get("Concierge", "enabled"));
        Assert.Equal("true", ProgramIni("Isle").Get("Concierge", "enabled"));
    }

    [Fact]
    public void Default_options_write_the_same_region_files_as_before()
    {
        Write(WithOptions());

        var keys = IniDocument.Load(RegionFile("Home", "Home")).ActiveEntries().Select(e => e.Key).ToList();
        Assert.Equal(["RegionUUID", "Location", "InternalAddress", "InternalPort", "ExternalHostName", "SizeX", "SizeY"], keys);
        var os = ProgramIni("Home");
        Assert.Equal("0.091", os.Get("Startup", "FrameTime"));
        Assert.Null(os.Get("YEngine", "MinTimerInterval"));
        Assert.Null(os.Get("AuthorizationService", "Region_Home"));
    }

    private static LauncherSettings RegionServer(bool hypergrid) => Make(plan: OwnerPlan.RegionServer, owner: true, hostname: "192.168.1.20") with
    {
        Join = new JoinedGrid("192.168.1.5", 8002, 8003, "Avalon", "http://192.168.1.5:8002/", "7.1.0", hypergrid, 8004, 8006),
        Setup = new SetupState(OwnerCreated: true, Owner: new OwnerInfo("Ann", "Lee", Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"))),
    };

    [Fact]
    public void Region_server_points_regions_at_the_grid_asset_server()
    {
        // The owner typed the Grid Asset Server's LAN address; the grid publishes its own public name as its login.
        var s = RegionServer(hypergrid: false);
        Write(s with { Join = s.Join! with { LoginUri = "http://grid.example.org:8002/" } });

        var r = Region();
        Assert.Equal("192.168.1.20", r.Get("Const", "BaseHostname"));
        Assert.Equal("http://grid.example.org", r.Get("Const", "BaseURL"));
        Assert.Equal("http://192.168.1.5", r.Get("Const", "PrivURL"));
        Assert.Equal("8002", r.Get("Const", "PublicPort"));
        Assert.Equal("8003", r.Get("Const", "PrivatePort"));
        Assert.Equal("config-include/Grid.ini", r.Get("Architecture", "Include-Architecture"));
        Assert.Equal("Ann Lee", r.Get("Estates", "DefaultEstateOwnerName"));
        Assert.True(string.IsNullOrWhiteSpace(r.Get("Estates", "DefaultEstateOwnerUUID")));
        Assert.Equal("false", Grid().Get("GridService", "AllowHypergridMapSearch"));
        Assert.Equal("192.168.1.20", IniDocument.Load(RegionFile("Region1", "Welcome Area")).Get("Welcome Area", "ExternalHostName"));
    }

    [Theory]
    [InlineData(MoneyMode.Off)]
    [InlineData(MoneyMode.Gloebit)]
    public void Paired_region_server_writes_no_money_service_when_the_grids_money_is_not_play_or_real(MoneyMode gridMoney)
    {
        // The pairing serves the grid's search too, so it stays saved; but a grid with money off (or on Gloebit) takes no
        // payments from this server, and nothing may point its regions' money module at the grid's link.
        var fingerprint = new string('A', 64);
        var s = RegionServer(hypergrid: false);
        Write(s with
        {
            Join = s.Join! with { Money = gridMoney, MoneyPort = 8000, MoneyFingerprint = fingerprint, Economy = "http://192.168.1.5:8001/economy/" },
            Money = new MoneySettings(Pairing: new ServerPairing("192.168.1.5", fingerprint, "the-key", DateTimeOffset.UtcNow)),
        });

        var r = Region();
        Assert.DoesNotContain(r.ActiveEntries(), e => e is { Section: "GridGateMoney", Key: "ServiceURI" or "RegionKey" or "ServiceFingerprint" });
        // The key goes only to search, which this pairing serves in every money mode.
        Assert.DoesNotContain(r.ActiveEntries(), e => e.Section != "GridGateSearch" && e.Value.Contains("the-key", StringComparison.Ordinal));
        Assert.Equal("the-key", r.Get("GridGateSearch", "RegionKey"));
    }

    [Fact]
    public void Region_server_advertises_the_port_of_the_grids_login_address()
    {
        var s = RegionServer(hypergrid: false);
        Write(s with { Join = s.Join! with { LoginUri = "https://grid.example.org:9000/" } });

        var r = Region();
        Assert.Equal("https://grid.example.org", r.Get("Const", "BaseURL"));
        Assert.Equal("9000", r.Get("Const", "PublicPort"));
        Assert.Equal("http://192.168.1.5", r.Get("Const", "PrivURL"));
        Assert.Equal("8003", r.Get("Const", "PrivatePort"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a url")]
    [InlineData("ftp://grid.example.org:21/")]
    public void Region_server_falls_back_to_the_typed_address_when_the_login_address_cannot_be_read(string login)
    {
        var s = RegionServer(hypergrid: false);
        Write(s with { Join = s.Join! with { LoginUri = login } });

        var r = Region();
        Assert.Equal("http://192.168.1.5", r.Get("Const", "BaseURL"));
        Assert.Equal("8002", r.Get("Const", "PublicPort"));
    }

    [Fact]
    public void Region_server_with_hypergrid_on_follows_the_grid_asset_server()
    {
        var s = RegionServer(hypergrid: true);
        Assert.False(s.Hypergrid);
        Write(s);

        Assert.Equal("config-include/GridHypergrid.ini", Region().Get("Architecture", "Include-Architecture"));
        Assert.Equal("true", Grid().Get("GridService", "AllowHypergridMapSearch"));
    }

    [Fact]
    public void Region_server_without_a_join_yet_writes_the_single_machine_endpoints()
    {
        Write(RegionServer(hypergrid: false) with { Join = null });

        var r = Region();
        Assert.Equal("http://127.0.0.1", r.Get("Const", "PrivURL"));
        Assert.Equal("8002", r.Get("Const", "PublicPort"));
    }

    private static LauncherSettings Connected(ConnectedGrid grid) => Make(plan: OwnerPlan.Connected, owner: true, hostname: "203.0.113.7") with
    {
        Connected = grid,
    };

    private static readonly ConnectedGrid Elsewhere = new(null, "Elsewhere", "http://10.0.0.9:8002/",
        "http://grid.example.org:8002/", "http://grid.example.org:8003/", "http://grid.example.org:8002/");

    private static readonly ConnectedGrid OsGrid = new("osgrid", "OSGrid", "http://login.osgrid.org/",
        "http://login.osgrid.org", "http://grid.osgrid.org/", "http://hg.osgrid.org/");

    [Fact]
    public void Connected_to_another_grid_uses_its_addresses()
    {
        Write(Connected(Elsewhere));

        var r = Region();
        Assert.Equal("203.0.113.7", r.Get("Const", "BaseHostname"));
        Assert.Equal("http://grid.example.org", r.Get("Const", "BaseURL"));
        Assert.Equal("8002", r.Get("Const", "PublicPort"));
        Assert.Equal("http://grid.example.org", r.Get("Const", "PrivURL"));
        Assert.Equal("8003", r.Get("Const", "PrivatePort"));
        Assert.Equal("config-include/GridHypergrid.ini", r.Get("Architecture", "Include-Architecture"));
        Assert.Equal("Ada Lovelace", r.Get("Estates", "DefaultEstateOwnerName"));
        Assert.True(string.IsNullOrWhiteSpace(r.Get("Estates", "DefaultEstateOwnerUUID")));
        Assert.Equal("${Const|PrivURL}:${Const|PrivatePort}", Grid().Get("AssetService", "AssetServerURI"));
        // The gatekeeper is the grid's own login address, so the hypergrid keys keep building it from [Const].
        Assert.Equal("${Const|BaseURL}:${Const|PublicPort}", Grid().Get("Hypergrid", "GatekeeperURI"));
        Assert.Equal("203.0.113.7", IniDocument.Load(RegionFile("Region1", "Welcome Area")).Get("Welcome Area", "ExternalHostName"));
    }

    [Fact]
    public void Connected_to_another_grid_without_gatekeeper_uses_grid_ini()
    {
        Write(Connected(Elsewhere with { GatekeeperUri = null }));

        Assert.Equal("config-include/Grid.ini", Region().Get("Architecture", "Include-Architecture"));
        Assert.Equal("false", Grid().Get("GridService", "AllowHypergridMapSearch"));
    }

    [Fact]
    public void Connected_to_another_grid_with_its_own_gatekeeper_points_hypergrid_there()
    {
        Write(Connected(Elsewhere with { GatekeeperUri = "http://hg.example.org:8002/" }));

        var g = Grid();
        foreach (var (section, key) in new[]
                 {
                     ("Hypergrid", "HomeURI"), ("Hypergrid", "GatekeeperURI"), ("GridService", "Gatekeeper"), ("Messaging", "Gatekeeper"),
                     ("HGInventoryAccessModule", "HomeURI"), ("HGInventoryAccessModule", "Gatekeeper"), ("HGAssetService", "HomeURI"),
                     ("UserAgentService", "UserAgentServerURI"),
                 })
            Assert.Equal("http://hg.example.org:8002", g.Get(section, key));
    }

    [Fact]
    public void Connected_never_writes_a_saved_gatekeeper_the_ini_reader_would_expand()
    {
        // Settings an older GridGate saved before the grid read refused it (money review 2026-11-15, H-1).
        Write(Connected(Elsewhere with { GatekeeperUri = "http://hg.example.org/${Network|ConsolePass}" }));

        Assert.Equal("${Const|BaseURL}:${Const|PublicPort}", Grid().Get("Hypergrid", "GatekeeperURI"));
        Assert.DoesNotContain("hg.example.org", Grid().Get("GridService", "Gatekeeper") ?? "");
    }

    [Fact]
    public void A_saved_grid_name_the_ini_reader_would_expand_is_never_written()
    {
        // A Connected or Region Server saves the other grid's name; an older GridGate saved it unchecked (H-1).
        Write(Connected(Elsewhere) with { GridName = "${Network|ConsolePass}" });

        Assert.DoesNotContain("${", Region().Get("Estates", "DefaultEstateName") ?? "");
    }

    [Fact]
    public void Connected_to_osgrid_uses_the_osgrid_proto()
    {
        var s = Connected(OsGrid);
        Write(s);

        var g = Grid();
        Assert.Equal("http://assets.osgrid.org", g.Get("AssetService", "AssetServerURI"));
        Assert.Equal("http://users.osgrid.org", g.Get("UserAccountService", "UserAccountServerURI"));
        Assert.Equal("http://hg.osgrid.org:80", g.Get("Hypergrid", "GatekeeperURI"));
        var conn = g.Get("DatabaseService", "ConnectionString")!;
        Assert.Contains("Database=opensim;", conn);
        Assert.Contains($"Port={s.MariaDbPort};", conn);

        var r = Region();
        Assert.Equal("203.0.113.7", r.Get("Const", "BaseHostname"));
        Assert.Equal("http://login.osgrid.org", r.Get("Const", "BaseURL"));
        Assert.Equal("80", r.Get("Const", "PublicPort"));
        Assert.Equal("http://groups.osgrid.org/xmlrpc.php", r.Get("Groups", "GroupsServerURI"));
        Assert.Equal("XmlRpcGroupsServicesConnector", r.Get("Groups", "ServicesConnectorModule"));
        Assert.Null(r.Get("Groups", "LocalService"));
        Assert.Equal("http://services.osgrid.org", r.Get("UserProfiles", "ProfileServiceURL"));
        Assert.Equal("http://xbakes.osgrid.org", r.Get("XBakes", "URL"));
        Assert.Equal("http://services.osgrid.org", r.Get("Messaging", "OfflineMessageURL"));
        Assert.Equal("MuteListModule", r.Get("Messaging", "MuteListModule"));
        Assert.Equal("http://services.osgrid.org", r.Get("Messaging", "MuteListURL"));
        // Textures are served by the region itself, as OSgrid's own OpenSim.ini says, not by OSgrid's login address.
        Assert.Equal("localhost", r.Get("ClientStack.LindenCaps", "Cap_GetTexture"));
        Assert.Equal("http://maptiles.osgrid.org:80", r.Get("SimulatorFeatures", "MapTileURL"));
        Assert.Equal("http://search.osgrid.org/v2/query.php", r.Get("Search", "SearchURL"));
    }

    [Fact]
    public void Search_section_points_at_the_launcher()
    {
        var s = Make() with { Search = new Core.Search.SearchSettings(new() { ["Region1"] = "search-key-region-one" }) };
        Write(s);

        var r = Region();
        Assert.Equal("OpenSimSearch", r.Get("Search", "Module"));
        Assert.Equal("http://127.0.0.1:8001/search/v1/query", r.Get("Search", "SearchURL"));
        Assert.Equal("http://127.0.0.1:8001/search/v1/", r.Get("GridGateSearch", "ServiceURI"));
        Assert.Equal("search-key-region-one", r.Get("GridGateSearch", "RegionKey"));
        Assert.Equal("false", r.Get("DataSnapshot", "index_sims"));
    }

    [Theory]
    [InlineData(MoneyMode.Off, "off")]
    [InlineData(MoneyMode.Gloebit, "gloebit")]
    public void Grid_info_publishes_the_link_with_money_off_or_gloebit(MoneyMode mode, string published)
    {
        // A Grid Asset Server's Region Servers pair and send over the link whatever its money mode.
        Write(Make(plan: OwnerPlan.GridAsset) with { MoneyPort = 8123, Money = new MoneySettings(Mode: mode) });

        var r = Robust();
        Assert.Equal(published, r.Get("GridInfoService", "gridgate_money"));
        Assert.Equal("8123", r.Get("GridInfoService", "gridgate_money_port"));
        using var cert = Core.Money.MoneyCertificate.LoadOrCreate(Path.Combine(_paths.Security, Core.Money.MoneyCertificate.FileName), TimeProvider.System);
        Assert.Equal(Core.Money.MoneyCertificate.Fingerprint(cert), r.Get("GridInfoService", "gridgate_money_fingerprint"));
        // The regions' own money stays as it is with money Off.
        if (mode == MoneyMode.Off)
            Assert.DoesNotContain(Region().ActiveEntries(), e => e.Section == "GridGateMoney");

        // A Simple public grid has no Region Servers: nothing about the link.
        Write(Make(plan: OwnerPlan.SimplePublic, hostname: "203.0.113.7"));

        Assert.DoesNotContain(Robust().ActiveEntries(), e => e.Key is "gridgate_money_port" or "gridgate_money_fingerprint");
    }

    [Fact]
    public void Grid_info_publishes_the_web_port_on_a_grid_asset_server()
    {
        Write(Make(plan: OwnerPlan.GridAsset) with { WebPort = 8101 });

        Assert.Equal("8101", Robust().Get("GridInfoService", "gridgate_web_port"));

        // Only a Grid Asset Server has Region Servers to tell.
        Write(Make(plan: OwnerPlan.SimplePublic, hostname: "203.0.113.7"));

        Assert.DoesNotContain(Robust().ActiveEntries(), e => e.Key == "gridgate_web_port");
    }

    [Theory]
    [InlineData(MoneyMode.Off)]
    [InlineData(MoneyMode.Gloebit)]
    [InlineData(MoneyMode.Play)]
    public void Region_server_search_section_when_paired(MoneyMode gridMoney)
    {
        // One pairing serves money and search: search follows it whatever the grid's money mode.
        var fingerprint = new string('B', 64);
        var s = RegionServer(hypergrid: false);
        Write(s with
        {
            Join = s.Join! with { Money = gridMoney, MoneyPort = 8000, MoneyFingerprint = fingerprint, WebPort = 8101 },
            Money = new MoneySettings(Pairing: new ServerPairing("192.168.1.5", fingerprint, "the-pairing-key", DateTimeOffset.UtcNow)),
        });

        var r = Region();
        Assert.Equal("OpenSimSearch", r.Get("Search", "Module"));
        Assert.Equal("http://192.168.1.5:8101/search/v1/query", r.Get("Search", "SearchURL"));
        Assert.Equal("https://192.168.1.5:8000/search/v1/", r.Get("GridGateSearch", "ServiceURI"));
        Assert.Equal("the-pairing-key", r.Get("GridGateSearch", "RegionKey"));
        Assert.Equal(fingerprint, r.Get("GridGateSearch", "ServiceFingerprint"));
        Assert.Equal("false", r.Get("DataSnapshot", "index_sims"));
    }

    [Theory]
    [InlineData(null, "192.168.1.5", 8000)]          // never paired
    [InlineData("the-pairing-key", "192.168.1.9", 8000)] // paired with another grid
    [InlineData("the-pairing-key", "192.168.1.5", null)] // the grid no longer publishes its link
    [InlineData("", "192.168.1.5", 8000)]             // no key
    public void Region_server_search_section_when_not_paired(string? key, string pairedHost, int? linkPort)
    {
        var fingerprint = new string('B', 64);
        var s = RegionServer(hypergrid: false);
        Write(s with
        {
            Join = s.Join! with { MoneyPort = linkPort, MoneyFingerprint = linkPort is null ? null : fingerprint, WebPort = 8101 },
            Money = key is null ? new MoneySettings() : new MoneySettings(Pairing: new ServerPairing(pairedHost, fingerprint, key, DateTimeOffset.UtcNow)),
        });

        var r = Region();
        Assert.Equal("OpenSimSearch", r.Get("Search", "Module"));
        Assert.Equal("http://192.168.1.5:8101/search/v1/query", r.Get("Search", "SearchURL"));
        Assert.Equal("false", r.Get("DataSnapshot", "index_sims"));
        Assert.DoesNotContain(r.ActiveEntries(), e => e.Section == "GridGateSearch");
        Assert.DoesNotContain(r.ActiveEntries(), e => e.Value.Contains("the-pairing-key", StringComparison.Ordinal));
    }

    [Fact]
    public void Region_server_search_section_when_the_published_certificate_changed()
    {
        var s = RegionServer(hypergrid: false);
        Write(s with
        {
            Join = s.Join! with { MoneyPort = 8000, MoneyFingerprint = new string('C', 64), WebPort = 8101 },
            Money = new MoneySettings(Pairing: new ServerPairing("192.168.1.5", new string('B', 64), "the-pairing-key", DateTimeOffset.UtcNow)),
        });

        Assert.DoesNotContain(Region().ActiveEntries(), e => e.Section == "GridGateSearch");
    }

    [Fact]
    public void Region_server_without_web_port_leaves_search_url()
    {
        // An older Grid Asset Server doesn't publish its web port: the regions' search address stays as it was (the
        // prototype's third-party one is already off).
        var fingerprint = new string('B', 64);
        var s = RegionServer(hypergrid: false);
        Write(s with
        {
            Join = s.Join! with { MoneyPort = 8000, MoneyFingerprint = fingerprint },
            Money = new MoneySettings(Pairing: new ServerPairing("192.168.1.5", fingerprint, "the-pairing-key", DateTimeOffset.UtcNow)),
        });

        var r = Region();
        Assert.Null(r.Get("Search", "SearchURL"));
        Assert.Null(r.Get("Search", "Module"));
        Assert.Equal("https://192.168.1.5:8000/search/v1/", r.Get("GridGateSearch", "ServiceURI"));
        Assert.Equal("false", r.Get("DataSnapshot", "index_sims"));
    }

    [Fact]
    public void Connected_server_keeps_the_presets_search()
    {
        var s = Connected(OsGrid) with { Search = new Core.Search.SearchSettings(new() { ["Region1"] = "search-key-region-one" }) };
        Write(s);

        var r = Region();
        Assert.Equal("http://search.osgrid.org/v2/query.php", r.Get("Search", "SearchURL"));
        Assert.Null(r.Get("GridGateSearch", "ServiceURI"));
        Assert.Null(r.Get("GridGateSearch", "RegionKey"));
    }

    public static TheoryData<string, OwnerPlan, string, bool> SnapshotCases => new()
    {
        { "local", OwnerPlan.Local, "192.168.1.50", false },
        { "simple-public", OwnerPlan.SimplePublic, "203.0.113.7", true },
        { "grid-asset", OwnerPlan.GridAsset, "203.0.113.7", true },
    };

    /// <summary>
    /// The INIs the single-machine plans wrote before the Region Server existed, captured from the writer then. Set
    /// GG_CAPTURE_SNAPSHOTS=1 to rewrite them (only when a change to these INIs is intended).
    /// </summary>
    [Theory]
    [MemberData(nameof(SnapshotCases))]
    public void Single_machine_plans_write_what_they_did_before(string name, OwnerPlan plan, string host, bool hypergrid)
    {
        // The launcher gives every program a search key before it writes; a fixed one keeps the snapshot stable.
        Write(Make(plan: plan, hypergrid: hypergrid, hostname: host, owner: true) with
        {
            Search = new Core.Search.SearchSettings(new() { ["Region1"] = "snapshot-search-key" }),
        });

        var files = new Dictionary<string, string>
        {
            ["OpenSim.ini"] = Path.Combine(_paths.RegionDir("Region1"), "OpenSim.ini"),
            ["GridCommon.ini"] = Path.Combine(_paths.RuntimeOpenSim, "config-include", "GridCommon.ini"),
            ["Region.ini"] = RegionFile("Region1", "Welcome Area"),
        };
        var dir = Path.Combine(Path.GetDirectoryName(RepoBin())!, "Launcher", "GridGate.Launcher.Tests", "Snapshots");
        foreach (var (file, path) in files)
        {
            var actual = Normalize(File.ReadAllText(path)).Replace(_root, "<ROOT>").Replace(Normalize(_root, true), "<ROOT>");
            var snapshot = Path.Combine(dir, $"{name}.{file}");
            if (Environment.GetEnvironmentVariable("GG_CAPTURE_SNAPSHOTS") == "1")
            {
                Directory.CreateDirectory(dir);
                File.WriteAllText(snapshot, actual);
            }
            Assert.Equal(Normalize(File.ReadAllText(snapshot)), actual);
        }
    }

    /// <summary>Landing regions (2.14) go in the "Set by GridGate" slot of [GridService], between its START and END lines.</summary>
    [Fact]
    public void Landing_lines_fill_the_grid_service_slot()
    {
        var first = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var other = Guid.Parse("99999999-2222-3333-4444-555555555555");
        var s = Make() with
        {
            Regions = [.. Make().Regions, new RegionSettings("Region1", "Beach", other, 1001, 1001, UdpPort: 8005)],
            Landing = new LandingSettings(other, [first]),
        };

        Write(s);

        var r = Robust();
        Assert.Equal("DefaultRegion, DefaultHGRegion, -FallbackRegion", r.Get("GridService", $"Region_{other}"));
        Assert.Equal("FallbackRegion, -DefaultRegion, -DefaultHGRegion", r.Get("GridService", $"Region_{first}"));
        var lines = File.ReadAllLines(Path.Combine(_paths.RuntimeOpenSim, "Robust.HG.ini")).Select(l => l.Trim()).ToList();
        var start = lines.IndexOf("; START  <= Leave this line");
        Assert.StartsWith($"Region_{first}", lines[start + 1]);
        Assert.StartsWith($"Region_{other}", lines[start + 2]);
        Assert.Equal("; END  <= Leave this line", lines[start + 3]);
    }

    [Fact]
    public void Without_a_landing_choice_the_first_region_is_the_default()
    {
        Write(Make());

        Assert.Equal("DefaultRegion, DefaultHGRegion, -FallbackRegion",
            Robust().Get("GridService", "Region_11111111-2222-3333-4444-555555555555"));
    }

    /// <summary>A Region Server's regions land wherever the grid it joined says; its own Robust INI is never run.</summary>
    [Fact]
    public void A_region_server_writes_no_landing_lines()
    {
        Write(RegionServer(hypergrid: false));

        Assert.Null(Robust().Get("GridService", "Region_11111111-2222-3333-4444-555555555555"));
    }

    private static string Normalize(string text, bool slashes = false) =>
        (slashes ? text.Replace(Path.DirectorySeparatorChar, (char)47) : text).ReplaceLineEndings(((char)10).ToString());
}
