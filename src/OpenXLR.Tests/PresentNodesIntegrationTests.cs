using OpenXLR.Core;
using OpenXLR.Core.Mixing;

namespace OpenXLR.Tests;

/// <summary>
/// The nodes of XLR 2, Aux In, Line In and the Aux mix on a private PipeWire
/// server: loaded only while the unit has the hardware or something uses
/// them, at the levels and mutes the layout kept, without reloading any
/// other channel or mix.
/// </summary>
public sealed partial class MonitorVolumeIntegrationTests
{
    private static readonly string[] ProOnly = ["OpenXLR_ch_xlr2", "OpenXLR_ch_aux", "OpenXLR_ch_line", "OpenXLR_mix_auxout"];

    /// <summary>Every OpenXLR sink with its index, which changes when a sink is loaded again.</summary>
    private static Dictionary<string, string> OwnSinks()
        => ProcessRunner.Run("pactl", ["list", "sinks", "short"]).StdoutText.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split('\t')).Where(f => f[1].StartsWith("OpenXLR_", StringComparison.Ordinal)).ToDictionary(f => f[1], f => f[0]);

    /// <summary>The level and mute of a send's stream as the server has them, or null while it has none.</summary>
    private static (int Percent, bool Muted)? Send(PipeWireAdapter pw, string channel, string mix)
    {
        string? module = ProcessRunner.Run("pactl", ["list", "modules", "short"]).StdoutText.Split('\n')
            .FirstOrDefault(line => line.Contains("module-combine-sink", StringComparison.Ordinal)
                && line.Contains($"sink_name=OpenXLR_ch_{channel} ", StringComparison.Ordinal))?.Split('\t')[0];
        return module is not null && pw.FindCombineLegs(uint.Parse(module)).TryGetValue($"OpenXLR_mix_{mix}", out int index)
            && pw.CombineLegs().Levels.TryGetValue(index, out (int Percent, bool Muted) leg) ? leg : null;
    }

    [MonitorPipeWireFact]
    public void AOneInputUnitGetsNoNodesForTheProsInputsAndTheyComeWithAPro()
    {
        var pw = new PipeWireAdapter(); using var registry = pw.WatchGraph(); using var mixer = new Mixer(pw);
        List<uint> modules = [LineProParent()];
        try
        {
            modules.Add(LineProSource(pw, 18));
            mixer.SetAttached(true);
            mixer.SetInputJacks(1, false, false);
            mixer.Build(MixerConfig.Default());
            Dictionary<string, string> before = OwnSinks();
            Assert.All(ProOnly, name => Assert.DoesNotContain(name, before.Keys));
            Assert.Contains("OpenXLR_ch_xlr1", before.Keys);
            Assert.False(mixer.Snapshot().Mixes.Single(m => m.Id == "auxout").Present);
            Assert.Empty(mixer.MissingGraphNodes() ?? ["unknown"]);

            // Commands on what has no nodes are kept, and nothing waits or heals.
            mixer.SetLevel("aux", "stream", 0.5);
            mixer.SetChannelMuted("aux", "stream", false);
            mixer.SetChannelMuted("xlr2", "chat", true);
            mixer.SetLevel("game", "auxout", 0.25);
            mixer.SetMixVolume("auxout", 0.4);
            mixer.SetMixMuted("auxout", true);
            Assert.False(mixer.SyncPresentNodes());
            for (int i = 0; i < 8; i++) { mixer.EnsureCellLevels(out _, out IReadOnlyList<string> reloaded); Assert.Empty(reloaded); }

            // A Pro takes over: its inputs and the Aux mix come up as they were left.
            mixer.SetInputJacks(2, true, true);
            mixer.SetInputDeviceHint(["Wave_XLR_Pro_LINEPRO-"], hardwareOutputRouting: false, modelFallback: false);
            WaitForRecovery(() => { mixer.SyncPresentNodes(); return ProOnly.All(OwnSinks().ContainsKey); });
            Dictionary<string, string> pro = OwnSinks();
            Assert.All(before, sink => Assert.Equal(sink.Value, pro[sink.Key]));   // nothing else was loaded again
            WaitForRecovery(() => AllFed(mixer, "xlr1", "xlr2", "aux", "line"));
            WaitForRecovery(() => Send(pw, "aux", "stream") == (50, false));
            WaitForRecovery(() => Send(pw, "xlr2", "chat") is { Muted: true });
            WaitForRecovery(() => Send(pw, "game", "auxout") is { Percent: 25 });
            WaitForRecovery(() => pw.OwnSinkLevels().Any(s => s.Name == "OpenXLR_mix_auxout" && s.Muted));
            Assert.True(mixer.Snapshot().Mixes.Single(m => m.Id == "auxout").Present);

            // Unplugged, the last unit's nodes stay for its return.
            mixer.SetInputJacks(null, null);
            Assert.False(mixer.SyncPresentNodes());

            // The one-input unit again: they go, and the rest stays.
            mixer.SetInputJacks(1, false, false);
            Assert.True(mixer.SyncPresentNodes());
            WaitForRecovery(() => ProOnly.All(name => !OwnSinks().ContainsKey(name)));
            Assert.Equal(before.OrderBy(s => s.Key), OwnSinks().OrderBy(s => s.Key));
            MixerSettings saved = mixer.ExportSettings();
            Assert.Equal(0.5, saved.Levels["aux|stream"]);
            Assert.Contains("xlr2|chat", saved.ChannelMuted);
            Assert.False(mixer.SyncPresentNodes());
        }
        finally
        {
            mixer.TearDown();
            foreach (uint module in Enumerable.Reverse(modules)) UnloadModule(module);
        }
    }

    [MonitorPipeWireFact]
    public void AnOutputFedFromTheAuxMixLoadsItOnAnyUnit()
    {
        var pw = new PipeWireAdapter(); using var registry = pw.WatchGraph(); using var mixer = new Mixer(pw);
        pw.CreateNullSink("test_aux_output", "Test aux output");
        mixer.SetInputJacks(1, false, false);
        mixer.Build(MixerConfig.Default());
        mixer.SetMonitorOutputs(["test_aux_output"]);
        Assert.DoesNotContain("OpenXLR_mix_auxout", OwnSinks().Keys);

        Assert.Null(mixer.SetMonitorFeed("test_aux_output", "auxout"));
        WaitForRecovery(() => { mixer.EnsureMonitorRoutes(); return GraphLinksInto("test_aux_output").Count(l => l.From.StartsWith("OpenXLR_mix_auxout:", StringComparison.Ordinal)) == 2; });

        Assert.Null(mixer.SetMonitorFeed("test_aux_output", "monitor"));
        Assert.True(mixer.SyncPresentNodes());
        WaitForRecovery(() => !OwnSinks().ContainsKey("OpenXLR_mix_auxout"));
        Assert.All(GraphLinksInto("test_aux_output"), l => Assert.StartsWith("OpenXLR_mix_monitor:", l.From));
    }

    [MonitorPipeWireFact]
    public void ASourceBoundToXlr2LoadsItsNodesAndTheInterfaceTakesThemAway()
    {
        var pw = new PipeWireAdapter(); using var registry = pw.WatchGraph(); using var mixer = new Mixer(pw);
        List<uint> modules = [LineProParent()];
        try
        {
            modules.Add(LineProSource(pw, 2));
            mixer.SetInputJacks(1, false, false);
            mixer.Build(MixerConfig.Default());
            Assert.DoesNotContain("OpenXLR_ch_xlr2", OwnSinks().Keys);
            // A new microphone comes up muted in the monitors, also on a strip whose nodes it brings.
            mixer.SetChannelMuted("xlr2", "monitor", false);
            mixer.SetInputBinding("xlr2", new(LinePro, 0, 1));
            Assert.True(mixer.IsChannelMutedIn("xlr2", "monitor"));
            WaitForRecovery(() => Send(pw, "xlr2", "monitor") is { Muted: true });
            WaitForRecovery(() => { mixer.EnsureInputFeeds(); return IncomingRouteLinks("OpenXLR_ch_xlr2").Length == 2; });
            mixer.SetInputBinding("xlr2", null);
            WaitForRecovery(() => { mixer.SyncPresentNodes(); return !OwnSinks().ContainsKey("OpenXLR_ch_xlr2"); });
        }
        finally
        {
            mixer.TearDown();
            foreach (uint module in Enumerable.Reverse(modules)) UnloadModule(module);
        }
    }

    [MonitorPipeWireFact]
    public void DuckingKeyedByAnInputWithoutNodesStartsWhenTheInputComes()
    {
        var pw = new PipeWireAdapter(); using var registry = pw.WatchGraph(); using var mixer = new Mixer(pw);
        mixer.SetInputJacks(1, false, false);
        mixer.Build(MixerConfig.Default());
        mixer.SetDuckingPlan(new DuckingPlan(["xlr1", "xlr2"], new HashSet<string> { "game|monitor", "game|auxout" }, -40, 20, 10, 200, true));
        Assert.Contains("OpenXLR_mix_monitor.duck", OwnSinks().Keys);
        Assert.DoesNotContain("OpenXLR_mix_auxout.duck", OwnSinks().Keys);
        mixer.SetInputJacks(2, true, true);
        WaitForRecovery(() => { mixer.SyncPresentNodes(); return OwnSinks().ContainsKey("OpenXLR_ch_xlr2") && OwnSinks().ContainsKey("OpenXLR_mix_auxout.duck"); });
        mixer.SetInputJacks(1, false, false);
        Assert.True(mixer.SyncPresentNodes());
        WaitForRecovery(() => !OwnSinks().Keys.Any(k => k.StartsWith("OpenXLR_mix_auxout", StringComparison.Ordinal)));
        Assert.Contains("OpenXLR_mix_monitor.duck", OwnSinks().Keys);
    }
}
