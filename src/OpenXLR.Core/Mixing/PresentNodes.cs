namespace OpenXLR.Core.Mixing;

/// <summary>
/// Which structural channels and mixes have PipeWire nodes. XLR 2, Aux In,
/// Line In and the Aux mix belong to hardware most units do not have, and
/// every one of them costs a sink and a stream per send: each stream the
/// desktop opens is checked against all of them. The layout always holds
/// them, with their levels and mutes; their nodes exist only while the
/// channel is present (<see cref="ChannelPresentLocked"/>) or the mix is
/// used. The sweep loads and unloads them as a unit comes and goes, and
/// nothing that carries audio for the others is rebuilt.
/// </summary>
public sealed partial class Mixer
{
    /// <summary>How long a node that could not be loaded or unloaded waits for its next try.</summary>
    private static readonly TimeSpan PresentRetry = TimeSpan.FromSeconds(30);

    // Channels and mixes of the layout without nodes. Empty while no graph is built.
    private readonly HashSet<string> _dormantChannels = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dormantMixes = new(StringComparer.Ordinal);
    // "channel:<id>" or "mix:<id>" to the clock time of the failed change.
    private readonly Dictionary<string, long> _presentFailedAt = new(StringComparer.Ordinal);

    private bool DormantCellLocked(string channel, string mix) => _dormantChannels.Contains(channel) || _dormantMixes.Contains(mix);

    /// <summary>The mixes that have a sink now.</summary>
    private IEnumerable<MixDefinition> LiveMixesLocked() => _config.Mixes.Where(m => !_dormantMixes.Contains(m.Id));

    /// <summary>
    /// Whether a mix has something to play into. Only the Aux mix can be
    /// without: it needs a unit with the USB Aux port, by the same rules as
    /// Aux In, or an output fed from it, which any unit can have.
    /// </summary>
    private bool MixPresentLocked(MixDefinition mix)
    {
        if (mix.Kind != MixKind.AuxPort) return true;
        if (_monitorFeeds.Values.Any(feed => MonitorFeed.Includes(feed, mix.Id))) return true;
        bool? aux = _deviceXlrInputs is null ? _lastAuxInput : _deviceAuxInput;
        return (_deviceXlrInputs ?? _lastXlrInputs) is null ? _attached : aux is not false;
    }

    /// <summary>Decide, before a build loads anything, what it leaves out.</summary>
    private void ChooseDormantLocked()
    {
        _presentFailedAt.Clear();
        _dormantChannels.Clear();
        _dormantMixes.Clear();
        _dormantChannels.UnionWith(_config.Channels.Where(c => !ChannelPresentLocked(c)).Select(c => c.Id));
        _dormantMixes.UnionWith(_config.Mixes.Where(m => !MixPresentLocked(m)).Select(m => m.Id));
    }

    /// <summary>
    /// Load the nodes of channels and mixes that became present and unload
    /// those of the ones that no longer are. Called from the sweep. One that
    /// fails stays as it was and is tried again after
    /// <see cref="PresentRetry"/>. True when the graph changed.
    /// </summary>
    public bool SyncPresentNodes()
    {
        lock (_gate) return SyncPresentNodesLocked();
    }

    private bool SyncPresentNodesLocked()
    {
        if (!_built) return false;
        bool changed = false;
        // What goes, goes first: it frees the files what comes needs.
        foreach (ChannelDefinition channel in _config.Channels.Where(c => !_dormantChannels.Contains(c.Id) && !ChannelPresentLocked(c)).ToList())
            changed |= TryPresentLocked("channel:" + channel.Id, channel.Name, () => UnloadChannelLocked(channel));
        foreach (MixDefinition mix in LiveMixesLocked().Where(m => !MixPresentLocked(m)).ToList())
            changed |= TryPresentLocked("mix:" + mix.Id, mix.Name, () => UnloadMixLocked(mix));
        changed |= LoadPresentMixesLocked();
        foreach (ChannelDefinition channel in _config.Channels.Where(c => _dormantChannels.Contains(c.Id) && ChannelPresentLocked(c)).ToList())
            changed |= TryPresentLocked("channel:" + channel.Id, channel.Name, () => LoadChannelLocked(channel));
        if (changed) SyncDuckingLocked();
        return changed;
    }

    /// <summary>The mixes' half alone, for an output that is about to be fed from one.</summary>
    private bool LoadPresentMixesLocked()
    {
        bool changed = false;
        if (_dormantMixes.Count == 0) return false;
        foreach (MixDefinition mix in _config.Mixes.Where(m => _dormantMixes.Contains(m.Id) && MixPresentLocked(m)).ToList())
            changed |= TryPresentLocked("mix:" + mix.Id, mix.Name, () => LoadMixLocked(mix));
        return changed;
    }

    private bool TryPresentLocked(string key, string name, Action change)
    {
        if (_presentFailedAt.TryGetValue(key, out long failed) && Clock() - failed < (long)PresentRetry.TotalMilliseconds) return false;
        try
        {
            change();
            _presentFailedAt.Remove(key);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or AggregateException or IOException)
        {
            if (!_presentFailedAt.ContainsKey(key)) _pw.Note($"The nodes of {name} could not follow the connected device; trying again: {ex.Message}");
            _presentFailedAt[key] = Clock();
            return false;
        }
    }

