using System.Text;
using STool.Core.Configuration;

namespace STool.Core.Diagnostics;

public sealed class DiagnosticLogger
{
    private const long MaxDailyLogBytes = 5 * 1024 * 1024;
    private const int RetainDays = 7;

    private readonly PortablePaths _paths;
    private readonly object _lock = new();
    private volatile bool _isEnabled;
    private DateOnly _lastCleanupDate = DateOnly.MinValue;

    public DiagnosticLogger(PortablePaths paths)
    {
        _paths = paths;
    }

    public bool IsEnabled
    {
        get => _isEnabled;
        set => _isEnabled = value;
    }

    public void Info(string category, string message)
    {
        if (!_isEnabled) return;
        Write("INFO", category, message);
    }

    public void Warn(string category, string message)
    {
        if (!_isEnabled) return;
        Write("WARN", category, message);
    }

    public void Error(string category, string message, Exception? ex = null)
    {
        if (!_isEnabled) return;
        var full = ex is null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}";
        Write("ERROR", category, full);
    }

    /// <summary>
    /// Always records unhandled crashes / fatal errors even when routine diagnostic logging is disabled.
    /// </summary>
    public void Fatal(string category, string message, Exception? ex = null)
    {
        var full = ex is null ? message : $"{message} | {ex}";
        Write("FATAL", category, full);
    }

    private void Write(string level, string category, string message)
    {
        lock (_lock)
        {
            try
            {
                Directory.CreateDirectory(_paths.LogsDirectory);
                var now = DateTime.Now;
                var today = DateOnly.FromDateTime(now);
                if (today != _lastCleanupDate)
                {
                    _lastCleanupDate = today;
                    CleanupOldLogsLocked(now.AddDays(-RetainDays));
                }

                var logFile = Path.Combine(_paths.LogsDirectory, $"stool-{now:yyyyMMdd}.log");
                if (File.Exists(logFile) && new FileInfo(logFile).Length >= MaxDailyLogBytes)
                {
                    var rotated = Path.Combine(_paths.LogsDirectory, $"stool-{now:yyyyMMdd}.prev.log");
                    File.Move(logFile, rotated, overwrite: true);
                }

                var line = $"{now:HH:mm:ss.fff} [{level}] [{category}] {message}{Environment.NewLine}";
                File.AppendAllText(logFile, line, Encoding.UTF8);
            }
            catch
            {
                // Diagnostic logging must never crash the application.
            }
        }
    }

    private void CleanupOldLogsLocked(DateTime cutoff)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_paths.LogsDirectory, "stool-*.log"))
            {
                if (File.GetLastWriteTime(file) < cutoff)
                {
                    File.Delete(file);
                }
            }
        }
        catch
        {
        }
    }
}
