using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Helm.Core.Processes;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Processes;

/// <summary>
/// End a process or change its priority class. Each call opens the process with only the right it needs and checks
/// the start time first, so a reused pid never hits the wrong process. Without elevation this works for the user's
/// own non-elevated processes; elevated, other users' and protected processes fail with "access denied".
/// </summary>
/// <remarks>Stateless and thread-safe.</remarks>
[SupportedOSPlatform("windows")]
internal sealed class WindowsProcessControl : IProcessControl
{
    public bool TryTerminate(int processId, long startTimeTicks, out string? failure)
    {
        var handle = ProcessHandles.Open(processId, startTimeTicks, ProcessTerminate, out var reason, out var error);
        if (handle == 0)
        {
            failure = ProcessHandles.Describe("end", processId, reason, error);
            return false;
        }

        try
        {
            // Exit code 1, as Task Manager uses for "End task".
            if (!TerminateProcess(handle, 1))
            {
                failure = ProcessHandles.DescribeError("end", processId, Marshal.GetLastPInvokeError());
                return false;
            }

            failure = null;
            return true;
        }
        finally
        {
            CloseProcessHandle(handle);
        }
    }

    public bool TrySetPriority(int processId, long startTimeTicks, ProcessPriority priority, out string? failure)
    {
        var priorityClass = ToPriorityClass(priority);
        if (priorityClass == 0)
        {
            failure = string.Create(CultureInfo.InvariantCulture, $"Unknown priority {(int)priority}.");
            return false;
        }

        var handle = ProcessHandles.Open(processId, startTimeTicks, ProcessSetInformation, out var reason,
            out var error);
        if (handle == 0)
        {
            failure = ProcessHandles.Describe("change the priority of", processId, reason, error);
            return false;
        }

        try
        {
            // High needs no privilege; only realtime does, and the contract does not offer it.
            if (!SetPriorityClass(handle, priorityClass))
            {
                failure = ProcessHandles.DescribeError("change the priority of", processId,
                    Marshal.GetLastPInvokeError());
                return false;
            }

            failure = null;
            return true;
        }
        finally
        {
            CloseProcessHandle(handle);
        }
    }

    internal static uint ToPriorityClass(ProcessPriority priority) => priority switch
    {
        ProcessPriority.Idle => IdlePriorityClass,
        ProcessPriority.BelowNormal => BelowNormalPriorityClass,
        ProcessPriority.Normal => NormalPriorityClass,
        ProcessPriority.AboveNormal => AboveNormalPriorityClass,
        ProcessPriority.High => HighPriorityClass,
        _ => 0,
    };
}