    /// <summary>Load one channel's combine, close its sends to their faders and only then feed it.</summary>
    private void LoadChannelLocked(ChannelDefinition channel)
    {
        string id = channel.Id;
        EnsurePulseHeadroomLocked(newStreams: LiveMixesLocked().Count() + _duckBuses.Count, newNodes: 2);
        SuspendDuckBusesLocked();
        try
        {
            uint module = _pw.CreateCombineSink(channel.SinkName, MixSinkPattern, $"OpenXLR {channel.Name}", visible: channel.IsApplication);
            _combineModules[id] = module;
            _dormantChannels.Remove(id);
            try
            {
                if (!WaitForLegsLocked([module], CombineSinkNamesLocked()))
                    throw new InvalidOperationException("the channel's sends did not come up within 3 s");
                foreach (MixDefinition mix in LiveMixesLocked()) ApplyCellLocked(id, mix.Id);
                SyncMicrophonePauseLocked();
            }
            catch
            {
                _dormantChannels.Add(id);
                _combineModules.Remove(id);
                ForgetLegsLocked(cell => cell.StartsWith(id + "|", StringComparison.Ordinal));
                _microphonePauseRepairs.Remove(channel.SinkName);
                _pw.UnloadModule(module);
                throw;
            }
        }
        finally { SyncDuckBusesLocked(); }
        _meters.Add($"ch:{id}", channel.SinkName);
        WireInputFeedsLocked([id], isolate: true);
    }

    /// <summary>Take one channel's feed, chain and meter down, then its combine. Its levels and mutes stay.</summary>
    private void UnloadChannelLocked(ChannelDefinition channel)
    {
        string id = channel.Id;
        if (_soundCheckChannel == id)
            StopSoundCheckLocked(restore: false, error: "Sound Check stopped because the connected device does not have this input.");
        _dormantChannels.Add(id);
        // A channel without nodes has no source, so this removes its feed,
        // chain and EQ stage and leaves the other strips alone.
        WireInputFeedsLocked([id], isolate: true);
        RemoveDryRouteLocked(id);
        if (_hardwareLinks.Remove(id, out PortLink? pair)) _pw.Unlink(pair);
        _linkedPairs.Remove(id);
        _microphonePauseRepairs.Remove(channel.SinkName);
        SyncDuckBusesLocked();   // unlinks it as a ducking key
        if (_combineModules.Remove(id, out uint module))
        {
            try { UnloadNodeLocked(module, channel.SinkName); }
            catch
            {
                _combineModules[id] = module;
                _dormantChannels.Remove(id);
                WireInputFeedsLocked([id], isolate: true);
                SyncDuckBusesLocked();
                throw;
            }
        }
        _meters.Remove($"ch:{id}");
        _legMissing.Remove(id);
        ForgetLegsLocked(cell => cell.StartsWith(id + "|", StringComparison.Ordinal));
    }

    /// <summary>
    /// Load one mix's sink at its master and mute. Every combine grows a leg
    /// into it, at whatever level the session manager remembers, so nothing
    /// reads the mix until those are on their faders.
    /// </summary>
    private void LoadMixLocked(MixDefinition mix)
    {
        string id = mix.Id;
        EnsurePulseHeadroomLocked(newStreams: _combineModules.Count, newNodes: 1);
        uint module = _pw.CreateNullSink(mix.SinkName, $"OpenXLR {mix.Name}", restoreState: RestoresMixSinkState(mix.Kind));
        _mixModules[id] = module;
        _dormantMixes.Remove(id);
        try
        {
            if (!WaitForLegsLocked([.. _combineModules.Values], [mix.SinkName]))
                throw new InvalidOperationException("not every channel grew a send into the mix within 3 s");
            ReapplyMixLocked(id);
        }
        catch
        {
            _dormantMixes.Add(id);
            _mixModules.Remove(id);
            ForgetLegsLocked(cell => cell.EndsWith("|" + id, StringComparison.Ordinal));
            _pw.UnloadModule(module);
            throw;
        }
        _meters.Add($"mix:{id}", mix.SinkName);
        SyncDuckBusesLocked();
        WireMixChainLocked(mix);
    }

    /// <summary>Take down what reads a mix, its chain and its duck bus, then its sink. Its levels and mutes stay.</summary>
    private void UnloadMixLocked(MixDefinition mix)
    {
        string id = mix.Id;
        _dormantMixes.Add(id);
        if (mix.Kind == MixKind.AuxPort) WireAuxRouteLocked();
        RemoveMixChainLocked(MixKey(mix));
        SyncDuckBusesLocked();   // the bus goes before the mix it feeds
        if (_mixModules.Remove(id, out uint module))
        {
            try { UnloadNodeLocked(module, mix.SinkName); }
            catch
            {
                _mixModules[id] = module;
                _dormantMixes.Remove(id);
                SyncDuckBusesLocked();
                WireMixChainLocked(mix);
                throw;
            }
        }
        _meters.Remove($"mix:{id}");
        ForgetLegsLocked(cell => cell.EndsWith("|" + id, StringComparison.Ordinal));
    }

    /// <summary>Unload a module, or forget it when its sink went already: the id may belong to another client by now.</summary>
    private void UnloadNodeLocked(uint module, string sink)
    {
        try { _pw.UnloadModule(module); }
        catch (InvalidOperationException) when (_pw.SinkExists(sink) == false) { _pw.ForgetModule(module); }
    }

    /// <summary>Drop the streams of sends whose nodes are gone; the sends keep their level and mute.</summary>
    private void ForgetLegsLocked(Func<string, bool> gone)
    {
        foreach (string cell in _cells.Where(gone))
        {
            ForgetLegWritesLocked(cell);
            _legIndex.Remove(cell);
            _duckLegIndex.Remove(cell);
            _pendingCells.Remove(cell);
        }
    }
}
