using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Firewall;

/// <summary>Runs one firewall command. Injected so tests can check the arguments without touching the firewall.</summary>
internal interface IFirewallCommandRunner
{
    /// <summary>Runs <c>netsh</c> with <paramref name="arguments"/> and waits for it; may show an elevation prompt.</summary>
    bool TryRun(string arguments, out string? failure);
}

/// <summary>
/// Runs <c>%SystemRoot%\System32\netsh.exe</c> (full path, never through PATH). Elevated: directly, with its output
/// captured for the failure text. Not elevated: through ShellExecute with the "runas" verb, so Windows shows one UAC
/// prompt for this one command; the call blocks until the user answers and netsh has finished. A netsh that has not
/// finished after the timeout (a minute; for example when the firewall service hangs) is stopped and reported.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class NetshRunner : IFirewallCommandRunner
{
    private const int ErrorCancelled = 1223;
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan OutputGrace = TimeSpan.FromSeconds(5);

    private readonly bool _elevated;
    private readonly string _executable;
    private readonly TimeSpan _timeout;

    public NetshRunner(bool elevated)
        : this(elevated, Path.Combine(Environment.SystemDirectory, "netsh.exe"), DefaultTimeout)
    {
    }

    /// <summary>Test entry: runs <paramref name="executable"/> instead of netsh, with its own timeout.</summary>
    internal NetshRunner(bool elevated, string executable, TimeSpan timeout)
    {
        _elevated = elevated;
        _executable = executable;
        _timeout = timeout;
    }

    public bool TryRun(string arguments, out string? failure)
    {
        var start = _elevated
            ? new ProcessStartInfo(_executable, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            }
            : new ProcessStartInfo(_executable, arguments)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            };

        try
        {
            using var process = Process.Start(start);
            if (process is null)
            {
                failure = "netsh could not be started.";
                return false;
            }

            // Both pipes are drained at once on threads of their own (not the thread pool, which may be busy), so a
            // full stderr pipe cannot stall netsh while stdout is read, and the timeout applies to the process
            // itself, not to the end of its output.
            var stdout = _elevated ? new PipeDrain(process.StandardOutput.BaseStream) : null;
            var stderr = _elevated ? new PipeDrain(process.StandardError.BaseStream) : null;
            if (!process.WaitForExit(_timeout))
            {
                Kill(process);
                _ = Collect(stdout, stderr); // Let the reads end before the pipes are disposed.

                failure = string.Create(CultureInfo.InvariantCulture,
                    $"netsh did not finish within {_timeout.TotalSeconds:0} s and was stopped.");
                return false;
            }

            if (process.ExitCode == 0)
            {
                failure = null;
                return true;
            }

            var output = Collect(stdout, stderr);
            failure = string.Create(CultureInfo.InvariantCulture,
                $"netsh failed with exit code {process.ExitCode}{(string.IsNullOrWhiteSpace(output) ? "." : ": " + output.Trim())}");
            return false;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            failure = "The administrator prompt was cancelled; the firewall was not changed.";
            return false;
        }
        catch (Win32Exception ex)
        {
            failure = "netsh could not be started: " + ex.Message;
            return false;
        }
    }

    /// <summary>
    /// netsh's text: UTF-8 when it is valid UTF-8 (what Windows 11 writes into a pipe), otherwise the OEM code page
    /// (older consoles). Measured: a German message came as UTF-8 and was garbled by the default OEM decoding.
    /// </summary>
    internal static unsafe string Decode(byte[] bytes)
    {
        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            fixed (byte* source = bytes)
            {
                var chars = MultiByteToWideChar(CodePageOem, 0, source, bytes.Length, null, 0);
                var text = new char[Math.Max(chars, 0)];
                fixed (char* target = text)
                {
                    chars = MultiByteToWideChar(CodePageOem, 0, source, bytes.Length, target, text.Length);
                }

                return new string(text, 0, Math.Max(chars, 0));
            }
        }
    }

    /// <summary>
    /// The output of an exited netsh. The pipes close when it exits; a child that inherited them could keep them open,
    /// so the wait is bounded and the text is left out rather than blocking.
    /// </summary>
    private static string? Collect(PipeDrain? stdout, PipeDrain? stderr)
    {
        if (stdout is null || stderr is null)
        {
            return null;
        }

        var deadline = Stopwatch.StartNew();
        return stdout.TryGet(OutputGrace, out var output) &&
            stderr.TryGet(OutputGrace - deadline.Elapsed, out var errors)
            ? Decode(output) + Decode(errors)
            : null;
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            // Already exited, or elevated through UAC while HELM is not (access denied): nothing more to do.
        }
    }

    /// <summary>Reads one pipe to its end on a background thread.</summary>
    private sealed class PipeDrain
    {
        private readonly Stream _stream;
        private readonly Thread _thread;
        private byte[] _bytes = [];

        public PipeDrain(Stream stream)
        {
            _stream = stream;
            _thread = new Thread(Run) { IsBackground = true, Name = "netsh output" };
            _thread.Start();
        }

        /// <summary>The bytes read, once the pipe has closed within <paramref name="timeout"/>.</summary>
        public bool TryGet(TimeSpan timeout, out byte[] bytes)
        {
            if (!_thread.Join(timeout < TimeSpan.Zero ? TimeSpan.Zero : timeout))
            {
                bytes = [];
                return false;
            }

            bytes = _bytes;
            return true;
        }

        private void Run()
        {
            using var buffer = new MemoryStream();
            try
            {
                _stream.CopyTo(buffer);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // The process was killed or the pipe disposed: what was read so far is all there is.
            }

            _bytes = buffer.ToArray(); // Published to TryGet by Thread.Join.
        }
    }
}
