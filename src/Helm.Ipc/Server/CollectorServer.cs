using System.Collections.Concurrent;
using System.Net.Sockets;
using Helm.Core.Diagnosis;
using Helm.Core.Sensors;
using Helm.Ipc.Protocol;
using Helm.Runtime;

namespace Helm.Ipc.Server;

/// <summary>
/// Serves one <see cref="IHelmSession"/> (normally a <c>LocalSession</c>) to any number of local clients over a Unix
/// domain socket (docs/collector.md).
/// </summary>
/// <remarks>
/// <para>
/// The session's events only set flags and wake the dispatcher thread, so the sampling thread never encodes, sends or
/// waits. The dispatcher encodes each frame once and hands the same bytes to every client's <see cref="SendQueue"/>;
/// each client has its own writer loop, and a slow client only skips frames.
/// </para>
/// <para>
/// The session is interactive (fast sampling) while any client says so, and processes are read at the fast interval
/// while any client shows them. A client's sensor requests are released when it disconnects.
/// </para>
/// </remarks>
public sealed class CollectorServer : IDisposable
{
    private const int SampleFlag = 1;
    private const int ProcessesFlag = 2;
    private const int SettingsFlag = 4;

    private readonly IHelmSession _session;
    private readonly CollectorServerOptions _options;
    private readonly CancellationTokenSource _stop = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly ConcurrentQueue<AlertEvent> _alerts = new();
    private readonly ConcurrentQueue<Incident> _incidents = new();
    private readonly Lock _broadcastLock = new();
    private readonly Lock _aggregateLock = new();
    private readonly List<ServerClient> _clients = [];
    private readonly MessageWriter _writer = new(4096);
    private Socket? _listener;
    private Thread? _dispatcher;
    private Task? _acceptLoop;
    private int _pending;
    private int _handshaking;
    private int _disposed;
    private long _encodedFrames;
    private long _encodedProcessLists;
    private long _dispatches;

    // Last encoded state, replayed to clients that connect later. Guarded by _broadcastLock.
    private SensorCatalog? _lastCatalog;
    private byte[]? _catalogMessage;
    private byte[]? _frameMessage;
    private byte[]? _processesMessage;
    private byte[]? _settingsMessage;
    private byte[]? _modulesMessage;

    // Set while no client wanted the latest frame or process list: encoded when one registers, not per tick.
    private bool _sampleStale;
    private bool _processesStale;

    // Applied aggregate state. Guarded by _aggregateLock.
    private bool _interactive;
    private bool _processesVisible;

    public CollectorServer(IHelmSession session, CollectorServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(options);
        if (!CollectorPaths.IsValidSocketPath(options.SocketPath, out var problem))
        {
            throw new ArgumentException(problem, nameof(options));
        }

        _session = session;
        _options = options;
    }

    public string SocketPath => _options.SocketPath;

    /// <summary>Connected clients that completed the handshake.</summary>
    public int ClientCount
    {
        get
        {
            lock (_broadcastLock)
            {
                return _clients.Count;
            }
        }
    }

    /// <summary>Frames skipped for slow clients since the start, over all clients (self-accounting, tests).</summary>
    public long DroppedFrames { get; private set; }

    internal IHelmSession Session => _session;

    /// <summary>Frames encoded since the start (tests: nothing is encoded without a client).</summary>
    internal long EncodedFrames => Interlocked.Read(ref _encodedFrames);

    /// <summary>Process lists encoded since the start.</summary>
    internal long EncodedProcessLists => Interlocked.Read(ref _encodedProcessLists);

    /// <summary>Completed dispatcher rounds.</summary>
    internal long Dispatches => Interlocked.Read(ref _dispatches);

    /// <summary>Connections accepted and not yet through their handshake.</summary>
    internal int PendingHandshakes => Volatile.Read(ref _handshaking);

    internal CollectorServerOptions Options => _options;

