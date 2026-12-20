using Helm.App.DesignData;
using Helm.Core.Sensors;
using Helm.Runtime.Settings;

namespace Helm.App.Tests;

internal static class TestData
{
    /// <summary>A fixed moment, so synthetic signals and history are identical in every run.</summary>
    public static readonly DateTimeOffset Start = new(2026, 10, 10, 12, 0, 0, TimeSpan.Zero);

    public static FakeSession Session(ManualTimeProvider? time = null, IReadOnlySet<SensorRole>? missing = null,
        HelmSettings? settings = null) =>
        new(new FakeSessionOptions
        {
            Time = time ?? new ManualTimeProvider(Start),
            MissingRoles = missing,
            Settings = settings,
        });

    /// <summary>Runs posted UI work immediately (tests that construct view models outside a dispatcher).</summary>
    public static void Inline(Action action) => action();
}
