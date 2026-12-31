using OpenXLR.Core;
using OpenXLR.Core.Mixing;

namespace OpenXLR.Tests;

/// <summary>
/// Insert chains on application channels against a private PipeWire: 0.1
/// played into the channel reaches a mix at 0.025 through a gain of a
/// quarter, at 0.1 whenever the chain is off or failed, never silent and
/// never the sum of the two paths.
/// </summary>
public sealed partial class MonitorVolumeIntegrationTests
{
    private const string FxChannel = "OpenXLR_ch_music", FxMix = "OpenXLR_mix_monitor";

    private static Mixer FxMixer(PipeWireAdapter pw, Func<long>? clock = null)
    {
        var mixer = new Mixer(pw) { Clock = clock ?? (() => Environment.TickCount64) };
        mixer.Build(new MixerConfig
        {
            Channels =
            [
                new("music", "Music") { Levels = new Dictionary<string, double> { ["monitor"] = 1 } },
                new("system", "System") { Levels = new Dictionary<string, double> { ["monitor"] = 1 } },
            ],
            Mixes = [new("monitor", "Monitor", MixKind.Monitor)],
        });
        FxSettle(mixer);
        return mixer;
    }

    private static void FxSettle(Mixer mixer)
        => CaptureChainFixture.Wait(() => { mixer.EnsureCellLevels(out var held); return !mixer.EnsureFilterRoutes() && held.Count == 0; });

    private static string[] FxNodes(PipeWireAdapter pw, string channel = "music")
        => [.. pw.DumpNodes().Select(n => n.Name).Where(n => n.StartsWith($"OpenXLR_chfx_{channel}_", StringComparison.Ordinal)).Order()];

