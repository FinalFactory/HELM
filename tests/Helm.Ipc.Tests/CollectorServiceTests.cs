using Helm.Collector;
using Helm.Ipc.CollectorService;

namespace Helm.Ipc.Tests;

public sealed class CollectorServiceTests
{
    [Fact]
    public void Binary_comparison_detects_identical_and_changed_files()
    {
        var dir = Path.Combine(Path.GetTempPath(), "helm-bin-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var a = Path.Combine(dir, "a.bin");
            var b = Path.Combine(dir, "b.bin");
            var c = Path.Combine(dir, "c.bin");
            var d = Path.Combine(dir, "d.bin");
            File.WriteAllBytes(a, [1, 2, 3, 4, 5]);
            File.WriteAllBytes(b, [1, 2, 3, 4, 5]);
            File.WriteAllBytes(c, [1, 2, 3, 4, 9]);
            File.WriteAllBytes(d, [1, 2, 3]);

            Assert.True(CollectorBinaryCheck.AreSameBinary(a, b));
            Assert.False(CollectorBinaryCheck.AreSameBinary(a, c));
            Assert.False(CollectorBinaryCheck.AreSameBinary(a, d));
            Assert.False(CollectorBinaryCheck.AreSameBinary(a, Path.Combine(dir, "missing.bin")));
            Assert.False(CollectorBinaryCheck.AreSameBinary(null, a));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("\"C:\\Program Files\\HELM\\helm-collector.exe\" --run-mode always-on --service", @"C:\Program Files\HELM\helm-collector.exe")]
    [InlineData("/opt/helm/helm-collector --run-mode always-on", "/opt/helm/helm-collector")]
    [InlineData("/opt/helm/helm-collector", "/opt/helm/helm-collector")]
    [InlineData("", null)]
    [InlineData("   ", null)]
    public void Executable_path_is_extracted_from_service_command_lines(string input, string? expected)
    {
        Assert.Equal(expected, CollectorBinaryCheck.TryExtractExecutablePath(input));
    }

    [Fact]
    public void Accept_changes_flag_is_detected()
    {
        Assert.True(CollectorBinaryCheck.HasAcceptChangesFlag("\"C:\\Program Files\\HELM\\helm-collector.exe\" --run-mode always-on --service --accept-changes"));
        Assert.False(CollectorBinaryCheck.HasAcceptChangesFlag("\"C:\\Program Files\\HELM\\helm-collector.exe\" --run-mode always-on --service"));
        Assert.False(CollectorBinaryCheck.HasAcceptChangesFlag(null));
    }

    [Theory]
    [InlineData("--install-service", "--install-service")]
    [InlineData(@"C:\Program Files\HELM\helm-collector.exe", "\"C:\\Program Files\\HELM\\helm-collector.exe\"")]
    [InlineData(@"C:\Dir With Space\", "\"C:\\Dir With Space\\\\\"")]
    [InlineData("a\"b", "\"a\\\"b\"")]
    public void Windows_arguments_are_quoted_for_shell_execute(string input, string expected)
    {
        Assert.Equal(expected, CollectorBinaryCheck.QuoteWindowsArgument(input));
    }

    [Fact]
    public void Service_cli_arguments_include_source_and_flags_only_when_applicable()
    {
        var install = CollectorServiceManager.BuildServiceCliArguments(
            CollectorServiceAction.Install, "/src/helm-collector", acceptChanges: true, "/tmp/res.txt", "alice");
        Assert.Equal(["--install-service", "--source", "/src/helm-collector", "--accept-changes", "--service-user", "alice", "--result-file", "/tmp/res.txt"],
            install);

        var update = CollectorServiceManager.BuildServiceCliArguments(
            CollectorServiceAction.Update, "/src/helm-collector", acceptChanges: true, "/tmp/res.txt", "alice");
        Assert.Equal(["--update-service", "--source", "/src/helm-collector", "--result-file", "/tmp/res.txt"], update);

        var uninstall = CollectorServiceManager.BuildServiceCliArguments(
            CollectorServiceAction.Uninstall, "/src/helm-collector", acceptChanges: true, "/tmp/res.txt", "alice");
        Assert.Equal(["--uninstall-service", "--result-file", "/tmp/res.txt"], uninstall);
    }

    [Fact]
    public void Collector_options_parse_service_actions_and_reject_conflicts()
    {
        var parsed = CollectorOptions.Parse(
            ["--install-service", "--source", Path.GetTempPath(), "--accept-changes", "--service-user", "alice", "--result-file", Path.Combine(Path.GetTempPath(), "r.txt")],
            out var error);
        Assert.Null(error);
        Assert.Equal(CollectorServiceAction.Install, parsed.ServiceAction);
        Assert.True(parsed.AcceptChanges);
        Assert.Equal("alice", parsed.ServiceUser);
        Assert.NotNull(parsed.SourcePath);
        Assert.NotNull(parsed.ResultFile);

        _ = CollectorOptions.Parse(["--install-service", "--uninstall-service"], out var conflict);
        Assert.NotNull(conflict);
    }
}
