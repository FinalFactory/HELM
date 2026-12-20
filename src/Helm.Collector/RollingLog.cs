using System.Text;
using Helm.Runtime;

namespace Helm.Collector;

/// <summary>
/// A small line log in the state directory: one file of at most <see cref="MaxBytes"/>, and the previous one as
/// <c>.1</c>. The collector logs connections, errors and its lifecycle only, never per sample, so the log stays
/// tiny and costs nothing in steady state.
/// </summary>
/// <remarks>Thread-safe. Never throws: a log that cannot be written must not stop the collector.</remarks>
internal sealed class RollingLog : IDisposable
{
    public const long MaxBytes = 512 * 1024;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Lock _lock = new();
    private readonly string _path;
    private readonly TextWriter? _echo;
    private FileStream? _stream;
    private bool _disposed;

    public RollingLog(string path, TextWriter? echo)
    {
        _path = path;
        _echo = echo;
        try
        {
            HelmPaths.CreateStateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
            Open();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _echo?.WriteLine($"log file {path} cannot be written: {ex.Message}");
        }
    }

    public string Path => _path;

    public void Write(string message)
    {
        var line = string.Create(CultureInfo.InvariantCulture,
            $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [{Environment.ProcessId}] {message}{Environment.NewLine}");
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                _echo?.Write(line);
                _echo?.Flush();
            }
            catch (IOException)
            {
                // The console went away (the terminal was closed); the file still gets the line.
            }

            if (_stream is null)
            {
                return;
            }

            try
            {
                var bytes = Utf8NoBom.GetBytes(line);
                if (_stream.Length + bytes.Length > MaxBytes)
                {
                    Roll();
                }

                _stream.Write(bytes);
                _stream.Flush();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Disk full or file removed: keep running without the file.
                _stream?.Dispose();
                _stream = null;
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _stream?.Dispose();
            _stream = null;
        }
    }

    private void Open() => _stream = new FileStream(_path,
        Helm.Core.PrivateFiles.Options(FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete));

    private void Roll()
    {
        _stream!.Dispose();
        File.Move(_path, _path + ".1", overwrite: true);
        Open();
    }
}
