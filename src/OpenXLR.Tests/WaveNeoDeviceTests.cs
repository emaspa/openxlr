using System.Buffers.Binary;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenXLR.Core;
using OpenXLR.Core.Devices;
using OpenXLR.Daemon;

namespace OpenXLR.Tests;

/// <summary>
/// The Wave Neo's backend against a fake transport: the 19-byte block at
/// wIndex 0x3300 with the device as the recipient, as read on the
/// maintainer's unit and in Wave Link's captures. Gain at bytes 0 and 1,
/// the microphone mute at 4, the headphone level at 7 and 8, the headphone
/// mute at 9 and the mute light's brightness at 16 and 17; every other byte
/// carried as read.
/// </summary>
public sealed class WaveNeoDeviceTests
{
    /// <summary>The block behind the transport: reads serve it, writes replace it.</summary>
    internal sealed class FakeUsb : IUsbTransport
    {
        public byte[] Block { get; set; } = Convert.FromHexString(DeskBlock);
        /// <summary>How many bytes the fake answers for a read.</summary>
        public int ReadAnswer { get; set; } = 19;
        /// <summary>How many bytes the fake reports written.</summary>
        public int WriteAnswer { get; set; } = 19;
        public List<byte[]> Writes { get; } = [];
        public List<byte> Transfers { get; } = [];
        public bool IsOpen { get; private set; }

        public bool Open(ushort vid, ushort pid)
        {
            Assert.Equal((0x0FD9, 0x0098), (vid, pid));
            IsOpen = true;
            return true;
        }

        public void Close() => IsOpen = false;

        public int ControlTransfer(byte t, byte r, ushort v, ushort i, byte[] data, ushort len, uint timeout)
        {
            Transfers.Add(t);
            // The device is the recipient: interface 0 belongs to snd-usb-audio.
            Assert.True(t is 0xA0 or 0x20, $"request type {t:x2}");
            Assert.Equal((0, 0x3300, 19), (v, i, (int)len));
            if (t == 0xA0)
            {
                Assert.Equal(0x85, r);
                int n = Math.Min(ReadAnswer, len);
                if (n > 0) Block.AsSpan(0, Math.Min(n, Block.Length)).CopyTo(data);
                return n;
            }
            Assert.Equal(0x05, r);
            if (WriteAnswer != len) return WriteAnswer;
            Block = data.AsSpan(0, len).ToArray();
            Writes.Add(Block);
            return len;
        }

        public void Dispose() { }
    }

    /// <summary>The block read from the maintainer's unit: gain 15 dB, live, headphones at -23.625 dB, the light at 0x32.</summary>
    internal const string DeskBlock = "000f000000000060e800000000000000323200";

    /// <summary>The desk block with every byte of unknown meaning set to a marker, so a write that strays shows.</summary>
    private static byte[] Marked()
    {
        byte[] block = Convert.FromHexString(DeskBlock);
        foreach (int i in new[] { 2, 3, 5, 6, 10, 11, 12, 13, 14, 15, 18 }) block[i] = (byte)(0xA0 + i);
        return block;
    }

    private static (WaveNeoDevice Device, FakeUsb Usb) Neo(byte[]? block = null)
    {
        var usb = new FakeUsb { Block = block ?? Marked() };
        var dev = new WaveNeoDevice(usb);
        dev.Connect();
        return (dev, usb);
    }

    [Fact]
    public void CapabilitiesAreTheMicrophonesOwnAndNothingMore()
    {
        var dev = new WaveNeoDevice(new FakeUsb());
        Assert.Equal(new DeviceInfo("Elgato", "Wave Neo", 0x0FD9, 0x0098), dev.Info);
        // The PipeWire nodes on the desk: alsa_input.usb-Elgato_Elgato_Wave_Neo_<serial>-00.mono-fallback.
        Assert.Equal("Wave_Neo", dev.Info.NodeNameFragment);
        Assert.Equal(new DeviceCapabilities
        {
            Gain = true,
            Mute = true,
            HpVolume = true,
            MuteLight = true,
            PhysicalControls = false,
            XlrInputs = 1,
            XlrJacks = false,
            HpOutputs = 1,
            GainMaxDb = 30,
            RetainsSettings = true,
        }, dev.Capabilities);
    }

