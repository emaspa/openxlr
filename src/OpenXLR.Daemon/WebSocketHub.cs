using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace OpenXLR.Daemon;

/// <summary>
/// Fans device state out to every connected WebSocket client and routes their
/// "set" commands into the <see cref="DeviceManager"/>. One client's change is
/// broadcast to all, so the UI, the OpenDeck plugin, and any CLI stay in sync.
/// </summary>
public sealed partial class WebSocketHub
{
    private const int MaxCommandBytes = 64 * 1024;
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly DeviceManager _devices;
    private readonly WaveInterfaces? _waveInterfaces;
    private readonly MixerService _mixer;
    private readonly ILogger<WebSocketHub> _log;
    private readonly ConcurrentDictionary<Guid, Client> _clients = new();
    // Receive loops must observe shutdown: an open socket otherwise keeps
    // Kestrel's graceful stop waiting for the whole host timeout (30 s), long
    // enough for systemd to SIGKILL the daemon before the other services
    // ever get to tear down.
    private readonly CancellationToken _stopping;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly StateBroadcastQueue _stateBroadcasts;

    public WebSocketHub(DeviceManager devices, MixerService mixer, ILogger<WebSocketHub> log,
        IHostApplicationLifetime lifetime, WaveInterfaces? waveInterfaces = null)
    {
        _devices = devices;
        _waveInterfaces = waveInterfaces;
        _mixer = mixer;
        _log = log;
        _stopping = lifetime.ApplicationStopping;
        _lifetime = lifetime;
        // Either half changing pushes the combined state, so clients always see
        // device and mixer consistently in one message.
        _stateBroadcasts = new(() =>
        {
            // Refresh on the single consumer, outside either device's lock.
            // Concurrent notifications cannot apply an older unit list last.
            if (_waveInterfaces is not null) _mixer.SetAttachedUnits(_waveInterfaces.AttachedUnits());
            if (!_clients.IsEmpty) Broadcast(Snapshot());
        }, _log);
        _devices.StateChanged += ignored => _stateBroadcasts.Signal();
        _devices.DeviceArrived += ignored =>
        {
            if (_devices.CurrentConnection is { } connection)
            {
                long revision = Interlocked.Read(ref _manualProfileRevision);
                _ = Task.Run(() => RecallOnArrivalAsync(connection, revision));
            }
        };
        _mixer.Changed += _stateBroadcasts.Signal;
        if (_waveInterfaces is not null)
        {
            _waveInterfaces.Changed += _stateBroadcasts.Signal;
        }
        _ = _stateBroadcasts.RunAsync(_stopping);
        _mixer.MetersUpdated += () =>
        {
            if (_clients.IsEmpty) return;                    // nobody watching
            IReadOnlyDictionary<string, double[]>? levels = _mixer.Meters();
            if (levels is { Count: > 0 }) Broadcast(new MetersMessage(levels));
            // A finished take's waveform goes out once; a client that missed
            // it asks with getSoundCheckTake.
            if (_mixer.NewSoundCheckTake() is { } take) Broadcast(SoundCheckTakeMessage.From(take));
        };
    }

    /// <summary>Device state plus mixer state, as one message.</summary>
    // Last recalled or saved profile per device id, for the state message.
    private readonly ConcurrentDictionary<string, string> _activeProfile = new();
    // Captured on arrival and advanced on a successful manual recall, under
    // the device lock so a newer connection cannot inherit an obsolete value.
    private long _manualProfileRevision;

