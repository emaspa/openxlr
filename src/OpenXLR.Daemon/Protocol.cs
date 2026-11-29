using System.Reflection;
using System.Text.Json.Serialization;
using OpenXLR.Core.Devices;
using OpenXLR.Core.Mixing;

namespace OpenXLR.Daemon;

// The OpenXLR daemon control protocol: JSON messages over a WebSocket at
// the private Unix socket, using /ws. Clients (Avalonia UI, OpenDeck plugin, CLI) connect,
// receive a "state" message immediately and on every change, and send commands.
// One connection carries both the hardware controls and the submixer, so a
// fader move by one client is broadcast to all. camelCase on the wire.

/// <summary>Command from a client to the daemon.</summary>
public sealed record Command
{
    /// <summary>
    /// Command name. <see cref="WebSocketHub"/> owns dispatch; the command
    /// table in docs/api.md is the canonical public list so this DTO cannot
    /// drift into a second protocol specification.
    /// </summary>
    [JsonPropertyName("cmd")] public string Cmd { get; init; } = "";

    /// <summary>
    /// Optional correlation id. When present, a mixer command is answered
    /// with a <c>commandResult</c> message carrying it, after the state that
    /// reflects the outcome, so an editor can wait for the acknowledgement.
    /// </summary>
    [JsonPropertyName("requestId")] public string? RequestId { get; init; }

    /// <summary>"undo" / "redo": the step id the client showed, so a history another client changed first is refused.</summary>
    [JsonPropertyName("step")] public System.Text.Json.JsonElement Step { get; init; }

    /// <summary>For "set": the control name (see <see cref="ControlNames"/>).</summary>
    [JsonPropertyName("control")] public string? Control { get; init; }

    /// <summary>The value: number for levels, bool for toggles.</summary>
    [JsonPropertyName("value")] public System.Text.Json.JsonElement Value { get; init; }

    /// <summary>"setMixing": true asks for a dry run, which changes nothing.</summary>
    [JsonPropertyName("check")] public System.Text.Json.JsonElement Check { get; init; }

    /// <summary>Mixer commands: which channel.</summary>
    [JsonPropertyName("channel")] public string? Channel { get; init; }

    /// <summary>Mixer commands: which mix.</summary>
    [JsonPropertyName("mix")] public string? Mix { get; init; }

    /// <summary>Exclusive group commands: the group's stable id.</summary>
    [JsonPropertyName("group")] public string? Group { get; init; }

    /// <summary>setLayoutOrder: complete ordered lists of editable stable IDs; setExclusiveGroup: the members.</summary>
    [JsonPropertyName("channels")] public List<string>? Channels { get; init; }
    [JsonPropertyName("mixes")] public List<string>? Mixes { get; init; }

    /// <summary>setLayoutAppearance: a headphone output, <c>phones1</c> or <c>phones2</c>, instead of a channel or mix.</summary>
    [JsonPropertyName("output")] public string? Output { get; init; }

    /// <summary>createChannel and createMix: the new item's icon, as setLayoutAppearance takes it.</summary>
    [JsonPropertyName("icon")] public string? Icon { get; init; }

    /// <summary>setLayoutAppearance: the channel's or mix's icon, colour and hidden flag.</summary>
    [JsonPropertyName("appearance")] public LayoutAppearance? Appearance { get; init; }

    /// <summary>"assignStream": the PipeWire stream (sink-input) id to route.</summary>
    [JsonPropertyName("streamId")] public int? StreamId { get; init; }

    /// <summary>Browser companion session, assigned to its authenticated WebSocket.</summary>
    [JsonPropertyName("session")] public string? Session { get; init; }
    [JsonPropertyName("tabId")] public int? TabId { get; init; }
    /// <summary>assignBrowserTab: the origin the caller saw when it selected the tab.</summary>
    [JsonPropertyName("site")] public string? Site { get; init; }
    [JsonPropertyName("tabs")] public List<BrowserTabRegistration>? Tabs { get; init; }
    [JsonPropertyName("remember")] public System.Text.Json.JsonElement Remember { get; init; }

    /// <summary>
    /// "setMonitorOutput": PipeWire node.name (null disconnects);
    /// "setMonitorFeed": the selected output whose feed changes (with "mix");
    /// "setMonitorIdleRelease": the selected Bluetooth output (with "enabled");
    /// "setActiveDevice": the interface's instance id or vvvv:pppp model id; or
    /// "setWaveInterfaceEnabled" / "setWaveControl": an instance id from waveInterfaces.
    /// </summary>
    [JsonPropertyName("device")] public string? Device { get; init; }

    /// <summary>For "setWaveInterfaceEnabled": keep capture channels and their chains when disabling the unit.</summary>
    [JsonPropertyName("keepChannels")] public System.Text.Json.JsonElement KeepChannels { get; init; }

    /// <summary>For "setMonitorOutputs": every output the monitor mix should feed.</summary>
    [JsonPropertyName("devices")] public List<string>? Devices { get; init; }

    /// <summary>For "assignApp": the application identity to route.</summary>
    [JsonPropertyName("identity")] public string? Identity { get; init; }

