using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Helm.Platform.Windows.SystemInfo;
using Xunit.Abstractions;

namespace Helm.Platform.Windows.Tests.SystemInfo;

/// <summary>
/// Never changes a real service: RpcSs is running and does not accept a stop request (NOT_STOPPABLE), so starting it
/// fails with "already running" and stopping it with "control not valid" even for an administrator; without
/// elevation both fail earlier with "access denied".
/// </summary>
[SupportedOSPlatform("windows")]
public class WindowsServiceControlTests(ITestOutputHelper output)
{
    private const int ErrorAccessDenied = 5;
    private const int ErrorInvalidServiceControl = 1052;
    private const int ErrorServiceAlreadyRunning = 1056;
    private const int ErrorServiceDoesNotExist = 1060;

    private readonly WindowsServiceControl _control = new();

    [WindowsFact]
    public void Stopping_a_protected_service_fails_with_the_os_message()
    {
        Assert.False(_control.TryStop("RpcSs", out var failure));
        output.WriteLine(failure);

        Assert.NotNull(failure);
        Assert.StartsWith("Cannot stop service RpcSs: ", failure, StringComparison.Ordinal);
        var expected = IsElevated() ? ErrorInvalidServiceControl : ErrorAccessDenied;
        Assert.Contains(Marshal.GetPInvokeErrorMessage(expected).Trim(), failure, StringComparison.Ordinal);
        if (!IsElevated())
        {
            Assert.Contains("administrator", failure, StringComparison.Ordinal);
        }
    }

    [WindowsFact]
    public void Starting_a_running_service_fails_with_the_os_message()
    {
        Assert.False(_control.TryStart("RpcSs", out var failure));
        output.WriteLine(failure);

        var expected = IsElevated() ? ErrorServiceAlreadyRunning : ErrorAccessDenied;
        Assert.StartsWith("Cannot start service RpcSs: ", failure, StringComparison.Ordinal);
        Assert.Contains(Marshal.GetPInvokeErrorMessage(expected).Trim(), failure, StringComparison.Ordinal);
    }

    [WindowsFact]
    public void An_unknown_service_is_reported()
    {
        Assert.False(_control.TryStart("HelmTestServiceThatDoesNotExist", out var failure));
        output.WriteLine(failure);
        Assert.Contains(Marshal.GetPInvokeErrorMessage(ErrorServiceDoesNotExist).Trim(), failure,
            StringComparison.Ordinal);
    }

    [WindowsFact]
    public void Messages_read_as_sentences()
    {
        var denied = WindowsServiceControl.Describe("stop", "Spooler", ErrorAccessDenied);
        output.WriteLine(denied);
        var os = Marshal.GetPInvokeErrorMessage(ErrorAccessDenied).Trim().TrimEnd('.');
        Assert.Equal($"Cannot stop service Spooler: {os}. Most services can only be started or stopped by an administrator.",
            denied);

        var missing = WindowsServiceControl.Describe("start", "Nope", ErrorServiceDoesNotExist);
        Assert.EndsWith(".", missing, StringComparison.Ordinal);
        Assert.DoesNotContain("..", missing, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(@"..\RpcSs")]
    [InlineData("a/b")]
    [InlineData("Rpc\0Ss")]
    public void Invalid_names_are_recognized(string name) => Assert.False(WindowsServiceControl.IsValidName(name));

    [Theory]
    [InlineData("RpcSs")]
    [InlineData("CDPUserSvc_4a2f1")]
    [InlineData("MSSQL$SQLEXPRESS")]
    public void Valid_names_are_accepted(string name) => Assert.True(WindowsServiceControl.IsValidName(name));

    [WindowsFact]
    public void Invalid_and_too_long_names_are_rejected_before_calling_windows()
    {
        Assert.False(WindowsServiceControl.IsValidName(new string('a', 257)));
        Assert.False(_control.TryStop(@"..\RpcSs", out var failure));
        Assert.Contains("not a valid service name", failure, StringComparison.Ordinal);
        Assert.False(_control.TryStart(string.Empty, out failure));
        Assert.Contains("not a valid service name", failure, StringComparison.Ordinal);
    }

    private static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }
}
