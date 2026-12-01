namespace OpenXLR.Core.Devices;

/// <summary>
/// A controllable audio interface. OpenXLR is not tied to one vendor: the Wave
/// XLR Pro is the first implementation, and other brands (GoXLR, Focusrite,
/// future Elgato revisions) can be added as further IAudioDevice types behind
/// the same daemon/UI/plugin surface. The state model is a superset snapshot;
/// <see cref="Capabilities"/> tells clients which fields a given device honours,
/// so setters for unsupported controls are simply no-ops.
/// </summary>
public interface IAudioDevice : IDisposable
{
    /// <summary>Stable identity of the device model (for UI labels, logs, plugin routing).</summary>
    DeviceInfo Info { get; }

    /// <summary>Which controls this device actually exposes.</summary>
    DeviceCapabilities Capabilities { get; }

    bool Connected { get; }

    /// <summary>
    /// What a connect found worth telling the operator once: a control the
    /// unit lacks and how it is reached instead. Null when nothing is
    /// unusual. Read after <see cref="Connect"/>.
    /// </summary>
    string? ConnectionNote => null;

    /// <summary>The unit's firmware version as it reports it, or null where it is not read. Read after <see cref="Connect"/>.</summary>
    string? Firmware => null;

    /// <summary>
    /// Whether this unit runs the microphone EQ on its own DSP, and why not
    /// when its model can but this unit does not. Null on a model without a
    /// hardware EQ. Read after <see cref="Connect"/>;
    /// <see cref="DeviceCapabilities.HardwareEq"/> is its <c>Ready</c>.
    /// </summary>
    DeviceEqSupport? EqSupport => null;

    /// <summary>
    /// Whether this unit runs the microphone compressor and expander on its
    /// own DSP for OpenXLR, by the same gate as <see cref="EqSupport"/> and
    /// its compressor and expander fields. Null on a model without them.
    /// <see cref="DeviceCapabilities.HardwareDynamics"/> is its <c>Ready</c>.
    /// </summary>
    DeviceEqSupport? DynamicsSupport => null;

    /// <summary>
    /// Whether the desktop writes values of its own to this unit's mute and
    /// headphone level whenever its ALSA card appears. WirePlumber puts back
    /// the mute and volume it saved for the card's routes, saved only when a
    /// desktop application changed them, and the unit takes them as its own
    /// settings. The daemon keeps the unit's last mute and headphone level
    /// and holds them for a few seconds after every <see cref="CardArrivals"/>.
    /// </summary>
    bool DesktopRestoresControls => false;

    /// <summary>Whether the unit's ALSA card is there now. Read after <see cref="ReadState"/>.</summary>
    bool HasCard => false;

    /// <summary>
    /// How many times the unit's ALSA card has appeared since the last
    /// <see cref="Connect"/>, the one found by the connect included: it
    /// starts again from zero on every connect. Read after <see cref="ReadState"/>.
    /// </summary>
    long CardArrivals => 0;

    void Connect();
    void Disconnect();

    /// <summary>
    /// Reset the unit on the USB bus (libusb_reset_device through its open
    /// handle): 0 or a negative libusb error, -5 when it re-enumerated, which
    /// a unit whose audio the kernel drives does. Its card and its PipeWire
    /// nodes go away and come back, and the daemon reconnects it as after a
    /// replug. Only a model with <see cref="DeviceCapabilities.CaptureRecovery"/>
    /// is reset.
    /// </summary>
    /// <exception cref="InvalidOperationException">The model is never reset, or the unit is not open.</exception>
    int ResetUsb() => throw new InvalidOperationException("this unit is not reset on USB");

    /// <summary>Read every supported control field into one snapshot.</summary>
    DeviceState ReadState();

    void SetGainDb(int db);
    void SetMute(bool on);
    void SetLowCut(bool on);
    void SetExpander(bool on);
    void SetVoiceTune(bool on);
    void SetVoiceTuneStrength(int value);
    void SetHpVolumeDb(double db);
    void SetLowImpedance(bool on);
    void SetCrossfade(int value);
    void SetPhantom(bool on);
    void SetClipGuard(bool on);
    void SetCompressor(bool on);

    // Second XLR input. Default no-ops so single-input devices need no code;
    // a device with XlrInputs > 1 overrides them.
    void SetHp2VolumeDb(double db) { }