    /// <summary>For "assignApp": display label when pre-registering an app.</summary>
    [JsonPropertyName("label")] public string? Label { get; init; }

    /// <summary>"setEnforcedDefaults": devices to hold as system defaults (null = don't enforce).</summary>
    [JsonPropertyName("sink")] public string? Sink { get; init; }
    [JsonPropertyName("source")] public string? Source { get; init; }
    /// <summary>Zero-based stereo pair for createCaptureChannel or setCaptureSource, default 0.</summary>
    [JsonPropertyName("capturePair")] public int CapturePair { get; init; }
    /// <summary>Optional zero-based mono port for capture commands or setInputBinding, fed to both sides; requires pair 0.</summary>
    [JsonPropertyName("captureMonoChannel")] public int? CaptureMonoChannel { get; init; }

    /// <summary>"saveProfile" / "loadProfile" / "deleteProfile": the profile name;
    /// "setRecallOnConnect": the profile to recall on connect, empty to clear.</summary>
    [JsonPropertyName("name")] public string? Name { get; init; }

    /// <summary>"setInserts": the channel's whole insert chain, in order.</summary>
    [JsonPropertyName("inserts")] public List<InsertDefinition>? Inserts { get; init; }

    /// <summary>"soundCheck": record, loop, live or stop.</summary>
    [JsonPropertyName("action")] public string? Action { get; init; }

    /// <summary>"setInsertParam" / "setInsertBypass" / "setInsertOwnBlock" / "setInsertWindowsHost" / "renameInsert": which insert.</summary>
    [JsonPropertyName("insertId")] public string? InsertId { get; init; }

    /// <summary>"setInsertParam": the control port symbol.</summary>
    [JsonPropertyName("symbol")] public string? Symbol { get; init; }

    /// <summary>"setEq": the whole EQ, <c>{enabled, bands: [{enabled, type, frequency, gain, q}, ...]}</c>, with 1 to 16 bands.</summary>
    [JsonPropertyName("eq")] public System.Text.Json.JsonElement Eq { get; init; }

    /// <summary>"saveEqProfile": the bands to save, each as <c>setEq</c> carries them, 1 to 16.</summary>
    [JsonPropertyName("bands")] public System.Text.Json.JsonElement Bands { get; init; }

    /// <summary>"saveEqProfile": gain of the whole curve in dB, zero when omitted.</summary>
    [JsonPropertyName("gainDb")] public System.Text.Json.JsonElement GainDb { get; init; }

    /// <summary>"saveEqProfile": replace a saved profile of that name rather than refuse it.</summary>
    [JsonPropertyName("replace")] public bool? Replace { get; init; }

    /// <summary>"renameEqProfile": the saved profile's new name.</summary>
    [JsonPropertyName("newName")] public string? NewName { get; init; }

    /// <summary>"loadEqProfile": the profile's id from <c>eqProfiles</c>, <c>builtin:</c> and a key or <c>saved:</c> and a name.</summary>
    [JsonPropertyName("profile")] public string? Profile { get; init; }

    /// <summary>"setEqBand": which existing band, 1 to 16.</summary>
    [JsonPropertyName("band")] public int? Band { get; init; }

    /// <summary>"setEqBand", "setNoiseRemoval", "setVoiceChanger", "setCompressor" and "setExpander": the fields that change; an absent one is kept. "setMonitorIdleRelease": required.</summary>
    [JsonPropertyName("enabled")] public bool? Enabled { get; init; }
    /// <summary>"setNoiseRemoval": <c>rnnoise</c> or <c>deepfilternet</c>.</summary>
    [JsonPropertyName("engine")] public string? Engine { get; init; }
    /// <summary>"setNoiseRemoval": the most the noise is turned down, 0 to 100 dB.</summary>
    [JsonPropertyName("strength")] public double? Strength { get; init; }
    /// <summary>"setVoiceChanger": one of the voices, from <c>custom</c> to <c>witch</c>.</summary>
    [JsonPropertyName("voice")] public string? Voice { get; init; }
    /// <summary>"setVoiceChanger": the custom voice's pitch shift, -12 to 12 semitones.</summary>
    [JsonPropertyName("pitch")] public double? Pitch { get; init; }
    /// <summary>"setVoiceChanger": the custom voice's formant shift, -12 to 12 semitones.</summary>
    [JsonPropertyName("formant")] public double? Formant { get; init; }
    /// <summary>"setCompressor" and "setExpander": the threshold in dBFS.</summary>
    [JsonPropertyName("threshold")] public double? Threshold { get; init; }
    /// <summary>"setCompressor" and "setExpander": the ratio, 1 to 20.</summary>
    [JsonPropertyName("ratio")] public double? Ratio { get; init; }
    /// <summary>"setCompressor" and "setExpander": the attack in milliseconds.</summary>
    [JsonPropertyName("attack")] public double? Attack { get; init; }
    /// <summary>"setCompressor" and "setExpander": the release in milliseconds.</summary>
    [JsonPropertyName("release")] public double? Release { get; init; }
    /// <summary>"setCompressor": the soft knee's width in dB.</summary>
    [JsonPropertyName("knee")] public double? Knee { get; init; }
    /// <summary>"setCompressor": the make-up gain in dB.</summary>
    [JsonPropertyName("makeup")] public double? Makeup { get; init; }
    /// <summary>"setExpander": the most it turns the microphone down, in dB.</summary>
    [JsonPropertyName("range")] public double? Range { get; init; }
    /// <summary>"setExpander": the hold in milliseconds.</summary>
    [JsonPropertyName("hold")] public double? Hold { get; init; }
    [JsonPropertyName("type")] public string? Type { get; init; }
    [JsonPropertyName("frequency")] public double? Frequency { get; init; }
    [JsonPropertyName("gain")] public double? Gain { get; init; }
    [JsonPropertyName("q")] public double? Q { get; init; }

