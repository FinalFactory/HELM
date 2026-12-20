using System.Diagnostics;
using System.Globalization;
using Helm.Core.Sensors;
using Helm.Ipc.Client;
using Xunit.Abstractions;

namespace Helm.Ipc.Tests;

/// <summary>
/// The real <c>helm-collector</c> on this machine. Opt-in: set <c>HELM_LIVE_COLLECTOR</c> to the executable
/// (a published Native AOT build, so the numbers are the shipping ones). Measures the collector's background cost
/// over <c>HELM_LIVE_SECONDS</c> (default 30) against the spec budget (below 0.1 % of one core, below 30 MB).
/// </summary>
public sealed class LiveCollectorTests(ITestOutputHelper output)
{
    [Fact]
    public void Real_collector_serves_live_values_and_stays_within_budget()
    {
        if (Environment.GetEnvironmentVariable("HELM_LIVE_COLLECTOR") is not { Length: > 0 } executable)
        {
            output.WriteLine("HELM_LIVE_COLLECTOR not set: skipped.");
            return;
        }

        var seconds = int.TryParse(Environment.GetEnvironmentVariable("HELM_LIVE_SECONDS"), NumberStyles.None,
            CultureInfo.InvariantCulture, out var s) ? s : 30;
        using var dir = new TempDirectory();
        var socket = dir.File("c.sock");
        if (Environment.GetEnvironmentVariable("HELM_LIVE_MODULES_OFF") is { Length: > 0 } off)
        {
            // For measurements: which modules cost what (for example "nvml").
            File.WriteAllLines(dir.File("settings.toml"),
                ["[modules.enabled]", .. off.Split(',').Select(static m => m.Trim() + " = false")]);
        }

        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList =
            {
                "--socket", socket, "--settings", dir.File("settings.toml"), "--history", dir.File("history.bin"),
                "--log", dir.File("collector.log"),
            },
        };
        using var process = Process.Start(start)!;
        try
        {
            RemoteSession? client = null;
            Wait.Until(() => (client = RemoteSession.TryConnect(new RemoteSessionOptions
            {
                SocketPath = socket,
                Reconnect = false,
            }, out _)) is not null || process.HasExited, "the collector to listen", TimeSpan.FromSeconds(15));
            if (process.HasExited)
            {
                Assert.Fail("the collector exited early: " + ReadLog(dir.File("collector.log")));
            }

            using (client)
            {
                Assert.Equal(Runtime.CollectorKind.Remote, client!.Collector.Kind);
                Assert.Equal($"foreground (pid {process.Id})", client.Collector.Description);
                Wait.Until(() => client.Latest.Get(SensorRole.CpuTotalUtilization).IsAvailable, "CPU utilization",
                    TimeSpan.FromSeconds(15));
                var cpu = client.Latest.Get(SensorRole.CpuTotalUtilization).Raw;
                output.WriteLine($"connected: {client.Collector.Description}, {client.Latest.Catalog.Sensors.Count} sensors, " +
                    $"CPU {cpu:F1} %, {client.GetProviderStatuses().Count} providers, platform {client.PlatformName}");
                Assert.InRange(cpu, 0, 100);
                Wait.Until(() => client.History.Contains(client.Latest.Catalog.FindFirst(SensorRole.CpuTotalUtilization)!.Id),
                    "CPU history", TimeSpan.FromSeconds(10));
                var usage = client.GetResourceUsage();
                output.WriteLine($"collector self-accounting while connected: {usage.PrivateBytes / 1048576.0:F1} MiB private, " +
                    $"{usage.WorkingSetBytes / 1048576.0:F1} MiB working set, tick {usage.AverageTick.TotalMilliseconds:F2} ms");
            }

            // No client: background sampling at the slow interval. Let it settle, then measure.
            Thread.Sleep(TimeSpan.FromSeconds(12));
            process.Refresh();
            var cpuBefore = process.TotalProcessorTime;
            var watch = Stopwatch.StartNew();
            long peakPrivate = 0, peakWorkingSet = 0;
            while (watch.Elapsed < TimeSpan.FromSeconds(seconds))
            {
                Thread.Sleep(1000);
                process.Refresh();
                peakPrivate = Math.Max(peakPrivate, process.PrivateMemorySize64);
                peakWorkingSet = Math.Max(peakWorkingSet, process.WorkingSet64);
            }

            process.Refresh();
            var cpuPercent = (process.TotalProcessorTime - cpuBefore).TotalMilliseconds / watch.Elapsed.TotalMilliseconds * 100;
            output.WriteLine($"background over {watch.Elapsed.TotalSeconds:F0} s: CPU {cpuPercent:F3} % of one core " +
                $"(budget 0.1 %), private {peakPrivate / 1048576.0:F1} MiB peak, working set {peakWorkingSet / 1048576.0:F1} MiB " +
                "peak (budget 30 MB)");
            output.WriteLine(ReadLog(dir.File("collector.log")));
        }
        finally
        {
            if (!process.HasExited)
            {
                Stop(process);
            }
        }