    /// <summary>The Wave XLR Pro's Line Out level in dB, -60 to 0; a no-op on every other model.</summary>
    void SetLineOutLevelDb(double db) { }
    void SetGain2Db(int db) { }
    void SetMute2(bool on) { }
    void SetLowCut2(bool on) { }
    void SetExpander2(bool on) { }
    void SetVoiceTune2(bool on) { }
    void SetVoiceTuneStrength2(int value) { }
    void SetPhantom2(bool on) { }
    void SetClipGuard2(bool on) { }
    void SetCompressor2(bool on) { }

    /// <summary>
    /// Hold or release the unit's own gain lock, which refuses gain set
    /// through its USB volume control while OpenXLR's writes still apply. A
    /// unit whose capabilities report
    /// <see cref="DeviceCapabilities.HardwareGainLock"/> overrides it. False
    /// when the unit already held it and nothing was written.
    /// </summary>
    /// <exception cref="InvalidOperationException">The unit has no gain lock of its own, or a transfer failed.</exception>
    bool SetUnitGainLock(bool on) => throw new InvalidOperationException("this unit has no gain lock of its own");

    /// <summary>
    /// Write the unit's LEDs: the fields <paramref name="change"/> sets, in
    /// one read of the LED block and one write of the whole block, every
    /// other byte as read. False when the unit already held them and nothing
    /// was written. A unit whose capabilities report
    /// <see cref="DeviceCapabilities.LedRing"/> or
    /// <see cref="DeviceCapabilities.MuteLight"/> overrides it.
    /// </summary>
    /// <exception cref="InvalidOperationException">The unit has no LEDs OpenXLR can set, the change sets a field the unit lacks, or a transfer failed.</exception>
    bool SetLed(DeviceLedChange change) => throw new InvalidOperationException("this unit has no LEDs OpenXLR can set");

    /// <summary>
    /// Set where the unit takes one input's USB capture (<see cref="CaptureTap"/>):
    /// <see cref="CaptureTap.Raw"/> for the input before the unit's
    /// processing, 1 to 3 for points after it. One read of the block and one
    /// write when the tap changes, every other bit and byte as read. Returns
    /// the tap the unit held before. A unit whose capabilities report
    /// <see cref="DeviceCapabilities.RawCapture"/> overrides it.
    /// </summary>
    /// <exception cref="InvalidOperationException">The unit has no capture tap OpenXLR drives for that input, or a transfer failed.</exception>
    int SetCaptureTap(RawCaptureInput input, int tap) => throw new InvalidOperationException("this unit has no raw capture");

    // The microphone EQ on the unit's own DSP. Default no-ops, like the
    // second-input setters; a unit whose capabilities report HardwareEq
    // overrides them.
    /// <summary>
    /// Write one input's EQ (1 or 2) through a read of the settings block, an
    /// edit of the fields the EQ owns and a write of the whole block. A value
    /// with no bands writes the switch alone. False when the unit already
    /// held it and nothing was written.
    /// </summary>
    /// <exception cref="InvalidOperationException">The unit does not run the EQ, or a transfer failed.</exception>
    bool SetEq(int input, DeviceEq eq) => throw new InvalidOperationException("this unit does not run the EQ");

    /// <summary>
    /// One input's EQ as the last poll read it, raw, without a transfer; null
    /// where the unit does not run the EQ or nothing has been read yet.
    /// </summary>
    DeviceEq? ReadEq(int input) => null;

    /// <summary>
    /// Write one input's compressor and expander (1 or 2) through a read of
    /// the settings block, an edit of the fields they own and a write of the
    /// whole block. A value with no settings writes the two switches alone.
    /// False when the unit already held it and nothing was written.
    /// </summary>
    /// <exception cref="InvalidOperationException">The unit does not run them, or a transfer failed.</exception>
    bool SetDynamics(int input, DeviceDynamics dynamics) => throw new InvalidOperationException("this unit does not run a compressor or an expander");

    /// <summary>
    /// One input's compressor and expander as the last poll read them, raw,
    /// without a transfer; null where the unit does not run them or nothing
    /// has been read yet.
    /// </summary>
    DeviceDynamics? ReadDynamics(int input) => null;

    // Ducking on the unit's own DSP (the Wave XLR Pro). A unit whose
    // capabilities report Ducking overrides both.
    /// <summary>The unit's ducking as the last poll read it, without a transfer; null where it has none or nothing was read.</summary>
    DuckingReadback? ReadDucking() => null;

    /// <summary>
    /// Wave XLR Pro: one read of the unit's meters (<see cref="ProMeters"/>),
    /// decoded; null on a unit without them or when the read fails. A
    /// transfer that hangs still throws.
    /// </summary>
    ProMeterReading? ReadMeters() => null;

