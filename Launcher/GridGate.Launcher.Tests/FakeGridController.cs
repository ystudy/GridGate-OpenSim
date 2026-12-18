using GridGate.Launcher.Core.Database;
using GridGate.Launcher.Core.Grid;
using GridGate.Launcher.Core.OpenSim;
using GridGate.Launcher.Core.Plans;
using GridGate.Launcher.Core.Processes;
using GridGate.Launcher.Core.Settings;

namespace GridGate.Launcher.Tests;

/// <summary>An <see cref="IGridController"/> that records calls; the region alert handling is the real rule (logins on/off).</summary>
internal sealed class FakeGridController : IGridController
{
    private volatile bool _loginsEnabled;

    public List<string> Calls { get; } = new();
    public ProcessState RegionState { get; set; } = ProcessState.Running;
    public bool HasRegion { get; set; } = true;

    /// <summary>Runs inside <see cref="StartAsync"/> (ordering probes, thrown exceptions).</summary>
    public Func<CancellationToken, Task> OnStart { get; set; } = _ => Task.CompletedTask;

    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Record(string call) { lock (Calls) Calls.Add(call); }

    public string[] Snapshot() { lock (Calls) return Calls.ToArray(); }

    public async Task StartAsync(CancellationToken ct)
    {
        Record("StartAsync");
        try { await OnStart(ct); }
        finally { Started.TrySetResult(); }
    }

    public Task StopAllAsync(CancellationToken ct) { Record("StopAllAsync"); return Task.CompletedTask; }

    public Task DetachAsync() { Record("DetachAsync"); return Task.CompletedTask; }

    private int _createOwnerCalls;
    public int CreateOwnerCalls => Volatile.Read(ref _createOwnerCalls);

    /// <summary>The last owner created: (first, last, password, email).</summary>
    public (string First, string Last, string Password, string? Email)? CreatedOwner { get; private set; }

    /// <summary>Thrown by <see cref="CreateOwnerAsync"/> when set.</summary>
    public Exception? OwnerError { get; set; }

    /// <summary>Runs inside <see cref="CreateOwnerAsync"/> before the owner is saved (blocking probes).</summary>
    public Func<CancellationToken, Task> OnCreateOwner { get; set; } = _ => Task.CompletedTask;

    /// <summary>Like the controller: saves Setup.OwnerCreated and Setup.Owner through <see cref="UpdateSettings"/>.</summary>
    public async Task<RobustAccount> CreateOwnerAsync(string first, string last, string password, string? email, CancellationToken ct)
    {
        Record("CreateOwner " + first + " " + last);
        Interlocked.Increment(ref _createOwnerCalls);
        await OnCreateOwner(ct);
        if (OwnerError is { } e) throw e;
        CreatedOwner = (first, last, password, email);
        var account = new RobustAccount(Guid.NewGuid(), first, last, 200, email ?? "");
        UpdateSettings(l => l with { Setup = l.Setup with { OwnerCreated = true, Owner = new OwnerInfo(first, last, account.PrincipalId) } });
        return account;
    }

    /// <summary>
    /// Runs inside <see cref="CreateRegionAsync"/> before the region is saved (blocking probes, thrown exceptions);
    /// the default reports the controller's three stages.
    /// </summary>
    public Func<IProgress<string>?, CancellationToken, Task> OnCreateRegion { get; set; } = (progress, _) =>
    {
        progress?.Report("Creating your region");
        progress?.Report("Loading the region content");
        progress?.Report("Waiting for the region to accept logins");
        return Task.CompletedTask;
    };

    /// <summary>
    /// Like the controller: saves the region (at <paramref name="at"/>, else <see cref="FirstRegionSpot"/>), then
    /// Setup.RegionCreated, through <see cref="UpdateSettings"/>. A chosen square is recorded as " at X,Y".
    /// </summary>
    public async Task CreateRegionAsync(string name, string content, CancellationToken ct, IProgress<string>? progress = null, (int X, int Y)? at = null)
    {
        Record("CreateRegion " + name + " " + content + (at is { } chosen ? $" at {chosen.X},{chosen.Y}" : ""));
        await OnCreateRegion(progress, ct);
        var (x, y) = at ?? FirstRegionSpot ?? (1000, 1000);
        UpdateSettings(l => l with
        {
            Programs = [new ProgramSettings(GridController.SafeFolderName(name), l.RegionPort, l.RegionConsolePort)],
            Regions = [new RegionSettings(GridController.SafeFolderName(name), name, Guid.NewGuid(), x, y, Content: content, UdpPort: l.RegionPort)],
            Setup = l.Setup with { RegionCreated = true },
        });
    }

    /// <summary>What <see cref="FirstRegionSpotAsync"/> returns; it throws <see cref="SpotFailure"/> instead when set.</summary>
    public (int X, int Y)? FirstRegionSpot { get; set; } = (1000, 1000);

    /// <summary>Thrown by <see cref="FirstRegionSpotAsync"/> and <see cref="FirstRegionSpotErrorAsync"/> when set (a grid that doesn't answer).</summary>
    public Exception? SpotFailure { get; set; }

    /// <summary>Regions on the joined grid's map, which <see cref="FirstRegionSpotErrorAsync"/> counts like the controller does.</summary>
    public List<MapRegion> MapRegions { get; } = [];

    public Task<(int X, int Y)?> FirstRegionSpotAsync(string name, CancellationToken ct)
    {
        Record("FirstRegionSpot " + name);
        return SpotFailure is { } e ? Task.FromException<(int X, int Y)?>(e) : Task.FromResult(FirstRegionSpot);
    }

    /// <summary>The controller's rule (<see cref="RegionPlacement.SpotError"/>) against the settings and <see cref="MapRegions"/>.</summary>
    public Task<string?> FirstRegionSpotErrorAsync(string name, int x, int y, CancellationToken ct)
    {
        Record($"FirstRegionSpotError {name} {x},{y}");
        return SpotFailure is { } e ? Task.FromException<string?>(e)
            : Task.FromResult(RegionPlacement.SpotError(CurrentSettings(), x, y, 1, elsewhere: MapRegions));
    }

    /// <summary>The <see cref="GridStatus.StartFailure"/> of the status built from the other properties.</summary>
    public StartFailure? StartFailure { get; set; }

    /// <summary>A program's own state, by instance; the others are in <see cref="RegionState"/>.</summary>
    public Dictionary<string, ProcessState> ProgramStates { get; } = new();

    /// <summary>When set, <see cref="GetStatus"/> returns it instead of the status built from the other properties.</summary>
    public GridStatus? Status { get; set; }

