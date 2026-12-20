using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using Helm.Core.Network;
using Helm.Core.Platform;
using Helm.Core.Processes;
using Helm.Platform.Linux.Gpu;
using Helm.Platform.Linux.Network;
using Helm.Platform.Linux.Processes;
using Helm.Platform.Linux.Tests.Sources;
using Xunit.Abstractions;

namespace Helm.Platform.Linux.Tests.Network;

/// <summary>
/// sock_diag, descriptor tables and DRM fdinfo of the machine (or container) the tests run on: the test opens its own
/// TCP listener and client, so it knows exactly which sockets, owner and byte counts must be found.
/// </summary>
[SupportedOSPlatform("linux")]
[Collection(MeasurementGroup.Name)]
public sealed class LinuxActivityLiveTests(ITestOutputHelper output)
{
    private static readonly LinuxPlatformOptions Live = new();

    [LinuxFact]
    public void Sock_diag_lists_our_listener_and_both_ends_with_owner_and_byte_counts()
    {
        using var pair = LoopbackPair.Open();
        pair.Send(12345, 4321);
        using var index = ProcessDescriptorIndex.TryCreate(Live)!;
        using var table = new LinuxSocketTable(Live.ProcRoot);
        Assert.True(table.UsesNetlink, $"netlink errno {table.NetlinkError}");
        using var source = new LinuxConnectionSource(table, index);

        var watch = Stopwatch.StartNew();
        var connections = source.GetConnections();
        var first = watch.Elapsed;
        watch.Restart();
        connections = source.GetConnections();
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{connections.Count} connections; first call {first.TotalMilliseconds:0.00} ms, second {watch.Elapsed.TotalMilliseconds:0.00} ms; {index.Processes.Count} processes, {index.ScanCount} scans"));

        var listener = connections.Single(c => c.State == ConnectionState.Listen && c.Local.Port == pair.Port);
        Assert.Equal(Environment.ProcessId, listener.ProcessId);
        Assert.Null(listener.Remote);

        var client = connections.Single(c => c.Local.Port == pair.ClientPort && c.Remote?.Port == pair.Port);
        Assert.Equal(Environment.ProcessId, client.ProcessId);
        Assert.Equal(ConnectionState.Established, client.State);
        Assert.Equal(IPAddress.Loopback, client.Local.Address);
        Assert.Equal(12345UL, client.SentBytes);
        Assert.Equal(4321UL, client.ReceivedBytes);

        var server = connections.Single(c => c.Local.Port == pair.Port && c.Remote?.Port == pair.ClientPort);
        Assert.Equal(Environment.ProcessId, server.ProcessId);
        Assert.Equal(4321UL, server.SentBytes);
        Assert.Equal(12345UL, server.ReceivedBytes);
    }

    [LinuxFact]
    public void Proc_net_fallback_lists_the_same_sockets_without_counters()
    {
        using var pair = LoopbackPair.Open();
        using var index = ProcessDescriptorIndex.TryCreate(Live)!;
        using var source = new LinuxConnectionSource(new LinuxSocketTable(Live.ProcRoot, useNetlink: false), index);

        var connections = source.GetConnections();

        var client = connections.Single(c => c.Local.Port == pair.ClientPort && c.Remote?.Port == pair.Port);
        Assert.Equal(Environment.ProcessId, client.ProcessId);
        Assert.Null(client.SentBytes);
        Assert.Equal(Environment.ProcessId,
            connections.Single(c => c.State == ConnectionState.Listen && c.Local.Port == pair.Port).ProcessId);
    }

    [LinuxFact]
    public void Udp_sockets_are_listed_as_bound()
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
        using var index = ProcessDescriptorIndex.TryCreate(Live)!;
        using var source = new LinuxConnectionSource(new LinuxSocketTable(Live.ProcRoot), index);

        var socket = source.GetConnections().Single(c => c.Protocol == TransportProtocol.Udp && c.Local.Port == port);