    /// <summary>Plugin installs and folder management, and importClip: the file or directory the user picked, absolute.</summary>
    [JsonPropertyName("path")] public string? Path { get; init; }

    /// <summary>Soundboard commands: the clip's id.</summary>
    [JsonPropertyName("clip")] public string? Clip { get; init; }

    /// <summary>importClip, updateClip and renameClipPage: a soundboard page, empty for the default page.</summary>
    [JsonPropertyName("page")] public string? Page { get; init; }

    /// <summary>importSoundboard: add the archive's clips to the library (true) or replace the library with them (false).</summary>
    [JsonPropertyName("merge")] public bool? Merge { get; init; }

    /// <summary>setClipOrder: every clip id once, in the order clients draw them.</summary>
    [JsonPropertyName("clips")] public List<string>? Clips { get; init; }

    /// <summary>playClip and updateClip: overlap, restart, toggle or hold.</summary>
    [JsonPropertyName("mode")] public string? Mode { get; init; }

    /// <summary>updateClip: start over at the end instead of stopping.</summary>
    [JsonPropertyName("loop")] public bool? Loop { get; init; }

    /// <summary>updateClip: #RRGGBB, or empty to clear it.</summary>
    [JsonPropertyName("colour")] public string? Colour { get; init; }

    /// <summary>
    /// Plugin format: native-editor compatibility rules identify a plugin by
    /// format and stable id. For createMix, the mix kind: virtualMic (the
    /// default) or monitor.
    /// </summary>
    [JsonPropertyName("kind")] public string? Kind { get; init; }
    [JsonPropertyName("plugin")] public string? Plugin { get; init; }
    /// <summary>True blocks the editor, false allows it, null follows the release default.</summary>
    [JsonPropertyName("blocked")] public bool? Blocked { get; init; }
}

public sealed record NativeEditorRulesMessage(
    [property: JsonPropertyName("rules")] IReadOnlyList<NativeEditorRuleState> Rules,
    [property: JsonPropertyName("error")] string? Error)
{
    [JsonPropertyName("type")] public string Type => "nativeEditorRules";
}

public sealed record NativeEditorRulesChangedMessage
{
    [JsonPropertyName("type")] public string Type => "nativeEditorRulesChanged";
}

/// <summary>
/// Reply to "getPluginSetup", "setPluginWineTrace" or "setWindowsHostDefault":
/// installation and scanner settings. After "setWindowsHostDefault" it also
/// goes to every client.
/// </summary>
public sealed record PluginSetupMessage(PluginSetup Setup)
{
    [JsonPropertyName("type")] public string Type => "pluginSetup";
    [JsonPropertyName("searchDirectories")] public IReadOnlyList<PluginSearchDirectory> SearchDirectories => Setup.SearchDirectories;
    [JsonPropertyName("searchPathWarning")] public string? SearchPathWarning => Setup.SearchPathWarning;
    [JsonPropertyName("hostInstalled")] public bool HostInstalled => Setup.HostInstalled;
    /// <summary>Whether the build has the Windows plugin host that "setInsertWindowsHost" moves an insert to.</summary>
    [JsonPropertyName("windowsHostInstalled")] public bool WindowsHostInstalled => Setup.WindowsHostInstalled;
    /// <summary>
    /// The host an insert of a Windows plugin runs on while it follows the
    /// default, "yabridge" or "openxlr", as the daemon had it when this
    /// message was made. Set with "setWindowsHostDefault".
    /// </summary>
    [JsonPropertyName("windowsHostDefault")] public string WindowsHostDefault { get; init; } = OpenXLR.Core.Mixing.WindowsPluginHost.Default;
    /// <summary>How many inserts run through yabridge, pinned, held or following the default.</summary>
    [JsonPropertyName("yabridgeInserts")] public int YabridgeInserts => Setup.YabridgeInserts;
    [JsonPropertyName("lv2Directory")] public string Lv2Directory => Setup.Lv2Directory;
    [JsonPropertyName("clapDirectory")] public string ClapDirectory => Setup.ClapDirectory;
    [JsonPropertyName("vst3Directory")] public string Vst3Directory => Setup.Vst3Directory;
    /// <summary>yabridgectl's version when it is installed, else null.</summary>
    [JsonPropertyName("yabridge")] public string? Yabridge => Setup.YabridgeVersion;
    [JsonPropertyName("wine")] public bool Wine => Setup.Wine;
    [JsonPropertyName("windowsDirectories")] public IReadOnlyList<string> WindowsDirectories => Setup.WindowsDirectories;
    /// <summary>Wine's own plugin folders that hold a plugin and are not bridged yet.</summary>
    [JsonPropertyName("wineFolders")] public IReadOnlyList<string> WineFolders => Setup.WineFolders;
    [JsonPropertyName("wineVersion")] public string? WineVersion => Setup.WineVersion;
    [JsonPropertyName("wineTrace")] public bool WineTrace => Setup.WineTrace;
    /// <summary>What to know before opening a bridged plugin's own editor, or null.</summary>
    [JsonPropertyName("windowsEditorNote")] public string? WindowsEditorNote => Setup.WindowsEditorNote;
    [JsonPropertyName("memoryLockLimitBytes")] public long? MemoryLockLimitBytes => Setup.MemoryLockLimitBytes;
    [JsonPropertyName("memoryLockHardLimitBytes")] public long? MemoryLockHardLimitBytes => Setup.MemoryLockHardLimitBytes;
    [JsonPropertyName("memoryLockNote")] public string? MemoryLockNote => Setup.MemoryLockNote;
    [JsonPropertyName("skippedFailedCount")] public int SkippedFailedCount => Setup.SkippedScans.Count;
    [JsonPropertyName("skippedFailedBundles")] public IReadOnlyList<PluginSkippedBundle> SkippedFailedBundles => Setup.SkippedScans.Bundles;
    [JsonPropertyName("bridgeProvider")] public string BridgeProvider => Setup.BridgeProvider;
    [JsonPropertyName("bridgeDirectory")] public string? BridgeDirectory => Setup.BridgeDirectory;
    [JsonPropertyName("windowsPluginDirectory")] public string? WindowsPluginDirectory => Setup.WindowsPluginDirectory;
    [JsonPropertyName("windowsImportDirectory")] public string? WindowsImportDirectory => Setup.WindowsImportDirectory;
    [JsonIgnore] public PluginSetup Setup { get; } = Setup;
}

