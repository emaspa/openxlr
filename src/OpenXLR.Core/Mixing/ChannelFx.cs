namespace OpenXLR.Core.Mixing;

/// <summary>
/// Insert chains on application channels. Applications play into the
/// channel's combine sink themselves, and that sink's internal streams are
/// the channel's sends, so there is no link of the mixer's in front of the
/// sends to put a chain in. The chain runs beside the sink instead:
///
///   apps -> OpenXLR_ch_&lt;id&gt; -> its sends (closed while the route carries)
///                 | monitor
///                 +-> chain -> OpenXLR_ch_&lt;id&gt;.fx -> its sends -> every mix
///
/// The <c>.fx</c> sink is a hidden combine of its own, as the dry monitor
/// route has (<see cref="SetMonitorDry"/>). No application stream moves when
/// a chain comes or goes, and a channel without an active insert has neither
/// the chain nor the sink.
///
/// The sends move to the route only once it is whole: every mix has its
/// send, all of them are closed, and the chain is linked on both sides. When
/// any of that fails the channel's own sends open again, so it plays without
/// its inserts and is never silent. The path being left always closes before
/// the other opens, so the channel is never heard twice.
///
/// The combine names its mixes and duck buses exactly. One that grew a send
/// into a new mix by itself would play into it before its level was written.
/// A changed set loads the combine again; the chain keeps running.
/// </summary>
public sealed partial class Mixer
{
    private sealed class FxRoute
    {
        /// <summary>The hidden combine, or null while it is not loaded.</summary>
        public uint? Module { get; set; }
        /// <summary>The mixes and duck buses the combine was loaded for, as its slaves pattern.</summary>
        public string Pattern { get; set; } = "";
        /// <summary>Every send existed and was closed, so the route may carry once it is linked.</summary>
        public bool Ready { get; set; }
        public PortLink? Input { get; set; }
        public PortLink? Output { get; set; }
        /// <summary>Sweeps in a row that found one of its sends gone or linked wrongly.</summary>
        public int LostSweeps { get; set; }
        public long? FailedAt { get; set; }
        public bool Carries => Ready && Input is not null && Output is not null;
    }

    // Channel id to route. A route exists exactly while its chain is in _chains.
    private readonly Dictionary<string, FxRoute> _fxRoutes = new(StringComparer.Ordinal);
    // The route's sends by cell: into the mix, and into the mix's duck bus.
    private readonly Dictionary<string, int> _fxLegIndex = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _fxDuckLegIndex = new(StringComparer.Ordinal);
    private long _fxChainGeneration;

    /// <summary>Whether a chain key's chain belongs to an input strip or a capture input.</summary>
    private bool IsInputChainLocked(string key)
        => !key.StartsWith("mix:", StringComparison.Ordinal) && !_fxRoutes.ContainsKey(key);

    /// <summary>
    /// The sink whose monitor carries the channel as its mixes hear it: the
    /// route's while it carries, else the channel's own. The channel's meter,
    /// a ducking key and the pairs of hardware mixing read it.
    /// </summary>
    private string ChannelTapLocked(ChannelDefinition channel)
        => _fxRoutes.TryGetValue(channel.Id, out FxRoute? route) && route.Carries ? channel.FxSinkName : channel.SinkName;

    /// <summary>Whether the route carries this send, and the channel's own streams are held closed for it.</summary>
    private bool FxCarriesLocked(string channel, string mix)
    {
        string cell = Cell(channel, mix);
        return _fxRoutes.TryGetValue(channel, out FxRoute? route) && route.Carries
            && _cells.Contains(cell) && _fxLegIndex.ContainsKey(cell)
            && (!UsesDuckBusLocked(cell, mix) || _fxDuckLegIndex.ContainsKey(cell));
    }

    /// <summary>What the route's two streams of a send should carry; both closed while it does not carry the send.</summary>
    private ((double Level, bool Muted) Direct, (double Level, bool Muted) Bus) FxLegTargetsLocked(string channel, string mix)
    {
        if (!FxCarriesLocked(channel, mix)) return ((0, true), (0, true));
        (double, bool) target = CellTargetLocked(channel, mix, out _);
        return UsesDuckBusLocked(Cell(channel, mix), mix) ? ((0, true), target) : (target, (0, true));
    }