    public GridStatus GetStatus()
    {
        if (Status is { } fixedStatus) return fixedStatus;
        var running = new ComponentStatus("x", ProcessState.Running, null, null, null, null);
        // Every live region in its settings, each in the state RegionState gives its program; without any (or without
        // settings) the fake has one of its own, Welcome, as version 1's did.
        List<RegionSettings> regions = !HasRegion ? []
            : SettingsSource is not null && RegionModel.Live(CurrentSettings()).ToList() is { Count: > 0 } live ? live
            : [new RegionSettings("Welcome", "Welcome", Guid.Empty)];
        ComponentStatus Program(string instance) =>
            new("region", ProgramStates.GetValueOrDefault(instance, RegionState), null, null, null, null);
        return new GridStatus(running with { Name = "database" }, running with { Name = "robust" },
            regions.GroupBy(r => r.Instance).Select(g => new ProgramStatus(g.Key, Program(g.Key), g.Select(r => r.Uuid).ToList())).ToList(),
            regions.Select(r => new RegionStatus(r.Uuid, r.Name, r.Instance, RegionStates.Derive(r, Program(r.Instance), false, null, true), _loginsEnabled,
                r.X, r.Y, r.Size, regions.Where(o => o.Instance == r.Instance && o.Uuid != r.Uuid).Select(o => o.Name).ToList())).ToList(),
            _loginsEnabled, "http://127.0.0.1:8002", StartFailure);
    }

    /// <summary>Thrown by the component operations when set.</summary>
    public Exception? ComponentError { get; set; }

    /// <summary>Runs inside every component operation with the token it was given.</summary>
    public Func<CancellationToken, Task> OnComponent { get; set; } = _ => Task.CompletedTask;

    /// <summary>What <see cref="CurrentSettings"/> returns (the controller's cached settings in the real host).</summary>
    public Func<LauncherSettings>? SettingsSource { get; set; }

    /// <summary>Where <see cref="UpdateSettings"/> saves (the settings file in the test host); nothing is saved when null.</summary>
    public Action<LauncherSettings>? SettingsSink { get; set; }

    /// <summary>The writeConfig argument of every <see cref="UpdateSettings"/> call, in order.</summary>
    public List<bool> UpdateWriteConfig { get; } = new();

    public LauncherSettings CurrentSettings() =>
        (SettingsSource ?? throw new InvalidOperationException("No settings source set on the fake grid."))();

    public Task RestartComponentAsync(string name, CancellationToken ct) => Component("Restart " + name, ct);

    public Task StartComponentAsync(string name, CancellationToken ct) => Component("Start " + name, ct);

    public Task StopComponentAsync(string name, CancellationToken ct) => Component("Stop " + name, ct);

    private async Task Component(string call, CancellationToken ct)
    {
        Record(call);
        await OnComponent(ct);
        if (ComponentError is { } e) throw e;
    }

    public void RegenerateConfig() => Record("RegenerateConfig");

    public Task StartWorldAsync(bool everything, CancellationToken ct)
    {
        Record(everything ? "StartWorld everything" : "StartWorld");
        return Task.CompletedTask;
    }

    /// <summary>Every request <see cref="AddRegionAsync"/> got, in order.</summary>
    public List<NewRegion> AddedRegions { get; } = new();

    /// <summary>Runs inside <see cref="AddRegionAsync"/> before the region is saved (blocking probes, thrown exceptions).</summary>
    public Func<NewRegion, IProgress<string>?, CancellationToken, Task> OnAddRegion { get; set; } = (_, progress, _) =>
    {
        progress?.Report("Creating your region");
        progress?.Report("Loading the region content");
        progress?.Report("Waiting for the region to accept logins");
        return Task.CompletedTask;
    };

    /// <summary>The region <see cref="AddRegionAsync"/> saves; each added region gets a program of its own unless shared.</summary>
    public async Task<RegionSettings> AddRegionAsync(NewRegion request, CancellationToken ct, IProgress<string>? progress = null)
    {
        Record($"AddRegion {request.Name}");
        lock (AddedRegions) AddedRegions.Add(request);
        await OnAddRegion(request, progress, ct);
        var region = new RegionSettings(request.ShareWith ?? GridController.SafeFolderName(request.Name), request.Name, Guid.NewGuid(),
            request.X, request.Y, request.Content, request.Size);
        UpdateSettings(l => l with { Regions = [.. l.Regions, region] });
        return region;
    }

    public Task RegionPowerAsync(Guid regionId, RegionPower action, CancellationToken ct) => Component($"RegionPower {action} {regionId}", ct);

    /// <summary>Records the move and, like the controller, saves the new spot; <see cref="OnMoveRegion"/> may throw instead.</summary>
    public Func<Guid, int, int, CancellationToken, Task> OnMoveRegion { get; set; } = (_, _, _, _) => Task.CompletedTask;

    public async Task MoveRegionAsync(Guid regionId, int x, int y, CancellationToken ct)
    {
        Record($"MoveRegion {regionId} {x} {y}");
        await OnMoveRegion(regionId, x, y, ct);
        UpdateSettings(l => l with { Regions = l.Regions.Select(r => r.Uuid == regionId ? r with { X = x, Y = y } : r).ToList() });
    }

    /// <summary>Records "ChangeRunsWith &lt;id&gt; &lt;group or own&gt;"; <see cref="OnChangeRunsWith"/> may throw instead.</summary>
    public Func<Guid, string?, CancellationToken, Task> OnChangeRunsWith { get; set; } = (_, _, _) => Task.CompletedTask;

    public async Task ChangeRunsWithAsync(Guid regionId, string? shareWith, CancellationToken ct)
    {
        Record($"ChangeRunsWith {regionId} {shareWith ?? "own"}");
        await OnChangeRunsWith(regionId, shareWith, ct);
    }

    /// <summary>
    /// Runs inside the rename, resize and save-options calls with the recorded call text, before anything is saved (blocking
    /// probes, thrown exceptions).
    /// </summary>
    public Func<string, CancellationToken, Task> OnRegionSettings { get; set; } = (_, _) => Task.CompletedTask;

    /// <summary>What <see cref="SaveProgramOptionsAsync"/> returns: whether the cores and priority were applied at once.</summary>
    public bool CpuAppliedNow { get; set; }

    /// <summary>The programs <see cref="NeedsRestart"/> answers true for.</summary>
    public HashSet<string> PendingRestart { get; } = new();

    /// <summary>Every region options request, in order.</summary>
    public List<(Guid Region, RegionOptions Options)> SavedRegionOptions { get; } = new();

    /// <summary>Every program options request, in order.</summary>
    public List<(string Instance, string? Physics, ProgramOptions Options)> SavedProgramOptions { get; } = new();