/// <summary>Files in one registered Windows plugin folder, including excluded files.</summary>
public sealed record WindowsPluginFilesMessage(WindowsPluginFiles Result)
{
    [JsonPropertyName("type")] public string Type => "windowsPluginFiles";
    [JsonPropertyName("ok")] public bool Ok => Result.Ok;
    [JsonPropertyName("message")] public string Message => Result.Message;
    [JsonPropertyName("plugins")] public IReadOnlyList<WindowsPluginFile> Plugins => Result.Plugins;
    [JsonIgnore] public WindowsPluginFiles Result { get; } = Result;
}

/// <summary>Reply to plugin installation, folder management, sync and rescan: what happened, and what the catalogue gained.</summary>
public sealed record PluginInstallMessage(bool Ok, string Message, IReadOnlyList<string> Installed, int Added, int Total)
{
    [JsonPropertyName("type")] public string Type => "pluginInstall";
    [JsonPropertyName("ok")] public bool Ok { get; } = Ok;
    /// <summary>A sentence or two for the user.</summary>
    [JsonPropertyName("message")] public string Message { get; } = Message;
    /// <summary>The bundles or directories installed, by name.</summary>
    [JsonPropertyName("installed")] public IReadOnlyList<string> Installed { get; } = Installed;
    /// <summary>Plugins in the catalogue now that were not before.</summary>
    [JsonPropertyName("added")] public int Added { get; } = Added;
    [JsonPropertyName("total")] public int Total { get; } = Total;
}

/// <summary>Reply to "getSoundboard": the same object the state carries as <c>mixer.soundboard</c>.</summary>
public sealed record SoundboardMessage(
    [property: JsonPropertyName("soundboard")] SoundboardState Soundboard)
{
    [JsonPropertyName("type")] public string Type => "soundboard";
}

/// <summary>Reply to "importClip": whether the clip was added, a sentence, and the new clip's id.</summary>
public sealed record ClipImportMessage(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("clip"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Clip)
{
    [JsonPropertyName("type")] public string Type => "clipImport";
}

/// <summary>Reply to "exportSoundboard": whether the archive was written, a sentence, how many clips it holds and each clip left out.</summary>
public sealed record SoundboardExportMessage(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("clips")] int Clips,
    [property: JsonPropertyName("skipped")] IReadOnlyList<string> Skipped)
{
    [JsonPropertyName("type")] public string Type => "soundboardExport";
}

/// <summary>
/// Reply to "importSoundboard": whether any clip was imported, a sentence,
/// the ids added, the clips that took a new id (the archive's id to the new
/// one), each clip left out, and whether the library was replaced.
/// </summary>
public sealed record SoundboardImportMessage(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("clips")] IReadOnlyList<string> Clips,
    [property: JsonPropertyName("renamed")] IReadOnlyDictionary<string, string> Renamed,
    [property: JsonPropertyName("skipped")] IReadOnlyList<string> Skipped,
    [property: JsonPropertyName("replaced")] bool Replaced)
{
    [JsonPropertyName("type")] public string Type => "soundboardImport";
}

