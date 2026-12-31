namespace OpenXLR.Core.Mixing;

/// <summary>
/// The submixer model, mirroring what Wave Link provides: application audio is
/// grouped into channels, and every channel feeds every mix at its own level.
/// One mix is what you hear (monitor), the others are published as virtual
/// capture devices other apps can select (stream/chat).
///
/// In PipeWire this becomes one combine sink per channel feeding one null sink
/// per mix. Each combine's internal stream into a mix is that cell's fader, so
/// a level or mute change never rebuilds the graph. Direct port links carry the
/// completed mixes to hardware outputs.
/// </summary>
public sealed partial record MixerConfig
{
    public required IReadOnlyList<MixDefinition> Mixes { get; init; }
    public required IReadOnlyList<ChannelDefinition> Channels { get; init; }
    /// <summary>Exclusive channel groups; a channel is in one group at most.</summary>
    public IReadOnlyList<ExclusiveGroupDefinition> ExclusiveGroups { get; init; } = [];

    /// <summary>
    /// The layout carried over from the user's Wave Link setup: three mixes
    /// (monitor / stream / chat), one channel per hardware input of the Wave
    /// XLR Pro (XLR 1, XLR 2, USB Aux, Line In, each wired to its capture
    /// channel pair),
    /// and the application channel set. The hardware inputs are muted in the
    /// monitor mix by default, exactly like Wave Link mutes the mic locally:
    /// self-monitoring belongs to the device's zero-latency crossfade, not the
    /// software loop.
    /// </summary>
    public static MixerConfig Default() => new()
    {
        Mixes =
        [
            new MixDefinition("monitor", "Monitor A", MixKind.Monitor) { Volume = 1.0 },
            // A second monitor mix for outputs that should hear a different
            // selection (issue #21: a headset with a game side and a chat
            // side). Each monitor output chooses which of the two feeds it.
            new MixDefinition("monitor2", "Monitor B", MixKind.Monitor) { Volume = 1.0 },
            new MixDefinition("stream", "Stream", MixKind.VirtualMic) { Volume = 1.0 },
            new MixDefinition("chat", "Chat", MixKind.VirtualMic) { Volume = 1.0 },
            // What the second computer on the USB Aux port receives.
            new MixDefinition("auxout", "Aux", MixKind.AuxPort) { Volume = 1.0 },
        ],
        Channels =
        [
            new ChannelDefinition("xlr1", "XLR 1") { Levels = Level(1.0, 1.0, 1.0, 1.0), MutedIn = new HashSet<string> { "monitor", "monitor2" }, InputPair = 0 },
            new ChannelDefinition("xlr2", "XLR 2") { Levels = Level(1.0, 1.0, 1.0, 1.0), MutedIn = new HashSet<string> { "monitor", "monitor2" }, InputPair = 1, NeedsXlrInputs = 2 },
            // The USB Aux port arrives on capture pair 2 (AUX4/AUX5, verified
            // live with a MacBook on USB Aux).
            // Aux In must NEVER feed the Aux mix: that would loop the second
            // computer's audio straight back to it.
            new ChannelDefinition("aux", "Aux In") { Levels = Level(1.0, 1.0, 1.0, 0.0), MutedIn = new HashSet<string> { "monitor", "monitor2", "auxout" }, InputPair = 2, NeedsAuxInput = true },
            // The analog Line In jack is an input of its own on capture pair 3
            // (AUX6/AUX7 of the Pro's 18-channel source, measured on the desk
            // with a source playing into the jack). It starts like Aux In:
            // silent in the monitor mixes and out of the Aux mix until the
            // user opens them.
            new ChannelDefinition("line", "Line In") { Levels = Level(1.0, 1.0, 1.0, 0.0), MutedIn = new HashSet<string> { "monitor", "monitor2", "auxout" }, InputPair = 3, NeedsLineInput = true },
            new ChannelDefinition("game", "Game") { Levels = Level(0.5, 0.5, 0.5, 0.5) },
            new ChannelDefinition("music", "Music") { Levels = Level(1.0, 1.0, 1.0, 1.0) },
            new ChannelDefinition("browser", "Browser") { Levels = Level(1.0, 1.0, 1.0, 1.0) },
            new ChannelDefinition("system", "System") { Levels = Level(0.6, 0.6, 0.6, 0.6) },
            new ChannelDefinition("voicechat", "Voice Chat") { Levels = Level(1.0, 1.0, 1.0, 1.0) },
            new ChannelDefinition("sfx", "SFX") { Levels = Level(1.0, 1.0, 1.0, 1.0) },
        ],
    };