    /// <summary>Records "RenameRegion &lt;id&gt; &lt;name&gt;"; like the controller, saves the name when a settings source is set.</summary>
    public async Task RenameRegionAsync(Guid regionId, string name, CancellationToken ct)
    {
        var call = $"RenameRegion {regionId} {name}";
        Record(call);
        await OnRegionSettings(call, ct);
        if (SettingsSource is not null)
            UpdateSettings(l => l with { Regions = l.Regions.Select(r => r.Uuid == regionId ? r with { Name = name } : r).ToList() });
    }

    /// <summary>Records "ResizeRegion &lt;id&gt; &lt;size&gt;"; like the controller, saves the size when a settings source is set.</summary>
    public async Task ResizeRegionAsync(Guid regionId, int size, CancellationToken ct)
    {
        var call = $"ResizeRegion {regionId} {size}";
        Record(call);
        await OnRegionSettings(call, ct);
        if (SettingsSource is not null)
            UpdateSettings(l => l with { Regions = l.Regions.Select(r => r.Uuid == regionId ? r with { Size = size } : r).ToList() });
    }

    /// <summary>Records "SaveRegionOptions &lt;id&gt;"; like the controller, saves the options when a settings source is set.</summary>
    public async Task SaveRegionOptionsAsync(Guid regionId, RegionOptions options, CancellationToken ct)
    {
        var call = $"SaveRegionOptions {regionId}";
        Record(call);
        lock (SavedRegionOptions) SavedRegionOptions.Add((regionId, options));
        await OnRegionSettings(call, ct);
        if (SettingsSource is not null)
            UpdateSettings(l => l with { Regions = l.Regions.Select(r => r.Uuid == regionId ? r with { Options = options } : r).ToList() });
    }

    /// <summary>
    /// Records "SaveProgramOptions &lt;instance&gt;"; like the controller, saves physics and options when a settings source is
    /// set, and returns <see cref="CpuAppliedNow"/>.
    /// </summary>
    public async Task<bool> SaveProgramOptionsAsync(string instance, string? physics, ProgramOptions options, CancellationToken ct)
    {
        var call = $"SaveProgramOptions {instance}";
        Record(call);
        lock (SavedProgramOptions) SavedProgramOptions.Add((instance, physics, options));
        await OnRegionSettings(call, ct);
        if (SettingsSource is not null)
            UpdateSettings(l => l with
            {
                Programs = l.Programs.Select(p => p.Instance == instance ? p with { Physics = physics, Options = options } : p).ToList(),
            });
        return CpuAppliedNow;
    }

    public bool NeedsRestart(string instance) { lock (PendingRestart) return PendingRestart.Contains(instance); }

    /// <summary>Runs inside the delete, restore and erase calls (blocking probes, thrown exceptions).</summary>
    public Func<string, Guid, CancellationToken, Task> OnDeleted { get; set; } = (_, _, _) => Task.CompletedTask;

    /// <summary>Records "DeleteRegion &lt;id&gt;"; like the controller, saves DeletedAt (Parked kept) when a settings source is set.</summary>
    public async Task DeleteRegionAsync(Guid regionId, CancellationToken ct)
    {
        Record($"DeleteRegion {regionId}");
        await OnDeleted("Delete", regionId, ct);
        if (SettingsSource is not null)
            UpdateSettings(l => l with { Regions = l.Regions.Select(r => r.Uuid == regionId ? r with { DeletedAt = DateTimeOffset.UtcNow } : r).ToList() });
    }

    /// <summary>Records "RestoreRegion &lt;id&gt;"; like the controller, clears DeletedAt when a settings source is set.</summary>
    public async Task RestoreRegionAsync(Guid regionId, CancellationToken ct)
    {
        Record($"RestoreRegion {regionId}");
        await OnDeleted("Restore", regionId, ct);
        if (SettingsSource is not null)
            UpdateSettings(l => l with { Regions = l.Regions.Select(r => r.Uuid == regionId ? r with { DeletedAt = null } : r).ToList() });
    }

    /// <summary>Records "EraseRegion &lt;id&gt;"; like the controller, removes the region when a settings source is set.</summary>
    public async Task EraseRegionAsync(Guid regionId, CancellationToken ct)
    {
        Record($"EraseRegion {regionId}");
        await OnDeleted("Erase", regionId, ct);
        if (SettingsSource is not null)
            UpdateSettings(l => l with { Regions = l.Regions.Where(r => r.Uuid != regionId).ToList() });
    }

    /// <summary>What <see cref="DeletedSpaceAsync"/> returns; null stands for a database that isn't running.</summary>
    public IReadOnlyDictionary<Guid, long>? DeletedSpace { get; set; } = new Dictionary<Guid, long>();

    /// <summary>When set, <see cref="DeletedSpaceAsync"/> throws it (a query that fails while the database runs).</summary>
    public Exception? DeletedSpaceFailure { get; set; }

    public Task<IReadOnlyDictionary<Guid, long>?> DeletedSpaceAsync(CancellationToken ct) =>
        DeletedSpaceFailure is { } e ? Task.FromException<IReadOnlyDictionary<Guid, long>?>(e) : Task.FromResult(DeletedSpace);

    /// <summary>Every request <see cref="RunOarJobAsync"/> got, in order.</summary>
    public List<OarJobRequest> OarJobs { get; } = new();

    /// <summary>Runs inside <see cref="RunOarJobAsync"/> (blocking probes, progress, thrown exceptions).</summary>
    public Func<OarJobRequest, IProgress<OarJobProgress>?, CancellationToken, Task> OnOarJob { get; set; } = (_, _, _) => Task.CompletedTask;

    /// <summary>What <see cref="RunOarJobAsync"/> returns: the library name a save wrote, or null.</summary>
    public string? OarJobResult { get; set; }

    public async Task<string?> RunOarJobAsync(OarJobRequest request, CancellationToken ct, IProgress<OarJobProgress>? progress = null)
    {
        Record($"OarJob {request.Kind} {request.RegionId} {request.File}".TrimEnd());
        lock (OarJobs) OarJobs.Add(request);
        await OnOarJob(request, progress, ct);
        return OarJobResult;
    }

    /// <summary>Every request <see cref="RunIarJobAsync"/> got, in order.</summary>
    public List<IarJobRequest> IarJobs { get; } = new();

    /// <summary>
    /// Runs inside <see cref="RunIarJobAsync"/> and gives its item count. The default writes a small archive for a save (archive.xml
    /// first) and counts 1.
    /// </summary>
    public Func<IarJobRequest, IProgress<IarJobProgress>?, CancellationToken, Task<int>> OnIarJob { get; set; } = (r, _, _) =>
    {
        if (r.Kind == IarJobKind.Save) IarBuilderWrite(r.File);
        return Task.FromResult(1);
    };

    /// <summary>A save the default <see cref="OnIarJob"/> writes: one full-rights notecard.</summary>
    public static void IarBuilderWrite(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var b = new IarBuilder();
        b.Notecard("Notes", "hello", "hi");
        b.Save(path);
    }

