using OpenXLR.Core.Mixing;

namespace OpenXLR.Tests;

public sealed partial class DspAudioIntegrationTests
{
    /// <summary>
    /// A ducked application channel with a chain is ducked after its chain,
    /// and a key with a chain keys what its mixes hear: at a hundredth of its
    /// level it falls under the threshold and the ducking lets go.
    /// </summary>
    [DspPipeWireFact]
    public void AnApplicationChainSitsBeforeTheDuckingOfItsSendsAndItsKey()
    {
        using var f = new DuckAudio();
        f.Mixer.SetInserts("music", [CaptureChainFixture.Gain(2, .5)]);
        f.Level("monitor", .1);                              // music at half, chat at 0.05
        f.Mixer.SetDuckingPlan(DuckPlan);
        f.Level("monitor", DuckedMusic / 2 + .05);
        Assert.Equal(["music"], f.Mixer.FxCarrying);
        f.Level("stream", .5 + DuckedMusic / 2 + .05);

        f.Mixer.SetInserts("key", [CaptureChainFixture.Gain(2, .001)]);
        f.Mixer.EnsureFilterRoutes();
        f.Level("monitor", .1);
        f.Mixer.SetInserts("key", []);
        f.Mixer.EnsureFilterRoutes();
        f.Level("monitor", DuckedMusic / 2 + .05);

        f.Mixer.SetInserts("music", []);
        f.Level("monitor", DuckedMusic + .05);
        f.Mixer.SetInserts("music", [CaptureChainFixture.Gain(2, .5)]);
        f.Mixer.SetDuckingPlan(null);
        f.Level("monitor", .1);
    }
}
