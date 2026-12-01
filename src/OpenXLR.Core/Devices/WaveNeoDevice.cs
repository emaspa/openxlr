using System.Buffers.Binary;

namespace OpenXLR.Core.Devices;

/// <summary>
/// The Elgato Wave Neo (0fd9:0098): a USB microphone with a headphone jack
/// and a touch mute, no dial. Everything below was measured on the
/// maintainer's unit (bcdDevice 3.50) on 2026-12-01: its descriptors, its
/// ALSA card, reads and writes of its settings block from Linux, and USB
/// captures of Wave Link on Windows moving each control it shows.
///
/// The unit is a UAC1 device (bcdADC 1.00) at high speed: interface 0 audio
/// control with a status interrupt endpoint (0x87), 1 the capture (mono,
/// S24_3LE, 48 or 96 kHz), 2 the headphone playback (stereo, the same
/// formats), 3 HID (consumer and telephony keys; a mute tap sends nothing
/// there) and 4 DFU. It has no vendor interface. snd-usb-audio binds 0 to 2
/// and usbhid binds 3. The microphone path is input terminal 3, an extension
/// unit 9 that stalls every request, feature unit 7 (mute and volume) and
/// output terminal 5; the headphone path is input terminal 4, feature unit 8
/// (mute and volume) and output terminal 6. With extension unit 9 failing,
/// the kernel builds no control for feature unit 7, so ALSA shows only
/// 'PCM Playback Volume' and 'PCM Playback Switch' (feature unit 8, -60 to
/// 0 dB in 0.375 dB steps), and no microphone gain or mute at all.
///
/// Transport: the memory requests of the original Wave XLR's dialect
/// (<see cref="Mk1ClassProtocolDevice"/>), bRequest 0x85 to read and 0x05 to
/// write, wValue 0, at wIndex 0x3300 (entity 0x33, interface 0), with a
/// 19-byte block. The captures show Wave Link reading the block every 100 ms
/// and writing the whole block for every change. Interface 0 belongs to
/// snd-usb-audio, and Linux refuses a request addressed to an interface the
/// caller has not claimed (EBUSY). usbfs checks claims only for interface
/// and endpoint recipients, so the requests go out with the device as the
/// recipient: bmRequestType 0xA0 to read and 0x20 to write. The unit answers
/// them the same way; on the desk a read returned the block with
/// snd-usb-audio attached, and a written light level took effect and read
/// back. Nothing is detached and no interface is claimed: interface 3 is
/// usbhid's, so the transport skips the claim it makes for every other model
/// (<see cref="InProcessUsbTransport.ClaimedInterface"/>).
///
/// The block, byte by byte:
///   0..1   microphone gain, signed little-endian in 1/256 dB, 0 to 0x1E00
///          (0 to 30 dB). Wave Link writes whole dB (byte 0 stays 0). The
///          same value as feature unit 7's volume, whose GET_CUR followed a
///          block write at once; its GET_RES is 0.375 dB.
///   4      microphone mute, 0 or 1. The touch mute flips it, and it is
///          feature unit 7's mute. Muted capture is exact digital zeros, and
///          the mute survived a USB reset.
///   7..8   headphone level, signed little-endian in 1/256 dB, 0xC400 to 0
///          (-60 to 0 dB): feature unit 8's volume, the ALSA 'PCM Playback
///          Volume'.
///   9      headphone mute, 0 or 1: feature unit 8's mute, the ALSA
///          'PCM Playback Switch'.
///   16, 17 the mute light's brightness, 0 to 255, always written as an
///          equal pair (Wave Link's 0 %, 17 %, 46 % and 100 % wrote 0x00,
///          0x2B, 0x76 and 0xFF).
///   2, 3, 5, 6, 10 to 15 and 18 have read zero in every capture and read on
///   the desk; their meaning is unknown, and every write carries them as
///   read.
///
/// Every write reads the block, changes the bytes of one field and writes all
/// 19 back under the lock. A block of any other length is refused before
/// anything is written.
///
/// The touch mute changes the block on the unit, and the unit raises a UAC1
/// status interrupt (80 07 for feature unit 7, 80 08 for feature unit 8).
/// The daemon learns of a tap the way it learns of a dial on the other
/// models, from its poll of the block every 100 ms, the rate Wave Link reads
/// it at; the interrupt endpoint is not read.
///
/// Whether the unit keeps the light's brightness is not settled: after a
/// session in a Windows virtual machine the unit read 0x32 although it had
/// been left at 0, so it either resets the brightness when it enumerates or
/// Wave Link set it. The daemon writes the brightness a user set from
/// OpenXLR at every connect, as it does the LED ring's
/// (<see cref="DeviceCapabilities.MuteLight"/>), which is right either way.
/// The gain and the mutes are taken to be kept, so nothing else is written
/// at connect.
/// </summary>
public sealed class WaveNeoDevice : IAudioDevice
{
    public const ushort VendorId = 0x0FD9;
    public const ushort ProductId = 0x0098;

