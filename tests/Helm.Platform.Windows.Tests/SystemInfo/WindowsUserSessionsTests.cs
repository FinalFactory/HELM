using System.Diagnostics;
using System.Runtime.Versioning;
using Helm.Platform.Windows.SystemInfo;
using Xunit.Abstractions;

namespace Helm.Platform.Windows.Tests.SystemInfo;

[SupportedOSPlatform("windows")]
public class WindowsUserSessionsTests(ITestOutputHelper output)
{
    [WindowsFact]
    public void Finds_the_current_users_session()
    {
        var sessions = new WindowsUserSessions().GetSessions();
        foreach (var session in sessions)
        {
            output.WriteLine(session.ToString());
        }

        using var current = Process.GetCurrentProcess();
        var mine = Assert.Single(sessions, s => s.SessionId == current.SessionId);
        Assert.Equal(Environment.UserName, mine.UserName, ignoreCase: true);
        Assert.Equal(Environment.UserDomainName, mine.Domain, ignoreCase: true);
        Assert.Equal("Active", mine.State);
        Assert.False(string.IsNullOrWhiteSpace(mine.Terminal));
        Assert.NotNull(mine.LogonTime);
        Assert.InRange(mine.LogonTime.Value, DateTimeOffset.UtcNow.AddYears(-1), DateTimeOffset.UtcNow);

        // Session 0 (services) has no user and is skipped.
        Assert.DoesNotContain(sessions, s => s.SessionId == 0);
        Assert.All(sessions, s => Assert.False(string.IsNullOrWhiteSpace(s.UserName)));
    }

    [Theory]
    [InlineData(0, "Active")]
    [InlineData(4, "Disconnected")]
    [InlineData(6, "Listening")]
    [InlineData(42, "Unknown")]
    public void Connect_states_are_named(int state, string name) =>
        Assert.Equal(name, WindowsUserSessions.StateName(state));

    [Fact]
    public void Missing_times_stay_unknown()
    {
        Assert.Null(WindowsUserSessions.ToTime(0));
        var time = WindowsUserSessions.ToTime(new DateTime(2026, 10, 11, 7, 30, 0, DateTimeKind.Utc).ToFileTimeUtc());
        Assert.Equal(new DateTimeOffset(2026, 10, 11, 7, 30, 0, TimeSpan.Zero), time);
    }
}