    // Monitor B starts as a copy of Monitor A, so an output moved to it hears
    // the same until its sends are edited.
    private static Dictionary<string, double> Level(double monitor, double stream, double chat, double auxout)
        => new() { ["monitor"] = monitor, ["monitor2"] = monitor, ["stream"] = stream, ["chat"] = chat, ["auxout"] = auxout };
}

public enum MixKind
{
    /// <summary>What the user hears; routed to a physical output.</summary>
    Monitor,
    /// <summary>Published as a virtual capture device for OBS/Discord.</summary>
    VirtualMic,
    /// <summary>Routed to the audio interface's aux port (the second computer).</summary>
    AuxPort,
}

public sealed record MixDefinition(string Id, string Name, MixKind Kind)
{
    /// <summary>Monitor mixes and virtual microphones are editable; Aux stays structural.</summary>
    public bool IsEditable => Kind is MixKind.VirtualMic or MixKind.Monitor;

    public double Volume { get; init; } = 1.0;
    public bool Muted { get; init; }

    /// <summary>Every mix sink shares this prefix; the channel combines follow it as a pattern.</summary>
    public const string SinkPrefix = "OpenXLR_mix_";
    /// <summary>PipeWire node name of this mix's sink.</summary>
    public string SinkName => $"{SinkPrefix}{Id}";
    /// <summary>Hidden sink collecting this mix's ducked sends, also followed by the combines.</summary>
    public string DuckBusName => $"{SinkName}.duck";
    /// <summary>The native stereo duck stage between the bus and this mix.</summary>
    public string DuckStageName => $"OpenXLR_duck_{Id}";
    /// <summary>PipeWire node name of the published virtual capture device.</summary>
    public string VirtualMicName => $"OpenXLR_{Id}";
    /// <summary>
    /// Virtual-mic mixes: the sink the capture device actually reads, fed
    /// from the mix directly or through its insert chain, so inserts can
    /// come and go without recreating the device an app records from.
    /// </summary>
    public string PostSinkName => $"OpenXLR_post_{Id}";
}

public sealed record ChannelDefinition(string Id, string Name)
{
    /// <summary>Per-mix send level, keyed by mix id (0.0 = not in that mix).</summary>
    public IReadOnlyDictionary<string, double> Levels { get; init; } = new Dictionary<string, double>();
    /// <summary>Per-mix mute, keyed by mix id.</summary>
    public IReadOnlySet<string> MutedIn { get; init; } = new HashSet<string>();

    /// <summary>
    /// Capture channel pair of the hardware interface feeding this channel
    /// (0 = first stereo pair), or null for a user channel. On the Wave
    /// XLR Pro's 18-channel source: pair 0 = XLR 1, pair 1 = XLR 2, pair 2 =
    /// USB Aux, pair 3 = Line In; AUX8 to AUX17 are the unit's own mixes
    /// streamed back, which no channel takes.
    /// </summary>
    public int? InputPair { get; init; }

    /// <summary>
    /// How many XLR jacks the interface must have for this channel to carry
    /// anything, or null when the channel does not need one. Only the Wave
    /// XLR Pro has a second jack, so XLR 2 is absent on every other model.
    /// </summary>
    public int? NeedsXlrInputs { get; init; }

    /// <summary>Whether this channel needs the device's auxiliary input stage, the Pro's USB Aux port.</summary>
    public bool NeedsAuxInput { get; init; }

    /// <summary>
    /// Whether this channel needs the device's analog Line In, which it
    /// takes from the raw capture source only in the layout it was measured
    /// in (<see cref="LineInputSourcePorts"/> ports).
    /// </summary>
    public bool NeedsLineInput { get; init; }

    /// <summary>The port count of the Wave XLR Pro's raw capture source, the one layout Line In is known in.</summary>
    public const int LineInputSourcePorts = 18;

    /// <summary>Explicit capture node name for a user input, independent of the active Wave interface.</summary>
    public string? CaptureSource { get; init; }
    /// <summary>The supported unit whose card this source follows, or null for an exact node only.</summary>
    public string? CaptureUnit { get; init; }
    public int CapturePair { get; init; }
    /// <summary>One zero-based port of the source, fed to both sides of the channel; null takes the pair.</summary>
    public int? CaptureMonoChannel { get; init; }