    public async Task<int> RunIarJobAsync(IarJobRequest request, CancellationToken ct, IProgress<IarJobProgress>? progress = null)
    {
        Record($"IarJob {request.Kind} {request.FirstName} {request.LastName} {request.Folder}".TrimEnd());
        lock (IarJobs) IarJobs.Add(request);
        return await OnIarJob(request, progress, ct);
    }

    /// <summary>The job text <see cref="BusyWith"/> gives for each instance.</summary>
    public Dictionary<string, string> Busy { get; } = new();

    public string? BusyWith(string instance) { lock (Busy) return Busy.GetValueOrDefault(instance); }

    public LauncherSettings UpdateSettings(Func<LauncherSettings, LauncherSettings> change, bool writeConfig = true)
    {
        lock (UpdateWriteConfig)
        {
            Record("UpdateSettings");
            UpdateWriteConfig.Add(writeConfig);
            var next = change(CurrentSettings());
            SettingsSink?.Invoke(next);
            return next;
        }
    }

    public void OnRegionAlert(RegionAlert alert)
    {
        Record("Alert " + alert.Alert + " " + alert.Login);
        if (alert.Alert == "region_ready") _loginsEnabled = alert.Login == "enabled";
    }

    /// <summary>Thrown by <see cref="SetEstateOwnerAsync"/> when set.</summary>
    public Exception? EstateOwnerError { get; set; }

    /// <summary>The account's own spelling of the name <see cref="SetEstateOwnerAsync"/> finds; the typed name when null.</summary>
    public (string First, string Last)? EstateOwnerFound { get; set; }

    /// <summary>Like the controller: saves Setup.OwnerCreated and Setup.Owner through <see cref="UpdateSettings"/>.</summary>
    public Task<RobustAccount> SetEstateOwnerAsync(string first, string last, CancellationToken ct)
    {
        Record("SetEstateOwner " + first + " " + last);
        if (EstateOwnerError is { } e) throw e;
        (first, last) = EstateOwnerFound ?? (first, last);
        var account = new RobustAccount(Guid.NewGuid(), first, last, 0, "");
        UpdateSettings(l => l with { Setup = l.Setup with { OwnerCreated = true, Owner = new OwnerInfo(first, last, account.PrincipalId) } });
        return Task.FromResult(account);
    }

    /// <summary>
    /// Thrown by <see cref="SetUserLevelAsync"/> when set. A <see cref="LevelNotConfirmedException"/> is thrown after
    /// <see cref="OnSetUserLevel"/> has run: the command was sent (Robust may have taken it), only the confirmation is missing.
    /// </summary>
    public Exception? SetUserLevelError { get; set; }

    /// <summary>What <see cref="SetUserLevelAsync"/> does besides recording (the host's fake Robust takes the new level here).</summary>
    public Func<string, string, int, RobustAccount?>? OnSetUserLevel { get; set; }

    public Task<RobustAccount> SetUserLevelAsync(string first, string last, int level, CancellationToken ct)
    {
        Record($"SetUserLevel {first} {last} {level}");
        if (SetUserLevelError is LevelNotConfirmedException sent)
        {
            OnSetUserLevel?.Invoke(first, last, level);
            return Task.FromException<RobustAccount>(sent);
        }
        if (SetUserLevelError is { } e) return Task.FromException<RobustAccount>(e);
        return Task.FromResult(OnSetUserLevel?.Invoke(first, last, level) ?? new RobustAccount(Guid.NewGuid(), first, last, level, ""));
    }

    /// <summary>
    /// What <see cref="CreateResidentAsync"/> does besides recording: (first, last, email, level) → the account (the host's fake
    /// Robust makes it here). By default a new account that is in no fake Robust.
    /// </summary>
    public Func<string, string, string?, int, RobustAccount>? OnCreateResident { get; set; }

    /// <summary>The model the last <see cref="CreateResidentAsync"/> was asked to copy (null for the plain avatar).</summary>
    public string? LastModel { get; private set; }

    public Task<RobustAccount> CreateResidentAsync(string first, string last, string? email, int level, CancellationToken ct, string? model = null)
    {
        LastModel = model;
        Record($"CreateResident {first} {last} {level}");
        try { return Task.FromResult(OnCreateResident?.Invoke(first, last, email, level) ?? new RobustAccount(Guid.NewGuid(), first, last, level, email ?? "")); }
        catch (Exception e) { return Task.FromException<RobustAccount>(e); }
    }

    /// <summary>What <see cref="EstateOfAsync"/> answers for a region (it may throw); the grid's estate, 1, by default.</summary>
    public Func<Guid, int?> OnEstateOf { get; set; } = _ => 1;

    /// <summary>What <see cref="CreateEstateAsync"/> answers for (region, owner, name) (it may throw); estate 100 with the name by default.</summary>
    public Func<Guid, Guid, string, (int Id, string Name)> OnCreateEstate { get; set; } = (_, _, name) => (100, name);

    /// <summary>Runs inside <see cref="LinkEstateAsync"/> with (region, estate); it may throw.</summary>
    public Action<Guid, int> OnLinkEstate { get; set; } = (_, _) => { };

    public Task<int?> EstateOfAsync(Guid regionId, CancellationToken ct)
    {
        Record($"EstateOf {regionId}");
        try { return Task.FromResult(OnEstateOf(regionId)); }
        catch (Exception e) { return Task.FromException<int?>(e); }
    }

    public Task<(int Id, string Name)> CreateEstateAsync(Guid regionId, Guid owner, string name, CancellationToken ct)
    {
        Record($"CreateEstate {regionId} {owner} {name}");
        try { return Task.FromResult(OnCreateEstate(regionId, owner, name)); }
        catch (Exception e) { return Task.FromException<(int, string)>(e); }
    }

    /// <summary>Thrown by <see cref="KickAsync"/> when set (the region isn't ours or isn't running).</summary>
    public Exception? KickError { get; set; }

    public Task KickAsync(Guid regionId, string first, string last, string message, CancellationToken ct)
    {
        Record($"Kick {regionId} {first} {last}");
        return KickError is { } e ? Task.FromException(e) : Task.CompletedTask;
    }

    public Task LinkEstateAsync(Guid regionId, int estateId, CancellationToken ct)
    {
        Record($"LinkEstate {regionId} {estateId}");
        try { OnLinkEstate(regionId, estateId); return Task.CompletedTask; }
        catch (Exception e) { return Task.FromException(e); }
    }

    /// <summary>The programs <see cref="ReloadEstateAsync"/> says didn't confirm (none by default).</summary>
    public Func<int, IReadOnlyList<string>> OnReloadEstate { get; set; } = _ => [];

