using System.Diagnostics;

namespace WinMqttAgent;

internal static class AppPaths
{
    private static readonly Lazy<string> BaseDirectoryLazy = new(ResolveBaseDirectory, isThreadSafe: true);

    public static string BaseDirectory => BaseDirectoryLazy.Value;

    private static string ResolveBaseDirectory()
    {
        var exeDirectory = GetExecutableDirectory();
        var appDataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "WinMqttAgent");
        var tempDirectory = Path.Combine(Path.GetTempPath(), "WinMqttAgent");

        foreach (var candidate in new[] { exeDirectory, appDataDirectory, tempDirectory })
        {
            if (TryEnsureWritable(candidate))
            {
                return candidate;
            }
        }

        return Path.Combine(Environment.CurrentDirectory, "WinMqttAgent");
    }

    private static string GetExecutableDirectory()
    {
        try
        {
            var baseDirectory = AppContext.BaseDirectory;
            if (!string.IsNullOrWhiteSpace(baseDirectory))
            {
                return Path.GetFullPath(baseDirectory);
            }
        }
        catch
        {
            // Ignore and try next strategy.
        }

        try
        {
            var processPath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(processPath))
            {
                return Path.GetDirectoryName(processPath) ?? Environment.CurrentDirectory;
            }
        }
        catch
        {
            // Ignore and try next strategy.
        }

        try
        {
            var modulePath = Process.GetCurrentProcess().MainModule?.FileName;
            if (!string.IsNullOrWhiteSpace(modulePath))
            {
                return Path.GetDirectoryName(modulePath) ?? Environment.CurrentDirectory;
            }
        }
        catch
        {
            // Ignore and use current directory.
        }

        return Environment.CurrentDirectory;
    }

    private static bool TryEnsureWritable(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var testFile = Path.Combine(directory, $".write-test-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(testFile, "ok");
            File.Delete(testFile);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
