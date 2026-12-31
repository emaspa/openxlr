using OpenXLR.UI.Localization;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia.Threading;

namespace OpenXLR.UI;

public abstract class ViewModelBase : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>Set a field and notify; returns false if unchanged.</summary>
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }
}

/// <summary>
/// Root view model. Applies daemon state pushes to the bound properties and
/// sends user changes back. A guard flag suppresses echo: while applying a push
/// we must not re-send the values we just received.
/// </summary>
public sealed partial class MainViewModel : ViewModelBase
{
    public DaemonRestartViewModel DaemonRestart { get; }
    public UpdatesViewModel Updates { get; } = new();

    /// <summary>The ducking setup the Ducking window edits; reported by every daemon that has it, on any device.</summary>
    public DuckingViewModel Ducking { get; }

    /// <summary>The soundboard the Soundboard window plays; reported by every daemon that has one.</summary>
    public SoundboardViewModel Soundboard { get; }

    /// <summary>The voice changer the Voice changer window sets; reported on every microphone by a daemon that has it.</summary>
    public VoiceChangerViewModel VoiceChanger { get; }

    /// <summary>Hardware mixing on the Wave XLR Pro: the Options choice, the SUBMIXER badge and what the mode turns off.</summary>
    public HardwareMixingViewModel HardwareMixing { get; }

    /// <summary>The LED ring of a unit that has one OpenXLR sets: the LEDs window edits it.</summary>
    public LedRingViewModel LedRing { get; }

    /// <summary>The daemon's undo history, which Ctrl+Z and Ctrl+Shift+Z step through.</summary>
    public HistoryViewModel History { get; }

    private readonly DaemonClient _client;
    private bool _applying;

    public MainViewModel(DaemonClient client) : this(client, new DaemonRestartViewModel()) { }