    [Theory]
    [InlineData("gain")]
    [InlineData("mute")]
    [InlineData("hpVolumeDb")]
    [InlineData("gainLock")]
    public void TheDaemonOffersItsControls(string control)
        => Assert.Null(DeviceManager.UnsupportedControlReason(new WaveNeoDevice(new FakeUsb()).Capabilities, control));

    [Theory]
    [InlineData("lowCut")]
    [InlineData("clipGuard")]
    [InlineData("crossfade")]
    [InlineData("phantom")]
    [InlineData("lowImpedance")]
    [InlineData("expander")]
    [InlineData("voiceTune")]
    [InlineData("compressor")]
    [InlineData("gain2")]
    [InlineData("hp2VolumeDb")]
    [InlineData("outHp1")]
    [InlineData("auxLevelDb")]
    [InlineData("lineInGain")]
    public void TheDaemonRefusesWhatTheMicrophoneLacks(string control)
        => Assert.Contains("not supported",
            DeviceManager.UnsupportedControlReason(new WaveNeoDevice(new FakeUsb()).Capabilities, control));

    [Fact]
    public void ConnectOpensTheMicrophoneAndDisconnectCloses()
    {
        (WaveNeoDevice dev, FakeUsb usb) = Neo();
        Assert.True(dev.Connected);
        Assert.Empty(usb.Transfers);   // nothing is read or written at connect
        dev.Disconnect();
        Assert.False(dev.Connected);
    }

    [Fact]
    public void TheDeskBlockDecodes()
    {
        (WaveNeoDevice dev, _) = Neo(Convert.FromHexString(DeskBlock));
        DeviceState s = dev.ReadState();
        Assert.Equal((15, false, -23.625, false), (s.GainDb, s.Mute, s.HpVolumeDb, s.HpMute));
        Assert.Equal(new DeviceLed { Brightness = 20 }, s.Led);   // 0x32 of 0xff
        // Nothing the microphone lacks is reported as on.
        Assert.False(s.LowCut || s.Phantom || s.LowImpedance || s.Expander || s.VoiceTune || s.Compressor || s.ClipGuard);
    }

    [Fact]
    public void EveryFieldDecodesAtItsEnds()
    {
        byte[] block = Marked();
        BinaryPrimitives.WriteInt16LittleEndian(block.AsSpan(0), 0x1E00);
        block[4] = 1;
        BinaryPrimitives.WriteInt16LittleEndian(block.AsSpan(7), unchecked((short)0xC400));
        block[9] = 1;
        block[16] = block[17] = 0xFF;
        DeviceState s = WaveNeoDevice.Decode(block);
        Assert.Equal((30, true, -60.0, true, 100), (s.GainDb, s.Mute, s.HpVolumeDb, s.HpMute, s.Led!.Brightness));

        block = Marked();
        BinaryPrimitives.WriteInt16LittleEndian(block.AsSpan(0), 0);
        BinaryPrimitives.WriteInt16LittleEndian(block.AsSpan(7), 0);
        block[16] = block[17] = 0;
        s = WaveNeoDevice.Decode(block);
        Assert.Equal((0, false, 0.0, false, 0), (s.GainDb, s.Mute, s.HpVolumeDb, s.HpMute, s.Led!.Brightness));
    }