    // The device as the recipient, not interface 0 (see the class summary).
    internal const byte RtRead = 0xA0;
    internal const byte RtWrite = 0x20;
    internal const byte ReqRead = 0x85;
    internal const byte ReqWrite = 0x05;
    internal const ushort Index = 0x3300;
    private const ushort BlockSettings = 0x0000;
    internal const int BlockLen = 19;

    internal const int OffGain = 0;
    internal const int OffMute = 4;
    internal const int OffHpVol = 7;
    internal const int OffHpMute = 9;
    internal const int OffLight = 16;
    internal const int OffLight2 = 17;

    internal const int GainMinDb = 0, GainMaxDb = 30;
    internal const double HpMinDb = -60, HpMaxDb = 0;

    /// <summary>The headphone level's step in the block's units: 0.375 dB, feature unit 8's resolution and the ALSA control's step.</summary>
    internal const int HpStep = 96;

    private readonly object _lock = new();
    private readonly IUsbTransport _usb;

    public WaveNeoDevice() : this(UsbTransport.Create()) { }

    /// <summary>Tests substitute the transport.</summary>
    internal WaveNeoDevice(IUsbTransport usb)
    {
        Info = UsbTransport.WithLocation(new("Elgato", "Wave Neo", VendorId, ProductId));
        _usb = usb;
    }

    public DeviceInfo Info { get; }

    public DeviceCapabilities Capabilities { get; } = new()
    {
        Gain = true,
        Mute = true,
        // The headphone level goes through the block, not the ALSA control
        // over the same feature unit. The block is the one transport the gain,
        // the mute and the light need anyway, it is what the poll reads, and
        // it needs no amixer, which is only recommended. The kernel stays in
        // step without a mirror: the unit raises 80 08 on its interrupt
        // endpoint when feature unit 8 changes, and snd-usb-audio drops its
        // cached value on that. On the desk a level written to the block
        // showed at once in 'PCM Playback Volume' and in the volume of the
        // unit's PipeWire sink, which is that same control: the desktop's
        // volume for the Neo's headphones is this level.
        HpVolume = true,
        MuteLight = true,
        // The touch mute is the one physical control, and no gain lock is
        // about the mute, so the daemon's own gain lock is offered as on the
        // XLR Dock MK.2.
        PhysicalControls = false,
        XlrInputs = 1,   // the capsule feeds the one input strip
        XlrJacks = false,   // a capsule, not a jack
        HpOutputs = 1,
        GainMaxDb = GainMaxDb,
        // The mute survived a USB reset; a power cycle has not been tried.
        // True means the daemon writes nothing at connect that the user did
        // not ask for.
        RetainsSettings = true,
    };

    public bool Connected => _usb.IsOpen;

    public void Dispose()
    {
        lock (_lock) _usb.Dispose();
    }

    public void Connect()
    {
        if (!_usb.Open(VendorId, ProductId))
            throw new InvalidOperationException($"{Info.Model} present but could not be opened (udev rule?)");
    }

    public void Disconnect()
    {
        lock (_lock) _usb.Close();
    }

    /// <summary>
    /// Every transfer goes through here. A transfer that never returns throws
    /// <see cref="UsbHungException"/>; the transport has dropped the device
    /// by then and the daemon reconnects with a fresh one.
    /// </summary>
    private int Transfer(byte requestType, byte request, byte[] data)
        => _usb.ControlTransfer(requestType, request, BlockSettings, Index, data, BlockLen, 1000);

    /// <summary>The 19 bytes, or an error: an answer of another length is refused rather than decoded.</summary>
    private byte[] ReadBlockLocked()
    {
        var block = new byte[BlockLen];
        int n = Transfer(RtRead, ReqRead, block);
        if (n < 0) throw new InvalidOperationException($"read settings block: {LibUsb.StrError(n)}");
        if (n != BlockLen) throw new InvalidOperationException($"read settings block: got {n} bytes, expected {BlockLen}");
        return block;
    }

    private void WriteBlockLocked(byte[] block)
    {
        int n = Transfer(RtWrite, ReqWrite, block);
        if (n < 0) throw new InvalidOperationException($"write settings block: {LibUsb.StrError(n)}");
        if (n != BlockLen) throw new InvalidOperationException($"write settings block: accepted {n} bytes, expected {BlockLen}");
    }

    /// <summary>
    /// One read of the block, <paramref name="edit"/> on it, and one write of
    /// the whole block when the edit changed a byte. False when the unit
    /// already held the value and nothing was written.
    /// </summary>
    private bool Modify(Action<byte[]> edit)
    {
        lock (_lock)
        {
            byte[] block = ReadBlockLocked();
            byte[] held = (byte[])block.Clone();
            edit(block);
            if (block.AsSpan().SequenceEqual(held)) return false;
            WriteBlockLocked(block);
            return true;
        }
    }

    public DeviceState ReadState()
    {
        lock (_lock) return Decode(ReadBlockLocked());
    }

