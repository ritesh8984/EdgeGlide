using System.Collections.Concurrent;
using System.IO;
using System.Text;

namespace EdgeGlide.Services;

/// <summary>
/// Lightweight, non-blocking local file logger writing structured entries to
/// %LocalAppData%\EdgeGlide\logs\edgeglide.log with 2 MB rolling rotation.
/// </summary>
public sealed class AppLogger : IDisposable
{
    private const long MaxLogBytes = 2 * 1024 * 1024;
    private readonly string _logDirectory;
    private readonly string _logFilePath;
    private readonly string _prevLogFilePath;
    private readonly BlockingCollection<string> _queue = new(boundedCapacity: 4096);
    private readonly ConcurrentQueue<string> _recentLines = new();
    private readonly Thread _writerThread;
    private volatile bool _disposed;

    public AppLogger()
    {
        _logDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "EdgeGlide",
            "logs");
        _logFilePath = Path.Combine(_logDirectory, "edgeglide.log");
        _prevLogFilePath = Path.Combine(_logDirectory, "edgeglide.prev.log");

        Directory.CreateDirectory(_logDirectory);

        _writerThread = new Thread(ProcessQueue)
        {
            Name = "EdgeGlide.LogWriter",
            IsBackground = true
        };
        _writerThread.Start();
    }

    public string LogFilePath => _logFilePath;

    public event Action<string>? EntryLogged;

    public IReadOnlyList<string> GetRecentEntries() => _recentLines.ToArray();

    public void Info(string component, string message) => Write("INFO", component, message);

    public void Warn(string component, string message) => Write("WARN", component, message);

    public void Error(string component, string message, Exception? ex = null)
    {
        string full = ex is null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}";
        Write("ERROR", component, full);
    }

    private void Write(string level, string component, string message)
    {
        if (_disposed)
        {
            return;
        }

        string line = $"{DateTimeOffset.Now:yyyy-MM-ddTHH:mm:ss.fffK} | {level,-5} | {component} | {message}";
        _recentLines.Enqueue(line);
        while (_recentLines.Count > 100 && _recentLines.TryDequeue(out _))
        {
        }

        // Non-blocking try-add so high-rate input threads never stall if disk is slow.
        _queue.TryAdd(line);

        try
        {
            EntryLogged?.Invoke(line);
        }
        catch (Exception)
        {
            // UI subscribers may detach during shutdown; disk logging continues independently.
        }
    }

    private void ProcessQueue()
    {
        try
        {
            foreach (string line in _queue.GetConsumingEnumerable())
            {
                try
                {
                    RotateIfNeeded();
                    File.AppendAllText(_logFilePath, line + Environment.NewLine, Encoding.UTF8);
                }
                catch (IOException)
                {
                    // Avoid recursive failure if log file is briefly locked by an external viewer.
                }
                catch (UnauthorizedAccessException)
                {
                    // Ignore transient permissions error in background logger.
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal termination.
        }
    }

    private void RotateIfNeeded()
    {
        var info = new FileInfo(_logFilePath);
        if (info.Exists && info.Length >= MaxLogBytes)
        {
            File.Move(_logFilePath, _prevLogFilePath, overwrite: true);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _queue.CompleteAdding();

        if (_writerThread.IsAlive)
        {
            _writerThread.Join(1500);
        }

        _queue.Dispose();
    }
}
