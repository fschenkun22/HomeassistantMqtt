using System.Diagnostics;
using System.Text;

namespace WinMqttAgent;

internal static class StartupTaskManager
{
    public const string TaskName = "WinMqttAgent_AutoStart";

    public static bool IsEnabled()
    {
        var result = RunSchtasks($"/Query /TN \"{TaskName}\"");
        return result.ExitCode == 0;
    }

    public static void Enable(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath))
        {
            throw new ArgumentException("Executable path is empty.", nameof(exePath));
        }

        var fullPath = Path.GetFullPath(exePath);
        var taskRun = $"\\\"{fullPath}\\\" --wait-instance";
        var args = $"/Create /TN \"{TaskName}\" /TR \"{taskRun}\" /SC ONLOGON /RL HIGHEST /F";
        var result = RunSchtasks(args);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Failed to create startup task. ExitCode={result.ExitCode}. {result.Output}".Trim());
        }
    }

    public static void Disable()
    {
        var result = RunSchtasks($"/Delete /TN \"{TaskName}\" /F");
        if (result.ExitCode == 0)
        {
            return;
        }

        // "task not found" should be treated as already disabled.
        if (result.Output.Contains("cannot find", StringComparison.OrdinalIgnoreCase) ||
            result.Output.Contains("找不到", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        throw new InvalidOperationException(
            $"Failed to delete startup task. ExitCode={result.ExitCode}. {result.Output}".Trim());
    }

    private static (int ExitCode, string Output) RunSchtasks(string arguments)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };

        process.Start();
        var outputBuilder = new StringBuilder();
        outputBuilder.Append(process.StandardOutput.ReadToEnd());
        outputBuilder.Append(process.StandardError.ReadToEnd());
        process.WaitForExit();

        return (process.ExitCode, outputBuilder.ToString().Trim());
    }
}
