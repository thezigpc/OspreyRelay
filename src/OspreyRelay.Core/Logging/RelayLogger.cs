namespace OspreyRelay.Core.Logging;

public enum LogLevel { Debug, Info, Success, Warning, Error }

public record LogEntry(DateTime Timestamp, LogLevel Level, string Message);

public class RelayLogger
{
    // Each log is capped at MaxLogBytes; older content is kept in <name>.1.log … <name>.N.log.
    private const long MaxLogBytes = 5 * 1024 * 1024;
    private const int  RotatedFilesToKeep = 4;

    public event EventHandler<LogEntry>? LogReceived;

    public bool DebugMode { get; set; }

    private readonly string? _logFilePath;
    private readonly string? _debugLogFilePath;
    private readonly object _fileLock = new();

    public RelayLogger(string? logFilePath = null)
    {
        _logFilePath = logFilePath;
        if (logFilePath != null)
            _debugLogFilePath = Path.Combine(
                Path.GetDirectoryName(logFilePath)!, "relay-debug.log");
    }

    public void Log(LogLevel level, string message)
    {
        // Debug entries only written when debug mode is on
        if (level == LogLevel.Debug && !DebugMode) return;

        var entry = new LogEntry(DateTime.Now, level, message);

        lock (_fileLock)
        {
            try
            {
                var line = $"{entry.Timestamp:yyyy-MM-dd HH:mm:ss} [{level,-7}] {message}{Environment.NewLine}";

                // All levels go to the main log
                if (_logFilePath != null)
                    Append(_logFilePath, line);

                // Debug level also goes to a dedicated debug log (always, when debug mode on)
                if (level == LogLevel.Debug && _debugLogFilePath != null)
                    Append(_debugLogFilePath, line);
            }
            catch { /* never let logging kill the relay */ }
        }

        LogReceived?.Invoke(this, entry);
    }

    public void Debug(string msg)   => Log(LogLevel.Debug, msg);
    public void Info(string msg)    => Log(LogLevel.Info, msg);
    public void Success(string msg) => Log(LogLevel.Success, msg);
    public void Warning(string msg) => Log(LogLevel.Warning, msg);
    public void Error(string msg)   => Log(LogLevel.Error, msg);

    private static void Append(string path, string line)
    {
        // Rotation is best-effort: if a reader has the file open the rename fails and we simply
        // keep appending, then try again on the next write.
        try { RotateIfNeeded(path); } catch { }
        File.AppendAllText(path, line);
    }

    private static void RotateIfNeeded(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length < MaxLogBytes) return;

        var dir  = info.DirectoryName!;
        var name = Path.GetFileNameWithoutExtension(path);
        var ext  = info.Extension;
        string Rotated(int n) => Path.Combine(dir, $"{name}.{n}{ext}");

        // relay.3.log → relay.4.log, …, relay.log → relay.1.log (oldest is overwritten)
        for (int n = RotatedFilesToKeep - 1; n >= 1; n--)
            if (File.Exists(Rotated(n)))
                File.Move(Rotated(n), Rotated(n + 1), overwrite: true);

        File.Move(path, Rotated(1), overwrite: true);
    }
}
