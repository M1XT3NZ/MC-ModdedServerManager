using System.IO;
using System.Text;

namespace MC_Modded_ServerManager.Infrastructure.ProcessManagement;

/// <summary>
/// Follows a growing text file (a reconnected server's logs\latest.log) and reports each new line.
/// Starts at the current end of the file, so only output written after reconnecting is reported.
/// </summary>
public sealed class LogFileTailer : IDisposable
{
    private readonly string _path;
    private readonly Action<string> _onLine;
    private readonly Timer _timer;
    private readonly object _gate = new();
    private long _position;
    private string _partial = string.Empty;
    private bool _disposed;

    public LogFileTailer(string path, Action<string> onLine)
    {
        _path = path;
        _onLine = onLine;
        _position = File.Exists(path) ? new FileInfo(path).Length : 0;
        _timer = new Timer(_ => Poll(), null, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(500));
    }

    private void Poll()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                if (!File.Exists(_path))
                {
                    _position = 0;
                    return;
                }

                using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length < _position)
                {
                    // The file was replaced or truncated; start over.
                    _position = 0;
                    _partial = string.Empty;
                }

                if (stream.Length == _position)
                {
                    return;
                }

                stream.Seek(_position, SeekOrigin.Begin);
                using var reader = new StreamReader(stream, Encoding.UTF8, false, 4096, leaveOpen: true);
                var text = _partial + reader.ReadToEnd();
                _position = stream.Position;

                var lines = text.Split('\n');
                // The last piece is an unfinished line until its newline is written.
                _partial = lines[^1];
                foreach (var line in lines[..^1])
                {
                    var trimmed = line.TrimEnd('\r');
                    if (trimmed.Length > 0)
                    {
                        _onLine(trimmed);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Locked or briefly unavailable; try again on the next tick.
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }

        _timer.Dispose();
    }
}