    /// <summary>Write the route's streams of a send, the one it does not use first.</summary>
    private void WriteFxLegsLocked(string channel, string mix)
    {
        string cell = Cell(channel, mix);
        var (direct, bus) = FxLegTargetsLocked(channel, mix);
        bool hasDirect = _fxLegIndex.TryGetValue(cell, out int directLeg), hasBus = _fxDuckLegIndex.TryGetValue(cell, out int busLeg);
        if (hasBus && bus.Muted) WriteLegLocked(busLeg, bus);
        if (hasDirect) WriteLegLocked(directLeg, direct);
        if (hasBus && !bus.Muted) WriteLegLocked(busLeg, bus);
    }

    private string FxPatternLocked() => ExactSinks(CombineSinkNamesLocked().Order(StringComparer.Ordinal));

    /// <summary>
    /// Build one application channel's chain again, or take it down when no
    /// insert is active. A running route keeps its sink: the new chain takes
    /// the old one's place between two links. A chain that cannot be built
    /// leaves the channel on its own sends, with the reason on the inserts.
    /// </summary>
    private void WireFxChainLocked(ChannelDefinition channel)
    {
        string id = channel.Id;
        InputRoute wanted = InputRouteLocked(channel, null);
        _chainStructures[id] = wanted.Structure;
        _insertErrors.Remove(id);
        if (!wanted.ActiveInserts) { RemoveFxRouteLocked(channel); return; }
        if (_restarts.Blocked(id))
        {
            RemoveFxRouteLocked(channel);
            _insertErrors[id] = _restarts.Message(id);
            return;
        }
        FilterHandle chain;
        try
        {
            chain = _pw.CreateChannelChain($"{id}_{++_fxChainGeneration}", $"OpenXLR {channel.Name} Inserts",
                [.. wanted.Inserts.Where(i => PluginCatalog.Find(i)?.Fits(wanted.Width) == true)]);
        }
        catch (Exception ex)
        {
            RemoveFxRouteLocked(channel);
            _insertErrors[id] = ex.Message;
            return;
        }
        if (!_fxRoutes.TryGetValue(id, out FxRoute? route)) _fxRoutes[id] = route = new FxRoute();
        FilterHandle? old = _chains.GetValueOrDefault(id);
        // The old chain falls silent before the new one is heard.
        if (route.Output is not null) { _pw.Unlink(route.Output); route.Output = null; }
        if (route.Input is not null) { _pw.Unlink(route.Input); route.Input = null; }
        _chains[id] = chain;
        if (old is not null) _pw.StopFilter(old);
        route.FailedAt = null;
        SyncFxRouteLocked(channel, route);
    }

    /// <summary>
    /// The sweep's part, also run once a layout or ducking change is done:
    /// follow the mixes and duck buses, finish a route whose sends were late,
    /// repair its links, and build a chain that died again on its restart
    /// budget. True when the graph changed.
    /// </summary>
    private bool SyncFxRoutesLocked()
    {
        if (!_built) return false;
        bool changed = false;
        foreach (string id in _fxRoutes.Keys.ToList())
        {
            if (_config.Channels.FirstOrDefault(c => c.Id == id) is not { } channel) continue;
            if (_chains.TryGetValue(id, out FilterHandle? chain) && !chain.IsAlive)
            {
                ChainDiedLocked(id, chain);
                WireFxChainLocked(channel);   // leaves the chain off once it has failed enough
                EndUnusedWineLocked();        // which can retire the last bridged plugin
                changed = true;
            }
            else changed |= SyncFxRouteLocked(channel, _fxRoutes[id]);
        }
        return changed;
    }

    private bool SyncFxRouteLocked(ChannelDefinition channel, FxRoute route)
    {
        if (route.FailedAt is long failed && Clock() - failed < (long)DryRetry.TotalMilliseconds) return false;
        bool changed = false;
        try
        {
            string pattern = FxPatternLocked();
            if (route.Module is uint gone && _pw.SinkExists(channel.FxSinkName) == false)
            {
                // Removed outside the daemon: its module id may be someone else's by now.
                _pw.ForgetModule(gone);
                route.Module = null;
            }
            if (route.Module is null || route.Pattern != pattern || route.LostSweeps >= LegMissingSweeps)
            {
                UnloadFxSinkLocked(channel, route);
                EnsurePulseHeadroomLocked(newStreams: CombineSinkNamesLocked().Count(), newNodes: 1);
                route.Module = _pw.CreateCombineSink(channel.FxSinkName, pattern, $"OpenXLR {channel.Name} effects", visible: false);
                route.Pattern = pattern;
                changed = true;
            }
            if (!route.Ready)
            {
                if (!CloseFxLegsLocked(channel, route)) return changed;   // late sends: the next sweep looks again
                route.Ready = true;
                changed = true;
            }
            changed |= LinkFxLocked(channel, route);
            route.FailedAt = null;
            _insertErrors.Remove(channel.Id);
        }
        catch (InvalidOperationException ex)
        {
            UnloadFxSinkLocked(channel, route);
            if (_insertErrors.GetValueOrDefault(channel.Id) != ex.Message)
                _pw.Note($"The inserts of {channel.Id} could not be connected, so it plays without them: {ex.Message}");
            _insertErrors[channel.Id] = ex.Message;
            route.FailedAt = Clock();
            changed = true;
        }
        return changed;
    }

