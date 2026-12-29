using OpenXLR.Core;
using OpenXLR.Core.Devices;
using OpenXLR.Core.Mixing;

namespace OpenXLR.Daemon;

/// <summary>
/// Owns the submix graph for the daemon's lifetime: builds it on startup, routes
/// the monitor mix to a physical output, applies client commands, and tears the
/// graph down on shutdown so no nodes are left behind.
///
/// Building is opt-in via configuration so the daemon can run device-only (the
/// graph adds sinks to the user's audio setup, which shouldn't happen by
/// surprise). Set OPENXLR_BUILD_MIXER=1, or pass --mixer.
/// </summary>
public sealed partial class MixerService : IHostedService, IDisposable
{
    private readonly ILogger<MixerService> _log;
    private readonly IConfiguration _config;
    private readonly DeviceManager _devices;
    private readonly StartupDefaults? _startupDefaults;
    private readonly Mixer _mixer;
    private readonly PipeWireAdapter _pipeWire;
    private readonly DeviceEqPort _eqPort;
    private int _duckingPortHooked;
    private IDisposable? _graphWatch;
    private readonly ServiceProgress _progress = new();
    private volatile bool _checkingProgress;
    internal bool IsResponsive(TimeSpan limit) => !_checkingProgress || _progress.IsRecent(limit);
    private Timer? _streamSweep;
    private readonly ITimer _browserTitles;
    private Timer? _meterPush;
    // The default-device defense after a build: stored and cancellable, so a
    // stop never leaves a pass behind that would override a default the
    // user chose after the daemon was gone.
    private readonly CancellationTokenSource _stopping = new();
    private Task _defaultDefense = Task.CompletedTask;
    // Cancelled once the stop has run for StopBudget: the adapter then kills
    // a helper still running and starts no other, so a stalled audio server
    // ends the stop early instead of each pactl call waiting out its own
    // deadline (a graph has dozens of modules, five seconds each).
    private readonly CancellationTokenSource _stopDeadline = new();
    private long _stopStarted;   // monotonic ms when the host began to stop; 0 before

    /// <summary>
    /// How long the stop may spend on the audio server, counted from the
    /// moment the host begins to stop. The unit allows 45 s
    /// (TimeoutStopSec) for the whole daemon; the device manager's card
    /// profile restore (two helpers, five seconds each), a Wine session
    /// ending (up to seven) and the process exit come after or beside this.
    /// What is left loaded is removed by the next start. Tests shorten it.
    /// </summary>
    internal TimeSpan StopBudget { get; init; } = TimeSpan.FromSeconds(15);
    // System.Threading.Timer fires a new callback every period regardless of
    // whether the previous one finished. If one tick runs long (a slow
    // PipeWire round-trip, e.g. spawning a filter-chain module), overlapping
    // ticks pile up, and since Mixer's internal lock gives no fairness
    // guarantee, a steady stream of these freshly-arriving threads can starve
    // out an unrelated waiter (e.g. a client's Snapshot() call, or
    // EnsureInputFeeds() itself) indefinitely. Skip a tick outright rather
    // than let it stack up.
    private int _sweepRunning;
    private string? _lastSweepError;
    // The last failure of each sweep phase that has not run cleanly since,
    // touched by the sweep alone (see Phase).
    private readonly Dictionary<string, string> _phaseErrors = new(StringComparer.Ordinal);
    // Brings a unit's stalled capture back by a relink or a USB reset (the Wave:3 MK.2).
    private readonly CaptureRescue _rescue;

    private int _graphMissing;

    // A failed startup build is retried in the background until the audio
    // server answers (see RetryBuildAsync). Meanwhile a recalled profile's
    // mixer half waits in _pendingScene and the state carries a warning.
    private Task _buildRetry = Task.CompletedTask;
    internal Task BuildRetry => _buildRetry;
    private readonly object _sceneGate = new();
    private bool _waitingForAudio;
    private string _waitingWarning = WaitingWarning;
    private OpenXLR.Core.MixerScene? _pendingScene;
    // The monitor output the start was given; a rebuild passes it on again.
    private string? _monitorOutput;

    /// <summary>
    /// The debounced writer for the mixer settings. It stops writing as soon
    /// as the graph is on its way out, so nothing can export a torn-down
    /// mixer over the user's file.
    /// </summary>
    private readonly SettingsSaver _saves;
    public NativeEditorPolicy EditorPolicy { get; }

    /// <summary>The daemon's event timeline, which the mixer writes to.</summary>
    internal EventTimeline Timeline { get; }

    /// <summary>
    /// The folder each new service reads the starter sounds from: the one
    /// installed beside the daemon. The test process points it at a folder
    /// that does not exist, so a service a test starts adds no clips of its
    /// own; a test of the starter sounds sets <see cref="StarterSoundsDirectory"/>.
    /// </summary>
    internal static string DefaultStarterSoundsDirectory { get; set; } = StarterSounds.Directory;

    /// <summary>The folder this service adds and restores the starter sounds from.</summary>
    internal string StarterSoundsDirectory { get; set; } = DefaultStarterSoundsDirectory;

