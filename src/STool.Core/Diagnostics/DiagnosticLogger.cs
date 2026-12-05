using System.Text;
using STool.Core.Configuration;

namespace STool.Core.Diagnostics;

public sealed class DiagnosticLogger
{
    private readonly PortablePaths _paths;
    private readonly object _lock = new();

    public DiagnosticLogger(PortablePaths paths)
    {
        _paths = paths;
    }

    public bool IsEnabled { get; set; }

    public void Info(string category, string message)
    {
        if (!IsEnabled) return;
        Write("INFO", category, message);
    }

    public void Warn(string category, string message)
    {
        if (!IsEnabled) return;
        Write("WARN", category, message);
    }

    public void Error(string category, string message, Exception? ex = null)
    {
        var full = ex is null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}";
        Write("ERROR", category, full);
    }

    private void Write(string level, string category, string message)
    {
        lock (_lock)
        {
            try
            {
                Directory.CreateDirectory(_paths.LogsDirectory);
                var logFile = Path.Combine(_paths.LogsDirectory, $"stool-{DateTime.Now:yyyyMMdd}.log");
                var line = $"{DateTime.Now:HH:mm:ss.fff} [{level}] [{category}] {message}{Environment.NewLine}";
                File.AppendAllText(logFile, line, Encoding.UTF8);
            }
            catch
            {
                // Diagnostic logging must never crash the application.
            }
        }
    }
}