    /// <summary>
    /// Wave XLR MK.2: one read of the unit's meters (<see cref="Mk2Meters"/>),
    /// decoded; null on a unit without
    /// <see cref="DeviceCapabilities.DynamicsMeters"/> or when the read
    /// fails. A transfer that hangs still throws.
    /// </summary>
    Mk2MeterReading? ReadInputMeters() => null;

    /// <summary>
    /// Wave XLR Pro: bring block 0x0001 to a plan, the one writer of that
    /// block: the output selectors, the headphone mix's Monitor return and
    /// microphone paths, the USB Aux port's cells and the ducking fields, in
    /// one read of the block, one write when it changed and the commit when
    /// a selector or membership changed; with the plan's ducking, block
    /// 0x0008 is read and written first. Null on a unit without output
    /// routing, which has nothing to write.
    /// </summary>
    /// <exception cref="InvalidOperationException">The plan carries ducking and the unit has no hardware ducking.</exception>
    ProMixWrite? WriteMix(ProMixPlan plan)
        => plan.Ducking is null ? null : throw new InvalidOperationException("this unit has no hardware ducking");

    // Aux input. Default no-ops; devices with the AuxInput capability
    // override them.
    /// <summary>
    /// Raw vendor state for diagnostics: block name to hex payload. Default
    /// empty for devices without a block protocol. A block that fails to read
    /// is named with its error; a transfer that hangs throws
    /// <see cref="UsbHungException"/>, so the caller drops the unit as after
    /// any hang.
    /// </summary>
    IReadOnlyDictionary<string, string> DumpBlocks() => new Dictionary<string, string>();

    void SetAuxLevelDb(double db) { }
    void SetAuxLevelLock(bool on) { }

    /// <summary>
    /// The Wave XLR Pro's analog Line In gain in dB, held to 0 to the
    /// model's <see cref="DeviceCapabilities.LineInGainMaxDb"/>; returns the value
    /// written. A device with <see cref="DeviceCapabilities.LineInput"/>
    /// overrides it.
    /// </summary>
    int SetLineInGainDb(int db) => throw new InvalidOperationException("this unit has no Line In gain");

    /// <summary>
    /// The Wave XLR Pro's Line In level lock: while on, the unit ignores Line
    /// In gain writes through its ALSA control. A device with
    /// <see cref="DeviceCapabilities.LineInput"/> overrides it.
    /// </summary>
    void SetLineInLevelLock(bool on) => throw new InvalidOperationException("this unit has no Line In level lock");
}

/// <summary>Stable identity of a device model.</summary>
public sealed record DeviceInfo(string Vendor, string Model, ushort VendorId, ushort ProductId)
{
    /// <summary>Where this unit sits on the bus; null for a backend built without one.</summary>
    public UsbLocation? Location { get; init; }

    /// <summary>
    /// One physical unit: the model id plus a hash of its serial, or of its
    /// USB port when it has no unique serial. Without a location it is the
    /// model id alone.
    /// </summary>
    public string InstanceId => $"{VendorId:x4}:{ProductId:x4}" + (Location is { } location ? "@" + location.Key : "");

    public string DisplayName => $"{Vendor} {Model}";

    /// <summary>
    /// The model as it appears inside the card's PipeWire node names, which
    /// udev builds from the USB product string with each space and colon
    /// turned into an underscore: "Wave XLR" is Wave_XLR, and "Wave:3" is
    /// Wave_3 (the source in a Wave:3 owner's dump, LukasParke/wave3-research
    /// pipewire/pactl-source-wave3.txt, is named
    /// alsa_input.usb-Elgato_Systems_Elgato_Wave_3_...). The daemon finds the
    /// capture node and the card by this fragment.
    /// </summary>
    public string ModelNameFragment => Model.Replace(' ', '_').Replace(':', '_');

    /// <summary>
    /// The model fragment with this unit's serial and the separator ALSA
    /// writes after it, so a serial that extends another unit's serial cannot
    /// match. The model fragment alone when the unit has no usable serial.
    /// </summary>
    public string NodeNameFragment => ModelNameFragment
        + (Location?.Serial is { Length: > 0 } serial && serial.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ? "_" + serial + "-" : "");

    /// <summary>
    /// The fragments to look for, most specific first. udev builds the serial
    /// part of a node name from the descriptor itself, sysfs gives it to us
    /// separately, and a model whose two spellings differ would leave the
    /// serial fragment matching nothing, so the model fragment comes second.
    /// </summary>
    public IReadOnlyList<string> NodeNameFragments => NodeNameFragment == ModelNameFragment
        ? [ModelNameFragment] : [NodeNameFragment, ModelNameFragment];