    public Task<IReadOnlyList<string>> ReloadEstateAsync(int estateId, CancellationToken ct)
    {
        Record($"ReloadEstate {estateId}");
        return Task.FromResult(OnReloadEstate(estateId));
    }

    /// <summary>What <see cref="LinkHypergridAsync"/> answers for (x, y, address) (it may throw); linked by default.</summary>
    public Func<int, int, GridGate.Launcher.Core.Hypergrid.HyperlinkAddress, GridGate.Launcher.Core.Hypergrid.HyperlinkResult> OnLinkHypergrid { get; set; } =
        (_, _, _) => new(true, null);

    public Task<GridGate.Launcher.Core.Hypergrid.HyperlinkResult> LinkHypergridAsync(int x, int y, GridGate.Launcher.Core.Hypergrid.HyperlinkAddress address,
        CancellationToken ct)
    {
        Record($"LinkHypergrid {x} {y} {address.Url} {address.Region}".TrimEnd());
        try { return Task.FromResult(OnLinkHypergrid(x, y, address)); }
        catch (Exception e) { return Task.FromException<GridGate.Launcher.Core.Hypergrid.HyperlinkResult>(e); }
    }

    /// <summary>What <see cref="JoinedRegionCountAsync"/> returns; it throws <see cref="JoinedRegionError"/> instead when set.</summary>
    public int JoinedRegions { get; set; }
    public Exception? JoinedRegionError { get; set; }

    public Task<int> JoinedRegionCountAsync(CancellationToken ct)
    {
        Record("JoinedRegionCount");
        return JoinedRegionError is { } e ? Task.FromException<int>(e) : Task.FromResult(JoinedRegions);
    }
}

/// <summary>A Grid Asset Server's join information without a network: <see cref="Result"/>, or <see cref="Error"/> thrown.</summary>
internal sealed class FakeGridJoin : IGridJoinClient
{
    public JoinedGrid? Result { get; set; }
    public Exception? Error { get; set; }

    /// <summary>Every (host, port) read, in order.</summary>
    public List<(string Host, int Port)> Reads { get; } = new();

    /// <summary>Runs during each read, before it answers (a test changes the settings between a read and its save).</summary>
    public Action? OnRead { get; set; }

    public Task<JoinedGrid> ReadAsync(string host, int port, CancellationToken ct)
    {
        lock (Reads) Reads.Add((host, port));
        OnRead?.Invoke();
        if (Error is { } e) return Task.FromException<JoinedGrid>(e);
        return Result is { } joined ? Task.FromResult(joined)
            : Task.FromException<JoinedGrid>(new GridJoinException($"Nothing answered at {host}:{port}.", noAnswer: true));
    }
}

/// <summary>Another grid's information without a network: <see cref="Result"/>, or <see cref="Error"/> thrown.</summary>
internal sealed class FakeOtherGrid : IOtherGridClient
{
    public OtherGridInfo? Result { get; set; }
    public Exception? Error { get; set; }

    /// <summary>Every address read, in order.</summary>
    public List<Uri> Reads { get; } = new();

    /// <summary>Runs during each read, before it answers (a test changes the settings between a read and its save).</summary>
    public Action? OnRead { get; set; }

    public Task<OtherGridInfo> ReadAsync(Uri address, CancellationToken ct)
    {
        lock (Reads) Reads.Add(address);
        OnRead?.Invoke();
        if (Error is { } e) return Task.FromException<OtherGridInfo>(e);
        return Result is { } info ? Task.FromResult(info)
            : Task.FromException<OtherGridInfo>(new GridJoinException($"Nothing answered at {address}.", noAnswer: true));
    }

    /// <summary>Thrown by <see cref="CheckServicesAsync"/> when set.</summary>
    public Exception? ServicesError { get; set; }

    /// <summary>Every services address checked, in order.</summary>
    public List<Uri> ServicesChecks { get; } = new();

    public Task CheckServicesAsync(Uri services, CancellationToken ct)
    {
        lock (ServicesChecks) ServicesChecks.Add(services);
        return ServicesError is { } e ? Task.FromException(e) : Task.CompletedTask;
    }
}

/// <summary>The public address lookup without a network: answers <see cref="Result"/> (null: no service answered).</summary>
internal sealed class FakePublicAddressFinder : GridGate.Launcher.Core.Config.IPublicAddressFinder
{
    public string? Result { get; set; }
    public int Calls { get; private set; }

    public Task<string?> FindAsync(CancellationToken ct)
    {
        Calls++;
        return Task.FromResult(Result);
    }
}

/// <summary>Robust with a fixed set of avatars: (first, last) → (level, password).</summary>
internal sealed class FakeRobustAccounts : IRobustClient, IRobustPasswords, IRobustEmails, IRobustNames
{
    /// <summary>Simulates the database being down for <see cref="IRobustNames.SetAsync"/>, as <see cref="RobustNames"/> throws.</summary>
    public bool NamesDown { get; set; }

    Task IRobustNames.SetAsync(Guid principal, string first, string last, CancellationToken ct)
    {
        if (NamesDown) throw new RobustNamesUnavailableException("The name could not be written.", new TimeoutException());
        if (_accounts.Values.Any(a => a.Account.PrincipalId != principal
                                      && string.Equals(a.Account.FirstName, first, StringComparison.OrdinalIgnoreCase)
                                      && string.Equals(a.Account.LastName, last, StringComparison.OrdinalIgnoreCase)))
            throw new NameTakenException(first, last);
        var (key, found) = _accounts.FirstOrDefault(a => a.Value.Account.PrincipalId == principal);
        if (found.Account is null) throw new RobustNamesUnavailableException("The account wasn't found.");
        _accounts.Remove(key);
        _accounts[(first, last)] = (found.Account with { FirstName = first, LastName = last }, found.Password);
        return Task.CompletedTask;
    }

    private readonly Dictionary<(string, string), (RobustAccount Account, string Password)> _accounts = new();

    public int Lookups { get; private set; }

    /// <summary>Simulates Robust not running: lookups and sign-in checks fail like a refused connection.</summary>
    public bool Down { get; set; }

    /// <summary>Simulates the database being down: <see cref="SetAsync"/> throws as <see cref="RobustPasswords"/> does.</summary>
    public bool PasswordsDown { get; set; }

    /// <summary>Simulates the database being down for <see cref="IRobustEmails.SetAsync"/>, as <see cref="RobustEmails"/> throws.</summary>
    public bool EmailsDown { get; set; }

    Task IRobustEmails.SetAsync(Guid principal, string email, CancellationToken ct)
    {
        if (EmailsDown) throw new RobustEmailsUnavailableException("The email address could not be written.", new TimeoutException());
        foreach (var (key, a) in _accounts.ToList())
            if (a.Account.PrincipalId == principal) _accounts[key] = (a.Account with { Email = email }, a.Password);
        return Task.CompletedTask;
    }