    [Fact]
    public void TheLightTakesWaveLinksBytes()
    {
        // Wave Link's 0 %, 17 % and 100 % wrote 0x00, 0x2B and 0xFF; its 46 % wrote 0x76, which reads as 46.
        Assert.Equal(new byte[] { 0x00, 0x2B, 0xFF }, new[] { 0, 17, 100 }.Select(WaveNeoDevice.LightByte));
        Assert.Equal(46, WaveFxLed.Percent(0x76));
        Assert.All(Enumerable.Range(0, 101), p => Assert.Equal(p, WaveFxLed.Percent(WaveNeoDevice.LightByte(p))));
        Assert.Equal(0, WaveNeoDevice.LightByte(-5));
        Assert.Equal(0xFF, WaveNeoDevice.LightByte(250));
    }

    /// <summary>The block after <paramref name="set"/>, as written: one read and one write of all 19 bytes.</summary>
    private static byte[] Written(Action<WaveNeoDevice> set)
    {
        (WaveNeoDevice dev, FakeUsb usb) = Neo();
        set(dev);
        Assert.Equal(new byte[] { 0xA0, 0x20 }, usb.Transfers);
        return Assert.Single(usb.Writes);
    }

    private static byte[] Expected(Action<byte[]> edit)
    {
        byte[] block = Marked();
        edit(block);
        return block;
    }