    /// <summary>
    /// The capture input's device runs on its own clock: it drives a graph of
    /// its own and a clock bridge carries its audio into the mixer's graph,
    /// instead of following the mixer's clock. See <see cref="Mixer.SetCaptureOwnClock"/>.
    /// </summary>
    public bool CaptureOwnClock { get; init; }
    public bool IsApplication => InputPair is null && CaptureSource is null;

    /// <summary>XLR strips and capture inputs bound to one mono port.</summary>
    public bool Microphone => Id is "xlr1" or "xlr2" || CaptureSource is not null && CaptureMonoChannel is not null;

    /// <summary>
    /// The width of the channel's insert chain. The binding decides a capture
    /// input's even while its source is absent, and an application channel's
    /// is stereo. Null on the USB Aux and Line In strips, which have none.
    /// </summary>
    public int? ChainWidth => Microphone ? 1 : CaptureSource is not null || IsApplication ? 2 : null;

    /// <summary>PipeWire node name of the channel sink.</summary>
    public string SinkName => $"OpenXLR_ch_{Id}";

    /// <summary>
    /// The hidden combine a microphone heard dry in the monitor mixes plays
    /// into: fed from the source before any processing, with a send into
    /// each monitor mix only.
    /// </summary>
    public string DrySinkName => $"{SinkName}.dry";

    /// <summary>
    /// The hidden combine an application channel's insert chain plays into,
    /// with a send into every mix. See <see cref="Mixer"/>'s ChannelFx.cs.
    /// </summary>
    public string FxSinkName => $"{SinkName}.fx";
}

/// <summary>Live mixer state pushed to clients.</summary>
public sealed partial record MixerState
{
    /// <summary>XLR 1's signal has no hardware low cut in front of it: a source binding, or a unit without one.</summary>
    public bool SoftLowCutApplicable { get; init; }
    /// <summary>XLR 1's signal has no hardware ClipGuard in front of it: a source binding, or a unit without one.</summary>
    public bool SoftClipGuardApplicable { get; init; }
    public required IReadOnlyList<MixStatus> Mixes { get; init; }
    public required IReadOnlyList<ChannelStatus> Channels { get; init; }
    public IReadOnlyList<ExclusiveGroupDefinition> ExclusiveGroups { get; init; } = [];

    /// <summary>The headphone outputs' icon and colour, by output id (<c>phones1</c>, <c>phones2</c>).</summary>
    public IReadOnlyDictionary<string, LayoutAppearanceState> OutputAppearance { get; init; } =
        new Dictionary<string, LayoutAppearanceState>();

    /// <summary>First selected monitor output, or null (legacy single view).</summary>
    public string? MonitorOutput { get; init; }

    /// <summary>node.names of every sink the monitor mixes feed.</summary>
    public IReadOnlyList<string> MonitorOutputs { get; init; } = [];

    /// <summary>The implicit output feed: monitor when present, otherwise the lowest monitor id.</summary>
    public string? DefaultMonitorMix { get; init; }

    /// <summary>Selected monitor routes are paused; mix and channel mutes stay independent.</summary>
    public bool MonitorMuted { get; init; }

    /// <summary>Microphone channels follow the monitoring pause. False unless explicitly enabled.</summary>
    public bool MonitorMuteMicrophones { get; init; }

    /// <summary>The device and level held by the output volume lock, or null.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    public OutputVolumeLock? OutputVolumeLock { get; init; }

    /// <summary>The locked sink currently plays jacks mixed by the unit.</summary>
    public bool OutputVolumeLockSuspended { get; init; }

    /// <summary>The shared Monitor slider controls a locked output.</summary>
    public bool MonitorVolumeLocked { get; init; }

    /// <summary>A microphone channel's requested pause or resume could not yet be confirmed.</summary>
    public bool MicrophonePausePending { get; init; }

