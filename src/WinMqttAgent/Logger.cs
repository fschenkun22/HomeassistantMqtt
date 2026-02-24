using System.Linq;

namespace WinMqttAgent;

public sealed class Logger : IDisposable
{
    private readonly object _sync = new();
    private readonly string _logDirectory;
    private StreamWriter? _writer;
    private DateOnly _currentDate;

    public Logger()
    {
        _logDirectory = Path.Combine(AppPaths.BaseDirectory, "logs");

        Directory.CreateDirectory(_logDirectory);
    }

    public string LogDirectory => _logDirectory;

    public void Info(string message)
    {
        Write("INFO", message);
    }

    public void Warn(string message)
    {
        Write("WARN", message);
    }

    public void Warn(string message, Exception? exception)
    {
        Write("WARN", message, exception);
    }

    public void Error(string message, Exception? exception = null)
    {
        Write("ERROR", message, exception);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _writer?.Dispose();
            _writer = null;
        }
    }

    private void Write(string level, string message, Exception? exception = null)
    {
        lock (_sync)
        {
            EnsureWriter();

            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}";
            _writer!.WriteLine(line);

            if (exception is not null)
            {
                _writer.WriteLine(exception.ToString());
            }
        }
    }

    private void EnsureWriter()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        if (_writer is not null && today == _currentDate)
        {
            return;
        }

        _writer?.Dispose();
        _currentDate = today;

        var filePath = Path.Combine(_logDirectory, $"winmqttagent-{today:yyyyMMdd}.log");
        _writer = new StreamWriter(new FileStream(
            filePath,
            FileMode.Append,
            FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete))
        {
            AutoFlush = true
        };

        CleanupOldLogs();
    }

    private void CleanupOldLogs()
    {
        var files = Directory.GetFiles(_logDirectory, "winmqttagent-*.log");
        if (files.Length <= 14)
        {
            return;
        }

        foreach (var oldFile in files.OrderBy(path => path).Take(files.Length - 14))
        {
            try
            {
                File.Delete(oldFile);
            }
            catch
            {
                // Ignore deletion failures for old log files.
            }
        }
    }
}