    public MixerService(ILogger<MixerService> log, IConfiguration config, DeviceManager devices,
        IHostApplicationLifetime? lifetime = null, NativeEditorPolicy? editorPolicy = null,
        StartupDefaults? startupDefaults = null, WaveInterfaces? waveInterfaces = null, TimeProvider? time = null)
    {
        _log = log;
        _config = config;
        bool launchDefault = config.GetValue("mixer", false) ||
                             Environment.GetEnvironmentVariable("OPENXLR_BUILD_MIXER") == "1";
        _launchDefault = launchDefault;
        SubmixerEnabled = DaemonSettings.SubmixerEnabled(launchDefault);
        _devices = devices;
        _startupDefaults = startupDefaults;
        // The budget runs from the start of the host's stop, not from this
        // service's turn: the services stopped before it spend the same 45 s.
        lifetime?.ApplicationStopping.Register(() => Interlocked.CompareExchange(ref _stopStarted, Environment.TickCount64, 0));
        EditorPolicy = editorPolicy ?? new NativeEditorPolicy();
        // The mixer's journal notes and its own timeline entries both go on
        // the device manager's timeline, the one the hub reads.
        EventTimeline timeline = Timeline = devices.Timeline;
        _pipeWire = new PipeWireAdapter(_progress.Mark, note =>
        {
            _log.LogInformation("{msg}", note);
            timeline.Record(TimelineKind.Mixer, note);
        }) { Events = timeline.Record };
        _mixer = new(_pipeWire)
        {
            InputNote = note =>
            {
                _log.LogWarning("hardware input: {note}", note);
                timeline.Record(TimelineKind.Capture, "hardware input: " + note);
            },
        };
        _devices.HardwareMixingEntry = () => _mixer.HardwareEntryNow is { Leaving: false } entry ? entry : null;
        _rescue = new CaptureRescue(new TimelineLog(_log, timeline, TimelineKind.Capture), _mixer,
            () => _devices.ActiveInfo, () => _devices.ActiveCapabilities, _devices.ResetUnitUsb);
        _eqPort = new DeviceEqPort(devices, waveInterfaces);
        // A unit confirming or refusing an EQ is followed at once, off the
        // device lock: a hand-over from the unit waits for its confirmation.
        _eqPort.StatusChanged += () => ThreadPool.QueueUserWorkItem(_ =>
        {
            try { if (_mixer.Built && _mixer.SyncDeviceEq()) Changed?.Invoke(); }
            catch (Exception ex) { _log.LogDebug("EQ hand-over: {msg}", ex.Message); }
        });
        DuckingPort = new DeviceDuckingPort(devices);
        _offlineDucking = new(LoadOfflineDucking);
        // Before a build has applied the saved settings, and once a failed
        // attempt is being torn down, the mixer holds defaults or nothing;
        // writing that would replace the user's file, so nothing is written.
        _saves = new SettingsSaver(
            () => _mixer.Built && !_unsettled ? _mixer.ExportSettings().Save() : null,
            error =>
            {
                if (error is null) _log.LogInformation("mixer settings saved again");
                else _log.LogWarning("mixer settings not saved: {err}; retrying", error);
            },
            () => Changed?.Invoke());
        _browserTitles = (time ?? TimeProvider.System).CreateTimer(_ => PublishBrowserTabTitles(), null,
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// pipewire-pulse restarted underneath the daemon: every module it hosted
    /// is gone and the module ids are being reused by other clients. Nothing
    /// can be unloaded or healed piecemeal, so the graph is forgotten and
    /// built again in place from the saved settings, retried like a startup
    /// build until the server takes modules again (see
    /// <see cref="RebuildAsync"/>). A single mix, post sink or virtual
    /// microphone that went (unloaded from outside, or dropped by a server out
    /// of open files) is handled the same way: every channel's sends need
    /// every mix, and the build first unloads what is left of this graph by
    /// name. Two consecutive sightings, so a momentary pactl hiccup does not
    /// trigger it.
    /// </summary>
    private bool GraphLost()
    {
        if (_mixer.MissingGraphNodes() is not { Count: > 0 } missing) { _graphMissing = 0; return false; }
        if (++_graphMissing < 2) return false;
        _graphMissing = 0;
        string what = missing.Count == 1 ? $"{missing[0]} is gone" : $"{missing.Count} of its nodes are gone";
        _log.LogWarning("the submixer graph is not whole: {what} (pipewire-pulse restarted?); building it again", what);
        Timeline.Record(TimelineKind.Mixer, $"the mixer's graph is not whole ({what}; pipewire-pulse restarted?); it is built again");
        // Commands are refused from here, as during any build, and a profile
        // recalled meanwhile waits for the graph.
        _building = true;
        lock (_sceneGate) { _waitingForAudio = true; _waitingWarning = RebuildWarning; }
        // ForgetGraph empties the mixer, so this is the last chance to write
        // a pending change. Nothing is written after it until the rebuild has
        // applied the saved settings again.
        _saves.Flush();
        _unsettled = true;
        _saves.Discard();
        // As at a stop, nothing is written to a unit meanwhile: it keeps the
        // ducking it holds, and the rebuild attaches the port afresh.
        _mixer.SetDeviceDuckingPort(null);
        _mixer.ForgetGraph();
        // What this run wrote to the Wave XLR Pro's jacks and selectors went
        // with the graph; the rebuild starts from the unit, as a start does.
        lock (_selectorGate)
        {
            _hardwareMisses = 0;
            _jackWritten.Clear();
            _savedEntry = null;
            _prevAuxDesired = false;
        }
        // The sweeps rest until the rebuild starts them again. They are only
        // paused here: disposing one is what joins this callback, and the
        // rebuild or a stop does that.
        _streamSweep?.Change(Timeout.Infinite, Timeout.Infinite);
        _meterPush?.Change(Timeout.Infinite, Timeout.Infinite);
        _checkingProgress = false;
        Changed?.Invoke();
        _buildRetry = Task.Run(RebuildAsync);
        return true;
    }

    /// <summary>
    /// The graph built again after <see cref="GraphLost"/>: the paused sweeps
    /// are disposed, which waits out the one that saw the loss, then the
    /// build is retried with the startup backoff until the server answers.
    /// The defaults to defend are read again before each attempt, as a fresh
    /// start would read them.
    /// </summary>
    private async Task RebuildAsync()
    {
        if (Interlocked.Exchange(ref _streamSweep, null) is { } sweep) await sweep.DisposeAsync();
        if (Interlocked.Exchange(ref _meterPush, null) is { } meters) await meters.DisposeAsync();
        await RetryBuildAsync(_monitorOutput, StartupDefaults.Capture, "the mixer's graph was lost", rebuild: true);
    }

    /// <summary>
    /// Keep the Wave XLR Pro's physical-output selectors in step with the
    /// monitor choice: picking one of its pseudo-outputs ("...#hp1" etc.)
    /// enables exactly that output; any other monitor target disables all four
    /// (the Wave Link model: the monitor destination owns the selectors).
    /// Re-asserted on every sweep, since the device only honours them while
    /// connected.
    /// </summary>
    private bool _prevAuxDesired;

    // Commands and the one-second sweep both sync the selectors. Without one
    // gate a sweep that read the mixer before a command could write its stale
    // jack choice after the command's own write.
    private readonly Lock _selectorGate = new();

    private void SyncOutputSelectors()
    {
        lock (_selectorGate) SyncOutputSelectorsLocked();
    }

    /// <summary>
    /// The plan for hardware mixing from the mixer's model and the driven
    /// unit as they stand; <paramref name="mixing"/> overrides the saved
    /// choice for a dry run.
    /// </summary>
    private HardwareMixingPlan PlanHardwareMixing(string? mixing = null)
        => _mixer.PlanHardwareMixing(_devices.HardwareMixingUnit, failed: _hardwareMisses >= HardwareMissLimit, mixing,
            _devices.ProSection0LevelDb ?? HardwareMixingPlanner.Section0LevelDb);

    // Sweeps in a row whose write the unit did not keep while the mode ran;
    // at the limit the mode stops for this run (reason failed) until
    // setMixing is sent again.
    private int _hardwareMisses;
    private const int HardwareMissLimit = 5;

    /// <summary>
    /// <c>setMixing</c> with <c>check</c>: what switching to
    /// <paramref name="mixing"/> would do, without switching.
    /// </summary>
    public HardwareMixingPlan DryRunMixing(string mixing)
    {
        lock (_selectorGate) return PlanHardwareMixing(mixing);
    }

    // The jacks' levels as last written in hardware mixing, with the one
    // before: a poll showing anything else is the owner's own change on the
    // unit (the knob, or the headphone volume from a client).
    private readonly Dictionary<string, (byte Now, byte Before)> _jackWritten = new(StringComparer.Ordinal);
    private HardwareEntry? _savedEntry;

    /// <summary>
    /// Hardware mixing's part of a sweep, with the block 0x0001 plan it owns.
    /// True when the mode took the sweep: entering, running, or holding while
    /// something in its way clears. False when the software path runs, which
    /// also puts the unit back after the mode left the graph.
    /// </summary>
    private bool HardwareMixingSweepLocked(HardwareMixingPlan plan)
    {
        HardwareEntry? entry = _mixer.HardwareEntry;
        if (entry is { Leaving: false })
        {
            if (!plan.Wanted || plan.Reason == "failed") return !LeaveHardwareMixingLocked(plan);
            // Anything else in the way (a capture layout read short for a
            // moment, the mixer rebuilding) holds the mode as it is.
            if (plan.Active) DriveHardwareMixingLocked(plan);
            return true;
        }
        if (entry is not null || !plan.Active) return false;
        return EnterHardwareMixingLocked(plan);
    }

    /// <summary>
    /// Begin the mode: keep what the unit holds (sections 0 and 36, byte 98,
    /// each jack's level less its entry offset, the output volume) and save
    /// it before anything is written, then drive it. False when the unit's
    /// block has not been read yet.
    /// </summary>
    private bool EnterHardwareMixingLocked(HardwareMixingPlan plan)
    {
        if (_devices.ProMixBlock is not { Length: 2 * ProMixSections.Length } hex || _devices.LastState is not { } state) return false;
        byte[] block = Convert.FromHexString(hex);
        double idle = Math.Max(-HardwareMixingPlanner.Section0LevelDb, -ProMixSections.Section0LevelDb(block[ProMixSections.Section0LevelOffset]));
        var levels = new Dictionary<string, double> { ["hp1"] = state.HpVolumeDb, ["hp2"] = state.Hp2VolumeDb, ["lineout"] = state.LineOutLevelDb };
        var entry = new HardwareEntry
        {
            Section0 = ProMixPlan.RestoreOf(block, 0),
            Section36 = ProMixPlan.RestoreOf(block, ProMixPlan.AuxSection),
            Section0Level = block[ProMixSections.Section0LevelOffset],
            Jacks = levels.ToDictionary(p => p.Key, p => p.Value - plan.EntryOffsetsDb.GetValueOrDefault(p.Key, idle)),
            Offsets = levels.ToDictionary(p => p.Key, p => plan.EntryOffsetsDb.GetValueOrDefault(p.Key, idle)),
            OutputVolume = _mixer.OutputVolume,
        };
        _mixer.BeginHardwareMixing(entry);
        SaveEntryNow();
        _log.LogInformation("hardware mixing: entering; jack levels {hp1} / {hp2} / {lineout} dB lowered to {base1} / {base2} / {base3} dB",
            levels["hp1"], levels["hp2"], levels["lineout"], entry.Jacks["hp1"], entry.Jacks["hp2"], entry.Jacks["lineout"]);
        Timeline.Record(TimelineKind.Mixer, "hardware mixing: entering");
        DriveHardwareMixingLocked(plan);
        return true;
    }

    /// <summary>
    /// The running mode: the jacks' levels from their bases and the output
    /// volume, a change the owner made on the unit taken into its base; the
    /// unit's sections from the plan. Until the graph has entered this run,
    /// the sections go first with every membership clear, then the graph, so
    /// a channel never plays on its pair beside the Monitor mix.
    /// </summary>
    private void DriveHardwareMixingLocked(HardwareMixingPlan plan)
    {
        if (_mixer.HardwareEntry is not { Leaving: false } entry || _devices.LastState is not { } state) return;
        // A microphone is the unit's own input in its mixes: no direct path.
        _mixer.SetHardwareMicMonitor(false);
        _mixer.SetHardwareMicMonitor(false, input: 2);
        entry = AdoptJackChanges(entry, state);
        double? volume = entry.OutputVolume;
        double Level(string jack) => HardwareMixingPlanner.JackLevelDb(entry.Jacks.GetValueOrDefault(jack, ProJackLevels.DbOf(240)), volume);
        var levels = new ProJackLevels(Level("hp1"), Level("hp2"), Level("lineout"));

        // Sections 18 and 54 are kept before the mode first writes them, as
        // a second jack feed keeps them; one the mode does not use goes back.
        int[] feedSections = [.. plan.Sections.Values.Where(s => ProJackFeeds.SlotOfSection(s) is 1 or 2)];
        IReadOnlyDictionary<int, string> restore = KeepFeedSections(feedSections);
        if (!feedSections.All(_mixer.HardwareRestore.ContainsKey)) return;
        Dictionary<int, byte[]> sections = plan.Content.ToDictionary(c => c.Section, c => Convert.FromHexString(c.Hex));
        bool AudibleJack(string suffix) => _mixer.MonitorOutputs.Any(output =>
            output.EndsWith("#" + suffix, StringComparison.Ordinal) && _mixer.IsMonitorOutputAudible(output));
        int SectionOf(string jack) => plan.Jacks.GetValueOrDefault(jack, 0);
        var full = new ProMixPlan
        {
            Hp1 = AudibleJack("hp1"), Hp2 = AudibleJack("hp2"), UsbAux = _mixer.AuxPortEnabled, LineOut = AudibleJack("lineout"),
            JackSections = new ProJackSections(SectionOf("hp1"), SectionOf("hp2"), SectionOf("lineout")),
            UnitSections = sections,
            Section0Level = ProMixSections.Section0LevelByte(0),
            SectionMasters = SectionMastersOf(plan),
            UnitMaximizers = plan.Content.ToDictionary(c => c.Section, c => c.Maximizer),
            JackLevels = levels,
            Restore = restore,
        };
        if (!_mixer.HardwareGraphEntered)
        {
            var quiet = sections.ToDictionary(p => p.Key, p =>
            {
                byte[] bytes = (byte[])p.Value.Clone();
                bytes[ProMixSections.MaskOffset] = bytes[ProMixSections.MaskOffset + 1] = 0;
                return bytes;
            });
            _devices.EnsureMix(full with { Hp1 = null, Hp2 = null, LineOut = null, JackSections = null, UnitSections = quiet }, out bool held);
            if (!held) return;
            if (_mixer.EnterHardwareGraph(plan.Pairs, plan.Sections, plan.ReturnPairs, plan.CuePair)) ScheduleSave();
            _log.LogInformation("hardware mixing: running; pairs {pairs}", string.Join(", ", plan.Pairs.Select(p => $"{p.Key} {p.Value}")));
            Timeline.Record(TimelineKind.Mixer, "hardware mixing: running");
        }
        else if (_mixer.DriveHardwareMixing(plan.Pairs, plan.Sections, plan.ReturnPairs, plan.CuePair)) ScheduleSave();
        _devices.EnsureMix(full, out bool kept);
        if (kept) _hardwareMisses = 0;
        else if (++_hardwareMisses == HardwareMissLimit)
        {
            _log.LogWarning("hardware mixing: the Wave XLR Pro did not keep {count} writes in a row; leaving the mode for this run", HardwareMissLimit);
            Timeline.Record(TimelineKind.Mixer, $"hardware mixing: the Wave XLR Pro did not keep {HardwareMissLimit} writes in a row");
        }
        foreach ((string jack, double db) in new[] { ("hp1", levels.Hp1Db!.Value), ("hp2", levels.Hp2Db!.Value), ("lineout", levels.LineOutDb!.Value) })
        {
            byte now = ProJackLevels.ByteOf(db);
            _jackWritten[jack] = _jackWritten.TryGetValue(jack, out var was) ? was.Now == now ? was : (now, was.Now) : (now, now);
        }
        // A changed entry is saved once. Comparing against an entry that only
        // SaveEntryNow updates scheduled a save on every one-second sweep after
        // the output volume moved in the mode, which kept the debounce from
        // ever writing.
        if (_mixer.HardwareEntry is var current && current != _savedEntry)
        {
            _savedEntry = current;
            ScheduleSave();
        }
    }

    /// <summary>
    /// A jack level the poll shows that is neither the one last written nor
    /// the one before is the owner's: it becomes the jack's base, less the
    /// output volume's part.
    /// </summary>
    private HardwareEntry AdoptJackChanges(HardwareEntry entry, DeviceState state)
    {
        var jacks = new Dictionary<string, double>(entry.Jacks);
        bool moved = false;
        foreach ((string jack, double held) in new[] { ("hp1", state.HpVolumeDb), ("hp2", state.Hp2VolumeDb), ("lineout", state.LineOutLevelDb) })
        {
            byte read = ProJackLevels.ByteOf(held);
            if (!_jackWritten.TryGetValue(jack, out var written) || read == written.Now || read == written.Before) continue;
            jacks[jack] = held - Mixer.JackOutputVolumeDb(entry.OutputVolume);
            _jackWritten[jack] = (read, read);
            moved = true;
            _log.LogInformation("hardware mixing: {jack} moved on the unit to {db} dB, kept", jack, held);
        }
        if (!moved) return entry;
        entry = entry with { Jacks = jacks };
        _mixer.KeepHardwareEntry(entry);
        return entry;
    }

    /// <summary>
    /// Leave the mode: every membership of the sections the jacks play
    /// cleared first, then the graph back to software mixing. The software
    /// path then puts sections 0 and 36, byte 98 and the jacks' levels back.
    /// False when the unit did not take the first step, to try again.
    /// </summary>
    private bool LeaveHardwareMixingLocked(HardwareMixingPlan plan)
    {
        if (_devices.ProMixBlock is not { Length: 2 * ProMixSections.Length } hex) return false;
        byte[] block = Convert.FromHexString(hex);
        var quiet = new Dictionary<int, byte[]>();
        // The jacks' sections, and section 36 while the USB Aux port plays the
        // Aux mix the unit built there: silent before the graph routes the
        // computer's mixes to the jacks and pair 5 again.
        foreach (int offset in new[] { ProMixSections.SelectorHp1, ProMixSections.SelectorHp2, ProMixSections.SelectorLineOut, ProMixSections.SelectorUsbAux })
            if (ProMixSections.SectionOf(block[offset]) is int section
                && (ProJackFeeds.SlotOfSection(section) >= 0 || section == HardwareMixingPlanner.AuxSection && offset == ProMixSections.SelectorUsbAux))
            {
                byte[] bytes = block.AsSpan(section, ProMixPlan.UnitSectionLength).ToArray();
                bytes[ProMixSections.MaskOffset] = bytes[ProMixSections.MaskOffset + 1] = 0;
                quiet[section] = bytes;
            }
        _devices.EnsureMix(new ProMixPlan { UnitSections = quiet }, out bool held);
        if (!held) return false;
        _mixer.LeaveHardwareMixing();
        _jackWritten.Clear();
        SaveEntryNow();
        _log.LogInformation("hardware mixing: leaving ({why})", plan.Wanted ? plan.Reason : "switched off");
        Timeline.Record(TimelineKind.Mixer, $"hardware mixing: leaving ({(plan.Wanted ? plan.Reason : "switched off")})");
        return true;
    }

    /// <summary>
    /// What hardware mixing turns off while it runs, as the command's error:
    /// a Sound Check session and Hear myself, an audition, an insert chain or
    /// an EQ change on a mix the unit builds, and a channel or binding that
    /// would need a USB pair past the budget. Null otherwise.
    /// </summary>
    private string? RefusedInHardwareMixing(Command cmd)
    {
        if (_mixer.HardwareEntry is not { Leaving: false } || _mixer.HardwarePlan is not { } plan) return null;
        string? Disabled(string key) => plan.Disabled.TryGetValue(key, out string? sentence) ? $"{cmd.Cmd}: {sentence}" : null;
        // A session on a channel that has no pair for its take, or on any while none has.
        string? SoundCheck() => Disabled($"soundCheck:{cmd.Channel}") ?? Disabled("soundCheck");
        // Over the budget the mode would stop. A channel the budget still
        // takes but no pair is left for runs out of the unit's mixes, with
        // its note: return pairs stay with their inputs.
        int needing = plan.Pairs.Count + plan.Unpaired.Count;
        string? Budget() => needing < HardwareMixingPlanner.ChannelPairs.Count ? null
            : $"{cmd.Cmd}: {HardwareMixingPlanner.BudgetNote(needing + 1)}";
        return cmd.Cmd switch
        {
            "soundCheck" when cmd.Action != "stop" && _mixer.SoundCheckChannel != cmd.Channel => SoundCheck(),
            "setSoundCheckRaw" or "setSoundCheckHearMyself" when cmd.Value.ValueKind == System.Text.Json.JsonValueKind.True
                && _mixer.SoundCheckChannel != cmd.Channel => SoundCheck(),
            "auditionClip" => Disabled("audition"),
            "setInserts" when cmd.Channel is { } key && key.StartsWith("mix:", StringComparison.Ordinal) && cmd.Inserts is { Count: > 0 }
                => Disabled($"inserts:{key}"),
            // The unit builds the mix, so its EQ is held off and kept as it was.
            "setEq" or "setEqEnabled" or "setEqBand" or "loadEqProfile" when cmd.Mix is { } mix => Disabled(Mixer.MixEqDisabledKey(mix)),
            "createChannel" or "createCaptureChannel" => Budget(),
            // A strip bound to another source streams on a pair of its own.
            "setInputBinding" when cmd.Source is not null && cmd.Channel is { } strip && !plan.Pairs.ContainsKey(strip) && !plan.Unpaired.Contains(strip) => Budget(),
            _ => null,
        };
    }

    /// <summary>
    /// The sections whose level and mute the mode holds: 18, 36 and 54, the
    /// ones it can build besides section 0. A section the plan builds takes
    /// the plan's (its mix's volume and mute while it builds one mix alone);
    /// any other is held at 0 dB and not muted, as leaving puts it.
    /// </summary>
    internal static Dictionary<int, ProSectionMaster> SectionMastersOf(HardwareMixingPlan? plan)
    {
        var masters = new Dictionary<int, ProSectionMaster>();
        foreach (int section in MasteredSections)
            masters[section] = plan?.Content.FirstOrDefault(c => c.Section == section)?.Master ?? ProSectionMaster.Unity;
        return masters;
    }

    private static readonly int[] MasteredSections = [18, HardwareMixingPlanner.AuxSection, 54];

    /// <summary>The software plan's part of putting the unit back after the mode, or null when there is none.</summary>
    private static ProMixPlan WithLeaveParts(ProMixPlan plan, HardwareEntry? entry)
        => entry is not { Leaving: true } ? plan : plan with
        {
            EntryRestore = new Dictionary<int, string> { [0] = entry.Section0, [ProMixPlan.AuxSection] = entry.Section36 },
            Section0Level = (byte)entry.Section0Level,
            SectionMasters = SectionMastersOf(null),
            JackLevels = new ProJackLevels(LeaveLevel(entry, "hp1"), LeaveLevel(entry, "hp2"), LeaveLevel(entry, "lineout")),
        };

    private static double? LeaveLevel(HardwareEntry entry, string jack)
        => entry.Jacks.TryGetValue(jack, out double baseDb)
            ? HardwareMixingPlanner.LeaveLevelDb(baseDb,
                entry.Offsets?.GetValueOrDefault(jack, -HardwareMixingPlanner.Section0LevelDb) ?? -HardwareMixingPlanner.Section0LevelDb, entry.OutputVolume)
            : null;

    private void SaveEntryNow()
    {
        _savedEntry = _mixer.HardwareEntry;
        _saves.Schedule();
        _saves.Flush();
    }

    private void SyncOutputSelectorsLocked()
    {
        HardwareMixingPlan hardwarePlan = PlanHardwareMixing();
        if (_mixer.NoteHardwarePlan(hardwarePlan)) Changed?.Invoke();
        if (_devices.ActiveCapabilities?.OutputRouting is not true)
        {
            // A saved Pro jack is not evidence of a live hardware mic path.
            // Keep software monitoring while no Pro is driven, and re-arm the
            // Aux stream when one is again.
            _mixer.SetHardwareMicMonitor(false);
            _mixer.SetHardwareMicMonitor(false, input: 2);
            _prevAuxDesired = false;
            return;
        }
        if (HardwareMixingSweepLocked(hardwarePlan)) return;
        HardwareEntry? leaving = _mixer.HardwareEntry;
        var suffixes = new HashSet<string>();
        string? anyProOutput = null;
        foreach (string output in _mixer.MonitorOutputs)
        {
            int marker = output.IndexOf('#');
            if (marker < 0) continue;
            suffixes.Add(output[(marker + 1)..]);
            anyProOutput = output;
        }
        // The USB Aux port follows the Aux mix, not the monitor selection.
        bool auxDesired = _mixer.AuxPortEnabled;
        bool monitorMuted = _mixer.MonitorMuted;

        bool AudibleJack(string suffix) => _mixer.MonitorOutputs.Any(output =>
            output.EndsWith("#" + suffix, StringComparison.Ordinal) && _mixer.IsMonitorOutputAudible(output));

        // The Pro's headphone mix (issue #8). The jacks only hear the Monitor
        // stream while USB return pair 2/3 is a member, which Wave Link on
        // Windows may have cleared, so it is asserted whenever a jack is the
        // monitor output. The mic's zero-latency hardware path follows the
        // Monitor send's mute of the channel that carries the Pro's input 1:
        // XLR 1 on the interface, or the capture channel kept for the Pro's
        // microphone while XLR 1 is bound to another source, and off while
        // no channel carries it. XLR 2's path follows input 2 the same way. Only while every monitor output is a Pro
        // jack: with another device in the set the software send has to
        // carry the mic there, and the hardware path would double it.
        bool anyJack = suffixes.Contains("hp1") || suffixes.Contains("hp2") || suffixes.Contains("lineout");
        bool jacksOnly = !monitorMuted && anyJack && _mixer.MonitorOutputs.All(o => o.Contains('#'));
        // Each distinct feed the jacks play has a section and a USB pair of
        // its own (ProJackFeeds): the first stays on section 0 and pair 1,
        // the second takes section 18 and pair 2, the third section 54 and
        // pair 3. With a summed feed (A+B) the mic rides the hardware path as
        // soon as any of the summed mixes carries it, and with several feeds
        // as soon as any of them does; its bit is set in the sections of the
        // feeds that carry it.
        IReadOnlyList<JackFeed> feeds = _mixer.JackFeeds;
        string jackFeed = feeds.Count == 0 ? _mixer.JackMonitorMix ?? "monitor"
            : MonitorFeed.Join(feeds.SelectMany(f => MonitorFeed.Parts(f.Feed)).Distinct());
        // The mixer refuses the path while that channel is in an exclusive
        // group or under Sound Check, and reads its mutes under its own lock.
        bool eligible = jacksOnly && _mixer.IsMonitorOnlyFeed(jackFeed);
        bool micDirect = _mixer.SetHardwareMicMonitor(eligible, whenHeardIn: jackFeed);
        bool mic2Direct = _mixer.SetHardwareMicMonitor(eligible, whenHeardIn: jackFeed, input: 2);
        bool mic1First = micDirect && (feeds.Count == 0 || _mixer.HardwareMicHeardIn(1, feeds[0].Feed));
        bool mic2First = mic2Direct && (feeds.Count == 0 || _mixer.HardwareMicHeardIn(2, feeds[0].Feed));
        var feedSections = new Dictionary<int, ProFeedSection>();
        for (int slot = 1; slot < feeds.Count; slot++)
        {
            string feed = feeds[slot].Feed;
            feedSections[ProJackFeeds.Sections[slot]] = new ProFeedSection(ProJackFeeds.Pairs[slot],
                new ProMicPath(micDirect && _mixer.HardwareMicHeardIn(1, feed), _mixer.HardwareMicLevelDbOf(1, feed)),
                new ProMicPath(mic2Direct && _mixer.HardwareMicHeardIn(2, feed), _mixer.HardwareMicLevelDbOf(2, feed)));
        }
        int SectionOf(string suffix)
        {
            int slot = -1;
            for (int i = 0; i < feeds.Count && slot < 0; i++)
                if (feeds[i].Jacks.Any(j => j.EndsWith("#" + suffix, StringComparison.Ordinal))) slot = i;
            return ProJackFeeds.Sections[Math.Max(slot, 0)];
        }
        IReadOnlyDictionary<int, string> restore = KeepFeedSections(feedSections.Keys);
        // A feed section is written only once its old bytes are kept. Before
        // the first poll has read the block there is nothing to keep, so this
        // sweep writes nothing and the next one, after the poll, does.
        IReadOnlyDictionary<int, string> kept = _mixer.HardwareRestore;
        if (!feedSections.Keys.All(kept.ContainsKey)) return;
        // The direct path is driven whether or not a jack is in use: another
        // program (Wave Link in a virtual machine) can leave it on, and the
        // jacks would then carry the microphone with nothing here showing it.
        // The return pair is only asserted for a jack; with none in use it
        // stays as the unit holds it, which nothing here depends on.
        // The path plays the microphone at the level the send would have, so
        // the send, the channel volume and the mix volume still reach it.
        // One plan for block 0x0001 per sweep, with the four selectors: the
        // device manager writes it at most once, together with any ducking
        // target waiting to be written.
        bool membership = _devices.EnsureMix(WithLeaveParts(new ProMixPlan
        {
            Hp1 = AudibleJack("hp1"), Hp2 = AudibleJack("hp2"), UsbAux = auxDesired, LineOut = AudibleJack("lineout"),
            JackSections = new ProJackSections(SectionOf("hp1"), SectionOf("hp2"), SectionOf("lineout")),
            MonitorReturn = anyJack ? true : null,
            Mic1 = new ProMicPath(mic1First, _mixer.HardwareMicLevelDbOf(1)),
            Mic2 = new ProMicPath(mic2First, _mixer.HardwareMicLevelDbOf(2)),
            Feeds = feedSections,
            Restore = restore,
        }, leaving), out bool putBack);
        // The unit is as it was before the mode, with today's parts over it.
        if (leaving is { Leaving: true } && putBack)
        {
            _mixer.ForgetHardwareEntry();
            SaveEntryNow();
            _log.LogInformation("hardware mixing: left; the Wave XLR Pro is back as it was before it");
            Timeline.Record(TimelineKind.Mixer, "hardware mixing: left");
        }

        // The device latches aux-return routing at playback-stream start, so a
        // freshly enabled aux output needs the stream bounced once. The bounce
        // needs any address on the physical sink; derive one from a Pro
        // pseudo-output or fall back to the aux route's own target.
        if (auxDesired && !_prevAuxDesired && _mixer.Built)
            _mixer.BounceAuxTarget();
        _prevAuxDesired = auxDesired;
        _ = anyProOutput;

        if (membership && _mixer.Built)
            _mixer.BounceMonitorHardwareOutput();
    }

    /// <summary>
    /// Keep the Pro's sections 18 and 54 as they were before a jack feed
    /// first uses them, and let them go once they are put back. A section a
    /// feed is about to take is kept from the last poll's block and saved
    /// before anything is written to it. A kept section no feed uses any
    /// more is returned for the plan to put back, and is dropped once a
    /// poll reads it back as kept, so another program's later edits to it
    /// are left alone. Returns the sections to put back.
    /// </summary>
    private IReadOnlyDictionary<int, string> KeepFeedSections(IEnumerable<int> used)
    {
        HashSet<int> wanted = [.. used];
        string? hex = _devices.ProMixBlock;
        byte[]? block = hex is { Length: 2 * ProMixSections.Length } ? Convert.FromHexString(hex) : null;
        bool changed = false;
        if (block is not null)
            foreach (int section in wanted)
                if (_mixer.KeepHardwareRestore(section, ProMixPlan.RestoreOf(block, section)))
                {
                    changed = true;
                    _log.LogInformation("Pro section {section} kept as {bytes} before a jack feed uses it", section, ProMixPlan.RestoreOf(block, section));
                }
        var restore = new Dictionary<int, string>();
        foreach ((int section, string bytes) in _mixer.HardwareRestore)
        {
            if (wanted.Contains(section)) continue;
            if (block is not null && ProMixPlan.HoldsRestore(block, section, bytes))
            {
                if (_mixer.ForgetHardwareRestore(section))
                {
                    changed = true;
                    _log.LogInformation("Pro section {section} is back as it was before a jack feed used it", section);
                }
            }
            else restore[section] = bytes;
        }
        if (changed)
        {
            // Saved before the write that changes the section, so a daemon
            // stopped in between still knows what to put back.
            _saves.Schedule();
            _saves.Flush();
        }
        return restore;
    }

    /// <summary>Raised when mixer state changes, so the hub can broadcast.</summary>
    public event Action? Changed;

    /// <summary>Null until the graph is built.</summary>
    public MixerState? Snapshot()
    {
        if (!_mixer.Built) return null;
        MixerState state = _mixer.Snapshot();
        MixerClock? clock = NamedClock(state.Clock);
        return state with
        {
            LayoutWarning = ResourceWarning,
            Clock = clock,
            ClockChoice = ClockChoice(clock),
            Inserts = state.Inserts.ToDictionary(e => e.Key, e => (IReadOnlyList<InsertStatus>)e.Value.Select(insert
                => WithEditorBlock(insert, EditorPolicy.BlockReason(insert.Insert.Kind, insert.Insert.Plugin))).ToArray()),
        };
    }

    /// <summary>
    /// An insert's status with what stands between it and its plugin's own
    /// editor: the compatibility rule for its plugin, in
    /// <paramref name="rule"/>, and nothing else. The host an insert runs on
    /// is no reason: one on the Windows plugin host opens its editor in the
    /// helper's frame like any other.
    /// </summary>
    internal static InsertStatus WithEditorBlock(InsertStatus insert, string? rule)
        => insert with { NativeUiBlocked = rule is not null, NativeUiBlockReason = rule };

    /// <summary>Selectable sinks and sources, or null when the mixer is off.</summary>
    /// <summary>
    /// Selectable sinks and sources, or null when the mixer is off. Each
    /// node of an attached supported interface names that unit in
    /// <see cref="AudioNode.DrivenUnit"/>.
    /// </summary>
    public IReadOnlyList<AudioNode>? Devices()
        => _mixer.Built ? [.. _mixer.ListDevices().Select(node => _devices.SupportedUnitFor(node.Name) is { } unit ? node with { DrivenUnit = unit.Id } : node)] : null;

    /// <summary>
    /// The attached units next to the primary one: a strip or capture channel
    /// on a driven additional unit carries that unit's controls, and a strip
    /// bound to one of its XLR jacks keeps the jack's name.
    /// </summary>
    public void SetAttachedUnits(IReadOnlyList<AttachedUnit> units)
    {
        if (_mixer.SetAttachedUnits(units)) Changed?.Invoke();
    }

    /// <summary>Live stereo levels, or null when the mixer is off.</summary>
    public IReadOnlyDictionary<string, double[]>? Meters() => _mixer.Built ? _mixer.ReadMeters() : null;

    /// <summary>A Sound Check take finished since the last call, once each, or null.</summary>
    public SoundCheckTake? NewSoundCheckTake() => _mixer.Built ? _mixer.NewSoundCheckTake() : null;

    /// <summary>The take the running session holds, or null.</summary>
    public SoundCheckTake? CurrentSoundCheckTake() => _mixer.Built ? _mixer.CurrentSoundCheckTake() : null;

    /// <summary>
    /// Every plugin the saved chains name, for the catalogue a client is sent.
    /// The socket accepts clients before this service has restored the chains,
    /// and a client that reconnects in that window asks straight away, so the
    /// saved file answers until the mixer holds them.
    /// </summary>
    public IReadOnlyCollection<(string Kind, string Plugin)> InsertPlugins()
    {
        var used = new HashSet<(string Kind, string Plugin)>(_mixer.InsertPlugins());
        if (used.Count == 0) used.UnionWith(OpenXLR.Core.Mixing.MixerSettings.Load()?.InsertPlugins() ?? []);
        return used;
    }

    /// <summary>A WebSocket closed: release the clips it held down in hold mode.</summary>
    public void ReleaseHeldClips(Guid connection)
    {
        try
        {
            int released = _mixer.ReleaseHeldClips(connection);
            if (released > 0) _log.LogInformation("soundboard: released {count} held clip(s) of a closed connection", released);
        }
        catch (Exception ex) { _log.LogDebug("soundboard: releasing held clips: {msg}", ex.Message); }
    }

    private void PushMeters()
    {
        MetersUpdated?.Invoke();
        // A clip that started, ended or finished loading is in the state at
        // once, not at the next sweep, so a key lights and goes dark with it.
        try { if (_mixer.SoundboardActivityChanged()) Changed?.Invoke(); }
        catch (Exception ex) { _log.LogDebug("soundboard activity: {msg}", ex.Message); }
        // A Bluetooth output left unlinked while its feed was silent is linked
        // as soon as the feed has sound, not at the next sweep.
        try { if (_mixer.WakeIdleOutputs()) Changed?.Invoke(); }
        catch (Exception ex) { _log.LogDebug("idle output wake: {msg}", ex.Message); }
    }

    /// <summary>Raised at the meter refresh rate so the hub can push levels.</summary>
    public event Action? MetersUpdated;

    /// <summary>Whether this run builds the submixer at all.</summary>
    public bool SubmixerEnabled { get; }

    private readonly bool _launchDefault;

    /// <summary>
    /// Whether the next start with the same command line builds the submixer,
    /// read again from daemon.json: the window turns the submixer off by
    /// saving that file and restarting the daemon.
    /// </summary>
    private bool SubmixerEnabledAtNextStart => DaemonSettings.SubmixerEnabled(_launchDefault);

    // A built graph is not ready for profile recall until ApplySettings and
    // output routing have finished. Device arrival can precede StartAsync.
    private readonly TaskCompletionSource _initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Initialized => _initialized.Task;

    /// <summary>Whether the submix graph is up (built a few seconds after start).</summary>
    public bool Built => _mixer.Built;

    // The mixer's own Built turns true part way through a build, before the
    // inputs are wired and the saved settings applied. _building holds from
    // the start of a build until it ends, and mixer commands wait for it.
    // _unsettled holds from the start of a build until the saved settings
    // are applied, and again from a failed attempt's teardown until the next
    // attempt applies them; no save writes meanwhile.
    private volatile bool _building;
    private volatile bool _unsettled;

    /// <summary>Whether a build has run to its end, so mixer commands are taken.</summary>
    private bool Ready => _mixer.Built && !_building;

    /// <summary>The primary unit's ducking, as the mixer's port reaches it. Tests replace it before the start.</summary>
    internal IDaemonDuckingPort DuckingPort { get; init; }

    // The saved setup, shown while no graph is built: in hardware-control
    // mode, or while the mixer waits for the audio server. Read once.
    private readonly Lazy<DuckingSetup> _offlineDucking;

    private static DuckingSetup LoadOfflineDucking()
    {
        try
        {
            MixerSettings? saved = MixerSettings.Load(MixerSettings.DefaultPath, out _);
            MixerConfig layout = MixerConfig.FromSettings(saved);
            return saved?.Ducking is { } setup ? DuckingSetup.Prune(setup, layout) : DuckingSetup.Default(layout);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return DuckingSetup.Default(MixerConfig.Default());
        }
    }

    /// <summary>
    /// The ducking state, present whenever the daemon runs. Without a graph
    /// it is the saved setup, nothing running, and the primary unit's
    /// verdict that the software mixer is off.
    /// </summary>
    public DuckingState Ducking()
    {
        if (_mixer.Built) return DuckingState.From(_mixer.DuckingSnapshot());
        DuckingSetup setup = _offlineDucking.Value;
        DuckingDeviceState? device = null;
        if (DuckingPort.Primary() is { } primary)
        {
            DuckingVerdict verdict = DuckingPlacement.Evaluate(setup, new DuckingView(false, [], []), primary.Support);
            DeviceDuckingStatus status = DuckingPort.Status(primary.Unit);
            device = new(primary.Unit, primary.Support.Name, primary.Support.Firmware, verdict.Ready, verdict.Reason, verdict.Note,
                [.. verdict.Outputs], status.Phase == DeviceDuckingPhase.Verified, status.Readback);
        }
        bool installed = _pipeWire.DuckHostInstalled;
        return DuckingState.From(new DuckingStateSnapshot(setup.Copy(), null, installed, installed ? null : Mixer.DuckingNeedsHost, device));
    }

    /// <summary>The primary unit's ducking support handed to the mixer; true when it changed what the mixer knows.</summary>
    private bool SyncUnitDucking()
    {
        (string Unit, UnitDuckingSupport Support)? primary = DuckingPort.Primary();
        return _mixer.SetUnitDuckingSupport(primary?.Unit, primary?.Support);
    }

    /// <summary>A <c>setDucking</c> the validation already passed, as the change it carries.</summary>
    private static DuckingChange DuckingChangeOf(Command cmd)
    {
        CommandValidation.CheckDucking(cmd, null, out DuckingChange? change);
        return change ?? throw new ArgumentException("setDucking: value must be an object");
    }

    /// <summary>
    /// The one-time copy of the yabridge companion's folders into the Windows
    /// plugin folders, before the first scan reads them. It reads a small
    /// file and writes daemon.json at most once, so it runs on the startup path.
    /// </summary>
    private void CopyYabridgeFolders()
    {
        try
        {
            if (OpenXLR.Core.Mixing.YabridgeMigration.CopyFoldersOnce() is not { } copy) return;
            int added = copy.Added?.Count ?? 0, refused = copy.NotAdded?.Count ?? 0;
            _log.LogInformation("copied {Added} yabridge folders into the Windows plugin folders{Refused}", added,
                refused == 0 ? "" : $"; {refused} could not be added, openxlr doctor names them");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning("could not copy the yabridge folders into the Windows plugin folders; the next start tries again: {Error}", ex.Message);
        }
    }

    /// <summary>
    /// Run every insert that follows the default on <paramref name="host"/>
    /// from now on, building again the chains whose plugins move. The hub
    /// saves the choice in daemon.json first.
    /// </summary>
    public void SetWindowsHostDefault(string host)
    {
        _mixer.SetWindowsHostDefault(host);
        Changed?.Invoke();
    }

    public Task StartAsync(CancellationToken ct)
    {
        // The host an insert of a Windows plugin follows when it pins none,
        // read before the first chain is built.
        OpenXLR.Core.Mixing.WindowsPluginHost.Default =
            OpenXLR.Core.Mixing.WindowsPluginHost.DefaultFrom(DaemonSettings.Load().WindowsHostDefault);
        if (!SubmixerEnabled)
        {
            _initialized.TrySetResult();
            _log.LogInformation("submixer off (daemon.json, --mixer, or OPENXLR_BUILD_MIXER=1 turn it on); hardware control only");
            return Task.CompletedTask;
        }
        CopyYabridgeFolders();
        // plugin inserts: scan the LV2, CLAP and VST3 bundles off the startup
        // path, and say in the log what the scan could not read.
        OpenXLR.Core.Mixing.PluginCatalog.Warm(() => PluginScanLog.Write(_log));
        _progress.Mark();
        _checkingProgress = true;

        // Optional: the physical sink the monitor mix feeds. Without it the
        // monitor mix exists but isn't routed anywhere audible.
        string? output = _monitorOutput = _config.GetValue<string>("monitorOutput")
                         ?? Environment.GetEnvironmentVariable("OPENXLR_MONITOR_OUTPUT");

        // WirePlumber auto-switches the system defaults to newly created sinks
        // and sources, asynchronously, some time after they appear. Defend what
        // the user had before this process touched anything. Program.cs takes
        // that snapshot before any hosted service starts: DeviceManager parks
        // the card in pro-audio as soon as it connects, and WirePlumber may
        // move the defaults to the card's new nodes before this service runs
        // (see StartupDefaults).
        StartupDefaults before = _startupDefaults ?? StartupDefaults.Capture();

        try
        {
            BuildGraph(output, before);
        }
        catch (Exception ex)
        {
            _log.LogError("failed to build submix graph: {msg}", ex.Message);
            Timeline.Record(TimelineKind.Mixer, $"the mixer's graph was not built: {ex.Message}; retrying");
            DiscardPartialGraph();
            // No audio server is a degraded operating mode, not a deadlock.
            _checkingProgress = false;
            // A pipewire-pulse that stalls for a while at boot (a wedged USB
            // device can hold it) answers again later, and nothing else would
            // ever build the graph: GraphLost only watches a built one. Keep
            // trying in the background until it answers or the daemon stops.
            lock (_sceneGate) { _waitingForAudio = true; _waitingWarning = WaitingWarning; }
            _log.LogWarning("the mixer is waiting for the audio server; the graph build is retried with backoff, up to every {max} s (repeated failures are logged at debug level)",
                (int)MaxBuildRetryDelay.TotalSeconds);
            Changed?.Invoke();
            string firstError = ex.Message;
            _buildRetry = Task.Run(() => RetryBuildAsync(output, () => before, firstError));
        }
        finally { _initialized.TrySetResult(); }
        return Task.CompletedTask;
    }

    /// <summary>
    /// Build the graph, restore the saved settings and start the sweeps. A
    /// failure anywhere throws with the graph possibly half made; the caller
    /// removes it with <see cref="DiscardPartialGraph"/>.
    /// </summary>
    private void BuildGraph(string? output, StartupDefaults before)
    {
        _building = _unsettled = true;
        if (_graphWatch is null)
        {
            _graphWatch = _pipeWire.WatchGraph(note =>
            {
                _log.LogInformation("{msg}", note);
                Timeline.Record(TimelineKind.Mixer, note);
            });
            _pipeWire.PlaybackStreamArrived -= OnPlaybackStreamArrived;
            _pipeWire.PlaybackStreamArrived += OnPlaybackStreamArrived;
        }
        MixerSettings? saved = MixerSettings.Load(MixerSettings.DefaultPath, out string? settingsWarning);
        if (settingsWarning is not null)
            _log.LogWarning("mixer settings: {warning}{fallback}", settingsWarning, saved is null ? "; starting with defaults" : "");
        _mixer.SetInputBindings(saved?.InputBindings);
        _mixer.SetMonitorMuteMicrophones(saved?.MonitorMuteMicrophones ?? false);
        _mixer.SetMonitorMuted(saved?.MonitorMuted ?? false);
        // Before the build, so the meters start with the force.
        _mixer.SetBlockSize(saved?.BlockSize);
        UpdateInputDeviceHint();
        // And the jacks it has, so the build loads no node for one it lacks.
        OpenXLR.Core.Devices.DeviceCapabilities? jacks = _devices.ActiveCapabilities;
        _mixer.SetInputJacks(jacks?.XlrInputs, jacks?.AuxInput, jacks?.LineInput);
        // The saved masters go into the build, so a recorded mix saved muted
        // never plays between its sink appearing and the settings below.
        _mixer.Build(MixerConfig.FromSettings(saved).WithSavedMasters(saved), output);
        // Units run their microphone's EQ only while the submixer runs: in
        // hardware-control mode no channel carries an input and nothing is
        // written to any unit.
        _mixer.SetDeviceEqPort(_eqPort);
        _mixer.SetUnitEqSupport(_eqPort.Units());
        // Restore the user's saved levels, mutes, device picks, and per-app
        // assignments. Env vars, when set, still win for the device picks.
        if (saved is not null)
        {
            _mixer.ApplySettings(saved.WithMonitorOverride(output));
            _log.LogInformation("restored settings from {path}", MixerSettings.DefaultPath);
        }
        _unsettled = false;
        // A profile recalled while the graph was waiting for the audio
        // server lands on top of the saved settings, as it would have at a
        // normal start. Applied under the gate that queued it, so a recall
        // arriving meanwhile is either queued here or applied after this.
        lock (_sceneGate)
        {
            if (_pendingScene is { } scene)
            {
                _pendingScene = null;
                try
                {
                    _mixer.ApplyScene(scene);
                    ScheduleSave();
                    _log.LogInformation("applied the mixer half of the profile recalled while the mixer was waiting");
                }
                catch (Exception ex) { _log.LogWarning("the profile recalled while the mixer was waiting could not be applied: {msg}", ex.Message); }
            }
            _waitingForAudio = false;
        }
        // Ducking, like the EQ, reaches a unit only in software mixer mode,
        // so hardware-control mode writes nothing to it. The port is attached
        // once the saved setup and a waiting profile are in place, so the
        // unit's first post is the setup it should hold. A unit
        // confirming or refusing a target is followed at once, off the device
        // lock: a hand-over from the unit waits for its confirmation.
        if (Interlocked.Exchange(ref _duckingPortHooked, 1) == 0)
            DuckingPort.StatusChanged += () => ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (!_stopping.IsCancellationRequested && _mixer.Built && (SyncUnitDucking() | _mixer.SyncDucking()))
                        Changed?.Invoke();
                }
                catch (Exception ex) { _log.LogDebug("ducking hand-over: {msg}", ex.Message); }
            });
        _mixer.SetDeviceDuckingPort(DuckingPort);
        SyncUnitDucking();
        SyncOutputSelectors();

