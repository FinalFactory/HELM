using System.Diagnostics;
using Helm.Core.Diagnosis;
using Helm.Core.History;
using Helm.Core.Network;
using Helm.Core.Platform;
using Helm.Core.Processes;
using Helm.Core.Sensors;
using Helm.Core.SystemInfo;
using Helm.Ipc.Protocol;
using Helm.Ipc.Security;
using Helm.Ipc.Transport;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.Ipc.Client;

/// <summary>
/// <see cref="IHelmSession"/> backed by a collector process over the socket protocol (docs/collector.md). Views use it
/// exactly like the in-process session.
/// </summary>
/// <remarks>
/// <para>
/// <b>Mirrors.</b> Pushed state (catalog and latest values, processes, settings, modules, alerts) is mirrored
/// locally, so properties return at once. History reads go through <see cref="RemoteHistory"/>'s cache. Statuses,
/// statistics, diagnostics and resource usage are cached and refreshed in the background when older than a second
/// (stale while revalidating), so a status bar that asks every sample never waits.
/// </para>
/// <para>
/// <b>Disconnects.</b> When the collector goes away the session stays usable: every value becomes unavailable (one
/// frame of NaN is published), the process list empties, <see cref="Collector"/> says "disconnected", and the session
/// reconnects in the background. On reconnect it restores the interactive state, process visibility and sensor
/// requests, and the catalog and values come back with the next frame.
/// </para>
/// <para>
/// Thread-safe. Events are raised in order on one background thread (never on the receive thread).
/// </para>
/// </remarks>
public sealed class RemoteSession : IHelmSession
{
    private static readonly TimeSpan CacheMaxAge = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxReconnectDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan HistoryUpdateTimeout = TimeSpan.FromSeconds(5);

    /// <summary>A firewall change may wait for the user to answer an elevation prompt on the collector's desktop.</summary>
    private static readonly TimeSpan FirewallChangeTimeout = TimeSpan.FromMinutes(2);

    private readonly RemoteSessionOptions _options;
    private readonly Lock _lock = new();
    private readonly Lock _mirrorLock = new();
    private readonly CatalogMirror _mirror = new();
    private readonly RemoteHistory _history;
    private readonly RemoteProcessHistory _processHistory;
    private readonly RemoteProcessControl _processControl;
    private readonly RemoteNetworkActivity _network;
    private readonly EventPump _events = new("HELM remote session events");
    private readonly Dictionary<uint, (SensorId Sensor, IDisposable Local)> _requests = [];
    private readonly MessageWriter _receiveWriter = new(1024);
    private readonly ProcessListDecoder _processDecoder = new();
    private readonly Action _raiseSample;
    private readonly Action _raiseProcesses;
    private readonly Cached<ProviderStatus[]> _statuses = new(MessageType.ProviderStatuses,
        static (ref MessageReader r) => MessageCodec.ReadProviderStatuses(ref r));
    private readonly Cached<SamplerStatistics> _statistics = new(MessageType.Statistics,
        static (ref MessageReader r) => MessageCodec.ReadStatistics(ref r));
    private readonly Cached<string[]> _diagnostics = new(MessageType.Diagnostics,
        static (ref MessageReader r) => r.ReadStrings());
    private readonly Cached<ResourceUsage> _usage = new(MessageType.ResourceUsage,
        static (ref MessageReader r) => MessageCodec.ReadResourceUsage(ref r));

    private ClientConnection? _connection;
    private WelcomeMessage _welcome;
    private CollectorInfo _collector;
    private HelmSettings _settings = new();
    private IReadOnlyList<ModuleState> _modules = [];
    private IReadOnlyList<AlertEvent> _alerts = [];
    private IReadOnlyList<Incident> _incidents = [];
    private ProcessSnapshot _processes = ProcessSnapshot.Empty;
    private bool _interactive;
    private bool _processesVisible;
    private uint _nextToken;
    private int _samplePending;
    private int _processesPending;
    private long _historyUpdateStarted;
    private long _trafficUpdateStarted;
    private int _reconnecting;
    private int _disposed;
    private string? _lastError;
    private string? _servicesUnavailable;

    private RemoteSession(RemoteSessionOptions options, ClientConnection connection, WelcomeMessage welcome)
    {
        _options = options;
        _interactive = options.Interactive;
        // Cached once: posting a sample or process event per frame then allocates no delegate.
        _raiseSample = RaiseSample;
        _raiseProcesses = RaiseProcesses;
        _history = new RemoteHistory(this);
        _processHistory = new RemoteProcessHistory(this);
        _processControl = new RemoteProcessControl(this);
        _network = new RemoteNetworkActivity(this);
        _welcome = welcome;
        _collector = DescribeCollector(welcome);
    }