    /// <summary>
    /// <see cref="NodeNameFragments"/> while these units are attached. The
    /// model fragment is left out while another unit's model would match it
    /// too ("Wave_XLR" is inside "Wave_XLR_Pro"): with this unit's node gone
    /// for a moment, it would find the other unit's node instead.
    /// </summary>
    public IReadOnlyList<string> FragmentsAmong(IEnumerable<DeviceInfo> attached)
        => attached.Any(other => other.InstanceId != InstanceId
                && other.ModelNameFragment.Contains(ModelNameFragment, StringComparison.OrdinalIgnoreCase))
            ? [NodeNameFragment] : NodeNameFragments;
}

/// <summary>Flags for which controls a device exposes, so the UI/plugin adapt per model.</summary>
public sealed record DeviceCapabilities
{
    public bool Gain { get; init; }
    public bool Mute { get; init; }
    public bool LowCut { get; init; }
    public bool Expander { get; init; }
    public bool VoiceTune { get; init; }
    public bool HpVolume { get; init; }
    public bool LowImpedance { get; init; }
    public bool Crossfade { get; init; }
    public bool Phantom { get; init; }
    public bool ClipGuard { get; init; }
    public bool Compressor { get; init; }

    /// <summary>
    /// The unit's DSP runs the microphone EQ and the driver can write it:
    /// the Wave XLR MK.2 and the XLR Dock MK.2 from firmware 1.0.15 and the
    /// Wave:3 MK.2 from its own firmware 0.2.3, whose settings block holds
    /// four bands and a switch they apply (measured on all three), and the Wave XLR Pro from firmware 1.0.14 on each of its two
    /// inputs (captured from Wave Link; not yet measured by ear on Linux).
    /// False on every other model and on older firmware, where the
    /// microphone's EQ runs in software.
    /// </summary>
    public bool HardwareEq { get; init; }

    /// <summary>
    /// The unit's DSP runs the microphone compressor and expander and the
    /// driver can write their settings: a unit whose
    /// <see cref="HardwareEq"/> is true and whose compressor and expander
    /// fields hold values the unit takes (<see cref="WaveFxDynamics"/>).
    /// Verified on the Wave:3 MK.2; the Wave XLR MK.2, the XLR Dock MK.2 and
    /// the Wave XLR Pro hold the same fields and are driven the same way.
    /// </summary>
    public bool HardwareDynamics { get; init; }

    /// <summary>
    /// The unit reports the levels of the compressor and expander it runs
    /// (<see cref="Mk2Meters"/>): the Wave XLR MK.2 from firmware 1.0.15
    /// while <see cref="HardwareDynamics"/> is true, measured on the desk.
    /// False on every other model; the XLR Dock MK.2 and the Wave:3 MK.2
    /// have the same block, whose layout has not been checked on them.
    /// </summary>
    public bool DynamicsMeters { get; init; }

    /// <summary>
    /// The unit has a gain lock of its own and the daemon holds it with
    /// OpenXLR's gain lock: while set, the unit ignores gain written through
    /// its USB volume control (the desktop's input volume, WirePlumber
    /// putting back a saved volume) and still takes OpenXLR's gain writes.
    /// The Wave XLR MK.2 from firmware 1.0.15, measured on hardware, and the
    /// XLR Dock MK.2 from the same firmware, driven the same way and not
    /// checked. False on every other model, on older firmware, where the
    /// same bit is ClipGuard, and on a unit whose version was not read.
    /// </summary>
    public bool HardwareGainLock { get; init; }

    /// <summary>
    /// The unit's LED ring can be set: the ring's and the level meter's
    /// brightness and the ring's colour in each of the dial's three modes
    /// (<see cref="WaveFxLed"/>). The Wave XLR MK.2 from firmware 1.0.15,
    /// measured on the desk on 2026-11-11, once its LED block has answered
    /// in full at connect. False on every other model, the XLR Dock MK.2 and
    /// the Wave:3 MK.2 among them, on older firmware and on a unit whose
    /// version was not read.
    /// </summary>
    public bool LedRing { get; init; }