/// <summary>
/// Reply to "restoreStarterSounds": whether it went through, which it does
/// also when no starter clip is missing, a sentence, the ids added and each
/// clip left out.
/// </summary>
public sealed record StarterSoundsMessage(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("clips")] IReadOnlyList<string> Clips,
    [property: JsonPropertyName("skipped")] IReadOnlyList<string> Skipped)
{
    [JsonPropertyName("type")] public string Type => "starterSounds";
}

/// <summary>Reply to "listPlugins": everything the insert picker can offer.</summary>
public sealed record PluginsMessage
{
    public PluginsMessage(IReadOnlyList<PluginInfo> plugins) => Plugins = plugins;

    [JsonPropertyName("type")] public string Type => "plugins";
    [JsonPropertyName("plugins")] public IReadOnlyList<PluginInfo> Plugins { get; }
}

/// <summary>Full-state push from the daemon to all clients.</summary>
public sealed record StateMessage
{
    [JsonPropertyName("type")] public string Type => "state";
    /// <summary>
    /// The daemon's own version, so a client can tell when it is talking to
    /// a daemon left running across a package upgrade (the UI shows a
    /// restart prompt; a daemon older than 0.1.13 omits the field).
    /// </summary>
    [JsonPropertyName("daemonVersion")] public string? DaemonVersion { get; init; }
    /// <summary>The running assembly's build identity, for installation diagnostics.</summary>
    [JsonPropertyName("daemonBuildId")] public string DaemonBuildId { get; init; } = OpenXLR.Daemon.DaemonVersion.BuildId;
    /// <summary>The informational version, including the source revision when stamped by the build.</summary>
    [JsonPropertyName("daemonBuildVersion")] public string DaemonBuildVersion => OpenXLR.Daemon.DaemonVersion.BuildVersion;
    /// <summary>
    /// A condition the user should know about, in one sentence, or null:
    /// today, mixer settings that cannot be written to disk. Clients show
    /// it where they show the daemon's status.
    /// </summary>
    [JsonPropertyName("warning")] public string? Warning { get; init; }
    [JsonPropertyName("connected")] public bool Connected { get; init; }
    [JsonPropertyName("device")] public DeviceDescriptor? Device { get; init; }
    /// <summary>Every attached unit and every remembered additional one, with its role and state.</summary>
    [JsonPropertyName("waveInterfaces")] public IReadOnlyList<WaveInterfaceState>? WaveInterfaces { get; init; }
    [JsonPropertyName("capabilities")] public DeviceCapabilities? Capabilities { get; init; }
    [JsonPropertyName("state")] public DeviceState? State { get; init; }
    /// <summary>
    /// The driven unit's audio card as last checked: its profile, whether the
    /// profile has a capture node, a switch the daemon made and a problem
    /// for the user (see <see cref="OpenXLR.Core.Mixing.CardProfileWatch"/>).
    /// Absent until the card is found, and while the software mixer is off.
    /// </summary>
    [JsonPropertyName("cardProfile")] public OpenXLR.Core.Mixing.CardProfileStatus? CardProfile { get; init; }
    /// <summary>The ducking setup and where it runs (see <see cref="DuckingState"/>); set whenever the daemon runs.</summary>
    [JsonPropertyName("ducking")] public DuckingState? Ducking { get; init; }
    /// <summary>Submixer state; null until the mixer graph is built.</summary>
    [JsonPropertyName("mixer")] public MixerState? Mixer { get; init; }
    /// <summary>
    /// True while the submixer is on but its graph is not built because the
    /// audio server did not answer at startup; the daemon keeps retrying.
    /// </summary>
    [JsonPropertyName("mixerWaiting")] public bool MixerWaiting { get; init; }
    /// <summary>
    /// True while <see cref="MixerWaiting"/> is a lost graph's rebuild, after
    /// the audio server restarted or lost one of the mixer's devices, rather
    /// than a startup build it did not answer.
    /// </summary>
    [JsonPropertyName("mixerRebuilding")] public bool MixerRebuilding { get; init; }

    /// <summary>
    /// Every selectable sink and source in the graph, real or virtual, so
    /// clients can offer output and input pickers. Null when the mixer is off.
    /// </summary>
    [JsonPropertyName("devices")] public IReadOnlyList<AudioNode>? Devices { get; init; }

    /// <summary>Saved profile names, so any client can offer recall.</summary>
    [JsonPropertyName("profiles")] public IReadOnlyList<string>? Profiles { get; init; }
    /// <summary>
    /// The profile last recalled or saved for the active device, or null.
    /// A bookkeeping value: later manual changes do not clear it, so a
    /// client shows it as "last recalled", not "state matches".
    /// </summary>
    [JsonPropertyName("activeProfile")] public string? ActiveProfile { get; init; }
    /// <summary>
    /// The profile recalled whenever the active device connects fresh
    /// (daemon start, replug, switch to it), or null when none is set.
    /// </summary>
    [JsonPropertyName("recallOnConnect")] public string? RecallOnConnect { get; init; }

    /// <summary>
    /// The microphone EQ profiles any client can load: the built-in ones,
    /// then the saved ones, each with its id, name and bands.
    /// </summary>
    [JsonPropertyName("eqProfiles")] public IReadOnlyList<EqProfileEntry>? EqProfiles { get; init; }
    /// <summary>Why the saved EQ profiles are not all listed, or null.</summary>
    [JsonPropertyName("eqProfileProblem")] public EqProfileProblem? EqProfileProblem { get; init; }