    /// <summary>
    /// Binds the socket and starts serving. The caller makes sure no other collector uses the path (see
    /// <see cref="InstanceLock"/>): a leftover socket file from a crashed collector is replaced.
    /// </summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (_listener is not null)
        {
            throw new InvalidOperationException("The server is already running.");
        }

        var path = _options.SocketPath;
        SocketSecurity.PrepareDirectory(path, _options.SystemWide);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(path));
            SocketSecurity.SecureSocketFile(path, _options.SystemWide);
            listener.Listen(16);
        }
        catch
        {
            listener.Dispose();
            throw;
        }

        _listener = listener;
        _session.SampleArrived += OnSample;
        _session.ProcessesUpdated += OnProcesses;
        _session.SettingsChanged += OnSettings;
        _session.AlertChanged += OnAlert;
        _session.IncidentRecorded += OnIncident;

        // No client yet: background sampling until one asks for more.
        _session.SetInteractive(false);
        _session.ProcessesVisible = false;

        _dispatcher = new Thread(Dispatch) { IsBackground = true, Name = "HELM collector dispatch" };
        _dispatcher.Start();
        Interlocked.Or(ref _pending, SampleFlag | ProcessesFlag | SettingsFlag);
        _wake.Set();
        _acceptLoop = AcceptLoopAsync(_stop.Token);
        Log($"listening on {path}");
    }

    /// <summary>Stops listening, disconnects every client and removes the socket file. The session is not disposed.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _session.SampleArrived -= OnSample;
        _session.ProcessesUpdated -= OnProcesses;
        _session.SettingsChanged -= OnSettings;
        _session.AlertChanged -= OnAlert;
        _session.IncidentRecorded -= OnIncident;
        _stop.Cancel();
        _wake.Set();
        _listener?.Dispose();

        ServerClient[] clients;
        lock (_broadcastLock)
        {
            clients = [.. _clients];
            _clients.Clear();
        }

        foreach (var client in clients)
        {
            client.Close();
        }

        try
        {
            _acceptLoop?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // The accept loop ends with the closed listener; its exception is expected.
        }

        _dispatcher?.Join(TimeSpan.FromSeconds(2));
        if (_listener is not null)
        {
            try
            {
                File.Delete(_options.SocketPath);
            }
            catch (IOException)
            {
                // The next collector replaces a leftover socket file.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        _stop.Dispose();
        _wake.Dispose();
    }

    internal void Log(string message) => _options.Log?.Invoke(message);

    // ---- Session events (sampling thread): set a flag, wake the dispatcher, return. -------------------------------

    private void OnSample() => Signal(SampleFlag);

    private void OnProcesses() => Signal(ProcessesFlag);

    private void OnSettings() => Signal(SettingsFlag);

    private void OnAlert(AlertEvent alert)
    {
        _alerts.Enqueue(alert);
        Signal(0);
    }

    private void OnIncident(Incident incident)
    {
        _incidents.Enqueue(incident);
        Signal(0);
    }

    private void Signal(int flag)
    {
        Interlocked.Or(ref _pending, flag);
        if (Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                _wake.Set();
            }
            catch (ObjectDisposedException)
            {
                // Disposed between the check and the set.
            }
        }
    }

    // ---- Dispatcher ----------------------------------------------------------------------------------------------

    private void Dispatch()
    {
        while (!_stop.IsCancellationRequested)
        {
            _wake.WaitOne();
            var flags = Interlocked.Exchange(ref _pending, 0);
            try
            {
                lock (_broadcastLock)
                {
                    // Nobody listening: nothing is encoded. A client that registers gets the current state then.
                    var anyClient = _clients.Count > 0;
                    if ((flags & SettingsFlag) != 0)
                    {
                        // Modules first: a client that reacts to the settings push then already sees the new modules.
                        _modulesMessage = anyClient ? EncodeModules() : null;
                        _settingsMessage = anyClient ? EncodeSettings() : null;
                        if (anyClient)
                        {
                            BroadcastOrdered(_modulesMessage!);
                            BroadcastOrdered(_settingsMessage!);
                        }
                    }

                    while (_alerts.TryDequeue(out var alert))
                    {
                        if (anyClient)
                        {
                            BroadcastOrdered(EncodeAlerts(alert));
                        }
                    }

                    while (_incidents.TryDequeue(out var incident))
                    {
                        if (anyClient)
                        {
                            BroadcastOrdered(EncodeIncidents(incident));
                        }
                    }

                    if ((flags & SampleFlag) != 0)
                    {
                        DispatchSample();
                    }

                    if ((flags & ProcessesFlag) != 0)
                    {
                        DispatchProcesses();
                    }
                }

                Interlocked.Increment(ref _dispatches);
            }
#pragma warning disable CA1031 // The dispatcher must survive a failing session call; the next event retries.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                Log($"dispatch failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    /// <summary>Caller holds the broadcast lock.</summary>
    private void DispatchSample()
    {
        if (_clients.Count == 0)
        {
            // The background collector with no window: no copy of the values, no encoding, per tick.
            _sampleStale = true;
            return;
        }

        if (EncodeSample(broadcastCatalog: true))
        {
            foreach (var client in _clients)
            {
                client.Queue.SetFrame(_frameMessage!);
            }
        }
    }

    /// <summary>
    /// Encodes the latest frame (and the catalog when it changed). Caller holds the broadcast lock. False before the
    /// first sample.
    /// </summary>
    private bool EncodeSample(bool broadcastCatalog)
    {
        var latest = _session.Latest;
        if (latest.Sequence == 0)
        {
            return false;
        }

        if (!ReferenceEquals(latest.Catalog, _lastCatalog))
        {
            _lastCatalog = latest.Catalog;
            _writer.Start(MessageType.Catalog);
            MessageCodec.Write(_writer, latest.Catalog);
            _catalogMessage = _writer.ToArray();
            if (broadcastCatalog)
            {
                BroadcastOrdered(_catalogMessage);
            }
        }

        _writer.Start(MessageType.Frame);
        MessageCodec.WriteFrame(_writer, latest.Catalog.Version, latest.Sequence, latest.Time, latest.Values);
        _frameMessage = _writer.ToArray();
        _sampleStale = false;
        Interlocked.Increment(ref _encodedFrames);
        return true;
    }

    /// <summary>Caller holds the broadcast lock.</summary>
    private void DispatchProcesses()
    {
        if (!_clients.Exists(static c => c.SubscribesProcesses))
        {
            // Hundreds of processes with command lines: only encoded for a client that wants them.
            _processesStale = true;
            return;
        }

        if (EncodeProcesses())
        {
            foreach (var client in _clients)
            {
                if (client.SubscribesProcesses)
                {
                    client.Queue.SetProcesses(_processesMessage!);
                }
            }
        }
    }

    /// <summary>Encodes the latest process list. Caller holds the broadcast lock. False before the first list.</summary>
    private bool EncodeProcesses()
    {
        var processes = _session.Processes;
        if (processes.Time == DateTimeOffset.MinValue)
        {
            return false;
        }

        _writer.Start(MessageType.Processes);
        MessageCodec.Write(_writer, processes);
        _processesMessage = _writer.ToArray();
        _processesStale = false;
        Interlocked.Increment(ref _encodedProcessLists);
        return true;
    }

    private void BroadcastOrdered(byte[] message)
    {
        foreach (var client in _clients)
        {
            if (!client.Queue.EnqueueOrdered(message))
            {
                Log($"{client.Name}: too far behind, disconnecting");
                client.Close();
            }
        }
    }

    private byte[] EncodeModules()
    {
        _writer.Start(MessageType.Modules);
        MessageCodec.Write(_writer, _session.Modules);
        return _writer.ToArray();
    }

    private byte[] EncodeSettings()
    {
        _writer.Start(MessageType.Settings);
        MessageCodec.WriteSettings(_writer, SettingsText.Format(_session.Settings));
        return _writer.ToArray();
    }

    private byte[] EncodeAlerts(AlertEvent? changed)
    {
        _writer.Start(MessageType.Alerts);
        MessageCodec.Write(_writer, new AlertsMessage(changed, _session.Alerts));
        return _writer.ToArray();
    }

    private byte[] EncodeIncidents(Incident? changed)
    {
        _writer.Start(MessageType.Incidents);
        MessageCodec.Write(_writer, new IncidentsMessage(changed, _session.Incidents));
        return _writer.ToArray();
    }

    // ---- Clients -------------------------------------------------------------------------------------------------

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            Socket socket;
            try
            {
                socket = await _listener!.AcceptAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                Log($"accept failed: {ex.Message}");
                await Task.Delay(100, CancellationToken.None).ConfigureAwait(false);
                continue;
            }

            if (Interlocked.Increment(ref _handshaking) > _options.MaxPendingHandshakes)
            {
                // Connections that do not say hello must not pile up; a real client retries.
                Interlocked.Decrement(ref _handshaking);
                socket.Dispose();
                continue;
            }

            var client = new ServerClient(this, socket);
            _ = client.RunAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Adds a client after its handshake and queues the current state for it, under the broadcast lock so nothing
    /// the dispatcher sends meanwhile is missed or arrives out of order.
    /// </summary>
    /// <returns>False when the server is full or stopping.</returns>
    internal bool Register(ServerClient client, byte[] welcome)
    {
        lock (_broadcastLock)
        {
            if (_disposed != 0 || _clients.Count >= _options.MaxClients)
            {
                return false;
            }

            // State that nobody wanted while no client listened is encoded now, once.
            if (_sampleStale || _frameMessage is null)
            {
                EncodeSample(broadcastCatalog: false);
            }

            if (client.SubscribesProcesses && (_processesStale || _processesMessage is null))
            {
                EncodeProcesses();
            }

            var queue = client.Queue;
            queue.EnqueueOrdered(welcome);
            queue.EnqueueOrdered(_modulesMessage ??= EncodeModules());
            queue.EnqueueOrdered(_settingsMessage ??= EncodeSettings());
            // Before the alerts: a client takes everything up to the alerts as its initial state.
            queue.EnqueueOrdered(EncodeIncidents(null));
            queue.EnqueueOrdered(EncodeAlerts(null));
            if (_catalogMessage is not null)
            {
                queue.EnqueueOrdered(_catalogMessage);
                if (_frameMessage is not null)
                {
                    queue.SetFrame(_frameMessage);
                }
            }

            if (client.SubscribesProcesses && _processesMessage is not null)
            {
                queue.SetProcesses(_processesMessage);
            }

            _clients.Add(client);
        }

        Log($"{client.Name}: connected ({ClientCount} client(s))");
        return true;
    }

    /// <summary>A connection finished its handshake (registered or not).</summary>
    internal void HandshakeEnded() => Interlocked.Decrement(ref _handshaking);

    internal void Unregister(ServerClient client)
    {
        bool removed;
        lock (_broadcastLock)
        {
            removed = _clients.Remove(client);
            DroppedFrames += client.Queue.DroppedFrames;
        }

        if (removed)
        {
            Log($"{client.Name}: disconnected ({ClientCount} client(s))");
            UpdateAggregates();
        }
    }

    /// <summary>Interactive while any client is; processes at the fast interval while any client shows them.</summary>
    internal void UpdateAggregates()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        // One lock around compute and apply, so two clients that change at once cannot apply their results in the
        // wrong order.
        lock (_aggregateLock)
        {
            bool interactive, visible;
            lock (_broadcastLock)
            {
                interactive = _clients.Exists(static c => c.Interactive);
                visible = _clients.Exists(static c => c.ProcessesVisible);
            }

            try
            {
                if (interactive != _interactive)
                {
                    _session.SetInteractive(interactive);
                    _interactive = interactive;
                }

                if (visible != _processesVisible)
                {
                    _session.ProcessesVisible = visible;
                    _processesVisible = visible;
                }
            }
            catch (ObjectDisposedException)
            {
                // The session is shutting down.
            }
        }
    }
}