    internal MainViewModel(DaemonClient client, DaemonRestartViewModel daemonRestart)
    {
        _client = client;
        DaemonRestart = daemonRestart;
        Ducking = new DuckingViewModel(client);
        Soundboard = new SoundboardViewModel(client);
        VoiceChanger = new VoiceChangerViewModel(client);
        HardwareMixing = new HardwareMixingViewModel(client);
        LedRing = new LedRingViewModel(client);
        History = new HistoryViewModel(client.StepHistoryAsync, new HistoryNames(
            id => Channels.FirstOrDefault(c => c.Id == id)?.Name,
            id => Mixes.FirstOrDefault(m => m.Id == id)?.Name,
            id => ExclusiveGroups.FirstOrDefault(g => g.Id == id)?.Name)
        {
            Insert = (chain, id) => (chain switch
            {
                "xlr1" => Inserts,
                "xlr2" => Inserts2,
                _ when chain.StartsWith("mix:", StringComparison.Ordinal) => Mixes.FirstOrDefault(m => m.Id == chain[4..])?.Inserts,
                _ => Channels.FirstOrDefault(c => c.Id == chain)?.Inserts,
            })?.InsertLabel(id),
        });
        LoadMixerView();
        OutputVolumeRange = new VolumeRangeViewModel(() => OutputVolume = Math.Min(OutputVolume, 1));
        OutputVolumeRange.Changed += RequestDesktopVolumeBoost;
        OutputVolumeRange.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(VolumeRangeViewModel.Maximum)) return;
            foreach (var app in Apps) app.PlaybackVolume.ApplyBoost(OutputVolumeRange.Boost);
            foreach (var tab in BrowserTabs) tab.PlaybackVolume.ApplyBoost(OutputVolumeRange.Boost);
        };
        Inserts = new InsertsViewModel(client, "xlr1", 1, "XLR 1");
        Inserts2 = new InsertsViewModel(client, "xlr2", 1, "XLR 2");
        _client.StateReceived += node =>
        {
            // Taken on arrival: the state answers the sends made before it, not the ones the UI makes while it waits.
            long arrived = SliderSync.Now();
            // The client keeps this push's text on this thread just before it raises the event.
            string? json = _client.LastStateJson;
            Dispatcher.UIThread.Post(() => ApplyPush(node, json, arrived));
        };
        _client.ConnectionChanged += up => Dispatcher.UIThread.Post(() => OnConnectionChanged(up));
        _client.PresenceChanged += presence => Dispatcher.UIThread.Post(() => OnPresenceChanged(presence));
        OlderDaemonRunning = _client.Presence == DaemonPresence.OlderDaemon;
        _client.ErrorReceived += msg => Dispatcher.UIThread.Post(() => OnDaemonError(msg));
        _client.NativeEditorRulesChanged += () => Dispatcher.UIThread.Post(() => InsertsViewModel.ReloadAll?.Invoke());
        _client.PluginSetupReceived += setup => Dispatcher.UIThread.Post(() =>
        {
            foreach (InsertsViewModel chain in InsertChains()) chain.ApplyWindowsHostSetup(setup);
        });
        var meters = new MeterUpdates(action => Dispatcher.UIThread.Post(action), ApplyMeters);
        _client.MetersReceived += meters.Publish;
        _client.SoundCheckTakeReceived += take => Dispatcher.UIThread.Post(() =>
        {
            foreach (MicSetupViewModel setup in MicSetups()) setup.ApplyTake(take);
        });
        InsertsViewModel.ReloadAll = () =>
        {
            InsertsViewModel.ForgetCatalogue();
            Inserts.Refetch(); Inserts2.Refetch();
            foreach (MixViewModel mv in Mixes) mv.Inserts.Refetch();
            foreach (ChannelViewModel channel in Channels) channel.Inserts?.Refetch();
        };
    }

    /// <summary>Every insert chain the UI shows: both XLR inputs, each mix and each capture channel that has one.</summary>
    private IEnumerable<InsertsViewModel> InsertChains()
    {
        yield return Inserts;
        yield return Inserts2;
        foreach (MixViewModel mv in Mixes) yield return mv.Inserts;
        foreach (ChannelViewModel channel in Channels)
            if (channel.Inserts is { } chain) yield return chain;
    }

    /// <summary>The connection came up or went down. Gone, the panels grey and the meters fall to zero; back, the next state fills them again.</summary>
    private void OnConnectionChanged(bool up)
    {
        if (up) { _wasConnected = true; DaemonAway = false; }
        else if (_wasConnected) DaemonAway = true;
        DaemonConnected = up;
        DaemonRestart.ConnectionChanged(up);
        if (!up)
        {
            DeviceConnected = false; RefreshBindings(); Status = Localizer.Text("StatusDaemonNotRunning");
            ActiveProfile = null;
            ResetWaveInterfaces();
            ResetBrowserTabs();
            History.Reset();
            ResetAppRouting();
            Soundboard.Reset();
            VoiceChanger.Reset();
            HardwareMixing.Reset();
            LedRing.Reset();
            ApplyHardwareMixingNotes();
            _client.EqProfiles.Reset();
            Inserts.ResetForNewConnection(); Inserts2.ResetForNewConnection();
            foreach (MixViewModel mv in Mixes) mv.Inserts.ResetForNewConnection();
            foreach (ChannelViewModel channel in Channels) channel.Inserts?.ResetForNewConnection();
            foreach (MonitorOutputItem output in MonitorOutputs) output.CancelFeedEdit();
            CancelMonitorSelectionEdit();
            CancelMonitorMicrophoneEdit();
            ZeroMeters();
            _meterFrameLogged = false;
            // The next daemon answers for itself: its own last state, its own banner.
            _appliedState = null;
            StateUnreadable = false;
        }
        else { Inserts.EnsurePluginsLoaded(); Inserts2.EnsurePluginsLoaded(); }
    }

    // --- what the daemon pushes, and what it refuses ---

    /// <summary>The text of the last state push that applied in full on this connection, or null.</summary>
    private string? _appliedState;

    /// <summary>
    /// Apply a state push on the UI thread. A push that throws, as one from a
    /// daemon of another version that changed a field's JSON type would, is
    /// logged and kept out: the last push that applied is put back, so every
    /// control shows the values it showed before, and the version banner
    /// offers the restart. <paramref name="json"/> is the push's text.
    /// </summary>
    private void ApplyPush(JsonNode node, string? json, long arrived)
    {
        try
        {
            Apply(node);
            _appliedState = json ?? node.ToJsonString();
        }
        catch (Exception ex)
        {
            UiErrors.Log("a daemon state could not be applied", ex);
            ApplyLastState();
            if (node is JsonObject state && state["daemonVersion"] is JsonValue version && version.TryGetValue(out string? text))
                DaemonVersion = text;
            StateUnreadable = true;
        }
        SliderSync.StateArrived(arrived);
    }

    /// <summary>
    /// Put the last state that applied back on every control. With
    /// <paramref name="releaseGuards"/> the faders the user just moved take it
    /// too, since the daemon kept their values.
    /// </summary>
    private void ApplyLastState(bool releaseGuards = true)
    {
        if (_appliedState is not { } last) return;
        if (releaseGuards) SliderSync.ReleaseTouchGuards();
        try { Apply(JsonNode.Parse(last)!); }
        catch (Exception ex) { UiErrors.Log("the last daemon state could not be applied again", ex); }
    }

    /// <summary>How long the same refusal stays quiet after it last came: a meter a window keeps asking for is refused every few seconds.</summary>
    internal const long ErrorRepeatQuietMs = 30_000;

    private string? _lastError;
    private long _lastErrorAt;

    /// <summary>
    /// The daemon refused a command, or failed inside it, and said why with an
    /// <c>error</c>. The sentence shows as the main window's notice, and the
    /// controls go back to the daemon's last state: the error carries no
    /// request id, and that state holds the values the daemon kept whichever
    /// control asked. A mixer command's error is followed by a fresh state.
    /// The same sentence again within <see cref="ErrorRepeatQuietMs"/> of the
    /// last is a request a window repeats in the background: it shows no new
    /// notice and leaves a fader the user is moving alone.
    /// </summary>
    private void OnDaemonError(string message)
    {
        long now = SliderSync.Now();
        bool repeat = message == _lastError && now - _lastErrorAt < ErrorRepeatQuietMs;
        _lastError = message;
        _lastErrorAt = now;
        if (repeat) Status = message;
        else ReportError(message);
        ApplyLastState(releaseGuards: !repeat);
    }

    /// <summary>
    /// Say a refused change or a failed command in the main window's notice,
    /// for <see cref="ErrorNoticeHold"/>. Without a connection the header
    /// already says the daemon is not running, and a change that could not be
    /// sent says nothing more. A refusal that is the daemon's standing warning
    /// word for word (a mixer being built again refuses changes with it) is
    /// already on screen and is not shown twice.
    /// </summary>
    private void ReportError(string error)
    {
        Status = error;
        if (DaemonConnected && error != DaemonWarning) ShowNotice(error, ErrorNoticeHold);
    }

    /// <summary>A notice the daemon's warning now says too goes, so the sentence shows once.</summary>
    private void DropNoticeTheWarningRepeats()
    {
        if (string.IsNullOrEmpty(Notice) || Notice != DaemonWarning) return;
        _noticeHold?.Dispose();
        _noticeHold = null;
        Notice = null;
    }

    /// <summary>
    /// The daemon is gone, or its mixer is: every meter falls to zero rather
    /// than holding its last level, Mic setup's and the compressor and
    /// expander windows' included.
    /// </summary>
    private void ZeroMeters()
    {
        var silent = new JsonObject();
        Ducking.ApplyMeters(silent);
        Soundboard.ApplyMeters(silent);
        foreach (ChannelViewModel channel in Channels) { channel.MeterL = 0; channel.MeterR = 0; channel.Dynamics?.DropLevels(); }
        foreach (MixViewModel mix in Mixes) { mix.MeterL = 0; mix.MeterR = 0; mix.MaximizerReduction = 0; }
        foreach (MicSetupViewModel setup in MicSetups()) setup.DropLevel();
    }

    // --- connection / device identity ---

    private bool _daemonConnected;
    public bool DaemonConnected { get => _daemonConnected; private set { if (SetAndRaiseMismatch(ref _daemonConnected, value)) { Raise(nameof(StatusLine)); Raise(nameof(MixerPlaceholder)); Raise(nameof(CanEditLayout)); Raise(nameof(ControlsEnabled)); } } }

    /// <summary>The client's connection came up at least once.</summary>
    private bool _wasConnected;

    private bool _daemonAway;
    /// <summary>
    /// The client lost its connection, or found no daemon it can talk to
    /// before it ever had one. A client that only failed to connect, with no
    /// probe to say why, says nothing about the daemon.
    /// </summary>
    private bool DaemonAway { get => _daemonAway; set { if (Set(ref _daemonAway, value)) Raise(nameof(ControlsEnabled)); } }

    /// <summary>
    /// Whether the input, headphone and monitor sections and the mixer take
    /// input. False while the daemon is away, until the UI connects again:
    /// the controls grey out, since nothing they send would arrive.
    /// </summary>
    public bool ControlsEnabled => DaemonConnected || !DaemonAway;

    /// <summary>What the client's probe found: a daemon it cannot reach greys the controls too, before any connection.</summary>
    private void OnPresenceChanged(DaemonPresence presence)
    {
        OlderDaemonRunning = presence == DaemonPresence.OlderDaemon;
        if (presence != DaemonPresence.Reachable && !DaemonConnected) DaemonAway = true;
    }

    private bool _olderDaemonRunning;
    /// <summary>
    /// The control socket did not answer and the loopback port of the releases
    /// before it did: a daemon from before the update, which only a restart
    /// replaces. A daemon of this release that is restarting is not one.
    /// </summary>
    public bool OlderDaemonRunning
    {
        get => _olderDaemonRunning;
        private set { if (SetAndRaiseMismatch(ref _olderDaemonRunning, value)) { Raise(nameof(StatusLine)); Raise(nameof(MixerPlaceholder)); } }
    }

    /// <summary>What the empty SUBMIXER tile says: the reasons differ.</summary>
    public string MixerPlaceholder => !DaemonConnected
        ? OlderDaemonRunning ? Localizer.Text("OlderDaemonRunningSentence") : Localizer.Text("DaemonNotRunningSentence")
        : MixerWaiting ? MixerRebuilding ? Localizer.Text("MixerRebuildingAfterAudioServer") : Localizer.Text("MixerWaitingForAudioServer")
        : Localizer.Text("SubmixerIsOffTurnItOnInOptions");

    private bool _mixerWaiting;
    /// <summary>
    /// The submixer is on, but its graph is not built: the audio server did
    /// not answer when the daemon built it, or the graph was lost and is
    /// being built again.
    /// </summary>
    public bool MixerWaiting { get => _mixerWaiting; private set { if (Set(ref _mixerWaiting, value)) Raise(nameof(MixerPlaceholder)); } }

    private bool _mixerRebuilding;
    /// <summary>
    /// The wait is a rebuild: the audio server restarted, or lost one of the
    /// mixer's devices, under a built graph. False from an older daemon.
    /// </summary>
    public bool MixerRebuilding { get => _mixerRebuilding; private set { if (Set(ref _mixerRebuilding, value)) Raise(nameof(MixerPlaceholder)); } }

    private bool _deviceConnected;
    /// <summary>The primary interface is driven; the header's LED says this and nothing else.</summary>
    public bool DeviceConnected { get => _deviceConnected; private set { if (Set(ref _deviceConnected, value)) Raise(nameof(StatusLine)); } }

    private string _deviceName = "none";
    public string DeviceName { get => _deviceName; private set { if (Set(ref _deviceName, value)) Raise(nameof(StatusLine)); } }

    private string _status = Localizer.Text("Connecting");
    public string Status { get => _status; private set { if (Set(ref _status, value)) Raise(nameof(StatusLine)); } }

    public string StatusLine => !DaemonConnected ? OlderDaemonRunning ? Localizer.Text("OlderDaemonRunning") : Localizer.Text("DaemonNotRunning")
        : DeviceConnected ? DeviceName
        : Localizer.Text("NoDevice");

    // --- the main window's notice ---

    /// <summary>How long the main window says a glitch was marked.</summary>
    public static readonly TimeSpan GlitchNoticeHold = TimeSpan.FromSeconds(4);

    /// <summary>How long the main window says what the daemon refused or why a command failed.</summary>
    public static readonly TimeSpan ErrorNoticeHold = TimeSpan.FromSeconds(8);

    /// <summary>Starts the notice's hold and calls back when it ends; tests run it by hand.</summary>
    internal Func<TimeSpan, Action, IDisposable> StartNoticeHold { get; set; } =
        (after, elapsed) => DispatcherTimer.RunOnce(elapsed, after);

    private IDisposable? _noticeHold;
    private string? _notice;

    /// <summary>
    /// The sentence the main window shows above the sections for a few
    /// seconds: a glitch just marked, or why not, and what the daemon refused
    /// or failed to do. Null once its hold ends.
    /// </summary>
    public string? Notice { get => _notice; private set => Set(ref _notice, value); }

    /// <summary>
    /// Mark a glitch on the daemon's timeline, from Options or Ctrl+G. The
    /// sentence it returns says it was marked, at what time, or why not, and
    /// the main window shows it for <see cref="GlitchNoticeHold"/>.
    /// </summary>
    public async Task<string> MarkGlitchAsync()
    {
        string at = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        string? error = await _client.MarkGlitchAsync();
        string text = error is null ? Localizer.Format("GlitchMarkedAt", at) : Localizer.Format("GlitchNotMarked", error);
        ShowNotice(text);
        return text;
    }

    /// <summary>
    /// Show a sentence above the sections for <paramref name="hold"/>, by
    /// default <see cref="GlitchNoticeHold"/>: Ctrl+G's, a desktop key's or
    /// the daemon's refusal. A newer sentence replaces the one showing. On the UI thread.
    /// </summary>
    public void ShowNotice(string text, TimeSpan? hold = null)
    {
        _noticeHold?.Dispose();
        Notice = text;
        _noticeHold = StartNoticeHold(hold ?? GlitchNoticeHold, () => Notice = null);
    }

    // --- hardware controls ---

    private bool _gainLocked;
    public bool GainLocked
    {
        get => _gainLocked;
        set { if (Set(ref _gainLocked, value) && !_applying) _ = _client.SetControlAsync("gainLock", value); }
    }

    private int _gainMaxDb = 80;
    /// <summary>The top of the gain sliders: the device's highest gain.</summary>
    public int GainMaxDb { get => _gainMaxDb; private set => Set(ref _gainMaxDb, value); }

    private int _gainDb;
    public int GainDb
    {
        get => _gainDb;
        set
        {
            if (Set(ref _gainDb, value) && !_applying)
            {
                int v = value;
                SliderSync.Touch("gain");
                SliderSync.Send("gain", () => _ = _client.SetControlAsync("gain", v));
            }
            Raise(nameof(GainText));
        }
    }
    public string GainText => $"{_gainDb} dB";

    // What the connected device can do, from the daemon's capabilities block;
    // the layout hides what a device does not have. Defaults keep the full
    // Pro layout until a state push says otherwise.
    private bool _hasXlr2 = true;
    public bool HasXlr2 { get => _hasXlr2; set => Set(ref _hasXlr2, value); }
    private bool _hasHp2 = true;
    public bool HasHp2 { get => _hasHp2; set { if (Set(ref _hasHp2, value)) Raise(nameof(ShowsLineOutLevel)); } }

    /// <summary>
    /// Line Out's level, under Phones 2 in the headphone grid: a unit with
    /// output routing (the Wave XLR Pro), whose second jack column it shares.
    /// </summary>
    public bool ShowsLineOutLevel => _capOutputRouting && _hasHp2;
    private bool _capLowCut = true;
    public bool CapLowCut { get => _capLowCut; set => Set(ref _capLowCut, value); }
    private bool _capExpander = true;
    public bool CapExpander { get => _capExpander; set => Set(ref _capExpander, value); }
    private bool _capVoiceTune = true;
    public bool CapVoiceTune { get => _capVoiceTune; set => Set(ref _capVoiceTune, value); }
    private bool _capPhantom = true;
    public bool CapPhantom { get => _capPhantom; set => Set(ref _capPhantom, value); }
    private bool _capClipGuard = true;
    public bool CapClipGuard { get => _capClipGuard; set => Set(ref _capClipGuard, value); }
    private bool _capCompressor = true;
    public bool CapCompressor { get => _capCompressor; set => Set(ref _capCompressor, value); }
    private bool _capCrossfade = true;
    public bool CapCrossfade { get => _capCrossfade; set => Set(ref _capCrossfade, value); }
    private bool _capLowImpedance = true;
    public bool CapLowImpedance { get => _capLowImpedance; set => Set(ref _capLowImpedance, value); }
    private bool _capAuxInput = true;
    public bool CapAuxInput { get => _capAuxInput; set { if (Set(ref _capAuxInput, value)) RefreshGainReadouts(); } }
    private bool _capLineInput;
    /// <summary>The interface has an analog Line In with a gain of its own (the Wave XLR Pro).</summary>
    public bool CapLineInput { get => _capLineInput; set { if (Set(ref _capLineInput, value)) RefreshGainReadouts(); } }

    private bool _unitXlrJacks = true;
    /// <summary>The interface's inputs are XLR jacks; false on a Wave:3 or Wave:1, whose input is its built-in capsule.</summary>
    public bool UnitXlrJacks { get => _unitXlrJacks; set => Set(ref _unitXlrJacks, value); }

    private bool _capOutputRouting = true;
    public bool CapOutputRouting { get => _capOutputRouting; set { if (Set(ref _capOutputRouting, value)) Raise(nameof(ShowsLineOutLevel)); } }

    private bool _capPhysicalControls = true;
    public bool CapPhysicalControls { get => _capPhysicalControls; set => Set(ref _capPhysicalControls, value); }

    // Interfaces without settings memory (Wave XLR, the first XLR Dock)
    // get their last settings back on connect and can be reset to the
    // firmware defaults; devices that keep their own settings need neither.
    private bool _capRetainsSettings = true;
    public bool CapRetainsSettings { get => _capRetainsSettings; set => Set(ref _capRetainsSettings, value); }

    private bool _capBuiltInDefaults;
    /// <summary>OpenXLR ships a baseline for this model, so a device with its own memory can still be reset.</summary>
    public bool CapBuiltInDefaults { get => _capBuiltInDefaults; set { if (Set(ref _capBuiltInDefaults, value)) Raise(nameof(ResetDescription)); } }

    /// <summary>What the reset button does on this device, for its tooltip and confirmation.</summary>
    public string ResetDescription => CapRetainsSettings
        ? Localizer.Text("ResetToBaselineDescription")
        : Localizer.Text("ResetToFirmwareDescription");

    private bool _showResetDefaults;
    public bool ShowResetDefaults { get => _showResetDefaults; private set => Set(ref _showResetDefaults, value); }

    // A unit whose microphone stalls under its own playback (the Wave:3
    // MK.2) can be reset on USB to bring it back.
    private bool _showRecoverCapture;
    public bool ShowRecoverCapture { get => _showRecoverCapture; private set => Set(ref _showRecoverCapture, value); }

    // The daemon's sentence about a unit driven differently from the usual
    // (an XLR Dock taking a control through its config block), or empty.
    private string _deviceNote = "";
    public string DeviceNote { get => _deviceNote; private set { if (Set(ref _deviceNote, value)) Raise(nameof(ShowInterfaceCard)); } }
    // The firmware version the unit reports, or empty where the daemon does not read it.
    private string _deviceFirmware = "";
    public string DeviceFirmware
    {
        get => _deviceFirmware;
        private set { if (Set(ref _deviceFirmware, value)) { Raise(nameof(FirmwareText)); Raise(nameof(ShowInterfaceCard)); } }
    }
    public string FirmwareText => DeviceFirmware.Length > 0 ? Localizer.Format("DeviceFirmware", DeviceFirmware) : "";
    public bool ShowInterfaceCard => ShowResetDefaults || ShowRecoverCapture || DeviceNote.Length > 0 || DeviceFirmware.Length > 0 || ShowWaveInterfaces;

    // The daemon-side gain lock cannot stop a physical dial, so it only
    // shows for devices without one.
    private bool _showGainLock;
    public bool ShowGainLock { get => _showGainLock; private set => Set(ref _showGainLock, value); }

    // Software ClipGuard (host-side limiter) for devices without the
    // hardware one.
    private bool _softClipGuard;
    public bool SoftClipGuard
    {
        get => _softClipGuard;
        set { if (Set(ref _softClipGuard, value) && !_applying) _ = _client.SetSoftClipGuardAsync(value); }
    }

    private bool _showSoftClipGuard;
    public bool ShowSoftClipGuard { get => _showSoftClipGuard; private set { if (Set(ref _showSoftClipGuard, value)) Raise(nameof(ShowSoftwareControls)); } }

    /// <summary>XLR 1's software low cut or ClipGuard applies, so the INPUTS panel has a row for them.</summary>
    public bool ShowSoftwareControls => _showSoftLowCut || _showSoftClipGuard;

    private bool _softClipGuardAvailable = true;
    public bool SoftClipGuardAvailable
    {
        get => _softClipGuardAvailable;
        private set { if (Set(ref _softClipGuardAvailable, value)) Raise(nameof(SoftClipGuardTip)); }
    }

    private string? _softClipGuardError;
    public string? SoftClipGuardError
    {
        get => _softClipGuardError;
        private set { if (Set(ref _softClipGuardError, value)) Raise(nameof(SoftClipGuardTip)); }
    }

    public string SoftClipGuardTip => SoftClipGuardAvailable
        ? Localizer.Text("SoftClipGuardTip")
        : SoftClipGuardError ?? Localizer.Text("SoftClipGuardUnavailable");

    // Latency compensation across mixes, a mixer setting the daemon saves.
    private bool _compensateMixLatency;
    public bool CompensateMixLatency
    {
        get => _compensateMixLatency;
        set { if (Set(ref _compensateMixLatency, value) && !_applying) _ = _client.SetMixLatencyCompensationAsync(value); }
    }

    private string? _mixLatencyError;
    public string? MixLatencyError { get => _mixLatencyError; private set => Set(ref _mixLatencyError, value); }

    // Software low cut (host-side high-pass) for devices without the
    // hardware filter; state lives in the mixer, not the device.
    private int _softLowCutHz;
    public int SoftLowCutHz
    {
        get => _softLowCutHz;
        private set
        {
            if (Set(ref _softLowCutHz, value))
            {
                Raise(nameof(SoftLowCutText));
                Raise(nameof(SoftLowCutOn));
            }
        }
    }
    public string SoftLowCutText => _softLowCutHz == 0 ? Localizer.Text("LowCutOff") : Localizer.Format("LowCutFrequency", _softLowCutHz);

    private bool _showSoftLowCut;
    public bool ShowSoftLowCut { get => _showSoftLowCut; private set { if (Set(ref _showSoftLowCut, value)) Raise(nameof(ShowSoftwareControls)); } }

    public bool SoftLowCutOn => _softLowCutHz > 0;

    public void CycleSoftLowCut()
        => _ = _client.SetLowCutHzAsync(_softLowCutHz switch { 0 => 80, 80 => 120, _ => 0 });

    private bool _mute;
    public bool Mute { get => _mute; set { if (Set(ref _mute, value) && !_applying) _ = _client.SetControlAsync("mute", value); } }

    private bool _lowCut;
    public bool LowCut { get => _lowCut; set { if (Set(ref _lowCut, value) && !_applying) _ = _client.SetControlAsync("lowCut", value); } }

    private bool _expander;
    public bool Expander { get => _expander; set { if (Set(ref _expander, value) && !_applying) _ = _client.SetControlAsync("expander", value); } }

    private bool _voiceTune;
    public bool VoiceTune { get => _voiceTune; set { if (Set(ref _voiceTune, value) && !_applying) _ = _client.SetControlAsync("voiceTune", value); } }

    private int _voiceTuneStrength;
    public int VoiceTuneStrength
    {
        get => _voiceTuneStrength;
        set
        {
            if (Set(ref _voiceTuneStrength, value) && !_applying)
            {
                int v = value;
                SliderSync.Touch("vts");
                SliderSync.Send("vts", () => _ = _client.SetControlAsync("voiceTuneStrength", v));
            }
            Raise(nameof(VoiceTuneStrengthText));
        }
    }
    public string VoiceTuneStrengthText => $"{_voiceTuneStrength}%";

    private int _voiceTuneStrength2;
    public int VoiceTuneStrength2
    {
        get => _voiceTuneStrength2;
        set
        {
            if (Set(ref _voiceTuneStrength2, value) && !_applying)
            {
                int v = value;
                SliderSync.Touch("vts2");
                SliderSync.Send("vts2", () => _ = _client.SetControlAsync("voiceTuneStrength2", v));
            }
            Raise(nameof(VoiceTuneStrength2Text));
        }
    }
    public string VoiceTuneStrength2Text => $"{_voiceTuneStrength2}%";

    // Crossfade: the hardware's zero-latency direct-monitor blend, 0 = only
    // the mic side, 200 = only PC playback, 100 = centre.
    private int _crossfade;
    public int Crossfade
    {
        get => _crossfade;
        set
        {
            if (Set(ref _crossfade, value) && !_applying)
            {
                int v = value;
                SliderSync.Touch("xfade");
                SliderSync.Send("xfade", () => _ = _client.SetControlAsync("crossfade", v));
            }
            Raise(nameof(CrossfadeText));
        }
    }
    public string CrossfadeText => CrossfadeLabel(_crossfade);

    /// <summary>The blend's readout: centre, or how far it leans to the mic or the PC side.</summary>
    internal static string CrossfadeLabel(int crossfade) => crossfade == 100 ? Localizer.Text("CrossfadeCentre")
        : crossfade < 100 ? Localizer.Format("CrossfadeMic", 100 - crossfade) : Localizer.Format("CrossfadePc", crossfade - 100);

    private bool _lowImpedance;
    public bool LowImpedance { get => _lowImpedance; set { if (Set(ref _lowImpedance, value) && !_applying) _ = _client.SetControlAsync("lowImpedance", value); } }

    private double _hpVolumeDb;
    public double HpVolumeDb
    {
        get => _hpVolumeDb;
        set
        {
            if (Set(ref _hpVolumeDb, value) && !_applying)
            {
                double v = value;
                SliderSync.Touch("hp");
                SliderSync.Send("hp", () => _ = _client.SetControlAsync("hpVolumeDb", v));
            }
            Raise(nameof(HpText));
            Raise(nameof(HpPercent));
        }
    }
    public string HpText => $"{HpPercent:0}%";

    /// <summary>
    /// The hardware register is an attenuator in -0.25 dB steps (0 dB = full
    /// output, -60 dB = floor). Shown as 0..100% linear in dB, which is how a
    /// volume knob is expected to feel.
    /// </summary>
    public double HpPercent
    {
        get => HeadphonePercent(_hpVolumeDb);
        set => HpVolumeDb = -60.0 + Math.Clamp(value, 0, 100) * 0.6;
    }

    private double _hp2VolumeDb;
    public double Hp2VolumeDb
    {
        get => _hp2VolumeDb;
        set
        {
            if (Set(ref _hp2VolumeDb, value) && !_applying)
            {
                double v = value;
                SliderSync.Touch("hp2");
                SliderSync.Send("hp2", () => _ = _client.SetControlAsync("hp2VolumeDb", v));
            }
            Raise(nameof(Hp2Text));
            Raise(nameof(Hp2Percent));
        }
    }
    public string Hp2Text => $"{Hp2Percent:0}%";

    /// <summary>A headphone level in dB as the slider shows it, 0 to 100% linear in dB.</summary>
    internal static double HeadphonePercent(double db) => (60.0 + db) / 60.0 * 100.0;

    public double Hp2Percent
    {
        get => HeadphonePercent(_hp2VolumeDb);
        set => Hp2VolumeDb = -60.0 + Math.Clamp(value, 0, 100) * 0.6;
    }

    private double _lineOutLevelDb;
    /// <summary>The Wave XLR Pro's Line Out level: the same attenuator and scale as a headphone jack.</summary>
    public double LineOutLevelDb
    {
        get => _lineOutLevelDb;
        set
        {
            if (Set(ref _lineOutLevelDb, value) && !_applying)
            {
                double v = value;
                SliderSync.Touch("lineout");
                SliderSync.Send("lineout", () => _ = _client.SetControlAsync("lineOutLevelDb", v));
            }
            Raise(nameof(LineOutText));
            Raise(nameof(LineOutPercent));
        }
    }
    public string LineOutText => $"{LineOutPercent:0}%";

    public double LineOutPercent
    {
        get => HeadphonePercent(_lineOutLevelDb);
        set => LineOutLevelDb = -60.0 + Math.Clamp(value, 0, 100) * 0.6;
    }

    // --- second XLR input ---

    private int _gain2Db;
    public int Gain2Db
    {
        get => _gain2Db;
        set
        {
            if (Set(ref _gain2Db, value) && !_applying)
            {
                int v = value;
                SliderSync.Touch("gain2");
                SliderSync.Send("gain2", () => _ = _client.SetControlAsync("gain2", v));
            }
            Raise(nameof(Gain2Text));
        }
    }
    public string Gain2Text => $"{_gain2Db} dB";

    private bool _mute2;
    public bool Mute2 { get => _mute2; set { if (Set(ref _mute2, value) && !_applying) _ = _client.SetControlAsync("mute2", value); } }

    private bool _lowCut2;
    public bool LowCut2 { get => _lowCut2; set { if (Set(ref _lowCut2, value) && !_applying) _ = _client.SetControlAsync("lowCut2", value); } }

    private bool _expander2;
    public bool Expander2 { get => _expander2; set { if (Set(ref _expander2, value) && !_applying) _ = _client.SetControlAsync("expander2", value); } }

    private bool _voiceTune2;
    public bool VoiceTune2 { get => _voiceTune2; set { if (Set(ref _voiceTune2, value) && !_applying) _ = _client.SetControlAsync("voiceTune2", value); } }

    private bool _phantom2;
    public bool Phantom2 { get => _phantom2; set { if (Set(ref _phantom2, value) && !_applying) _ = _client.SetControlAsync("phantom2", value); } }

    private bool _clipGuard2;
    public bool ClipGuard2 { get => _clipGuard2; set { if (Set(ref _clipGuard2, value) && !_applying) _ = _client.SetControlAsync("clipGuard2", value); } }

    private bool _compressor2;
    public bool Compressor2 { get => _compressor2; set { if (Set(ref _compressor2, value) && !_applying) _ = _client.SetControlAsync("compressor2", value); } }

    // Pro-only DSP, confirmed against the logged capture of 2026-08-25.
    private bool _phantom;
    public bool Phantom { get => _phantom; set { if (Set(ref _phantom, value) && !_applying) _ = _client.SetControlAsync("phantom", value); } }

    // The device holds the input muted for ~13 s around every 48V change and
    // unmutes it itself; the daemon stamps these while that hold is active,
    // and the mute buttons disable so nobody fights the firmware.
    private bool _phantomSettling;
    public bool PhantomSettling { get => _phantomSettling; set { if (Set(ref _phantomSettling, value)) Raise(nameof(MuteLabel)); } }
    private bool _phantomSettling2;
    public bool PhantomSettling2 { get => _phantomSettling2; set { if (Set(ref _phantomSettling2, value)) Raise(nameof(Mute2Label)); } }

    private int _phantomSettleSeconds;
    public int PhantomSettleSeconds { get => _phantomSettleSeconds; set { if (Set(ref _phantomSettleSeconds, value)) Raise(nameof(MuteLabel)); } }
    private int _phantomSettleSeconds2;
    public int PhantomSettleSeconds2 { get => _phantomSettleSeconds2; set { if (Set(ref _phantomSettleSeconds2, value)) Raise(nameof(Mute2Label)); } }

    // Whether the unit reports a microphone plugged in: the Wave XLR MK.2's
    // status block from firmware 1.0.15; null on every other unit.
    private bool? _micConnected;
    public bool? MicConnected { get => _micConnected; set { if (Set(ref _micConnected, value)) Raise(nameof(MicMissing)); } }

    /// <summary>The unit reports that no microphone is plugged in; false where it reports nothing.</summary>
    public bool MicMissing => _micConnected == false;

    // The mute button counts the hold down while the firmware settles 48V.
    public string MuteLabel => PhantomSettling ? $"48V {PhantomSettleSeconds}s" : Localizer.Text("Mute");
    public string Mute2Label => PhantomSettling2 ? $"48V {PhantomSettleSeconds2}s" : Localizer.Text("Mute");

    private bool _clipGuard;
    public bool ClipGuard { get => _clipGuard; set { if (Set(ref _clipGuard, value) && !_applying) _ = _client.SetControlAsync("clipGuard", value); } }

    private bool _compressor;
    public bool Compressor { get => _compressor; set { if (Set(ref _compressor, value) && !_applying) _ = _client.SetControlAsync("compressor", value); } }

    // Physical output routing: which jacks carry the hardware monitor bus.
    private bool _outHp1;
    public bool OutHp1 { get => _outHp1; set { if (Set(ref _outHp1, value) && !_applying) _ = _client.SetControlAsync("outHp1", value); } }

    private bool _outHp2;
    public bool OutHp2 { get => _outHp2; set { if (Set(ref _outHp2, value) && !_applying) _ = _client.SetControlAsync("outHp2", value); } }

    private bool _outUsbAux;
    public bool OutUsbAux { get => _outUsbAux; set { if (Set(ref _outUsbAux, value) && !_applying) _ = _client.SetControlAsync("outUsbAux", value); } }

    private bool _outLineOut;
    public bool OutLineOut { get => _outLineOut; set { if (Set(ref _outLineOut, value) && !_applying) _ = _client.SetControlAsync("outLineOut", value); } }

    private bool _hpMixMicDirect;
    /// <summary>
    /// The Wave XLR Pro carries its first input straight to its headphone
    /// jacks (its zero-latency direct path), as the device reports it. The
    /// daemon drives the path; the UI only reads it, to mark the carrying
    /// channel's volume.
    /// </summary>
    public bool HpMixMicDirect { get => _hpMixMicDirect; private set => Set(ref _hpMixMicDirect, value); }

    private bool _hpMixMic2Direct;
    /// <summary>The same for the Pro's second input, XLR 2.</summary>
    public bool HpMixMic2Direct { get => _hpMixMic2Direct; private set => Set(ref _hpMixMic2Direct, value); }

    // USB Aux input stage.
    private double _auxLevelDb;
    public double AuxLevelDb
    {
        get => _auxLevelDb;
        set
        {
            if (Set(ref _auxLevelDb, value))
            {
                Raise(nameof(AuxLevelText));
                RefreshGainReadouts();
                if (!_applying)
                {
                    var v = value;
                    SliderSync.Touch("aux");
                    SliderSync.Send("aux", () => _ = _client.SetControlAsync("auxLevelDb", v));
                }
            }
        }
    }
    public string AuxLevelText => $"{_auxLevelDb:0} dB";

    private bool _auxLevelLock;
    public bool AuxLevelLock { get => _auxLevelLock; set { if (Set(ref _auxLevelLock, value) && !_applying) _ = _client.SetControlAsync("auxLevelLock", value); } }

    // --- mixer ---

    public ObservableCollection<ChannelViewModel> Channels { get; } = [];
    /// <summary>Capture inputs in layout order, for their blocks in the classic INPUTS panel.</summary>
    public ObservableCollection<ChannelViewModel> CaptureInputs { get; } = [];
    public ObservableCollection<MixViewModel> Mixes { get; } = [];

    /// <summary>Running audio-capable apps (the main card shows these).</summary>
    public ObservableCollection<AppStreamViewModel> ActiveApps { get; } = [];

    /// <summary>True when the registry holds anything (enables Manage).</summary>
    public bool HasApps => Apps.Count > 0;

    /// <summary>Pre-register an installed app with a channel (Manage dialog).</summary>
    public void AddApp(string identity, string label, string channel)
        => _ = _client.AssignAppAsync(identity, channel, label);

    // --- device selection (any sink/source, real or virtual) ---

    public ObservableCollection<AudioDeviceItem> Outputs { get; } = [];

    /// <summary>All capture devices, virtual included (for the Options pickers).</summary>
    public ObservableCollection<AudioDeviceItem> Inputs { get; } = [];

    /// <summary>
    /// Sinks the Monitor mix can play on, multi-selectable: everything except
    /// OpenXLR's own nodes (routing the monitor into its own mixer is a
    /// feedback loop).
    /// </summary>
    public ObservableCollection<MonitorOutputItem> MonitorOutputs { get; } = [];

    /// <summary>Dropdown button text: the selected outputs, or a placeholder.</summary>
    public string MonitorSummary
    {
        get
        {
            var picked = MonitorOutputs.Where(o => o.IsSelected).Select(o => o.Label).ToList();
            return picked.Count == 0 ? Localizer.Text("MonitorNotRouted")
                 : picked.Count <= 2 ? string.Join(" + ", picked)
                 : Localizer.Format("MonitorOutputsMore", picked[0], picked.Count - 1);
        }
    }

    private void OnMonitorSelectionChanged()
    {
        Raise(nameof(MonitorSummary));
        if (_applying) return;
        // The daemon's order first, so the output the desktop volume drives
        // stays first, then what was just ticked.
        var ticked = MonitorOutputs.Where(o => o.IsSelected).Select(o => o.Name).ToHashSet();
        List<string> previous = _pendingMonitorSelection ?? _monitorSelection;
        var names = previous.Where(ticked.Contains)
            .Concat(MonitorOutputs.Where(o => o.IsSelected && !previous.Contains(o.Name)).Select(o => o.Name))
            .ToList();
        _pendingMonitorSelection = names;
        _ = SubmitMonitorSelectionAsync(names, ++_monitorSelectionVersion);
    }

    private async Task SubmitMonitorSelectionAsync(List<string> names, long version)
    {
        string? error = await _client.SetMonitorOutputsAsync(names);
        if (version != _monitorSelectionVersion) return;
        _pendingMonitorSelection = null;
        if (error is null) return;
        RestoreReportedMonitorSelection();
        ReportError(error);
    }

    private void RestoreReportedMonitorSelection()
    {
        bool applying = _applying;
        _applying = true;
        try { ApplyDevices(_reportedMonitorDevices, _reportedMonitorMixer); }
        finally { _applying = applying; }
    }

    internal void CancelMonitorSelectionEdit()
    {
        _monitorSelectionVersion++;
        bool pending = _pendingMonitorSelection is not null;
        _pendingMonitorSelection = null;
        if (pending) RestoreReportedMonitorSelection();
    }

    // The monitor outputs as the daemon last reported them, in its order.
    private List<string> _monitorSelection = [];
    private List<string>? _pendingMonitorSelection;
    private long _monitorSelectionVersion;
    private JsonNode? _reportedMonitorDevices, _reportedMonitorMixer;
    // Device descriptions seen this session, to name a selected output while it is missing.
    private readonly Dictionary<string, string> _outputLabels = [];

    /// <summary>Enforced defaults as reported by the daemon (for the Options window).</summary>
    public string? EnforcedDefaultSink { get; private set; }
    public string? EnforcedDefaultSource { get; private set; }

    /// <summary>Mirrors the ui.json preference; MainWindow consults it on close.</summary>
    public bool MinimizeToTray { get; set; } = UiSettings.Load().MinimizeToTray;


    public VolumeRangeViewModel OutputVolumeRange { get; }

    /// <summary>
    /// Raised when a monitor range is changed in the window and the desktop
    /// owns the range (Plasma). Nobody listens on other desktops, where each
    /// control keeps its own range.
    /// </summary>
    internal event Action<bool>? DesktopVolumeBoostRequested;
    private bool? _desktopVolumeBoost;
    private string? _volumeRangeError;
    public string? VolumeRangeError { get => _volumeRangeError; internal set { if (Set(ref _volumeRangeError, value)) Raise(nameof(HasVolumeRangeError)); } }
    public bool HasVolumeRangeError => !string.IsNullOrEmpty(VolumeRangeError);

    /// <summary>The desktop's range, applied to MONITOR and every monitor mix.</summary>
    internal void ApplyDesktopVolumeBoost(bool boost)
    {
        _desktopVolumeBoost = boost;
        OutputVolumeRange.Apply(boost);
        foreach (var mix in Mixes.Where(m => m.IsMonitor)) mix.VolumeRange.Apply(boost);
    }

    private void RequestDesktopVolumeBoost(bool boost)
    {
        if (DesktopVolumeBoostRequested is not { } request) return;
        ApplyDesktopVolumeBoost(boost);
        request(boost);
    }

    private MixViewModel CreateMix(JsonNode node)
    {
        var mix = new MixViewModel(_client, node["id"]!.GetValue<string>(), node["name"]!.GetValue<string>())
            { Kind = node["kind"]?.GetValue<string>() ?? "monitor" };
        if (mix.IsMonitor && _desktopVolumeBoost is bool boost) mix.VolumeRange.Apply(boost);
        mix.VolumeRange.Changed += boost => { if (!mix.Detached && mix.IsMonitor) RequestDesktopVolumeBoost(boost); };
        return mix;
    }

    private double _outputVolume;
    public double OutputVolume
    {
        get => _outputVolume;
        set
        {
            OutputVolumeRange.Include(value);
            // The daemon refuses the shared volume while its first output is
            // locked. The slider is disabled then, and a value the range
            // coerces (the desktop can close the boost range) is not sent:
            // the next state brings the held level back.
            if (Set(ref _outputVolume, value) && !_applying && !MonitorVolumeLocked)
            {
                double v = value;
                SliderSync.Touch("outvol");
                SliderSync.SendInOrder("outvol", () => _ = _client.SetOutputVolumeAsync(v));
            }
            Raise(nameof(OutputVolumeText));
        }
    }
    public string OutputVolumeText => $"{_outputVolume * 100:0}%";

    private bool _outputVolumeLockReported;
    public bool OutputVolumeLockReported
    {
        get => _outputVolumeLockReported;
        private set => Set(ref _outputVolumeLockReported, value);
    }

    private bool _outputVolumeLocked;
    public bool OutputVolumeLocked
    {
        get => _outputVolumeLocked;
        private set => Set(ref _outputVolumeLocked, value);
    }

    private bool _monitorVolumeLocked;
    public bool MonitorVolumeLocked
    {
        get => _monitorVolumeLocked;
        private set => Set(ref _monitorVolumeLocked, value);
    }

    private string? _outputVolumeLockNote;
    public string? OutputVolumeLockNote
    {
        get => _outputVolumeLockNote;
        private set => Set(ref _outputVolumeLockNote, value);
    }

    private bool _outputVolumeLockBusy;
    public bool OutputVolumeLockBusy
    {
        get => _outputVolumeLockBusy;
        private set => Set(ref _outputVolumeLockBusy, value);
    }

    private string? _outputVolumeLockError;
    public string? OutputVolumeLockError
    {
        get => _outputVolumeLockError;
        private set => Set(ref _outputVolumeLockError, value);
    }

    public async Task SetOutputVolumeLockAsync(bool value)
    {
        if (OutputVolumeLockBusy || !OutputVolumeLockReported || !CanEditLayout || value == OutputVolumeLocked) return;
        OutputVolumeLockBusy = true;
        OutputVolumeLockError = null;
        try { OutputVolumeLockError = await _client.SetOutputVolumeLockAsync(value); }
        finally { OutputVolumeLockBusy = false; }
    }

    private void ApplyOutputVolumeLock(JsonNode? mixer)
    {
        OutputVolumeLockReported = mixer is JsonObject obj && obj.ContainsKey("outputVolumeLock");
        JsonNode? held = mixer?["outputVolumeLock"];
        OutputVolumeLocked = held is not null;
        MonitorVolumeLocked = mixer?["monitorVolumeLocked"]?.GetValue<bool>() ?? false;
        if (held?["device"]?.GetValue<string>() is { } device && held["volume"]?.GetValue<double>() is { } volume)
        {
            string label = Outputs.FirstOrDefault(output => output.Name == device)?.Description ?? device;
            bool suspended = mixer?["outputVolumeLockSuspended"]?.GetValue<bool>() ?? false;
            OutputVolumeLockNote = suspended
                ? Localizer.Format("OutputVolumeLockSuspended", label, volume * 100)
                : Localizer.Format("OutputVolumeLockHolding", label, volume * 100);
        }
        else OutputVolumeLockNote = null;
    }

    private bool _monitorMuted;
    /// <summary>Monitoring is paused; the optional microphone pause leaves saved sends and mutes unchanged.</summary>
    public bool MonitorMuted
    {
        get => _monitorMuted;
        set { if (Set(ref _monitorMuted, value) && !_applying) _ = _client.SetMonitorMutedAsync(value); }
    }

    private bool _monitorMuteMicrophones;
    private bool _reportedMonitorMuteMicrophones;
    private bool? _pendingMonitorMuteMicrophones;
    private long _monitorMicrophoneEditVersion;
    /// <summary>Also pause microphone sends while monitoring is paused; the daemon saves this opt-in.</summary>
    public bool MonitorMuteMicrophones
    {
        get => _monitorMuteMicrophones;
        set
        {
            if (!Set(ref _monitorMuteMicrophones, value) || _applying) return;
            MonitorMicrophoneError = null;
            _pendingMonitorMuteMicrophones = value;
            _ = SubmitMonitorMicrophoneEditAsync(value, ++_monitorMicrophoneEditVersion);
        }
    }

    private async Task SubmitMonitorMicrophoneEditAsync(bool value, long version)
    {
        string? error = await _client.SetMonitorMuteMicrophonesAsync(value);
        if (version != _monitorMicrophoneEditVersion) return;
        MonitorMicrophoneError = error;
        if (error is not null)
        {
            Set(ref _monitorMuteMicrophones, _reportedMonitorMuteMicrophones, nameof(MonitorMuteMicrophones));
            ReportError(error);
        }
        _pendingMonitorMuteMicrophones = null;
    }

    private void CancelMonitorMicrophoneEdit()
    {
        _monitorMicrophoneEditVersion++;
        _pendingMonitorMuteMicrophones = null;
        MonitorMicrophoneError = null;
        Set(ref _monitorMuteMicrophones, _reportedMonitorMuteMicrophones, nameof(MonitorMuteMicrophones));
    }

    private string? _monitorMicrophoneError;
    public string? MonitorMicrophoneError
    {
        get => _monitorMicrophoneError;
        private set { if (Set(ref _monitorMicrophoneError, value)) Raise(nameof(MonitorMicrophoneNote)); }
    }

    private bool _microphonePausePending;
    /// <summary>The daemon has not confirmed the microphone sends' requested audio state.</summary>
    public bool MicrophonePausePending
    {
        get => _microphonePausePending;
        private set { if (Set(ref _microphonePausePending, value)) Raise(nameof(MonitorMicrophoneNote)); }
    }
    public string? MonitorMicrophoneNote => MonitorMicrophoneError
        ?? (MicrophonePausePending ? Localizer.Text("MicrophonePausePendingNote") : null);

    private bool _hasMixer;
    public bool HasMixer { get => _hasMixer; private set { if (Set(ref _hasMixer, value)) { Raise(nameof(MixerPlaceholder)); Raise(nameof(CanEditLayout)); Raise(nameof(ShowApplications)); } } }

    /// <summary>The layout editor needs a live daemon with a built graph.</summary>
    public bool CanEditLayout => DaemonConnected && HasMixer;

    private bool _renamedSinceStart;
    /// <summary>
    /// A virtual microphone was renamed while the daemon runs. Other apps
    /// keep listing the old device name until the daemon restarts.
    /// </summary>
    public bool RenamedSinceStart { get => _renamedSinceStart; private set => Set(ref _renamedSinceStart, value); }

    private string _layoutWarning = "";
    /// <summary>pipewire-pulse or PipeWire near its open-file limit, or empty; shown in the layout editor.</summary>
    public string LayoutWarning { get => _layoutWarning; private set => Set(ref _layoutWarning, value); }

    // --- layout editing: the daemon answers after the new layout is saved ---

    public Task<string?> CreateCaptureChannel(string name, string source, int pair, int? monoChannel = null)
        => Edit(_client.CreateCaptureChannelAsync(name, source, pair, monoChannel));
    public Task<string?> CreateChannel(string name, string? icon = null) => Edit(_client.CreateChannelAsync(name, icon));
    public Task<string?> RenameChannel(string id, string name) => Edit(_client.RenameChannelAsync(id, name));
    public Task<string?> DeleteChannel(string id) => Edit(_client.DeleteChannelAsync(id));
    public Task<string?> CreateMix(string name, string kind = "virtualMic", string? icon = null) => Edit(_client.CreateMixAsync(name, kind, icon));
    public Task<string?> RenameMix(string id, string name) => Edit(_client.RenameMixAsync(id, name));
    public Task<string?> DeleteMix(string id) => Edit(_client.DeleteMixAsync(id));

    /// <summary>The exclusive groups in the last state, for the groups editor.</summary>
    public IReadOnlyList<ExclusiveGroupItem> ExclusiveGroups { get; private set; } = [];
    public Task<string?> SetExclusiveGroup(string? id, string name, IReadOnlyList<string> channels)
        => Edit(_client.SetExclusiveGroupAsync(id, name, channels));
    public Task<string?> DeleteExclusiveGroup(string id) => Edit(_client.DeleteExclusiveGroupAsync(id));

    /// <summary>Move one editable channel or mix one step; the whole order is sent.</summary>
    public Task<string?> MoveChannel(string id, int delta) => Reorder(id, delta, isMix: false);
    public Task<string?> MoveMix(string id, int delta) => Reorder(id, delta, isMix: true);

    /// <summary>
    /// Put one editable channel or mix before or after another, as a drag in
    /// the window does, and send the whole order with <c>setLayoutOrder</c>.
    /// Hidden channels keep their place in the list.
    /// </summary>
    public Task<string?> PlaceInLayoutOrder(string source, string target, bool after, bool isMix)
    {
        List<string> channels = [.. Channels.Where(c => c.IsEditable).Select(c => c.Id)];
        List<string> mixes = [.. Mixes.Where(m => m.IsEditable).Select(m => m.Id)];
        List<string> list = isMix ? mixes : channels;
        if (source == target || !list.Contains(source) || !list.Contains(target)) return Task.FromResult<string?>(null);
        List<string> before = [.. list];
        list.Remove(source);
        list.Insert(list.IndexOf(target) + (after ? 1 : 0), source);
        if (list.SequenceEqual(before)) return Task.FromResult<string?>(null);
        return Edit(_client.SetLayoutOrderAsync(channels, mixes));
    }

    private Task<string?> Reorder(string id, int delta, bool isMix)
    {
        List<string> channels = [.. Channels.Where(c => c.IsEditable).Select(c => c.Id)];
        List<string> mixes = [.. Mixes.Where(m => m.IsEditable).Select(m => m.Id)];
        List<string> list = isMix ? mixes : channels;
        int from = list.IndexOf(id), to = from + delta;
        if (from < 0 || to < 0 || to >= list.Count) return Task.FromResult<string?>(null);
        (list[from], list[to]) = (list[to], list[from]);
        return Edit(_client.SetLayoutOrderAsync(channels, mixes));
    }

    private async Task<string?> Edit(Task<string?> result)
    {
        string? error = await result;
        if (error is not null) Status = error;
        return error;
    }

    private bool SetAndRaiseMismatch(ref bool field, bool value)
    {
        bool changed = Set(ref field, value);
        if (changed) { Raise(nameof(DaemonVersionMismatch)); Raise(nameof(DaemonVersionNote)); }
        return changed;
    }

    private string? _daemonVersion;
    /// <summary>The running daemon's version, or null for one older than 0.1.13.</summary>
    public string? DaemonVersion
    {
        get => _daemonVersion;
        private set { if (Set(ref _daemonVersion, value)) { Raise(nameof(DaemonVersionMismatch)); Raise(nameof(DaemonVersionNote)); } }
    }

    /// <summary>
    /// True when the banner offers a restart: the daemon is not the same build
    /// as this UI, since a package upgrade leaves the old daemon running and
    /// the controls it offers are those of the old version, or the daemon is
    /// one from before the control socket and this UI cannot connect to it.
    /// </summary>
    public bool DaemonVersionMismatch => DaemonConnected
        ? StateUnreadable || (DaemonVersion ?? "") != AppVersion.Current
        : OlderDaemonRunning;

    public string DaemonVersionNote =>
        !DaemonConnected && OlderDaemonRunning
            ? Localizer.Format("OlderDaemonCannotConnectNote", AppVersion.Current)
        : DaemonVersion is null
            ? Localizer.Format("DaemonOlderVersionNote", AppVersion.Current)
        : StateUnreadable
            ? Localizer.Format("DaemonStateUnreadableNote", DaemonVersion, AppVersion.Current)
            : Localizer.Format("DaemonVersionNote", DaemonVersion, AppVersion.Current);

    private bool _stateUnreadable;
    /// <summary>
    /// A state push from this connection's daemon could not be applied, so
    /// the controls show the last one that could. The version banner then
    /// offers the restart, whatever version the daemon reports, until the
    /// connection goes.
    /// </summary>
    public bool StateUnreadable { get => _stateUnreadable; private set => SetAndRaiseMismatch(ref _stateUnreadable, value); }

    private string _daemonWarning = "";
    /// <summary>A condition the daemon wants the user to see (settings not being saved), or empty.</summary>
    public string DaemonWarning { get => _daemonWarning; private set => Set(ref _daemonWarning, value); }

    private bool _cardProfileProblem;
    /// <summary>The driven unit's audio card has no microphone input; the warning then offers the manual section.</summary>
    public bool CardProfileProblem { get => _cardProfileProblem; private set => Set(ref _cardProfileProblem, value); }

    private AudioClock? _clock;
    /// <summary>The node that drives the mixer's graph and the devices that follow it, or null.</summary>
    internal AudioClock? Clock { get => _clock; private set => Set(ref _clock, value); }

    private bool _clockProblem;
    /// <summary>A microphone's interface follows another device's clock; the warning then offers the manual section.</summary>
    public bool ClockProblem { get => _clockProblem; private set => Set(ref _clockProblem, value); }

    /// <summary>Apply a state push from the daemon without echoing it back.</summary>
    private void Apply(JsonNode node)
    {
        _applying = true;
        // Everything inside the try: a push that throws must not leave the
        // UI applying, which would keep every later change from being sent.
        try
        {
            _client.EqProfiles.Apply(node);
            DaemonWarning = node["warning"]?.GetValue<string>() ?? "";
            DropNoticeTheWarningRepeats();
            CardProfileProblem = node["cardProfile"]?["problem"] is JsonValue problem && problem.TryGetValue(out string? text) && text.Length > 0;
            Clock = AudioClock.From(node["mixer"]);
            // A card without a microphone input is the bigger problem and keeps its own button.
            ClockProblem = !CardProfileProblem && Clock is { MicResampled: true };
            ApplyClockChoice(node["mixer"]);
            MixerWaiting = node["mixerWaiting"]?.GetValue<bool>() ?? false;
            MixerRebuilding = MixerWaiting && (node["mixerRebuilding"]?.GetValue<bool>() ?? false);
            DaemonConnected = true;
            DaemonVersion = node["daemonVersion"]?.GetValue<string>();
            DeviceConnected = node["connected"]?.GetValue<bool>() ?? false;
            if (node["device"] is JsonNode dev)
            {
                DeviceName = $"{dev["vendor"]?.GetValue<string>()} {dev["model"]?.GetValue<string>()}".Trim();
                DeviceNote = dev["note"]?.GetValue<string>() ?? "";
                DeviceFirmware = dev["firmware"]?.GetValue<string>() ?? "";
            }
            else { DeviceNote = ""; DeviceFirmware = ""; }

            if (node["capabilities"] is JsonNode caps)
            {
                bool Cap(string k) => caps[k]?.GetValue<bool>() ?? false;
                HasXlr2 = (caps["xlrInputs"]?.GetValue<int>() ?? 1) > 1;
                HasHp2 = (caps["hpOutputs"]?.GetValue<int>() ?? 1) > 1;
                // Before the state below, so a slider the new range shortens
                // is coerced while the state is being applied and sends nothing.
                GainMaxDb = caps["gainMaxDb"]?.GetValue<int>() ?? 80;
                // A daemon from before the Line In cap held it to the unit's gain range.
                LineInGainMaxDb = caps["lineInGainMaxDb"]?.GetValue<int>() is int lineMax and > 0 ? lineMax : GainMaxDb;
                CapLowCut = Cap("lowCut");
                CapExpander = Cap("expander");
                CapVoiceTune = Cap("voiceTune");
                CapPhantom = Cap("phantom");
                CapClipGuard = Cap("clipGuard");
                CapCompressor = Cap("compressor");
                CapCrossfade = Cap("crossfade");
                CapLowImpedance = Cap("lowImpedance");
                CapAuxInput = Cap("auxInput");
                CapLineInput = Cap("lineInput");
                UnitXlrJacks = caps["xlrJacks"]?.GetValue<bool>() ?? true;
                CapOutputRouting = Cap("outputRouting");
                CapPhysicalControls = Cap("physicalControls");
                CapRetainsSettings = caps["retainsSettings"]?.GetValue<bool>() ?? true;
                CapBuiltInDefaults = caps["builtInDefaults"]?.GetValue<bool>() ?? false;
                _capCaptureRecovery = caps["captureRecovery"]?.GetValue<bool>() ?? false;
            }

            // Read outside the state block, so a unit that left takes it with it.
            MicConnected = node["state"]?["micConnected"]?.GetValue<bool>();
            if (node["state"] is JsonNode s)
            {
                if (!SliderSync.RecentlyTouched("gain")) GainDb = s["gainDb"]?.GetValue<int>() ?? 0;
                GainLocked = s["gainLocked"]?.GetValue<bool>() ?? false;
                Mute = s["mute"]?.GetValue<bool>() ?? false;
                LowCut = s["lowCut"]?.GetValue<bool>() ?? false;
                Expander = s["expander"]?.GetValue<bool>() ?? false;
                VoiceTune = s["voiceTune"]?.GetValue<bool>() ?? false;
                LowImpedance = s["lowImpedance"]?.GetValue<bool>() ?? false;
                if (!SliderSync.RecentlyTouched("vts")) VoiceTuneStrength = s["voiceTuneStrength"]?.GetValue<int>() ?? 0;
                if (!SliderSync.RecentlyTouched("vts2")) VoiceTuneStrength2 = s["voiceTuneStrength2"]?.GetValue<int>() ?? 0;
                if (!SliderSync.RecentlyTouched("xfade")) Crossfade = s["crossfade"]?.GetValue<int>() ?? 0;
                if (!SliderSync.RecentlyTouched("hp")) HpVolumeDb = s["hpVolumeDb"]?.GetValue<double>() ?? 0;
                if (!SliderSync.RecentlyTouched("hp2")) Hp2VolumeDb = s["hp2VolumeDb"]?.GetValue<double>() ?? 0;
                if (!SliderSync.RecentlyTouched("lineout")) LineOutLevelDb = s["lineOutLevelDb"]?.GetValue<double>() ?? 0;
                Phantom = s["phantom"]?.GetValue<bool>() ?? false;
                PhantomSettling = s["phantomSettling"]?.GetValue<bool>() ?? false;
                PhantomSettling2 = s["phantomSettling2"]?.GetValue<bool>() ?? false;
                PhantomSettleSeconds = s["phantomSettleSeconds"]?.GetValue<int>() ?? 0;
                PhantomSettleSeconds2 = s["phantomSettleSeconds2"]?.GetValue<int>() ?? 0;
                ClipGuard = s["clipGuard"]?.GetValue<bool>() ?? false;
                Compressor = s["compressor"]?.GetValue<bool>() ?? false;
                if (!SliderSync.RecentlyTouched("gain2")) Gain2Db = s["gain2Db"]?.GetValue<int>() ?? 0;
                Mute2 = s["mute2"]?.GetValue<bool>() ?? false;
                LowCut2 = s["lowCut2"]?.GetValue<bool>() ?? false;
                Expander2 = s["expander2"]?.GetValue<bool>() ?? false;
                VoiceTune2 = s["voiceTune2"]?.GetValue<bool>() ?? false;
                Phantom2 = s["phantom2"]?.GetValue<bool>() ?? false;
                ClipGuard2 = s["clipGuard2"]?.GetValue<bool>() ?? false;
                Compressor2 = s["compressor2"]?.GetValue<bool>() ?? false;
                OutHp1 = s["outHp1"]?.GetValue<bool>() ?? false;
                OutHp2 = s["outHp2"]?.GetValue<bool>() ?? false;
                OutUsbAux = s["outUsbAux"]?.GetValue<bool>() ?? false;
                OutLineOut = s["outLineOut"]?.GetValue<bool>() ?? false;
                if (!SliderSync.RecentlyTouched("aux")) AuxLevelDb = s["auxLevelDb"]?.GetValue<double>() ?? 0;
                AuxLevelLock = s["auxLevelLock"]?.GetValue<bool>() ?? false;
                if (!SliderSync.RecentlyTouched("line")) LineInGainDb = s["lineInGainDb"]?.GetValue<int>() ?? 0;
                LineInLevelLock = s["lineInLevelLock"]?.GetValue<bool>() ?? false;
            }

            LedRing.Apply(DeviceConnected && node["capabilities"]?["ledRing"] is JsonValue ledRing && ledRing.TryGetValue(out bool hasLeds) && hasLeds,
                node["state"]?["led"],
                DeviceConnected && node["capabilities"]?["muteLight"] is JsonValue muteLight && muteLight.TryGetValue(out bool hasLight) && hasLight);

            ApplyRawCapture(DeviceConnected ? node["capabilities"] : null, node["state"]);
            // Read outside the state block, so a unit that left takes its path with it.
            HpMixMicDirect = node["state"]?["hpMixMicDirect"]?.GetValue<bool>() ?? false;
            HpMixMic2Direct = node["state"]?["hpMixMic2Direct"]?.GetValue<bool>() ?? false;

            ApplyDetected(node["detected"]);
            ApplyProfiles(node["profiles"]);
            ActiveProfile = node["activeProfile"]?.GetValue<string>();
            ApplyRecallOnConnect(node["recallOnConnect"]);
            ApplyDevices(node["devices"], node["mixer"]);
            ApplyWaveInterfaces(node["waveInterfaces"]);
            ApplyMixer(node["mixer"]);
            // No graph, no meters: a lost graph's last frame would otherwise stay on every meter.
            if (node["mixer"] is not JsonObject) ZeroMeters();
            ApplyStreams(node["mixer"]);
            ApplyBrowserTabs(node["mixer"]);
            ApplyAppRouting(node["mixer"]);
            Ducking.Apply(node["ducking"], node["mixer"]);
            History.Apply(node["history"]);
            Soundboard.Apply(node["mixer"]?["soundboard"], Channels, node["mixer"] is JsonObject);
            HardwareMixing.Apply(node["mixer"],
                node["capabilities"]?["hardwareMixing"] is JsonValue hardwareMixing && hardwareMixing.TryGetValue(out bool canMix) && canMix);
            ApplyHardwareMixingNotes();
            VoiceChanger.Apply(node["mixer"]?["channels"]);
            // The daemon says whether XLR 1's signal has a hardware low cut and
            // ClipGuard in front of it; an older daemon leaves the window to
            // work it out from the interface's capabilities.
            JsonNode? mixerNode = node["mixer"];
            ShowSoftLowCut = HasMixer && (mixerNode?["softLowCutApplicable"]?.GetValue<bool>() ?? (DeviceConnected && !CapLowCut));
            ShowSoftClipGuard = HasMixer && (mixerNode?["softClipGuardApplicable"]?.GetValue<bool>() ?? (DeviceConnected && !CapClipGuard));
            ShowGainLock = DeviceConnected && !CapPhysicalControls;
            ShowResetDefaults = DeviceConnected && (!CapRetainsSettings || CapBuiltInDefaults);
            ShowRecoverCapture = DeviceConnected && HasMixer && _capCaptureRecovery;
            Raise(nameof(ResetDescription));
            Raise(nameof(ShowInterfaceCard));
            RefreshBindings();
            Raise(nameof(StatusLine));
            Status = DeviceConnected ? Localizer.Text("StatusReady") : Localizer.Text("StatusNoDevice");
        }
        finally { _applying = false; }
        StateApplied?.Invoke();
    }

    /// <summary>Attached supported interfaces; a picker shows when there are two.</summary>
    public ObservableCollection<DetectedDeviceItem> DetectedDevices { get; } = [];

    private bool _hasMultipleDevices;
    public bool HasMultipleDevices { get => _hasMultipleDevices; set { if (Set(ref _hasMultipleDevices, value)) Raise(nameof(ShowDeviceStatus)); } }

    private string _activeDeviceName = "";
    public string ActiveDeviceName { get => _activeDeviceName; set => Set(ref _activeDeviceName, value); }

    /// <summary>
    /// Explicit pick from the device menu. Only a click reaches this, never a
    /// binding, so a list rebuild can no longer switch devices on its own.
    /// </summary>
    public void SelectDevice(DetectedDeviceItem device)
    {
        if (!device.Active) _ = _client.SetActiveDeviceAsync(device.UsbId);
    }

    private void ApplyDetected(JsonNode? detected)
    {
        var items = (detected as JsonArray)?.Select(n => new DetectedDeviceItem(
            n?["usbId"]?.GetValue<string>() ?? "",
            n?["name"]?.GetValue<string>() ?? "",
            n?["active"]?.GetValue<bool>() ?? false)).ToList() ?? [];
        if (!items.SequenceEqual(DetectedDevices))
        {
            DetectedDevices.Clear();
            foreach (DetectedDeviceItem d in items) DetectedDevices.Add(d);
        }
        HasMultipleDevices = items.Count > 1;
        ActiveDeviceName = DetectedDevices.FirstOrDefault(d => d.Active)?.Name ?? Localizer.Text("SelectDevice");
    }

    /// <summary>Saved profile names from the daemon, newest list wins.</summary>
    public ObservableCollection<string> Profiles { get; } = [];

    private string? _activeProfile;
    /// <summary>The active device's last successfully recalled or saved profile, as reported by the daemon.</summary>
    public string? ActiveProfile { get => _activeProfile; private set => Set(ref _activeProfile, value); }

    private void ApplyProfiles(JsonNode? profiles)
    {
        var names = (profiles as JsonArray)?.Select(n => n?.GetValue<string>())
            .Where(n => n is not null).Cast<string>().ToList() ?? [];
        if (names.SequenceEqual(Profiles)) return;
        Profiles.Clear();
        foreach (string n in names) Profiles.Add(n);
    }

    /// <summary>
    /// The "no profile" entry of the recall picker, in parentheses, which
    /// cannot occur in a profile name, so the entry never stands for one in
    /// any language. An interface without settings memory gets its last
    /// settings back in that case, so the entry says so there.
    /// </summary>
    public static string NoRecall => "(" + Localizer.Text("RecallNoProfile") + ")";
    public static string LastSettings => "(" + Localizer.Text("RecallLastSettings") + ")";

    private string NoRecallLabel => CapRetainsSettings ? NoRecall : LastSettings;
    private static bool IsNoRecall(string value) => value.StartsWith('(');

    /// <summary>Recall picker entries: the "no profile" entry then every saved profile.</summary>
    public ObservableCollection<string> RecallChoices { get; } = [NoRecall];

    private string _recallChoice = NoRecall;

    /// <summary>
    /// The profile the daemon recalls when this device connects. Set by the
    /// picker (which sends the command) and by state pushes (silently).
    /// </summary>
    public string RecallOnConnectChoice
    {
        get => _recallChoice;
        set
        {
            if (value is null || !Set(ref _recallChoice, value) || _applying) return;
            _ = _client.SetRecallOnConnectAsync(IsNoRecall(value) ? null : value);
        }
    }

    private void ApplyRecallOnConnect(JsonNode? recall)
    {
        var choices = new List<string> { NoRecallLabel };
        choices.AddRange(Profiles);
        if (!choices.SequenceEqual(RecallChoices))
        {
            RecallChoices.Clear();
            foreach (string c in choices) RecallChoices.Add(c);
            _recallChoice = "";   // the combo lost its selection with the items; force the re-set below
        }
        string want = recall?.GetValue<string>() is string r && Profiles.Contains(r) ? r : NoRecallLabel;
        RecallOnConnectChoice = want;
    }

    /// <summary>Write the firmware defaults back to an interface without settings memory.</summary>
    public void ResetDevice() => _ = _client.ResetDeviceAsync();

    private bool _capCaptureRecovery;

    /// <summary>Take the mixes off the unit's own output, reset it on USB and put them back once its microphone records.</summary>
    public void RecoverCapture() => _ = _client.RecoverCaptureAsync();

    public void SaveProfile(string name)
    {
        SliderSync.FlushPending();
        _ = _client.SaveProfileAsync(name);
    }

    public void LoadProfile(string name)
    {
        SliderSync.FlushPending();
        SliderSync.ReleaseTouchGuards();
        _ = _client.LoadProfileAsync(name);
    }
    public void DeleteProfile(string name) => _ = _client.DeleteProfileAsync(name);

    /// <summary>Undo, or with <paramref name="redo"/> redo, the newest step; what it did shows beside the header's pair.</summary>
    public Task StepHistoryAsync(bool redo) => History.RunAsync(redo);

    /// <summary>Raised after a daemon state push has been applied (UI thread).</summary>
    public event Action? StateApplied;

    /// <summary>
    /// Refresh the output/input pickers. The lists are rebuilt only when the set
    /// of devices actually changes, so an open dropdown is not disturbed by the
    /// state pushes that arrive on every fader move.
    /// </summary>
    private void ApplyDevices(JsonNode? devices, JsonNode? mixer)
    {
        // Retain the latest report for a rejected selection, without copying
        // the state or guessing the feed of an output that was missing.
        _reportedMonitorDevices = devices;
        _reportedMonitorMixer = mixer;
        if (devices is not JsonArray arr) { Outputs.Clear(); Inputs.Clear(); return; }

        var sinks = new List<AudioDeviceItem>();
        var sources = new List<AudioDeviceItem>();
        foreach (JsonNode? d in arr)
        {
            if (d is null) continue;
            string? name = d["name"]?.GetValue<string>();
            if (string.IsNullOrEmpty(name)) continue;
            string desc = d["description"]?.GetValue<string>() ?? name;
            bool own = d["isOwn"]?.GetValue<bool>() ?? false;
            bool physical = d["isPhysical"]?.GetValue<bool>() ?? false;
            int? channels = d["channels"] is JsonValue c && c.TryGetValue(out int n) && n > 0 ? n : null;
            string? positions = d["positions"] is JsonArray p && p.Count > 0
                ? string.Join(',', p.Select(x => x is JsonValue v && v.TryGetValue(out string? s) ? s.Replace(",", "") : "")) : null;
            string? driven = d["drivenUnit"] is JsonValue u && u.TryGetValue(out string? unit) ? unit : null;
            var item = new AudioDeviceItem(name, desc, own, physical, channels, positions, driven);
            (IsSink(d["kind"]) ? sinks : sources).Add(item);
        }
        // Output commands identify sinks by exact name. A transient duplicate
        // must not place the same output row in the collection twice.
        sinks = sinks.DistinctBy(sink => sink.Name, StringComparer.Ordinal).ToList();
        Replace(Outputs, sinks);
        Replace(Inputs, sources);

        _monitorSelection = (mixer?["monitorOutputs"] as JsonArray)?.Select(n => n?.GetValue<string>())
            .Where(n => n is not null).Select(n => n!).Distinct().ToList() ?? [];
        List<string> selection = _pendingMonitorSelection ?? _monitorSelection;
        var current = new HashSet<string>(selection);
        foreach (AudioDeviceItem s in sinks) _outputLabels[s.Name] = s.Label;

        // A selected output whose device is unplugged, asleep or not yet
        // probed stays in the list, ticked and named as missing. The daemon
        // keeps it selected and routes to it again when it returns; a list
        // without it would send a selection that drops it at the next tick.
        var wanted = sinks.Where(s => !s.IsOwn).Select(s => (s.Name, s.Label, Present: true)).ToList();
        // Its name is the one seen this session, else the one the daemon
        // remembers from before, else what its node name says.
        var remembered = mixer?["monitorOutputLabels"] as JsonObject;
        foreach (string name in selection.Where(n => !sinks.Any(s => s.Name == n)))
            wanted.Add((name, Localizer.Format("MonitorOutputMissing", _outputLabels.GetValueOrDefault(name)
                ?? (remembered?[name] is JsonValue label && label.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text) ? text : null)
                ?? NodeNames.Readable(name)), false));

        // Rebuild the multi-select list only when membership changed, so open
        // dropdowns and checkbox states survive routine pushes. A row is the
        // output's by name alone: unplugged or back, it is the same row, so a
        // feed edit still waiting keeps its answer, error included.
        if (!wanted.Select(w => w.Name).SequenceEqual(MonitorOutputs.Select(m => m.Name)))
        {
            var items = wanted.Select(w => MonitorOutputs.FirstOrDefault(output => output.Name == w.Name)
                ?? new MonitorOutputItem(w.Name, w.Label, OnMonitorSelectionChanged, OnMonitorFeedChanged,
                    w.Present, ReportError, OnMonitorIdleReleaseChanged)).ToList();
            // Adding or losing another device must not cancel this output's
            // pending feed edit or replace its open picker rows.
            foreach (MonitorOutputItem output in MonitorOutputs.Where(output => !items.Contains(output))) output.CancelFeedEdit();
            for (int i = 0; i < items.Count; i++)
            {
                int existing = MonitorOutputs.IndexOf(items[i]);
                if (existing < 0) MonitorOutputs.Insert(i, items[i]);
                else if (existing != i) MonitorOutputs.Move(existing, i);
            }
            while (MonitorOutputs.Count > items.Count) MonitorOutputs.RemoveAt(MonitorOutputs.Count - 1);
        }
        for (int i = 0; i < wanted.Count; i++)
        {
            MonitorOutputs[i].SyncLabel(wanted[i].Label);
            MonitorOutputs[i].SyncPresent(wanted[i].Present);
        }

        EnforcedDefaultSink = mixer?["enforcedDefaultSink"]?.GetValue<string>();
        EnforcedDefaultSource = mixer?["enforcedDefaultSource"]?.GetValue<string>();

        if (mixer?["monitorVolumeLocked"]?.GetValue<bool>() == true || !SliderSync.RecentlyTouched("outvol"))
            OutputVolume = mixer?["outputVolume"]?.GetValue<double>() ?? 0;

        foreach (MonitorOutputItem item in MonitorOutputs) item.Sync(current.Contains(item.Name));

        var allMixes = (mixer?["mixes"] as JsonArray)?.Where(m => m is not null).ToList() ?? [];
        var mixOptions = allMixes.Select(m => new MixOption(m!["id"]!.GetValue<string>(),
            m["name"]?.GetValue<string>() ?? m["id"]!.GetValue<string>())).ToList();
        var monitors = allMixes.Where(m => m!["kind"]?.GetValue<string>() == "monitor"
            || m["kind"] is null && m["id"]?.GetValue<string>() is "monitor" or "monitor2")
            .Select(m => m!["id"]!.GetValue<string>()).ToList();
        string? primaryMonitor = mixer?["defaultMonitorMix"]?.GetValue<string>();
        if (!monitors.Contains(primaryMonitor ?? ""))
            primaryMonitor = monitors.FirstOrDefault(); // Older daemons use layout order for the implicit feed.
        var feeds = mixer?["monitorFeeds"] as JsonObject;
        // An older daemon sends no list: every output stays linked there.
        HashSet<string> idleRelease = [.. (mixer?["monitorIdleRelease"] as JsonArray ?? [])
            .Select(n => n is JsonValue v && v.TryGetValue(out string? name) ? name : null).OfType<string>()];
        DefaultMonitorMix = primaryMonitor ?? "monitor";
        foreach (MonitorOutputItem item in MonitorOutputs)
        {
            item.SyncIdleRelease(idleRelease.Contains(item.Name));
            var included = (feeds?[item.Name]?.GetValue<string>()?.Split('+',
                StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? []).ToHashSet(StringComparer.Ordinal);
            string feed = string.Join('+', mixOptions.Where(m => included.Contains(m.Id)).Select(m => m.Id));
            item.SyncFeed(mixOptions, feed.Length > 0 ? feed : primaryMonitor);
        }
        Raise(nameof(MonitorSummary));
    }

    /// <summary>"Monitor A" and "Monitor B" read "Monitor A+B"; names without a shared first word are joined whole.</summary>
    internal static string SummedName(IEnumerable<string> names)
    {
        List<string> list = [.. names];
        string[] firstWords = [.. list.Select(n => n.Split(' ', 2)[0])];
        if (list.Count > 1 && firstWords.Distinct().Count() == 1 && list.All(n => n.Contains(' ')))
            return firstWords[0] + " " + string.Join("+", list.Select(n => n.Split(' ', 2)[1]));
        return string.Join("+", list);
    }

    /// <summary>The daemon's implicit monitor feed; old daemons use their first monitor.</summary>
    public string DefaultMonitorMix { get; private set; } = "monitor";

    private Task<string?> OnMonitorFeedChanged(string output, string mixId)
        => _applying ? Task.FromResult<string?>(null) : _client.SetMonitorFeedAsync(output, mixId);

    private Task<string?> OnMonitorIdleReleaseChanged(string output, bool enabled)
        => _applying ? Task.FromResult<string?>(null) : _client.SetMonitorIdleReleaseAsync(output, enabled);

    /// <summary>AudioNodeKind arrives as the enum's number (0 = Sink) or name.</summary>
    private static bool IsSink(JsonNode? kind) => kind switch
    {
        null => false,
        _ => kind.ToJsonString().Trim('"') is "0" or "Sink",
    };

    private static void Replace(ObservableCollection<AudioDeviceItem> target, List<AudioDeviceItem> fresh)
    {
        // Compared by value: a source whose ports or owning unit became known
        // later is replaced, so a picker never offers what the daemon refuses.
        if (target.SequenceEqual(fresh))
            return;   // unchanged, leave the collection (and any open dropdown) alone
        target.Clear();
        foreach (AudioDeviceItem d in fresh) target.Add(d);
    }

    /// <summary>A meters frame failed on this connection and was logged; the next failure is not.</summary>
    private bool _meterFrameLogged;

    /// <summary>
    /// Take a meters frame on the UI thread. A frame that throws, as one
    /// from a daemon of another version could, is dropped: the first on a
    /// connection is logged, and the meters keep what they showed until a
    /// frame applies.
    /// </summary>
    private void ApplyMeters(JsonNode levels)
    {
        try { ApplyMeterFrame(levels); }
        catch (Exception ex)
        {
            if (_meterFrameLogged) return;
            _meterFrameLogged = true;
            UiErrors.Log("a meters frame could not be applied and was dropped; later failures on this connection are not logged", ex);
        }
    }

    /// <summary>Route each peak to its channel strip or mix; a level that is not a finite number reads as silence.</summary>
    private void ApplyMeterFrame(JsonNode levels)
    {
        if (levels is not JsonObject obj) return;
        Ducking.ApplyMeters(obj);
        Soundboard.ApplyMeters(obj);
        // A maximizer the unit runs carries max:<id>, one value in dB; any
        // other mix reads no reduction.
        foreach (MixViewModel mix in Mixes)
            mix.MaximizerReduction = obj[$"max:{mix.Id}"] is JsonArray { Count: > 0 } max && max[0] is JsonValue v
                && v.TryGetValue(out double db) && double.IsFinite(db) ? db : 0;
        foreach (KeyValuePair<string, JsonNode?> kv in obj)
        {
            double l = 0, r = 0;
            if (kv.Value is JsonArray arr && arr.Count >= 2)
            {
                l = MeterLevel(arr[0]);
                r = MeterLevel(arr[1]);
            }
            if (kv.Key.StartsWith("ch:", StringComparison.Ordinal))
            {
                ChannelViewModel? c = Channels.FirstOrDefault(x => x.Id == kv.Key[3..]);
                if (c is not null) { c.MeterL = l; c.MeterR = r; }
            }
            else if (kv.Key.StartsWith("mix:", StringComparison.Ordinal))
            {
                MixViewModel? m = Mixes.FirstOrDefault(x => x.Id == kv.Key[4..]);
                if (m is not null) { m.MeterL = l; m.MeterR = r; }
            }
            else if (kv.Key.StartsWith("in:", StringComparison.Ordinal) && kv.Value is JsonArray level)
            {
                MicSetupOf(kv.Key[3..])?.ApplyInputLevel(level);
                // A compressor or expander window shows it while the microphone's stage does not run.
                if (Channels.FirstOrDefault(x => x.Id == kv.Key[3..])?.Dynamics is { } dynamics)
                {
                    dynamics.Expander.ApplyInputLevel(level);
                    dynamics.Compressor.ApplyInputLevel(level);
                }
            }
            else if (kv.Key.StartsWith("comp:", StringComparison.Ordinal) && kv.Value is JsonArray compressor)
                Channels.FirstOrDefault(x => x.Id == kv.Key[5..])?.Dynamics?.Compressor.ApplyLevels(compressor);
            else if (kv.Key.StartsWith("exp:", StringComparison.Ordinal) && kv.Value is JsonArray expander)
            {
                Channels.FirstOrDefault(x => x.Id == kv.Key[4..])?.Dynamics?.Expander.ApplyLevels(expander);
                // Mic setup's room measurement reads the expander's input while it listens.
                MicSetupOf(kv.Key[4..])?.ApplyExpanderLevel(expander);
            }
            else if (kv.Key.StartsWith("take:", StringComparison.Ordinal) && kv.Value is JsonArray position)
                MicSetupOf(kv.Key[5..])?.ApplyPosition(position);
        }
    }

    private static double MeterLevel(JsonNode? node)
        => node is JsonValue v && v.TryGetValue(out double d) && double.IsFinite(d) ? d : 0;

    /// <summary>Every microphone's Mic setup: XLR 1's, XLR 2's and each mono capture input's.</summary>
    internal IEnumerable<MicSetupViewModel> MicSetups()
    {
        yield return Inserts.MicSetup;
        yield return Inserts2.MicSetup;
        foreach (ChannelViewModel channel in Channels)
            if (channel.Inserts?.MicSetup is { } setup) yield return setup;
    }

    private MicSetupViewModel? MicSetupOf(string channel) => MicSetups().FirstOrDefault(c => c.Channel == channel);

    /// <summary>
    /// Hand what hardware mixing turns off to the controls it greys: the
    /// chain and the EQ of each mix the Pro builds, Mic setup's checks and
    /// the soundboard's auditions. Each takes the daemon's sentence, or null
    /// while the mode leaves it alone.
    /// </summary>
    private void ApplyHardwareMixingNotes()
    {
        foreach (MixViewModel mix in Mixes)
        {
            mix.Inserts.UnitNote = HardwareMixing.DisabledSentence($"inserts:mix:{mix.Id}");
            if (mix.Eq is { } eq) eq.UnitNote = HardwareMixing.DisabledSentence($"eq:mix:{mix.Id}");
            mix.MaximizerNote = HardwareMixing.DisabledSentence($"maximizer:{mix.Id}");
        }
        string? soundCheck = HardwareMixing.DisabledSentence("soundCheck");
        foreach (MicSetupViewModel setup in MicSetups())
            setup.UnitNote = HardwareMixing.DisabledSentence($"soundCheck:{setup.Channel}") ?? soundCheck;
        Soundboard.AuditionNote = HardwareMixing.DisabledSentence("audition");
    }

    /// <summary>The microphones Mic setup can test now, for the window's picker and the mixer header's button.</summary>
    public MicSetupInputs MicSetupInputs { get; } = new();

    /// <summary>
    /// List the microphones in the mixer, in its order: a channel the device
    /// has and the daemon calls a microphone, with a Mic setup of its own.
    /// That is XLR 1, XLR 2 on a device with two inputs, and every mono
    /// capture input, an additional interface's among them.
    /// </summary>
    private void RefreshMicSetupInputs(IEnumerable<ChannelViewModel> channels)
    {
        List<MicSetupInput> inputs = [];
        foreach (ChannelViewModel channel in channels)
        {
            if (!channel.Present || !channel.Microphone) continue;
            MicSetupViewModel? setup = channel.Id switch
            {
                "xlr1" => Inserts.MicSetup,
                "xlr2" => Inserts2.MicSetup,
                _ => channel.Inserts is { CanMicSetup: true } chain ? chain.MicSetup : null,
            };
            if (setup is not null) inputs.Add(new MicSetupInput(channel.Name, setup));
        }
        bool changed = MicSetupInputs.Update(inputs);
        foreach (MicSetupViewModel setup in MicSetups())
        {
            setup.Inputs = MicSetupInputs;
            if (changed) setup.RaiseInputs();
        }
    }

    /// <summary>Applications currently playing, with the channel each landed in.</summary>
    public ObservableCollection<AppStreamViewModel> Apps { get; } = [];

    private void ApplyStreams(JsonNode? mixer)
    {
        if (mixer?["streams"] is not JsonArray arr)
        {
            foreach (AppStreamViewModel app in Apps) app.PlaybackVolume.Cancel();
            Apps.Clear();
            ActiveApps.Clear();
            Raise(nameof(HasApps));
            return;
        }
        // Apps route to application channels only; "not managed" leaves them to the desktop.
        List<ChannelChoice> choices = [.. Channels.Where(c => c.IsApplication).Select(c => new ChannelChoice(c.Id, c.Name)),
            new ChannelChoice(AppStreamViewModel.Ignore, Localizer.Text("NotManaged"))];
        // Update in place so an open dropdown is not closed by a state push.
        bool volumeSupported = mixer["appVolumeSupported"]?.GetValue<bool>() ?? false;
        var byIdentity = Apps.ToDictionary(a => a.Identity, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonNode? stream in arr)
        {
            if (stream is null) continue;
            string identity = stream["identity"]?.GetValue<string>() ?? "?";
            string label = stream["label"]?.GetValue<string>() ?? "?";
            string channel = stream["channelId"]?.GetValue<string>() ?? "";
            bool active = stream["active"]?.GetValue<bool>() ?? true;
            bool running = stream["running"]?.GetValue<bool>() ?? true;
            string? icon = stream["icon"] is JsonValue iconValue && iconValue.TryGetValue(out string? named) ? named : null;
            bool browserHeld = stream["browserHeld"] is JsonValue heldValue && heldValue.TryGetValue(out bool held) && held;
            ChannelChoice? output = stream["outputChannelId"] is JsonValue outputValue && outputValue.TryGetValue(out string? outputId)
                ? choices.FirstOrDefault(c => c.Id == outputId && c.Id != AppStreamViewModel.Ignore) : null;
            seen.Add(identity);
            if (!byIdentity.TryGetValue(identity, out AppStreamViewModel? existing))
            {
                existing = new AppStreamViewModel(_client, identity, label, choices);
                // Initial state is a daemon update too, not a user routing edit.
                existing.ApplyFromDaemon(channel, active, running);
                existing.Icon = icon;
                byIdentity.Add(identity, existing);
                Apps.Add(existing);
            }
            else
            {
                existing.SyncChannels(choices);
                existing.ApplyFromDaemon(channel, active, running, label);
                existing.Icon = icon;
            }
            existing.ApplyBrowserHold(browserHeld, output);
            existing.PlaybackVolume.ApplyBoost(OutputVolumeRange.Boost);
            existing.PlaybackVolume.Apply(volumeSupported, true,
                stream["volume"]?.GetValue<double>(), browserHeld: browserHeld,
                live: stream["liveVolume"]?.GetValue<double>(), supportedMaximum: mixer["appVolumeMaximum"]?.GetValue<double>() ?? 1);
        }
        for (int i = Apps.Count - 1; i >= 0; i--)
            if (!seen.Contains(Apps[i].Identity))
            {
                Apps[i].PlaybackVolume.Cancel();
                Apps.RemoveAt(i);
            }

        // Maintain the running-apps view without disturbing open dropdowns.
        var listed = new HashSet<AppStreamViewModel>(ActiveApps);
        var wanted = new HashSet<AppStreamViewModel>();
        foreach (AppStreamViewModel a in Apps)
        {
            if (!a.Active && !a.Running) continue;
            wanted.Add(a);
            if (listed.Add(a)) ActiveApps.Add(a);
        }
        for (int i = ActiveApps.Count - 1; i >= 0; i--)
            if (!wanted.Contains(ActiveApps[i])) ActiveApps.RemoveAt(i);
        Raise(nameof(HasApps));
    }

    /// <summary>Plugin insert chains of the two XLR channels.</summary>
    public InsertsViewModel Inserts { get; }
    public InsertsViewModel Inserts2 { get; }

    private void ApplyMixer(JsonNode? mixer)
    {
        ApplyOutputVolumeLock(mixer);
        MonitorMuted = mixer?["monitorMuted"]?.GetValue<bool>() ?? false;
        _reportedMonitorMuteMicrophones = mixer?["monitorMuteMicrophones"]?.GetValue<bool>() ?? false;
        if (mixer is null) CancelMonitorMicrophoneEdit();
        Set(ref _monitorMuteMicrophones, _pendingMonitorMuteMicrophones ?? _reportedMonitorMuteMicrophones, nameof(MonitorMuteMicrophones));
        MicrophonePausePending = mixer?["microphonePausePending"]?.GetValue<bool>() ?? false;
        if (mixer is null)
        {
            foreach (MicSetupViewModel setup in MicSetups()) setup.Apply(null);
            ApplyBlockSize(null);
            HasMixer = false; RenamedSinceStart = false; LayoutWarning = ""; ExclusiveGroups = []; return;
        }
        HasMixer = true;
        ApplyOutputAppearance(mixer["outputAppearance"]);
        ExclusiveGroups = [.. (mixer["exclusiveGroups"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(g => g["id"] is JsonValue && g["name"] is JsonValue && g["channels"] is JsonArray)
            .Select(g => new ExclusiveGroupItem(g["id"]!.GetValue<string>(), g["name"]!.GetValue<string>(),
                [.. g["channels"]!.AsArray().OfType<JsonValue>().Select(ch => ch.GetValue<string>())]))];
        RenamedSinceStart = mixer["renamedSinceStart"]?.GetValue<bool>() ?? false;
        LayoutWarning = mixer["layoutWarning"]?.GetValue<string>() ?? "";
        SoftLowCutHz = mixer["lowCutHz"]?.GetValue<int>() ?? 0;
        SoftClipGuardAvailable = mixer["softClipGuardAvailable"]?.GetValue<bool>() ?? false;
        SoftClipGuardError = mixer["softClipGuardError"]?.GetValue<string>();
        SoftClipGuard = mixer["softClipGuard"]?.GetValue<bool>() ?? false;
        CompensateMixLatency = mixer["compensateMixLatency"]?.GetValue<bool>() ?? false;
        ApplyBlockSize(mixer);
        MixLatencyError = mixer["mixLatencyError"]?.GetValue<string>();
        Inserts.Apply(mixer["inserts"]?["xlr1"]);
        Inserts2.Apply(mixer["inserts"]?["xlr2"]);
        Inserts.MicSetup.Apply(mixer["soundCheck"]);
        Inserts2.MicSetup.Apply(mixer["soundCheck"]);
        bool auxAudible = mixer["monitorFeeds"] is JsonObject monitorFeeds && monitorFeeds.Any(
            feed => (feed.Value?.GetValue<string>() ?? "").Split('+').Contains("auxout"));
        // The daemon says whether the Aux mix has anything to play into; an
        // older one does not, and then the device's port decides.
        bool auxPresent = (mixer["mixes"] as JsonArray)?.FirstOrDefault(m => m?["id"]?.GetValue<string>() == "auxout")?["present"]?.GetValue<bool>()
            ?? (!DeviceConnected || CapOutputRouting || auxAudible);

        if (mixer["mixes"] is JsonArray mixes)
        {
            SyncList(Mixes, mixes, m => m["id"]!.GetValue<string>(),
                (m, vm) =>
                {
                    vm.ApplyFromDaemon(m, MonitorMuted);
                    vm.ApplyEq(m["eq"], mixer["eqLimits"]);
                },
                CreateMix, removed =>
                {
                    removed.Detach();
                    removed.DetachEq();
                    removed.Inserts.Detach();
                    InsertWindows.CloseChain(removed.Inserts, $"mix:{removed.Id}");
                });
            bool auxOn = mixer["auxPortEnabled"]?.GetValue<bool>() ?? true;
            foreach (MixViewModel mv in Mixes.Where(mv => mv.IsAuxPort)) mv.ApplyAuxPort(auxOn);
            // Aux can feed a selected output even without a USB Aux port.
            // Hide its unused controls on other hardware; send rows follow
            // the same rule below, once the channels have synced.
            foreach (MixViewModel mv in Mixes.Where(mv => mv.IsAuxPort))
            {
                mv.AuxPortAvailable = DeviceConnected ? CapOutputRouting : auxPresent;
                mv.Visible = auxPresent;
            }

            foreach (MixViewModel mv in Mixes)
            {
                mv.Inserts.Apply(mixer["inserts"]?[$"mix:{mv.Id}"]);
                mv.Inserts.EnsurePluginsLoaded();   // shared fetch; cheap after the first
            }
        }

        if (mixer["channels"] is JsonArray channels)
        {
            string[] mixIds = [.. Mixes.Select(m => m.Id)];
            SyncList(Channels, channels, c => c["id"]!.GetValue<string>(),
                (c, vm) =>
                {
                    vm.SyncSends(mixIds);
                    vm.ApplyFromDaemon(c);
                    vm.ApplyEq(c["eq"], mixer["eqLimits"]);
                    vm.ApplyNoise(c["noise"]);
                    vm.ApplyDynamics(c["compressor"], c["expander"]);
                    vm.Inserts?.Apply(mixer["inserts"]?[vm.Id]);
                    vm.Inserts?.MicSetup.Apply(mixer["soundCheck"]);
                    vm.Inserts?.EnsurePluginsLoaded();
                },
                c => new ChannelViewModel(_client, c["id"]!.GetValue<string>(), c["name"]!.GetValue<string>(), mixIds),
                removed => { removed.SyncSends([]); removed.Detach(); });
            // Send rows carry the mix's name, not its id.
            foreach (ChannelViewModel c in Channels)
                foreach (SendViewModel send in c.Sends)
                    send.MixName = Mixes.FirstOrDefault(m => m.Id == send.MixId)?.Name ?? send.MixId;
            // Hardware input tiles only make sense for jacks the active
            // device has. The daemon works that out and says so per channel,
            // so the window, the terminal mixer and the bar agree.
            foreach (ChannelViewModel c in Channels)
            {
                c.Visible = c.Present;
                foreach (SendViewModel send in c.Sends.Where(s => s.MixId == "auxout"))
                    send.Visible = auxPresent;
            }
            RefreshChannelPresentation();
            RefreshBindings();
            ChannelViewModel[] captures = [.. Channels.Where(c => c.CaptureSource is not null)];
            for (int i = CaptureInputs.Count - 1; i >= 0; i--)
                if (!captures.Contains(CaptureInputs[i])) CaptureInputs.RemoveAt(i);
            for (int i = 0; i < captures.Length; i++)
            {
                int at = CaptureInputs.IndexOf(captures[i]);
                if (at < 0) CaptureInputs.Insert(i, captures[i]);
                else if (at != i) CaptureInputs.Move(at, i);
            }
        }
    }

    /// <summary>Follow daemon order while retaining existing objects and their bindings.</summary>
    private static void SyncList<T>(ObservableCollection<T> target, JsonArray source,
        Func<JsonNode, string> idOf, Action<JsonNode, T> update, Func<JsonNode, T> create,
        Action<T>? removed = null)
        where T : class, IHasId
    {
        var seen = new HashSet<string>();
        int position = 0;
        foreach (JsonNode? item in source)
        {
            if (item is null) continue;
            string id = idOf(item);
            if (!seen.Add(id)) continue;
            // State pushes normally keep the order, so avoid a list search
            // for every control on every refresh.
            T? existing = position < target.Count && target[position].Id == id
                ? target[position] : target.FirstOrDefault(x => x.Id == id);
            if (existing is null)
            {
                T made = create(item);
                update(item, made);
                target.Insert(position, made);
            }
            else
            {
                update(item, existing);
                if (!ReferenceEquals(target[position], existing))
                    target.Move(target.IndexOf(existing), position);
            }
            position++;
        }
        for (int i = target.Count - 1; i >= 0; i--)
            if (!seen.Contains(target[i].Id))
            {
                removed?.Invoke(target[i]);
                target.RemoveAt(i);
            }
    }
}

public interface IHasId { string Id { get; } }

/// <summary>An application that is playing, and the channel it is routed to.</summary>
public sealed class AppStreamViewModel : ViewModelBase
{
    /// <summary>The daemon's "not managed" pseudo-channel: the app keeps the desktop's routing.</summary>
    public const string Ignore = "ignore";

    private readonly DaemonClient _client;
    private bool _applying;

    public AppStreamViewModel(DaemonClient client, string identity, string label, IReadOnlyList<ChannelChoice> channels)
    {
        _client = client; Identity = identity; _label = label;
        PlaybackVolume = new((level, _) => client.SetAppVolumeAsync(identity, level));
        foreach (ChannelChoice c in channels) Channels.Add(c);
    }

    public string Identity { get; }
    public PlaybackVolumeViewModel PlaybackVolume { get; }

    private string _label;
    public string Label { get => _label; private set => Set(ref _label, value); }

    private string? _icon;
    /// <summary>The daemon's icon for the app: a freedesktop icon name or an image path, or null.</summary>
    public string? Icon { get => _icon; set => Set(ref _icon, value); }

    /// <summary>The application channels by name, plus "not managed".</summary>
    public ObservableCollection<ChannelChoice> Channels { get; } = [];

    /// <summary>Replace the choices when the layout changed; the selection is re-pointed by id.</summary>
    public void SyncChannels(IReadOnlyList<ChannelChoice> channels)
    {
        if (Channels.Select(c => (c.Id, c.Name)).SequenceEqual(channels.Select(c => (c.Id, c.Name)))) return;
        _applying = true;
        try
        {
            Channels.Clear();
            foreach (ChannelChoice c in channels) Channels.Add(c);
            Raise(nameof(SelectedChannel));
        }
        finally { _applying = false; }
    }

    /// <summary>The picker's selection, mapped onto <see cref="ChannelId"/>.</summary>
    public ChannelChoice? SelectedChannel
    {
        get => Channels.FirstOrDefault(c => c.Id == _channelId);
        set { if (value is not null) ChannelId = value.Id; }
    }

    private bool _active = true;
    public bool Active
    {
        get => _active;
        set { if (Set(ref _active, value)) { Raise(nameof(Opacity)); Raise(nameof(StatusText)); } }
    }

    private bool _running = true;
    public bool Running
    {
        get => _running;
        set { if (Set(ref _running, value)) { Raise(nameof(Opacity)); Raise(nameof(StatusText)); } }
    }

    /// <summary>Playing full, running slightly dimmed, remembered-only half.</summary>
    public double Opacity => _active ? 1.0 : _running ? 0.8 : 0.5;

    private string _channelId = "";
    public string ChannelId
    {
        get => _channelId;
        set
        {
            if (Set(ref _channelId, value))
            {
                Raise(nameof(SelectedChannel));
                if (!_applying && value.Length > 0) _ = _client.AssignAppAsync(Identity, value);
            }
        }
    }

    public void ApplyFromDaemon(string channelId, bool active, bool running, string? label = null)
    {
        _applying = true;
        try
        {
            ChannelId = channelId; Active = active; Running = running;
            if (label is { Length: > 0 }) Label = label;   // labels heal (e.g. ".exe" dropped)
        }
        finally { _applying = false; }
    }

    private string? _browserHeldNote;
    /// <summary>
    /// Null unless browser output selection holds this browser. Then it says
    /// where the browser plays meanwhile, and that the chosen channel is the
    /// one that applies when the option is off.
    /// </summary>
    public string? BrowserHeldNote { get => _browserHeldNote; private set => Set(ref _browserHeldNote, value); }

    private bool _browserHeld;
    private string? _browserOutputChannelId;

    /// <summary>The channel Flow can trace, which can differ from the saved assignment.</summary>
    internal string? FlowChannelId => _browserHeld ? _browserOutputChannelId : ChannelId;

    /// <summary>The daemon's report for a browser held by browser output selection.</summary>
    public void ApplyBrowserHold(bool held, ChannelChoice? outputChannel)
    {
        _browserHeld = held;
        _browserOutputChannelId = outputChannel?.Id;
        BrowserHeldNote = !held ? null
            : !Active ? Localizer.Text("BrowserOutputHeld")
            : outputChannel is not null ? Localizer.Format("BrowserOutputHeldOnChannel", outputChannel.Name)
            : Localizer.Text("BrowserOutputHeldElsewhere");
    }

    /// <summary>"playing" / "running" / "not running", for the manage dialog.</summary>
    public string StatusText => Active ? Localizer.Text("Playing") : Running ? Localizer.Text("Running") : Localizer.Text("NotRunning");

    public void Forget() => _ = _client.ForgetAppAsync(Identity);
}

/// <summary>An application channel as a picker entry: stable id, current name.</summary>
public sealed record ChannelChoice(string Id, string Name)
{
    public override string ToString() => Name;
}

/// <summary>
/// One selectable sink or source. Own nodes are OpenXLR's own. A source
/// carries its channel count and its channel positions, comma-joined so the
/// record compares by value; <paramref name="DrivenUnit"/> names the attached
/// supported interface the node belongs to, or is null.
/// </summary>
public sealed record AudioDeviceItem(string Name, string Description, bool IsOwn, bool IsPhysical = false,
    int? Channels = null, string? Positions = null, string? DrivenUnit = null)
{
    public string Label => IsOwn ? Localizer.Format("OwnDeviceLabel", Description) : Description;

    /// <summary>The position of a zero-based port ("MONO", "FR", "AUX2"), or null when unknown.</summary>
    public string? PositionOf(int port)
        => Positions?.Split(',') is { } names && port >= 0 && port < names.Length ? names[port] : null;
}

/// <summary>A mix (monitor/stream/chat): master level and mute.</summary>
public sealed class MixViewModel : ViewModelBase, IHasId
{
    internal bool Detached { get; private set; }
    internal void Detach()
    {
        Detached = true;
        SliderSync.Forget($"mixvol:{Id}");
        SliderSync.Forget($"mixmax:{Id}");
    }

    public LayoutAppearanceViewModel Appearance { get; } = new();

    private bool _displayVisible = true;
    /// <summary>The submixer draws this mix's master; see MainViewModel.RefreshChannelPresentation.</summary>
    public bool DisplayVisible { get => _displayVisible; set => Set(ref _displayVisible, value); }

    private bool _revealed;
    /// <summary>Hidden in the layout editor and drawn faded because Show hidden is on.</summary>
    public bool Revealed { get => _revealed; set => Set(ref _revealed, value); }
    private readonly DaemonClient _client;
    private bool _applying;

    public MixViewModel(DaemonClient client, string id, string name)
    {
        _client = client; Id = id; _name = name;
        VolumeRange = new VolumeRangeViewModel(() => Volume = Math.Min(Volume, 1));
        Inserts = new InsertsViewModel(client, $"mix:{id}", channels: 2, title: Localizer.Format("MixInsertsTitle", name));
    }

    public string Id { get; }

    private string _name;
    /// <summary>Display name; the daemon renames virtual microphones live.</summary>
    public string Name
    {
        get => _name;
        set
        {
            if (!Set(ref _name, value)) return;
            Inserts.Title = Localizer.Format("MixInsertsTitle", value);
            if (_eq is not null) _eq.ChannelName = value;
        }
    }

    private MicEqViewModel? _eq;
    /// <summary>
    /// The mix's output EQ, edited in the same editor as a microphone's; null
    /// from a daemon without it, so no client draws an EQ button there.
    /// </summary>
    public MicEqViewModel? Eq { get => _eq; private set { if (Set(ref _eq, value)) Raise(nameof(HasEq)); } }

    public bool HasEq => _eq is not null;

    /// <summary>Take the mix's <c>eq</c> and the mixer's <c>eqLimits</c> from a state push.</summary>
    internal void ApplyEq(JsonNode? eq, JsonNode? limits)
    {
        if (eq is not JsonObject)
        {
            DetachEq();
            return;
        }
        if (_eq is null) Eq = new MicEqViewModel(_client, MicEqViewModel.MixPrefix + Id, Name) { ProfileLibrary = _client.EqProfiles };
        _eq!.Apply(eq, limits);
    }

    /// <summary>Drop the EQ and close its editor, as the mix or the daemon's report of it goes.</summary>
    internal void DetachEq()
    {
        if (_eq is not { } gone) return;
        Eq = null;
        gone.Dispose();
        EqWindows.Close(gone);
    }

    private bool? _editable;
    /// <summary>The daemon owns editability; older daemons only allow virtual microphones.</summary>
    public bool IsEditable => _editable ?? Kind == "virtualMic";

    private bool? _deletable;
    public bool IsDeletable => _deletable ?? IsEditable;

    /// <summary>What a structural mix is, for the layout editor.</summary>
    public string KindLabel => Kind switch { "monitor" => Localizer.Text("MonitorMixKind"), "auxPort" => Localizer.Text("UsbAuxPortKind"), _ => "" };

    /// <summary>This mix's stereo plugin insert chain.</summary>
    public InsertsViewModel Inserts { get; }

    private bool _visible = true;
    public bool Visible { get => _visible; set => Set(ref _visible, value); }

    private string _kind = "monitor";
    /// <summary>"monitor", "virtualMic" or "auxPort", as the daemon reports it.</summary>
    public string Kind { get => _kind; set { if (Set(ref _kind, value)) { Raise(nameof(IsEditable)); Raise(nameof(IsDeletable)); Raise(nameof(KindLabel)); Raise(nameof(IsMonitor)); } } }
    public bool IsMonitor => Kind == "monitor";
    public VolumeRangeViewModel VolumeRange { get; }

    private double _volume = 1.0;
    public double Volume
    {
        get => _volume;
        set
        {
            if (Detached) return;
            VolumeRange.Include(value);
            if (Set(ref _volume, value) && !_applying)
            {
                double v = value;
                SliderSync.Touch($"mixvol:{Id}");
                SliderSync.SendInOrder($"mixvol:{Id}", () => _ = _client.SetMixVolumeAsync(Id, v));
            }
            Raise(nameof(VolumeText));
        }
    }
    public string VolumeText => $"{_volume * 100:0}%";

    private bool _muted;
    public bool Muted { get => _muted; set { if (Set(ref _muted, value) && !_applying && !Detached) _ = _client.SetMixMutedAsync(Id, value); } }

    /// <summary>Only the Aux mix carries the port toggle.</summary>
    public bool IsAuxPort => Id == "auxout";

    private bool _auxPortAvailable = true;
    public bool AuxPortAvailable
    {
        get => _auxPortAvailable;
        set { if (Set(ref _auxPortAvailable, value)) Raise(nameof(ShowAuxPortToggle)); }
    }
    public bool ShowAuxPortToggle => IsAuxPort && AuxPortAvailable;

    private bool _auxPortEnabled = true;
    public bool AuxPortEnabled
    {
        get => _auxPortEnabled;
        set { if (Set(ref _auxPortEnabled, value) && !_applying && !Detached) _ = _client.SetAuxPortEnabledAsync(value); }
    }

    private double _meterL;
    public double MeterL { get => _meterL; set => Set(ref _meterL, Math.Min(value, 1.0)); }
    private double _meterR;
    public double MeterR { get => _meterR; set => Set(ref _meterR, Math.Min(value, 1.0)); }

    public void ApplyFromDaemon(JsonNode n, bool monitorMuted = false)
    {
        Appearance.Apply(n["appearance"]);
        bool? editable = n["editable"]?.GetValue<bool>();
        if (_editable != editable) { _editable = editable; Raise(nameof(IsEditable)); Raise(nameof(IsDeletable)); }
        bool? deletable = n["deletable"]?.GetValue<bool>();
        if (_deletable != deletable) { _deletable = deletable; Raise(nameof(IsDeletable)); }
        _applying = true;
        try
        {
            if (!SliderSync.RecentlyTouched($"mixvol:{Id}"))
                Volume = n["volume"]?.GetValue<double>() ?? 1.0;
            Kind = n["kind"]?.GetValue<string>() ?? Kind;
            Muted = (n["muted"]?.GetValue<bool>() ?? false) || IsMonitor && monitorMuted;
            if (n["name"]?.GetValue<string>() is { Length: > 0 } name) Name = name;
            HardwareSection = n["hardwareSection"] is JsonValue section && section.TryGetValue(out int start) ? start : null;
            if (!SliderSync.RecentlyTouched($"mixmax:{Id}"))
                Maximizer = n["maximizer"] is JsonValue max && max.TryGetValue(out int amount) ? amount : 0;
            bool? dry = n["monitorDry"] is JsonValue d && d.TryGetValue(out bool on) ? on : null;
            if (dry != _monitorDry)
            {
                bool had = _monitorDry is not null;
                _monitorDry = dry;
                Raise(nameof(MonitorDry));
                if (had != dry is not null) Raise(nameof(HasMonitorDry));
            }
        }
        finally { _applying = false; }
    }

    private bool? _monitorDry;
    /// <summary>The daemon reports the dry switch on this mix: a monitor mix, from a daemon that has it.</summary>
    public bool HasMonitorDry => _monitorDry is not null;

    /// <summary>
    /// The mix hears the microphones before their effects. A change from the
    /// matrix goes to the daemon as <c>setMonitorDry</c>; the next state push
    /// confirms it.
    /// </summary>
    public bool MonitorDry
    {
        get => _monitorDry ?? false;
        set
        {
            if (_monitorDry is null || _monitorDry == value) return;
            _monitorDry = value;
            Raise();
            if (!_applying && !Detached) _ = _client.SetMonitorDryAsync(Id, value);
        }
    }

    private int? _hardwareSection;
    /// <summary>The Wave XLR Pro's section that builds this mix for a jack while hardware mixing runs, or null.</summary>
    public int? HardwareSection
    {
        get => _hardwareSection;
        private set { if (Set(ref _hardwareSection, value)) Raise(nameof(ShowMaximizer)); }
    }

    private int _maximizer;
    /// <summary>
    /// The unit's maximizer on this mix, 0 (off) to 100. A move goes to the
    /// daemon as <c>setMixMaximizer</c>, held back while the slider moves as
    /// the volume is; the next state push confirms it.
    /// </summary>
    public int Maximizer
    {
        get => _maximizer;
        set
        {
            if (Detached) return;
            value = Math.Clamp(value, 0, MaximizerMaximum);
            if (!Set(ref _maximizer, value)) return;
            Raise(nameof(MaximizerText));
            Raise(nameof(MaximizerOn));
            if (_applying) return;
            int amount = value;
            SliderSync.Touch($"mixmax:{Id}");
            SliderSync.Send($"mixmax:{Id}", () => _ = _client.SetMixMaximizerAsync(Id, amount));
        }
    }

    public const int MaximizerMaximum = 100;

    /// <summary>The amount as the button and the flyout say it, a percentage: Off at 0.</summary>
    public string MaximizerText => _maximizer == 0 ? Localizer.Text("MaximizerOff") : $"{_maximizer}%";

    public bool MaximizerOn => _maximizer > 0;

    /// <summary>The unit builds this mix while hardware mixing runs, so its maximizer can be offered.</summary>
    public bool ShowMaximizer => _hardwareSection is not null;

    private string? _maximizerNote;
    /// <summary>Why the unit runs no maximizer on this mix (the daemon's <c>maximizer:&lt;id&gt;</c> sentence), or null.</summary>
    public string? MaximizerNote
    {
        get => _maximizerNote;
        set
        {
            if (!Set(ref _maximizerNote, value)) return;
            Raise(nameof(CanMaximize));
            Raise(nameof(MaximizerTip));
        }
    }

    public bool CanMaximize => _maximizerNote is null;

    public string MaximizerTip => _maximizerNote ?? Localizer.Text("MaximizerTip");

    private double _maximizerReduction;
    /// <summary>How far the unit's maximizer lowers the mix now, in dB, from the <c>max:&lt;id&gt;</c> meter; 0 while it does not run.</summary>
    public double MaximizerReduction
    {
        get => _maximizerReduction;
        set { if (Set(ref _maximizerReduction, Math.Max(0, value))) Raise(nameof(MaximizerReductionText)); }
    }

    public string MaximizerReductionText => Localizer.Format("MaximizerReduction",
        _maximizerReduction.ToString("0.0", System.Globalization.CultureInfo.CurrentCulture));

    public void ApplyAuxPort(bool enabled)
    {
        _applying = true;
        try { AuxPortEnabled = enabled; }
        finally { _applying = false; }
    }
}

/// <summary>A channel with one send (level + mute) per mix.</summary>
public sealed class ChannelViewModel : ViewModelBase, IHasId
{
    public LayoutAppearanceViewModel Appearance { get; } = new();

    public ChannelViewModel(DaemonClient client, string id, string name, IReadOnlyList<string> mixIds)
    {
        _client = client; Id = id; _name = name;
        foreach (string mixId in mixIds) Sends.Add(new SendViewModel(client, id, mixId) { Owner = this });
    }

    private readonly DaemonClient _client;
    public string Id { get; }

    private string _name;
    /// <summary>Display name; the daemon renames application channels live.</summary>
    public string Name
    {
        get => _name;
        set
        {
            if (!Set(ref _name, value)) return;
            Raise(nameof(BindingChipName));
            Raise(nameof(CaptureGainName));
            Raise(nameof(CaptureMuteName));
            RefreshCaptureReadout();
            if (_showsVolumeReadout) Raise(nameof(ReadoutName));
            Raise(nameof(LinkedSendsName));
            if (_eq is not null) _eq.ChannelName = value;
            if (_noise is not null) _noise.ChannelName = value;
            if (_dynamics is not null) _dynamics.ChannelName = value;
            if (_inserts is not null) _inserts.Title = value;
        }
    }

    private MicEqViewModel? _eq;
    /// <summary>
    /// The microphone EQ, on a channel the daemon reports one for (XLR 1,
    /// XLR 2 and capture inputs on one mono port); null on every other
    /// channel and from a daemon without the EQ,
    /// so no client draws an EQ button there.
    /// </summary>
    public MicEqViewModel? Eq { get => _eq; private set { if (Set(ref _eq, value)) Raise(nameof(HasEq)); } }

    public bool HasEq => _eq is not null;

    private InsertsViewModel? _inserts;
    /// <summary>A capture input's or an application channel's chain, only while the daemon reports its width.</summary>
    public InsertsViewModel? Inserts
    {
        get => _inserts;
        private set
        {
            if (!Set(ref _inserts, value)) return;
            Raise(nameof(HasInserts));
            Raise(nameof(ShowsTileInserts));
        }
    }
    public bool HasInserts => _inserts is not null;

    /// <summary>The classic tile draws the chain of an application channel; a capture input's is in INPUTS.</summary>
    public bool ShowsTileInserts => HasInserts && IsApplication;
    private int? _chainWidth;

    private bool _microphone;
    public bool Microphone { get => _microphone; private set { if (Set(ref _microphone, value)) Raise(nameof(MonoMeter)); } }

    /// <summary>
    /// A capture microphone's meter is one bar. XLR 1 and XLR 2 keep the pair
    /// they have always drawn; the spare bar keeps its room, so rows and tiles
    /// still line up with their stereo neighbours.
    /// </summary>
    public bool MonoMeter => _microphone && _captureSource is not null;

    private void ApplyChainWidth(int? width)
    {
        if (_chainWidth == width) return;
        if (_inserts is { } gone)
        {
            Inserts = null;
            gone.Detach();
            InsertWindows.CloseChain(gone, Id);
        }
        _chainWidth = width;
        if (width is 1 or 2) Inserts = new InsertsViewModel(_client, Id, width.Value, Name, IsApplication);
    }

    /// <summary>Take the channel's <c>eq</c> and the mixer's <c>eqLimits</c> from a state push.</summary>
    internal void ApplyEq(JsonNode? eq, JsonNode? limits)
    {
        if (eq is not JsonObject)
        {
            if (_eq is { } gone)
            {
                Eq = null;
                gone.Dispose();
                EqWindows.Close(gone);
            }
            return;
        }
        if (_eq is null) Eq = new MicEqViewModel(_client, Id, Name) { ProfileLibrary = _client.EqProfiles };
        _eq!.Apply(eq, limits);
    }

    private MicNoiseViewModel? _noise;
    /// <summary>
    /// Noise removal, on a channel the daemon reports it for (the channels
    /// that carry the EQ); null on every other channel and from a daemon
    /// without it.
    /// </summary>
    public MicNoiseViewModel? Noise { get => _noise; private set { if (Set(ref _noise, value)) Raise(nameof(HasNoise)); } }

    /// <summary>The channel has noise removal, so its Denoise button shows.</summary>
    public bool HasNoise => _noise is not null;

    /// <summary>Take the channel's <c>noise</c> from a state push.</summary>
    internal void ApplyNoise(JsonNode? noise)
    {
        if (noise is not JsonObject)
        {
            if (_noise is { } gone)
            {
                Noise = null;
                gone.Detach();
            }
            return;
        }
        if (_noise is null) Noise = new MicNoiseViewModel(_client, Id, Name);
        _noise!.Apply(noise);
    }

    private ChannelDynamicsViewModel? _dynamics;
    /// <summary>
    /// The compressor and the expander on this computer, on a channel the
    /// daemon reports them for (the channels that carry the EQ); null on every
    /// other channel and from a daemon without them.
    /// </summary>
    public ChannelDynamicsViewModel? Dynamics { get => _dynamics; private set { if (Set(ref _dynamics, value)) Raise(nameof(HasDynamics)); } }

    /// <summary>The channel has the compressor and the expander, so its Dynamics button shows.</summary>
    public bool HasDynamics => _dynamics is not null;

    /// <summary>Take the channel's <c>compressor</c> and <c>expander</c> from a state push; both or neither.</summary>
    internal void ApplyDynamics(JsonNode? compressor, JsonNode? expander)
    {
        if (compressor is not JsonObject || expander is not JsonObject)
        {
            if (_dynamics is { } gone)
            {
                Dynamics = null;
                gone.Detach();
                DynamicsWindows.Close(gone.Expander);
                DynamicsWindows.Close(gone.Compressor);
            }
            return;
        }
        if (_dynamics is null) Dynamics = new ChannelDynamicsViewModel(_client, Id, Name);
        _dynamics!.Apply(compressor, expander);
    }

    private bool _isHardware;
    /// <summary>A hardware input (XLR 1, XLR 2, Aux In, Line In): structural, not editable.</summary>
    public bool IsHardware
    {
        get => _isHardware;
        set
        {
            if (!Set(ref _isHardware, value)) return;
            Raise(nameof(IsEditable)); Raise(nameof(IsApplication)); Raise(nameof(IsBindable));
            Raise(nameof(IsSourceBound)); Raise(nameof(IsUnitBound));
        }
    }
    public bool IsEditable => !IsHardware;
    private string? _captureSource;
    public string? CaptureSource { get => _captureSource; set { if (Set(ref _captureSource, value)) { Raise(nameof(IsApplication)); Raise(nameof(MonoMeter)); } } }
    public bool IsApplication => !IsHardware && CaptureSource is null;
    private bool _captureConnected;
    public bool CaptureConnected { get => _captureConnected; private set => Set(ref _captureConnected, value); }
    public int CapturePair { get; private set; }
    public int? CaptureMonoChannel { get; private set; }

    /// <summary>False when the active device has no jack behind this channel.</summary>
    public bool Present { get; private set; } = true;

    private ChannelBinding? _binding;
    /// <summary>What feeds the channel, as the daemon reports it; null from a daemon that predates input bindings.</summary>
    public ChannelBinding? Binding
    {
        get => _binding;
        private set
        {
            if (!Set(ref _binding, value)) return;
            Raise(nameof(IsSourceBound));
            Raise(nameof(IsUnitBound));
        }
    }

    private bool _bindingConnected = true;
    /// <summary>The channel's feed exists: the interface's pair is linked, or the bound source is.</summary>
    public bool BindingConnected { get => _bindingConnected; private set { if (Set(ref _bindingConnected, value)) Raise(nameof(BindingTip)); } }

    private string? _bindingWarning;
    /// <summary>Why the channel's source is silent, or null.</summary>
    public string? BindingWarning
    {
        get => _bindingWarning;
        private set { if (Set(ref _bindingWarning, value)) { Raise(nameof(HasBindingWarning)); Raise(nameof(BindingTip)); } }
    }
    public bool HasBindingWarning => !string.IsNullOrEmpty(_bindingWarning);

    private UnitInputInfo? _unitInput;
    /// <summary>Which input stage of which driven unit this channel carries, as the daemon reports it, or null.</summary>
    public UnitInputInfo? UnitInput { get => _unitInput; private set => Set(ref _unitInput, value); }

    /// <summary>XLR 1 or XLR 2: a hardware strip that can be bound to another capture source.</summary>
    public bool IsBindable => IsHardware && Id is "xlr1" or "xlr2";

    /// <summary>A hardware strip fed by another capture source rather than the interface.</summary>
    public bool IsSourceBound => IsHardware && _binding?.Kind == "source";

    /// <summary>A hardware strip on the interface's own capture pair, which is also what an older daemon means.</summary>
    public bool IsUnitBound => IsHardware && (_binding is null || _binding.Kind == "unit");

    private int _shownUnitInput;
    /// <summary>
    /// The primary unit's input (1 or 2) whose controls the window draws on
    /// this channel, or 0. Set by <see cref="MainViewModel"/> from
    /// <see cref="UnitInput"/>, with the strips on the interface standing in
    /// while no unit reports one.
    /// </summary>
    public int ShownUnitInput { get => _shownUnitInput; internal set { if (Set(ref _shownUnitInput, value)) RaiseCaptureControls(); } }

    private WaveUnitInputViewModel? _extraUnitInput;
    /// <summary>
    /// An additional unit's input whose controls the window draws on this
    /// channel, or null: the daemon names a driven additional unit in
    /// <see cref="UnitInput"/>, and the controls come from that unit's entry
    /// in <c>waveInterfaces</c>.
    /// </summary>
    public WaveUnitInputViewModel? ExtraUnitInput
    {
        get => _extraUnitInput;
        internal set { if (Set(ref _extraUnitInput, value)) { Raise(nameof(CarriesExtraUnit)); RaiseCaptureControls(); } }
    }

    /// <summary>The channel draws an additional unit's gain and switches.</summary>
    public bool CarriesExtraUnit => _extraUnitInput is not null;

    private string _bindingLabel = "";
    /// <summary>The chip's text: the interface's jack, or the bound source's description.</summary>
    public string BindingLabel { get => _bindingLabel; internal set { if (Set(ref _bindingLabel, value)) { Raise(nameof(BindingTip)); Raise(nameof(BindingChipName)); } } }

    /// <summary>The chip's tooltip: what feeds the strip, and why it is silent when it is.</summary>
    public string BindingTip => HasBindingWarning ? $"{_bindingLabel}\n{_bindingWarning}" : _bindingLabel;

    /// <summary>The chip's name for a screen reader: whose input, what it is, and that it opens the picker.</summary>
    public string BindingChipName => Localizer.Format("InputBindingChipName", Name, _bindingLabel);

    private string _captureLabel = "";
    public string CaptureLabel { get => _captureLabel; set => Set(ref _captureLabel, value); }

    public ObservableCollection<SendViewModel> Sends { get; } = [];

    private bool _applyingVolume;
    private bool _hasVolume;
    /// <summary>
    /// The daemon reports a channel volume for this channel. Every channel
    /// has one, hardware inputs too, except on a daemon that predates channel
    /// volumes, or one that gave them to application and capture channels
    /// only.
    /// </summary>
    public bool HasVolume { get => _hasVolume; private set => Set(ref _hasVolume, value); }

    private bool _directMonitored;
    /// <summary>
    /// The Wave XLR Pro's direct microphone path carries this channel's input
    /// to the headphone jacks: the device reports the path on and this channel
    /// carries the unit's first input. The headphones then hear the
    /// microphone through the hardware, at the level the daemon gives it from
    /// the send and the volume. The daemon turns the path off while software
    /// changes the channel's audio. Set by <see cref="MainViewModel"/>.
    /// </summary>
    public bool DirectMonitored
    {
        get => _directMonitored;
        internal set { if (Set(ref _directMonitored, value)) Raise(nameof(VolumeTip)); }
    }

    /// <summary>The volume fader's tooltip, which says how the headphones hear the microphone while the direct path is on.</summary>
    public string VolumeTip => _directMonitored ? Localizer.Text("ChannelVolumeDirectTip") : Localizer.Text("ChannelVolumeTip");

    private double _volume = 1.0;
    /// <summary>The channel's own volume, which scales every send it makes (0..1).</summary>
    public double Volume
    {
        get => _volume;
        set
        {
            if (Set(ref _volume, value) && !_applyingVolume && !_detached && HasVolume)
            {
                double v = value;
                string key = $"chvol:{Id}";
                SliderSync.Touch(key);
                SliderSync.SendInOrder(key, () => _ = _client.SetChannelVolumeAsync(Id, v));
            }
            Raise(nameof(VolumeText));
            if (_showsVolumeReadout) Raise(nameof(Readout));
        }
    }
    public string VolumeText => $"{_volume * 100:0}%";

    private bool _hasLinkedSends;
    /// <summary>The daemon reports the link for this channel; an older daemon does not, and no chip is drawn.</summary>
    public bool HasLinkedSends { get => _hasLinkedSends; private set => Set(ref _hasLinkedSends, value); }

    private bool _linkedSends;
    private bool _applyingLink;
    /// <summary>
    /// Every send of the channel plays at one level. Switching it sends
    /// setLinkedSends at once; the next state confirms it, or puts it back
    /// when the daemon refuses. While it is on, moving one send moves the
    /// others here too, ahead of the daemon's state.
    /// </summary>
    public bool LinkedSends
    {
        get => _linkedSends;
        set
        {
            if (!Set(ref _linkedSends, value) || _applyingLink || _detached || !_hasLinkedSends) return;
            _ = _client.SetLinkedSendsAsync(Id, value);
        }
    }

    /// <summary>The link chip's name for a screen reader.</summary>
    public string LinkedSendsName => Localizer.Format("LinkSendsName", Name);

    /// <summary>A send of this channel moved: on a linked channel the other sends show the same level.</summary>
    internal void MirrorLinkedLevel(SendViewModel moved, double level)
    {
        if (!_linkedSends) return;
        foreach (SendViewModel send in Sends)
            if (!ReferenceEquals(send, moved)) send.ShowLinkedLevel(level);
    }

    private void ApplyLinkedSends(JsonNode? linked)
    {
        _applyingLink = true;
        try
        {
            HasLinkedSends = linked is JsonValue;
            LinkedSends = linked is JsonValue value && value.TryGetValue(out bool on) && on;
        }
        finally { _applyingLink = false; }
    }

    // --- the gain readout of a strip that has one ---

    /// <summary>How long a strip's readout keeps showing the volume after its fader stops moving.</summary>
    public static readonly TimeSpan VolumeReadoutHold = TimeSpan.FromSeconds(1);

    /// <summary>Starts the hold and calls back when it ends; tests run it by hand.</summary>
    internal Func<TimeSpan, Action, IDisposable> StartReadoutHold { get; set; } =
        (after, elapsed) => DispatcherTimer.RunOnce(elapsed, after);

    private IDisposable? _readoutHold;
    private bool _volumeAdjusting;
    /// <summary>
    /// True while the user moves this channel's volume fader, in whichever
    /// view draws it; the fader writes it. The readout then shows the volume,
    /// and keeps it for <see cref="VolumeReadoutHold"/> after the fader stops.
    /// </summary>
    public bool VolumeAdjusting
    {
        get => _volumeAdjusting;
        set
        {
            if (!Set(ref _volumeAdjusting, value)) return;
            _readoutHold?.Dispose();
            _readoutHold = null;
            if (value) ShowsVolumeReadout = true;
            else if (_showsVolumeReadout && !_detached)
            {
                IDisposable? hold = null;
                hold = StartReadoutHold(VolumeReadoutHold, () =>
                {
                    if (!ReferenceEquals(_readoutHold, hold)) return;
                    _readoutHold = null;
                    ShowsVolumeReadout = false;
                });
                _readoutHold = hold;
            }
            else ShowsVolumeReadout = false;
        }
    }

    private bool _showsVolumeReadout;
    /// <summary>The readout shows the channel's volume: its fader is moving or stopped less than the hold ago.</summary>
    public bool ShowsVolumeReadout
    {
        get => _showsVolumeReadout;
        private set
        {
            if (!Set(ref _showsVolumeReadout, value)) return;
            Raise(nameof(Readout));
            Raise(nameof(ReadoutName));
        }
    }

    private string? _gainReadout, _gainReadoutName;
    /// <summary>
    /// Give the strip a gain readout, its hardware gain or level as text and
    /// its name for a screen reader, or take it away with nulls. Set by
    /// <see cref="MainViewModel"/> on Aux In and Line In.
    /// </summary>
    internal void SetGainReadout(string? text, string? name)
    {
        if (_gainReadout == text && _gainReadoutName == name) return;
        _gainReadout = text;
        _gainReadoutName = name;
        Raise(nameof(HasGainReadout));
        if (_showsVolumeReadout) return;
        Raise(nameof(Readout));
        Raise(nameof(ReadoutName));
    }

    /// <summary>The strip has a gain readout.</summary>
    public bool HasGainReadout => _gainReadout is not null;

    // --- a capture input's gain: its source's volume, on a source OpenXLR does not drive ---

    private bool _hasCaptureGain, _captureGainHardware, _applyingCaptureGain, _hasCaptureMute, _captureMuted;
    private double _captureGainDb, _captureGainMinDb = -60, _captureGainMaxDb = 10;

    /// <summary>
    /// The daemon reports a gain for this capture input: its source is not a
    /// Wave unit's, the channel does not carry a unit's input, and the source
    /// is present. The strip then draws the gain and its readout.
    /// </summary>
    public bool HasCaptureGain { get => _hasCaptureGain; private set { if (Set(ref _hasCaptureGain, value)) RaiseCaptureControls(); } }

    /// <summary>
    /// The strip draws the capture input's own gain: it has one, and the
    /// strip draws no Wave unit's gain, which the daemon never pairs with one.
    /// </summary>
    public bool ShowsCaptureGain => _hasCaptureGain && _shownUnitInput == 0 && _extraUnitInput is null;

    private void RaiseCaptureControls()
    {
        Raise(nameof(ShowsCaptureGain));
        Raise(nameof(ShowsCaptureMute));
    }

    /// <summary>
    /// The daemon reports the source's own mute beside the gain. An older
    /// daemon sends the gain alone, and the strip then draws no mute.
    /// </summary>
    public bool HasCaptureMute { get => _hasCaptureMute; private set { if (Set(ref _hasCaptureMute, value)) Raise(nameof(ShowsCaptureMute)); } }

    /// <summary>The strip draws the source's mute: wherever it draws the capture input's own gain, from a daemon that reports one.</summary>
    public bool ShowsCaptureMute => _hasCaptureMute && ShowsCaptureGain;

    /// <summary>
    /// The source's own mute, which silences it for every program that
    /// records it, as the interface's mute does on XLR 1. Pressing it sends
    /// setCaptureMuted at once; the next state confirms it, or puts it back
    /// when the daemon refuses.
    /// </summary>
    public bool CaptureMuted
    {
        get => _captureMuted;
        set
        {
            if (!Set(ref _captureMuted, value) || _applyingCaptureGain || _detached || !_hasCaptureMute) return;
            _ = _client.SetCaptureMutedAsync(Id, value);
        }
    }

    /// <summary>The mute button's name for a screen reader.</summary>
    public string CaptureMuteName => Localizer.Format("MixMuteName", Name);

    private bool _hasOwnClock, _ownClock, _applyingOwnClock;
    private string? _ownClockStatus;

    /// <summary>The daemon reports an own clock for this capture input; an older daemon does not, and the strip draws no switch.</summary>
    public bool HasOwnClock { get => _hasOwnClock; private set => Set(ref _hasOwnClock, value); }

    /// <summary>
    /// The capture input's device runs on its own clock, bridged into the
    /// mixer. Switching it sends setCaptureOwnClock at once; the next state
    /// confirms it, or puts it back when the daemon refuses.
    /// </summary>
    public bool OwnClock
    {
        get => _ownClock;
        set
        {
            if (!Set(ref _ownClock, value) || _applyingOwnClock || _detached || !_hasOwnClock) return;
            _ = _client.SetCaptureOwnClockAsync(Id, value);
        }
    }

    /// <summary>What the bridge does while the switch is on: the delay it adds, or that it waits for the device.</summary>
    public string? OwnClockStatus
    {
        get => _ownClockStatus;
        private set { if (Set(ref _ownClockStatus, value)) { Raise(nameof(HasOwnClockStatus)); Raise(nameof(OwnClockTip)); } }
    }

    /// <summary>The Own clock switch's tooltip: what the switch does, and under it what the bridge does while it runs.</summary>
    public string OwnClockTip => _ownClockStatus is { } status
        ? Localizer.Text("CaptureOwnClockTip") + "\n\n" + status
        : Localizer.Text("CaptureOwnClockTip");

    public bool HasOwnClockStatus => _ownClockStatus is not null;

    /// <summary>Take the daemon's ownClock, or its absence.</summary>
    private void ApplyOwnClock(JsonNode? clock)
    {
        _applyingOwnClock = true;
        try
        {
            HasOwnClock = CaptureSource is not null && clock is JsonObject;
            OwnClock = clock?["on"] is JsonValue on && on.TryGetValue(out bool value) && value;
            OwnClockStatus = OwnClockText(clock);
        }
        finally { _applyingOwnClock = false; }
    }

    /// <summary>The status line for an own clock that is on: the delay and any dropouts, or that it waits; null while off or failed.</summary>
    internal static string? OwnClockText(JsonNode? clock)
    {
        if (clock is not JsonObject || clock["on"] is not JsonValue on || !on.TryGetValue(out bool isOn) || !isOn
            || clock["error"] is JsonValue) return null;
        bool running = clock["running"] is JsonValue r && r.TryGetValue(out bool flag) && flag;
        if (!running || clock["delayMs"] is not JsonValue delayNode || !delayNode.TryGetValue(out double delay))
            return Localizer.Text("CaptureOwnClockWaiting");
        long dropouts = Count(clock["underruns"]) + Count(clock["overruns"]);
        string ms = delay.ToString("0.#", System.Globalization.CultureInfo.CurrentCulture);
        return dropouts > 0 ? Localizer.Format("CaptureOwnClockDropouts", ms, dropouts) : Localizer.Format("CaptureOwnClockRunning", ms);

        static long Count(JsonNode? node) => node is JsonValue v && v.TryGetValue(out long n) ? n : 0;
    }

    /// <summary>The gain is the device's own capture control; otherwise the source's software level.</summary>
    public bool CaptureGainHardware
    {
        get => _captureGainHardware;
        private set { if (Set(ref _captureGainHardware, value)) Raise(nameof(CaptureGainTip)); }
    }

    public double CaptureGainMinDb { get => _captureGainMinDb; private set => Set(ref _captureGainMinDb, value); }
    public double CaptureGainMaxDb { get => _captureGainMaxDb; private set => Set(ref _captureGainMaxDb, value); }

    /// <summary>The capture input's gain in dB; moving it sends setCaptureGain.</summary>
    public double CaptureGainDb
    {
        get => _captureGainDb;
        set
        {
            if (!Set(ref _captureGainDb, value)) return;
            Raise(nameof(CaptureGainText));
            RefreshCaptureReadout();
            if (_applyingCaptureGain || _detached || !_hasCaptureGain) return;
            double v = value;
            string key = $"capgain:{Id}";
            SliderSync.Touch(key);
            SliderSync.SendInOrder(key, () => _ = _client.SetCaptureGainAsync(Id, v));
        }
    }

    public string CaptureGainText => $"{_captureGainDb:0.#} dB";

    /// <summary>The gain slider's name for a screen reader.</summary>
    public string CaptureGainName => Localizer.Format("CaptureGainName", Name);

    /// <summary>What the gain is: the device's own control or the source's software level.</summary>
    public string CaptureGainTip => _captureGainHardware ? Localizer.Text("CaptureGainHardwareTip") : Localizer.Text("CaptureGainSoftwareTip");

    /// <summary>Take the daemon's captureGain, or its absence.</summary>
    private void ApplyCaptureGain(JsonNode? gain)
    {
        bool has = gain is JsonObject && gain["gainDb"] is JsonValue && gain["minDb"] is JsonValue && gain["maxDb"] is JsonValue;
        _applyingCaptureGain = true;
        try
        {
            if (has)
            {
                double min = gain!["minDb"]!.GetValue<double>(), max = gain["maxDb"]!.GetValue<double>();
                // The range first, so the slider does not clamp the new value to
                // the old range, and in the order that never inverts it.
                (min, max) = (Math.Min(min, max), Math.Max(min, max));
                if (min > _captureGainMaxDb) { CaptureGainMaxDb = max; CaptureGainMinDb = min; }
                else { CaptureGainMinDb = min; CaptureGainMaxDb = max; }
                CaptureGainHardware = gain["hardware"]?.GetValue<bool>() ?? false;
                if (!SliderSync.RecentlyTouched($"capgain:{Id}")) CaptureGainDb = gain["gainDb"]!.GetValue<double>();
            }
            // The mute arrives inside the gain, from a daemon that has one.
            bool hasMute = has && gain!["muted"] is JsonValue muted && muted.GetValueKind() is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False;
            if (hasMute) CaptureMuted = gain!["muted"]!.GetValue<bool>();
            HasCaptureMute = hasMute;
            HasCaptureGain = has;
        }
        finally { _applyingCaptureGain = false; }
        RefreshCaptureReadout();
    }

    /// <summary>A capture input with a gain reads it in its readout, the way Aux In reads its level.</summary>
    private void RefreshCaptureReadout()
    {
        if (CaptureSource is null) return;
        if (_hasCaptureGain) SetGainReadout(CaptureGainText, CaptureGainName);
        else SetGainReadout(null, null);
    }

    /// <summary>The readout's text: the input's gain, or the channel's volume while its fader moves and shortly after.</summary>
    public string Readout => _showsVolumeReadout ? VolumeText : _gainReadout ?? "";

    /// <summary>What the readout shows, for a screen reader and its tooltip.</summary>
    public string ReadoutName => _showsVolumeReadout ? Localizer.Format("ChannelVolumeName", Name) : _gainReadoutName ?? "";

    private bool _detached;
    /// <summary>The channel left the mixer; its volume fader sends nothing more.</summary>
    internal void Detach()
    {
        _detached = true;
        _readoutHold?.Dispose();
        _readoutHold = null;
        SliderSync.Forget($"chvol:{Id}");
        SliderSync.Forget($"capgain:{Id}");
        ApplyEq(null, null);
        ApplyNoise(null);
        ApplyDynamics(null, null);
        ApplyChainWidth(null);
    }

    /// <summary>Keep existing send controls in the current mix order.</summary>
    public void SyncSends(IReadOnlyList<string> mixIds)
    {
        var wanted = new HashSet<string>(mixIds);
        for (int i = Sends.Count - 1; i >= 0; i--)
            if (!wanted.Contains(Sends[i].MixId))
            {
                Sends[i].Detach();
                Sends.RemoveAt(i);
            }
        int position = 0;
        foreach (string mixId in mixIds)
        {
            if (!wanted.Remove(mixId)) continue;
            if (position >= Sends.Count || Sends[position].MixId != mixId)
            {
                SendViewModel? existing = Sends.FirstOrDefault(s => s.MixId == mixId);
                if (existing is null) Sends.Insert(position, new SendViewModel(_client, Id, mixId) { Owner = this });
                else Sends.Move(Sends.IndexOf(existing), position);
            }
            position++;
        }
    }

    private bool _visible = true;
    /// <summary>The active device can feed this channel.</summary>
    public bool Visible { get => _visible; set => Set(ref _visible, value); }

    private bool _displayVisible = true;
    /// <summary>The mixer draws this channel's strip; see MainViewModel.RefreshChannelPresentation.</summary>
    public bool DisplayVisible { get => _displayVisible; set => Set(ref _displayVisible, value); }

    private bool _revealed;
    /// <summary>Hidden in the layout editor and drawn faded because Show hidden is on.</summary>
    public bool Revealed { get => _revealed; set => Set(ref _revealed, value); }

    private double _meterL;
    public double MeterL { get => _meterL; set => Set(ref _meterL, Math.Min(value, 1.0)); }
    private double _meterR;
    public double MeterR { get => _meterR; set => Set(ref _meterR, Math.Min(value, 1.0)); }

    public void ApplyFromDaemon(JsonNode n)
    {
        Appearance.Apply(n["appearance"]);
        if (n["name"]?.GetValue<string>() is { Length: > 0 } name) Name = name;
        IsHardware = n["hardware"]?.GetValue<bool>() ?? false;
        Present = n["present"]?.GetValue<bool>() ?? true;
        Binding = ChannelBinding.From(n["binding"]);
        BindingConnected = n["bindingConnected"]?.GetValue<bool>() ?? true;
        BindingWarning = n["bindingWarning"] is JsonValue warning && warning.TryGetValue(out string? text) && text.Length > 0 ? text : null;
        UnitInput = UnitInputInfo.From(n["unitInput"]);
        CaptureSource = n["captureSource"]?.GetValue<string>();
        CaptureConnected = n["captureConnected"]?.GetValue<bool>() ?? false;
        CapturePair = n["capturePair"]?.GetValue<int>() ?? 0;
        CaptureMonoChannel = n["captureMonoChannel"]?.GetValue<int>();
        Microphone = n["microphone"]?.GetValue<bool>() ?? Id is "xlr1" or "xlr2";
        ApplyChainWidth(!IsHardware && n["chainWidth"]?.GetValue<int>() is 1 or 2
            ? n["chainWidth"]!.GetValue<int>() : null);
        if (Inserts is not null) Inserts.CanMicSetup = Microphone;
        int capturePair = CapturePair + 1;
        CaptureLabel = CaptureSource is null ? ""
            : n["captureMonoChannel"]?.GetValue<int>() is int port
                ? CaptureConnected ? Localizer.Format("CaptureConnectedPort", port + 1) : Localizer.Format("CaptureOfflinePort", port + 1)
                : CaptureConnected ? Localizer.Format("CaptureConnectedPair", capturePair) : Localizer.Format("CaptureOfflinePair", capturePair);
        ApplyCaptureGain(n["captureGain"]);
        ApplyOwnClock(n["ownClock"]);
        ApplyLinkedSends(n["linkedSends"]);
        double? volume = n["volume"]?.GetValue<double>();
        HasVolume = volume is not null;
        _applyingVolume = true;
        try
        {
            if (!SliderSync.RecentlyTouched($"chvol:{Id}")) Volume = volume ?? 1.0;
        }
        finally { _applyingVolume = false; }
        var muted = new HashSet<string>();
        if (n["mutedIn"] is JsonArray arr)
            foreach (JsonNode? m in arr) if (m is not null) muted.Add(m.GetValue<string>());

        if (n["levels"] is JsonObject levels)
        {
            foreach (KeyValuePair<string, JsonNode?> kv in levels)
            {
                SendViewModel? send = Sends.FirstOrDefault(s => s.MixId == kv.Key);
                if (send is null) continue;
                send.ApplyFromDaemon(kv.Value?.GetValue<double>() ?? 0.0, muted.Contains(kv.Key));
            }
        }
    }
}

/// <summary>One channel's send into one mix, the fader cell.</summary>
public sealed class SendViewModel : ViewModelBase
{
    private readonly DaemonClient _client;
    private readonly string _channelId;
    private bool _applying;
    private bool _detached;

    internal void Detach()
    {
        _detached = true;
        SliderSync.Forget($"lvl:{_channelId}:{MixId}");
    }

    public SendViewModel(DaemonClient client, string channelId, string mixId)
    {
        _client = client; _channelId = channelId; MixId = mixId; _mixName = mixId;
    }

    public string MixId { get; }

    /// <summary>The channel whose send this is.</summary>
    internal string ChannelId => _channelId;

    /// <summary>The channel that holds this send, which mirrors a move to its other sends while they are linked.</summary>
    internal ChannelViewModel? Owner { get; init; }

    private string _mixName;
    /// <summary>The mix's display name for the row header (the id until the mixes are known).</summary>
    public string MixName { get => _mixName; set => Set(ref _mixName, value); }

    private bool _visible = true;
    public bool Visible { get => _visible; set => Set(ref _visible, value); }

    private bool _displayVisible = true;
    /// <summary>The strip draws this send row; see MainViewModel.RefreshChannelPresentation.</summary>
    public bool DisplayVisible { get => _displayVisible; set => Set(ref _displayVisible, value); }

    private bool _revealed;
    /// <summary>
    /// Its channel or its mix is hidden and drawn faded because Show hidden
    /// is on: how a cell that stands on its own fades.
    /// </summary>
    public bool Revealed { get => _revealed; set => Set(ref _revealed, value); }

    private bool _mixRevealed;
    /// <summary>
    /// Its mix is hidden and drawn faded while its channel is not: how a send
    /// row inside the channel's own strip fades, so a faded strip does not
    /// fade the row a second time.
    /// </summary>
    public bool MixRevealed { get => _mixRevealed; set => Set(ref _mixRevealed, value); }

    private double _level;
    public double Level
    {
        get => _level;
        set
        {
            if (Set(ref _level, value) && !_applying && !_detached)
            {
                double v = value;
                string key = $"lvl:{_channelId}:{MixId}";
                SliderSync.Touch(key);
                SliderSync.SendInOrder(key, () => _ = _client.SetLevelAsync(_channelId, MixId, v));
                Owner?.MirrorLinkedLevel(this, v);
            }
            Raise(nameof(LevelText));
        }
    }

    /// <summary>
    /// Show the level another send of a linked channel moved to. The daemon
    /// writes it to this send too, so nothing is sent; the key counts as
    /// touched, so an older echo does not pull the fader back meanwhile.
    /// </summary>
    internal void ShowLinkedLevel(double level)
    {
        if (_detached) return;
        SliderSync.Touch($"lvl:{_channelId}:{MixId}");
        _applying = true;
        try { Level = level; }
        finally { _applying = false; }
    }
    public string LevelText => $"{_level * 100:0}";

    private bool _muted;
    public bool Muted
    {
        get => _muted;
        set { if (Set(ref _muted, value) && !_applying && !_detached) _ = _client.SetChannelMutedAsync(_channelId, MixId, value); }
    }

    public void ApplyFromDaemon(double level, bool muted)
    {
        _applying = true;
        try
        {
            if (!SliderSync.RecentlyTouched($"lvl:{_channelId}:{MixId}")) Level = level;
            Muted = muted;
        }
        finally { _applying = false; }
    }
}


/// <summary>
/// Keeps sliders responsive against the daemon's echo. Dragging a slider fires
/// its setter for every pixel; unthrottled, each send triggers a state push that
/// snaps the slider to a stale value mid-drag (rubber-banding). Send() batches
/// to a trailing edge every 80 ms, and RecentlyTouched() suppresses applying
/// echoes to a slider for 800 ms after the user moved it.
///
/// A mixer fader (<see cref="SendInOrder"/>) has at most one send in flight.
/// The next one waits for a state pushed after it, or for
/// <see cref="InFlightLimitMs"/>; the daemon pushes a state after every mixer
/// command it takes, while other commands may answer differently, so other
/// sliders keep the plain 80 ms trailing edge. Some commands take
/// the daemon far longer than 80 ms: a virtual mic mix's master rewrites every
/// channel's send into it, about half a second with ten channels. Sending at
/// the timer's pace queued them, the daemon worked through the queue after
/// the drag, and once the 800 ms ran out the slider replayed the old values.
/// A key also counts as touched while its send is in flight, so the echo of
/// a value older than the last one sent never lands. UI-thread only.
/// </summary>
internal static class SliderSync
{
    private static readonly System.Collections.Generic.Dictionary<string, long> Touched = [];   // monotonic ms
    private static readonly System.Collections.Generic.Dictionary<string, Action> Pending = [];
    // When each ordered key's last send went out, until a state pushed after it arrives.
    private static readonly System.Collections.Generic.Dictionary<string, long> InFlight = [];
    private static readonly System.Collections.Generic.HashSet<string> Ordered = [];
    private static DispatcherTimer? _timer;

    /// <summary>How long a send may wait for its state before the next one goes anyway.</summary>
    internal const long InFlightLimitMs = 1500;

    /// <summary>The clock, in milliseconds; tests replace it.</summary>
    internal static Func<long> Now { get; set; } = () => Environment.TickCount64;

    public static void Touch(string key) => Touched[key] = Now();

    public static void Forget(string key)
    {
        Pending.Remove(key);
        Touched.Remove(key);
        InFlight.Remove(key);
        Ordered.Remove(key);
    }

    /// <summary>Send earlier edits before a snapshot or recall on the same connection.</summary>
    public static void FlushPending()
    {
        foreach (string key in System.Linq.Enumerable.ToList(Pending.Keys)) Flush(key);
    }

    public static void Flush(string key)
    {
        if (!Pending.Remove(key, out Action? send)) return;
        if (Ordered.Contains(key)) InFlight[key] = Now();
        send();
    }

    /// <summary>A recalled state must replace values touched before the recall.</summary>
    public static void ReleaseTouchGuards()
    {
        Touched.Clear();
        InFlight.Clear();
    }

    public static bool RecentlyTouched(string key)
        => Touched.TryGetValue(key, out long t) && Now() - t < 800
            || Ordered.Contains(key) && (Pending.ContainsKey(key) || Waiting(key));

    /// <summary>
    /// A state the daemon pushed has been applied. <paramref name="receivedAt"/>
    /// is when it arrived, on <see cref="Now"/>: it answers every send that
    /// went out before then, so those keys may send again.
    /// </summary>
    public static void StateArrived(long receivedAt)
    {
        foreach (string key in System.Linq.Enumerable.ToList(InFlight.Keys))
            if (InFlight[key] < receivedAt) InFlight.Remove(key);
    }

    public static void Send(string key, Action send)
    {
        Ordered.Remove(key);
        Queue(key, send);
    }

    /// <summary>
    /// <see cref="Send"/> for a mixer command, which the daemon answers with a
    /// state: the value waits while the key's previous send is unanswered.
    /// </summary>
    public static void SendInOrder(string key, Action send)
    {
        Ordered.Add(key);
        Queue(key, send);
    }

    private static void Queue(string key, Action send)
    {
        Pending[key] = send;
        _timer ??= CreateTimer();
        if (!_timer.IsEnabled) _timer.Start();
    }

    /// <summary>Send every pending value whose key has nothing in flight; true when nothing is left pending.</summary>
    internal static bool Tick()
    {
        foreach (string key in System.Linq.Enumerable.ToList(Pending.Keys)) TryFlush(key);
        return Pending.Count == 0;
    }

    /// <summary>Send the key's pending value unless its previous send is unanswered; true when it went.</summary>
    internal static bool TryFlush(string key)
    {
        if (!Pending.ContainsKey(key) || Waiting(key)) return false;
        Flush(key);
        return true;
    }

    private static bool Waiting(string key)
    {
        if (!InFlight.TryGetValue(key, out long sent)) return false;
        if (Now() - sent < InFlightLimitMs) return true;
        InFlight.Remove(key);
        return false;
    }

    private static DispatcherTimer CreateTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        timer.Tick += (_, _) =>
        {
            if (Tick()) timer.Stop();
        };
        return timer;
    }
}

/// <summary>One attached supported interface in the device picker.</summary>
public sealed record DetectedDeviceItem(string UsbId, string Name, bool Active)
{
    public override string ToString() => Name;
}