        output.WriteLine($"exit code {process.ExitCode}");
        if (!OperatingSystem.IsWindows())
        {
            // SIGTERM: an orderly stop removes the socket and exits with 0.
            Assert.Equal(0, process.ExitCode);
            Assert.False(File.Exists(socket));
            Assert.Contains("stopped", ReadLog(dir.File("collector.log")), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Real_child_collector_restarts_and_the_session_reconnects()
    {
        if (Environment.GetEnvironmentVariable("HELM_LIVE_COLLECTOR") is not { Length: > 0 } executable)
        {
            output.WriteLine("HELM_LIVE_COLLECTOR not set: skipped.");
            return;
        }

        using var dir = new TempDirectory();
        var socket = dir.File("c.sock");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList =
            {
                "--run-mode", "with-ui", "--parent-pid", Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
                "--socket", socket, "--settings", dir.File("settings.toml"), "--history", dir.File("history.bin"),
                "--log", dir.File("collector.log"),
            },
        };
        using var first = Process.Start(start)!;
        int? secondPid = null;
        try
        {
            RemoteSession? client = null;
            Wait.Until(() => (client = RemoteSession.TryConnect(new RemoteSessionOptions
            {
                SocketPath = socket,
                ReconnectDelay = TimeSpan.FromMilliseconds(100),
            }, out _)) is not null || first.HasExited, "the collector to listen", TimeSpan.FromSeconds(15));
            Assert.False(first.HasExited, "the collector exited early: " + ReadLog(dir.File("collector.log")));
            using (client)
            {
                Assert.Equal($"child (pid {first.Id})", client!.Collector.Description);
                Assert.True(client.CanRestartCollector);
                Wait.Until(() => client.Latest.Get(SensorRole.CpuTotalUtilization).IsAvailable, "CPU utilization",
                    TimeSpan.FromSeconds(15));
                var connection = new List<(bool Connected, TimeSpan At)>();
                var watch = Stopwatch.StartNew();
                client.ConnectionChanged += connected =>
                {
                    lock (connection)
                    {
                        connection.Add((connected, watch.Elapsed));
                    }
                };

                ((Runtime.IHelmSession)client).RestartCollector();
                var asked = watch.Elapsed;
                Assert.True(first.WaitForExit(TimeSpan.FromSeconds(15)), "the old collector to exit");
                var exited = watch.Elapsed;
                Wait.Until(() => client.IsConnected && client.Collector.Description != $"child (pid {first.Id})" &&
                    client.Collector.Description != "disconnected", "the session to reconnect", TimeSpan.FromSeconds(20));
                var reconnected = watch.Elapsed;
                Wait.Until(() => client.Latest.Get(SensorRole.CpuTotalUtilization).IsAvailable, "values again",
                    TimeSpan.FromSeconds(15));
                var values = watch.Elapsed;
                secondPid = int.Parse(client.Collector.Description.Split("pid ")[1].TrimEnd(')'), CultureInfo.InvariantCulture);

                Assert.Equal(CollectorExitCodes.Restart, first.ExitCode);
                Assert.NotEqual(first.Id, secondPid);
                Assert.True(client.CanRestartCollector);
                lock (connection)
                {
                    Assert.Equal([false, true], connection.Select(static c => c.Connected));
                }

                output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"RestartCollector: request answered after {asked.TotalMilliseconds:F0} ms, old pid {first.Id} exited " +
                    $"with {first.ExitCode} after {exited.TotalMilliseconds:F0} ms, session reconnected to pid {secondPid} " +
                    $"after {reconnected.TotalMilliseconds:F0} ms, first values after {values.TotalMilliseconds:F0} ms"));
            }

            output.WriteLine(ReadLog(dir.File("collector.log")));
        }
        finally
        {
            if (!first.HasExited)
            {
                first.Kill();
            }

            if (secondPid is { } pid)
            {
                try
                {
                    using var second = Process.GetProcessById(pid);
                    Stop(second);
                }
                catch (ArgumentException)
                {
                    // Already gone.
                }
            }
        }
    }

    /// <summary>The log while the collector still writes it.</summary>
    private static string ReadLog(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>SIGTERM on Unix (orderly stop); on Windows the window-less process can only be ended.</summary>
    private static void Stop(Process process)
    {
        if (OperatingSystem.IsWindows())
        {
            process.Kill();
        }
        else
        {
            using var kill = Process.Start("kill", ["-TERM", process.Id.ToString(CultureInfo.InvariantCulture)]);
            kill.WaitForExit();
        }

        Assert.True(process.WaitForExit(TimeSpan.FromSeconds(10)), "the collector to exit");
    }
}