    private static FilterHandle FxChain(Mixer mixer)
        => ((Dictionary<string, FilterHandle>)typeof(Mixer).GetField("_chains",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(mixer)!)["music"];

    [MonitorPipeWireFact]
    public void AnApplicationChannelsChainIsHeardInItsMixesAndLeavesItsSinkAlone()
    {
        var pw = new PipeWireAdapter();
        using var registry = pw.WatchGraph();
        using var mixer = FxMixer(pw);
        int? sink = pw.FindNodeId(FxChannel);
        Assert.Equal(2, mixer.Snapshot().Channels.Single(c => c.Id == "music").ChainWidth);
        CaptureLevel(.1, FxChannel, FxMix);

        mixer.SetInserts("music", [CaptureChainFixture.Gain(2)]);
        Assert.Null(Assert.Single(mixer.Snapshot().Inserts["music"]).Error);
        Assert.Equal(["music"], mixer.FxCarrying);
        CaptureLevel(.025, FxChannel, FxMix);
        CaptureLevel(.1, "OpenXLR_ch_system", FxMix);
        Assert.Equal(["OpenXLR_mix_monitor"], CombineLegs(pw, FxChannel + ".fx").Keys);
        // The meter reads what the mixes hear.
        CaptureChainFixture.Wait(() =>
        {
            string[] links = CaptureChainFixture.Topology(([], [])).Links;
            return links.Contains($"{FxChannel}.fx -> meter:{FxChannel}.fx") && !links.Contains($"{FxChannel} -> meter:{FxChannel}");
        }, () => string.Join("\n", CaptureChainFixture.Topology(([], [])).Links));

        // Volume, send level and mute act on the processed sound.
        mixer.SetChannelVolume("music", .5);
        CaptureLevel(.025 * .125, FxChannel, FxMix);
        mixer.SetChannelVolume("music", 1);
        mixer.SetChannelMuted("music", "monitor", true);
        CaptureLevel(0, FxChannel, FxMix);
        mixer.SetChannelMuted("music", "monitor", false);

        // A control goes to the running plugin.
        string[] nodes = FxNodes(pw);
        mixer.SetInsertParam("music", "gain", "gain", .5);
        CaptureLevel(.05, FxChannel, FxMix);
        Assert.Equal(nodes, FxNodes(pw));

        // The last active insert takes the route with it.
        mixer.SetInsertBypass("music", "gain", true);
        CaptureLevel(.1, FxChannel, FxMix);
        CaptureChainFixture.Wait(() => FxNodes(pw).Length == 0 && pw.FindNodeId(FxChannel + ".fx") is null);
        mixer.SetInsertBypass("music", "gain", false);
        CaptureLevel(.05, FxChannel, FxMix);
        mixer.SetInserts("music", []);
        CaptureLevel(.1, FxChannel, FxMix);
        Assert.Empty(mixer.FxCarrying);
        Assert.Equal(sink, pw.FindNodeId(FxChannel));
    }

    [MonitorPipeWireFact]
    public void ADeadApplicationChainIsBuiltAgainAndGivenUpOnWithTheChannelStillPlaying()
    {
        var pw = new PipeWireAdapter();
        using var registry = pw.WatchGraph();
        using var mixer = FxMixer(pw);
        mixer.SetInserts("music", [CaptureChainFixture.Gain(2)]);
        for (int death = 1; death <= 3; death++)
        {
            string[] old = FxNodes(pw);
            var holder = FxChain(mixer).Process;
            holder.Kill();
            Assert.True(holder.WaitForExit(2000));
            CaptureChainFixture.Wait(() =>
            {
                mixer.EnsureFilterRoutes();
                string[] now = FxNodes(pw);
                return death == 3 ? now.Length == 0 : now.Length > 0 && !old.Intersect(now).Any();
            });
            CaptureLevel(death == 3 ? .1 : .025, FxChannel, FxMix);
        }
        Assert.Contains(RestartPolicy.GivenUp, Assert.Single(mixer.Snapshot().Inserts["music"]).Error);
        Assert.Null(pw.FindNodeId(FxChannel + ".fx"));
    }

    [MonitorPipeWireFact]
    public void ARejectedChainLinkOpensTheChannelsOwnSendsAlsoWhenAChainIsReplaced()
    {
        var pw = new PipeWireAdapter();
        using var registry = pw.WatchGraph();
        long now = 0;
        using var mixer = FxMixer(pw, () => now);
        mixer.SetInserts("music", [CaptureChainFixture.Gain(2)]);
        CaptureLevel(.025, FxChannel, FxMix);
        RejectNextRouteLink("OpenXLR_chfx_music_", FxChannel + ".fx:playback_FR",
            () => mixer.SetInserts("music", [CaptureChainFixture.Gain(2, .5)]));
        Assert.NotNull(Assert.Single(mixer.Snapshot().Inserts["music"]).Error);
        Assert.Empty(mixer.FxCarrying);
        CaptureLevel(.1, FxChannel, FxMix);
        // The sweep leaves it alone for a while, then connects it.
        mixer.EnsureFilterRoutes();
        Assert.Empty(mixer.FxCarrying);
        now += 11_000;
        CaptureChainFixture.Wait(() => { mixer.EnsureFilterRoutes(); return mixer.FxCarrying.Count == 1; });
        Assert.Null(Assert.Single(mixer.Snapshot().Inserts["music"]).Error);
        CaptureLevel(.05, FxChannel, FxMix);
    }

    [MonitorPipeWireFact]
    public void LayoutChangesKeepTheRunningChainAndFollowTheMixes()
    {
        var pw = new PipeWireAdapter();
        using var registry = pw.WatchGraph();
        using var mixer = FxMixer(pw);
        mixer.SetInserts("music", [CaptureChainFixture.Gain(2)]);
        string[] chain = FxNodes(pw);
        mixer.CreateMix("Other", _ => null, MixKind.Monitor);
        Assert.Equal(["music"], mixer.FxCarrying);
        CaptureLevel(0, FxChannel, "OpenXLR_mix_other");   // a new send starts muted on both paths
        mixer.SetChannelMuted("music", "other", false);
        CaptureLevel(.025, FxChannel, "OpenXLR_mix_other");
        CaptureLevel(.025, FxChannel, FxMix);
        mixer.DeleteMix("other", _ => null);
        CaptureLevel(.025, FxChannel, FxMix);

        mixer.RenameApplicationChannel("music", "Records", _ => null);
        CaptureLevel(.025, FxChannel, FxMix);
        Assert.Equal(chain, FxNodes(pw));

        // Lost from outside, the effects sink is loaded again.
        ProcessRunner.Run("pw-cli", ["destroy", pw.FindNodeId(FxChannel + ".fx")!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        CaptureChainFixture.Wait(() => pw.FindNodeId(FxChannel + ".fx") is null);
        CaptureChainFixture.Wait(() => { mixer.EnsureFilterRoutes(); return pw.FindNodeId(FxChannel + ".fx") is not null && mixer.FxCarrying.Count == 1; });
        CaptureLevel(.025, FxChannel, FxMix);

        mixer.DeleteApplicationChannel("music", _ => null);
        CaptureChainFixture.Wait(() => FxNodes(pw).Length == 0
            && pw.FindNodeId(FxChannel) is null && pw.FindNodeId(FxChannel + ".fx") is null);
        Assert.False(mixer.ExportSettings().Inserts.ContainsKey("music"));
    }

    [MonitorPipeWireFact]
    public void ApplicationChainsSurviveARebuildAndFollowProfiles()
    {
        var pw = new PipeWireAdapter();
        using var registry = pw.WatchGraph();
        var settings = new MixerSettings { Inserts = new() { ["music"] = [CaptureChainFixture.Gain(2)] } };
        using var mixer = new Mixer(pw);
        mixer.Build(MixerConfig.FromSettings(settings));
        mixer.ApplySettings(settings);
        FxSettle(mixer);
        Assert.Equal(["music"], mixer.FxCarrying);
        string[] chain = FxNodes(pw);
        MixerScene with = mixer.ExportScene();
        mixer.ApplyScene(with);
        Assert.Equal(chain, FxNodes(pw));
        // A profile that does not name the channel leaves its chain, one that names it empty clears it.
        mixer.ApplyScene(new MixerScene { Inserts = new() { ["mix:monitor"] = [] } });
        Assert.Equal(chain, FxNodes(pw));
        mixer.ApplyScene(new MixerScene { Inserts = new() { ["music"] = [] } });
        Assert.Empty(mixer.FxCarrying);
        mixer.ApplyScene(with);
        Assert.Equal(["music"], mixer.FxCarrying);

        FxSettle(mixer);
        long starts = pw.LinkHelperStarts;
        for (int i = 0; i < 30; i++) { Assert.False(mixer.EnsureFilterRoutes()); Assert.False(mixer.EnsureCellLevels()); }
        Assert.Equal(starts, pw.LinkHelperStarts);
        mixer.TearDown();
        CaptureChainFixture.Wait(() => pw.DumpNodes().All(n => !n.Name.StartsWith("OpenXLR_ch", StringComparison.Ordinal)));
    }
}
