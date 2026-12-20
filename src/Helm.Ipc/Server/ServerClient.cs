using System.Buffers;
using System.Net.Sockets;
using Helm.Core.Diagnosis;
using Helm.Core.History;
using Helm.Core.Network;
using Helm.Core.Processes;
using Helm.Ipc.Protocol;
using Helm.Ipc.Security;
using Helm.Ipc.Transport;
using Helm.Runtime;

namespace Helm.Ipc.Server;

/// <summary>
/// One connected client: handshake, a request loop that answers on the client's own queue, and a writer loop.
/// Anything malformed closes this connection only; the collector keeps running.
/// </summary>
internal sealed class ServerClient
{
    /// <summary>
    /// Slow requests (socket lists, firewall reads and changes, which may wait for an elevation prompt) answered on
    /// the thread pool at the same time, per client. More are refused with <see cref="IpcErrorCode.Busy"/>.
    /// </summary>
    internal const int MaxSlowRequests = 4;

    private readonly CollectorServer _server;
    private readonly Socket _socket;
    private readonly MessageWriter _writer = new(1024);
    private readonly Dictionary<uint, IDisposable> _sensorRequests = [];
    private PeerIdentity? _peer;
    private string? _peerProblem;
    private long _lastMark;
    private int _marks;
    private int _closed;
    private int _slowRequests;

    public ServerClient(CollectorServer server, Socket socket)
    {
        _server = server;
        _socket = socket;
        Queue = new SendQueue(server.Options.MaxQueuedBytesPerClient);
    }

    /// <summary>
    /// Whether this client may act as an administrator: always for a user collector (only its user can connect);
    /// for a system collector only an elevated administrator or SYSTEM (Windows) or root (Unix), from the
    /// connection's peer credentials. Unknown credentials are not trusted.
    /// </summary>
    internal bool IsAuthorized => !_server.Options.SystemWide || _peer is { IsAdministrator: true };

    /// <summary>Read-only: may not change the collector, so its marks are rate-limited.</summary>
    private bool IsReadOnly => !_server.Options.AcceptChanges || !IsAuthorized;

    public SendQueue Queue { get; }

    public string Name { get; private set; } = "client";

    public bool SubscribesProcesses { get; private set; }

    public bool Interactive { get; private set; }

    public bool ProcessesVisible { get; private set; }

    private IHelmSession Session => _server.Session;

