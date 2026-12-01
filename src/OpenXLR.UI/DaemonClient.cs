using OpenXLR.UI.Localization;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace OpenXLR.UI;

/// <summary>
/// The UI's link to the daemon: one WebSocket, reconnecting on its own, raising
/// <see cref="StateReceived"/> for every pushed state. State is handed over as a
/// JsonNode so the UI can bind to it without duplicating the daemon's records.
/// </summary>
public sealed class DaemonClient : IAsyncDisposable, IEqCommands, IEqProfileCommands, INoiseCommands, IVoiceCommands, IDynamicsCommands, IDuckingCommands, ISoundboardCommands, ILedCommands
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly Uri? _uri;
    private readonly CancellationTokenSource _cts = new();
    private ClientWebSocket? _socket;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly SemaphoreSlim _pluginChanges = new(1, 1);
    private readonly SemaphoreSlim _clipImports = new(1, 1);
    private readonly object _lifecycle = new();
    private Task? _runTask;
    private Task? _disposeTask;
    private bool _disposed;
    // Queries in flight by reply type (so concurrent callers share one
    // request) and by requestId (so the daemon's commandResult, which follows
    // the reply on the socket, completes exactly the query it belongs to).
    private readonly Dictionary<string, PendingQuery> _queries = new();
    private readonly Dictionary<string, PendingQuery> _queriesById = new();
    private readonly Dictionary<string, JsonNode?> _lastReply = new();
    // Layout edits wait for the daemon's commandResult with their requestId.
    private readonly Dictionary<string, TaskCompletionSource<string?>> _edits = new();
    private const int MaxMessageBytes = 8 * 1024 * 1024;

    private sealed class PendingQuery
    {
        public readonly TaskCompletionSource<JsonNode?> Reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly string Id = Guid.NewGuid().ToString("N");
        public required string Type;
        public int Callers;
    }

    private readonly Func<CancellationToken, Task<DaemonPresence>>? _probe;

    public DaemonClient(string? url = null) : this(url, null) { }

    /// <summary>
    /// A client of an explicit endpoint looks for no daemon of its own unless
    /// a probe is supplied; the default client probes this user's daemon.
    /// </summary>
    internal DaemonClient(string? url, Func<CancellationToken, Task<DaemonPresence>>? probe)
    {
        _uri = url is null ? null : new Uri(url);
        _probe = probe ?? (url is null ? token => DaemonProbe.ProbeAsync(cancel: token) : null);
        EqProfiles = new EqProfileLibrary(this);
    }

    /// <summary>The daemon's EQ profiles as the window last heard them; the window keeps it up to date on its own thread.</summary>
    public EqProfileLibrary EqProfiles { get; }

    private volatile int _presence = (int)DaemonPresence.NotRunning;

    /// <summary>What the last connection attempt found; Reachable while connected.</summary>
    internal DaemonPresence Presence => (DaemonPresence)_presence;

    /// <summary>Raised when <see cref="Presence"/> changes (on a background thread).</summary>
    internal event Action<DaemonPresence>? PresenceChanged;

    private void SetPresence(DaemonPresence presence)
    {
        if (Interlocked.Exchange(ref _presence, (int)presence) != (int)presence) PresenceChanged?.Invoke(presence);
    }

    /// <summary>Raised on every state push (already on a background thread).</summary>
    public event Action<JsonNode>? StateReceived;

    internal sealed record StateObservation(string? Json, DateTimeOffset? ReceivedAt, bool Connected);
    private volatile StateObservation _lastState = new(null, null, false);
    internal StateObservation StateForDiagnostics => _lastState;

    /// <summary>The last state of this connection, retained after disconnection for diagnostics.</summary>
    public string? LastStateJson => _lastState.Json;

    /// <summary>Request the daemon's vendor-block dump; null on timeout.</summary>
    public Task<JsonNode?> RequestDiagnosticsAsync(TimeSpan timeout)
        => QueryAsync("diagnostics", "getDiagnostics", timeout);

    internal Task<JsonNode?> RequestRuntimeDiagnosticsAsync(TimeSpan timeout)
        => QueryAsync("runtimeDiagnostics", "getRuntimeDiagnostics", timeout);

    /// <summary>The daemon's event timeline and glitch markers (a <c>timeline</c> message); null on timeout or from an older daemon.</summary>
    internal Task<JsonNode?> RequestTimelineAsync(TimeSpan timeout)
        => QueryAsync("timeline", "getTimeline", timeout);

    /// <summary>
    /// Mark a glitch on the daemon's timeline now. <paramref name="label"/>
    /// says where it was marked: <c>UI</c> from the UI itself, <c>Desktop key</c>
    /// from a desktop key. Null once it is marked, else why not.
    /// </summary>
    public Task<string?> MarkGlitchAsync(string label = "UI")
        => EditLayoutAsync(new() { ["cmd"] = "markGlitch", ["label"] = label });

    /// <summary>
    /// The dry run of hardware mixing: what <c>setMixing hardware</c> would do
    /// with the layout as it stands, as the daemon's <c>mixingPlan</c>
    /// message. Nothing changes. Null on timeout or from a daemon without it.
    /// </summary>
    public Task<JsonNode?> CheckHardwareMixingAsync(TimeSpan timeout)
        => QueryAsync("mixingPlan", "setMixing", timeout, new() { ["value"] = "hardware", ["check"] = true });

    /// <summary>Where the mixes the Wave XLR Pro's outputs play are built: <c>hardware</c> or <c>software</c>.</summary>
    public Task<string?> SetMixingAsync(string value)
        => EditLayoutAsync(new() { ["cmd"] = "setMixing", ["value"] = value });

    /// <summary>Request the daemon's plugin catalog (the "plugins" array); null on timeout.</summary>
    public Task<JsonNode?> RequestPluginsAsync(TimeSpan timeout)
        => QueryAsync("plugins", "listPlugins", timeout);

    internal async Task<string?> RequestBrowserSessionAsync(TimeSpan timeout)
    {
        JsonNode? reply = await QueryAsync("browserSession", "getBrowserSession", timeout);
        string? session = reply?["session"] is JsonValue value && value.TryGetValue<string>(out string? text) ? text : null;
        return session is { Length: 32 } && session.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')
            ? session : null;
    }

    internal const string BrowserTabsTooLarge = "Browser tab metadata exceeds OpenXLR's message size limit. Close some tabs or shorten their titles.";

    internal Task<string?> SyncBrowserTabsAsync(string session, IReadOnlyList<BrowserNativeTab> tabs)
    {
        // Include the acknowledgement id in the preflight: the daemon caps
        // a whole incoming message at 64 KiB, even when every tab is valid.
        var payload = new Dictionary<string, object> { ["cmd"] = "syncBrowserTabs", ["session"] = session,
            ["tabs"] = tabs, ["requestId"] = new string('0', 32) };
        return JsonSerializer.SerializeToUtf8Bytes(payload, Json).Length > 64 * 1024
            ? Task.FromResult<string?>(BrowserTabsTooLarge) : EditLayoutAsync(payload);
    }

    public Task<string?> SetAppVolumeAsync(string identity, double? volume)
        => EditLayoutAsync(new() { ["cmd"] = "setAppVolume", ["identity"] = identity, ["value"] = volume! });

    public Task<string?> SetBrowserTabVolumeAsync(string session, int tabId, string site, double? volume, bool remember)
        => EditLayoutAsync(new() { ["cmd"] = "setBrowserTabVolume", ["session"] = session,
            ["tabId"] = tabId, ["site"] = site, ["value"] = volume!, ["remember"] = remember });

    public Task<string?> AssignBrowserTabAsync(string session, int tabId, string site, string? channel, bool remember)
        => EditLayoutAsync(new() { ["cmd"] = "assignBrowserTab", ["session"] = session,
            ["tabId"] = tabId, ["site"] = site, ["channel"] = channel!, ["remember"] = remember });

    /// <summary>
    /// Ask the tab's browser companion to bring the tab forward and start
    /// routing it. Null once the daemon passed the request on; whether capture
    /// starts shows in the tab's state.
    /// </summary>
    public Task<string?> ActivateBrowserTabAsync(string session, int tabId, string site)
        => EditLayoutAsync(new() { ["cmd"] = "activateBrowserTab", ["session"] = session, ["tabId"] = tabId, ["site"] = site });

    /// <summary>
    /// An activation request for a tab this connection registered as a browser
    /// companion: the tab id and the origin the requester saw.
    /// </summary>
    internal event Action<int, string>? BrowserTabActivationReceived;

    /// <summary>
    /// Set one of the unit's LEDs (<c>ringBrightness</c>, <c>meterBrightness</c>,
    /// <c>gainColour</c>, <c>headphoneColour</c>, <c>mixColour</c>, or the Wave
    /// Neo's <c>brightness</c>), or with
    /// <c>reset</c> and no value write its factory LEDs. Null once the unit has it.
    /// </summary>
    public Task<string?> SetLedAsync(string control, object? value)
        => EditLayoutAsync(new() { ["cmd"] = "setLed", ["control"] = control, ["value"] = value! });

    /// <summary>Force the graph's block size in frames, or null for automatic.</summary>
    public Task<string?> SetBlockSizeAsync(int? frames)
        => EditLayoutAsync(new() { ["cmd"] = "setBlockSize", ["value"] = frames! });

    /// <summary>Make a device the audio clock by its node name, or with null leave it to the packaged rules.</summary>
    public Task<string?> SetAudioClockAsync(string? node)
        => EditLayoutAsync(new() { ["cmd"] = "setAudioClock", ["value"] = node! });

    /// <summary>Restart WirePlumber so the audio clock rule applies; every device stops for a moment.</summary>
    public Task<string?> RestartAudioServicesAsync()
        => EditLayoutAsync(new() { ["cmd"] = "restartAudioServices" });

    public Task<string?> SetRouteAppsByDefaultAsync(bool value)
        => EditLayoutAsync(new() { ["cmd"] = "setRouteAppsByDefault", ["value"] = value });

    public Task<string?> SetPreserveBrowserOutputsAsync(bool value)
        => EditLayoutAsync(new() { ["cmd"] = "setPreserveBrowserOutputs", ["value"] = value });

    /// <summary><c>undo</c> or <c>redo</c> of the step the UI named; resolves to the daemon's refusal or null.</summary>
    public Task<string?> StepHistoryAsync(string command, long step)
        => EditLayoutAsync(new() { ["cmd"] = command, ["step"] = step });

    /// <summary>Latest scan evidence and effective bridge status; null on timeout or an older daemon.</summary>
    public Task<JsonNode?> RequestPluginDiagnosticsAsync(TimeSpan timeout)
        => QueryAsync("pluginDiagnostics", "getPluginDiagnostics", timeout);

    public Task<JsonNode?> RequestNativeEditorRulesAsync(TimeSpan timeout)
        => PluginOperationAsync("getNativeEditorRules", timeout, replyType: "nativeEditorRules");

    public Task<JsonNode?> SetNativeEditorRuleAsync(string kind, string plugin, string name, bool? blocked, TimeSpan timeout)
    {
        var fields = new Dictionary<string, object> { ["kind"] = kind, ["plugin"] = plugin, ["name"] = name };
        if (blocked is bool value) fields["blocked"] = value;
        return PluginOperationAsync("setNativeEditorRule", timeout, fields, "nativeEditorRules");
    }

    /// <summary>Where plugins go and what bridges Windows ones (a "pluginSetup" message); null on timeout.</summary>
    public Task<JsonNode?> RequestPluginSetupAsync(TimeSpan timeout)
        => PluginOperationAsync("getPluginSetup", timeout, replyType: "pluginSetup");

    // Setup reads share the change queue so a pending read cannot swallow a
    // trace command just because both commands answer with pluginSetup.
    public Task<JsonNode?> SetPluginWineTraceAsync(bool enabled, TimeSpan timeout)
        => PluginOperationAsync("setPluginWineTrace", timeout,
            new Dictionary<string, object> { ["value"] = enabled }, "pluginSetup");

    /// <summary>Set the host every insert that follows the default runs a Windows plugin on, "yabridge" or "openxlr"; the pluginSetup reply, or null on timeout.</summary>
    public Task<JsonNode?> SetWindowsHostDefaultAsync(string host, TimeSpan timeout)
        => PluginOperationAsync("setWindowsHostDefault", timeout,
            new Dictionary<string, object> { ["value"] = host }, "pluginSetup");

    /// <summary>
    /// Ask the daemon to install the plugin at a path the user picked. The
    /// reply says what happened and how many plugins the catalogue gained;
    /// null when the daemon did not answer in time. A scan of a large
    /// bundle can take a while, so callers wait generously.
    /// </summary>
    public Task<JsonNode?> InstallPluginAsync(string path, TimeSpan timeout)
        => PluginOperationAsync("installPlugin", timeout, new Dictionary<string, object> { ["path"] = path });

    public Task<JsonNode?> ChangePluginSearchPathAsync(string kind, string path, bool add, TimeSpan timeout)
        => PluginOperationAsync(add ? "addPluginSearchPath" : "removePluginSearchPath", timeout,
            new Dictionary<string, object> { ["kind"] = kind, ["path"] = path });

    public Task<JsonNode?> AddWindowsPluginFolderAsync(string path, TimeSpan timeout)
        => PluginOperationAsync("addWindowsPluginFolder", timeout, new Dictionary<string, object> { ["path"] = path });

    public Task<JsonNode?> RemoveWindowsPluginFolderAsync(string path, TimeSpan timeout)
        => PluginOperationAsync("removeWindowsPluginFolder", timeout, new Dictionary<string, object> { ["path"] = path });

    public Task<JsonNode?> RequestWindowsPluginFilesAsync(string folder, TimeSpan timeout)
        => PluginOperationAsync("getWindowsPluginFiles", timeout, new Dictionary<string, object> { ["path"] = folder }, "windowsPluginFiles");

    public Task<JsonNode?> SetWindowsPluginEnabledAsync(string path, bool enabled, TimeSpan timeout)
        => PluginOperationAsync("setWindowsPluginEnabled", timeout, new Dictionary<string, object> { ["path"] = path, ["value"] = enabled });

    public Task<JsonNode?> RemoveWindowsPluginInsertsAsync(string path, TimeSpan timeout)
        => PluginOperationAsync("removeWindowsPluginInserts", timeout, new Dictionary<string, object> { ["path"] = path });

    public Task<JsonNode?> DeleteWindowsPluginAsync(string path, TimeSpan timeout)
        => PluginOperationAsync("deleteWindowsPlugin", timeout, new Dictionary<string, object> { ["path"] = path });

    /// <summary>Bridge again what yabridge knows; the reply is as for an install.</summary>
    public Task<JsonNode?> SyncWindowsPluginsAsync(TimeSpan timeout)
        => PluginOperationAsync("syncWindowsPlugins", timeout);

    /// <summary>Read the catalogues again, for plugins installed by other means.</summary>
    public Task<JsonNode?> RescanPluginsAsync(TimeSpan timeout)
        => PluginOperationAsync("rescanPlugins", timeout);

    // Reads may share a reply; changes must each reach the daemon, even
    // when two windows issue them together and both answer pluginInstall.
    private async Task<JsonNode?> PluginOperationAsync(string command, TimeSpan timeout,
        Dictionary<string, object>? fields = null, string replyType = "pluginInstall")
    {
        CancellationToken stopping;
        lock (_lifecycle)
        {
            if (_disposed) return null;
            stopping = _cts.Token;
        }
        try { await _pluginChanges.WaitAsync(stopping); }
        catch (OperationCanceledException) { return null; }
        try { return await QueryAsync(replyType, command, timeout, fields); }
        finally { _pluginChanges.Release(); }
    }

    private async Task<JsonNode?> QueryAsync(string type, string command, TimeSpan timeout, Dictionary<string, object>? fields = null)
    {
        PendingQuery query;
        bool send;
        lock (_lifecycle)
        {
            // Already disconnected: no commandResult can ever release a reply
            // slot, so do not create one. A socket that drops after this check
            // still leaves the entry until the reconnect loop clears it.
            if (_disposed || _socket?.State != WebSocketState.Open) return null;
            send = !_queries.TryGetValue(type, out query!);
            if (send) { query = new PendingQuery { Type = type }; _queries[type] = query; _queriesById[query.Id] = query; }
            query.Callers++;
        }
        try
        {
            var payload = new Dictionary<string, object>(fields ?? []) { ["cmd"] = command, ["requestId"] = query.Id };
            if (send && !await SendAsync(payload, reportErrors: false))
                query.Reply.TrySetResult(null);
            return await query.Reply.Task.WaitAsync(timeout);
        }
        catch (TimeoutException) { return null; }
        finally
        {
            lock (_lifecycle)
            {
                // One impatient caller must not remove the reply slot still
                // used by other windows waiting for the same catalog. Once
                // nobody waits, a new call sends a fresh request; the old
                // one's late reply is consumed by its own commandResult.
                if (--query.Callers == 0 && _queries.TryGetValue(type, out var current)
                    && ReferenceEquals(current, query)) _queries.Remove(type);
            }
        }
    }

    /// <summary>A reply message: the commandResult that follows it says which query it answers.</summary>
    private void StoreReply(string type, JsonNode? reply)
    {
        lock (_lifecycle) _lastReply[type] = reply;
    }

    /// <summary>The daemon's commandResult for one of our queries: complete exactly that one.</summary>
    private void CompleteQuery(string requestId)
    {
        lock (_lifecycle)
        {
            if (!_queriesById.Remove(requestId, out PendingQuery? query)) return;
            _lastReply.Remove(query.Type, out JsonNode? reply);
            query.Reply.TrySetResult(reply);
            if (_queries.TryGetValue(query.Type, out var current) && ReferenceEquals(current, query)) _queries.Remove(query.Type);
        }
    }

    /// <summary>Raised when an error message arrives from the daemon.</summary>
    public event Action<string>? ErrorReceived;
    public event Action? NativeEditorRulesChanged;
    /// <summary>A pluginSetup arrived, in answer to this client or sent to every client after the default host changed.</summary>
    public event Action<JsonNode>? PluginSetupReceived;

    /// <summary>Raised on every meter frame (id to peak, 0..1 and above when clipping).</summary>
    public event Action<JsonNode>? MetersReceived;

    /// <summary>Raised when the connection comes up or goes down.</summary>
    public event Action<bool>? ConnectionChanged;

    public void Start()
    {
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _runTask ??= Task.Run(RunAsync);
        }
    }

    private async Task RunAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            bool reached = false;
            try
            {
                using var link = new ControlConnection(_uri);
                var socket = link.Socket;
                _socket = socket;
                socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(10);
                using var connect = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                connect.CancelAfter(TimeSpan.FromSeconds(5));
                await link.ConnectAsync(connect.Token);
                reached = true;
                SetPresence(DaemonPresence.Reachable);
                // Do not attribute the previous daemon's cached state to this
                // connection while waiting for its first state message.
                _lastState = new(null, null, true);
                ConnectionChanged?.Invoke(true);
                await ReceiveLoop(socket);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                // daemon not up yet, or the link dropped, so fall through and retry
            }

            finally
            {
                _socket?.Dispose();
                _socket = null;
                _lastState = _lastState with { Connected = false };
                lock (_lifecycle)
                {
                    foreach (var query in _queriesById.Values) query.Reply.TrySetResult(null);
                    _queries.Clear();
                    _queriesById.Clear();
                    _lastReply.Clear();
                    foreach (var edit in _edits.Values) edit.TrySetResult(Localizer.Text("ConnectionLostCheckChange"));
                    _edits.Clear();
                }
                ConnectionChanged?.Invoke(false);
            }
            // Only a failed connect says something about the daemon; a dropped
            // connection is retried first, and the next failure is probed.
            if (!reached && _probe is not null)
            {
                try { SetPresence(await _probe(_cts.Token)); }
                catch (OperationCanceledException) when (_cts.IsCancellationRequested) { return; }
                catch (Exception) { /* unknown: keep the last answer */ }
            }
            try { await Task.Delay(1000, _cts.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task ReceiveLoop(ClientWebSocket socket)
    {
        var buf = new byte[16 * 1024];
        while (socket.State == WebSocketState.Open && !_cts.IsCancellationRequested)
        {
            using var ms = new System.IO.MemoryStream();
            WebSocketReceiveResult res;
            do
            {
                res = await socket.ReceiveAsync(buf, _cts.Token);
                if (res.MessageType == WebSocketMessageType.Close)
                {
                    if (res.CloseStatus == WebSocketCloseStatus.PolicyViolation && res.CloseStatusDescription is { Length: > 0 } why)
                        ErrorReceived?.Invoke(Localizer.Format("DaemonRefusedWindow", why));
                    return;
                }
                if (res.MessageType != WebSocketMessageType.Text || ms.Length + res.Count > MaxMessageBytes)
                    throw new WebSocketException("Invalid or oversized daemon message.");
                ms.Write(buf, 0, res.Count);
            } while (!res.EndOfMessage);

            string text = Encoding.UTF8.GetString(ms.ToArray());
            JsonNode? node;
            try { node = JsonNode.Parse(text); }
            catch (JsonException) { continue; }
            if (node is not JsonObject) continue;

            string? type = node["type"]?.GetValue<string>();
            if (type == "error") ErrorReceived?.Invoke(node["message"]?.GetValue<string>() ?? Localizer.Text("UnknownError"));
            else if (type == "state")
            {
                _lastState = new(text, DateTimeOffset.UtcNow, true);
                StateReceived?.Invoke(node);
            }
            else if (type is "diagnostics" or "runtimeDiagnostics" or "timeline") StoreReply(type, node);
            else if (type == "plugins") StoreReply(type, node["plugins"]);
            else if (type == "nativeEditorRulesChanged") NativeEditorRulesChanged?.Invoke();
            else if (type == "pluginSetup")
            {
                StoreReply(type, node);
                PluginSetupReceived?.Invoke(node);
            }
            else if (type == "browserTabActivation")
            {
                if (node["tabId"] is JsonValue tabNode && tabNode.TryGetValue<int>(out int tabId)
                    && node["site"] is JsonValue siteNode && siteNode.TryGetValue<string>(out string? site))
                    BrowserTabActivationReceived?.Invoke(tabId, site);
            }
            else if (type is "pluginInstall" or "pluginDiagnostics" or "windowsPluginFiles" or "nativeEditorRules" or "browserSession" or "clipImport"
                     or "soundboardExport" or "soundboardImport" or "starterSounds" or "mixingPlan") StoreReply(type, node);
            else if (type == "commandResult" && node["requestId"]?.GetValue<string>() is string requestId)
            {
                CompleteQuery(requestId);
                TaskCompletionSource<string?>? edit;
                lock (_lifecycle) _edits.TryGetValue(requestId, out edit);
                edit?.TrySetResult(node["error"]?.GetValue<string>());
            }
            else if (type == "meters" && node["levels"] is JsonNode levels) MetersReceived?.Invoke(levels);
            else if (type == "soundCheckTake") SoundCheckTakeReceived?.Invoke(node);
        }
    }

    /// <summary>Set a hardware control (gain, mute, lowCut, …).</summary>
    public Task SetActiveDeviceAsync(string usbId)
        => SendAsync(new Dictionary<string, object> { ["cmd"] = "setActiveDevice", ["device"] = usbId });

    public Task SaveProfileAsync(string name)
        => SendAsync(new Dictionary<string, object> { ["cmd"] = "saveProfile", ["name"] = name });

    public Task LoadProfileAsync(string name)
        => SendAsync(new Dictionary<string, object> { ["cmd"] = "loadProfile", ["name"] = name });

    public Task DeleteProfileAsync(string name)
        => SendAsync(new Dictionary<string, object> { ["cmd"] = "deleteProfile", ["name"] = name });

    /// <summary>The profile recalled when the device connects; null clears it.</summary>
    public Task SetRecallOnConnectAsync(string? name)
        => SendAsync(new Dictionary<string, object> { ["cmd"] = "setRecallOnConnect", ["name"] = name ?? "" });

    /// <summary>Ask a daemon this UI did not start to exit so its service manager restarts it.</summary>
    public Task<bool> RestartDaemonAsync()
        => SendAsync(new Dictionary<string, object> { ["cmd"] = "restartDaemon" });

    /// <summary>Reset an interface without settings memory to its firmware defaults.</summary>
    public Task ResetDeviceAsync()
        => SendAsync(new Dictionary<string, object> { ["cmd"] = "resetDevice" });

    /// <summary>Bring back a microphone that stalled under its own playback, by a USB reset of the unit.</summary>
    public Task RecoverCaptureAsync()
        => SendAsync(new Dictionary<string, object> { ["cmd"] = "recoverCapture" });

    /// <summary>
    /// Change the ducking setup: <paramref name="fields"/> holds the fields
    /// that change, the others keep their values. Resolves to null, or the
    /// daemon's refusal, which arrives after the state it leaves.
    /// </summary>
    public Task<string?> SetDuckingAsync(IReadOnlyDictionary<string, object> fields)
        => EditLayoutAsync(new Dictionary<string, object> { ["cmd"] = "setDucking", ["value"] = fields });

    /// <summary>Where ducking runs: <c>device</c> on the unit's own processor, or <c>software</c>. Resolves like <see cref="SetDuckingAsync"/>.</summary>
    public Task<string?> SetDuckingProcessingAsync(string value)
        => EditLayoutAsync(new Dictionary<string, object> { ["cmd"] = "setDuckingProcessing", ["value"] = value });

    public Task SetControlAsync(string control, object value)
        => SendAsync(new Dictionary<string, object> { ["cmd"] = "set", ["control"] = control, ["value"] = value });

    public Task SetLevelAsync(string channel, string mix, double value)
        => SendAsync(new Dictionary<string, object>
        { ["cmd"] = "setLevel", ["channel"] = channel, ["mix"] = mix, ["value"] = value });

    public Task SetChannelMutedAsync(string channel, string mix, bool muted)
        => SendAsync(new Dictionary<string, object>
        { ["cmd"] = "setChannelMuted", ["channel"] = channel, ["mix"] = mix, ["value"] = muted });

    public Task SetChannelVolumeAsync(string channel, double value)
        => SendAsync(new Dictionary<string, object> { ["cmd"] = "setChannelVolume", ["channel"] = channel, ["value"] = value });

    public Task SetLinkedSendsAsync(string channel, bool linked)
        => SendAsync(new Dictionary<string, object> { ["cmd"] = "setLinkedSends", ["channel"] = channel, ["value"] = linked });

    public Task SetCaptureGainAsync(string channel, double gainDb)
        => SendAsync(new Dictionary<string, object> { ["cmd"] = "setCaptureGain", ["channel"] = channel, ["value"] = gainDb });

    /// <summary>Mute or unmute a capture input's source, for every program that records it.</summary>
    public Task SetCaptureMutedAsync(string channel, bool muted)
        => SendAsync(new Dictionary<string, object> { ["cmd"] = "setCaptureMuted", ["channel"] = channel, ["value"] = muted });

    /// <summary>
    /// A microphone mute with the daemon's answer, for the desktop keys,
    /// which show a refusal: <c>set</c> with <c>mute</c> or <c>mute2</c> on
    /// the primary interface, <c>setWaveControl</c> on an additional one
    /// (<paramref name="device"/> its instance id), and
    /// <c>setCaptureMuted</c> on a capture input's source
    /// (<paramref name="control"/> null). Null on success.
    /// </summary>
    public Task<string?> SetMicrophoneMutedAsync(string channel, string? device, string? control, bool muted)
        => control is null ? EditLayoutAsync(new() { ["cmd"] = "setCaptureMuted", ["channel"] = channel, ["value"] = muted })
            : device is null ? EditLayoutAsync(new() { ["cmd"] = "set", ["control"] = control, ["value"] = muted })
            : SetWaveControlAsync(device, control, muted);

    /// <summary>Put a capture input's device on its own clock, or back on the mixer's.</summary>
    public Task SetCaptureOwnClockAsync(string channel, bool on)
        => SendAsync(new Dictionary<string, object> { ["cmd"] = "setCaptureOwnClock", ["channel"] = channel, ["value"] = on });

    public Task SetMixVolumeAsync(string mix, double value)
        => SendAsync(new Dictionary<string, object> { ["cmd"] = "setMixVolume", ["mix"] = mix, ["value"] = value });

    public Task SetMixMutedAsync(string mix, bool muted)
        => SendAsync(new Dictionary<string, object> { ["cmd"] = "setMixMuted", ["mix"] = mix, ["value"] = muted });

    /// <summary>
    /// An EQ command's target: <c>channel</c> for a microphone, or <c>mix</c>
    /// for an output EQ, which the editor names as <c>mix:</c> and the mix's id.
    /// </summary>
    private static Dictionary<string, object> EqCommand(string cmd, string target)
        => target.StartsWith(MicEqViewModel.MixPrefix, StringComparison.Ordinal)
            ? new Dictionary<string, object> { ["cmd"] = cmd, ["mix"] = target[MicEqViewModel.MixPrefix.Length..] }
            : new Dictionary<string, object> { ["cmd"] = cmd, ["channel"] = target };

    /// <summary>Replace a microphone's or a mix's whole EQ: its switch and bands, every field.</summary>
    public Task SetEqAsync(string channel, MicEq eq)
    {
        Dictionary<string, object> payload = EqCommand("setEq", channel);
        payload["eq"] = new Dictionary<string, object>
        {
            ["enabled"] = eq.Enabled, ["gainDb"] = eq.GainDb,
            ["bands"] = eq.Bands.Select(b => new Dictionary<string, object>
            {
                ["enabled"] = b.Enabled, ["type"] = b.Type, ["frequency"] = b.Frequency, ["gain"] = b.Gain, ["q"] = b.Q,
            }).ToArray(),
        };
        return SendAsync(payload);
    }

    public Task<string?> SaveEqProfileAsync(string name, IReadOnlyList<EqBand> bands, bool replace, double gainDb)
        => EditLayoutAsync(new Dictionary<string, object>
        {
            ["cmd"] = "saveEqProfile", ["name"] = name, ["replace"] = replace, ["gainDb"] = gainDb,
            ["bands"] = bands.Select(b => new Dictionary<string, object>
            {
                ["enabled"] = b.Enabled, ["type"] = b.Type, ["frequency"] = b.Frequency, ["gain"] = b.Gain, ["q"] = b.Q,
            }).ToArray(),
        });

    public Task<string?> RenameEqProfileAsync(string name, string newName)
        => EditLayoutAsync(new Dictionary<string, object> { ["cmd"] = "renameEqProfile", ["name"] = name, ["newName"] = newName });

    public Task<string?> DeleteEqProfileAsync(string name)
        => EditLayoutAsync(new Dictionary<string, object> { ["cmd"] = "deleteEqProfile", ["name"] = name });

    public Task<string?> LoadEqProfileAsync(string channel, string profile)
    {
        Dictionary<string, object> payload = EqCommand("loadEqProfile", channel);
        payload["profile"] = profile;
        return EditLayoutAsync(payload);
    }

    public Task ListEqProfilesAsync()
        => SendAsync(new Dictionary<string, object> { ["cmd"] = "listEqProfiles" }, reportErrors: false);

    /// <summary>A microphone's or a mix's EQ switch.</summary>
    public Task SetEqEnabledAsync(string channel, bool enabled)
    {
        Dictionary<string, object> payload = EqCommand("setEqEnabled", channel);
        payload["value"] = enabled;
        return SendAsync(payload);
    }

    /// <summary>Where a microphone's EQ runs: <c>device</c> on the unit's own processor, or <c>software</c>.</summary>
    public Task SetEqProcessingAsync(string channel, string value)
        => SendAsync(new Dictionary<string, object> { ["cmd"] = "setEqProcessing", ["channel"] = channel, ["value"] = value });

    /// <summary>Part of a microphone's noise removal: the fields given change, the others keep their values.</summary>
    public Task SetNoiseRemovalAsync(string channel, bool? enabled = null, string? engine = null, double? strength = null)
    {
        var payload = new Dictionary<string, object> { ["cmd"] = "setNoiseRemoval", ["channel"] = channel };
        if (enabled is bool on) payload["enabled"] = on;
        if (engine is not null) payload["engine"] = engine;
        if (strength is double db) payload["strength"] = db;
        return SendAsync(payload);
    }

    /// <summary>
    /// One field of a microphone's compressor or expander: <paramref name="processor"/>
    /// is <c>compressor</c> or <c>expander</c>, <paramref name="field"/> the
    /// command's field, and the others keep their values.
    /// </summary>
    public Task SetDynamicsAsync(string processor, string channel, string field, object value)
        => SendAsync(new Dictionary<string, object>
        {
            ["cmd"] = processor == MicDynamicsViewModel.CompressorKind ? "setCompressor" : "setExpander",
            ["channel"] = channel,
            [field] = value,
        });

    /// <summary>Keep the compressor's and expander's levels of a microphone coming for another lease.</summary>
    public Task WatchDynamicsAsync(string channel)
        => SendAsync(new Dictionary<string, object> { ["cmd"] = "watchDynamics", ["channel"] = channel }, reportErrors: false);

    /// <summary>Where a microphone's compressor and expander run: <c>device</c> on the unit's own processor or <c>software</c>.</summary>
    public Task SetDynamicsProcessingAsync(string channel, string value)
        => SendAsync(new Dictionary<string, object> { ["cmd"] = "setDynamicsProcessing", ["channel"] = channel, ["value"] = value });

    /// <summary>Hear a microphone in the monitor mixes before its effects, or through them again.</summary>
    public Task SetMonitorDryAsync(string mix, bool value)
        => SendAsync(new Dictionary<string, object> { ["cmd"] = "setMonitorDry", ["mix"] = mix, ["value"] = value });

    /// <summary>Set the Wave XLR Pro's maximizer on a mix it builds in hardware mixing, 0 (off) to 100.</summary>
    public Task SetMixMaximizerAsync(string mix, int amount)
        => SendAsync(new Dictionary<string, object> { ["cmd"] = "setMixMaximizer", ["mix"] = mix, ["value"] = amount });

    /// <summary>Part of a microphone's voice changer: the fields given change, the others keep their values.</summary>
    public Task SetVoiceChangerAsync(string channel, bool? enabled = null, string? voice = null, double? pitch = null, double? formant = null)
    {
        var payload = new Dictionary<string, object> { ["cmd"] = "setVoiceChanger", ["channel"] = channel };
        if (voice is not null) payload["voice"] = voice;
        if (pitch is double p) payload["pitch"] = p;
        if (formant is double f) payload["formant"] = f;
        if (enabled is bool on) payload["enabled"] = on;
        return SendAsync(payload);
    }

    /// <summary>The fields of one band (1 to 4) that the change carries; the others keep their values.</summary>
    public Task SetEqBandAsync(string channel, int band, EqBandChange change)
    {
        Dictionary<string, object> payload = EqCommand("setEqBand", channel);
        payload["band"] = band;
        if (change.Enabled is bool enabled) payload["enabled"] = enabled;
        if (change.Type is string type) payload["type"] = type;
        if (change.Frequency is double frequency) payload["frequency"] = frequency;
        if (change.Gain is double gain) payload["gain"] = gain;
        if (change.Q is double q) payload["q"] = q;
        return SendAsync(payload);
    }

    // --- layout editing: each call resolves to null on success or the daemon's error ---

    /// <summary>Bind XLR 1 or XLR 2 to one port of a capture source, or back to the interface with a null source.</summary>
    public Task<string?> SetInputBindingAsync(string channel, string? source, int port = 0)
    {
        var payload = new Dictionary<string, object> { ["cmd"] = "setInputBinding", ["channel"] = channel, ["source"] = source! };
        if (source is not null) payload["captureMonoChannel"] = port;
        return EditLayoutAsync(payload);
    }

    public Task<string?> SetCaptureSourceAsync(string channel, string source, int pair, int? monoChannel)
    {
        var payload = new Dictionary<string, object> { ["cmd"] = "setCaptureSource", ["channel"] = channel,
            ["source"] = source, ["capturePair"] = pair };
        if (monoChannel is int mono) payload["captureMonoChannel"] = mono;
        return EditLayoutAsync(payload);
    }

    public Task<string?> CreateCaptureChannelAsync(string name, string source, int pair, int? monoChannel = null)
    {
        var payload = new Dictionary<string, object> { ["cmd"] = "createCaptureChannel", ["name"] = name, ["source"] = source, ["capturePair"] = pair };
        if (monoChannel is int port) payload["captureMonoChannel"] = port;
        return EditLayoutAsync(payload);
    }

    // --- additional interfaces: each call resolves to null on success or the daemon's error ---

    public Task<string?> SetWaveInterfaceEnabledAsync(string device, bool enabled, bool keepChannels = false)
        => EditLayoutAsync(new() { ["cmd"] = "setWaveInterfaceEnabled", ["device"] = device, ["value"] = enabled, ["keepChannels"] = keepChannels });
    public Task<string?> SetWaveControlAsync(string device, string control, object value)
        => EditLayoutAsync(new() { ["cmd"] = "setWaveControl", ["device"] = device, ["control"] = control, ["value"] = value });
    public Task<string?> AdjustOutputVolumeAsync(string? device, double delta)
        => EditLayoutAsync(new() { ["cmd"] = "adjustOutputVolume", ["device"] = device!, ["value"] = delta });
    public Task<string?> ToggleOutputMuteAsync(string? device)
        => EditLayoutAsync(new() { ["cmd"] = "toggleOutputMute", ["device"] = device! });
    public Task<string?> SetMainOutputAsync(string device)
        => EditLayoutAsync(new() { ["cmd"] = "setMainOutput", ["device"] = device });
    public Task<string?> RouteFocusedAppAsync(string channel)
        => EditLayoutAsync(new() { ["cmd"] = "routeFocusedApp", ["channel"] = channel });
    /// <param name="icon">The new channel's icon; empty or null leaves the default by kind.</param>
    public Task<string?> CreateChannelAsync(string name, string? icon = null)
        => EditLayoutAsync(WithIcon(new() { ["cmd"] = "createChannel", ["name"] = name }, icon));
    public Task<string?> RenameChannelAsync(string channel, string name)
        => EditLayoutAsync(new() { ["cmd"] = "renameChannel", ["channel"] = channel, ["name"] = name });
    public Task<string?> DeleteChannelAsync(string channel)
        => EditLayoutAsync(new() { ["cmd"] = "deleteChannel", ["channel"] = channel });
    public Task<string?> CreateMixAsync(string name, string kind = "virtualMic", string? icon = null)
        => EditLayoutAsync(WithIcon(new() { ["cmd"] = "createMix", ["name"] = name, ["kind"] = kind }, icon));

    private static Dictionary<string, object> WithIcon(Dictionary<string, object> command, string? icon)
    {
        if (!string.IsNullOrEmpty(icon)) command["icon"] = icon;
        return command;
    }
    public Task<string?> RenameMixAsync(string mix, string name)
        => EditLayoutAsync(new() { ["cmd"] = "renameMix", ["mix"] = mix, ["name"] = name });
    public Task<string?> DeleteMixAsync(string mix)
        => EditLayoutAsync(new() { ["cmd"] = "deleteMix", ["mix"] = mix });
    public Task<string?> SetLayoutOrderAsync(IReadOnlyList<string> channels, IReadOnlyList<string> mixes)
        => EditLayoutAsync(new() { ["cmd"] = "setLayoutOrder", ["channels"] = channels, ["mixes"] = mixes });
    /// <summary>Create an exclusive group (<paramref name="group"/> null) or replace a known one.</summary>
    public Task<string?> SetExclusiveGroupAsync(string? group, string name, IReadOnlyList<string> channels)
    {
        var payload = new Dictionary<string, object> { ["cmd"] = "setExclusiveGroup", ["name"] = name, ["channels"] = channels };
        if (group is not null) payload["group"] = group;
        return EditLayoutAsync(payload);
    }
    public Task<string?> DeleteExclusiveGroupAsync(string group)
        => EditLayoutAsync(new() { ["cmd"] = "deleteExclusiveGroup", ["group"] = group });
    public Task<string?> SetLayoutAppearanceAsync(string id, bool mix, string icon, string? colour, bool hidden)
        => EditLayoutAsync(new() { ["cmd"] = "setLayoutAppearance", [mix ? "mix" : "channel"] = id,
            ["appearance"] = new { icon, colour, hidden } });
    /// <param name="output"><c>phones1</c> or <c>phones2</c>.</param>
    public Task<string?> SetOutputAppearanceAsync(string output, string icon, string? colour)
        => EditLayoutAsync(new() { ["cmd"] = "setLayoutAppearance", ["output"] = output,
            ["appearance"] = new { icon, colour, hidden = false } });

    /// <summary>
    /// Send an acknowledged command and wait for its commandResult. The
    /// matching state arrives first. Layout edits also finish their save
    /// before answering; other settings use the daemon's debounced save.
    /// </summary>
    private async Task<string?> EditLayoutAsync(Dictionary<string, object> payload)
    {
        string requestId = Guid.NewGuid().ToString("N");
        var waiter = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lifecycle)
        {
            if (_disposed) return Localizer.Text("DaemonDisconnectedNoChange");
            _edits[requestId] = waiter;
        }
        payload["requestId"] = requestId;
        try
        {
            if (!await SendAsync(payload, reportErrors: false)) return Localizer.Text("DaemonDisconnectedNoChange");
            return await waiter.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (TimeoutException) { return Localizer.Text("NoAnswerCheckChange"); }
        finally { lock (_lifecycle) _edits.Remove(requestId); }
    }

    /// <summary>Send the monitor mix to a different output (null disconnects).</summary>
    public Task SetMonitorOutputAsync(string? device)
        => SendAsync(new Dictionary<string, object?> { ["cmd"] = "setMonitorOutput", ["device"] = device });

    /// <summary>Every output the monitor mix should feed (empty = disconnect).</summary>
    public Task<string?> SetMonitorOutputsAsync(IReadOnlyList<string> devices)
        => EditLayoutAsync(new Dictionary<string, object> { ["cmd"] = "setMonitorOutputs", ["devices"] = devices });

    /// <summary>Which monitor mix feeds one selected output.</summary>
    public Task<string?> SetMonitorFeedAsync(string device, string mix)
        => EditLayoutAsync(new Dictionary<string, object> { ["cmd"] = "setMonitorFeed", ["device"] = device, ["mix"] = mix });

    /// <summary>Whether a selected Bluetooth output lets its link go while its feed is silent.</summary>
    public Task<string?> SetMonitorIdleReleaseAsync(string device, bool enabled)
        => EditLayoutAsync(new Dictionary<string, object> { ["cmd"] = "setMonitorIdleRelease", ["device"] = device, ["enabled"] = enabled });

    /// <summary>Volume of the selected output device (0..1.5).</summary>
    public Task SetOutputVolumeAsync(double value)
        => SendAsync(new Dictionary<string, object> { ["cmd"] = "setOutputVolume", ["value"] = value });

    /// <summary>Set the monitoring pause from the checkbox's value.</summary>
    public Task SetMonitorMutedAsync(bool value)
        => SendAsync(new Dictionary<string, object> { ["cmd"] = "setMonitorMuted", ["value"] = value });

    public Task<string?> ToggleMonitorMutedAsync()
        => EditLayoutAsync(new Dictionary<string, object> { ["cmd"] = "toggleMonitorMuted" });

    public Task<string?> SetOutputVolumeLockAsync(bool value)
        => EditLayoutAsync(new() { ["cmd"] = "setOutputVolumeLock", ["value"] = value });

    public Task<string?> SetMonitorMuteMicrophonesAsync(bool value)
        => EditLayoutAsync(new Dictionary<string, object> { ["cmd"] = "setMonitorMuteMicrophones", ["value"] = value });

    /// <summary>Devices the daemon should hold as system defaults (null = don't enforce).</summary>
    public Task SetEnforcedDefaultsAsync(string? sink, string? source)
        => SendAsync(new Dictionary<string, object?>
        { ["cmd"] = "setEnforcedDefaults", ["sink"] = sink, ["source"] = source });

    /// <summary>Move an application's audio to a channel, remembered for next launch.</summary>
    /// <summary>Route an app (by identity) to a channel, silent or not.</summary>
    public Task AssignAppAsync(string identity, string channel, string? label = null)
        => SendAsync(new Dictionary<string, object?> { ["cmd"] = "assignApp", ["identity"] = identity, ["channel"] = channel, ["label"] = label });

    /// <summary>Send or stop sending the Aux mix to the USB Aux port.</summary>
    public Task SetAuxPortEnabledAsync(bool on)
        => SendAsync(new Dictionary<string, object> { ["cmd"] = "setAuxPortEnabled", ["value"] = on });

    /// <summary>Software low cut on the first XLR channel: 0, 80, or 120 Hz.</summary>
    public Task SetLowCutHzAsync(int hz)
        => SendAsync(new Dictionary<string, object> { ["cmd"] = "setLowCutHz", ["value"] = hz });

    /// <summary>Software ClipGuard (host-side limiter) on or off.</summary>
    public Task SetSoftClipGuardAsync(bool on)
        => SendAsync(new Dictionary<string, object> { ["cmd"] = "setSoftClipGuard", ["value"] = on });

    /// <summary>Delay faster mixes to line up with the slowest mix's inserts, or stop.</summary>
    public Task SetMixLatencyCompensationAsync(bool on)
        => SendAsync(new Dictionary<string, object> { ["cmd"] = "setMixLatencyCompensation", ["value"] = on });

    /// <summary>Sound Check on a microphone channel: record, loop, live or stop.</summary>
    public Task<string?> SoundCheckAsync(string channel, string action)
        => EditLayoutAsync(new() { ["cmd"] = "soundCheck", ["channel"] = channel, ["action"] = action });

    /// <summary>Mic setup's switch: the raw signal past the chain, or the processed one, on the session's microphone.</summary>
    public Task<string?> SetSoundCheckRawAsync(string channel, bool raw)
        => EditLayoutAsync(new() { ["cmd"] = "setSoundCheckRaw", ["channel"] = channel, ["value"] = raw });

    /// <summary>Mic setup's Hear myself: the microphone in the monitor mixes for the session only.</summary>
    public Task<string?> SetSoundCheckHearMyselfAsync(string channel, bool on)
        => EditLayoutAsync(new() { ["cmd"] = "setSoundCheckHearMyself", ["channel"] = channel, ["value"] = on });

    /// <summary>Keep the meter before a microphone's chain running for the daemon's lease.</summary>
    public Task WatchInputMeterAsync(string channel)
        => SendAsync(new Dictionary<string, object> { ["cmd"] = "watchInputMeter", ["channel"] = channel }, reportErrors: false);

    /// <summary>Ask for the running session's take; it arrives through <see cref="SoundCheckTakeReceived"/>.</summary>
    public Task RequestSoundCheckTakeAsync()
        => SendAsync(new Dictionary<string, object> { ["cmd"] = "getSoundCheckTake" }, reportErrors: false);

    /// <summary>A take's waveform, broadcast when the daemon finishes one or sent on request.</summary>
    public event Action<JsonNode>? SoundCheckTakeReceived;

    // --- the soundboard: each change resolves to null, or the daemon's refusal ---

    /// <summary>A copy of up to 64 MiB and a check in a helper process: generous, as for a plugin install.</summary>
    private static readonly TimeSpan ClipImportTimeout = TimeSpan.FromMinutes(2);

    public Task<string?> SetSoundboardAsync(bool enabled)
        => EditLayoutAsync(new() { ["cmd"] = "setSoundboard", ["enabled"] = enabled });

    /// <summary>
    /// Import one file the user picked. Imports go one at a time, each
    /// waiting for its own <c>clipImport</c> answer, so two windows never
    /// share one. Null when the daemon did not answer.
    /// </summary>
    public async Task<ClipImportResult?> ImportClipAsync(string path, string page)
    {
        CancellationToken stopping;
        lock (_lifecycle)
        {
            if (_disposed) return null;
            stopping = _cts.Token;
        }
        try { await _clipImports.WaitAsync(stopping); }
        catch (OperationCanceledException) { return null; }
        try
        {
            var fields = new Dictionary<string, object> { ["path"] = path };
            if (page.Length > 0) fields["page"] = page;
            JsonNode? reply = await QueryAsync("clipImport", "importClip", ClipImportTimeout, fields);
            if (reply is null) return null;
            bool ok = reply["ok"] is JsonValue okValue && okValue.TryGetValue(out bool added) && added;
            string message = reply["message"] is JsonValue text && text.TryGetValue(out string? sentence) ? sentence : "";
            string? clip = reply["clip"] is JsonValue id && id.TryGetValue(out string? named) ? named : null;
            return new ClipImportResult(ok, message, clip);
        }
        finally { _clipImports.Release(); }
    }

    /// <summary>A library archive holds up to 64 clips, each checked in a helper on import: much longer than one clip.</summary>
    private static readonly TimeSpan LibraryTransferTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Write the library and its clips into a zip archive. Null when the daemon did not answer.</summary>
    public Task<SoundboardTransferResult?> ExportSoundboardAsync(string path)
        => TransferAsync("soundboardExport", "exportSoundboard", new() { ["path"] = path });

    /// <summary>Add a library archive's clips to the library, or replace the library with them. Null when the daemon did not answer.</summary>
    public Task<SoundboardTransferResult?> ImportSoundboardAsync(string path, bool merge)
        => TransferAsync("soundboardImport", "importSoundboard", new() { ["path"] = path, ["merge"] = merge });

    /// <summary>Add back the starter sounds the library no longer has. Null when the daemon did not answer.</summary>
    public Task<SoundboardTransferResult?> RestoreStarterSoundsAsync()
        => TransferAsync("starterSounds", "restoreStarterSounds", []);

    /// <summary>
    /// An export or import of the library, in line with the clip imports so
    /// two never share one reply.
    /// </summary>
    private async Task<SoundboardTransferResult?> TransferAsync(string type, string command, Dictionary<string, object> fields)
    {
        CancellationToken stopping;
        lock (_lifecycle)
        {
            if (_disposed) return null;
            stopping = _cts.Token;
        }
        try { await _clipImports.WaitAsync(stopping); }
        catch (OperationCanceledException) { return null; }
        try
        {
            JsonNode? reply = await QueryAsync(type, command, LibraryTransferTimeout, fields);
            if (reply is null) return null;
            bool ok = reply["ok"] is JsonValue okValue && okValue.TryGetValue(out bool done) && done;
            string message = reply["message"] is JsonValue text && text.TryGetValue(out string? sentence) ? sentence : "";
            bool partial = reply["skipped"] is JsonArray skipped && skipped.Count > 0;
            return new SoundboardTransferResult(ok, message, partial);
        }
        finally { _clipImports.Release(); }
    }

    public Task<string?> RenameClipPageAsync(string page, string name)
        => EditLayoutAsync(new() { ["cmd"] = "renameClipPage", ["page"] = page, ["name"] = name });

    public Task<string?> UpdateClipAsync(string clip, IReadOnlyDictionary<string, object> fields)
    {
        var payload = new Dictionary<string, object>(fields) { ["cmd"] = "updateClip", ["clip"] = clip };
        return EditLayoutAsync(payload);
    }

    public Task<string?> DeleteClipAsync(string clip)
        => EditLayoutAsync(new() { ["cmd"] = "deleteClip", ["clip"] = clip });

    public Task<string?> SetClipOrderAsync(IReadOnlyList<string> clips)
        => EditLayoutAsync(new() { ["cmd"] = "setClipOrder", ["clips"] = clips });

    public Task<string?> PlayClipAsync(string clip)
        => EditLayoutAsync(new() { ["cmd"] = "playClip", ["clip"] = clip });

    /// <summary><c>playClip</c> in the mode given, for this press only: the desktop keys say it, so a hold no key can end is never made.</summary>
    public Task<string?> PlayClipAsync(string clip, string mode)
        => EditLayoutAsync(new() { ["cmd"] = "playClip", ["clip"] = clip, ["mode"] = mode });

    public Task<string?> ReleaseClipAsync(string clip)
        => EditLayoutAsync(new() { ["cmd"] = "releaseClip", ["clip"] = clip });

    public Task<string?> StopClipAsync(string clip)
        => EditLayoutAsync(new() { ["cmd"] = "stopClip", ["clip"] = clip });

    public Task<string?> StopClipsAsync()
        => EditLayoutAsync(new() { ["cmd"] = "stopClips" });

    public Task<string?> AuditionClipAsync(string clip)
        => EditLayoutAsync(new() { ["cmd"] = "auditionClip", ["clip"] = clip });

    public Task<string?> StopAuditionAsync()
        => EditLayoutAsync(new() { ["cmd"] = "stopAudition" });

    /// <summary>Replace a channel's plugin insert chain (ordered).</summary>
    public Task SetInsertsAsync(string channel, IReadOnlyList<object> inserts)
        => SendAsync(new Dictionary<string, object> { ["cmd"] = "setInserts", ["channel"] = channel, ["inserts"] = inserts });

    /// <summary>Replace a chain and wait for the daemon's answer: null once applied, or its error.</summary>
    public Task<string?> ReplaceInsertsAsync(string channel, JsonArray inserts)
        => EditLayoutAsync(new() { ["cmd"] = "setInserts", ["channel"] = channel, ["inserts"] = inserts });

    /// <summary>Change one insert's label; the running plugin is left alone.</summary>
    public Task<string?> RenameInsertAsync(string channel, string insertId, string name)
        => EditLayoutAsync(new() { ["cmd"] = "renameInsert", ["channel"] = channel, ["insertId"] = insertId, ["name"] = name });

    public Task SetInsertBypassAsync(string channel, string insertId, bool bypass)
        => SendAsync(new Dictionary<string, object>
        { ["cmd"] = "setInsertBypass", ["channel"] = channel, ["insertId"] = insertId, ["value"] = bypass });

    public Task SetInsertOwnBlockAsync(string channel, string insertId, bool ownBlock)
        => SendAsync(new Dictionary<string, object>
        { ["cmd"] = "setInsertOwnBlock", ["channel"] = channel, ["insertId"] = insertId, ["value"] = ownBlock });

    /// <summary>
    /// Run one insert's Windows plugin on the Windows plugin host built into
    /// OpenXLR ("openxlr") or through yabridge ("yabridge"), and wait for the
    /// daemon's answer: null once applied, or why it refused.
    /// </summary>
    public Task<string?> SetInsertWindowsHostAsync(string channel, string insertId, string host)
        => EditLayoutAsync(new() { ["cmd"] = "setInsertWindowsHost", ["channel"] = channel, ["insertId"] = insertId, ["value"] = host });

    public Task ShowInsertUiAsync(string channel, string insertId)
        => SendAsync(new Dictionary<string, object>
        { ["cmd"] = "showInsertUi", ["channel"] = channel, ["insertId"] = insertId });

    public Task SetInsertParamAsync(string channel, string insertId, string symbol, double value)
        => SendAsync(new Dictionary<string, object>
        { ["cmd"] = "setInsertParam", ["channel"] = channel, ["insertId"] = insertId, ["symbol"] = symbol, ["value"] = value });

    /// <summary>Remove an app from the registry and forget its override.</summary>
    public Task ForgetAppAsync(string identity)
        => SendAsync(new Dictionary<string, object?> { ["cmd"] = "forgetApp", ["identity"] = identity });

    public Task AssignStreamAsync(int streamId, string channel)
        => SendAsync(new Dictionary<string, object>
        { ["cmd"] = "assignStream", ["streamId"] = streamId, ["channel"] = channel });

    private async Task<bool> SendAsync(object payload, bool reportErrors = true)
    {
        ClientWebSocket? s;
        CancellationToken stop;
        lock (_lifecycle)
        {
            s = _disposed ? null : _socket;
            stop = _disposed ? new CancellationToken(true) : _cts.Token;
        }
        if (s is null || s.State != WebSocketState.Open)
        {
            if (reportErrors) ErrorReceived?.Invoke(Localizer.Text("DaemonDisconnectedNoChange"));
            return false;
        }
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload, Json);
        bool acquired = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await _sendLock.WaitAsync(timeout.Token);
            acquired = true;
            await s.SendAsync(bytes, WebSocketMessageType.Text, true, timeout.Token);
            return true;
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            if (reportErrors) ErrorReceived?.Invoke(Localizer.Text("ConnectionLostUnconfirmed"));
            return false;
        }
        finally { if (acquired) _sendLock.Release(); }
    }

    public ValueTask DisposeAsync()
    {
        lock (_lifecycle)
        {
            _disposed = true;
            return new(_disposeTask ??= Task.Run(DisposeCoreAsync));
        }
    }

    private async Task DisposeCoreAsync()
    {
        await _cts.CancelAsync();
        if (_runTask is not null) await _runTask;
        // Sends may still be releasing the semaphore. It has no native handle;
        // let it be collected instead of disposing under those continuations.
        _cts.Dispose();
    }
}