    [Fact]
    public void EachWriteChangesItsOwnBytesAndCarriesTheRest()
    {
        Assert.Equal(Expected(b => BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(0), 22 * 256)), Written(d => d.SetGainDb(22)));
        Assert.Equal(Expected(b => BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(0), 0x1E00)), Written(d => d.SetGainDb(45)));
        Assert.Equal(Expected(b => BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(0), 0)), Written(d => d.SetGainDb(-3)));
        Assert.Equal(Expected(b => b[4] = 1), Written(d => d.SetMute(true)));
        // A headphone level goes to the unit's 0.375 dB step; the headphone mute stays as read.
        Assert.Equal(Expected(b => BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(7), -33 * 96)), Written(d => d.SetHpVolumeDb(-12.3)));
        Assert.Equal(Expected(b => BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(7), -15360)), Written(d => d.SetHpVolumeDb(-80)));
        Assert.Equal(Expected(b => BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(7), 0)), Written(d => d.SetHpVolumeDb(3)));
        Assert.Equal(Expected(b => b[16] = b[17] = 0x75), Written(d => Assert.True(d.SetLed(new DeviceLedChange { Brightness = 46 }))));
        Assert.Equal(Expected(b => b[16] = b[17] = 0x00), Written(d => d.SetLed(new DeviceLedChange { Brightness = 0 })));
    }

    [Fact]
    public void AHeadphoneMuteIsLeftAsRead()
    {
        byte[] block = Marked();
        block[9] = 1;
        (WaveNeoDevice dev, FakeUsb usb) = Neo(block);
        dev.SetHpVolumeDb(-10);
        Assert.Equal(1, usb.Block[9]);
    }

    [Fact]
    public void AValueTheUnitHoldsIsNotWrittenAgain()
    {
        (WaveNeoDevice dev, FakeUsb usb) = Neo();
        Assert.True(dev.SetLed(new DeviceLedChange { Brightness = 20 }));   // 0x33, not the unit's 0x32
        usb.Writes.Clear();
        Assert.False(dev.SetLed(new DeviceLedChange { Brightness = 20 }));
        dev.SetMute(false);
        dev.SetGainDb(15);
        Assert.Empty(usb.Writes);
        Assert.False(dev.SetLed(new DeviceLedChange()));   // nothing asked, nothing sent
    }

    [Theory]
    [InlineData(18)]
    [InlineData(1)]
    [InlineData(0)]
    [InlineData(-9)]   // LIBUSB_ERROR_PIPE: a stall
    public void ABlockOfAnotherLengthIsRefusedBeforeAnyWrite(int answer)
    {
        (WaveNeoDevice dev, FakeUsb usb) = Neo();
        usb.ReadAnswer = answer;
        Assert.Throws<InvalidOperationException>(() => dev.ReadState());
        Assert.Throws<InvalidOperationException>(() => dev.SetMute(true));
        Assert.Throws<InvalidOperationException>(() => dev.SetGainDb(10));
        Assert.Throws<InvalidOperationException>(() => dev.SetHpVolumeDb(-10));
        Assert.Throws<InvalidOperationException>(() => dev.SetLed(new DeviceLedChange { Brightness = 50 }));
        Assert.DoesNotContain((byte)0x20, usb.Transfers);
        Assert.Contains("settings", dev.DumpBlocks().Keys);
    }

    [Fact]
    public void AShortWriteIsAnError()
    {
        (WaveNeoDevice dev, FakeUsb usb) = Neo();
        usb.WriteAnswer = 8;
        Assert.Contains("accepted 8 bytes", Assert.Throws<InvalidOperationException>(() => dev.SetMute(true)).Message);
    }

    [Fact]
    public void WhatTheMicrophoneLacksIsRefusedBeforeAnyTransfer()
    {
        (WaveNeoDevice dev, FakeUsb usb) = Neo();
        Action[] calls =
        [
            () => dev.SetLowCut(true), () => dev.SetExpander(true), () => dev.SetVoiceTune(true),
            () => dev.SetVoiceTuneStrength(50), () => dev.SetLowImpedance(true), () => dev.SetCrossfade(100),
            () => dev.SetPhantom(true), () => dev.SetClipGuard(true), () => dev.SetCompressor(true),
            () => dev.SetLed(new DeviceLedChange { RingBrightness = 50 }),
            () => dev.SetLed(new DeviceLedChange { Brightness = 50, MixColour = "#00ff00" }),
            () => ((IAudioDevice)dev).SetUnitGainLock(true),
            () => ((IAudioDevice)dev).SetEq(1, new DeviceEq(true, null)),
            () => ((IAudioDevice)dev).SetLineInGainDb(10),
        ];
        foreach (Action call in calls) Assert.Throws<InvalidOperationException>(call);
        Assert.Empty(usb.Transfers);
    }

    [Fact]
    public void TheTouchMuteIsReadBetweenPolls()
    {
        (WaveNeoDevice dev, FakeUsb usb) = Neo();
        Assert.False(dev.ReadState().Mute);
        usb.Block[4] = 1;   // a tap on the unit
        Assert.True(dev.ReadState().Mute);
        usb.Block[4] = 0;
        Assert.False(dev.ReadState().Mute);
        Assert.Empty(usb.Writes);
    }

    [Fact]
    public void TheDumpShowsTheBlockAndWhatItHolds()
    {
        (WaveNeoDevice dev, _) = Neo(Convert.FromHexString(DeskBlock));
        IReadOnlyDictionary<string, string> dump = dev.DumpBlocks();
        Assert.Equal(DeskBlock.ToUpperInvariant(), dump["settings"]);
        Assert.Equal("gain=15 dB mute=False headphones=-23.625 dB headphoneMute=False light=32/32", dump["decoded"]);
    }

    [Fact]
    public void TheRegistryDetectsTheNeoAfterTheOtherMicrophones()
    {
        static int[] Pids(IEnumerable<(ushort, ushort)> attached)
        {
            IReadOnlyList<IAudioDevice> found = DeviceRegistry.Match(attached);
            try { return [.. found.Select(d => (int)d.Info.ProductId)]; }
            finally { foreach (IAudioDevice d in found) d.Dispose(); }
        }
        Assert.Equal([0x0098], Pids([(0x0fd9, 0x0098)]));
        Assert.Equal([0x00b4, 0x0070, 0x0098], Pids([(0x0fd9, 0x0098), (0x0fd9, 0x0070), (0x0fd9, 0x00b4)]));
        IReadOnlyList<IAudioDevice> neo = DeviceRegistry.Match([(0x0fd9, 0x0098)]);
        try { Assert.IsType<WaveNeoDevice>(Assert.Single(neo)); }
        finally { foreach (IAudioDevice d in neo) d.Dispose(); }
    }

    [Fact]
    public void TheUdevRuleOpensTheNeo()
    {
        string rules = File.ReadAllText(Path.Combine(MicEqTests.RepoRoot, "packaging", "70-openxlr.rules"));
        Assert.Contains("""SUBSYSTEM=="usb", ATTRS{idVendor}=="0fd9", ATTRS{idProduct}=="0098", MODE="0660", """, rules);
    }

    [Fact]
    public void NoInterfaceIsClaimedForTheNeo()
    {
        // Its interface 3 is usbhid's; every other model's vendor interface is claimed.
        Assert.Equal(-1, InProcessUsbTransport.ClaimedInterface(0x0fd9, 0x0098));
        Assert.Equal(3, InProcessUsbTransport.ClaimedInterface(0x0fd9, 0x0070));
        Assert.Equal(3, InProcessUsbTransport.ClaimedInterface(0x0fd9, 0x00b4));
    }

    [Theory]
    [InlineData("0", null)]
    [InlineData("100", null)]
    [InlineData("101", "setLed: brightness must be a whole number from 0 to 100")]
    [InlineData("-1", "setLed: brightness must be a whole number from 0 to 100")]
    [InlineData("4.5", "setLed: brightness must be a whole number from 0 to 100")]
    [InlineData("\"40\"", "setLed: brightness must be a whole number from 0 to 100")]
    public void SetLedTakesABrightness(string value, string? error)
    {
        using var json = JsonDocument.Parse(value);
        var cmd = new Command { Cmd = "setLed", Control = "brightness", Value = json.RootElement.Clone() };
        using var mixer = new OpenXLR.Core.Mixing.Mixer();
        Assert.Equal(error, CommandValidation.Check(cmd, mixer, _ => null));
        if (error is null)
            Assert.Equal(new DeviceLedChange { Brightness = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture) }, CommandValidation.LedChange(cmd));
    }
}