    public async Task RunAsync(CancellationToken stopping)
    {
        var registered = false;
        Task? writer = null;
        try
        {
            // Only a small hello before the handshake: an unauthenticated connection cannot make the collector hold
            // a large buffer.
            var reader = new FrameReader(_socket, IpcProtocol.MaxHelloBytes);
            bool handshaken;
            try
            {
                handshaken = await HandshakeAsync(reader, stopping).ConfigureAwait(false);
            }
            finally
            {
                _server.HandshakeEnded();
            }

            if (!handshaken)
            {
                return;
            }

            registered = true;
            reader.MaxMessageBytes = IpcProtocol.MaxClientMessageBytes;
            writer = WriteLoopAsync(stopping);
            while (!stopping.IsCancellationRequested)
            {
                var message = await reader.ReadAsync(stopping).ConfigureAwait(false);
                Handle(message);
            }
        }
        catch (ProtocolException ex)
        {
            _server.Log($"{Name}: protocol error, disconnecting: {ex.Message}");
        }
        catch (Exception ex) when (ex is EndOfStreamException or SocketException or OperationCanceledException or
            ObjectDisposedException or IOException)
        {
            // Disconnected or stopping.
        }
#pragma warning disable CA1031 // A bug in one connection must never take the collector down.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _server.Log($"{Name}: unexpected error, disconnecting: {ex}");
        }
        finally
        {
            Close();
            if (writer is not null)
            {
                try
                {
                    await writer.ConfigureAwait(false);
                }
#pragma warning disable CA1031 // The writer's failure is the disconnect being handled here.
                catch (Exception)
#pragma warning restore CA1031
                {
                }
            }

            ReleaseRequests();
            if (registered)
            {
                _server.Unregister(this);
            }

            Queue.Dispose();
            _socket.Dispose();
        }
    }

    /// <summary>Closes the connection; the loops end and clean up. Any thread, idempotent.</summary>
    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        Queue.Close();
        try
        {
            _socket.Shutdown(SocketShutdown.Both);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
        }

        _socket.Close();
    }

    private async Task<bool> HandshakeAsync(FrameReader reader, CancellationToken stopping)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        timeout.CancelAfter(_server.Options.HandshakeTimeout);
        ReceivedMessage first;
        try
        {
            first = await reader.ReadAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
        {
            _server.Log("connection without hello, closed");
            return false;
        }

        if (first.Type != MessageType.Hello)
        {
            await SendDirectAsync(MessageType.Error, 0, new ErrorMessage(IpcErrorCode.Unsupported, "Expected hello."))
                .ConfigureAwait(false);
            return false;
        }

        var hello = Decode(first.Payload.Span);
        Name = string.IsNullOrWhiteSpace(hello.ClientName) ? "client" : Truncate(hello.ClientName, 80);
        if (_server.Options.SystemWide)
        {
            // Who is connecting decides what it may do through a collector that may run elevated.
            _peer = PeerCredentials.TryGet(_socket, out _peerProblem);
            _server.Log($"{Name}: peer {(_peer?.ToString() ?? "unknown (" + _peerProblem + ")")}");
        }

        SubscribesProcesses = hello.Flags.HasFlag(HelloOptions.SubscribeProcesses);
        var version = Math.Min(hello.MaxVersion, IpcProtocol.MaxVersion);
        if (version < hello.MinVersion || version < IpcProtocol.MinVersion)
        {
            await SendDirectAsync(MessageType.Error, first.CorrelationId, new ErrorMessage(IpcErrorCode.VersionMismatch,
                $"The collector speaks protocol {IpcProtocol.MinVersion}–{IpcProtocol.MaxVersion}, the client " +
                $"{hello.MinVersion}–{hello.MaxVersion}.")).ConfigureAwait(false);
            return false;
        }

        _writer.Start(MessageType.Welcome, first.CorrelationId);
        MessageCodec.Write(_writer, CreateWelcome((ushort)version));
        if (!_server.Register(this, _writer.ToArray()))
        {
            await SendDirectAsync(MessageType.Error, first.CorrelationId,
                new ErrorMessage(IpcErrorCode.Busy, "The collector has too many clients.")).ConfigureAwait(false);
            return false;
        }

        return true;

        static HelloMessage Decode(ReadOnlySpan<byte> payload)
        {
            var r = new MessageReader(payload);
            return MessageCodec.ReadHello(ref r);
        }
    }

    private WelcomeMessage CreateWelcome(ushort version)
    {
        var host = Session.Host is { } h ? new RemoteHostInfo(h.HostName, h.OsName, h.OsVersion, h.BootTime) : null;
        var capabilities = CollectorCapabilities.None;
        if (_server.Options.AcceptChanges && Session.CanControlServices && IsAuthorized)
        {
            capabilities |= CollectorCapabilities.ServiceControl;
        }

        if (_server.Options.AcceptChanges && _server.Options.RestartRequested is not null)
        {
            capabilities |= CollectorCapabilities.Restart;
        }

        return new WelcomeMessage(version, Environment.IsPrivilegedProcess, _server.Options.Role, Environment.ProcessId,
            Session.PlatformName, host, [.. Session.History.Tiers], Session.ProcessControl is not null,
            _server.Options.AcceptChanges, capabilities);
    }

    private async Task WriteLoopAsync(CancellationToken stopping)
    {
        try
        {
            while (await Queue.TakeAsync(stopping).ConfigureAwait(false) is { } message)
            {
                var sent = 0;
                while (sent < message.Length)
                {
                    sent += await _socket.SendAsync(message.AsMemory(sent), SocketFlags.None, stopping).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            // A failed send ends the reader too.
            Close();
        }
    }

    /// <summary>Sends without the queue, before the client is registered (errors during the handshake).</summary>
    private async Task SendDirectAsync(MessageType type, uint id, ErrorMessage error)
    {
        _writer.Start(type, id);
        MessageCodec.Write(_writer, error);
        try
        {
            await _socket.SendAsync(_writer.ToArray(), SocketFlags.None).ConfigureAwait(false);
        }
        catch (SocketException)
        {
            // The client is gone already.
        }
    }

    // ---- Requests ------------------------------------------------------------------------------------------------

    private void Handle(in ReceivedMessage message)
    {
        var reader = new MessageReader(message.Payload.Span);
        var id = message.CorrelationId;
        try
        {
            switch (message.Type)
            {
                case MessageType.SetInteractive:
                    Interactive = MessageCodec.ReadFlag(ref reader);
                    _server.UpdateAggregates();
                    return;
                case MessageType.SetProcessesVisible:
                    ProcessesVisible = MessageCodec.ReadFlag(ref reader);
                    _server.UpdateAggregates();
                    return;
                case MessageType.SampleNow:
                    Session.SampleNow();
                    return;
                case MessageType.RequestSensor:
                    RequestSensor(MessageCodec.ReadSensorRequest(ref reader));
                    return;
                case MessageType.ReleaseSensor:
                    ReleaseSensor(MessageCodec.ReadToken(ref reader));
                    return;
            }

            if (id == 0)
            {
                // Not a command, and no reply possible: unknown or misused message.
                throw new ProtocolException($"Message type {(ushort)message.Type} needs a correlation id or is unknown.");
            }

            if (IsSlow(message.Type))
            {
                ReplyLater(message.Type, id, ref reader);
                return;
            }

            var reply = Reply(message.Type, id, ref reader);
            if (!Queue.EnqueueOrdered(reply))
            {
                Close();
            }
        }
        catch (ArgumentException ex)
        {
            // A domain type rejected a decoded value (an empty id): the message was malformed.
            throw new ProtocolException(ex.Message, ex);
        }
    }

    /// <summary>Answers one request. Session failures become an error reply; malformed payloads throw.</summary>
    private byte[] Reply(MessageType type, uint id, ref MessageReader reader)
    {
        try
        {
            if (!_server.Options.AcceptChanges && type is MessageType.ApplyModules or MessageType.ApplySettings or
                    MessageType.TerminateProcess or MessageType.SetProcessPriority or MessageType.ControlService or
                    MessageType.RestartCollector)
            {
                return RefuseChange(type, id, ref reader);
            }

            _writer.Start(IpcProtocol.ReplyTo(type), id);
            switch (type)
            {
                case MessageType.HistoryRead:
                    var entries = MessageCodec.ReadHistoryRequest(ref reader);
                    if (TooManyPoints(entries) is { } tooManyPoints)
                    {
                        // Well-formed but too large for one reply: refused, the connection stays.
                        return Error(id, IpcErrorCode.Unsupported, tooManyPoints);
                    }

                    WriteHistory(entries);
                    break;
                case MessageType.HistoryRange:
                    MessageCodec.Write(_writer, new HistoryRangeResult(Session.History.GetRange(MessageCodec.ReadSensor(ref reader))));
                    break;
                case MessageType.ProcessTop:
                    var top = MessageCodec.ReadProcessTopRequest(ref reader);
                    MessageCodec.Write(_writer, Session.ProcessHistory.GetTop(top.Moment, top.Count));
                    break;
                case MessageType.ProcessHistoryRead:
                    var processRead = MessageCodec.ReadProcessHistoryRequest(ref reader);
                    if (processRead.MaxPoints > IpcProtocol.MaxHistoryPointsPerRequest)
                    {
                        return Error(id, IpcErrorCode.Unsupported, string.Create(CultureInfo.InvariantCulture,
                            $"The process history request asks for {processRead.MaxPoints} points; at most {IpcProtocol.MaxHistoryPointsPerRequest} per request."));
                    }

                    WriteProcessHistory(processRead);
                    break;
                case MessageType.ProviderStatuses:
                    MessageCodec.Write(_writer, Session.GetProviderStatuses());
                    break;
                case MessageType.Statistics:
                    MessageCodec.Write(_writer, Session.GetStatistics());
                    break;
                case MessageType.Diagnostics:
                    _writer.WriteStrings(Session.Diagnostics.ToArray());
                    break;
                case MessageType.ResourceUsage:
                    MessageCodec.Write(_writer, Session.GetResourceUsage());
                    break;
                case MessageType.Modules:
                    MessageCodec.Write(_writer, Session.Modules);
                    break;
                case MessageType.Settings:
                    MessageCodec.WriteSettings(_writer, SettingsText.Format(Session.Settings));
                    break;
                case MessageType.Alerts:
                    MessageCodec.Write(_writer, new AlertsMessage(null, Session.Alerts));
                    break;
                case MessageType.ApplyModules:
                    MessageCodec.Write(_writer, Session.ApplyModules(MessageCodec.ReadModuleSwitches(ref reader)));
                    break;
                case MessageType.ApplySettings:
                    MessageCodec.Write(_writer, ApplySettings(MessageCodec.ReadSettings(ref reader)));
                    break;
                case MessageType.TerminateProcess:
                case MessageType.SetProcessPriority:
                    MessageCodec.Write(_writer, ProcessAction(type, MessageCodec.ReadProcessAction(ref reader)));
                    break;
                case MessageType.Incidents:
                    MessageCodec.Write(_writer, new IncidentsMessage(null, Session.Incidents));
                    break;
                case MessageType.MarkSlowNow:
                    if (RefuseMark() is { } tooMany)
                    {
                        return Error(id, IpcErrorCode.Refused, tooMany);
                    }

                    MessageCodec.WriteOptionalIncident(_writer, Session.MarkSlowNow());
                    break;
                case MessageType.Services:
                    var services = Session.GetServices();
                    if (services is null && Session.ServicesUnavailableReason is { } unavailable)
                    {
                        // The platform can list services but the service manager failed: its message, not "none".
                        return Error(id, IpcErrorCode.Failed, unavailable);
                    }

                    MessageCodec.Write(_writer, services);
                    break;
                case MessageType.StartupItems:
                    MessageCodec.Write(_writer, Session.GetStartupItems());
                    break;
                case MessageType.UserSessions:
                    MessageCodec.Write(_writer, Session.GetUserSessions());
                    break;
                case MessageType.ControlService:
                    MessageCodec.Write(_writer, ControlService(MessageCodec.ReadServiceControl(ref reader)));
                    break;
                case MessageType.RestartCollector:
                    MessageCodec.Write(_writer, RequestRestart());
                    break;
                case MessageType.NetworkActivityInfo:
                    var activity = Session.NetworkActivity;
                    MessageCodec.Write(_writer, new NetworkActivityInfoMessage(activity.MeasuresTraffic,
                        activity is NetworkActivityRecorder recorder ? recorder.Tiers : []));
                    break;
                case MessageType.NetworkApps:
                    MessageCodec.Write(_writer, Session.NetworkActivity.GetApps(MessageCodec.ReadTime(ref reader)));
                    break;
                case MessageType.ConnectionLog:
                    var log = MessageCodec.ReadConnectionLogRequest(ref reader);
                    MessageCodec.Write(_writer, Session.NetworkActivity.GetConnectionLog(log.Since, log.AppKey));
                    break;
                case MessageType.NetworkTrafficRead:
                    var trafficEntries = MessageCodec.ReadHistoryRequest(ref reader);
                    if (TooManyPoints(trafficEntries) is { } tooManyTraffic)
                    {
                        return Error(id, IpcErrorCode.Unsupported, tooManyTraffic);
                    }

                    WriteTraffic(_writer, trafficEntries);
                    break;
                case MessageType.Firewall:
                    MessageCodec.Write(_writer, FirewallForClient());
                    break;
                default:
                    return Error(id, IpcErrorCode.Unsupported, $"Unknown request type {(ushort)type}.");
            }

            return _writer.ToArray();
        }
        catch (Exception ex) when (ex is not ProtocolException and not ArgumentException)
        {
            _server.Log($"{Name}: request {type} failed: {ex.GetType().Name}: {ex.Message}");
            return Error(id, IpcErrorCode.Failed, ex.Message);
        }
    }

    private byte[] RefuseChange(MessageType type, uint id, ref MessageReader reader)
    {
        const string why = "This collector runs as a system service and does not accept changes from clients.";
        _writer.Start(IpcProtocol.ReplyTo(type), id);
        switch (type)
        {
            case MessageType.ApplyModules:
                MessageCodec.ReadModuleSwitches(ref reader);
                MessageCodec.Write(_writer, new ModuleApplyResult(false, [why]));
                break;
            case MessageType.ApplySettings:
                MessageCodec.ReadSettings(ref reader);
                MessageCodec.Write(_writer, new SettingsApplyResult(
                    [why + " Edit " + CollectorPaths.SystemSettingsFile + " as administrator."], []));
                break;
            case MessageType.ControlService:
                MessageCodec.ReadServiceControl(ref reader);
                MessageCodec.Write(_writer, new ProcessActionResult(false, why));
                break;
            case MessageType.RestartCollector:
                MessageCodec.Write(_writer, new ProcessActionResult(false, why));
                break;
            default:
                MessageCodec.ReadProcessAction(ref reader);
                MessageCodec.Write(_writer, new ProcessActionResult(false, why));
                break;
        }

        return _writer.ToArray();
    }

    private void WriteHistory(HistoryReadEntry[] entries)
    {
        var history = Session.History;
        var largest = 0;
        foreach (var entry in entries)
        {
            largest = Math.Max(largest, entry.MaxPoints);
        }

        var buffer = ArrayPool<HistoryPoint>.Shared.Rent(Math.Max(1, largest));
        try
        {
            _writer.WriteCount(entries.Length);
            foreach (var entry in entries)
            {
                var contains = history.Contains(entry.Sensor);
                var count = contains && entry.MaxPoints > 0
                    ? history.Read(entry.Sensor, entry.Oldest, entry.Newest, entry.Resolution, buffer.AsSpan(0, entry.MaxPoints))
                    : 0;
                _writer.WriteBool(contains);
                MessageCodec.WritePoints(_writer, buffer.AsSpan(0, count));
            }
        }
        finally
        {
            ArrayPool<HistoryPoint>.Shared.Return(buffer);
        }
    }

    /// <summary>Why a history batch is too large for one reply, or null.</summary>
    private static string? TooManyPoints(HistoryReadEntry[] entries)
    {
        long points = 0;
        foreach (var entry in entries)
        {
            points += entry.MaxPoints;
        }

        return points > IpcProtocol.MaxHistoryPointsPerRequest
            ? string.Create(CultureInfo.InvariantCulture,
                $"The history request asks for {points} points; at most {IpcProtocol.MaxHistoryPointsPerRequest} per request.")
            : null;
    }

    /// <summary>
    /// Traffic reads, answered like <see cref="WriteHistory"/>. An application has history when a read returns
    /// buckets (gaps included): the store returns none only for an id it does not keep.
    /// </summary>
    private void WriteTraffic(MessageWriter writer, HistoryReadEntry[] entries)
    {
        var activity = Session.NetworkActivity;
        var largest = 1;
        foreach (var entry in entries)
        {
            largest = Math.Max(largest, entry.MaxPoints);
        }

        var buffer = ArrayPool<HistoryPoint>.Shared.Rent(largest);
        try
        {
            writer.WriteCount(entries.Length);
            foreach (var entry in entries)
            {
                var count = MessageCodec.TryParseTrafficId(entry.Sensor.Value, out var app, out var direction)
                    ? activity.ReadTraffic(app, direction, entry.Oldest, entry.Newest, entry.Resolution,
                        buffer.AsSpan(0, Math.Max(1, entry.MaxPoints)))
                    : 0;
                writer.WriteBool(count > 0);
                MessageCodec.WritePoints(writer, buffer.AsSpan(0, Math.Min(count, entry.MaxPoints)));
            }
        }
        finally
        {
            ArrayPool<HistoryPoint>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// The firewall as this client may use it: a client that may not change the collector (a read-only system
    /// service, a system service without administrator rights, or a client that is not an elevated administrator)
    /// sees <c>can modify</c> false and why.
    /// </summary>
    private FirewallInfo? FirewallForClient()
    {
        var info = Session.GetFirewall();
        return info is { CanModify: true } && FirewallRefusal() is { } why
            ? info with { CanModify = false, Notes = [.. info.Notes, why] }
            : info;
    }

    /// <summary>Why this client may not change the firewall through this collector, or null when it may.</summary>
    private string? FirewallRefusal()
    {
        if (!_server.Options.AcceptChanges)
        {
            return "This collector runs as a system service and does not accept changes from clients.";
        }

        if (_server.Options.SystemWide && !_server.Options.IsPrivileged)
        {
            // The platform would ask for elevation, and a service has no desktop to show that prompt on.
            return "This collector runs as a system service without administrator rights" +
                (OperatingSystem.IsWindows() ? " (for example as LocalService)" : "") +
                ": it cannot change the firewall. Change it from HELM without the service, or run the service as " +
                (OperatingSystem.IsWindows() ? "LocalSystem." : "root.");
        }

        if (IsAuthorized)
        {
            return null;
        }

        return "This collector runs as a system service: only an elevated administrator " +
            (OperatingSystem.IsWindows() ? "" : "(root) ") + "may change the firewall through it." +
            (_peer is null ? $" The client's identity could not be checked ({_peerProblem})." : "");
    }

    private static bool IsSlow(MessageType type) => type is MessageType.Connections or MessageType.FirewallRules or
        MessageType.BlockedConnections or MessageType.BlockProgram or MessageType.RemoveFirewallRule;

    /// <summary>
    /// Decodes a slow request now (a malformed one closes the connection like any other) and answers it on the
    /// thread pool, so the client's other requests are not held up behind it. Replies may then come out of order;
    /// clients match them by correlation id.
    /// </summary>
    private void ReplyLater(MessageType type, uint id, ref MessageReader reader)
    {
        Action<MessageWriter> answer;
        switch (type)
        {
            case MessageType.Connections:
                answer = w =>
                {
                    MessageCodec.Write(w, Session.GetConnections());
                };
                break;
            case MessageType.FirewallRules:
                answer = w =>
                {
                    MessageCodec.Write(w, Session.GetFirewallRules());
                };
                break;
            case MessageType.BlockedConnections:
                var since = MessageCodec.ReadTime(ref reader);
                answer = w =>
                {
                    MessageCodec.Write(w, Session.GetBlockedConnections(since));
                };
                break;
            case MessageType.BlockProgram:
                var block = MessageCodec.ReadBlockProgram(ref reader);
                answer = w =>
                {
                    MessageCodec.Write(w, ChangeFirewall($"block {block.Direction} {block.Program}", (out string? failure) =>
                        Session.TryBlockProgram(block.Program, block.Direction, out failure)));
                };
                break;
            default:
                var rule = MessageCodec.ReadId(ref reader);
                answer = w =>
                {
                    MessageCodec.Write(w, ChangeFirewall($"remove firewall rule {rule}", (out string? failure) =>
                        Session.TryRemoveFirewallRule(rule, out failure)));
                };
                break;
        }

        if (Interlocked.Increment(ref _slowRequests) > MaxSlowRequests)
        {
            Interlocked.Decrement(ref _slowRequests);
            EnqueueReply(Error(id, IpcErrorCode.Busy, string.Create(CultureInfo.InvariantCulture,
                $"At most {MaxSlowRequests} slow requests at a time; try again when one is answered.")));
            return;
        }

        _ = Task.Run(() =>
        {
            byte[] reply;
            var writer = new MessageWriter(1024);
            try
            {
                writer.Start(IpcProtocol.ReplyTo(type), id);
                answer(writer);
                reply = writer.ToArray();
            }
#pragma warning disable CA1031 // Runs on the thread pool: any failure becomes an error reply, never a crash.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _server.Log($"{Name}: request {type} failed: {ex.GetType().Name}: {ex.Message}");
                writer.Start(MessageType.Error, id);
                MessageCodec.Write(writer, new ErrorMessage(IpcErrorCode.Failed, ex.Message));
                reply = writer.ToArray();
            }
            finally
            {
                Interlocked.Decrement(ref _slowRequests);
            }

            EnqueueReply(reply);
        });
    }

    private delegate bool FirewallChange(out string? failure);

    /// <summary>A firewall change for this client, refused like service control when it may not make it.</summary>
    private ProcessActionResult ChangeFirewall(string what, FirewallChange change)
    {
        if (FirewallRefusal() is { } why)
        {
            _server.Log($"{Name}: {what}: refused ({_peer?.ToString() ?? "unknown peer"})");
            return new ProcessActionResult(false, why);
        }

        var ok = change(out var failure);
        _server.Log($"{Name}: {what}: {(ok ? "done" : failure)}");
        return new ProcessActionResult(ok, failure);
    }

    private void EnqueueReply(byte[] reply)
    {
        if (!Queue.EnqueueOrdered(reply))
        {
            Close();
        }
    }

    private void WriteProcessHistory(ProcessHistoryReadRequest request)
    {
        var buffer = ArrayPool<HistoryPoint>.Shared.Rent(Math.Max(1, request.MaxPoints));
        try
        {
            var count = Session.ProcessHistory.Read(request.GroupKey, request.Metric, request.Oldest, request.Newest,
                request.Resolution, buffer.AsSpan(0, request.MaxPoints));
            MessageCodec.WritePoints(_writer, buffer.AsSpan(0, count));
        }
        finally
        {
            ArrayPool<HistoryPoint>.Shared.Return(buffer);
        }
    }

    private SettingsApplyResult ApplySettings(string toml)
    {
        var parsed = SettingsText.Parse(toml);
        return parsed.Settings is { } settings ? Session.ApplySettings(settings) : new SettingsApplyResult(parsed.Errors, []);
    }

    private ProcessActionResult ProcessAction(MessageType type, ProcessActionRequest request)
    {
        if (Session.ProcessControl is not { } control)
        {
            return new ProcessActionResult(false, "This platform offers no process actions.");
        }

        string? failure;
        var ok = type == MessageType.TerminateProcess
            ? control.TryTerminate(request.ProcessId, request.StartTimeTicks, out failure)
            : control.TrySetPriority(request.ProcessId, request.StartTimeTicks, request.Priority, out failure);
        _server.Log($"{Name}: {type} pid {request.ProcessId}: {(ok ? "done" : failure)}");
        return new ProcessActionResult(ok, failure);
    }

    private ProcessActionResult ControlService(ServiceControlRequest request)
    {
        if (!IsAuthorized)
        {
            var why = "This collector runs as a system service: only an elevated administrator " +
                (OperatingSystem.IsWindows() ? "" : "(root) ") + "may start or stop services through it." +
                (_peer is null ? $" The client's identity could not be checked ({_peerProblem})." : "");
            _server.Log($"{Name}: {(request.Start ? "start" : "stop")} service {request.Name}: refused ({_peer?.ToString() ?? "unknown peer"})");
            return new ProcessActionResult(false, why);
        }

        var ok = Session.TryControlService(request.Name, request.Start, out var failure);
        _server.Log($"{Name}: {(request.Start ? "start" : "stop")} service {request.Name}: {(ok ? "done" : failure)}");
        return new ProcessActionResult(ok, failure);
    }

    /// <summary>Why a read-only client's mark is refused (too soon, or too many), or null to record it.</summary>
    private string? RefuseMark()
    {
        if (!IsReadOnly)
        {
            return null;
        }

        var options = _server.Options;
        var now = Environment.TickCount64;
        if (_marks >= options.MaxMarksPerClient)
        {
            return string.Create(CultureInfo.InvariantCulture,
                $"This connection already marked {options.MaxMarksPerClient} moments; reconnect to mark more.");
        }

        if (_marks > 0 && now - _lastMark < (long)options.MarkSlowNowInterval.TotalMilliseconds)
        {
            return string.Create(CultureInfo.InvariantCulture,
                $"Marked a moment less than {options.MarkSlowNowInterval.TotalSeconds:0} s ago; try again shortly.");
        }

        _marks++;
        _lastMark = now;
        return null;
    }

    private ProcessActionResult RequestRestart()
    {
        if (_server.Options.RestartRequested is not { } restart)
        {
            return new ProcessActionResult(false, "This collector cannot restart itself; restart it with its service manager.");
        }

        _server.Log($"{Name}: restart requested");
        // After a moment, so this reply is on its way before the server stops and closes the connection.
        _ = Task.Delay(200).ContinueWith(_ => restart(), CancellationToken.None, TaskContinuationOptions.None,
            TaskScheduler.Default);
        return new ProcessActionResult(true, null);
    }

    private byte[] Error(uint id, IpcErrorCode code, string text)
    {
        _writer.Start(MessageType.Error, id);
        MessageCodec.Write(_writer, new ErrorMessage(code, text));
        return _writer.ToArray();
    }

    // ---- Sensor requests -----------------------------------------------------------------------------------------

    private void RequestSensor(SensorRequestMessage request)
    {
        lock (_sensorRequests)
        {
            if (_sensorRequests.Remove(request.Token, out var previous))
            {
                previous.Dispose();
            }
            else if (_sensorRequests.Count >= _server.Options.MaxSensorRequestsPerClient)
            {
                throw new ProtocolException("Too many sensor requests.");
            }

            _sensorRequests[request.Token] = Session.RequestSensor(request.Sensor);
        }
    }

    private void ReleaseSensor(uint token)
    {
        lock (_sensorRequests)
        {
            if (_sensorRequests.Remove(token, out var request))
            {
                request.Dispose();
            }
        }
    }

    private void ReleaseRequests()
    {
        lock (_sensorRequests)
        {
            foreach (var request in _sensorRequests.Values)
            {
                request.Dispose();
            }

            _sensorRequests.Clear();
        }

        Interactive = false;
        ProcessesVisible = false;
    }

    private static string Truncate(string text, int length) => text.Length <= length ? text : text[..length];
}