        if (_mixer.MigrateCaptureInputs(source => _devices.SupportedUnitFor(source)?.Id)) ScheduleSave();
        // The soundboard's library, and its player when the board is on. A
        // later rebuild starts the player again by itself.
        SoundboardLibrary board = SoundboardLibrary.Load(null, out string? boardWarning);
        if (boardWarning is not null) _log.LogWarning("soundboard: {warning}", boardWarning);
        _mixer.UseSoundboard(board);
        // The starter sounds go in once, off the build: each clip is checked
        // by the helper, and a set that is not installed changes nothing.
        if (!board.StarterAdded) _ = Task.Run(AddStarterSoundsOnce);
        _log.LogInformation("submix graph built ({mixes} mixes, {channels} channels){route}",
            _mixer.Config.Mixes.Count, _mixer.Config.Channels.Count,
            output is null ? "" : $", monitor -> {output}");
        Timeline.Record(TimelineKind.Mixer, $"the mixer's graph was built ({_mixer.Config.Mixes.Count} mixes, {_mixer.Config.Channels.Count} channels)");

        // Sweep for new application streams and route them to their channel.
        // One second is responsive enough that audio lands in the right place
        // before a user notices, without polling the graph hard.
        _streamSweep = new Timer(_ => SweepOnce(), null, TimeSpan.Zero, TimeSpan.FromSeconds(1));