/// <summary>
/// The daemon's side of the Wave Neo: the touch mute reaches the published
/// state at the next poll, and the mute light's brightness set through
/// <c>setLed</c> is kept for the unit and written again when it connects.
/// </summary>
// leds.json and the last state live under the configuration directory, which these tests redirect.
[Collection("xdg-config")]
public sealed class WaveNeoDaemonTests
{
    private static void WithConfigDir(Action<string> body)
    {
        string dir = Directory.CreateTempSubdirectory("openxlr-neo-").FullName;
        string? previous = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", dir);
        try { body(Path.Combine(dir, "openxlr", "leds.json")); }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", previous);
            Directory.Delete(dir, recursive: true);
        }
    }

    private static DeviceManager Manager(IAudioDevice unit)
    {
        var manager = new DeviceManager(NullLogger<DeviceManager>.Instance, new ConfigurationBuilder().Build(), () => [unit]);
        manager.SweepOnce();
        Assert.True(unit.Connected);
        return manager;
    }

    private static string? Set(DeviceManager manager, string control, string value)
    {
        using var json = JsonDocument.Parse(value);
        var cmd = new Command { Cmd = "setLed", Control = control, Value = json.RootElement.Clone() };
        return CommandValidation.CheckLed(cmd) ?? manager.ApplyLed(CommandValidation.LedChange(cmd));
    }

    [Fact]
    public void ATapOfTheTouchMuteReachesTheStateAtTheNextPoll() => WithConfigDir(_ =>
    {
        var usb = new WaveNeoDeviceTests.FakeUsb();
        using DeviceManager manager = Manager(new WaveNeoDevice(usb));
        Assert.False(manager.Snapshot().State!.Mute);
        usb.Block[4] = 1;
        manager.SweepOnce();
        Assert.True(manager.Snapshot().State!.Mute);
        usb.Block[4] = 0;
        manager.SweepOnce();
        Assert.False(manager.Snapshot().State!.Mute);
        // The headphone level and mute changed on the desktop follow the same way.
        BinaryPrimitives.WriteInt16LittleEndian(usb.Block.AsSpan(7), -10 * 256);
        usb.Block[9] = 1;
        manager.SweepOnce();
        Assert.Equal((-10.0, true), (manager.Snapshot().State!.HpVolumeDb, manager.Snapshot().State!.HpMute));
        Assert.Empty(usb.Writes);   // following the unit writes nothing
    });

    [Fact]
    public void TheBrightnessIsKeptAndWrittenBackAtConnect() => WithConfigDir(path =>
    {
        var usb = new WaveNeoDeviceTests.FakeUsb();
        using (DeviceManager manager = Manager(new WaveNeoDevice(usb)))
        {
            Assert.True(manager.Snapshot().Capabilities!.MuteLight);
            Assert.Empty(usb.Writes);   // nothing kept yet, nothing written at connect
            Assert.Null(Set(manager, "brightness", "100"));
            Assert.Equal((0xFF, 0xFF), (usb.Block[16], usb.Block[17]));
            Assert.Equal(new DeviceLed { Brightness = 100 }, manager.Snapshot().State!.Led);
            Assert.Equal(new DeviceLedChange { Brightness = 100 }, DeviceManager.LoadLeds()["0fd9:0098"]);
            using (JsonDocument file = JsonDocument.Parse(File.ReadAllText(path)))
                Assert.Equal(["brightness"], file.RootElement.GetProperty("0fd9:0098").EnumerateObject().Select(p => p.Name));
            // The ring's fields belong to another model, refused before anything is written or kept.
            usb.Writes.Clear();
            Assert.Equal("setLed: this unit has one light, set with brightness", Set(manager, "ringBrightness", "40"));
            Assert.Empty(usb.Writes);
            Assert.Equal(new DeviceLedChange { Brightness = 100 }, DeviceManager.LoadLeds()["0fd9:0098"]);
            Assert.Null(manager.SavedState()!.Led);
        }

        // The unit comes back with its light at 0x32, as it did after a replug on the desk: the kept brightness is written again.
        usb.Block[16] = usb.Block[17] = 0x32;
        usb.Writes.Clear();
        using (DeviceManager manager = Manager(new WaveNeoDevice(usb)))
        {
            byte[] written = Assert.Single(usb.Writes);
            byte[] expected = Convert.FromHexString(WaveNeoDeviceTests.DeskBlock);
            expected[16] = expected[17] = 0xFF;
            Assert.Equal(expected, written);

            // A reset forgets the brightness and leaves the light alone: the Neo's factory level is not known.
            usb.Writes.Clear();
            Assert.Null(Set(manager, "reset", "null"));
            Assert.Empty(usb.Writes);
            Assert.Empty(DeviceManager.LoadLeds());
        }
        usb.Block[16] = usb.Block[17] = 0x32;
        using (Manager(new WaveNeoDevice(usb))) Assert.Empty(usb.Writes);
    });

    [Fact]
    public void AnLedRingRefusesTheMuteLightsBrightness() => WithConfigDir(path =>
    {
        var usb = new Mk2HardwareEqTests.Unit();
        usb.Blocks[WaveFxLed.Block] = Mk2LedTests.FactoryBlock();
        using DeviceManager manager = Manager(new WaveXlrMk2Device(usb));
        Assert.True(manager.Snapshot().Capabilities!.LedRing);
        Assert.False(manager.Snapshot().Capabilities!.MuteLight);
        Assert.StartsWith("setLed: brightness is the Wave Neo's mute light", Set(manager, "brightness", "40"));
        Assert.False(File.Exists(path));
        Assert.DoesNotContain(usb.Calls, c => c.Type == 0x41 && c.Block == WaveFxLed.Block);
    });
}