    public FakeRobustAccounts Add(string first, string last, int level, string password, Guid? id = null, string email = "",
        DateTimeOffset? created = null)
    {
        _accounts[(first, last)] = (new RobustAccount(id ?? Guid.NewGuid(), first, last, level, email, created), password);
        return this;
    }

    /// <summary>Runs inside <see cref="SetAsync"/> before the password is stored (e.g. to let the clock move during a slow write).</summary>
    public Action? OnSetPassword { get; set; }

    public Task SetAsync(Guid principal, string password, CancellationToken ct)
    {
        if (PasswordsDown) throw new RobustPasswordsUnavailableException("The password could not be written.", new TimeoutException());
        OnSetPassword?.Invoke();
        foreach (var (key, a) in _accounts.ToList())
            if (a.Account.PrincipalId == principal) _accounts[key] = (a.Account, password);
        return Task.CompletedTask;
    }

    public Task<bool> IsReadyAsync(CancellationToken ct) => Task.FromResult(true);

    /// <summary>Every account this fake holds.</summary>
    public IReadOnlyList<RobustAccount> All => [.. _accounts.Values.Select(a => a.Account)];

    /// <summary>Gives the account a new level (as Robust's console does); null when there is no such account.</summary>
    public RobustAccount? SetLevel(string first, string last, int level)
    {
        if (!_accounts.TryGetValue((first, last), out var a)) return null;
        var changed = a.Account with { UserLevel = level };
        _accounts[(first, last)] = (changed, a.Password);
        return changed;
    }

    /// <summary>
    /// Simulates Robust answering with something that isn't an account (an error envelope, a proxy page): the strict lookup
    /// throws, the lenient one reads it as no account, as <see cref="RobustClient"/> does.
    /// </summary>
    public bool FailureReply { get; set; }

    public FakeRobustAccounts RemoveById(Guid principal)
    {
        foreach (var key in _accounts.Where(a => a.Value.Account.PrincipalId == principal).Select(a => a.Key).ToList()) _accounts.Remove(key);
        return this;
    }

    public FakeRobustAccounts Remove(string first, string last)
    {
        _accounts.Remove((first, last));
        return this;
    }

    public Task<RobustAccount?> GetAccountAsync(string first, string last, CancellationToken ct)
    {
        Lookups++;
        if (Down) throw new HttpRequestException("Connection refused");
        if (FailureReply) return Task.FromResult<RobustAccount?>(null);
        return Task.FromResult(_accounts.TryGetValue((first, last), out var a) ? a.Account : null);
    }

    public Task<RobustAccount?> FindAccountAsync(string first, string last, CancellationToken ct)
    {
        if (FailureReply)
        {
            Lookups++;
            throw new InvalidDataException("The account service's reply has no result.");
        }
        return GetAccountAsync(first, last, ct);
    }

    /// <summary>Runs at the start of <see cref="FindAccountByIdAsync"/>, before it answers; a test uses it to give up the request mid-call.</summary>
    public Action? OnFindAccountById { get; set; }

    public Task<RobustAccount?> FindAccountByIdAsync(Guid principal, CancellationToken ct)
    {
        Lookups++;
        OnFindAccountById?.Invoke();
        if (Down) throw new HttpRequestException("Connection refused");
        if (FailureReply) throw new InvalidDataException("The account service's reply has no result.");
        return Task.FromResult(_accounts.Values.Select(a => a.Account).FirstOrDefault(a => a.PrincipalId == principal));
    }

    /// <summary>Thrown by <see cref="AuthenticateAsync"/> when set (a stalled grid, or an aborted request).</summary>
    public Exception? AuthenticateError { get; set; }

    /// <summary>Thrown by <see cref="GetMapRegionsAsync(CancellationToken)"/> when set.</summary>
    public Exception? MapError { get; set; }

    public Task<bool> AuthenticateAsync(Guid principal, string plainPassword, CancellationToken ct) =>
        AuthenticateError is { } failure ? throw failure :
        Down ? throw new HttpRequestException("Connection refused") : Task.FromResult(_accounts.Values.Any(a => a.Account.PrincipalId == principal && a.Password == plainPassword));

    /// <summary>The grid's map this fake reports.</summary>
    public List<MapRegion> MapRegions { get; } = [];

    public Task<IReadOnlyList<MapRegion>> GetMapRegionsAsync(CancellationToken ct) =>
        MapError is { } failure ? throw failure : Task.FromResult<IReadOnlyList<MapRegion>>(MapRegions.ToList());

    public Task<IReadOnlyList<MapRegion>> GetMapRegionsAsync(MapArea area, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<MapRegion>>(MapRegions.Where(m => m.X <= area.XMax && m.X + m.Size - 1 >= area.XMin
            && m.Y <= area.YMax && m.Y + m.Size - 1 >= area.YMin).ToList());
}

/// <summary>Deletes from the fake Robust; <see cref="Down"/> is a database that isn't running. <see cref="Deleted"/> records each call.</summary>
internal sealed class FakeAccountRemover(FakeRobustAccounts robust) : IAccountRemover
{
    public bool Down { get; set; }
    public List<Guid> Deleted { get; } = [];

    public Task DeleteAsync(Guid principal, CancellationToken ct)
    {
        if (Down) throw new StaffDirectoryUnavailableException("The database isn't running.");
        Deleted.Add(principal);
        robust.RemoveById(principal);
        return Task.CompletedTask;
    }

    /// <summary>Everyone <see cref="DeleteEverythingAsync"/> deleted, in order.</summary>
    public List<Guid> Everything { get; } = [];

    public Task<IReadOnlyList<string>> DeleteEverythingAsync(Guid principal, CancellationToken ct)
    {
        if (Down) throw new StaffDirectoryUnavailableException("The database isn't running.");
        Everything.Add(principal);
        robust.RemoveById(principal);
        return Task.FromResult<IReadOnlyList<string>>(["UserAccounts"]);
    }
}

/// <summary>Removing estates without a database: records the estates removed; <see cref="Down"/> is a database that isn't running.</summary>
internal sealed class FakeEstateRemover : IEstateRemover
{
    public bool Down { get; set; }
    public List<int> Removed { get; } = [];

    public Task<bool> RemoveIfEmptyAsync(int estateId, CancellationToken ct)
    {
        if (Down) throw new StaffDirectoryUnavailableException("The database isn't running.");
        Removed.Add(estateId);
        return Task.FromResult(true);
    }
}

/// <summary>The staff list without a database: the fake Robust's accounts at or above the level; <see cref="Down"/> is a database that isn't running.</summary>
internal sealed class FakeStaffDirectory(FakeRobustAccounts robust) : IStaffDirectory
{
    public bool Down { get; set; }

