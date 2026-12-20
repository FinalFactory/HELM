using System.Runtime.CompilerServices;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Tests.Processes;

/// <summary>
/// SYSTEM_PROCESS_INFORMATION on 64-bit Windows: 0x100 bytes. Offsets from phnt (ntexapi.h) and the SDK's
/// winternl.h, which agree where the SDK names a field (ImageName 0x38, UniqueProcessId 0x50, HandleCount 0x60,
/// WorkingSetSize 0x90, PrivatePageCount 0xC8).
/// </summary>
public class ProcessStructLayoutTests
{
    [WindowsFact]
    public void Sizes_match_the_windows_headers()
    {
        Assert.Equal(8, nint.Size);
        Assert.Equal(0x100, Unsafe.SizeOf<SystemProcessInfo>());
        Assert.Equal(16, Unsafe.SizeOf<UnicodeString>());
    }

    [WindowsFact]
    public unsafe void System_process_information_offsets_match_phnt()
    {
        var info = default(SystemProcessInfo);
        var start = (byte*)&info;
        Assert.Equal(0x00, (byte*)&info.NextEntryOffset - start);
        Assert.Equal(0x04, (byte*)&info.NumberOfThreads - start);
        Assert.Equal(0x20, (byte*)&info.CreateTime - start);
        Assert.Equal(0x28, (byte*)&info.UserTime - start);
        Assert.Equal(0x30, (byte*)&info.KernelTime - start);
        Assert.Equal(0x38, (byte*)&info.ImageName - start);
        Assert.Equal(0x40, (byte*)&info.ImageName.Buffer - start);
        Assert.Equal(0x48, (byte*)&info.BasePriority - start);
        Assert.Equal(0x50, (byte*)&info.UniqueProcessId - start);
        Assert.Equal(0x58, (byte*)&info.InheritedFromUniqueProcessId - start);
        Assert.Equal(0x60, (byte*)&info.HandleCount - start);
        Assert.Equal(0x64, (byte*)&info.SessionId - start);
        Assert.Equal(0x80, (byte*)&info.PageFaultCount - start);
        Assert.Equal(0x90, (byte*)&info.WorkingSetSize - start);
        Assert.Equal(0xB8, (byte*)&info.PagefileUsage - start);
        Assert.Equal(0xC8, (byte*)&info.PrivatePageCount - start);
        Assert.Equal(0xE8, (byte*)&info.ReadTransferCount - start);
        Assert.Equal(0xF0, (byte*)&info.WriteTransferCount - start);
        Assert.Equal(0xF8, (byte*)&info.OtherTransferCount - start);
    }
}