        Assert.Equal(ConnectionState.Bound, socket.State);
        Assert.Null(socket.Remote);
        Assert.Equal(Environment.ProcessId, socket.ProcessId);
    }

    [LinuxFact]
    public void Process_traffic_grows_by_what_we_send_and_reading_it_does_not_allocate()
    {
        using var pair = LoopbackPair.Open();
        pair.Send(1000, 1000);
        using var index = ProcessDescriptorIndex.TryCreate(Live)!;
        using var source = new LinuxProcessNetworkSource(new LinuxSocketTable(Live.ProcRoot), index);
        var metrics = new Dictionary<int, ProcessMetrics>();
        Assert.True(source.Read(metrics));
        var before = metrics[Environment.ProcessId];

        pair.Send(100_000, 50_000);
        var watch = Stopwatch.StartNew();
        Assert.True(source.Read(metrics));
        var elapsed = watch.Elapsed;
        var after = metrics[Environment.ProcessId];

        // Both ends are ours: we sent 150 000 and received 150 000. The test host's own connection to the runner
        // may add a little.
        var sent = after.NetworkSentBytes - before.NetworkSentBytes;
        var received = after.NetworkReceivedBytes - before.NetworkReceivedBytes;
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"sent {sent} received {received}; read {elapsed.TotalMilliseconds:0.000} ms, {metrics.Count} processes"));
        Assert.InRange(sent, 150_000UL, 150_000UL + (256 << 10));
        Assert.InRange(received, 150_000UL, 150_000UL + (256 << 10));

        var allocated = Allocations.Measure(() => source.Read(metrics), iterations: 50);
        watch.Restart();
        for (var i = 0; i < 50; i++)
        {
            source.Read(metrics);
        }

        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"steady read {watch.Elapsed.TotalMilliseconds / 50:0.000} ms, allocated {allocated} bytes in 50 reads"));
        Assert.Equal(0, allocated);
    }

    [LinuxFact]
    public void Descriptor_index_finds_our_sockets_and_measures_a_full_scan()
    {
        using var pair = LoopbackPair.Open();
        using var index = ProcessDescriptorIndex.TryCreate(Live)!;
        lock (index.SyncRoot)
        {
            index.Refresh();
            var scans = index.ScanCount;
            var watch = Stopwatch.StartNew();
            index.RescanAll();
            var full = watch.Elapsed;
            var self = index.Processes[Environment.ProcessId];
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"full rescan of {index.ScanCount - scans} processes: {full.TotalMilliseconds:0.000} ms; own sockets {self.Sockets.Count}; privileged {index.IsPrivileged}; netns {index.OwnNetworkNamespace}"));

            Assert.True(self.Readable);
            Assert.True(self.Sockets.Count >= 3);
            Assert.NotEqual(0UL, index.OwnNetworkNamespace);
            Assert.Equal(index.OwnNetworkNamespace, self.NetworkNamespace);
            Assert.Empty(self.GpuDescriptors);

            // Steady state: listing, counting and rescanning changed tables allocate nothing.
            Assert.True(index.CountsDescriptors is not false || Environment.OSVersion.Version.Major < 6);
            var allocated = Allocations.Measure(() =>
            {
                index.Refresh();
                index.RescanChanged();
            });
            Assert.Equal(0, allocated);
        }
    }

    [LinuxFact]
    public void Gpu_source_reports_zero_for_us_without_a_gpu_descriptor()
    {
        using var index = ProcessDescriptorIndex.TryCreate(Live)!;
        using var source = new LinuxProcessGpuSource(index);
        var metrics = new Dictionary<int, ProcessMetrics>();

        var watch = Stopwatch.StartNew();
        Assert.True(source.Read(metrics));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"first GPU read {watch.Elapsed.TotalMilliseconds:0.000} ms, {metrics.Count} processes"));

        // The test host opens no /dev/dri device (and the container has none).
        Assert.Equal(0, metrics[Environment.ProcessId].GpuPercent);
        Assert.Equal(0, Allocations.Measure(() => source.Read(metrics), iterations: 50));
    }

    [LinuxFact]
    public void Extended_counters_of_this_process_are_plausible()
    {
        using var source = LinuxProcessSource.TryCreate(Live)!;
        // Handle counts need Linux 6.2+ (the container runs the WSL2 6.18 kernel).
        Assert.Equal(ProcessFields.PeakWorkingSet | ProcessFields.HandleCount, source.ExpensiveFields);
        source.EnabledExpensiveFields = source.ExpensiveFields;
        var processes = new List<ProcessCounters>();

        Assert.True(source.Read(processes));

        var self = processes.Single(p => p.ProcessId == Environment.ProcessId);
        Assert.Equal(ProcessFields.None, self.Missing);
        Assert.Equal(ProcessStatus.Running, self.Status);
        Assert.True(self.PageFaults > 1000);
        Assert.True(self.CommitBytes > self.WorkingSetBytes);
        Assert.True(self.PeakWorkingSetBytes >= self.WorkingSetBytes);
        Assert.True(self.IoReadOperations > 0);
        Assert.True(self.SessionId > 0);
        Assert.InRange(self.BasePriority, -20, 19);
        Assert.InRange(self.HandleCount, 10, 100_000);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"handles {self.HandleCount}, faults {self.PageFaults}, peak {self.PeakWorkingSetBytes >> 20} MiB, session {self.SessionId}"));
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 20; i++)
        {
            source.Read(processes);
        }

        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"read with every expensive field: {watch.Elapsed.TotalMilliseconds / 20:0.000} ms for {processes.Count} processes"));

        var allocated = Allocations.Measure(() => source.Read(processes), iterations: 20);
        Assert.Equal(0, allocated);
    }

    [LinuxFact]
    public void Registration_adds_metric_sources_connections_and_explains_the_firewall()
    {
        using var services = PlatformBuilder.Build(new ActivityOnlyBackend());

        var metrics = services.GetAll<IProcessMetricSource>();
        output.WriteLine(string.Join(Environment.NewLine, services.Diagnostics));
        Assert.Contains(metrics, m => m.Fields == ProcessFields.Network);
        Assert.True(services.Has<INetworkConnectionSource>());
        // GPU source is registered whenever /sys/class/drm exposes a DRM device node (card* or renderD*).
        var hasDrm = Directory.Exists("/sys/class/drm") &&
            Directory.EnumerateFileSystemEntries("/sys/class/drm").Any(entry =>
            {
                var name = Path.GetFileName(entry);
                return (name.StartsWith("renderD", StringComparison.Ordinal) ||
                        name.StartsWith("card", StringComparison.Ordinal)) &&
                    !name.Contains('-', StringComparison.Ordinal);
            });
        Assert.Equal(hasDrm, metrics.Any(m => m.Fields == ProcessFields.Gpu));
        Assert.True(services.Has<IFirewall>() ||
            services.Diagnostics.Any(d => d.StartsWith("Firewall:", StringComparison.Ordinal)));
    }

    private sealed class ActivityOnlyBackend : IPlatformBackend
    {
        public string Name => "linux-activity-test";

        public void Configure(PlatformBuilder builder) => LinuxActivity.Register(builder, Live);
    }

    /// <summary>A listener on 127.0.0.1 and one accepted client connection, both in this process.</summary>
    private sealed class LoopbackPair : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly TcpClient _client;
        private readonly Socket _server;

        private LoopbackPair(TcpListener listener, TcpClient client, Socket server)
        {
            _listener = listener;
            _client = client;
            _server = server;
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public int ClientPort => ((IPEndPoint)_client.Client.LocalEndPoint!).Port;

        public static LoopbackPair Open()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var client = new TcpClient();
            client.Connect((IPEndPoint)listener.LocalEndpoint);
            var server = listener.AcceptSocket();
            return new LoopbackPair(listener, client, server);
        }

        /// <summary>Sends from the client and from the server and reads both completely on the other side.</summary>
        public void Send(int clientToServer, int serverToClient)
        {
            _client.Client.Send(new byte[clientToServer]);
            Receive(_server, clientToServer);
            _server.Send(new byte[serverToClient]);
            Receive(_client.Client, serverToClient);
        }

        public void Dispose()
        {
            _server.Dispose();
            _client.Dispose();
            _listener.Stop();
        }

        private static void Receive(Socket socket, int count)
        {
            var buffer = new byte[64 * 1024];
            while (count > 0)
            {
                var read = socket.Receive(buffer, Math.Min(buffer.Length, count), SocketFlags.None);
                Assert.True(read > 0);
                count -= read;
            }
        }
    }
}