    /// <summary>
    /// Connects to the collector at <see cref="RemoteSessionOptions.SocketPath"/>. Returns null, with the reason, when
    /// no collector answers; nothing is started then.
    /// </summary>
    public static RemoteSession? TryConnect(RemoteSessionOptions options, out string? error)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!CollectorPaths.IsValidSocketPath(options.SocketPath, out error))
        {
            return null;
        }

        var connection = TryOpen(options, out var welcome, out error);
        if (connection is null || welcome is null)
        {
            return null;
        }

        var session = new RemoteSession(options, connection, welcome);
        if (!session.Establish(connection, welcome, out error))
        {
            session.Dispose();
            return null;
        }

        return session;
    }

    /// <summary>Like <see cref="TryConnect"/>, but throws when no collector answers.</summary>
    /// <exception cref="InvalidOperationException">No collector at the socket path.</exception>
    public static RemoteSession Connect(RemoteSessionOptions options) =>
        TryConnect(options, out var error) ?? throw new InvalidOperationException("No collector: " + error);

    internal TimeProvider Clock => _options.TimeProvider;

    /// <summary>Whether the collector is connected now.</summary>
    public bool IsConnected => Volatile.Read(ref _connection) is { IsClosed: false };

    /// <summary>Raised (on the event thread) when the connection to the collector is lost or restored.</summary>
    public event Action<bool>? ConnectionChanged;

    public string PlatformName => Volatile.Read(ref _welcome).PlatformName;

    public IHostInfo? Host => Volatile.Read(ref _welcome).Host;

    public CollectorInfo Collector => Volatile.Read(ref _collector);

    public SensorSnapshot Latest => _mirror.Latest;

    public event Action? SampleArrived;

    public IHistoryReader History => _history;

    public ProcessSnapshot Processes => Volatile.Read(ref _processes);

    public event Action? ProcessesUpdated;

    public IProcessHistory ProcessHistory => _processHistory;

    public bool ProcessesVisible
    {
        get
        {
            lock (_lock)
            {
                return _processesVisible;
            }
        }
        set
        {
            lock (_lock)
            {
                _processesVisible = value;
            }

            SendCommand(MessageType.SetProcessesVisible, w => MessageCodec.WriteFlag(w, value));
        }
    }

    public IProcessControl? ProcessControl => Volatile.Read(ref _welcome).HasProcessControl ? _processControl : null;

    public IReadOnlyList<string> Diagnostics
    {
        get
        {
            var messages = new List<string>();
            if (!IsConnected)
            {
                messages.Add($"Collector disconnected ({_lastError ?? "connection lost"}); reconnecting to " +
                    $"{_options.SocketPath}.");
            }

            messages.AddRange(Get(_diagnostics, [])!);
            if (_events.LastError is { } eventError)
            {
                messages.Add("Event handler failed: " + eventError);
            }

            return messages;
        }
    }

    public IReadOnlyList<ModuleState> Modules => Volatile.Read(ref _modules);

    public HelmSettings Settings
    {
        get
        {
            lock (_lock)
            {
                return _settings.Clone();
            }
        }
    }

    public event Action? SettingsChanged;

    public IReadOnlyList<AlertEvent> Alerts => Volatile.Read(ref _alerts);

    public event Action<AlertEvent>? AlertChanged;

    public IReadOnlyList<Incident> Incidents => Volatile.Read(ref _incidents);

    public event Action<Incident>? IncidentRecorded;

    /// <summary>The collector records the incident; it also arrives as a push (<see cref="IncidentRecorded"/>).</summary>
    public Incident? MarkSlowNow() =>
        TryCall(MessageType.MarkSlowNow, null, static (ref MessageReader r) => MessageCodec.ReadOptionalIncident(ref r),
            out var incident, _options.ActionTimeout)
            ? incident
            : null;

    public bool CanControlServices =>
        IsConnected && (Volatile.Read(ref _welcome).Capabilities & CollectorCapabilities.ServiceControl) != 0;

    public IReadOnlyList<ServiceInfo>? GetServices()
    {
        if (!TryCall(MessageType.Services, null, static (ref MessageReader r) => MessageCodec.ReadServices(ref r),
                out var services, out var error, _options.ActionTimeout))
        {
            Volatile.Write(ref _servicesUnavailable, error ?? "the collector did not answer");
            return null;
        }

        // A collector whose platform has no service list answers "none": nothing to explain then.
        Volatile.Write(ref _servicesUnavailable, null);
        return services;
    }

    /// <summary>The collector's message when it could not list services, or why it could not be asked.</summary>
    public string? ServicesUnavailableReason => Volatile.Read(ref _servicesUnavailable);

    public bool TryControlService(string name, bool start, out string? failure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!TryCall(MessageType.ControlService, w => MessageCodec.Write(w, new ServiceControlRequest(name, start)),
                static (ref MessageReader r) => MessageCodec.ReadProcessActionResult(ref r), out var result,
                _options.ActionTimeout))
        {
            failure = NotApplied();
            return false;
        }

        failure = result.Failure;
        return result.Succeeded;
    }

    public IReadOnlyList<StartupItem>? GetStartupItems() =>
        TryCall(MessageType.StartupItems, null, static (ref MessageReader r) => MessageCodec.ReadStartupItems(ref r),
            out var items, _options.ActionTimeout)
            ? items
            : null;

    public IReadOnlyList<UserSession>? GetUserSessions() =>
        TryCall(MessageType.UserSessions, null, static (ref MessageReader r) => MessageCodec.ReadUserSessions(ref r),
            out var sessions, _options.ActionTimeout)
            ? sessions
            : null;

    /// <summary>The collector's sockets; null when it cannot list them (or is older, or not connected).</summary>
    public IReadOnlyList<NetworkConnection>? GetConnections() =>
        TryCall(MessageType.Connections, null, static (ref MessageReader r) => MessageCodec.ReadConnections(ref r),
            out var connections, _options.ActionTimeout)
            ? connections
            : null;

    public INetworkActivity NetworkActivity => _network;

    /// <summary>
    /// The collector's firewall. <see cref="FirewallInfo.CanModify"/> is already false (with a note) when this client
    /// may not change it through the collector.
    /// </summary>
    public FirewallInfo? GetFirewall() =>
        TryCall(MessageType.Firewall, null, static (ref MessageReader r) => MessageCodec.ReadFirewall(ref r),
            out var firewall, _options.ActionTimeout)
            ? firewall
            : null;

    public IReadOnlyList<FirewallRule>? GetFirewallRules() =>
        TryCall(MessageType.FirewallRules, null, static (ref MessageReader r) => MessageCodec.ReadFirewallRules(ref r),
            out var rules, _options.ActionTimeout)
            ? rules
            : null;

    public IReadOnlyList<BlockedConnection>? GetBlockedConnections(DateTimeOffset since) =>
        TryCall(MessageType.BlockedConnections, w => MessageCodec.WriteTime(w, since),
            static (ref MessageReader r) => MessageCodec.ReadBlockedConnections(ref r), out var blocked,
            _options.ActionTimeout)
            ? blocked
            : null;

    /// <summary>Asks the collector to block a program; waits up to two minutes (an elevation prompt). Call off the UI thread.</summary>
    public bool TryBlockProgram(string program, FirewallDirection direction, out string? failure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(program);
        return FirewallChange(MessageType.BlockProgram,
            w => MessageCodec.Write(w, new BlockProgramRequest(program, direction)), out failure);
    }

    /// <summary>Asks the collector to remove a HELM rule; waits up to two minutes. Call off the UI thread.</summary>
    public bool TryRemoveFirewallRule(string id, out string? failure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return FirewallChange(MessageType.RemoveFirewallRule, w => MessageCodec.WriteId(w, id), out failure);
    }

    private bool FirewallChange(MessageType type, Action<MessageWriter> write, out string? failure)
    {
        if (!TryCall(type, write, static (ref MessageReader r) => MessageCodec.ReadProcessActionResult(ref r),
                out var result, out var error, FirewallChangeTimeout))
        {
            failure = "The collector could not change the firewall: " + (error ?? "it did not answer") + ".";
            return false;
        }

        failure = result.Failure;
        return result.Succeeded;
    }

    /// <summary>The collector can restart itself (a "with UI" or session collector, or one under systemd/launchd).</summary>
    public bool CanRestartCollector =>
        IsConnected && (Volatile.Read(ref _welcome).Capabilities & CollectorCapabilities.Restart) != 0;

    /// <summary>
    /// Asks the collector to restart. It answers, flushes its history and exits; a new collector starts (by itself or
    /// through its supervisor), and this session reconnects to it like after any lost connection.
    /// </summary>
    public void RestartCollector() => TryRestartCollector(out _);

    /// <summary>
    /// Like <see cref="RestartCollector"/>, and says whether the collector agreed: false with its refusal reason
    /// (a system service that does not accept changes, a collector started by hand) or why it could not be asked.
    /// </summary>
    public bool TryRestartCollector(out string? failure)
    {
        if (!TryCall(MessageType.RestartCollector, null,
                static (ref MessageReader r) => MessageCodec.ReadProcessActionResult(ref r), out var result,
                out var error, _options.ActionTimeout))
        {
            failure = "The collector could not be asked to restart: " + (error ?? "it did not answer") + ".";
            return false;
        }

        if (!result.Succeeded)
        {
            failure = result.Failure ?? "The collector refused to restart.";
            _lastError = "restart refused: " + failure;
            return false;
        }

        failure = null;
        return true;
    }

    public IDisposable RequestSensor(SensorId sensor)
    {
        uint token;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            do
            {
                token = ++_nextToken;
            }
            while (token == 0 || _requests.ContainsKey(token));

            _requests[token] = (sensor, _mirror.Request(sensor));
        }

        SendCommand(MessageType.RequestSensor, w => MessageCodec.Write(w, new SensorRequestMessage(token, sensor)));
        return new RequestToken(this, token);
    }

    public void SetInteractive(bool interactive)
    {
        lock (_lock)
        {
            _interactive = interactive;
        }

        SendCommand(MessageType.SetInteractive, w => MessageCodec.WriteFlag(w, interactive));
    }

    public void SampleNow() => SendCommand(MessageType.SampleNow, null);

    public IReadOnlyList<ProviderStatus> GetProviderStatuses() => Get(_statuses, [])!;

    public SamplerStatistics GetStatistics()
    {
        var statistics = Get(_statistics, null) ?? new SamplerStatistics(0, TimeSpan.Zero, TimeSpan.Zero, 0, 0, null);
        // Report the version of the catalog the views see (the local mirror), when it is the one mirrored.
        var latest = _mirror.Latest.Catalog;
        return statistics.CatalogVersion == _mirror.RemoteVersion
            ? statistics with { CatalogVersion = latest.Version }
            : statistics;
    }

    public ResourceUsage GetResourceUsage() =>
        Get(_usage, null) ?? new ResourceUsage(double.NaN, 0, 0, 0, TimeSpan.Zero);

    public ModuleApplyResult ApplyModules(IReadOnlyDictionary<string, bool> enabled)
    {
        ArgumentNullException.ThrowIfNull(enabled);
        if (!TryCall(MessageType.ApplyModules, w => MessageCodec.Write(w, enabled),
                static (ref MessageReader r) => MessageCodec.ReadModuleApplyResult(ref r), out var result,
                _options.ActionTimeout))
        {
            return new ModuleApplyResult(false, [NotApplied()]);
        }

        // Like the in-process session, Modules shows the result when this returns: the collector's push of the new
        // states may come after its reply, so ask for them now.
        if (TryCall(MessageType.Modules, null, static (ref MessageReader r) => MessageCodec.ReadModules(ref r),
                out var modules, _options.ActionTimeout))
        {
            Volatile.Write(ref _modules, modules);
        }

        return result;
    }

    public SettingsApplyResult ApplySettings(HelmSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var errors = SettingsValidator.Validate(settings);
        if (errors.Count > 0)
        {
            return new SettingsApplyResult(errors, []);
        }

        var text = SettingsText.Format(settings);
        if (!TryCall(MessageType.ApplySettings, w => MessageCodec.WriteSettings(w, text),
                static (ref MessageReader r) => MessageCodec.ReadSettingsApplyResult(ref r), out var result,
                _options.ActionTimeout))
        {
            return new SettingsApplyResult([NotApplied()], []);
        }

        if (result.Succeeded)
        {
            // The collector pushes the new settings too; taking them now means a caller that reads Settings right
            // after Apply already sees them.
            lock (_lock)
            {
                _settings = settings.Clone();
            }
        }

        return result;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _connection, null)?.Dispose();
        _events.Dispose();
        lock (_mirrorLock)
        {
            _mirror.Dispose();
        }

        lock (_lock)
        {
            foreach (var (_, local) in _requests.Values)
            {
                local.Dispose();
            }

            _requests.Clear();
        }
    }

    // ---- Calls ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// Sends a request and waits for its reply. False when disconnected, on timeout, on an error reply or a reply
    /// that cannot be decoded (the reason is kept for <see cref="Diagnostics"/>).
    /// </summary>
    internal bool TryCall<T>(MessageType type, Action<MessageWriter>? write, PayloadDecoder<T> decode, out T result,
        TimeSpan? timeout = null) =>
        TryCall(type, write, decode, out result, out _, timeout);

    /// <summary>Like the other overload, with the reason for a false result (the collector's error message).</summary>
    internal bool TryCall<T>(MessageType type, Action<MessageWriter>? write, PayloadDecoder<T> decode, out T result,
        out string? error, TimeSpan? timeout = null)
    {
        result = default!;
        if (Volatile.Read(ref _connection) is not { IsClosed: false } connection)
        {
            error = "the collector is not connected";
            return false;
        }

        var (id, completion) = connection.Register();
        if (!TrySendRequest(connection, type, id, write))
        {
            connection.Cancel(id);
            error = "the connection to the collector was lost";
            return false;
        }

        Reply reply;
        try
        {
            if (!completion.Wait(timeout ?? _options.CallTimeout))
            {
                connection.Cancel(id);
                error = $"no answer within {(timeout ?? _options.CallTimeout).TotalMilliseconds:F0} ms";
                _lastError = $"{type}: {error}";
                return false;
            }

            reply = completion.Result;
        }
        catch (AggregateException)
        {
            // Cancelled: the connection closed while waiting.
            error = "the connection to the collector was lost";
            return false;
        }

        return TryDecode(type, reply, decode, out result, out error);
    }

    /// <summary>Sends a request whose reply is handled by <paramref name="onReply"/> (null when it failed).</summary>
    private void CallAsync(MessageType type, Action<MessageWriter>? write, Action<Reply?> onReply)
    {
        if (Volatile.Read(ref _connection) is not { IsClosed: false } connection)
        {
            onReply(null);
            return;
        }

        var (id, completion) = connection.Register();
        if (!TrySendRequest(connection, type, id, write))
        {
            connection.Cancel(id);
            onReply(null);
            return;
        }

        completion.ContinueWith(static (task, state) => ((Action<Reply?>)state!)(
                task.IsCompletedSuccessfully ? task.Result : null),
            onReply, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private bool TryDecode<T>(MessageType type, Reply reply, PayloadDecoder<T> decode, out T result) =>
        TryDecode(type, reply, decode, out result, out _);

    private bool TryDecode<T>(MessageType type, Reply reply, PayloadDecoder<T> decode, out T result, out string? error)
    {
        result = default!;
        var reader = new MessageReader(reply.Payload);
        try
        {
            if (reply.Type == MessageType.Error)
            {
                error = MessageCodec.ReadError(ref reader).Message;
                _lastError = $"{type}: {error}";
                return false;
            }

            if (reply.Type != IpcProtocol.ReplyTo(type))
            {
                error = $"unexpected reply type {(ushort)reply.Type}";
                _lastError = $"{type}: {error}";
                return false;
            }

            result = decode(ref reader);
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is ProtocolException or ArgumentException)
        {
            error = "malformed reply: " + ex.Message;
            _lastError = $"{type}: {error}";
            return false;
        }
    }

    private bool TrySendRequest(ClientConnection connection, MessageType type, uint id, Action<MessageWriter>? write)
    {
        var writer = new MessageWriter();
        writer.Start(type, id);
        write?.Invoke(writer);
        return TrySend(connection, writer);
    }

    private void SendCommand(MessageType type, Action<MessageWriter>? write)
    {
        if (Volatile.Read(ref _connection) is { IsClosed: false } connection)
        {
            var writer = new MessageWriter();
            writer.Start(type);
            write?.Invoke(writer);
            TrySend(connection, writer);
        }
    }

    private bool TrySend(ClientConnection connection, MessageWriter writer)
    {
        try
        {
            connection.Send(writer.AsMemory().Span);
            return true;
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or ObjectDisposedException or IOException)
        {
            _lastError = ex.Message;
            OnConnectionLost(connection);
            return false;
        }
    }

    /// <summary>Cached answer, refreshed in the background when older than a second; fetched synchronously once.</summary>
    private T? Get<T>(Cached<T> cache, T? fallback)
        where T : class
    {
        if (!IsConnected)
        {
            // The answers of a collector that is gone are not current: nothing, like every other value.
            return fallback;
        }

        var (value, fetchedAt) = cache.Snapshot;

        if (value is null)
        {
            if (TryCall(cache.Type, null, cache.Decode, out var fetched))
            {
                cache.Store(fetched);
                return fetched;
            }

            return fallback;
        }

        if (Stopwatch.GetElapsedTime(fetchedAt) > CacheMaxAge && cache.TryBeginRefresh())
        {
            CallAsync(cache.Type, null, reply =>
            {
                if (reply is { } r && TryDecode(cache.Type, r, cache.Decode, out var refreshed))
                {
                    cache.Store(refreshed);
                }

                cache.EndRefresh();
            });
        }

        return value;
    }

    private string NotApplied() =>
        "Not applied: the collector " + (IsConnected ? "did not answer" : "is not connected") +
        (_lastError is { } error ? $" ({error})." : ".");

    // ---- Connection --------------------------------------------------------------------------------------------

    /// <summary>
    /// Connects and says hello; with <see cref="RemoteSessionOptions.ExpectedScope"/>, only to a collector whose
    /// socket and welcome pass <see cref="CollectorIdentity"/>.
    /// </summary>
    private static ClientConnection? TryOpen(RemoteSessionOptions options, out WelcomeMessage? welcome, out string? error)
    {
        welcome = null;
        if (options.ExpectedScope is { } scope &&
            CollectorIdentity.VerifySocketFile(options.SocketPath, scope) is { Trusted: false } file)
        {
            error = "collector not trusted: " + file.Reason;
            return null;
        }

        var connection = ClientConnection.TryConnect(options.SocketPath, Hello(options), options.ConnectTimeout,
            out welcome, out error);
        if (connection is not null && welcome is not null && options.ExpectedScope is { } expected &&
            CollectorIdentity.VerifyWelcome(welcome, expected) is { Trusted: false } role)
        {
            connection.Dispose();
            welcome = null;
            error = "collector not trusted: " + role.Reason;
            return null;
        }

        return connection;
    }

    private static HelloMessage Hello(RemoteSessionOptions options) =>
        new(IpcProtocol.MinVersion, IpcProtocol.MaxVersion, options.ClientName,
            options.SubscribeProcesses ? HelloOptions.SubscribeProcesses : HelloOptions.None);

    private static CollectorInfo DescribeCollector(WelcomeMessage welcome) =>
        new(CollectorKind.Remote, welcome.IsElevated,
            string.Create(CultureInfo.InvariantCulture, $"{welcome.Role} (pid {welcome.ProcessId})"));

    /// <summary>
    /// Takes the state the collector queues after its welcome (modules, settings, alerts, then catalog and frame),
    /// restores this session's requests, and starts the receive loop.
    /// </summary>
    private bool Establish(ClientConnection connection, WelcomeMessage welcome, out string? error)
    {
        _history.Reset(welcome.Tiers);
        Volatile.Write(ref _welcome, welcome);
        try
        {
            var deadline = Stopwatch.GetTimestamp() + (long)(_options.ConnectTimeout.TotalSeconds * Stopwatch.Frequency);
            var gotAlerts = false;
            while (!gotAlerts)
            {
                var remaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), deadline);
                var read = connection.ReadAsync().AsTask();
                if (remaining <= TimeSpan.Zero || !read.Wait(remaining))
                {
                    error = "the collector did not send its state in time";
                    connection.Dispose();
                    return false;
                }

                var message = read.Result;
                gotAlerts = message.Type == MessageType.Alerts;
                Handle(connection, message);
            }
        }
        catch (AggregateException ex)
        {
            error = ex.InnerException?.Message ?? ex.Message;
            connection.Dispose();
            return false;
        }
        catch (Exception ex) when (ex is ProtocolException or ArgumentException)
        {
            error = ex.Message;
            connection.Dispose();
            return false;
        }

        // A new collector (after a restart) must not be shown with the previous one's figures.
        ClearCaches();
        _network.Reset();
        Volatile.Write(ref _connection, connection);
        Volatile.Write(ref _collector, DescribeCollector(welcome));
        RestoreRequests(connection);
        _ = ReceiveLoopAsync(connection);
        error = null;
        return true;
    }

    private void RestoreRequests(ClientConnection connection)
    {
        bool interactive, visible;
        (uint, SensorId)[] requests;
        lock (_lock)
        {
            interactive = _interactive;
            visible = _processesVisible;
            requests = [.. _requests.Select(static r => (r.Key, r.Value.Sensor))];
        }

        var writer = new MessageWriter();
        writer.Start(MessageType.SetInteractive);
        MessageCodec.WriteFlag(writer, interactive);
        TrySend(connection, writer);
        if (visible)
        {
            writer.Start(MessageType.SetProcessesVisible);
            MessageCodec.WriteFlag(writer, true);
            TrySend(connection, writer);
        }

        foreach (var (token, sensor) in requests)
        {
            writer.Start(MessageType.RequestSensor);
            MessageCodec.Write(writer, new SensorRequestMessage(token, sensor));
            TrySend(connection, writer);
        }

        // A token released while the requests above were sent may have had its ReleaseSensor sent first (the
        // connection is already published), which the collector ignored; release it again after its request.
        List<uint>? released = null;
        lock (_lock)
        {
            foreach (var (token, _) in requests)
            {
                if (!_requests.ContainsKey(token))
                {
                    (released ??= []).Add(token);
                }
            }
        }

        if (released is not null)
        {
            foreach (var token in released)
            {
                writer.Start(MessageType.ReleaseSensor);
                MessageCodec.WriteToken(writer, token);
                TrySend(connection, writer);
            }
        }
    }

    private async Task ReceiveLoopAsync(ClientConnection connection)
    {
        try
        {
            while (true)
            {
                var message = await connection.ReadAsync().ConfigureAwait(false);
                Handle(connection, message);
            }
        }
        catch (Exception ex) when (ex is ProtocolException or ArgumentException)
        {
            _lastError = "malformed message from the collector: " + ex.Message;
        }
#pragma warning disable CA1031 // Any end of the loop is a lost connection; the session reconnects.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _lastError = ex is EndOfStreamException ? "the collector closed the connection" : ex.Message;
        }
        finally
        {
            OnConnectionLost(connection);
        }
    }

    private void Handle(ClientConnection connection, in ReceivedMessage message)
    {
        var reader = new MessageReader(message.Payload.Span);
        switch (message.Type)
        {
            case MessageType.Catalog:
                var catalog = MessageCodec.ReadCatalog(ref reader);
                lock (_mirrorLock)
                {
                    if (_disposed == 0)
                    {
                        _mirror.SetCatalog(catalog);
                    }
                }

                return;
            case MessageType.Frame:
                OnFrame(ref reader);
                return;
            case MessageType.Processes:
                // Receive thread only: the decoder reuses the previous list's unchanged records and strings.
                Volatile.Write(ref _processes, _processDecoder.Read(ref reader));
                PostProcesses();
                return;
            case MessageType.Settings:
                OnSettings(MessageCodec.ReadSettings(ref reader));
                return;
            case MessageType.Modules:
                Volatile.Write(ref _modules, MessageCodec.ReadModules(ref reader));
                return;
            case MessageType.Alerts:
                var alerts = MessageCodec.ReadAlerts(ref reader);
                Volatile.Write(ref _alerts, alerts.Alerts);
                if (alerts.Changed is { } changed)
                {
                    _events.Post(() => AlertChanged?.Invoke(changed));
                }

                return;
            case MessageType.Incidents when message.CorrelationId == 0:
                var incidents = MessageCodec.ReadIncidents(ref reader);
                Volatile.Write(ref _incidents, incidents.Incidents);
                if (incidents.Changed is { } recorded)
                {
                    _events.Post(() => IncidentRecorded?.Invoke(recorded));
                }

                return;
            case MessageType.Error when message.CorrelationId == 0:
                throw new ProtocolException("The collector reported: " + MessageCodec.ReadError(ref reader).Message);
        }

        if (message.CorrelationId != 0 && (IpcProtocol.IsReply(message.Type) || message.Type == MessageType.Error))
        {
            connection.Complete(message.CorrelationId, message.Type, message.Payload.Span);
        }

        // Anything else is a push this version does not know (a newer collector): ignored.
    }

    private void OnSettings(string text)
    {
        var parsed = SettingsText.Parse(text);
        if (parsed.Settings is not { } settings)
        {
            _lastError = "settings from the collector were invalid: " + string.Join(" ", parsed.Errors);
            return;
        }

        lock (_lock)
        {
            _settings = settings;
        }

        _events.Post(() => SettingsChanged?.Invoke());
    }

    /// <summary>
    /// Publishes a frame. With cached history, the history tails are fetched first and <see cref="SampleArrived"/> is
    /// raised when they are in, so a graph never shows a frame its history does not have yet.
    /// </summary>
    private void OnFrame(ref MessageReader reader)
    {
        lock (_mirrorLock)
        {
            if (_disposed != 0 || !_mirror.ApplyFrame(ref reader))
            {
                return;
            }
        }

        UpdateTraffic();
        var started = Volatile.Read(ref _historyUpdateStarted);
        if (started != 0 && Stopwatch.GetElapsedTime(started) < HistoryUpdateTimeout)
        {
            // The previous update is still out; this frame's tails come with the next one.
            PostSample();
            return;
        }

        if (_history.BuildUpdate() is not { } update)
        {
            PostSample();
            return;
        }

        Volatile.Write(ref _historyUpdateStarted, Stopwatch.GetTimestamp());
        CallAsync(MessageType.HistoryRead, w => MessageCodec.Write(w, update.Entries), reply =>
        {
            if (reply is { } r && TryDecode(MessageType.HistoryRead, r,
                    static (ref MessageReader rd) => MessageCodec.ReadHistoryResults(ref rd), out var results))
            {
                _history.ApplyUpdate(update.Targets, results);
            }

            Volatile.Write(ref _historyUpdateStarted, 0);
            PostSample();
        });
    }

    /// <summary>
    /// Brings the cached traffic histories up to date (one batch for every application a view read lately). Not
    /// awaited by <see cref="SampleArrived"/>: traffic is recorded every few seconds, not per frame.
    /// </summary>
    private void UpdateTraffic()
    {
        var started = Volatile.Read(ref _trafficUpdateStarted);
        if ((started != 0 && Stopwatch.GetElapsedTime(started) < HistoryUpdateTimeout) ||
            _network.Traffic.BuildUpdate() is not { } update)
        {
            return;
        }

        Volatile.Write(ref _trafficUpdateStarted, Stopwatch.GetTimestamp());
        CallAsync(MessageType.NetworkTrafficRead, w => MessageCodec.Write(w, update.Entries), reply =>
        {
            if (reply is { } r && TryDecode(MessageType.NetworkTrafficRead, r,
                    static (ref MessageReader rd) => MessageCodec.ReadHistoryResults(ref rd), out var results))
            {
                _network.Traffic.ApplyUpdate(update.Targets, results);
            }

            Volatile.Write(ref _trafficUpdateStarted, 0);
        });
    }

    private void PostSample()
    {
        if (Interlocked.Exchange(ref _samplePending, 1) == 0)
        {
            _events.Post(_raiseSample);
        }
    }

    private void RaiseSample()
    {
        Volatile.Write(ref _samplePending, 0);
        SampleArrived?.Invoke();
    }

    private void PostProcesses()
    {
        if (Interlocked.Exchange(ref _processesPending, 1) == 0)
        {
            _events.Post(_raiseProcesses);
        }
    }

    private void RaiseProcesses()
    {
        Volatile.Write(ref _processesPending, 0);
        ProcessesUpdated?.Invoke();
    }

    /// <summary>Values become unavailable, the collector shows as disconnected, and reconnecting starts.</summary>
    private void OnConnectionLost(ClientConnection connection)
    {
        if (Interlocked.CompareExchange(ref _connection, null, connection) != connection)
        {
            connection.Dispose();
            return;
        }

        connection.Dispose();
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        Volatile.Write(ref _collector, new CollectorInfo(CollectorKind.Remote, false, "disconnected"));
        Volatile.Write(ref _historyUpdateStarted, 0);
        Volatile.Write(ref _trafficUpdateStarted, 0);
        ClearCaches();
        _history.Reset(Volatile.Read(ref _welcome).Tiers);
        _network.Reset();
        lock (_mirrorLock)
        {
            if (_disposed == 0)
            {
                _mirror.Blank();
            }
        }

        Volatile.Write(ref _processes, ProcessSnapshot.Empty);
        _events.Post(() => ConnectionChanged?.Invoke(false));
        PostSample();
        PostProcesses();
        if (_options.Reconnect)
        {
            StartReconnecting();
        }
    }

    private void StartReconnecting()
    {
        if (Interlocked.Exchange(ref _reconnecting, 1) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    await ReconnectAsync().ConfigureAwait(false);
                }
                finally
                {
                    Volatile.Write(ref _reconnecting, 0);
                }

                // A connection that was lost while this task still held the flag found "already reconnecting" and
                // returned: look again now that the flag is clear, or nothing would ever reconnect.
                if (Volatile.Read(ref _disposed) != 0 || IsConnected || !_options.Reconnect ||
                    Interlocked.Exchange(ref _reconnecting, 1) != 0)
                {
                    return;
                }
            }
        });
    }

    /// <summary>Tries until connected (or disposed), with growing delays.</summary>
    private async Task ReconnectAsync()
    {
        var delay = _options.ReconnectDelay;
        while (Volatile.Read(ref _disposed) == 0 && !IsConnected)
        {
            await Task.Delay(delay).ConfigureAwait(false);
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            var connection = TryOpen(_options, out var welcome, out var error);
            if (connection is not null && welcome is not null && Establish(connection, welcome, out error))
            {
                // Only while it still is the connection: one lost meanwhile has posted "disconnected" already.
                if (ReferenceEquals(Volatile.Read(ref _connection), connection))
                {
                    _events.Post(() => ConnectionChanged?.Invoke(true));
                    _events.Post(() => SettingsChanged?.Invoke());
                }

                return;
            }

            _lastError = error;
            delay = delay * 2 > MaxReconnectDelay ? MaxReconnectDelay : delay * 2;
        }
    }

    private void ClearCaches()
    {
        _statuses.Clear();
        _statistics.Clear();
        _diagnostics.Clear();
        _usage.Clear();
    }

    private void Release(uint token)
    {
        IDisposable? local = null;
        lock (_lock)
        {
            if (_requests.Remove(token, out var request))
            {
                local = request.Local;
            }
        }

        if (local is null)
        {
            return;
        }

        local.Dispose();
        SendCommand(MessageType.ReleaseSensor, w => MessageCodec.WriteToken(w, token));
    }

    private sealed class RequestToken(RemoteSession owner, uint token) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.Release(token);
            }
        }
    }

    /// <summary>One cached answer with its age and a flag for a refresh in flight.</summary>
    private sealed class Cached<T>(MessageType type, PayloadDecoder<T> decode)
        where T : class
    {
        private readonly Lock _lock = new();
        private T? _value;
        private long _fetchedAt;
        private int _refreshing;

        public MessageType Type { get; } = type;

        public PayloadDecoder<T> Decode { get; } = decode;

        public (T? Value, long FetchedAt) Snapshot
        {
            get
            {
                lock (_lock)
                {
                    return (_value, _fetchedAt);
                }
            }
        }

        public void Store(T value)
        {
            lock (_lock)
            {
                _value = value;
                _fetchedAt = Stopwatch.GetTimestamp();
            }
        }

        /// <summary>Forgets the answer; the next read fetches again. A refresh in flight may still store its answer.</summary>
        public void Clear()
        {
            lock (_lock)
            {
                _value = null;
                _fetchedAt = 0;
            }

            Volatile.Write(ref _refreshing, 0);
        }

        public bool TryBeginRefresh() => Interlocked.Exchange(ref _refreshing, 1) == 0;

        public void EndRefresh() => Volatile.Write(ref _refreshing, 0);
    }
}
