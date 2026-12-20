using System.Buffers;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Helm.Core.Network;
using Helm.Platform.MacOS.Processes;

namespace Helm.Platform.MacOS.Network;

/// <summary>
/// TCP and UDP sockets per process from libproc: <c>proc_listpids</c>, then per process
/// <c>proc_pidinfo(PROC_PIDLISTFDS)</c> and <c>proc_pidfdinfo(PROC_PIDFDSOCKETINFO)</c> for each socket descriptor
/// (what <c>lsof -i</c> does).
/// </summary>
/// <remarks>
/// <para>
/// Without root, XNU answers only for the caller's own processes (same-user check), so other users' sockets are not
/// listed at all (unlike Linux, where they appear without an owner). No byte counts: the per-connection statistics
/// Activity Monitor and <c>nettop</c> show come from the private NetworkStatistics framework.
/// </para>
/// <para>
/// Cost: one call per process plus one per socket; on demand only (allocates the result). Thread-safe (no state).
/// </para>
/// Compiles and is layout-tested; untested on macOS (no Mac available).
/// </remarks>
[SupportedOSPlatform("macos")]
internal sealed unsafe class MacConnectionSource : INetworkConnectionSource
{
    public IReadOnlyList<NetworkConnection> GetConnections()
    {
        var connections = new List<NetworkConnection>();
        var pids = ListProcessIds();
        var descriptors = ArrayPool<ProcFdInfo>.Shared.Rent(256);
        try
        {
            foreach (var pid in pids)
            {
                if (pid <= 0)
                {
                    continue;
                }

                var count = ListDescriptors(pid, ref descriptors);
                for (var i = 0; i < count; i++)
                {
                    if (descriptors[i].Type != ProcFdInfo.TypeSocket)
                    {
                        continue;
                    }

                    SocketFdInfo info;
                    var filled = LibProc.ProcPidFdInfo(pid, descriptors[i].Descriptor, LibProc.ProcPidFdSocketInfo,
                        &info, sizeof(SocketFdInfo));
                    if (filled == sizeof(SocketFdInfo) && MacSocketParser.TryParse(info, pid, out var connection))
                    {
                        connections.Add(connection!);
                    }
                }
            }
        }
        finally
        {
            ArrayPool<ProcFdInfo>.Shared.Return(descriptors);
        }

        return connections;
    }

    private static int[] ListProcessIds()
    {
        var pids = new int[2048];
        while (true)
        {
            int bytes;
            fixed (int* buffer = pids)
            {
                bytes = LibProc.ProcListPids(LibProc.ProcAllPids, 0, buffer, pids.Length * sizeof(int));
            }

            if (bytes <= 0)
            {
                return [];
            }

            if (bytes < pids.Length * sizeof(int))
            {
                return pids[..(bytes / sizeof(int))];
            }

            pids = new int[pids.Length * 2];
        }
    }

    /// <summary>The descriptor table of one process, or 0 entries when it is not ours (EPERM) or gone.</summary>
    private static int ListDescriptors(int pid, ref ProcFdInfo[] descriptors)
    {
        while (true)
        {
            int bytes;
            fixed (ProcFdInfo* buffer = descriptors)
            {
                bytes = LibProc.ProcPidInfo(pid, LibProc.ProcPidListFds, 0, buffer,
                    descriptors.Length * sizeof(ProcFdInfo));
            }

            if (bytes <= 0)
            {
                return 0;
            }

            if (bytes < descriptors.Length * sizeof(ProcFdInfo))
            {
                return bytes / sizeof(ProcFdInfo);
            }

            // Filled completely: there may be more descriptors.
            var larger = ArrayPool<ProcFdInfo>.Shared.Rent(descriptors.Length * 2);
            ArrayPool<ProcFdInfo>.Shared.Return(descriptors);
            descriptors = larger;
        }
    }
}