    internal StateMessage Snapshot()
    {
        StateMessage state = _devices.Snapshot();
        string deviceId = ProfileNamespace(state);
        IReadOnlyList<string> profiles = [];
        string? recall = null;
        string? profileWarning = null;
        try
        {
            profiles = OpenXLR.Core.ProfileStore.List(deviceId);
            // Recall on connect belongs to a unit; nothing arrives in generic.
            recall = deviceId == GenericProfileId ? null : OpenXLR.Core.ProfileStore.RecallOnConnect(deviceId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A broken profile directory or recall marker must not take
            // the device and mixer controls away from connected clients.
            profileWarning = $"Profiles could not be read: {ex.Message}";
        }
        OpenXLR.Core.Mixing.EqProfilesState eqProfiles = OpenXLR.Core.Mixing.EqProfileStore.State();
        return state with
        {
            DaemonVersion = OpenXLR.Daemon.DaemonVersion.Current,
            Warning = string.Join(" ", new[] { _devices.Warning, _waveInterfaces?.Warning, _mixer.GraphWarning, _mixer.InputWarning, _mixer.ClockWarning, _mixer.PersistenceWarning, profileWarning }.Where(w => w is not null)) is { Length: > 0 } w ? w : null,
            ActiveProfile = _activeProfile.TryGetValue(deviceId, out string? ap) ? ap : null,
            Mixer = _mixer.Snapshot(),
            Ducking = _mixer.Ducking(),
            MixerWaiting = _mixer.WaitingForAudio,
            MixerRebuilding = _mixer.RebuildingGraph,
            Devices = _mixer.Devices(),
            Profiles = profiles,
            RecallOnConnect = recall,
            EqProfiles = eqProfiles.Profiles,
            EqProfileProblem = eqProfiles.Problem,
            Detected = [.. _devices.Detected().Select(d => new DetectedDevice(d.UsbId, d.Name, d.Active))],
            WaveInterfaces = _waveInterfaces?.Snapshot(),
            History = History.State(),
        };
    }

    // The last reason a state could not be built, so a failure that repeats
    // for every client and every read is a warning once.
    private string? _snapshotFailure;

    /// <summary>
    /// <see cref="Snapshot"/>, or null with the reason when it cannot be
    /// built, as while the audio server is away. The first failure of each
    /// kind is logged as a warning and its repeats at debug level.
    /// </summary>
    internal StateMessage? TrySnapshot(out string? failure)
    {
        try
        {
            StateMessage state = Snapshot();
            Volatile.Write(ref _snapshotFailure, null);
            failure = null;
            return state;
        }
        catch (Exception ex)
        {
            failure = ex.Message;
            if (Interlocked.Exchange(ref _snapshotFailure, ex.Message) != ex.Message)
                _log.LogWarning(ex, "The state could not be built (repeats logged at debug level)");
            else _log.LogDebug("The state could not be built again: {msg}", ex.Message);
            return null;
        }
    }

    /// <summary>
    /// The first state for a client while the whole one cannot be built: the
    /// device half the manager has published, which reads nothing, with the
    /// mixer left out and the failure in the warning. The full state follows
    /// with the next broadcast that can build it, or a getState.
    /// </summary>
    private StateMessage PartialSnapshot(string failure) => _devices.Snapshot() with
    {
        DaemonVersion = OpenXLR.Daemon.DaemonVersion.Current,
        Warning = string.Join(" ", new[] { _devices.Warning, $"The daemon could not read its full state: {failure}" }.Where(w => w is not null)),
        MixerWaiting = _mixer.SubmixerEnabled,
        MixerRebuilding = _mixer.RebuildingGraph,
        History = History.State(),
    };

    /// <summary>A correlation id longer than this is refused rather than echoed.</summary>
    internal const int MaxRequestId = 64;

    /// <summary>Serve one client for the life of its socket.</summary>
    public async Task HandleAsync(WebSocket socket)
    {
        var client = new Client(socket, _stopping);
        try
        {
            // The first thing a client reads is a whole state: register it
            // for broadcasts only once that is queued, so no meters frame
            // can slip in ahead of it. A state that cannot be built is no
            // reason to drop the client: it gets the device half meanwhile.
            StateMessage first = TrySnapshot(out string? failure) ?? PartialSnapshot(failure!);
            Task initialState = client.SendAsync(Serialize(first));
            _clients[client.Id] = client;
            // Include changes made while the first snapshot was being built,
            // and subscribe before waiting for its network write to finish.
            _stateBroadcasts.Signal();
            await initialState;
            await ReceiveLoop(client);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException
                                   or IOException or InvalidOperationException)
        {
            // A client that vanished without a close handshake (killed
            // process, dropped connection), a send that failed or timed out
            // in the pump, or a queue drop: all ordinary disconnects.
        }
        finally
        {
            _clients.TryRemove(client.Id, out _);
            _mixer.RemoveBrowserSession(client.Id);
            // A client that went away with a key down must not leave its clip playing.
            _mixer.ReleaseHeldClips(client.Id);
            client.Dispose();
        }
    }

    private async Task ReceiveLoop(Client client)
    {
        var buf = new byte[8 * 1024];
        while (client.Socket.State == WebSocketState.Open)
        {
            // Every close in here is bounded and every fragmented message is
            // on a deadline (SocketGuard), so a stalled peer frees its slot.
            (SocketGuard.Outcome outcome, byte[]? message) = await SocketGuard.ReceiveMessageAsync(
                client.Socket, buf, MaxCommandBytes, SocketGuard.MessageDeadline, _stopping);
            if (outcome != SocketGuard.Outcome.Message || message is null) return;

            if (!client.Budget.TryTake())
            {
                await SocketGuard.CloseAsync(client.Socket, WebSocketCloseStatus.PolicyViolation, "too many commands");
                return;
            }
            await Dispatch(client, Encoding.UTF8.GetString(message));
        }
    }

    private Task Dispatch(Client client, string text)
        => DispatchAsync(message => client.SendAsync(Serialize(message)), text, client.Id, client);

    internal async Task<ApiCommandResult> ExecuteForApiAsync(string text)
    {
        var messages = new List<object>();
        await DispatchAsync(message => { messages.Add(message); return Task.CompletedTask; }, text);
        return new("1", !messages.Any(message => message is ErrorMessage or CommandResultMessage { Error: not null }), messages);
    }

    internal static string? OperationError(object message) => message switch
    {
        PluginInstallMessage { Ok: false } result => result.Message,
        ClipImportMessage { Ok: false } result => result.Message,
        SoundboardExportMessage { Ok: false } result => result.Message,
        SoundboardImportMessage { Ok: false } result => result.Message,
        StarterSoundsMessage { Ok: false } result => result.Message,
        WindowsPluginFilesMessage { Ok: false } result => result.Message,
        _ => null,
    };

    /// <param name="connection">
    /// The WebSocket the command came on, null over HTTP. A slow command it
    /// sends, <c>importClip</c>, <c>exportSoundboard</c>,
    /// <c>importSoundboard</c> or <c>restoreStarterSounds</c>, runs beside
    /// the connection's later commands.
    /// </param>
    private async Task DispatchAsync(Func<object, Task> reply, string text, Guid? browserOwner = null, Client? connection = null)
    {
        Command? cmd;
        try { cmd = JsonSerializer.Deserialize<Command>(text, Json); }
        catch (JsonException ex) { await reply(new ErrorMessage($"bad json: {ex.Message}")); return; }
        if (cmd is null) { await reply(new ErrorMessage("command must be an object")); return; }

        if (cmd.RequestId is { Length: > MaxRequestId })
        {
            await reply(new ErrorMessage($"requestId: at most {MaxRequestId} characters"));
            return;
        }

        try { await ExecuteAsync(reply, cmd, browserOwner, connection); }
        catch (Exception ex) when (Answerable(ex, connection)) { await AnswerFailureAsync(reply, cmd, ex); }
    }

    /// <summary>
    /// Whether a command's failure is the daemon's to answer: anything but
    /// its connection going away or the daemon stopping. A send that fails
    /// aborts the socket before it reports the failure (see
    /// <see cref="Client"/>), so a socket still open means the daemon failed.
    /// </summary>
    private bool Answerable(Exception ex, Client? connection)
        => (connection is null || connection.Socket.State == WebSocketState.Open)
           && !(ex is OperationCanceledException && _stopping.IsCancellationRequested);

    /// <summary>
    /// Answer a command that failed inside the daemon the way a refused one
    /// is answered, so the client is not left waiting: with a request id the
    /// state and a failed commandResult, without one an error and the state,
    /// so an optimistic edit snaps back. The failure is logged here, once.
    /// </summary>
    private async Task AnswerFailureAsync(Func<object, Task> reply, Command cmd, Exception ex)
    {
        _log.LogWarning(ex, "{cmd} failed inside the daemon", cmd.Cmd);
        string error = $"{cmd.Cmd}: {ex.Message}";
        // The state is often what failed; then the answer goes without it.
        StateMessage? state = null;
        try { state = Snapshot(); }
        catch (Exception) { }
        if (cmd.RequestId is not null)
        {
            if (state is not null) await reply(state);
            await reply(new CommandResultMessage(cmd.RequestId, error));
        }
        else
        {
            await reply(new ErrorMessage(error));
            if (state is not null) await reply(state);
        }
    }

    /// <summary>Run one parsed command and answer it; <see cref="DispatchAsync"/> answers a failure inside it.</summary>
    private async Task ExecuteAsync(Func<object, Task> reply, Command cmd, Guid? browserOwner, Client? connection)
    {
        // Every command ends here with one outcome. A requestId gets the
        // state that reflects it and then a commandResult, success or not;
        // without one, a failure is an error message, followed by the state
        // for the optimistic mixer controls so a rejected change snaps back.
        string? error = null;
        bool stateOnError = false;
        async Task ReplyOperationAsync(object message)
        {
            error = OperationError(message);
            await reply(message);
        }
        switch (cmd.Cmd)
        {
            case "getState":
                await reply(Snapshot());
                break;
            case "getBrowserSession":
                if (browserOwner is not Guid owner) { error = "getBrowserSession: requires an authenticated WebSocket"; break; }
                try { await reply(new BrowserSessionMessage(_mixer.OpenBrowserSession(owner))); }
                catch (InvalidOperationException ex) { error = ex.Message; }
                break;
            case "syncBrowserTabs":
                error = browserOwner is Guid syncOwner ? _mixer.SyncBrowserTabs(syncOwner, cmd)
                    : "syncBrowserTabs: requires an authenticated WebSocket";
                stateOnError = true;
                break;
            case "activateBrowserTab":
                // Only the companion that registered the tab hears the request,
                // since its session is its connection. Capture still needs the
                // user's gesture in the browser; its tab list says what happened.
                error = _mixer.CheckBrowserActivation(cmd)
                    ?? (Guid.TryParseExact(cmd.Session, "N", out Guid provider) && _clients.TryGetValue(provider, out Client? companion)
                        && companion.TrySend(Serialize(new BrowserTabActivationMessage(cmd.TabId!.Value, OpenXLR.Core.Mixing.BrowserTabRouting.CanonicalSite(cmd.Site)!)))
                        ? null : "activateBrowserTab: the browser companion is not connected");
                break;
            case "getDiagnostics":
                await reply(new DiagnosticsMessage(_devices.DumpBlocks()));
                break;
            case "getRuntimeDiagnostics":
                await reply(new RuntimeDiagnosticsMessage(OpenXLR.Core.RuntimeSnapshot.Capture()));
                break;
            case "markGlitch":
                error = CommandValidation.CheckMarkGlitch(cmd);
                if (error is not null) break;
                GlitchMarker marker = _devices.Timeline.Mark(cmd.Label);
                // One journal line, so the moment can be found beside the
                // audio server's own messages in the archive.
                _log.LogInformation("the user marked a glitch{from}", marker.Label is null ? "" : $" ({marker.Label})");
                break;
            case "getTimeline":
                await reply(_devices.Timeline.Snapshot());
                break;
            case "getSoundCheckTake":
                await reply(SoundCheckTakeMessage.From(_mixer.CurrentSoundCheckTake()));
                break;
            case "getSoundboard":
                if (_mixer.Soundboard() is { } soundboard) await reply(new SoundboardMessage(soundboard));
                else error = _mixer.NotBuiltError;
                break;
            case "importClip" when connection is not null:
                // Copying and checking the file takes as long as the file and
                // its helper do, so it runs beside the connection's later
                // commands: a key coming up for a held clip, or another
                // press, is not kept waiting behind it. Its reply, and its
                // state and commandResult, follow when it ends. A second
                // import on the connection waits for the first.
                await connection.RunImportAsync(async () =>
                {
                    try
                    {
                        await ReplyOperationAsync(await Task.Run(() => _mixer.ImportClip(cmd)));
                        await FinishAsync();
                    }
                    catch (Exception ex) when (Answerable(ex, connection)) { await AnswerFailureAsync(reply, cmd, ex); }
                }, ex => _log.LogWarning(ex, "soundboard: an import failed"));
                return;
            case "importClip":
                // Copying and checking the file runs a helper; keep it off the socket loop's thread.
                await ReplyOperationAsync(await Task.Run(() => _mixer.ImportClip(cmd)));
                break;
            case "exportSoundboard" or "importSoundboard" or "restoreStarterSounds" when connection is not null:
                // A library archive is written or read clip by clip, each
                // clip checked by the helper on import, and the starter
                // sounds are checked the same way: the connection's later
                // commands go on beside it, as for importClip.
                await connection.RunImportAsync(async () =>
                {
                    try
                    {
                        await ReplyOperationAsync(await Task.Run<object>(() => cmd.Cmd switch
                        {
                            "exportSoundboard" => _mixer.ExportSoundboard(cmd),
                            "importSoundboard" => _mixer.ImportSoundboard(cmd),
                            _ => _mixer.RestoreStarterSounds(cmd),
                        }));
                        await FinishAsync();
                    }
                    catch (Exception ex) when (Answerable(ex, connection)) { await AnswerFailureAsync(reply, cmd, ex); }
                }, ex => _log.LogWarning(ex, "soundboard: a library {command} failed", cmd.Cmd));
                return;
            case "exportSoundboard":
                await ReplyOperationAsync(await Task.Run(() => _mixer.ExportSoundboard(cmd)));
                break;
            case "importSoundboard":
                await ReplyOperationAsync(await Task.Run(() => _mixer.ImportSoundboard(cmd)));
                break;
            case "restoreStarterSounds":
                await ReplyOperationAsync(await Task.Run(() => _mixer.RestoreStarterSounds(cmd)));
                break;
            case "listPlugins":
                // The first call may block on lilv's scan; keep it off the socket loop's thread.
                // The chains' own plugins go with it, so the list a client
                // gets can name every insert the daemon loaded.
                IReadOnlyList<OpenXLR.Core.Mixing.PluginInfo> plugins =
                    await Task.Run(() => OpenXLR.Core.Mixing.ClientCatalog.ForClient(
                        OpenXLR.Core.Mixing.PluginCatalog.Plugins, _mixer.InsertPlugins()));
                await reply(new PluginsMessage(plugins.Select(p => p with
                {
                    NativeUiBlocked = _mixer.EditorPolicy.IsBlocked(p.Kind, p.Plugin),
                }).ToArray()));
                break;
            case "getNativeEditorRules":
                await reply(new NativeEditorRulesMessage(_mixer.EditorPolicy.Rules, _mixer.EditorPolicy.Error));
                break;
            case "setNativeEditorRule":
                error = CommandValidation.CheckEditorRule(cmd);
                if (error is not null) break;
                error = _mixer.EditorPolicy.Set(cmd.Kind!, cmd.Plugin!, cmd.Name, cmd.Blocked);
                if (error is null)
                {
                    Broadcast(new NativeEditorRulesChangedMessage());
                    Broadcast(Snapshot());
                }
                await reply(new NativeEditorRulesMessage(_mixer.EditorPolicy.Rules, error ?? _mixer.EditorPolicy.Error));
                break;
            case "getPluginDiagnostics":
                await reply(new PluginDiagnosticsMessage(await Task.Run(() => new OpenXLR.Core.Mixing.PluginInstaller().Diagnostics(DiagnosticInserts()))));
                break;
            case "getPluginSetup":
                await reply(new PluginSetupMessage(await Task.Run(() => new OpenXLR.Core.Mixing.PluginInstaller().Setup(DiagnosticInserts()))));
                break;
            case "setPluginWineTrace":
                error = CommandValidation.CheckPluginWineTrace(cmd);
                if (error is not null) break;
                await reply(await Task.Run(() =>
                {
                    lock (_installGate)
                    {
                        // Keep this in the daemon's environment, never its settings:
                        // slow, large traces must not survive a restart by accident.
                        // A startup environment value still works, and WINEDEBUG
                        // remains the user's override. Rescan retries failed bundles;
                        // changing this switch neither scans nor clears good cache entries.
                        Environment.SetEnvironmentVariable("OPENXLR_PLUGIN_WINE_TRACE", cmd.Value.GetBoolean() ? "1" : null);
                        return new PluginSetupMessage(new OpenXLR.Core.Mixing.PluginInstaller().Setup(DiagnosticInserts()));
                    }
                }));
                break;
            case "setWindowsHostDefault":
            {
                error = CommandValidation.CheckWindowsHostDefault(cmd);
                if (error is not null) break;
                string host = cmd.Value.GetString()!;
                (string? Error, PluginSetupMessage? Setup) changed = await Task.Run<(string?, PluginSetupMessage?)>(() =>
                {
                    lock (_installGate)
                    {
                        // Saved first, the way the plugin folders are, so a
                        // restart keeps what the running daemon now does.
                        if (OpenXLR.Core.DaemonSettings.SaveWindowsHostDefault(host) is { } refused) return (refused, null);
                        _mixer.SetWindowsHostDefault(host);
                        return (null, new PluginSetupMessage(new OpenXLR.Core.Mixing.PluginInstaller().Setup(DiagnosticInserts())));
                    }
                });
                error = changed.Error;
                if (changed.Setup is not { } setup) break;
                await reply(setup);
                Broadcast(setup);
                break;
            }
            case "installPlugin":
                if (string.IsNullOrWhiteSpace(cmd.Path)) { error = "installPlugin: missing 'path'"; break; }
                await ReplyOperationAsync(await Task.Run(() => InstallPlugin(installer => installer.Install(cmd.Path))));
                break;
            case "addWindowsPluginFolder":
            case "removeWindowsPluginFolder":
                error = CommandValidation.CheckPluginPath(cmd);
                if (error is not null) break;
                await ReplyOperationAsync(await Task.Run(() => InstallPlugin(installer =>
                    cmd.Cmd == "addWindowsPluginFolder"
                        ? installer.AddWindowsFolder(cmd.Path!)
                        : installer.RemoveWindowsFolder(cmd.Path!, InsertPluginPaths()),
                    removes: cmd.Cmd == "removeWindowsPluginFolder")));
                break;
            case "getWindowsPluginFiles":
                error = CommandValidation.CheckPluginPath(cmd);
                if (error is not null) break;
                await ReplyOperationAsync(await Task.Run(() =>
                {
                    lock (_installGate)
                        return new WindowsPluginFilesMessage(new OpenXLR.Core.Mixing.PluginInstaller()
                            .ListWindowsPlugins(cmd.Path!, InsertPluginPaths()));
                }));
                break;
            case "removeWindowsPluginInserts":
                error = CommandValidation.CheckPluginPath(cmd);
                if (error is not null) break;
                await ReplyOperationAsync(await Task.Run(() => RemoveWindowsPluginInserts(cmd.Path!)));
                break;
            case "setWindowsPluginEnabled":
            case "deleteWindowsPlugin":
                error = CommandValidation.CheckPluginPath(cmd);
                if (error is not null) break;
                if (cmd.Cmd == "setWindowsPluginEnabled" && cmd.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    error = "setWindowsPluginEnabled: value must be a boolean";
                    break;
                }
                await ReplyOperationAsync(await Task.Run(() => InstallPlugin(installer =>
                    cmd.Cmd == "setWindowsPluginEnabled"
                        ? installer.SetWindowsPluginEnabled(cmd.Path!, cmd.Value.GetBoolean(), InsertPluginPaths())
                        : installer.DeleteWindowsPlugin(cmd.Path!, InsertPluginPaths()),
                    removes: true)));
                break;
            case "syncWindowsPlugins":
                await ReplyOperationAsync(await Task.Run(() => InstallPlugin(installer =>
                {
                    // yabridge's own sync runs without the insert gate. The
                    // cleanup after it takes the gate, and reads the plugins
                    // the inserts use only then: they may have changed while
                    // yabridge ran.
                    var inUse = new List<string>();
                    return installer.SyncWindows(inUse, cleanup => RemovingPlugins(installer, () =>
                    {
                        inUse.AddRange(InsertPluginPaths());
                        cleanup();
                        return true;
                    }));
                })));
                break;
            case "addPluginSearchPath":
            case "removePluginSearchPath":
                error = CommandValidation.CheckPluginSearchPath(cmd);
                if (error is not null) break;
                await ReplyOperationAsync(await Task.Run(() => InstallPlugin(_ =>
                    OpenXLR.Core.Mixing.PluginSearchPaths.Change(cmd.Kind!, cmd.Path!, cmd.Cmd == "addPluginSearchPath"))));
                break;
            case "rescanPlugins":
                await ReplyOperationAsync(await Task.Run(() => InstallPlugin(_ => new OpenXLR.Core.Mixing.InstallOutcome(true, "", []))));
                break;
            case "setInputBinding":
            case "setCaptureSource":
            case "setInserts":
                // Profile recall and input binding changes share this gate.
                // A folder cannot be removed between checking its users and
                // creating an insert from it on another client. A plugin scan
                // does not hold it. The connection only tells the undo
                // history who sent it.
                lock (_insertGate) error = ApplyMixer(cmd, browserOwner);
                stateOnError = true;
                break;
            case "setMixing" when cmd.Check.ValueKind == JsonValueKind.True:
                // A dry run changes nothing and needs no built graph.
                error = CommandValidation.CheckMixing(cmd);
                if (error is null) await reply(new MixingPlanMessage(_mixer.DryRunMixing(cmd.Value.GetString()!)));
                break;
            case "set":
                // Broadcasts on success; a control on DeviceHistory's list records an undo step.
                error = cmd.Control is null ? "set: missing 'control'"
                    : ApplyDevice(cmd.Control, browserOwner, () => _devices.ApplyRecorded(cmd.Control, cmd.Value));
                break;
            case "createCaptureChannel":
            case "createChannel":
            case "renameChannel":
            case "deleteChannel":
            case "createMix":
            case "renameMix":
            case "deleteMix":
            case "setLayoutOrder":
            case "setExclusiveGroup":
            case "deleteExclusiveGroup":
            case "cycleExclusiveGroup":
            case "setLayoutAppearance":
            case "setLevel":
            case "setChannelMuted":
            case "setChannelVolume":
            case "setLinkedSends":
            case "setCaptureGain":
            case "setCaptureMuted":
            case "setCaptureOwnClock":
            case "toggleCaptureMuted":
            case "setMixVolume":
            case "setMixMuted":
            case "adjustOutputVolume":
            case "setOutputDeviceVolume":
            case "toggleOutputMute":
            case "setMainOutput":
            case "routeFocusedApp":
            case "assignStream":
            case "assignApp":
            case "assignBrowserTab":
            case "setAppVolume":
            case "setBrowserTabVolume":
            case "setRouteAppsByDefault":
            case "setBlockSize":
            case "setPreserveBrowserOutputs":
            case "forgetApp":
            case "setMonitorOutput":
            case "setMonitorOutputs":
            case "setMonitorMuted":
            case "setMonitorMuteMicrophones":
            case "toggleMonitorMuted":
            case "setMonitorFeed":
            case "setMonitorIdleRelease":
            case "setOutputVolume":
            case "setOutputVolumeLock":
            case "setEnforcedDefaults":
            case "setAuxPortEnabled":
            case "setMixing":
            case "setLowCutHz":
            case "setSoftClipGuard":
            case "setMixLatencyCompensation":
            case "soundCheck":
            case "setSoundCheckRaw":
            case "setSoundCheckHearMyself":
            case "watchInputMeter":
            case "setInsertBypass":
            case "setInsertOwnBlock":
            case "setInsertWindowsHost":
            case "setInsertParam":
            case "renameInsert":
            case "showInsertUi":
            case "setEq":
            case "setEqEnabled":
            case "setEqBand":
            case "setEqProcessing":
            case "loadEqProfile":
            case "setNoiseRemoval":
            case "setVoiceChanger":
            case "setCompressor":
            case "setExpander":
            case "setMonitorDry":
            case "setMixMaximizer":
            case "setDynamicsProcessing":
            case "watchDynamics":
            case "setDucking":
            case "setDuckingProcessing":
            case "setSoundboard":
            case "updateClip":
            case "renameClipPage":
            case "deleteClip":
            case "setClipOrder":
            case "playClip":
            case "releaseClip":
            case "stopClip":
            case "stopClips":
            case "auditionClip":
            case "stopAudition":
                // On a WebSocket, browserOwner is that connection's id: a clip
                // pressed in hold mode belongs to it until released.
                error = ApplyMixer(cmd, browserOwner);       // broadcasts on success; records an undo step
                stateOnError = true;
                break;
            case "setActiveDevice":
                error = cmd.Device is null ? "setActiveDevice: missing 'device'" : _devices.SetActiveDevice(cmd.Device);
                if (error is null) ClearHistory();
                break;
            case "setWaveInterfaceEnabled":
            {
                error = CommandValidation.CheckWave(cmd) ?? (_waveInterfaces is null ? "additional interfaces are not available" : null);
                if (error is not null) break;
                bool enable = cmd.Value.GetBoolean();
                IReadOnlyList<string> sources = enable ? [] : _waveInterfaces!.OwnSourceFragments(cmd.Device!);
                error = _waveInterfaces!.SetEnabled(cmd.Device!, enable);
                // Unless kept, the unit's capture channels go through the
                // deleteChannel path, including their saved and running chains.
                if (error is null && !enable && cmd.Device != _devices.PublishedInfo?.InstanceId && _mixer.Snapshot() is { } mixer)
                    foreach (string channel in WaveInterfaces.CaptureChannelsFrom(mixer.Channels, sources, cmd.Device,
                        cmd.KeepChannels.ValueKind == JsonValueKind.True))
                        if ((error = ApplyMixer(new Command { Cmd = "deleteChannel", Channel = channel }, null)) is not null) break;
                stateOnError = true;
                if (error is null) Broadcast(Snapshot());
                break;
            }
            case "setWaveControl":
                error = CommandValidation.CheckWave(cmd)
                    ?? (_waveInterfaces is null ? "additional interfaces are not available"
                        : ApplyDevice(cmd.Control!, browserOwner, () => _waveInterfaces.ApplyRecorded(cmd.Device!, cmd.Control!, cmd.Value)));
                break;
            case "listEqProfiles":
            {
                // Read the file again, for a hand edit, and send the list
                // to everyone when it changed, else to the one who asked.
                OpenXLR.Core.Mixing.EqProfilesState? before = OpenXLR.Core.Mixing.EqProfileStore.Listed;
                OpenXLR.Core.Mixing.EqProfilesState after = OpenXLR.Core.Mixing.EqProfileStore.State(reread: true);
                if (before is not null && SameEqProfiles(before, after)) { if (cmd.RequestId is null) await reply(Snapshot()); }
                else Broadcast(Snapshot());
                break;
            }
            case "saveEqProfile":
            case "renameEqProfile":
            case "deleteEqProfile":
                error = CommandValidation.CheckEqProfile(cmd) ?? ChangeEqProfiles(cmd);
                // Every client lists the same profiles; a refusal can come from a file changed by hand.
                Broadcast(Snapshot());
                break;
            case "saveProfile":
            case "loadProfile":
            case "deleteProfile":
                lock (_insertGate) error = HandleProfile(cmd);
                if (error is null && HistoryPolicy.ClassOf(cmd.Cmd) == HistoryClass.Barrier) ClearHistory();
                if (error is null) Broadcast(Snapshot());   // list (and loaded state) changed
                break;
            case "undo":
            case "redo":
                error = CommandValidation.CheckHistory(cmd);
                if (error is null) lock (_insertGate) error = ApplyHistory(cmd);
                stateOnError = true;
                break;
            case "setRecallOnConnect":
                lock (_insertGate) error = HandleRecallOnConnect(cmd);
                if (error is null) Broadcast(Snapshot());
                break;
            case "setLed":
                error = CommandValidation.CheckLed(cmd) ?? _devices.ApplyLed(CommandValidation.LedChange(cmd));   // broadcasts on success
                break;
            case "resetDevice":
                error = _devices.ResetToDefaults();   // the state change broadcasts itself
                if (error is null) ClearHistory();
                if (error is null) _log.LogInformation("reset {dev} to its firmware defaults", ActiveDeviceId());
                break;
            case "recoverCapture":
                // A USB reset can take a few seconds; not on the socket's thread.
                error = await Task.Run(_mixer.RecoverCapture);
                break;
            case "setAudioClock":
                // Writes or deletes the WirePlumber rule; restarts nothing.
                error = CommandValidation.CheckAudioClock(cmd)
                    ?? _mixer.SetAudioClock(cmd.Value.ValueKind == JsonValueKind.String ? cmd.Value.GetString() : null);
                stateOnError = true;
                break;
            case "restartAudioServices":
                // Off the socket's thread: systemctl waits for WirePlumber to stop and start.
                error = await Task.Run(_mixer.RestartAudioServicesAsync);
                break;
            case "restartDaemon":
                // A daemon the UI did not start (the Flatpak's user service)
                // is restarted by its service manager after this clean exit.
                _log.LogInformation("restart requested by a client");
                RestartRequest.Ask(RestartRequest.TemporaryFailure);
                _lifetime.StopApplication();
                break;
            default:
                error = $"unknown cmd '{cmd.Cmd}'";
                break;
        }
        await FinishAsync();

        async Task FinishAsync()
        {
            if (cmd.RequestId is not null)
            {
                await reply(Snapshot());
                await reply(new CommandResultMessage(cmd.RequestId, error));
            }
            else if (error is not null)
            {
                await reply(new ErrorMessage(error));
                if (stateOnError) await reply(Snapshot());
            }
        }
    }

    /// <summary>Save, rename or delete a saved EQ profile, after <see cref="CommandValidation.CheckEqProfile"/>. Null on success.</summary>
    private static string? ChangeEqProfiles(Command cmd)
    {
        try
        {
            switch (cmd.Cmd)
            {
                case "saveEqProfile":
                    var eq = CommandValidation.ReadEqProfile(cmd, out _)!;
                    OpenXLR.Core.Mixing.EqProfileStore.Save(cmd.Name!, eq.Bands, cmd.Replace == true, eq.GainDb);
                    break;
                case "renameEqProfile":
                    OpenXLR.Core.Mixing.EqProfileStore.Rename(cmd.Name!, cmd.NewName!);
                    break;
                default:
                    OpenXLR.Core.Mixing.EqProfileStore.Delete(cmd.Name!);
                    break;
            }
            return null;
        }
        catch (Exception ex) when (OpenXLR.Core.Mixing.EqProfileStore.IsFailure(ex))
        {
            return $"{cmd.Cmd}: {ex.Message}";
        }
    }

    private static bool SameEqProfiles(OpenXLR.Core.Mixing.EqProfilesState a, OpenXLR.Core.Mixing.EqProfilesState b)
        => a.Problem == b.Problem && a.Profiles.Count == b.Profiles.Count
           && a.Profiles.Zip(b.Profiles).All(p => p.First.Id == p.Second.Id && p.First.Name == p.Second.Name
               && p.First.GainDb == p.Second.GainDb && p.First.Bands.SequenceEqual(p.Second.Bands));

    /// <summary>
    /// Recall a saved profile onto the device and the mixer. Both halves are
    /// tried and the first failure reported, so a failed hardware control does
    /// not block the mixer scene. A changed connection aborts the recall. The
    /// mixer half is skipped when this run has no submixer. Null on success.
    /// </summary>
    private string? ApplyNamedProfile(string devId, string name)
    {
        if (devId == GenericProfileId)
        {
            lock (_insertGate)
            {
                if (ActiveDeviceId() != GenericProfileId) return "an interface connected before profile recall";
                OpenXLR.Core.Profile? generic = OpenXLR.Core.ProfileStore.Load(devId, name);
                string? error = generic is null ? $"no profile named '{name}'"
                    : generic.Mixer is null ? "the profile has no mixer scene" : _mixer.ApplyScene(generic.Mixer);
                if (error is null) _activeProfile[devId] = name;
                return error;
            }
        }
        if (_devices.CurrentConnection is not { } connection || connection.DeviceId != devId)
            return "the active device changed before profile recall";
        lock (_insertGate)
        {
            OpenXLR.Core.Profile? profile = OpenXLR.Core.ProfileStore.Load(devId, name);
            string? error = profile is null ? $"no profile named '{name}'" : ApplyLoadedProfile(connection, name, profile);
            if (error is null)
                _devices.WithConnection(connection, () => Interlocked.Increment(ref _manualProfileRevision));
            return error;
        }
    }

    private string? ApplyLoadedProfile(DeviceManager.Connection connection, string name, OpenXLR.Core.Profile p)
    {
        string? devErr = "the active device changed before profile recall";
        // Never wait for the insert gate while holding the device gate.
        // Only hardware restoration holds both; native plugin startup and
        // graph rewiring must not prevent the device poller making progress.
        if (!_devices.WithConnection(connection, () =>
            {
                if (_stopping.IsCancellationRequested) { devErr = "daemon is stopping"; return; }
                devErr = p.Device is null ? null : _devices.ApplyProfile(p.Device, restoring: true);
                if (devErr is null) _devices.MarkRestored();
            }) || _stopping.IsCancellationRequested || _devices.CurrentConnection != connection)
            return devErr ?? "the active device changed during profile recall";
        devErr ??= p.AdditionalDevices is { } additional ? _waveInterfaces?.ApplyProfile(additional) : null;
        string? mixErr = p.Mixer is null || !_mixer.SubmixerEnabled ? null : _mixer.ApplyScene(p.Mixer);
        if (devErr is null && mixErr is null) _activeProfile[connection.DeviceId] = name;
        return devErr ?? (mixErr is not null && p.Device is not null
            ? $"device settings were applied, but mixer settings failed: {mixErr}" : mixErr);
    }

    /// <summary>Choose (or with an empty name clear) the profile recalled on connect.</summary>
    private string? HandleRecallOnConnect(Command cmd)
    {
        string devId = ActiveDeviceId();
        if (devId == GenericProfileId)
            return "setRecallOnConnect: recall on connect needs a connected interface. With none connected, the mixer starts with its saved settings.";
        try
        {
            if (string.IsNullOrWhiteSpace(cmd.Name))
            {
                OpenXLR.Core.ProfileStore.SetRecallOnConnect(devId, null);
                return null;
            }
            string? name = OpenXLR.Core.ProfileStore.SanitizeName(cmd.Name);
            if (name is null) return "setRecallOnConnect: invalid 'name'";
            if (OpenXLR.Core.ProfileStore.Load(devId, name) is null) return $"no profile named '{name}'";
            OpenXLR.Core.ProfileStore.SetRecallOnConnect(devId, name);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// A device connected fresh (see <see cref="DeviceManager.DeviceArrived"/>):
    /// recall its chosen profile, once the submix graph is up so the mixer
    /// half lands too (at daemon start the graph follows the device by a few
    /// seconds).
    /// </summary>
    internal async Task RecallOnArrivalAsync(DeviceManager.Connection connection, long? revision = null)
    {
        string devId = connection.DeviceId;
        long expectedRevision = revision ?? Interlocked.Read(ref _manualProfileRevision);
        try
        {
            if (_stopping.IsCancellationRequested) return;
            string? name = RecallName(devId);
            // Without a profile the hardware can be restored immediately.
            if (name is not null) await _mixer.Initialized.WaitAsync(_stopping);
            OpenXLR.Core.Profile? profile = null;
            if (name is not null)
            {
                try
                {
                    profile = OpenXLR.Core.ProfileStore.Load(devId, name);
                    if (profile is null) _log.LogWarning("recall on connect: no profile named '{name}'", name);
                }
                catch (Exception ex) { _log.LogWarning("recall of profile '{name}': {msg}", name, ex.Message); }
            }
            if (profile is null)
            {
                // Restore last settings before releasing the persistence guard.
                _devices.WithConnection(connection, () =>
                {
                    if (_stopping.IsCancellationRequested ||
                        Interlocked.Read(ref _manualProfileRevision) != expectedRevision) return;
                    string? status = _devices.RestoreLastState();
                    if (status is not null) _log.LogInformation("{status}", status);
                });
            }
            else
            {
                lock (_insertGate)
                {
                    // Re-check after both waits, including a replug of the same model.
                    if (_stopping.IsCancellationRequested || _devices.CurrentConnection != connection ||
                        Interlocked.Read(ref _manualProfileRevision) != expectedRevision) return;
                    string? err = ApplyLoadedProfile(connection, name!, profile);
                    if (err is null) ClearHistory();
                    if (err is null) _log.LogInformation("recalled profile '{name}' on connect of {dev}", name, devId);
                    else _log.LogWarning("recall of profile '{name}' on connect of {dev}: {err}", name, devId, err);
                }
            }
            _stateBroadcasts.Signal();
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
        catch (Exception ex) { _log.LogWarning("recall on connect of {dev}: {msg}", devId, ex.Message); }
    }

    private string? RecallName(string devId)
    {
        try { return OpenXLR.Core.ProfileStore.RecallOnConnect(devId); }
        catch (Exception ex) { _log.LogWarning("recall on connect: {msg}", ex.Message); return null; }
    }

    internal const string GenericProfileId = "generic";

    /// <summary>
    /// The profile namespace: the connected unit's USB model, else
    /// <c>generic</c>, whatever the strips are bound to.
    /// </summary>
    private string ActiveDeviceId() => ProfileNamespace(_devices.Snapshot());

    private static string ProfileNamespace(StateMessage device) => device.Device?.UsbId ?? GenericProfileId;

    /// <summary>
    /// Run one install step, then read the catalogues again and say what
    /// they gained. Installs are serialised: two at once would copy over
    /// each other and race yabridge. A step that <paramref name="removes"/>
    /// plugin files checks the inserts' plugins first, so it runs under the
    /// insert gate too; the scan after it does not.
    /// </summary>
    private PluginInstallMessage InstallPlugin(Func<OpenXLR.Core.Mixing.PluginInstaller, OpenXLR.Core.Mixing.InstallOutcome> step, bool removes = false)
    {
        lock (_installGate)
        {
            // Only the plugins' identities are kept across the rescan: the
            // catalogue itself is large, and holding the old one here would
            // keep it alive after the refresh has replaced it.
            HashSet<(string Kind, string Plugin)> before = [.. Catalogue().Select(p => (p.Kind, p.Plugin))];
            OpenXLR.Core.Mixing.InstallOutcome outcome;
            try
            {
                var installer = new OpenXLR.Core.Mixing.PluginInstaller();
                outcome = removes ? RemovingPlugins(installer, () => step(installer)) : step(installer);
            }
            catch (Exception ex) { outcome = new(false, ex.Message, []); }
            if (outcome.RefreshCatalogue) RefreshCatalogue();
            // What this install brought: plugins not listed before, and when
            // the install landed somewhere, only those found there, so
            // plugins that arrived by other means are not credited to it.
            IReadOnlyList<OpenXLR.Core.Mixing.PluginInfo> catalogue = Catalogue();
            int added = OpenXLR.Core.Mixing.PluginCatalog.CountUnder(catalogue, outcome.Destinations ?? [], before);
            int total = catalogue.Count;
            if (outcome.Ok) _log.LogInformation("plugins: {message} {added} new in the catalogue", outcome.Message, added);
            else _log.LogInformation("plugins: {message}", outcome.Message);
            // A bundle the scan could not read costs the catalogue a plugin,
            // and used to cost it silently: the answer said how many plugins
            // there are, which reads as "nothing to find" to someone who has
            // just installed one. Say it in the reply and in the log.
            IReadOnlyList<OpenXLR.Core.Mixing.PluginScanFailure> failures = PluginScanLog.Write(_log);
            string note = OpenXLR.Core.Mixing.PluginScanDiagnostics.Sentence(failures);
            string message = note.Length == 0 ? outcome.Message
                : outcome.Message.Length == 0 ? note : outcome.Message + " " + note;
            return new PluginInstallMessage(outcome.Ok, message, outcome.Installed, added, total);
        }
    }

    /// <summary>
    /// Run a removal of plugin files under the insert gate, and take the
    /// bridge wrappers it removed out of the catalogue before letting go.
    /// The scan that follows runs without the gate, and until it is done an
    /// insert is checked against the catalogue from before the removal.
    /// </summary>
    private T RemovingPlugins<T>(OpenXLR.Core.Mixing.PluginInstaller installer, Func<T> removal)
    {
        lock (_insertGate)
        {
            try { return removal(); }
            finally { OpenXLR.Core.Mixing.PluginCatalog.WithdrawMissing(installer.WrapperDirectories); }
        }
    }

    private PluginInstallMessage RemoveWindowsPluginInserts(string path)
    {
        // The wrappers are read under the install gate, the inserts changed under the insert gate.
        lock (_installGate)
        lock (_insertGate)
        {
            try
            {
                var installer = new OpenXLR.Core.Mixing.PluginInstaller();
                if (!installer.TryWindowsPluginWrappers(path, out var wrappers, out string? error))
                    return new(false, error!, [], 0, OpenXLR.Core.Mixing.PluginCatalog.Plugins.Count);
                var identities = OpenXLR.Core.Mixing.PluginCatalog.IdentitiesUnder(wrappers);
                var result = _mixer.RemovePluginInserts(identities);
                string message = result.Removed == 0 ? "No inserts were removed."
                    : $"Removed {result.Removed} inserts from {result.Chains} current chains. Plugin files and saved profiles were kept.";
                if (result.Error is not null) message += " " + result.Error;
                return new(result.Error is null, message, [], 0, OpenXLR.Core.Mixing.PluginCatalog.Plugins.Count);
            }
            catch (Exception ex)
            {
                return new(false, ex.Message, [], 0, OpenXLR.Core.Mixing.PluginCatalog.Plugins.Count);
            }
        }
    }

    private IReadOnlyCollection<string> InsertPluginPaths()
        => _mixer.InsertPlugins()
            .Select(id => OpenXLR.Core.Mixing.PluginCatalog.Find(id.Kind, id.Plugin)?.Path)
            .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>The mixer's inserts with the names of their chains, for the plugin diagnostics.</summary>
    private IReadOnlyList<OpenXLR.Core.Mixing.ChainInsert> DiagnosticInserts()
    {
        if (_mixer.Snapshot() is not { } state) return [];
        string Name(string key) => (key.StartsWith("mix:", StringComparison.Ordinal)
            ? state.Mixes.FirstOrDefault(m => m.Id == key[4..])?.Name
            : state.Channels.FirstOrDefault(c => c.Id == key)?.Name) ?? key;
        return [.. state.Inserts.SelectMany(chain => chain.Value.Select(status =>
            new OpenXLR.Core.Mixing.ChainInsert(chain.Key, Name(chain.Key), status.Insert)))];
    }

    /// <summary>
    /// Held for the whole of an install step and the catalogue scan after it,
    /// which can take minutes: two at once would copy over each other and race
    /// yabridge. Taken before <see cref="_insertGate"/> when both are held,
    /// never after it.
    /// </summary>
    private readonly object _installGate = new();

    /// <summary>
    /// Held briefly by whatever makes inserts (a chain, an input binding, a
    /// scene from a profile or the history) and by whatever removes plugin
    /// files, from its check of the plugins the inserts use until the removed
    /// plugins have left the catalogue. A file in use is never removed, and an
    /// insert is never made from one that was. No scan runs under it.
    /// </summary>
    private readonly object _insertGate = new();

    /// <summary>The catalogue an install is counted against; a test hands in its own.</summary>
    internal Func<IReadOnlyList<OpenXLR.Core.Mixing.PluginInfo>> Catalogue { get; set; } = () => OpenXLR.Core.Mixing.PluginCatalog.Plugins;

    /// <summary>Read the plugin directories again and swap the new catalogue in; a test hands in a scan it holds.</summary>
    internal Action RefreshCatalogue { get; set; } = () => OpenXLR.Core.Mixing.PluginCatalog.Refresh();

    /// <summary>Save, load, or delete a named profile (per device). Null on success.</summary>
    private string? HandleProfile(Command cmd)
    {
        string? name = OpenXLR.Core.ProfileStore.SanitizeName(cmd.Name);
        if (name is null) return $"{cmd.Cmd}: missing or invalid 'name'";
        string devId = ActiveDeviceId();
        try
        {
            switch (cmd.Cmd)
            {
                case "saveProfile":
                    (OpenXLR.Core.MixerScene? scene, string? refused) = _mixer.ExportScene();
                    // A mixer being built holds no scene worth keeping, and a
                    // profile saved without it would drop the user's mix.
                    if (refused is not null) return refused;
                    // With no interface connected a profile is the mixer scene
                    // alone, so it needs a running mixer.
                    bool generic = devId == GenericProfileId;
                    if (generic && scene is null)
                        return "saveProfile: with no interface connected a profile holds only the mixer, which is not running";
                    OpenXLR.Core.ProfileStore.Save(devId, name, new OpenXLR.Core.Profile
                    {
                        Device = generic ? null : _devices.SavedState(),
                        AdditionalDevices = !generic && _waveInterfaces?.CaptureProfile() is { Count: > 0 } additional ? additional : null,
                        Mixer = scene,
                    });
                    _activeProfile[devId] = name;
                    return null;
                case "loadProfile":
                    return ApplyNamedProfile(devId, name);
                case "deleteProfile":
                    if (!OpenXLR.Core.ProfileStore.Delete(devId, name)) return $"no profile named '{name}'";
                    _activeProfile.TryRemove(new KeyValuePair<string, string>(devId, name));
                    return null;
                default:
                    return $"unknown profile command '{cmd.Cmd}'";
            }
        }
        catch (Exception ex)
        {
            // A rejected file names the profile, so the client knows which
            // one to fix when the message goes to a log or a notification.
            return $"profile '{name}': {ex.Message}";
        }
    }

    internal void Broadcast(object message)
    {
        byte[] text;
        try { text = Serialize(message); }
        catch (Exception ex)
        {
            // A serialization fault here would otherwise vanish: this runs from a
            // timer callback with nobody awaiting it.
            _log.LogError("cannot serialize {type}: {msg}", message.GetType().Name, ex.Message);
            return;
        }
        foreach (Client c in _clients.Values)
        {
            // Meter frames expire immediately. State and rule changes may be
            // the last update, so a client that misses one must reconnect for
            // a fresh snapshot instead of remaining silently out of sync.
            if (!c.TrySend(text, transient: message is MetersMessage))
                _log.LogDebug("client {id} could not queue {type}",
                    c.Id, message.GetType().Name);
        }
    }

    /// <summary>
    /// A message as the bytes that go on the wire. The plugin catalogue runs
    /// to megabytes, and building it as a string first would hold it twice
    /// over in a daemon whose heap is bounded, so nothing here becomes text.
    /// </summary>
    private static byte[] Serialize(object o) => JsonSerializer.SerializeToUtf8Bytes(o, Json);

    /// <summary>
    /// A connection with one bounded send pump. WebSocket forbids concurrent
    /// sends; the bounded channel also prevents a slow or suspended local
    /// client from growing the daemon's memory indefinitely.
    /// </summary>
    internal sealed class Client : IDisposable
    {
        private const int QueueCapacity = 32;
        private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(5);

        public Guid Id { get; } = Guid.NewGuid();
        public WebSocket Socket { get; }
        public CommandBudget Budget { get; } = new();
        // The import running for this connection. Only the receive loop
        // starts one, so it needs no lock.
        private Task _import = Task.CompletedTask;

        /// <summary>
        /// Start <paramref name="import"/> beside the receive loop, once the
        /// connection's earlier import has ended, so one runs at a time and
        /// a client that sends many is held back as before. Returns once it
        /// has started. A reply that cannot be sent, the connection gone, is
        /// dropped; <paramref name="failed"/> hears of any other failure.
        /// </summary>
        public async Task RunImportAsync(Func<Task> import, Action<Exception> failed)
        {
            await _import;
            _import = Task.Run(async () =>
            {
                try { await import(); }
                catch (Exception ex) when (ex is WebSocketException or OperationCanceledException
                                           or IOException or InvalidOperationException or ObjectDisposedException) { }
                catch (Exception ex) { failed(ex); }
            });
        }
        private readonly Channel<PendingSend> _outgoing;
        private readonly CancellationTokenSource _lifetime;
        private readonly Task _sendPump;

        public Client(WebSocket socket, CancellationToken stopping)
        {
            Socket = socket;
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            _outgoing = Channel.CreateBounded<PendingSend>(new BoundedChannelOptions(QueueCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
            });
            _sendPump = Task.Run(SendPumpAsync);
        }

        public bool TrySend(byte[] payload, bool transient = false)
            => TryQueue(new PendingSend(payload, null), transient);

        public Task SendAsync(byte[] payload)
        {
            var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return TryQueue(new PendingSend(payload, sent), transient: false) ? sent.Task : Task.CompletedTask;
        }

        private bool TryQueue(PendingSend pending, bool transient)
        {
            if (Socket.State != WebSocketState.Open) return false;
            if (_outgoing.Writer.TryWrite(pending)) return true;
            if (transient) return false;
            // The queue holds about two seconds of meter frames. A client that
            // has not drained it is stuck; drop it rather than let the send
            // fault propagate through the command pipeline. The receive loop
            // ends on the aborted socket and the handler cleans up.
            try { Socket.Abort(); } catch (ObjectDisposedException) { }
            return false;
        }

        private async Task SendPumpAsync()
        {
            Exception? failure = null;
            PendingSend? active = null;
            try
            {
                await foreach (PendingSend pending in _outgoing.Reader.ReadAllAsync(_lifetime.Token))
                {
                    active = pending;
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                    timeout.CancelAfter(SendTimeout);
                    await Socket.SendAsync(pending.Payload,
                        WebSocketMessageType.Text, true, timeout.Token);
                    pending.Completion?.TrySetResult();
                    active = null;
                }
            }
            catch (Exception ex)
            {
                failure = ex;
                // Abort before the sender hears of it: a command awaiting
                // this send then finds the socket closed and ends the
                // connection, rather than answering it as a daemon failure.
                try { Socket.Abort(); } catch (ObjectDisposedException) { }
                active?.Completion?.TrySetException(ex);
            }
            finally
            {
                failure ??= new OperationCanceledException("client connection closed");
                // Nothing will drain the queue any more: refuse further writes
                // so a send racing the abort fails fast instead of waiting on
                // a completion that never comes.
                _outgoing.Writer.TryComplete(failure);
                while (_outgoing.Reader.TryRead(out PendingSend? pending))
                    pending.Completion?.TrySetException(failure);
            }
        }

        public void Dispose()
        {
            _outgoing.Writer.TryComplete();
            _lifetime.Cancel();
            try { Socket.Dispose(); } catch (ObjectDisposedException) { }
            _ = _sendPump.ContinueWith(_ => _lifetime.Dispose(), TaskScheduler.Default);
        }

        private sealed record PendingSend(byte[] Payload, TaskCompletionSource? Completion);
    }
}
