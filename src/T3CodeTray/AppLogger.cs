namespace T3CodeTray;

public sealed class AppLogger
{
    private const long MaxLogBytes = 512 * 1024;
    private readonly string _logPath;
    private readonly object _sync = new();
    private volatile bool _disabled;

    public string LogPath => _logPath;

    public AppLogger(string? logPath = null)
    {
        _logPath = logPath ?? Path.Combine(AppConfig.DefaultDataDirectory, "tray.log");
    }

    /// <summary>Stops further writes (e.g. during uninstall so ProcessExit does not recreate tray.log).</summary>
    public void Disable() => _disabled = true;

    public void Info(string message) => Write("INFO", message);
    public void Warn(string message) => Write("WARN", message);
    public void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : $"{message}: {ex.GetType().Name}: {ex.Message}");

    private void Write(string level, string message)
    {
        if (_disabled)
        {
            return;
        }

        try
        {
            lock (_sync)
            {
                if (_disabled)
                {
                    return;
                }
                var dir = Path.GetDirectoryName(_logPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                if (File.Exists(_logPath) && new FileInfo(_logPath).Length > MaxLogBytes)
                {
                    var backupPath = _logPath + ".old";
                    File.Move(_logPath, backupPath, overwrite: true);
                }

                var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}";
                File.AppendAllText(_logPath, line);
            }
        }
        catch
        {
            // Never crash the tray helper due to logging failures.
        }
    }
}