    public Task<IReadOnlyList<RobustAccount>> ListAtOrAboveAsync(int level, CancellationToken ct) =>
        Down ? throw new StaffDirectoryUnavailableException("The database isn't running.")
            : Task.FromResult<IReadOnlyList<RobustAccount>>([.. robust.All.Where(a => a.UserLevel >= level).OrderBy(a => a.LastName).ThenBy(a => a.FirstName)]);

    public Task<RobustAccount?> FindByEmailAsync(string normalEmail, CancellationToken ct) =>
        Down ? throw new StaffDirectoryUnavailableException("The database isn't running.")
            : Task.FromResult(robust.All.FirstOrDefault(a => a.Email.Trim().ToLowerInvariant() == normalEmail));

    public Task<IReadOnlyList<RobustAccount>> ListByEmailAsync(string normalEmail, CancellationToken ct) =>
        Down ? throw new StaffDirectoryUnavailableException("The database isn't running.")
            : Task.FromResult<IReadOnlyList<RobustAccount>>([.. robust.All.Where(a => a.Email.Trim().ToLowerInvariant() == normalEmail)]);
}

/// <summary>
/// The People list without a database: the fake Robust's accounts, with last logins and online regions set by the test;
/// <see cref="Down"/> is a database that isn't running.
/// </summary>
internal sealed class FakePeopleDirectory(FakeRobustAccounts robust) : IPeopleDirectory
{
    public bool Down { get; set; }
    public Dictionary<Guid, DateTimeOffset> LastLogin { get; } = [];
    public Dictionary<Guid, Guid> Online { get; } = [];

    public Task<PeoplePage> SearchAsync(string? text, PeopleFilter filter, IReadOnlyCollection<Guid> waiting, int staffLevel, int page, CancellationToken ct)
    {
        if (Down) throw new PeopleDirectoryUnavailableException("The database isn't running.");
        page = Math.Max(1, page);
        var t = (text ?? "").Trim();
        var all = robust.All.Where(a => $"{a.FirstName} {a.LastName}".Contains(t, StringComparison.OrdinalIgnoreCase)).Where(a => filter switch
        {
            PeopleFilter.Staff => a.UserLevel >= staffLevel,
            PeopleFilter.Suspended => a.UserLevel < 0 && !waiting.Contains(a.PrincipalId),
            PeopleFilter.Waiting => waiting.Contains(a.PrincipalId),
            _ => true,
        }).OrderBy(a => a.LastName).ThenBy(a => a.FirstName).ToList();
        var rows = all.Skip((page - 1) * PeopleDirectory.PageSize).Take(PeopleDirectory.PageSize).Select(Row).ToList();
        return Task.FromResult(new PeoplePage(rows, all.Count, page, PeopleDirectory.PageSize));
    }

    private int _getCalls;

    /// <summary>How many times <see cref="GetAsync"/> was asked, up or down.</summary>
    public int GetCalls => Volatile.Read(ref _getCalls);

    public Task<PersonRow?> GetAsync(Guid principal, CancellationToken ct)
    {
        Interlocked.Increment(ref _getCalls);
        return Down ? throw new PeopleDirectoryUnavailableException("The database isn't running.")
            : Task.FromResult(robust.All.FirstOrDefault(a => a.PrincipalId == principal) is { } a ? Row(a) : null);
    }

    private PersonRow Row(RobustAccount a) =>
        new(a, LastLogin.TryGetValue(a.PrincipalId, out var at) ? at : null, null, Online.TryGetValue(a.PrincipalId, out var r) ? r : null);
}

/// <summary>Who's online without a database: returns <see cref="Result"/>.</summary>
internal sealed class FakeOnlineUsers : IOnlineUsers
{
    public OnlineList Result { get; set; } = new([], true);

    public Task<OnlineList> ListAsync(CancellationToken ct) => Task.FromResult(Result);
}

/// <summary>The dashboard's counts, set by a test; counts how often it was asked.</summary>
internal sealed class FakeWorldCounter : GridGate.Launcher.Core.Dashboard.IWorldCounter
{
    public GridGate.Launcher.Core.Dashboard.WorldCounts Result { get; set; } = GridGate.Launcher.Core.Dashboard.WorldCounts.Unknown;
    public int Calls;
    public TimeSpan Delay { get; set; }

    public async Task<GridGate.Launcher.Core.Dashboard.WorldCounts> CountAsync(DateTimeOffset monthStart, DateTimeOffset dayStart, CancellationToken ct)
    {
        Interlocked.Increment(ref Calls);
        if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
        return Result;
    }
}

/// <summary>The front page's resident counts, set by a test; counts how often it was asked and the last "since".</summary>
internal sealed class FakeResidentCounter : GridGate.Launcher.Core.Dashboard.IResidentCounter
{
    public GridGate.Launcher.Core.Dashboard.ResidentCounts Counts { get; set; } = GridGate.Launcher.Core.Dashboard.ResidentCounts.Unknown;
    public int Calls;
    public DateTimeOffset? LastSince { get; private set; }

    public Task<GridGate.Launcher.Core.Dashboard.ResidentCounts> CountAsync(DateTimeOffset activeSince, CancellationToken ct)
    {
        Interlocked.Increment(ref Calls);
        LastSince = activeSince;
        return Task.FromResult(Counts);
    }
}

/// <summary>The dashboard's service checks, set by a test (no network).</summary>
internal sealed class FakeServiceChecks : GridGate.Launcher.Dashboard.IServiceChecks
{
    public IReadOnlyList<GridGate.Launcher.Dashboard.ServiceCheck> Result { get; set; } = [];

    public Task<IReadOnlyList<GridGate.Launcher.Dashboard.ServiceCheck>> CheckAsync(bool profilesRead, CancellationToken ct) => Task.FromResult(Result);
}

internal sealed class FakeGridRegions : IGridRegions
{
    public GridRegionList Result { get; set; } = new([], true);

    public Task<GridRegionList> ListAsync(CancellationToken ct) => Task.FromResult(Result);
}

/// <summary>People's inventories without a database; <see cref="Down"/> is a database that isn't running.</summary>
internal sealed class FakeInventoryStore(FakeRobustAccounts robust) : IInventoryStore
{
    private readonly Lock _gate = new();
    private readonly List<InventoryFolder> _folders = [];
    private readonly Dictionary<Guid, Guid> _folderOwner = [];
    private readonly Dictionary<Guid, int> _versions = [];
    private readonly List<InventoryItemRow> _items = [];

    public bool Down { get; set; }

    /// <summary>Only <see cref="RemoveAsync"/> fails, as a database that stopped answering half-way.</summary>
    public bool FailRemove { get; set; }

    /// <summary>The removal commits, then the answer is lost (a timeout after the commit).</summary>
    public bool FailAfterRemove { get; set; }