    /// <summary>
    /// The unit has one light, behind its touch mute, whose brightness
    /// OpenXLR sets and nothing else about it: the Wave Neo, whose light
    /// shows white while the microphone is live and red while it is muted.
    /// The brightness is <see cref="DeviceLed.Brightness"/>, set through
    /// <see cref="IAudioDevice.SetLed"/> with
    /// <see cref="DeviceLedChange.Brightness"/>. False on every other model.
    /// </summary>
    public bool MuteLight { get; init; }

    /// <summary>
    /// The unit can send the computer its inputs before its own processing
    /// (raw capture, <see cref="CaptureTap"/>): each XLR input, and Line In
    /// on a model with <see cref="LineInput"/>. The Wave XLR Pro from
    /// firmware 1.0.14 and the Wave XLR MK.2 from firmware 1.0.15, measured
    /// on the desk on those versions. False on every other model, the XLR
    /// Dock MK.2 and the Wave:3 MK.2 included, on older firmware and on a
    /// unit whose version was not read.
    /// </summary>
    public bool RawCapture { get; init; }

    /// <summary>
    /// The unit ducks its own outputs while the key input is loud and the
    /// driver can set it: the Wave XLR Pro, keyed by XLR 1, on the USB
    /// playback pairs OpenXLR streams to. False on every other model.
    /// </summary>
    public bool Ducking { get; init; }

    /// <summary>Per-jack routing of the hardware monitor bus (HP1/HP2/USB Aux out/Line out).</summary>
    public bool OutputRouting { get; init; }

    /// <summary>
    /// The unit can build the mixes its outputs play (<c>setMixing</c>):
    /// the Wave XLR Pro. False on every other model.
    /// </summary>
    public bool HardwareMixing { get; init; }

    /// <summary>A controllable auxiliary input stage (level + lock).</summary>
    public bool AuxInput { get; init; }

    /// <summary>
    /// An analog Line In with a gain of its own, separate from the USB Aux
    /// input: the Wave XLR Pro, whose capture source carries it on AUX6 and
    /// AUX7. False on every other model.
    /// </summary>
    public bool LineInput { get; init; }

    /// <summary>
    /// The highest Line In gain the driver writes, in dB; the lowest is 0.
    /// 40 on the Wave XLR Pro, whose unit takes 80 but hisses above about
    /// 20 dB; 0 on a model without <see cref="LineInput"/>. A unit set
    /// higher elsewhere still reads back its own value.
    /// </summary>
    public int LineInGainMaxDb { get; init; }

    /// <summary>
    /// The highest gain the device takes, in dB; the lowest is 0. Each input
    /// has the same range. Clients size their gain controls to it.
    /// </summary>
    public int GainMaxDb { get; init; } = 80;

    /// <summary>Number of XLR inputs the device has (the Pro has two).</summary>
    public int XlrInputs { get; init; } = 1;

    /// <summary>
    /// Whether the inputs are XLR jacks. False on a USB microphone (Wave:3,
    /// Wave:1), whose one input is its built-in capsule: its strip is named
    /// "Mic 1", not "XLR 1", and wears the microphone icon.
    /// </summary>
    public bool XlrJacks { get; init; } = true;

    /// <summary>
    /// Whether the device has physical controls (dials, buttons) that write
    /// hardware state directly. A daemon-side gain lock cannot stop those,
    /// so the lock only shows for devices without them.
    /// </summary>
    public bool PhysicalControls { get; init; }

    /// <summary>Number of headphone outputs (the Pro has two).</summary>
    public int HpOutputs { get; init; } = 1;

    /// <summary>
    /// Whether the hardware keeps its settings across a power cycle. The
    /// Wave XLR Pro and the MK.2 family do; the Wave XLR and the first XLR
    /// Dock have no memory and come up with firmware defaults, so the daemon restores
    /// the last settings it saw (or the recall-on-connect profile) whenever
    /// one of them connects fresh, and offers a reset to those defaults.
    /// </summary>
    public bool RetainsSettings { get; init; } = true;

    /// <summary>
    /// Whether OpenXLR ships a baseline for this model (see
    /// <see cref="DeviceDefaults"/>), so a device that keeps its settings can
    /// still be reset to a known state.
    /// </summary>
    public bool BuiltInDefaults { get; init; }

    /// <summary>
    /// Whether the daemon brings the unit's microphone back by resetting the
    /// unit on USB when its capture stalls under its own playback, and
    /// offers the same as the recoverCapture command. True on the Wave:3
    /// MK.2 only: its capture stopped in the kernel, or delivered a steady
    /// buzz, while its headphones played, and a USB reset with capture
    /// started before playback cleared it every time.
    /// </summary>
    public bool CaptureRecovery { get; init; }
}
