using System.Runtime.InteropServices;

namespace Helm.Platform.Windows.Interop;

// Interop for the WDDM 2.4+ adapter and engine performance data (temperature, fan, clocks). Layouts and type values
// follow the Windows SDK 10.0.26100 header shared/d3dkmthk.h (D3DKMT_ALIGN64 is natural 8-byte alignment on x64 and
// ARM64). D3DKMTQueryAdapterInfo and D3DKMTCloseAdapter are declared once in NativeMethods.Providers.cs.
internal static partial class NativeMethods
{
    // KMTQUERYADAPTERINFOTYPE (d3dkmthk.h), WDDM 2.4 block.
    public const int KmtqaiNodePerfData = 61;
    public const int KmtqaiAdapterPerfData = 62;
    public const int KmtqaiAdapterPerfDataCaps = 63;

    [LibraryImport("gdi32.dll")]
    public static unsafe partial int D3DKMTOpenAdapterFromLuid(D3dkmtOpenAdapterFromLuid* openAdapter);

    /// <summary><c>D3DKMT_OPENADAPTERFROMLUID</c>: LUID in, adapter handle out (close with D3DKMTCloseAdapter).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct D3dkmtOpenAdapterFromLuid
    {
        public uint LuidLowPart;
        public int LuidHighPart;
        public uint Adapter;
    }

    /// <summary><c>D3DKMT_ADAPTER_PERFDATA</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct D3dkmtAdapterPerfData
    {
        /// <summary>In: physical adapter index in a linked-display-adapter chain.</summary>
        public uint PhysicalAdapterIndex;

        /// <summary>Memory clock in hertz.</summary>
        public ulong MemoryFrequency;
        public ulong MaxMemoryFrequency;
        public ulong MaxMemoryFrequencyOC;

        /// <summary>Bytes transferred (the drivers here report 0 or a tiny constant).</summary>
        public ulong MemoryBandwidth;
        public ulong PcieBandwidth;
        public uint FanRpm;

        /// <summary>"Power draw of the adapter in tenths of a percentage", of an unspecified reference.</summary>
        public uint Power;

        /// <summary>Temperature in tenths of a degree Celsius.</summary>
        public uint Temperature;
        public byte PowerStateOverride;
    }

    /// <summary><c>D3DKMT_ADAPTER_PERFDATACAPS</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct D3dkmtAdapterPerfDataCaps
    {
        public uint PhysicalAdapterIndex;
        public ulong MaxMemoryBandwidth;
        public ulong MaxPcieBandwidth;
        public uint MaxFanRpm;

        /// <summary>Tenths of a degree Celsius, like <see cref="D3dkmtAdapterPerfData.Temperature"/>.</summary>
        public uint TemperatureMax;
        public uint TemperatureWarning;
    }

    /// <summary><c>D3DKMT_NODE_PERFDATA</c>: one engine (node) of an adapter.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct D3dkmtNodePerfData
    {
        /// <summary>In: the engine's node ordinal.</summary>
        public uint NodeOrdinal;

        /// <summary>In: physical adapter index in a linked-display-adapter chain.</summary>
        public uint PhysicalAdapterIndex;

        /// <summary>Engine clock in hertz.</summary>
        public ulong Frequency;
        public ulong MaxFrequency;
        public ulong MaxFrequencyOC;

        /// <summary>Engine voltage in millivolts.</summary>
        public uint Voltage;
        public uint VoltageMax;
        public uint VoltageMaxOC;

        /// <summary>100 ns units.</summary>
        public ulong MaxTransitionLatency;
    }
}