    /// <summary>Close every send of a fresh combine before anything plays into it. False while one is still missing.</summary>
    private bool CloseFxLegsLocked(ChannelDefinition channel, FxRoute route)
    {
        string[] wanted = [.. CombineSinkNamesLocked()];
        long deadline = Environment.TickCount64 + (long)DryLegWait.TotalMilliseconds;
        IReadOnlyDictionary<string, int>? legs;
        while ((legs = _pw.TryFindCombineLegs(route.Module!.Value)) is null || !wanted.All(legs.ContainsKey))
        {
            if (Environment.TickCount64 >= deadline) return false;
            Thread.Sleep(50);
        }
        IndexFxLegsLocked(channel.Id, legs);
        foreach (string sink in wanted) WriteLegLocked(legs[sink], (0, true));
        return true;
    }

    private void IndexFxLegsLocked(string channel, IReadOnlyDictionary<string, int> legs)
    {
        foreach (MixDefinition mix in _config.Mixes)
        {
            if (legs.TryGetValue(mix.SinkName, out int direct)) _fxLegIndex[Cell(channel, mix.Id)] = direct;
            if (_duckBuses.ContainsKey(mix.Id) && legs.TryGetValue(mix.DuckBusName, out int bus)) _fxDuckLegIndex[Cell(channel, mix.Id)] = bus;
        }
    }

    /// <summary>Map the routes' streams to their cells (part of <see cref="DiscoverLegsLocked"/>).</summary>
    private void DiscoverFxLegsLocked()
    {
        _fxLegIndex.Clear();
        _fxDuckLegIndex.Clear();
        foreach ((string channel, FxRoute route) in _fxRoutes)
            if (route.Module is uint module) IndexFxLegsLocked(channel, _pw.FindCombineLegs(module));
    }

    /// <summary>Link the chain between the channel's monitor and the route's sink, or repair those links.</summary>
    private bool LinkFxLocked(ChannelDefinition channel, FxRoute route)
    {
        FilterHandle chain = _chains[channel.Id];
        bool carried = route.Carries;
        (PortLink input, bool inputChanged) = Whole(route.Input, channel.SinkName, "monitor", chain.SinkName);
        route.Input = input;
        (PortLink output, bool outputChanged) = Whole(route.Output, chain.SourceName, "capture", channel.FxSinkName);
        route.Output = output;
        if (!carried) MoveChannelTapLocked(channel);
        return inputChanged || outputChanged;

        (PortLink Link, bool Changed) Whole(PortLink? link, string from, string prefix, string to)
        {
            if (link is not null)
            {
                LinkHealth health = _pw.EnsureLinks(link);
                if (health != LinkHealth.Broken) return (link, health == LinkHealth.Relinked);
            }
            PortLink fresh = _pw.LinkNodes(from, prefix, to, "playback");
            if (link is not null) _pw.Unlink(new PortLink([.. link.Pairs.Except(fresh.Pairs)]));
            if (fresh.Complete && fresh.Pairs.Count == 2) return (fresh, true);
            _pw.Unlink(fresh);
            throw new InvalidOperationException($"{from} could not be linked to {to}.");
        }
    }

    /// <summary>
    /// Everything that hears the channel follows a route that started or
    /// stopped carrying: its sends, its meter and its pair on the Pro. A
    /// ducking key follows with the buses' own sweep.
    /// </summary>
    private void MoveChannelTapLocked(ChannelDefinition channel)
    {
        foreach (MixDefinition mix in _config.Mixes)
            if (_cells.Contains(Cell(channel.Id, mix.Id))) ApplyCellLocked(channel.Id, mix.Id);
        if (_combineModules.ContainsKey(channel.Id)) _meters.Retarget($"ch:{channel.Id}", ChannelTapLocked(channel));
        RetapHardwarePairLocked(channel);
    }

