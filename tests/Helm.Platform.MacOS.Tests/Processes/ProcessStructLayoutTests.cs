using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Helm.Platform.MacOS.Processes;

namespace Helm.Platform.MacOS.Tests.Processes;

/// <summary>
/// Pins the process struct mirrors to the C layouts, worked out by hand from apple-oss-distributions/xnu (main)
/// bsd/sys/proc_info.h, bsd/sys/resource.h, bsd/sys/sysctl.h + bsd/sys/proc.h and Libc pwd.h (LP64, natural
/// alignment). kinfo_proc (648 bytes, e_ppid at 560) also matches golang.org/x/sys unix/ztypes_darwin_arm64.go.
/// </summary>
public sealed class ProcessStructLayoutTests
{
    [Theory]
    [InlineData(nameof(ProcBsdInfo.Flags), 0)]
    [InlineData(nameof(ProcBsdInfo.Pid), 12)]
    [InlineData(nameof(ProcBsdInfo.ParentPid), 16)]
    [InlineData(nameof(ProcBsdInfo.Uid), 20)]
    [InlineData(nameof(ProcBsdInfo.SavedGid), 40)]
    [InlineData(nameof(ProcBsdInfo.Reserved), 44)]
    [InlineData(nameof(ProcBsdInfo.Comm), 48)]
    [InlineData(nameof(ProcBsdInfo.Name), 64)]
    [InlineData(nameof(ProcBsdInfo.OpenFiles), 96)]
    [InlineData(nameof(ProcBsdInfo.Nice), 116)]
    [InlineData(nameof(ProcBsdInfo.StartSeconds), 120)]
    [InlineData(nameof(ProcBsdInfo.StartMicroseconds), 128)]
    public void ProcBsdInfo_matches_header(string field, int offset) =>
        Assert.Equal(offset, (int)Marshal.OffsetOf<ProcBsdInfo>(field));

    [Theory]
    [InlineData(nameof(ProcTaskInfo.VirtualSize), 0)]
    [InlineData(nameof(ProcTaskInfo.ResidentSize), 8)]
    [InlineData(nameof(ProcTaskInfo.TotalUser), 16)]
    [InlineData(nameof(ProcTaskInfo.TotalSystem), 24)]
    [InlineData(nameof(ProcTaskInfo.Policy), 48)]
    [InlineData(nameof(ProcTaskInfo.ContextSwitches), 80)]
    [InlineData(nameof(ProcTaskInfo.ThreadCount), 84)]
    [InlineData(nameof(ProcTaskInfo.Priority), 92)]
    public void ProcTaskInfo_matches_header(string field, int offset) =>
        Assert.Equal(offset, (int)Marshal.OffsetOf<ProcTaskInfo>(field));

    [Theory]
    [InlineData(nameof(RusageInfoV2.UserTime), 16)]
    [InlineData(nameof(RusageInfoV2.ResidentSize), 64)]
    [InlineData(nameof(RusageInfoV2.PhysicalFootprint), 72)]
    [InlineData(nameof(RusageInfoV2.ProcessStartAbsoluteTime), 80)]
    [InlineData(nameof(RusageInfoV2.ChildElapsedAbsoluteTime), 136)]
    [InlineData(nameof(RusageInfoV2.DiskIoBytesRead), 144)]
    [InlineData(nameof(RusageInfoV2.DiskIoBytesWritten), 152)]
    public void RusageInfoV2_matches_header(string field, int offset) =>
        Assert.Equal(offset, (int)Marshal.OffsetOf<RusageInfoV2>(field));

    [Theory]
    [InlineData(nameof(KinfoProc.StartSeconds), 0)]
    [InlineData(nameof(KinfoProc.StartMicroseconds), 8)]
    [InlineData(nameof(KinfoProc.Pid), 40)]
    [InlineData(nameof(KinfoProc.Comm), 243)]
    [InlineData(nameof(KinfoProc.Uid), 420)]
    [InlineData(nameof(KinfoProc.ParentPid), 560)]
    public void KinfoProc_matches_header(string field, int offset) =>
        Assert.Equal(offset, (int)Marshal.OffsetOf<KinfoProc>(field));

    [Theory]
    [InlineData(nameof(Passwd.Name), 0)]
    [InlineData(nameof(Passwd.Uid), 16)]
    [InlineData(nameof(Passwd.Change), 24)]
    [InlineData(nameof(Passwd.Class), 32)]
    [InlineData(nameof(Passwd.Shell), 56)]
    [InlineData(nameof(Passwd.Expire), 64)]
    public void Passwd_matches_header(string field, int offset) =>
        Assert.Equal(offset, (int)Marshal.OffsetOf<Passwd>(field));

    [Fact]
    public void Sizes_match_headers()
    {
        Assert.Equal(136, Unsafe.SizeOf<ProcBsdInfo>());
        Assert.Equal(96, Unsafe.SizeOf<ProcTaskInfo>());
        Assert.Equal(232, Unsafe.SizeOf<ProcTaskAllInfo>());
        Assert.Equal(136, (int)Marshal.OffsetOf<ProcTaskAllInfo>(nameof(ProcTaskAllInfo.Task)));
        Assert.Equal(160, Unsafe.SizeOf<RusageInfoV2>());
        Assert.Equal(648, Unsafe.SizeOf<KinfoProc>());
        Assert.Equal(8, Unsafe.SizeOf<MachTimebaseInfo>());
        Assert.Equal(72, Unsafe.SizeOf<Passwd>());
        Assert.Equal(16, ProcBsdInfo.CommLength);
        Assert.Equal(17, KinfoProc.CommLength);
    }
}