    /// <summary>The state a block holds.</summary>
    internal static DeviceState Decode(ReadOnlySpan<byte> block) => new()
    {
        GainDb = Math.Clamp((int)Math.Round(Db(block[OffGain..]), MidpointRounding.AwayFromZero), GainMinDb, GainMaxDb),
        Mute = block[OffMute] != 0,
        HpVolumeDb = Math.Clamp(Db(block[OffHpVol..]), HpMinDb, HpMaxDb),
        HpMute = block[OffHpMute] != 0,
        Led = new DeviceLed { Brightness = WaveFxLed.Percent(block[OffLight]) },
    };

    /// <summary>A little-endian word in 1/256 dB as dB.</summary>
    internal static double Db(ReadOnlySpan<byte> at) => BinaryPrimitives.ReadInt16LittleEndian(at) / 256.0;

    /// <summary>The gain as the block's word: whole dB, held to 0 to 30, as Wave Link writes it.</summary>
    internal static short GainToWord(int db) => (short)(Math.Clamp(db, GainMinDb, GainMaxDb) * 256);

    /// <summary>
    /// The headphone level as the block's word: held to -60 to 0 dB and
    /// rounded to the 0.375 dB step of the unit's own control, so the ALSA
    /// control reads back exactly the level written.
    /// </summary>
    internal static short HpToWord(double db)
    {
        if (!double.IsFinite(db)) throw new ArgumentOutOfRangeException(nameof(db), db, "not a number");
        return (short)(Math.Round(Math.Clamp(db, HpMinDb, HpMaxDb) * 256 / HpStep, MidpointRounding.AwayFromZero) * HpStep);
    }

    /// <summary>
    /// A percentage as the light's byte, 0 to 255, rounded: 0 % is off, as
    /// Wave Link writes it, and each percentage reads back as itself.
    /// </summary>
    internal static byte LightByte(int percent)
        => (byte)Math.Round(Math.Clamp(percent, 0, 100) * 255 / 100.0, MidpointRounding.AwayFromZero);

    public void SetGainDb(int db)
    {
        short word = GainToWord(db);
        Modify(b => BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(OffGain), word));
    }

    public void SetMute(bool on) => Modify(b => b[OffMute] = on ? (byte)1 : (byte)0);

    /// <summary>
    /// The headphone level alone. The headphone mute is the switch the
    /// desktop mutes the unit's playback with, so a level written here leaves
    /// it as read.
    /// </summary>
    public void SetHpVolumeDb(double db)
    {
        short word = HpToWord(db);
        Modify(b => BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(OffHpVol), word));
    }

    /// <summary>
    /// The mute light's brightness, bytes 16 and 17 as an equal pair, in one
    /// read and one write of the block. A change that sets a field of an LED
    /// ring is refused before any transfer; one without a brightness writes
    /// nothing.
    /// </summary>
    public bool SetLed(DeviceLedChange change)
    {
        if (change.SetsRing)
            throw new InvalidOperationException($"{Info.Model}: this unit has a mute light and no LED ring; set brightness");
        if (change.Brightness is not int percent) return false;
        byte value = LightByte(percent);
        return Modify(b => b[OffLight] = b[OffLight2] = value);
    }

    // Not on this hardware. The capabilities keep the daemon from offering
    // them; a call that gets here anyway is refused before any transfer.
    private InvalidOperationException Lacks(string control) => new($"{Info.Model}: the unit has no {control}");
    public void SetLowCut(bool on) => throw Lacks("low cut");
    public void SetExpander(bool on) => throw Lacks("expander");
    public void SetVoiceTune(bool on) => throw Lacks("voice tune");
    public void SetVoiceTuneStrength(int value) => throw Lacks("voice tune");
    public void SetLowImpedance(bool on) => throw Lacks("low impedance mode");
    public void SetCrossfade(int value) => throw Lacks("monitor mix");
    public void SetPhantom(bool on) => throw Lacks("phantom power");
    public void SetClipGuard(bool on) => throw Lacks("ClipGuard");
    public void SetCompressor(bool on) => throw Lacks("compressor");

    /// <summary>The block as read, at whatever length the unit answers, and what it decodes to.</summary>
    public IReadOnlyDictionary<string, string> DumpBlocks()
    {
        var blocks = new Dictionary<string, string>();
        lock (_lock)
        {
            try
            {
                var block = new byte[BlockLen];
                int n = Transfer(RtRead, ReqRead, block);
                blocks["settings"] = n >= 0 ? Convert.ToHexString(block.AsSpan(0, n)) : $"error: {LibUsb.StrError(n)}";
                if (n == BlockLen)
                {
                    DeviceState s = Decode(block);
                    blocks["decoded"] = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                        $"gain={s.GainDb} dB mute={s.Mute} headphones={s.HpVolumeDb} dB headphoneMute={s.HpMute} light={block[OffLight]:x2}/{block[OffLight2]:x2}");
                }
            }
            catch (Exception ex) when (ex is not UsbHungException) { blocks["settings"] = $"error: {ex.Message}"; }
        }
        return blocks;
    }
}