    /// <summary>The put-back commits, then the database stops answering.</summary>
    public bool FailFoldersAfterPutBack { get; set; }

    /// <summary>Runs while <see cref="CopiesAsync"/> is waiting for the database, as another staff member's step would.</summary>
    public Func<Task>? DuringCopies { get; set; }

    /// <summary>Hashes <see cref="AssetHashAsync"/> knows, by asset id.</summary>
    public Dictionary<string, string> Hashes { get; } = [];

    public int VersionOf(Guid folder) { lock (_gate) return _versions.GetValueOrDefault(folder); }

    public IReadOnlyList<InventoryItemRow> Items { get { lock (_gate) return [.. _items]; } }

    public void AddFolder(Guid owner, InventoryFolder folder) { lock (_gate) { _folders.Add(folder); _folderOwner[folder.Id] = owner; _versions[folder.Id] = 1; } }

    /// <summary>Gives <paramref name="owner"/> the usual three folders and returns their root.</summary>
    public Guid AddDefaultFolders(Guid owner)
    {
        var root = Guid.NewGuid();
        AddFolder(owner, new InventoryFolder(root, null, "My Inventory", 8));
        AddFolder(owner, new InventoryFolder(Guid.NewGuid(), root, "Trash", 14));
        AddFolder(owner, new InventoryFolder(Guid.NewGuid(), root, "Lost And Found", 16));
        return root;
    }

    public InventoryItemRow Add(Guid owner, Guid folder, string name, string? assetId = null, int assetType = 0, string? creator = null)
    {
        var row = new InventoryItemRow(assetId ?? Guid.NewGuid().ToString(), assetType, name, "", 0, 0, assetType, creator ?? owner.ToString(),
            0, 0, 0, 0, 1762214400, Guid.Empty.ToString(), 0, 0, Guid.NewGuid(), owner, folder, 0);
        lock (_gate) _items.Add(row);
        return row;
    }

    private void Check() { if (Down) throw new StaffDirectoryUnavailableException("The database isn't running."); }

    private InventoryItemView View(InventoryItemRow r)
    {
        var folders = _folders.Where(f => _folderOwner[f.Id] == r.Owner).ToDictionary(f => f.Id);
        var creator = Guid.TryParse(r.CreatorId, out var c) && robust.All.FirstOrDefault(a => a.PrincipalId == c) is { } a ? $"{a.FirstName} {a.LastName}" : null;
        return new InventoryItemView(r, InventoryStore.CreatorName(r.CreatorId, creator), InventoryStore.PathOf(folders, r.Folder));
    }

    public Task<IReadOnlyList<InventoryFolder>> FoldersAsync(Guid owner, CancellationToken ct)
    {
        Check();
        lock (_gate) return Task.FromResult<IReadOnlyList<InventoryFolder>>([.. _folders.Where(f => _folderOwner[f.Id] == owner)]);
    }

    public Task<IReadOnlyList<InventoryItemView>> ItemsInAsync(Guid owner, Guid folder, int skip, int take, CancellationToken ct)
    {
        Check();
        lock (_gate)
            return Task.FromResult<IReadOnlyList<InventoryItemView>>([.. _items.Where(i => i.Owner == owner && i.Folder == folder)
                .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).Skip(skip).Take(take).Select(View)]);
    }

    public Task<IReadOnlyList<InventoryItemView>> SearchAsync(Guid owner, string text, int skip, int take, CancellationToken ct)
    {
        Check();
        lock (_gate)
            return Task.FromResult<IReadOnlyList<InventoryItemView>>([.. _items.Where(i => i.Owner == owner && (i.Name ?? "").Contains(text.Trim(), StringComparison.OrdinalIgnoreCase))
                .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).Skip(skip).Take(take).Select(View)]);
    }

    public Task<IReadOnlyList<InventoryItemView>> ItemsAsync(Guid owner, IReadOnlyCollection<Guid> items, CancellationToken ct)
    {
        Check();
        lock (_gate) return Task.FromResult<IReadOnlyList<InventoryItemView>>([.. _items.Where(i => i.Owner == owner && items.Contains(i.ItemId)).Select(View)]);
    }

    public async Task<IReadOnlyList<InventoryHolding>> CopiesAsync(string assetId, int max, CancellationToken ct)
    {
        Check();
        if (DuringCopies is { } during) await during();
        lock (_gate)
            return [.. _items.Where(i => i.AssetId == assetId && i.AssetType is not (24 or 25)).Take(max)
                .Select(i => new InventoryHolding(i.Owner, robust.All.FirstOrDefault(a => a.PrincipalId == i.Owner) is { } a ? $"{a.FirstName} {a.LastName}" : "unknown", View(i)))];
    }

    public Task RemoveAsync(Guid owner, IReadOnlyCollection<Guid> items, CancellationToken ct)
    {
        Check();
        if (FailRemove) throw new StaffDirectoryUnavailableException("The database stopped answering.");
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            foreach (var row in _items.Where(i => i.Owner == owner && items.Contains(i.ItemId)).ToList())
            {
                _items.Remove(row);
                _versions[row.Folder] = _versions.GetValueOrDefault(row.Folder) + 1;
            }
        }
        if (FailAfterRemove) throw new StaffDirectoryUnavailableException("The answer was lost after the commit.");
        return Task.CompletedTask;
    }

    public Task<Guid> PutBackAsync(InventoryItemRow row, CancellationToken ct)
    {
        Check();
        lock (_gate)
        {
            var mine = _folders.Where(f => _folderOwner[f.Id] == row.Owner).ToList();
            var into = mine.FirstOrDefault(f => f.Id == row.Folder) ?? mine.FirstOrDefault(f => f.Type == 16) ?? mine.FirstOrDefault(f => f.Type == 8)
                       ?? throw new NoInventoryException();
            _items.Add(row with { Folder = into.Id });
            _versions[into.Id] = _versions.GetValueOrDefault(into.Id) + 1;
            if (FailFoldersAfterPutBack) Down = true;
            return Task.FromResult(into.Id);
        }
    }

    public Task<string?> AssetHashAsync(string assetId, CancellationToken ct)
    {
        Check();
        return Task.FromResult(Hashes.GetValueOrDefault(assetId));
    }

    public Task<Guid> CreateFolderAsync(Guid owner, string name, CancellationToken ct)
    {
        Check();
        lock (_gate)
        {
            var root = _folders.FirstOrDefault(f => _folderOwner[f.Id] == owner && f.Type == 8) ?? throw new NoInventoryException();
            var id = Guid.NewGuid();
            _folders.Add(new InventoryFolder(id, root.Id, name, -1));
            _folderOwner[id] = owner;
            _versions[id] = 1;
            _versions[root.Id] = _versions.GetValueOrDefault(root.Id) + 1;
            return Task.FromResult(id);
        }
    }
}