    /// <summary>Give the sends back to the channel's own sink, then unload the route's. The chain keeps running.</summary>
    private void UnloadFxSinkLocked(ChannelDefinition channel, FxRoute route)
    {
        if (route.Output is not null) _pw.Unlink(route.Output);
        route.Output = null;
        route.Ready = false;
        route.LostSweeps = 0;
        // Whether or not it still carried: a chain being replaced has its
        // links undone while the channel's own sends are closed for it.
        MoveChannelTapLocked(channel);
        foreach (MixDefinition mix in _config.Mixes) ForgetFxLegsLocked(Cell(channel.Id, mix.Id));
        if (route.Module is not uint module) return;
        route.Module = null;
        try { UnloadNodeLocked(module, channel.FxSinkName); }
        catch (InvalidOperationException ex) { _pw.Note($"The effects sink of {channel.Id} could not be unloaded: {ex.Message}"); }
    }

    private void ForgetFxLegsLocked(string cell)
    {
        if (_fxLegIndex.Remove(cell, out int direct)) _legWritten.Remove(direct);
        if (_fxDuckLegIndex.Remove(cell, out int bus)) _legWritten.Remove(bus);
    }

    /// <summary>Take a channel's route and chain down; its own sends play again first.</summary>
    private void RemoveFxRouteLocked(ChannelDefinition channel)
    {
        if (!_fxRoutes.TryGetValue(channel.Id, out FxRoute? route)) return;
        UnloadFxSinkLocked(channel, route);
        if (route.Input is not null) _pw.Unlink(route.Input);
        if (_chains.Remove(channel.Id, out FilterHandle? chain)) _pw.StopFilter(chain);
        _fxRoutes.Remove(channel.Id);
    }

    /// <summary>
    /// The channel's sink is about to be loaded again, which takes the
    /// chain's input link with it. Its new sends open as they come up, and
    /// the next <see cref="SyncFxRoutesLocked"/> links the chain again.
    /// </summary>
    private void SuspendFxInputLocked(string id)
    {
        if (!_fxRoutes.TryGetValue(id, out FxRoute? route) || route.Input is null) return;
        _pw.Unlink(route.Input);
        route.Input = null;
    }

    /// <summary>Whether the route's streams of a send are on their levels; counts a sweep that finds one lost or crossed.</summary>
    private bool FxLegsHeldLocked(string channel, string mix, IReadOnlyDictionary<int, (int Percent, bool Muted)> legs,
        IReadOnlySet<int> mislinked, HashSet<string> lost)
    {
        if (!_fxRoutes.TryGetValue(channel, out FxRoute? route) || !route.Ready) return true;
        var (direct, bus) = FxLegTargetsLocked(channel, mix);
        string cell = Cell(channel, mix);
        return Held(_fxLegIndex, direct) & Held(_fxDuckLegIndex, bus);

        bool Held(Dictionary<string, int> index, (double Level, bool Muted) target)
        {
            if (!index.TryGetValue(cell, out int leg)) return true;
            if (mislinked.Contains(leg)) lost.Add(channel);
            if (!legs.TryGetValue(leg, out (int Percent, bool Muted) now)) { lost.Add(channel); return true; }
            return now.Percent == PipeWireAdapter.SinkInputPercent(target.Level) && now.Muted == target.Muted;
        }
    }

    /// <summary>Stop every route with the graph; the adapter unloads the sinks with the rest.</summary>
    private void DropFxRoutesLocked()
    {
        foreach ((string id, FxRoute route) in _fxRoutes)
        {
            if (route.Output is not null) _pw.Unlink(route.Output);
            if (route.Input is not null) _pw.Unlink(route.Input);
            if (_chains.Remove(id, out FilterHandle? chain)) _pw.StopFilter(chain);
        }
        _fxRoutes.Clear();
        _fxLegIndex.Clear();
        _fxDuckLegIndex.Clear();
    }

    /// <summary>The application channels whose chain carries their sends now, for tests and diagnostics.</summary>
    internal IReadOnlyCollection<string> FxCarrying
    {
        get { lock (_gate) return [.. _fxRoutes.Where(r => r.Value.Carries).Select(r => r.Key)]; }
    }
}