    /// <summary>
    /// Which monitor mix feeds an output, by output name; an output absent
    /// here is fed by DefaultMonitorMix.
    /// </summary>
    public IReadOnlyDictionary<string, string> MonitorFeeds { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// The description each selected output last had in the device list, by
    /// output name, so a client can name one that is away. An output never
    /// seen since it was selected is absent.
    /// </summary>
    public IReadOnlyDictionary<string, string> MonitorOutputLabels { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// The selected Bluetooth outputs whose link comes down after their feed
    /// has been silent for 10 seconds, so the headphones can switch to
    /// another device. Every other output stays linked.
    /// </summary>
    public IReadOnlyList<string> MonitorIdleRelease { get; init; } = [];

    /// <summary>Volume of the selected output device (0..1.5), or null.</summary>
    public double? OutputVolume { get; init; }

    /// <summary>Whether the Aux mix is sent to the device's USB Aux port.</summary>
    public bool AuxPortEnabled { get; init; }

    /// <summary>Software low cut on the first XLR channel (0, 80, or 120 Hz).</summary>
    public int LowCutHz { get; init; }

    /// <summary>Software ClipGuard (post-ADC hard limiter) on the first XLR channel.</summary>
    public bool SoftClipGuard { get; init; }

    /// <summary>Whether the optional LADSPA limiter is installed and discoverable.</summary>
    public bool SoftClipGuardAvailable { get; init; }

    /// <summary>Actionable dependency/load error when software ClipGuard is unavailable.</summary>
    public string? SoftClipGuardError { get; init; }

    /// <summary>Whether mixes are delayed to line up with the slowest mix's inserts.</summary>
    public bool CompensateMixLatency { get; init; }

    /// <summary>The delay each mix is given now, by mix id; a mix with none is absent.</summary>
    public IReadOnlyDictionary<string, double> MixDelayMilliseconds { get; init; } = new Dictionary<string, double>();

    /// <summary>Why the mixes are not aligned as planned, or null.</summary>
    public string? MixLatencyError { get; init; }

    /// <summary>The microphone EQ's ranges, steps and type names.</summary>
    public EqLimits EqLimits { get; init; } = EqLimits.Instance;

    /// <summary>The running Sound Check session, or idle. Never saved.</summary>
    public SoundCheckState SoundCheck { get; init; } = new(null, "idle", 0);

    /// <summary>The soundboard: its channel, whether it is on, and its clips. The library is saved in soundboard.json.</summary>
    public SoundboardState Soundboard { get; init; } = SoundboardState.Off;

    /// <summary>Plugin insert chains by channel id, with live load status.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<InsertStatus>> Inserts { get; init; }
        = new Dictionary<string, IReadOnlyList<InsertStatus>>();

    /// <summary>Enforced system default devices; null = not enforced.</summary>
    public string? EnforcedDefaultSink { get; init; }
    public string? EnforcedDefaultSource { get; init; }

    /// <summary>Application streams currently placed in channels.</summary>
    public bool AppVolumeSupported { get; init; }
    public double AppVolumeMaximum { get; init; } = PipeWireAdapter.MaxSinkVolume;
    public IReadOnlyList<StreamAssignment> Streams { get; init; } = [];

    public bool PreserveBrowserOutputs { get; init; }

    public bool RouteAppsByDefault { get; init; } = true;

    /// <summary>The forced block size in frames, or null when PipeWire chooses.</summary>
    public int? BlockSize { get; init; }

    /// <summary>The block sizes setBlockSize accepts, smallest first.</summary>
    public IReadOnlyList<int> BlockSizes { get; init; } = Mixer.BlockSizes;

    public IReadOnlyList<BrowserTabState> BrowserTabs { get; init; } = [];

    /// <summary>
    /// True after a virtual microphone was renamed while running: its PipeWire
    /// device keeps the old description until the daemon restarts, so other
    /// applications still list the old name.
    /// </summary>
    public bool RenamedSinceStart { get; init; }

    /// <summary>
    /// pipewire-pulse or PipeWire close to its open-file limit (see the
    /// manual, 5.8), or null. Shown in the layout editor, where the next addition would hit it.
    /// </summary>
    public string? LayoutWarning { get; init; }
}

/// <param name="Kind">"monitor", "virtualMic" or "auxPort", so clients can tell monitor mixes apart.</param>
/// <param name="Editable">A mix that can be renamed and reordered.</param>
public sealed partial record MixStatus(string Id, string Name, double Volume, bool Muted, string Kind = "monitor", bool Editable = false)
{
    /// <summary>Editable, and not the last remaining monitor mix.</summary>
    public bool Deletable { get; init; }

    /// <summary>
    /// False for the Aux mix while the unit has no USB Aux port and no output
    /// is fed from the mix: it has no PipeWire sink then, and keeps its levels.
    /// </summary>
    public bool Present { get; init; } = true;

    /// <summary>
    /// Whether this monitor mix hears the microphones dry, before their
    /// software effects (<c>setMonitorDry</c>); null on every other mix.
    /// </summary>
    public bool? MonitorDry { get; init; }

    /// <summary>The mix's output EQ, reported as a microphone's EQ is, with processing <c>software</c>.</summary>
    public MicEqState? Eq { get; init; }
}

/// <param name="Present">
/// False when the active device has no jack behind this channel, so a client
/// can leave it out rather than offering a strip that can never carry audio.
/// True for every channel while no device is connected.
/// </param>
/// <param name="ExclusiveGroup">The id of the exclusive group the channel is in, or null.</param>
public sealed partial record ChannelStatus(string Id, string Name,
    IReadOnlyDictionary<string, double> Levels,
    IReadOnlyList<string> MutedIn,
    bool Hardware = false, string? CaptureSource = null, int CapturePair = 0, bool CaptureConnected = false,
    bool Present = true, string? ExclusiveGroup = null)
{
    /// <summary>The single source port a capture channel takes, or null when it takes a pair.</summary>
    public int? CaptureMonoChannel { get; init; }

    public bool Microphone { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    public int? ChainWidth { get; init; }

    /// <summary>What feeds the channel: the interface's pair, an exact source, or applications.</summary>
    public ChannelBinding Binding { get; init; } = new("apps");

    /// <summary>The channel's feed exists; always true for an application channel.</summary>
    public bool BindingConnected { get; init; } = true;

    /// <summary>Why the channel's source is silent, or null.</summary>
    public string? BindingWarning { get; init; }

    /// <summary>The driven unit's input stage this channel carries, or null.</summary>
    public UnitInputStatus? UnitInput { get; init; }

    /// <summary>
    /// The channel's own volume (0..1), which scales every send it makes. A
    /// hardware input has one too, after the interface's gain.
    /// </summary>
    public double? Volume { get; init; }

    /// <summary>
    /// Every send of the channel plays at one level (<c>setLinkedSends</c>):
    /// a level written to one send goes to all of them. Mutes stay per mix.
    /// </summary>
    public bool LinkedSends { get; init; }

    /// <summary>
    /// A capture input's gain, its source's volume, and the source's own
    /// mute, on a source OpenXLR does not drive; null on every other channel,
    /// on a capture input that takes a Wave unit's input, and while the
    /// source is missing.
    /// </summary>
    public CaptureGainStatus? CaptureGain { get; init; }

    /// <summary>The own clock (<c>setCaptureOwnClock</c>) on a capture input; null on every other channel.</summary>
    public CaptureClockStatus? OwnClock { get; init; }

    /// <summary>The microphone EQ, on a microphone channel; null on every other channel.</summary>
    public MicEqState? Eq { get; init; }

    /// <summary>Noise removal, on every channel that carries the EQ; null on every other channel.</summary>
    public MicNoiseState? Noise { get; init; }

    /// <summary>The voice changer, on every channel that carries the EQ; null on every other channel.</summary>
    public MicVoiceState? Voice { get; init; }

    /// <summary>The compressor on this computer, on every channel that carries the EQ; null on every other channel.</summary>
    public MicCompressorState? Compressor { get; init; }

    /// <summary>The expander on this computer, on every channel that carries the EQ; null on every other channel.</summary>
    public MicExpanderState? Expander { get; init; }
}


/// <summary>
/// An application the mixer knows about and the channel it plays into. Active
/// means a live stream exists right now; inactive apps are remembered (and
/// persisted) so their routing can be changed while they are silent.
/// </summary>
public sealed record StreamAssignment(int Id, int Serial, string Label, string Identity, string ChannelId)
{
    /// <summary>A live audio stream exists right now.</summary>
    public bool Active { get; init; } = true;

    /// <summary>The app is running and registered with PipeWire (audio-capable).</summary>
    public bool Running { get; init; } = true;

    /// <summary>
    /// The app's icon as a freedesktop icon name or an absolute image path, as
    /// <see cref="ApplicationIconResolver"/> found it; null when nothing did.
    /// </summary>
    public string? Icon { get; init; }

    /// <summary>
    /// True for a recognized Chromium browser while browser output selection
    /// is on: OpenXLR then leaves its streams where the browser and desktop
    /// put them. <see cref="ChannelId"/> stays the saved assignment, which
    /// applies again when the option is turned off.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool BrowserHeld { get; init; }

    /// <summary>Saved application playback volume. Null leaves stream volume to the desktop.</summary>
    public double? Volume { get; init; }

    /// <summary>
    /// The level the application's newest playback stream has now, on the
    /// same scale, whoever set it; null when none is playing or it reports none.
    /// </summary>
    public double? LiveVolume { get; init; }

    /// <summary>
    /// While <see cref="BrowserHeld"/>, the application channel a live stream
    /// of the app actually plays into; null when it plays on another output.
    /// </summary>
    public string? OutputChannelId { get; init; }
}