    /// <summary>Every attached supported interface, so clients can offer a picker.</summary>
    [JsonPropertyName("detected")] public IReadOnlyList<DetectedDevice>? Detected { get; init; }

    /// <summary>The undo history's two ends (see <see cref="HistoryState"/>); absent from an older daemon.</summary>
    [JsonPropertyName("history")] public HistoryState? History { get; init; }
}

/// <summary>
/// The undo history as clients see it: the step <c>undo</c> and the step
/// <c>redo</c> would take, each null when there is none, how many steps each
/// side holds, and one sentence about the last undo or redo when it skipped
/// something, null otherwise. <see cref="UndoNext"/> and
/// <see cref="RedoNext"/> name the few steps after those, in the order they
/// would be taken.
/// </summary>
public sealed record HistoryState(
    [property: JsonPropertyName("undo"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] HistoryStepInfo? Undo,
    [property: JsonPropertyName("redo"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] HistoryStepInfo? Redo,
    [property: JsonPropertyName("undoSteps")] int UndoSteps,
    [property: JsonPropertyName("redoSteps")] int RedoSteps,
    [property: JsonPropertyName("note"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Note)
{
    /// <summary>Up to <see cref="MixHistory.NextSteps"/> undo steps after <see cref="Undo"/>, newest first; null when there are none.</summary>
    [JsonPropertyName("undoNext")]
    public IReadOnlyList<HistoryStepInfo>? UndoNext { get; init; }

    /// <summary>Up to <see cref="MixHistory.NextSteps"/> redo steps after <see cref="Redo"/>, in the order redo takes them; null when there are none.</summary>
    [JsonPropertyName("redoNext")]
    public IReadOnlyList<HistoryStepInfo>? RedoNext { get; init; }
}

/// <summary>
/// One step: its id for the <c>step</c> guard, its kind with the ids it
/// names, how many things a burst joined, and an English label. A hardware
/// step names its <see cref="Control"/>, and the additional interface it
/// changed in <see cref="Unit"/>.
/// </summary>
public sealed record HistoryStepInfo(
    [property: JsonPropertyName("step")] long Step,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("channel")] string? Channel,
    [property: JsonPropertyName("mix")] string? Mix,
    [property: JsonPropertyName("group")] string? Group,
    [property: JsonPropertyName("count")] int Count,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("control")] string? Control = null,
    [property: JsonPropertyName("unit")] string? Unit = null)
{
    /// <summary>The insert an insert step names, in the chain of its <see cref="Channel"/> or <see cref="Mix"/>.</summary>
    [JsonPropertyName("insert")]
    public string? Insert { get; init; }

    /// <summary>
    /// The value the step's one change holds now, when the step changes
    /// exactly one thing and that value is a number or a boolean; null
    /// otherwise. On the undo side it is the value the step left, on the
    /// redo side the value undo put back.
    /// </summary>
    [JsonPropertyName("from")]
    public object? From { get; init; }

    /// <summary>The value taking the step writes, under the same rule as <see cref="From"/>.</summary>
    [JsonPropertyName("to")]
    public object? To { get; init; }
}

/// <summary>
/// Ducking, present whenever the daemon runs, on any device or none: the
/// user's setup (<see cref="Enabled"/> to <see cref="Speed"/>), where it
/// should run (<see cref="Processing"/>) and what runs it now
/// (<see cref="Backend"/>: <c>device</c> while the unit runs it, on or off,
/// <c>software</c> while the native stages exist, null otherwise), the
/// software side (<see cref="Available"/>, <see cref="Error"/>), and the
/// primary unit's side in <see cref="Device"/>, null unless that unit has
/// hardware ducking.
/// </summary>
public sealed record DuckingState
{
    [JsonPropertyName("enabled")] public bool Enabled { get; init; }
    /// <summary>The key channels, one to eight, in the order chosen.</summary>
    [JsonPropertyName("keys")] public IReadOnlyList<string> Keys { get; init; } = [];
    /// <summary>The first key, for clients from before several keys.</summary>
    [JsonPropertyName("key")] public string Key { get; init; } = "";
    [JsonPropertyName("channels")] public IReadOnlyList<string> Channels { get; init; } = [];
    [JsonPropertyName("mixes")] public IReadOnlyList<string> Mixes { get; init; } = [];
    // A preset word or a number (an attack and release object for the
    // speed), in the form the setup was given.
    [JsonPropertyName("sensitivity")] public DuckingLevel Sensitivity { get; init; } = ProDucking.Medium;
    [JsonPropertyName("amount")] public DuckingLevel Amount { get; init; } = ProDucking.Medium;
    [JsonPropertyName("speed")] public DuckingSpeed Speed { get; init; } = ProDucking.Medium;
    [JsonPropertyName("processing")] public string Processing { get; init; } = ProDucking.Device;
    [JsonPropertyName("backend"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? Backend { get; init; }
    [JsonPropertyName("available")] public bool Available { get; init; }
    [JsonPropertyName("error"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? Error { get; init; }
    [JsonPropertyName("device"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] public DuckingDevice? Device { get; init; }

    public static DuckingState From(DuckingStateSnapshot s) => new()
    {
        Enabled = s.Setup.Enabled, Keys = OpenXLR.Core.DuckingScene.KeysOf(s.Setup) ?? [], Key = OpenXLR.Core.DuckingScene.KeysOf(s.Setup)?.FirstOrDefault() ?? "",
        Channels = s.Setup.Channels, Mixes = s.Setup.Mixes,
        Sensitivity = s.Setup.Sensitivity, Amount = s.Setup.Amount, Speed = s.Setup.Speed, Processing = s.Setup.Processing,
        Backend = s.Backend, Available = s.Available, Error = s.Error,
        Device = s.Device is not { } d ? null : new DuckingDevice
        {
            Unit = d.Unit, Name = d.Name, Firmware = d.Firmware, Ready = d.Ready, Reason = d.Reason, Note = d.Note,
            Outputs = d.Outputs, Held = d.Held, Readback = d.Readback,
        },
    };
}

/// <summary>
/// The primary unit's side of ducking, in the microphone EQ's shape: which
/// unit, whether it can run the setup (<see cref="Ready"/>, and when not, a
/// <see cref="Reason"/> word and a <see cref="Note"/> sentence), the outputs
/// it would duck for this setup (<see cref="Outputs"/>, given even when not
/// ready), whether it holds the last target posted to it
/// (<see cref="Held"/>), and its last read decoded.
/// </summary>
public sealed record DuckingDevice
{
    [JsonPropertyName("unit")] public string Unit { get; init; } = "";
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("firmware"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? Firmware { get; init; }
    [JsonPropertyName("ready")] public bool Ready { get; init; }
    [JsonPropertyName("reason"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? Reason { get; init; }
    [JsonPropertyName("note"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? Note { get; init; }
    [JsonPropertyName("outputs")] public IReadOnlyList<string> Outputs { get; init; } = [];
    [JsonPropertyName("held")] public bool Held { get; init; }
    [JsonPropertyName("readback"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] public DuckingReadback? Readback { get; init; }
}

public sealed record DetectedDevice(
    [property: JsonPropertyName("usbId")] string UsbId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("active")] bool Active);

/// <summary>
/// The connected interface. <c>Note</c> is a sentence about how this unit is
/// driven that differs from the usual, or null: today, an XLR Dock whose
/// card lacks a mixer control and takes it through the config block, an XLR
/// Dock MK.2 that answered on its other USB control bank or on neither, or a
/// Wave XLR, Wave:3 or Wave:1 whose ALSA card was not found. <c>Firmware</c>
/// is the version the unit reports, null on a model where it is not read;
/// the Wave:3, the Wave:1, the MK.2 family, the Wave:3 MK.2 (in its own
/// numbering) and the Wave XLR Pro report one.
/// </summary>
public sealed record DeviceDescriptor(string Vendor, string Model, string UsbId, string? Note = null, string? Firmware = null);

/// <summary>
/// Live levels, sent far more often than full state and kept deliberately small:
/// ids are "ch:&lt;channel&gt;" and "mix:&lt;mix&gt;", values are peaks in 0..1.
/// </summary>
public sealed record MetersMessage
{
    public MetersMessage(IReadOnlyDictionary<string, double[]> levels) => Levels = levels;

    [JsonPropertyName("type")] public string Type => "meters";
    [JsonPropertyName("levels")] public IReadOnlyDictionary<string, double[]> Levels { get; }
}

/// <summary>
/// A Sound Check take's waveform: broadcast once when the helper finishes a
/// take, and the reply to <c>getSoundCheckTake</c>. Without a take the
/// channel is null, the take 0 and the peaks empty.
/// </summary>
public sealed record SoundCheckTakeMessage(
    [property: JsonPropertyName("channel"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Channel,
    [property: JsonPropertyName("take")] int Take,
    [property: JsonPropertyName("seconds")] double Seconds,
    [property: JsonPropertyName("peaks")] IReadOnlyList<double> Peaks)
{
    [JsonPropertyName("type")] public string Type => "soundCheckTake";

    public static SoundCheckTakeMessage From(SoundCheckTake? take)
        => take is null ? new(null, 0, 0, []) : new(take.Channel, take.Take, Math.Round(take.Seconds, 2), take.Peaks);
}

public sealed record BrowserSessionMessage(string Session)
{
    [JsonPropertyName("type")] public string Type => "browserSession";
}

/// <summary>An activateBrowserTab request, sent only to the companion connection that registered the tab.</summary>
public sealed record BrowserTabActivationMessage(
    [property: JsonPropertyName("tabId")] int TabId,
    [property: JsonPropertyName("site")] string Site)
{
    [JsonPropertyName("type")] public string Type => "browserTabActivation";
}

public sealed record ErrorMessage
{
    public ErrorMessage(string message) => Message = message;

    [JsonPropertyName("type")] public string Type => "error";
    [JsonPropertyName("message")] public string Message { get; }
}

/// <summary>The outcome of a command that carried a requestId; error is null on success.</summary>
public sealed record CommandResultMessage(
    [property: JsonPropertyName("requestId")] string RequestId,
    [property: JsonPropertyName("error")] string? Error)
{
    [JsonPropertyName("type")] public string Type => "commandResult";
}

/// <summary>Canonical control names accepted by "set".</summary>
public static class ControlNames
{
    public const string Gain = "gain";                       // int dB
    public const string Mute = "mute";                       // bool
    public const string LowCut = "lowCut";                   // bool
    public const string Expander = "expander";               // bool
    public const string VoiceTune = "voiceTune";             // bool
    public const string VoiceTuneStrength = "voiceTuneStrength"; // int 0..100
    public const string HpVolumeDb = "hpVolumeDb";           // number dB
    public const string LowImpedance = "lowImpedance";       // bool
    public const string Crossfade = "crossfade";             // int 0..200
    public const string Phantom = "phantom";                 // bool
    public const string ClipGuard = "clipGuard";             // bool
    public const string Compressor = "compressor";           // bool
    public const string OutHp1 = "outHp1";                   // bool
    public const string OutHp2 = "outHp2";                   // bool
    public const string OutUsbAux = "outUsbAux";             // bool
    public const string OutLineOut = "outLineOut";           // bool
    public const string LineOutLevelDb = "lineOutLevelDb";   // number dB (-60..0), the Wave XLR Pro's Line Out
    public const string AuxLevelDb = "auxLevelDb";           // number dB (-60..0)
    public const string AuxLevelLock = "auxLevelLock";       // bool
    public const string LineInGain = "lineInGain";           // int dB (0..lineInGainMaxDb)
    public const string LineInLevelLock = "lineInLevelLock"; // bool
    public const string RawCapture = "rawCapture";           // bool, XLR 1 before the unit's processing
    public const string RawCapture2 = "rawCapture2";         // bool, XLR 2
    public const string LineInRawCapture = "lineInRawCapture"; // bool, Line In
}

/// <summary>
/// Reply to <c>setMixing</c> with <c>check</c>: what the mode would do with
/// the layout as it stands, without switching (see <see cref="HardwareMixingPlan"/>).
/// </summary>
public sealed record MixingPlanMessage(HardwareMixingPlan Plan)
{
    [JsonPropertyName("type")] public string Type => "mixingPlan";
    [JsonPropertyName("wanted")] public bool Wanted => Plan.Wanted;
    [JsonPropertyName("active")] public bool Active => Plan.Active;
    [JsonPropertyName("reason")] public string? Reason => Plan.Reason;
    [JsonPropertyName("note")] public string? Note => Plan.Note;
    [JsonPropertyName("pairs")] public IReadOnlyDictionary<string, int> Pairs => Plan.Pairs;
    [JsonPropertyName("returnPairs")] public IReadOnlyDictionary<string, int> ReturnPairs => Plan.ReturnPairs;
    [JsonPropertyName("cuePair")] public int? CuePair => Plan.CuePair;
    [JsonPropertyName("sections")] public IReadOnlyDictionary<string, int> Sections => Plan.Sections;
    [JsonPropertyName("jacks")] public IReadOnlyDictionary<string, int> Jacks => Plan.Jacks;
    [JsonPropertyName("cells")] public IReadOnlyDictionary<string, string> Cells => HardwareMixingPlanner.ContentHex(Plan);
    [JsonPropertyName("clamped")] public IReadOnlyList<HardwareMixingClamp> Clamped => Plan.Clamped;
    [JsonPropertyName("disabled")] public IReadOnlyDictionary<string, string> Disabled => Plan.Disabled;
    [JsonPropertyName("entryOffsetsDb")] public IReadOnlyDictionary<string, double> EntryOffsetsDb => Plan.EntryOffsetsDb;
}

/// <summary>Reply to "getDiagnostics": raw vendor blocks for bug reports.</summary>
public sealed record DiagnosticsMessage(IReadOnlyDictionary<string, string> Blocks)
{
    [System.Text.Json.Serialization.JsonPropertyName("type")] public string Type => "diagnostics";
}

internal sealed record RuntimeDiagnosticsMessage(OpenXLR.Core.RuntimeSnapshot Snapshot)
{
    public string Type => "runtimeDiagnostics";
    public string DaemonBuildVersion => DaemonVersion.BuildVersion;
    public string DaemonBuildId => DaemonVersion.BuildId;
}

/// <summary>The daemon's version as stamped by the build (Directory.Build.props).</summary>
public static class DaemonVersion
{
    public static readonly string BuildId = typeof(DaemonVersion).Assembly.ManifestModule.ModuleVersionId.ToString("D");
    public static readonly string BuildVersion =
        typeof(DaemonVersion).Assembly
            .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()?
            .InformationalVersion ?? "0.0.0";
    public static readonly string Current = BuildVersion.Split('+')[0];
}

/// <summary>Read-only plugin discovery evidence, separate from the bounded plugin catalogue.</summary>
public sealed record PluginDiagnosticsMessage(object Discovery)
{
    [JsonPropertyName("type")] public string Type => "pluginDiagnostics";
    [JsonPropertyName("discovery")] public object Discovery { get; } = Discovery;
}
