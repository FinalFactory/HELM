using System.Runtime.CompilerServices;
using Helm.Platform.Windows.Providers.D3dkmt;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Tests.Providers.D3dkmt;

public class GpuPerfMathTests
{
    [Fact]
    public void Deci_celsius_converts_and_zero_is_unavailable()
    {
        Assert.Equal(46.3, GpuPerfMath.ToCelsius(463), 9);
        Assert.Equal(0.1, GpuPerfMath.ToCelsius(1), 9);
        Assert.Equal(105.0, GpuPerfMath.ToCelsius(1050), 9);
        Assert.True(double.IsNaN(GpuPerfMath.ToCelsius(0)));
    }

    [Fact]
    public void Millivolts_convert_and_zero_is_unavailable()
    {
        Assert.Equal(1.36, GpuPerfMath.ToVolts(1360), 9);
        Assert.True(double.IsNaN(GpuPerfMath.ToVolts(0)));
    }

    [Fact]
    public void Rtx_4090_at_idle_declares_a_stopped_fan_through_its_maximum()
    {
        // Values read from the RTX 4090 (driver 591.86) at idle: zero-rpm fan, no engine voltage.
        var perf = new D3dkmtAdapterPerfData
        {
            MemoryFrequency = 405_000_000, MaxMemoryFrequency = 10_501_000_000, FanRpm = 0, Power = 43,
            Temperature = 463,
        };
        var caps = new D3dkmtAdapterPerfDataCaps { MaxFanRpm = 3600, TemperatureMax = 900, TemperatureWarning = 840 };
        var node = new D3dkmtNodePerfData { Frequency = 210_000_000, MaxFrequency = 3_105_000_000 };

        var supported = GpuPerfMath.Supported(perf, caps, node);

        Assert.Equal(GpuPerfSensors.Temperature | GpuPerfSensors.Fan | GpuPerfSensors.MemoryClock |
            GpuPerfSensors.EngineClock, supported);
    }

    [Fact]
    public void Amd_igpu_has_no_fan_but_engine_voltage()
    {
        // Values read from the Radeon iGPU of the Ryzen 9 9950X3D (driver 32.0.21043): caps report no maxima.
        var perf = new D3dkmtAdapterPerfData
        {
            MemoryFrequency = 2_300_000_000, MaxMemoryFrequency = 2_300_000_000, Power = 65, Temperature = 430,
        };
        var caps = new D3dkmtAdapterPerfDataCaps();
        var node = new D3dkmtNodePerfData { Frequency = 600_000_000, MaxFrequency = 2_200_000_000, Voltage = 1360 };

        var supported = GpuPerfMath.Supported(perf, caps, node);

        Assert.Equal(GpuPerfSensors.Temperature | GpuPerfSensors.MemoryClock | GpuPerfSensors.EngineClock |
            GpuPerfSensors.EngineVoltage, supported);
    }

    [Fact]
    public void Nothing_reported_declares_nothing()
    {
        Assert.Equal(GpuPerfSensors.None, GpuPerfMath.Supported(default, null, null));
        Assert.Equal(GpuPerfSensors.None, GpuPerfMath.Supported(default, default(D3dkmtAdapterPerfDataCaps),
            default(D3dkmtNodePerfData)));
    }

    [Fact]
    public void Temperature_without_a_reading_is_declared_from_the_caps()
    {
        var supported = GpuPerfMath.Supported(default, new D3dkmtAdapterPerfDataCaps { TemperatureMax = 950 }, null);
        Assert.Equal(GpuPerfSensors.Temperature, supported);
    }

    [WindowsFact]
    public unsafe void Struct_layouts_match_d3dkmthk_h()
    {
        Assert.Equal(12, Unsafe.SizeOf<D3dkmtOpenAdapterFromLuid>());
        Assert.Equal(64, Unsafe.SizeOf<D3dkmtAdapterPerfData>());
        Assert.Equal(40, Unsafe.SizeOf<D3dkmtAdapterPerfDataCaps>());
        Assert.Equal(56, Unsafe.SizeOf<D3dkmtNodePerfData>());

        var perf = default(D3dkmtAdapterPerfData);
        var p = (byte*)&perf;
        Assert.Equal(8, (byte*)&perf.MemoryFrequency - p);
        Assert.Equal(40, (byte*)&perf.PcieBandwidth - p);
        Assert.Equal(48, (byte*)&perf.FanRpm - p);
        Assert.Equal(52, (byte*)&perf.Power - p);
        Assert.Equal(56, (byte*)&perf.Temperature - p);
        Assert.Equal(60, &perf.PowerStateOverride - p);

        var caps = default(D3dkmtAdapterPerfDataCaps);
        var c = (byte*)&caps;
        Assert.Equal(8, (byte*)&caps.MaxMemoryBandwidth - c);
        Assert.Equal(24, (byte*)&caps.MaxFanRpm - c);
        Assert.Equal(28, (byte*)&caps.TemperatureMax - c);

        var node = default(D3dkmtNodePerfData);
        var n = (byte*)&node;
        Assert.Equal(8, (byte*)&node.Frequency - n);
        Assert.Equal(32, (byte*)&node.Voltage - n);
        Assert.Equal(48, (byte*)&node.MaxTransitionLatency - n);
    }
}