        // Meters refresh far more often than state; 15 Hz looks smooth
        // without flooding clients.
        _meterPush = new Timer(_ => PushMeters(), null,
            TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(66));

        // Clients are told the graph is up here, so their commands are taken
        // from here on. What follows only starts the default defense.
        _building = false;
        Changed?.Invoke();

        // Defend the defaults after WirePlumber's delayed auto-switch. Two
        // passes because the switch can land seconds after node creation.
        (string? enfSink, string? enfSource) = _mixer.EnforcedDefaults;
        // Follow mode is resolved by the regular sweep from the current
        // monitor selection, never pinned to a startup-time device.
        string? wantSink = enfSink == Mixer.FollowMonitorOutput ? null : enfSink ?? before.Sink;
        string? wantSource = enfSource ?? before.Source;
        _defaultDefense = DefaultDefense.RunAsync(wantSink, wantSource, args => Run("pactl", args),
            DefaultDefense.DelaysMs, _stopping.Token, msg => _log.LogDebug("default defense: {msg}", msg));
    }

    /// <summary>
    /// A partial graph is worse than none: half the sinks exist but no
    /// routing, and a later rebuild would double up. Remove what was made.
    /// </summary>
    private void DiscardPartialGraph()
    {
        // Nothing the attempt held is written: a save it or a client
        // scheduled would otherwise export the emptied mixer two seconds on,
        // and the next attempt would load that.
        _unsettled = true;
        _saves.Discard();
        // A failure after the sweeps started must not leave them running
        // against the removed graph, or doubled by the next attempt.
        Interlocked.Exchange(ref _streamSweep, null)?.Dispose();
        Interlocked.Exchange(ref _meterPush, null)?.Dispose();
        try { _mixer.TearDown(); } catch (Exception) { /* best effort; the next build clears stale modules */ }
        _building = false;
    }

    /// <summary>The wait before the next build attempt after <paramref name="failures"/> failed ones.</summary>
    internal static TimeSpan BuildRetryDelay(int failures)
        => TimeSpan.FromSeconds(Math.Min(MaxBuildRetryDelay.TotalSeconds, 2 << Math.Clamp(failures - 1, 0, 4)));
    internal static readonly TimeSpan MaxBuildRetryDelay = TimeSpan.FromSeconds(30);
    /// <summary>Tests shorten the backoff; the daemon uses <see cref="BuildRetryDelay"/>.</summary>
    internal Func<int, TimeSpan> RetryDelay { get; init; } = BuildRetryDelay;

    /// <summary>
    /// Build the graph with backoff until an attempt succeeds or the daemon
    /// stops: after a failed startup build, or with <paramref name="rebuild"/>
    /// after the graph was lost, when no attempt has run yet.
    /// </summary>
    private async Task RetryBuildAsync(string? output, Func<StartupDefaults> before, string lastError, bool rebuild = false)
    {
        CancellationToken stop = _stopping.Token;
        for (int failures = 1; ; failures++)
        {
            try { await Task.Delay(RetryDelay(failures), stop); }
            catch (OperationCanceledException) { return; }
            if (stop.IsCancellationRequested) return;
            StartupDefaults defaults = before();
            // Each attempt is watched like the first one: every helper it
            // runs has a deadline and marks progress.
            _progress.Mark();
            _checkingProgress = true;
            try
            {
                BuildGraph(output, defaults);
                if (rebuild)
                {
                    _log.LogInformation("the submix graph is built again after it was lost (attempt {n})", failures);
                    Timeline.Record(TimelineKind.Mixer, "the mixer's graph is built again after it was lost");
                    return;
                }
                _log.LogInformation("the audio server answers again; submix graph built after {n} failed attempt(s)", failures);
                Timeline.Record(TimelineKind.Mixer, $"the audio server answers again, after {failures} failed attempt(s)");
                return;
            }
            catch (Exception ex)
            {
                _checkingProgress = false;
                DiscardPartialGraph();
                lock (_sceneGate) _waitingForAudio = true;
                if (stop.IsCancellationRequested) return;
                if (ex.Message != lastError)
                {
                    lastError = ex.Message;
                    _log.LogWarning("submix graph still not built: {msg}; retrying", ex.Message);
                }
                else _log.LogDebug("submix graph still not built: {msg}; retrying", ex.Message);
            }
        }
    }

    // Channel feeds follow the actively driven interface; the node name
    // contains the model, and the serial, as udev spells them. True when
    // the driven or attached units changed what clients see.
    private bool UpdateInputDeviceHint()
    {
        _mixer.SetInputDeviceHint(
            _devices.ActiveNodeNameFragments,
            _devices.ActiveCapabilities?.OutputRouting ?? false,
            modelFallback: _devices.AttachedCount <= 1);
        return _mixer.SetDrivenUnit(_devices.ActiveInfo?.InstanceId) | _mixer.SetAttached(_devices.AttachedCount > 0)
            | _mixer.SetUnitXlrJacks(_devices.ActiveCapabilities?.XlrJacks);
    }

    /// <summary>
    /// One pass of the sweep. False when it did not run because the daemon is
    /// stopping or another pass (the timer's or a caller's) is still running.
    /// </summary>
    internal bool SweepOnce()
    {
        if (_stopping.IsCancellationRequested || Interlocked.CompareExchange(ref _sweepRunning, 1, 0) != 0) return false;
        try
        {
            CancellationToken stop = _stopping.Token;
            stop.ThrowIfCancellationRequested();
            if (GraphLost()) return true;
            // Each phase runs in its own try: a strip that cannot be wired, or
            // a helper that fails, leaves the routes, ducking, the clock and
            // the Wave XLR Pro's selectors after it to run as usual.
            stop.ThrowIfCancellationRequested();
            Phase("device inputs", () =>
            {
                // Which input jacks the device actually has, so a client does
                // not offer a strip the hardware cannot feed. Before the driven
                // unit is handed on below, so the strips it carries are counted
                // by its own jacks, never by the unit before it.
                OpenXLR.Core.Devices.DeviceCapabilities? jacks = _devices.ActiveCapabilities;
                if (_mixer.SetInputJacks(jacks?.XlrInputs, jacks?.AuxInput, jacks?.LineInput)) Changed?.Invoke();
                stop.ThrowIfCancellationRequested();
                if (UpdateInputDeviceHint()) Changed?.Invoke();
                stop.ThrowIfCancellationRequested();
                // Which driven units run the microphone EQ, and each microphone's
                // EQ put where it runs: a unit that connected or left, a firmware
                // update, a binding that moved.
                if (_mixer.SetUnitEqSupport(_eqPort.Units()) | _mixer.SyncDeviceEq()) Changed?.Invoke();
                // Software DSP only for devices without the hardware version.
                // Raw capture takes XLR 1 before the unit's low cut, so the soft one applies.
                _mixer.SetLowCutApplicable(!(_devices.ActiveCapabilities?.LowCut ?? false) || _devices.Xlr1RawCapture);
                stop.ThrowIfCancellationRequested();
                _mixer.SetClipGuardApplicable(!(_devices.ActiveCapabilities?.ClipGuard ?? false));
                return false;
            });
            stop.ThrowIfCancellationRequested();
            // The nodes of the inputs and the Aux mix follow the unit's jacks.
            if (Phase("present nodes", _mixer.SyncPresentNodes)) Changed?.Invoke();
            stop.ThrowIfCancellationRequested();
            Phase("levels", () =>
            {
                bool monitorChanged = _mixer.SyncOwnSinkLevels(out IReadOnlyList<string> restoredSinks);
                if (restoredSinks.Count > 0)
                {
                    _log.LogWarning("restored the expected level and mute of {n} OpenXLR sink(s) or stage stream(s) ({names}); something outside OpenXLR had changed them",
                        restoredSinks.Count, string.Join(", ", restoredSinks));
                    Timeline.Record(TimelineKind.Mixer, $"restored the level and mute of {string.Join(", ", restoredSinks)}; something outside OpenXLR had changed them");
                }
                // Collect what the plugins' own editors changed before the
                // healing pass below, so a chain that is about to be rebuilt
                // comes back with the values its editor last showed.
                // Desktop volume and mute changes are user settings too.
                stop.ThrowIfCancellationRequested();
                if (_mixer.SyncPluginControls() | monitorChanged | _mixer.SyncDeviceVolumes())
                {
                    ScheduleSave();
                    Changed?.Invoke();
                }
                return false;
            });
            // A combine leg that appeared after its cell was applied, or
            // that the session manager gave a remembered level after
            // OpenXLR set it, plays at the wrong level until the stored
            // fader is pushed onto it.
            stop.ThrowIfCancellationRequested();
            Phase("sends", () =>
            {
                // A leg that ended, as one can while a restarted WirePlumber
                // links the graph again, comes back with its channel's sink.
                _mixer.EnsureCellLevels(out IReadOnlyList<string> heldSends, out IReadOnlyList<string> reloadedChannels);
                if (heldSends.Count > 0)
                {
                    _log.LogInformation("put {n} send(s) back on their faders ({cells}); something outside OpenXLR had changed them",
                        heldSends.Count, string.Join(", ", heldSends));
                    Timeline.Record(TimelineKind.Mixer, $"put {string.Join(", ", heldSends)} back on their faders; something outside OpenXLR had changed them");
                }
                if (reloadedChannels.Count > 0)
                {
                    _log.LogWarning("reloaded the sink of {channels} to make its sends again; a send's stream had ended",
                        string.Join(", ", reloadedChannels));
                    Timeline.Record(TimelineKind.Mixer, $"reloaded the sink of {string.Join(", ", reloadedChannels)}: a send's stream had ended");
                }
                return false;
            });
            stop.ThrowIfCancellationRequested();
            bool changed = Phase("streams", () =>
            {
                bool moved = _mixer.SyncStreams();
                // A level the desktop or the program moved is a setting too.
                if (_mixer.TakeAppVolumesChanged()) ScheduleSave();
                if (_mixer.MigrateCaptureInputs(source => _devices.SupportedUnitFor(source)?.Id))
                {
                    ScheduleSave();
                    moved = true;
                }
                return moved;
            });
            changed |= Phase("default devices", () => _mixer.EnforceDefaults(stop));
            stop.ThrowIfCancellationRequested();
            changed |= Phase("input feeds", _mixer.EnsureInputFeeds);
            changed |= Phase("aux route", _mixer.EnsureAuxRoute);
            stop.ThrowIfCancellationRequested();
            changed |= Phase("filter routes", _mixer.EnsureFilterRoutes);
            stop.ThrowIfCancellationRequested();
            changed |= Phase("monitor routes", _mixer.EnsureMonitorRoutes);
            changed |= Phase("device list", _mixer.SyncDeviceList);
            // What a selected output is called, kept for when it is away.
            changed |= Phase("output labels", () =>
            {
                if (!_mixer.SyncMonitorOutputLabels()) return false;
                ScheduleSave();
                return true;
            });
            // A unit whose capture stalls under its own playback is reset,
            // after the routes are current so the watch sees what plays.
            stop.ThrowIfCancellationRequested();
            Phase("capture rescue", () => { _rescue.Sweep(); return false; });
            // A capture input's gain that another program moved is
            // reported, never written back.
            stop.ThrowIfCancellationRequested();
            changed |= Phase("capture gains", _mixer.SyncCaptureGains);
            // A capture input's own clock: its bridge started or stopped
            // carrying audio, or counted an underrun or an overrun.
            changed |= Phase("clock bridges", _mixer.SyncClockBridges);
            stop.ThrowIfCancellationRequested();
            // Where ducking runs, after routing and the device status are
            // current: the unit when the setup fits it, software otherwise.
            // EnsureFilterRoutes above keeps repairing its buses and stages.
            changed |= Phase("ducking", () => SyncUnitDucking() | _mixer.SyncDucking());
            // Which device drives the graph: refresh after graph changes,
            // or retry if the previous read failed.
            changed |= Phase("graph clock", () =>
            {
                if (!_mixer.SyncClock()) return false;
                NoteClock(NamedClock(_mixer.GraphClock));
                return true;
            });
            // The audio clock the user picked: its rule, which can also be
            // edited or deleted by hand.
            changed |= Phase("clock rule", SyncClockRule);
            if (changed) Changed?.Invoke();
            stop.ThrowIfCancellationRequested();
            Phase("output selectors", () => { SyncOutputSelectors(); return false; });
            // Once a minute: is the PulseAudio server or PipeWire itself
            // close to its open-file limit? Cheap (a /proc directory listing
            // each).
            if (++_sweepCount % 60 == 1)
            {
                string? warning = _mixer.FileLimitWarning();
                if (warning != Volatile.Read(ref _resourceWarning))
                {
                    if (warning is not null) _log.LogWarning("{msg}", warning);
                    Volatile.Write(ref _resourceWarning, warning);
                    Changed?.Invoke();
                }
            }
            if (_lastSweepError is not null)
            {
                _lastSweepError = null;
                _log.LogInformation("stream sweep recovered");
                Timeline.Record(TimelineKind.Mixer, "the mixer's sweep runs again");
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
        catch (Exception ex)
        {
            // What runs outside the phases, said once per distinct message
            // as a phase's failure is.
            if (ex.Message != _lastSweepError)
            {
                _lastSweepError = ex.Message;
                _log.LogWarning("stream sweep: {msg} (repeats logged at debug level)", ex.Message);
                Timeline.Record(TimelineKind.Mixer, $"the mixer's sweep failed: {ex.Message}");
            }
            else _log.LogDebug("stream sweep: {msg}", ex.Message);
        }
        finally
        {
            _progress.Mark();
            Volatile.Write(ref _sweepRunning, 0);
        }
        return true;
    }

    /// <summary>
    /// One phase of <see cref="SweepOnce"/>, isolated from the others: a
    /// failure here is logged at warning once per distinct message for this
    /// phase, then at debug level while it repeats, and the sweep goes on
    /// with the next phase. A stop is passed on. False when the phase failed.
    /// </summary>
    private bool Phase(string phase, Func<bool> step)
    {
        try
        {
            bool changed = step();
            if (_phaseErrors.Remove(phase))
            {
                _log.LogInformation("stream sweep: {phase} recovered", phase);
                Timeline.Record(TimelineKind.Mixer, $"the mixer's sweep runs its {phase} again");
            }
            return changed;
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            // A wiring failure repeats every second (a filter chain
            // that cannot be built leaves the microphone unwired, with
            // no other trace at the default log level). Say it once
            // per distinct message at warning so it reaches the
            // journal and the diagnostics archive, then keep quiet.
            if (_phaseErrors.GetValueOrDefault(phase) != ex.Message)
            {
                _phaseErrors[phase] = ex.Message;
                _log.LogWarning("stream sweep: {phase}: {msg} (repeats logged at debug level)", phase, ex.Message);
                Timeline.Record(TimelineKind.Mixer, $"the mixer's sweep failed in its {phase}: {ex.Message}");
            }
            else _log.LogDebug("stream sweep: {phase}: {msg}", phase, ex.Message);
            return false;
        }
    }

    /// <summary>
    /// The recoverCapture command: drop and remake the driven unit's capture
    /// links, and only when the kernel still does not run its capture take
    /// the mixes off its own output, reset it on USB and put them back once
    /// its capture runs. Null on success, else why nothing was done.
    /// </summary>
    public string? RecoverCapture() => _rescue.Recover();

    private static string Run(string exe, params string[] args)
    {
        ProcessResult r = ProcessRunner.Run(exe, args, TimeSpan.FromSeconds(3), stdoutCap: 1024 * 1024, stderrCap: 64 * 1024);
        if (r.TimedOut) throw new TimeoutException($"{exe} timed out after 3 seconds");
        if (r.ExitCode != 0) throw new InvalidOperationException($"{exe} failed: {r.Stderr.Trim()}");
        return r.StdoutText.Trim();
    }

    public async Task StopAsync(CancellationToken ct)
    {
        // No default-device write may land after the graph is gone.
        _stopping.Cancel();
        Interlocked.CompareExchange(ref _stopStarted, Environment.TickCount64, 0);
        long spent = Environment.TickCount64 - Interlocked.Read(ref _stopStarted);
        double left = StopBudget.TotalMilliseconds - spent;
        if (left > 0) _stopDeadline.CancelAfter(TimeSpan.FromMilliseconds(left));
        else _stopDeadline.Cancel();
        _pipeWire.EndHelpersAt(_stopDeadline.Token);
        // A build attempt in progress finishes or fails on its helpers'
        // deadlines, which the stop limit above bounds; join it so the
        // timers and the graph it may have made are the ones stopped and
        // torn down below.
        await _buildRetry;
        ValueTask sweep = Interlocked.Exchange(ref _streamSweep, null)?.DisposeAsync() ?? ValueTask.CompletedTask;
        ValueTask meters = Interlocked.Exchange(ref _meterPush, null)?.DisposeAsync() ?? ValueTask.CompletedTask;
        // Timer.Dispose does not join a callback already in progress. Drain
        // it before saving or tearing down, even if the host's stop deadline
        // expired. Helpers keep their deadlines and the sweep stops between
        // phases instead of starting the rest of its repair work.
        await sweep;
        await meters;
        // The last sweep may have found the graph lost and started a rebuild
        // after the join above; that one ends at its first wait.
        await _buildRetry;
        await _browserTitles.DisposeAsync();
        // Nothing is written to a unit at stop: it keeps the ducking it holds.
        _mixer.SetDeviceDuckingPort(null);
        try { await _defaultDefense.WaitAsync(TimeSpan.FromSeconds(4)); }   // one in-flight pactl call at most, 3 s
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { _log.LogWarning("default defense did not stop in time"); }
        if (_mixer.Built)
        {
            // Output mutes taken over by the next start stay in place, so a
            // restart while monitoring is paused lets no desktop sound out.
            // With the submixer turned off no start restores them; put them
            // back now, before the final save records what is still owned.
            if (!SubmixerEnabledAtNextStart) _mixer.ReleaseMonitorHardwareMutes();
            // The final save and the end of saving are one step. Tearing the
            // graph down empties the levels, mutes and monitor routing, so a
            // debounced save still pending here, or the flush in Dispose,
            // would write that empty state over the user's settings.
            if (_saves.Close(write: true) is string stopErr) _log.LogWarning("settings not saved at stop: {err}", stopErr);
            _mixer.TearDown();
            _log.LogInformation("submix graph torn down");
            Timeline.Record(TimelineKind.Mixer, "the mixer's graph was torn down");
        }
        else _saves.Close(write: false);
        // One line for whatever the limit cut short.
        if (_stopDeadline.IsCancellationRequested)
            _log.LogWarning("stop: the audio server took longer than {s} s, so the helpers still running were ended{left}",
                (int)StopBudget.TotalSeconds, _pipeWire.ModulesLeft == 0 ? ""
                    : $" and {_pipeWire.ModulesLeft} OpenXLR module(s) stay loaded until the next start removes them");
        Interlocked.Exchange(ref _graphWatch, null)?.Dispose();
    }

    private int _streamVolumePass;

    // A new playback stream gets its application's saved level now, not on
    // the next sweep. The registry reader only hands the work on; one pass
    // runs at a time and takes every stream that arrived meanwhile.
    private void OnPlaybackStreamArrived()
    {
        if (_stopping.IsCancellationRequested || Interlocked.Exchange(ref _streamVolumePass, 1) != 0) return;
        _ = Task.Run(() =>
        {
            Interlocked.Exchange(ref _streamVolumePass, 0);
            try
            {
                if (_stopping.IsCancellationRequested) return;
                bool changed = _mixer.SyncAppVolumes();
                if (_mixer.TakeAppVolumesChanged()) ScheduleSave();
                if (changed) Changed?.Invoke();
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or ObjectDisposedException)
            {
                _log.LogDebug("stream volume pass: {msg}", ex.Message);
            }
        });
    }

    public string OpenBrowserSession(Guid owner) => _mixer.OpenBrowserSession(owner);

    private void PublishBrowserTabTitles()
    {
        if (_mixer.FlushBrowserTabTitles()) Changed?.Invoke();
    }

    public void RemoveBrowserSession(Guid owner)
    {
        if (_mixer.RemoveBrowserSession(owner)) Changed?.Invoke();
    }

    public string? SyncBrowserTabs(Guid owner, Command command)
    {
        string? invalid = CommandValidation.Check(command, _mixer, _ => null);
        if (invalid is not null) return invalid;
        try
        {
            if (_mixer.SyncBrowserTabs(owner, command.Session!, command.Tabs!)) Changed?.Invoke();
            return null;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return ex.Message; }
    }

    /// <summary>
    /// Whether activateBrowserTab may be passed to the tab's companion. It
    /// changes nothing here: the browser reports what it does in its tab list.
    /// </summary>
    public string? CheckBrowserActivation(Command cmd)
    {
        // Like syncBrowserTabs, this needs no audio graph: the companion
        // reports an output it cannot find as the tab's error.
        string? invalid = CommandValidation.Check(cmd, _mixer, _ => null);
        if (invalid is not null) return invalid;
        try
        {
            _mixer.CheckBrowserActivation(cmd.Session!, cmd.TabId!.Value, cmd.Site!);
            return null;
        }
        catch (InvalidOperationException ex) { return ex.Message; }
    }

    /// <summary>Why a mixer command cannot run while the graph is not built.</summary>
    internal string NotBuiltError => GraphWarning
        ?? (_building ? BuildingWarning
        : "mixer not built (start the daemon with --mixer)");

    private const string BuildingWarning = "The mixer is still being built; send the command again once its state arrives.";

    /// <summary>The soundboard's state, or null while the graph is not built.</summary>
    public SoundboardState? Soundboard() => _mixer.Built ? _mixer.Soundboard() : null;

    /// <summary>
    /// Import a clip into the soundboard: the file is copied, checked by the
    /// helper in a process of its own and added to the library. Slow enough
    /// (a copy and a decode) that callers run it off the socket loop.
    /// </summary>
    public ClipImportMessage ImportClip(Command cmd)
    {
        if (!Ready) return new(false, NotBuiltError, null);
        if (CommandValidation.Check(cmd, _mixer, OpenXLR.Core.Mixing.PluginCatalog.Find) is { } invalid) return new(false, invalid, null);
        try
        {
            SoundboardClip clip = _mixer.ImportClip(cmd.Path!, cmd.Name, cmd.Page);
            _log.LogInformation("soundboard: imported {id} ({seconds:0.0} s)", clip.Id, clip.Seconds);
            Changed?.Invoke();
            return new(true, $"{clip.Name} was added to the soundboard.", clip.Id);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return new(false, ex.Message, null);
        }
    }

    /// <summary>
    /// Write the soundboard's library and clips into a zip archive. Slow
    /// enough (up to an archive's worth of files) that callers run it off the
    /// socket loop.
    /// </summary>
    public SoundboardExportMessage ExportSoundboard(Command cmd)
    {
        if (!Ready) return new(false, NotBuiltError, 0, []);
        if (CommandValidation.Check(cmd, _mixer, OpenXLR.Core.Mixing.PluginCatalog.Find) is { } invalid) return new(false, invalid, 0, []);
        try
        {
            SoundboardExport export = _mixer.ExportSoundboard(cmd.Path!);
            _log.LogInformation("soundboard: exported {count} clips", export.Clips);
            string message = export.Clips == 1 ? $"1 clip was exported to {Path.GetFileName(cmd.Path)}."
                : $"{export.Clips} clips were exported to {Path.GetFileName(cmd.Path)}.";
            if (export.Skipped.Count > 0) message += $" Left out: {string.Join("; ", export.Skipped)}";
            return new(true, message, export.Clips, export.Skipped);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return new(false, ex.Message, 0, []);
        }
    }

    /// <summary>
    /// Add the starter sounds to a library that never had them. A failure is
    /// logged and leaves the library as it was, still without the mark that
    /// they were added, so the next start tries again.
    /// </summary>
    private void AddStarterSoundsOnce()
    {
        try
        {
            if (_stopping.IsCancellationRequested) return;
            if (_mixer.AddStarterSoundsOnce(StarterSoundsDirectory) is not { } added) return;
            _log.LogInformation("soundboard: added {count} starter sounds{skipped}", added.Added.Count,
                added.Skipped.Count > 0 ? $"; left out: {string.Join("; ", added.Skipped)}" : "");
            if (added.Added.Count > 0) Changed?.Invoke();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            _log.LogInformation("soundboard: the starter sounds were not added: {reason}", ex.Message);
        }
    }

    /// <summary>
    /// Add back the starter sounds the library no longer has. Each clip is
    /// checked by the helper, so callers run it off the socket loop.
    /// </summary>
    public StarterSoundsMessage RestoreStarterSounds(Command cmd)
    {
        if (!Ready) return new(false, NotBuiltError, [], []);
        if (CommandValidation.Check(cmd, _mixer, OpenXLR.Core.Mixing.PluginCatalog.Find) is { } invalid) return new(false, invalid, [], []);
        try
        {
            SoundboardImport import = _mixer.RestoreStarterSounds(StarterSoundsDirectory);
            _log.LogInformation("soundboard: restored {count} starter sounds", import.Added.Count);
            if (import.Added.Count > 0) Changed?.Invoke();
            SoundboardLibrary board = _mixer.SoundboardLibrary;
            string names = string.Join(", ", import.Added.Select(id => board.Clips.FirstOrDefault(c => c.Id == id)?.Name ?? id));
            string message = import.Added.Count switch
            {
                0 => "Every starter sound is on the soundboard already.",
                1 => $"1 starter sound was added back: {names}.",
                _ => $"{import.Added.Count} starter sounds were added back: {names}.",
            };
            if (import.Skipped.Count > 0) message += $" Left out: {string.Join("; ", import.Skipped)}.";
            return new(true, message, import.Added, import.Skipped);
        }
        catch (SoundboardImportRefusedException ex)
        {
            return new(false, ex.Message, [], ex.Skipped);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return new(false, ex.Message, [], []);
        }
    }

    /// <summary>
    /// Import a soundboard archive, adding its clips or replacing the
    /// library. Each clip is unpacked and checked by the helper, so callers
    /// run it off the socket loop.
    /// </summary>
    public SoundboardImportMessage ImportSoundboard(Command cmd)
    {
        static SoundboardImportMessage Refused(string message) => new(false, message, [], new Dictionary<string, string>(), [], false);
        if (!Ready) return Refused(NotBuiltError);
        if (CommandValidation.Check(cmd, _mixer, OpenXLR.Core.Mixing.PluginCatalog.Find) is { } invalid) return Refused(invalid);
        try
        {
            SoundboardImport import = _mixer.ImportSoundboard(cmd.Path!, cmd.Merge!.Value);
            _log.LogInformation("soundboard: imported {count} clips from an archive ({mode})", import.Added.Count, import.Replaced ? "replace" : "merge");
            Changed?.Invoke();
            string message = import.Replaced
                ? (import.Added.Count == 1 ? "The soundboard now holds the 1 clip from the archive." : $"The soundboard now holds the {import.Added.Count} clips from the archive.")
                : (import.Added.Count == 1 ? "1 clip was added from the archive." : $"{import.Added.Count} clips were added from the archive.");
            if (import.Renamed.Count > 0)
                message += $" {(import.Renamed.Count == 1 ? "1 clip took a new id" : $"{import.Renamed.Count} clips took new ids")}, since theirs were in use: "
                    + string.Join(", ", import.Renamed.Select(r => $"{r.Key} is now {r.Value}")) + ".";
            if (import.Skipped.Count > 0) message += $" Left out: {string.Join("; ", import.Skipped)}.";
            return new(true, message, import.Added, import.Renamed, import.Skipped, import.Replaced);
        }
        catch (SoundboardImportRefusedException ex)
        {
            // Nothing changed; the reply still names each clip that could not be taken.
            return new(false, ex.Message, [], new Dictionary<string, string>(), ex.Skipped, false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return Refused(ex.Message);
        }
    }

    /// <summary>
    /// Apply a mixer command. Returns null on success, else an error.
    /// <paramref name="connection"/> is the WebSocket the command came on,
    /// null over HTTP; a soundboard clip pressed in hold mode belongs to it.
    /// </summary>
    public string? Apply(Command cmd, Guid? connection = null)
    {
        if (!Ready) return NotBuiltError;
        if (RefusedInHardwareMixing(cmd) is { } refused) return refused;
        string? invalid = CommandValidation.Check(cmd, _mixer, FindPlugin);
        if (invalid is not null) return invalid;
        try
        {
            switch (cmd.Cmd)
            {
                case "setBrowserTabVolume":
                {
                    bool remember = cmd.Remember.GetBoolean();
                    double? volume = cmd.Value.ValueKind == System.Text.Json.JsonValueKind.Null ? null : cmd.Value.GetDouble();
                    void ApplyVolume() => _mixer.SetBrowserTabVolume(cmd.Session!, cmd.TabId!.Value, cmd.Site!, volume, remember, s => s.Save());
                    if (remember) _saves.RunSaved(ApplyVolume);
                    else ApplyVolume();
                    Changed?.Invoke();
                    return null;
                }
                case "assignBrowserTab":
                    if (cmd.Remember.GetBoolean())
                        _saves.RunSaved(() => _mixer.AssignBrowserTab(cmd.Session!, cmd.TabId!.Value, cmd.Site!, cmd.Channel, true, s => s.Save()));
                    else _mixer.AssignBrowserTab(cmd.Session!, cmd.TabId!.Value, cmd.Site!, cmd.Channel, false, _ => null);
                    Changed?.Invoke();
                    return null;
                case "setOutputVolumeLock":
                    _saves.RunSaved(() => _mixer.SetOutputVolumeLock(cmd.Value.GetBoolean(), settings => settings.Save()));
                    Changed?.Invoke();
                    return null;
                case "setRouteAppsByDefault":
                    _saves.RunSaved(() => _mixer.SetRouteAppsByDefault(cmd.Value.GetBoolean(), s => s.Save()));
                    Changed?.Invoke();
                    return null;
                case "setBlockSize":
                    int? frames = cmd.Value.ValueKind is System.Text.Json.JsonValueKind.Null ? null : cmd.Value.GetInt32();
                    _saves.RunSaved(() => _mixer.SetBlockSize(frames, s => s.Save()));
                    Timeline.Record(TimelineKind.Clock, frames is int f ? $"block size set to {f} frames" : "block size set to automatic");
                    Changed?.Invoke();
                    return null;
                case "setPreserveBrowserOutputs":
                    _saves.RunSaved(() => _mixer.SetPreserveBrowserOutputs(cmd.Value.GetBoolean(), s => s.Save()));
                    Changed?.Invoke();
                    return null;
                case "setInputBinding":
                {
                    string strip = cmd.Channel!;
                    // A supported unit's node is a source like any other, and
                    // the binding remembers the unit: its node is renamed when
                    // the unit is driven or its card profile switches, and the
                    // strip follows the unit's card to the new name. A strip
                    // bound to a driven additional unit carries its controls.
                    _saves.RunSaved(() => _mixer.SetInputBinding(strip, cmd.Source is null ? null
                        : new SourceBinding(cmd.Source, 0, cmd.CaptureMonoChannel ?? 0) { Unit = _devices.SupportedUnitFor(cmd.Source)?.Id },
                        settings => settings.Save()));
                    // The interface stays driven whatever the strips take; the
                    // Pro's direct path follows the channel carrying input 1.
                    SyncOutputSelectors();
                    Changed?.Invoke();
                    return null;
                }
                case "setCaptureSource":
                case "createCaptureChannel":
                case "createChannel":
                case "renameChannel":
                case "deleteChannel":
                case "createMix":
                case "renameMix":
                case "deleteMix":
                case "setLayoutOrder":
                case "setExclusiveGroup":
                case "deleteExclusiveGroup":
                case "setLayoutAppearance":
                    // Layout commands save synchronously, under the same gate
                    // as the debounced fader saves, and succeed only once the
                    // new layout is on disk.
                    _saves.RunSaved(() =>
                    {
                        Func<MixerSettings, string?> save = settings => settings.Save();
                        switch (cmd.Cmd)
                        {
                            case "setCaptureSource": _mixer.SetCaptureSource(cmd.Channel!, cmd.Source!, cmd.CapturePair, save, cmd.CaptureMonoChannel, _devices.SupportedUnitFor(cmd.Source!)?.Id); break;
                            case "createCaptureChannel": _mixer.CreateCaptureChannel(cmd.Name!, cmd.Source!, cmd.CapturePair, save, cmd.CaptureMonoChannel, _devices.SupportedUnitFor(cmd.Source!)?.Id); break;
                            case "createChannel": _mixer.CreateApplicationChannel(cmd.Name!, save, cmd.Icon); break;
                            case "renameChannel": _mixer.RenameApplicationChannel(cmd.Channel!, cmd.Name!, save); break;
                            case "deleteChannel": _mixer.DeleteApplicationChannel(cmd.Channel!, save); break;
                            case "createMix": _mixer.CreateMix(cmd.Name!, save, cmd.Kind == "monitor" ? MixKind.Monitor : MixKind.VirtualMic, cmd.Icon); break;
                            case "renameMix": _mixer.RenameMix(cmd.Mix!, cmd.Name!, save); break;
                            case "deleteMix": _mixer.DeleteMix(cmd.Mix!, save); break;
                            case "setExclusiveGroup": _mixer.SetExclusiveGroup(cmd.Group, cmd.Name!, cmd.Channels!, save); break;
                            case "deleteExclusiveGroup": _mixer.DeleteExclusiveGroup(cmd.Group!, save); break;
                            case "setLayoutAppearance":
                                _mixer.SetLayoutAppearance(cmd.Output is not null ? "output:" + cmd.Output
                                    : cmd.Channel is null ? "mix:" + cmd.Mix : "channel:" + cmd.Channel, cmd.Appearance!, save);
                                break;
                            default: _mixer.SetLayoutOrder(cmd.Channels!, cmd.Mixes!, save); break;
                        }
                    });
                    // Grouping the channel that carries the Pro's input 1 takes
                    // it off the hardware mic path; a capture channel made,
                    // removed or moved can change which channel carries it. A deleted
                    // mix can change the jacks' feed and direct microphone path.
                    if (cmd.Cmd is "setExclusiveGroup" or "deleteExclusiveGroup" or "createCaptureChannel" or "setCaptureSource" or "deleteChannel" or "deleteMix" or "setLayoutOrder")
                        SyncOutputSelectors();
                    Changed?.Invoke();
                    return null;
                case "cycleExclusiveGroup":
                    _mixer.CycleExclusiveGroup(cmd.Group!);
                    SyncOutputSelectors();   // a microphone's mute may move one of the Pro's hardware mic paths
                    break;
                case "setLevel":
                    if (cmd.Channel is null || cmd.Mix is null) return "setLevel: need 'channel' and 'mix'";
                    _mixer.SetLevel(cmd.Channel, cmd.Mix, cmd.Value.GetDouble());
                    SyncOutputSelectors();   // the Pro's hardware mic paths play at the send's level
                    break;
                case "setChannelMuted":
                    if (cmd.Channel is null || cmd.Mix is null) return "setChannelMuted: need 'channel' and 'mix'";
                    _mixer.SetChannelMuted(cmd.Channel, cmd.Mix, cmd.Value.GetBoolean());
                    SyncOutputSelectors();   // a microphone's mute may move one of the Pro's hardware mic paths
                    break;
                case "setChannelVolume":
                    if (cmd.Channel is null) return "setChannelVolume: need 'channel'";
                    _mixer.SetChannelVolume(cmd.Channel, cmd.Value.GetDouble());
                    SyncOutputSelectors();   // the Pro's hardware mic paths play at the send's level
                    break;
                case "setLinkedSends":
                    if (cmd.Channel is null) return "setLinkedSends: need 'channel'";
                    _mixer.SetLinkedSends(cmd.Channel, cmd.Value.GetBoolean());
                    SyncOutputSelectors();   // linking moves sends, and the Pro's hardware mic paths play at the send's level
                    break;
                case "setCaptureGain":
                    // The source keeps its own volume, as PipeWire saves it;
                    // nothing goes into mixer.json.
                    _mixer.SetCaptureGain(cmd.Channel!, cmd.Value.GetDouble());
                    Changed?.Invoke();
                    return null;
                case "setCaptureMuted":
                    // The source's own mute, which the audio server keeps like its volume.
                    _mixer.SetCaptureMuted(cmd.Channel!, cmd.Value.GetBoolean());
                    Changed?.Invoke();
                    return null;
                case "setCaptureOwnClock":
                    // Saved before the graph changes, as a layout command is.
                    _saves.RunSaved(() => _mixer.SetCaptureOwnClock(cmd.Channel!, cmd.Value.GetBoolean(), settings => settings.Save()));
                    Changed?.Invoke();
                    return null;
                case "toggleCaptureMuted":
                    _mixer.ToggleCaptureMuted(cmd.Channel!);
                    Changed?.Invoke();
                    return null;
                case "setMixVolume":
                    if (cmd.Mix is null) return "setMixVolume: need 'mix'";
                    _mixer.SetMixVolume(cmd.Mix, cmd.Value.GetDouble());
                    SyncOutputSelectors();   // the Pro's hardware mic paths play at the send's level
                    break;
                case "setMixMuted":
                    if (cmd.Mix is null) return "setMixMuted: need 'mix'";
                    _mixer.SetMixMuted(cmd.Mix, cmd.Value.GetBoolean());
                    SyncOutputSelectors();
                    break;
                case "adjustOutputVolume": _mixer.AdjustOutputVolume(cmd.Device, cmd.Value.GetDouble()); break;
                case "setOutputDeviceVolume": _mixer.SetOutputDeviceVolume(cmd.Device, cmd.Value.GetDouble()); break;
                case "toggleOutputMute":
                    _mixer.ToggleOutputMute(cmd.Device);
                    SyncOutputSelectors();
                    break;
                case "setMainOutput": _mixer.SetMainOutput(cmd.Device!); break;
                case "routeFocusedApp":
                    _mixer.RouteFocusedAudioProcesses(DesktopFocusQuery.ReadAudioProcesses(_mixer.FocusedAudioCandidates()), cmd.Channel!);
                    break;
                case "assignStream":
                    if (cmd.Channel is null || cmd.StreamId is null) return "assignStream: need 'channel' and 'streamId'";
                    // Also remembered per application, so it sticks next launch.
                    _mixer.AssignStream(cmd.StreamId.Value, cmd.Channel);
                    break;
                case "assignApp":
                    if (cmd.Channel is null || cmd.Identity is null) return "assignApp: need 'channel' and 'identity'";
                    _mixer.AssignApp(cmd.Identity, cmd.Channel, cmd.Label);
                    break;
                case "setAppVolume":
                    // A fader: written to the playing streams now, saved with the next debounced write.
                    _mixer.SetAppVolume(cmd.Identity!,
                        cmd.Value.ValueKind == System.Text.Json.JsonValueKind.Null ? null : cmd.Value.GetDouble());
                    break;
                case "forgetApp":
                    if (cmd.Identity is null) return "forgetApp: need 'identity'";
                    _mixer.ForgetApp(cmd.Identity);
                    break;
                case "setMonitorOutput":
                    // A null device is meaningful here: it disconnects the route.
                    _mixer.SetMonitorOutput(cmd.Device);
                    SyncOutputSelectors();
                    break;
                case "setMonitorOutputs":
                    _mixer.SetMonitorOutputs(cmd.Devices ?? []);
                    SyncOutputSelectors();
                    break;
                case "setMonitorMuted":
                    _mixer.SetMonitorMuted(cmd.Value.GetBoolean());
                    SyncOutputSelectors();
                    break;
                case "setMonitorMuteMicrophones":
                    _mixer.SetMonitorMuteMicrophones(cmd.Value.GetBoolean());
                    SyncOutputSelectors();
                    break;
                case "toggleMonitorMuted":
                    _mixer.ToggleMonitorMuted();
                    SyncOutputSelectors();
                    break;
                case "setMonitorFeed":
                    if (cmd.Device is null || cmd.Mix is null) return "setMonitorFeed: need 'device' and 'mix'";
                    if (_mixer.SetMonitorFeed(cmd.Device, cmd.Mix) is string feedErr) return $"setMonitorFeed: {feedErr}";
                    SyncOutputSelectors();   // the jacks may now follow another mix's XLR 1 send
                    break;
                case "setMonitorIdleRelease":
                    if (cmd.Device is null || cmd.Enabled is not bool idle) return "setMonitorIdleRelease: need 'device' and 'enabled'";
                    if (_mixer.SetMonitorIdleRelease(cmd.Device, idle) is string idleErr) return $"setMonitorIdleRelease: {idleErr}";
                    break;
                case "setOutputVolume":
                    _mixer.SetSharedOutputVolume(cmd.Value.GetDouble());
                    SyncOutputSelectors();   // the Pro's microphone paths follow the output volume on the jacks
                    break;
                case "setEnforcedDefaults":
                    _mixer.SetEnforcedDefaults(cmd.Sink, cmd.Source);
                    break;
                case "setAuxPortEnabled":
                    _mixer.SetAuxPortEnabled(cmd.Value.GetBoolean());
                    SyncOutputSelectors();
                    break;
                case "setMixing":
                {
                    // The dry run is answered by the hub; checked by CommandValidation.
                    string mixing = cmd.Value.GetString()!;
                    if (mixing == MixingMode.Hardware && DryRunMixing(mixing) is { Reason: "budget", Note: { } budget })
                        return $"setMixing: {budget}";
                    _mixer.SetMixing(mixing);
                    _hardwareMisses = 0;
                    _saves.Schedule();
                    _saves.Flush();
                    // The next sweep enters or leaves; this one already may.
                    SyncOutputSelectors();
                    Changed?.Invoke();
                    return null;
                }
                case "setLowCutHz":
                    int hz = cmd.Value.GetInt32();
                    if (hz is not (0 or 80 or 120)) return "setLowCutHz: value must be 0, 80, or 120";
                    _mixer.SetLowCutHz(hz);
                    SyncOutputSelectors();   // software processing moves the Pro's mic between its hardware path and the send
                    break;
                case "setSoftClipGuard":
                    _mixer.SetSoftClipGuard(cmd.Value.GetBoolean());
                    SyncOutputSelectors();   // software processing moves the Pro's mic between its hardware path and the send
                    break;
                case "renameInsert":
                    _mixer.RenameInsert(cmd.Channel!, cmd.InsertId!, cmd.Name!);   // checked by CommandValidation
                    break;
                case "setMixLatencyCompensation":
                    _mixer.SetMixLatencyCompensation(cmd.Value.GetBoolean());
                    break;
                case "soundCheck":
                    _mixer.SoundCheck(cmd.Channel!, cmd.Action!);   // both checked by CommandValidation
                    SyncOutputSelectors();   // a loop on the input 1 channel takes the Pro's hardware mic path off
                    Changed?.Invoke();
                    return null;   // a session is never saved
                case "setSoundCheckRaw":
                    _mixer.SetSoundCheckRaw(cmd.Channel!, cmd.Value.GetBoolean());   // both checked by CommandValidation
                    SyncOutputSelectors();   // a session it starts takes the Pro's hardware mic path off
                    Changed?.Invoke();
                    return null;
                case "setSoundCheckHearMyself":
                    _mixer.SetSoundCheckHearMyself(cmd.Channel!, cmd.Value.GetBoolean());
                    SyncOutputSelectors();
                    Changed?.Invoke();
                    return null;
                case "watchInputMeter":
                    _mixer.WatchInputMeter(cmd.Channel!);
                    return null;   // nothing clients see in state changes
                case "watchDynamics":
                    _mixer.WatchDynamics(cmd.Channel!);
                    return null;   // the levels go out with the meters
                case "setInserts":
                    _mixer.SetInserts(cmd.Channel!, cmd.Inserts!);   // both checked by CommandValidation
                    SyncOutputSelectors();   // software processing moves the Pro's mic between its hardware path and the send
                    break;
                case "setInsertBypass":
                    if (cmd.Channel is null || cmd.InsertId is null) return "setInsertBypass: need 'channel' and 'insertId'";
                    _mixer.SetInsertBypass(cmd.Channel, cmd.InsertId, cmd.Value.GetBoolean());
                    SyncOutputSelectors();   // software processing moves the Pro's mic between its hardware path and the send
                    break;
                case "setInsertOwnBlock":
                    _mixer.SetInsertOwnBlock(cmd.Channel!, cmd.InsertId!, cmd.Value.GetBoolean());   // checked by CommandValidation
                    break;
                case "setInsertWindowsHost":
                    // checked by CommandValidation: a host pins it, "default" clears the pin
                    _mixer.SetInsertWindowsHost(cmd.Channel!, cmd.InsertId!,
                        cmd.Value.GetString() is var host && OpenXLR.Core.Mixing.WindowsPluginHost.IsHost(host) ? host : null);
                    break;
                case "setInsertParam":
                    if (cmd.Channel is null || cmd.InsertId is null || cmd.Symbol is null)
                        return "setInsertParam: need 'channel', 'insertId', and 'symbol'";
                    _mixer.SetInsertParam(cmd.Channel, cmd.InsertId, cmd.Symbol, cmd.Value.GetDouble());
                    break;
                // A mix's EQ (the command names a mix) moves no microphone, so
                // the Pro's direct path stays as it is.
                case "setEq" when cmd.Mix is { } mix:
                    _mixer.SetMixEq(mix, MicEq.Read(cmd.Eq, out _)!);   // checked by CommandValidation
                    break;
                case "setEqEnabled" when cmd.Mix is { } mix:
                    _mixer.SetMixEqEnabled(mix, cmd.Value.GetBoolean());
                    break;
                case "setEqBand" when cmd.Mix is { } mix:
                    _mixer.SetMixEqBand(mix, cmd.Band!.Value, new EqBandChange(cmd.Enabled, cmd.Type, cmd.Frequency, cmd.Gain, cmd.Q));
                    break;
                case "setEq":
                    _mixer.SetEq(cmd.Channel!, MicEq.Read(cmd.Eq, out _)!);   // checked by CommandValidation
                    SyncOutputSelectors();   // software processing moves the Pro's mic between its hardware path and the send
                    break;
                case "loadEqProfile":
                    // A profile's bands with the EQ switched on, as one setEq:
                    // checked again as that, so a microphone that cannot run it says why.
                    return ProfileEq(cmd, EqLimits.Instance, out string? profileError) is { } eq ? Apply(eq, connection) : profileError;
                case "setEqEnabled":
                    _mixer.SetEqEnabled(cmd.Channel!, cmd.Value.GetBoolean());
                    SyncOutputSelectors();   // software processing moves the Pro's mic between its hardware path and the send
                    break;
                case "setEqBand":
                    _mixer.SetEqBand(cmd.Channel!, cmd.Band!.Value, new EqBandChange(cmd.Enabled, cmd.Type, cmd.Frequency, cmd.Gain, cmd.Q));
                    break;
                case "setEqProcessing":
                    _mixer.SetEqProcessing(cmd.Channel!, cmd.Value.GetString()!);   // checked by CommandValidation
                    SyncOutputSelectors();   // software processing moves the Pro's mic between its hardware path and the send
                    break;
                case "setNoiseRemoval":
                    _mixer.SetNoiseRemoval(cmd.Channel!, new MicNoiseChange(cmd.Enabled, cmd.Engine, cmd.Strength));
                    SyncOutputSelectors();   // software processing moves the Pro's mic between its hardware path and the send
                    break;
                case "setVoiceChanger":
                    _mixer.SetVoiceChanger(cmd.Channel!, new MicVoiceChange(cmd.Enabled, cmd.Voice, cmd.Pitch, cmd.Formant));
                    SyncOutputSelectors();   // software processing moves the Pro's mic between its hardware path and the send
                    break;
                case "setCompressor":
                    _mixer.SetCompressor(cmd.Channel!,
                        new MicCompressorChange(cmd.Enabled, cmd.Threshold, cmd.Ratio, cmd.Attack, cmd.Release, cmd.Knee, cmd.Makeup));
                    SyncOutputSelectors();   // software processing moves the Pro's mic between its hardware path and the send
                    break;
                case "setExpander":
                    _mixer.SetExpander(cmd.Channel!,
                        new MicExpanderChange(cmd.Enabled, cmd.Threshold, cmd.Ratio, cmd.Range, cmd.Attack, cmd.Release, cmd.Hold));
                    SyncOutputSelectors();   // software processing moves the Pro's mic between its hardware path and the send
                    break;
                case "setDynamicsProcessing":
                    _mixer.SetDynamicsProcessing(cmd.Channel!, cmd.Value.GetString()!);   // checked by CommandValidation
                    SyncOutputSelectors();   // software processing moves the Pro's mic between its hardware path and the send
                    break;
                case "setMonitorDry":
                    _mixer.SetMonitorDry(cmd.Mix!, cmd.Value.GetBoolean());   // checked by CommandValidation
                    SyncOutputSelectors();   // a dry monitor on the jacks keeps the Pro's hardware path with effects on
                    break;
                case "setMixMaximizer":
                    _mixer.SetMixMaximizer(cmd.Mix!, cmd.Value.GetInt32());   // checked by CommandValidation
                    SyncOutputSelectors();   // a mix the unit builds takes its amount in this sweep's write
                    break;
                case "setDucking":
                case "setDuckingProcessing":
                    // Saved in mixer.json before it applies; a failed save
                    // leaves the setup and both backends as they were.
                    _saves.RunSaved(() =>
                    {
                        DuckingSetup current = _mixer.DuckingSnapshot().Setup;
                        DuckingSetup next = cmd.Cmd == "setDuckingProcessing"
                            ? current with { Processing = cmd.Value.GetString()! }
                            : DuckingChangeOf(cmd).ApplyTo(current);
                        _mixer.SetDuckingSetup(next, settings => settings.Save());
                    });
                    Changed?.Invoke();
                    return null;
                case "setSoundboard":
                    // Turning the board on can create SFX, which saves the
                    // layout under the same gate as every layout command.
                    _saves.RunSaved(() => _mixer.SetSoundboard(cmd.Enabled!.Value, settings => settings.Save()));
                    Changed?.Invoke();
                    return null;
                case "updateClip":
                    _mixer.UpdateClip(cmd.Clip!, new SoundboardClipChange(cmd.Name, cmd.Gain, cmd.Mode, cmd.Loop, cmd.Icon, cmd.Colour, cmd.Page));
                    Changed?.Invoke();
                    return null;   // soundboard.json is saved before this returns; mixer.json is untouched
                case "renameClipPage":
                    _mixer.RenameClipPage(cmd.Page!.Trim(), cmd.Name!);
                    Changed?.Invoke();
                    return null;
                case "deleteClip":
                    _mixer.DeleteClip(cmd.Clip!);
                    Changed?.Invoke();
                    return null;
                case "setClipOrder":
                    _mixer.SetClipOrder(cmd.Clips!);
                    Changed?.Invoke();
                    return null;
                // A press is one line to the player and nothing saved. The
                // meter push sends the state when a clip starts or ends.
                case "playClip":
                    _mixer.PlayClip(cmd.Clip!, cmd.Mode, connection);
                    return null;
                case "releaseClip":
                    _mixer.ReleaseClip(cmd.Clip!, connection);
                    return null;
                case "stopClip":
                    _mixer.StopClip(cmd.Clip!);
                    return null;
                case "stopClips":
                    _mixer.StopClips();
                    return null;
                // An audition is one line to the player too, heard in the
                // monitor mixes only; the meter push sends the state when it
                // starts or ends.
                case "auditionClip":
                    _mixer.AuditionClip(cmd.Clip!);
                    return null;
                case "stopAudition":
                    _mixer.StopAudition();
                    return null;
                case "showInsertUi":
                    if (cmd.Channel is null || cmd.InsertId is null) return "showInsertUi: need 'channel' and 'insertId'";
                    _mixer.ShowInsertUi(cmd.Channel, cmd.InsertId, insert => EditorPolicy.BlockReason(insert.Kind, insert.Plugin));
                    return null;
                default:
                    return $"unknown mixer command '{cmd.Cmd}'";
            }
        }
        catch (Exception ex)
        {
            // Sound Check hand-back can fail after the pause has changed.
            // Keep that intent durable and visible even when cleanup reports an error.
            if (cmd.Cmd is "setMonitorMuted" or "toggleMonitorMuted" or "setMonitorMuteMicrophones" or "toggleOutputMute")
            {
                ScheduleSave();
                Changed?.Invoke();
            }
            return ex.Message;
        }
        Changed?.Invoke();
        ScheduleSave();
        return null;
    }

    /// <summary>
    /// The <c>setEq</c> a <c>loadEqProfile</c> becomes: the profile's bands
    /// on the channel with the EQ switched on. Null, with the reason, when
    /// there is no such profile or the microphone's EQ does not take its
    /// number of bands.
    /// </summary>
    internal static Command? ProfileEq(Command cmd, EqLimits limits, out string? error)
    {
        error = null;
        if (EqProfileStore.Find(cmd.Profile) is not { } profile)
        {
            error = $"loadEqProfile: there is no EQ profile '{CommandValidation.Short(cmd.Profile ?? "")}'";
            return null;
        }
        if (profile.Bands.Count < limits.MinBands || profile.Bands.Count > limits.MaxBands)
        {
            string whose = cmd.Mix is null ? "this microphone's EQ" : "this mix's EQ";
            error = $"loadEqProfile: {profile.Name} has {profile.Bands.Count} bands, and {whose} takes {limits.MinBands} to {limits.MaxBands}";
            return null;
        }
        return new Command
        {
            Cmd = "setEq",
            Channel = cmd.Channel,
            Mix = cmd.Mix,
            Eq = System.Text.Json.JsonSerializer.SerializeToElement(new
            {
                enabled = true,
                gainDb = profile.GainDb,
                bands = profile.Bands.Select(b => new { enabled = b.Enabled, type = b.Type, frequency = b.Frequency, gain = b.Gain, q = b.Q }),
            }),
        };
    }

    /// <summary>Remove current uses and persist them before file-management actions become available.</summary>
    public (int Removed, int Chains, string? Error) RemovePluginInserts(IReadOnlySet<(string Kind, string Plugin)> plugins)
    {
        if (!Ready) return (0, 0, "The audio mixer must be running to remove plugins from its current chains.");
        (int Removed, int Chains, string? Error) result = (0, 0, null);
        try
        {
            _saves.RunSaved(() =>
            {
                if (_stopping.IsCancellationRequested)
                    throw new InvalidOperationException("The mixer is stopping.");
                result = _mixer.RemovePluginInserts(plugins, settings => settings.Save());
            });
        }
        catch (Exception ex)
        {
            Changed?.Invoke();
            return (0, 0, ex.Message);
        }
        Changed?.Invoke();
        return result;
    }

    /// <summary>
    /// The current mixer scene for saving into a profile. With the submixer
    /// off the scene is null and nothing is refused. While a build runs, or
    /// the daemon waits for the audio server, the mixer holds defaults, a
    /// half-built graph or a torn-down one, and a profile saved from it would
    /// lose the user's mix: the save is refused with the sentence mixer
    /// commands get then.
    /// </summary>
    public (OpenXLR.Core.MixerScene? Scene, string? Refused) ExportScene()
    {
        if (_building || WaitingForAudio) return (null, NotBuiltError);
        if (!_mixer.Built) return (null, null);
        OpenXLR.Core.MixerScene scene;
        try { scene = _mixer.ExportScene(); }
        catch (Exception) when (_building || WaitingForAudio || !_mixer.Built) { return (null, NotBuiltError); }
        // A rebuild that started while the scene was read may have emptied
        // part of it before the read ended.
        return _building || WaitingForAudio || !_mixer.Built ? (null, NotBuiltError) : (scene, null);
    }

    /// <summary>Recall a profile's mixer scene. Returns null on success.</summary>
    public string? ApplyScene(OpenXLR.Core.MixerScene scene)
    {
        lock (_sceneGate)
        {
            if (_waitingForAudio)
            {
                // Applied as soon as the graph is built; the latest recall wins.
                _pendingScene = scene;
                return null;
            }
        }
        if (!Ready) return NotBuiltError;
        try { _mixer.ApplyScene(scene); }
        catch (Exception ex) { return ex.Message; }
        SyncOutputSelectors();
        Changed?.Invoke();
        ScheduleSave();
        return null;
    }

    /// <summary>The live values an undo step compares, or null while the mixer is not built.</summary>
    internal Dictionary<SceneKey, object>? ReadSceneValues(IReadOnlyCollection<SceneField> fields, Func<SceneKey, bool> keep)
        => _mixer.Built ? _mixer.ReadSceneValues(fields, keep) : null;

    /// <summary>
    /// Write an undo or redo patch (see <see cref="Mixer.ApplyScenePatch"/>),
    /// then push the hardware paths, the state and the save as a mixer
    /// command does. Null while the mixer is not built or waits for the
    /// audio server, which leaves the step where it is.
    /// </summary>
    internal IReadOnlyList<ScenePatchOutcome>? ApplyScenePatch(IReadOnlyList<ScenePatchEntry> entries)
    {
        if (WaitingForAudio || !Ready) return null;
        IReadOnlyList<ScenePatchOutcome> outcomes;
        try { outcomes = _mixer.ApplyScenePatch(entries); }
        catch (InvalidOperationException) { return null; }
        if (outcomes.Contains(ScenePatchOutcome.Applied))
        {
            SyncOutputSelectors();   // the Pro's hardware mic paths follow the sends and mutes
            Changed?.Invoke();
            ScheduleSave();
        }
        return outcomes;
    }

    /// <summary>The plugin an insert names, for checking a command; a test hands in its own catalogue.</summary>
    internal Func<InsertDefinition, PluginInfo?> FindPlugin { get; set; } = OpenXLR.Core.Mixing.PluginCatalog.Find;

    /// <summary>The name an insert shows, by its chain key and id: its own, its plugin's, or its id; null when it is not in the chain.</summary>
    internal string? InsertName(string key, string id)
        => _mixer.InsertInChain(key, id) is { } insert ? insert.Label ?? FindPlugin(insert)?.Name ?? insert.Id : null;

    /// <summary>The members of the channel's exclusive group, the channel included.</summary>
    internal IReadOnlyList<string> ExclusivePeersOf(string channel) => _mixer.ExclusivePeersOf(channel);

    /// <summary>The members of an exclusive group by id.</summary>
    internal IReadOnlyList<string> ExclusiveGroupMembers(string group) => _mixer.ExclusiveGroupMembers(group);

    /// <summary>The layout as it is now, for naming an undo step.</summary>
    internal MixerConfig LayoutConfig => _mixer.Config;

    private int _sweepCount;
    private string? _resourceWarning;
    private string? _clockNoted;

    /// <summary>
    /// The clock with the driven units' names in place of their node
    /// descriptions, as clients and the journal show it.
    /// </summary>
    private MixerClock? NamedClock(MixerClock? clock)
    {
        if (clock is null) return null;
        ClockDriver? driver = clock.Driver is { } d && _devices.SupportedUnitFor(d.Name) is { } owner
            ? d with { Description = owner.Name, DrivenUnit = owner.Id } : clock.Driver;
        return clock with
        {
            Driver = driver,
            Followers = [.. clock.Followers.Select(f => _devices.SupportedUnitFor(f.Name) is { } unit
                ? f with { Description = unit.Name, DrivenUnit = unit.Id } : f)],
        };
    }

    // One journal line each time the driver or a microphone's resampling
    // changes, a warning while a microphone is resampled.
    private void NoteClock(MixerClock? clock)
    {
        string? line = clock?.Driver is { } driver
            ? $"audio clock: {driver.Name} drives the mixer's graph (priority.driver {driver.PriorityDriver?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unset"})"
              + string.Concat(clock.Followers.Where(f => f.Resampled).Select(f => $"; {f.Name} follows it resampled"))
              + string.Concat(clock.Bridged.Select(b => b.Separate ? $"; {b.Name} runs on its own clock, bridged"
                  : $"; {b.Name} is set to its own clock but runs in the mixer's graph"))
            : null;
        if (line is null || line == _clockNoted) return;
        _clockNoted = line;
        if (clock!.MicResampled) _log.LogWarning("{line}", line);
        else _log.LogInformation("{line}", line);
        Timeline.Record(TimelineKind.Clock, ClockEvent(clock));
    }

    /// <summary>
    /// The clock line for the timeline, by the devices' names as the UI shows
    /// them rather than their node names, which carry a unit's serial.
    /// </summary>
    internal static string ClockEvent(MixerClock clock)
        => clock.Driver is not { } driver ? "no device drives the mixer's graph"
            : $"{driver.Description} drives the mixer's graph"
              + string.Concat(clock.Followers.Where(f => f.Resampled).Select(f => $"; {f.Description} follows it resampled"))
              + string.Concat(clock.Bridged.Select(b => b.Separate ? $"; {b.Description} runs on its own clock, bridged"
                  : $"; {b.Description} is set to its own clock but runs in the mixer's graph"));

    /// <summary>A microphone's interface follows another device's clock, in one sentence, or null.</summary>
    public string? ClockWarning => _mixer.Built ? NamedClock(_mixer.GraphClock)?.Warning() : null;

    /// <summary>Why the hardware input channels are silent although a source is present, or null.</summary>
    public string? InputWarning => _mixer.InputWarning;

    /// <summary>Whether a failed startup build, or a lost graph's rebuild, is being retried.</summary>
    public bool WaitingForAudio { get { lock (_sceneGate) return _waitingForAudio; } }

    /// <summary>Whether the wait is a lost graph's rebuild rather than a startup build the audio server did not answer.</summary>
    public bool RebuildingGraph { get { lock (_sceneGate) return _waitingForAudio && ReferenceEquals(_waitingWarning, RebuildWarning); } }

    private const string WaitingWarning = "The mixer is waiting for the audio server (pipewire-pulse), which did not answer when the daemon started; it is built as soon as the server answers.";
    private const string RebuildWarning = "The mixer is still being built after the audio server (pipewire-pulse) restarted or lost one of its devices; it is back as soon as the server answers.";

    /// <summary>Why the mixer is not built although the submixer is on, or null.</summary>
    public string? GraphWarning { get { lock (_sceneGate) return _waitingForAudio ? _waitingWarning : null; } }

    /// <summary>pipewire-pulse or PipeWire close to its open-file limit, or null.</summary>
    public string? ResourceWarning => Volatile.Read(ref _resourceWarning);

    /// <summary>
    /// Why the mixer settings are not on disk, or null while they are. A
    /// failed write (a full disk, a read-only home) keeps the change pending
    /// and retries with backoff; meanwhile every client sees this in the
    /// state so the user knows the window's changes would not survive a
    /// restart yet.
    /// </summary>
    public string? PersistenceWarning
        => _saves.Error is string err ? $"Mixer settings are not being saved ({err}); retrying." : null;

    private void ScheduleSave() => _saves.Schedule();

    public void Dispose()
    {
        _browserTitles.Dispose();
        _streamSweep?.Dispose();
        _meterPush?.Dispose();
        _saves.Dispose();
        Interlocked.Exchange(ref _graphWatch, null)?.Dispose();
    }
}
