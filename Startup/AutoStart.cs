using System.Diagnostics;

namespace OmenTuner.Startup;

/// <summary>
/// Elevated autostart. A Run-key entry cannot launch an admin-manifested app without
/// a UAC prompt at every logon, so a scheduled task with highest privileges is used instead.
/// </summary>
public static class AutoStart
{
    private const string TaskName = "OmenTuner";

    private static string ExecutablePath =>
        Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "OmenTuner.exe";

    public static bool IsEnabled()
    {
        var (exit, _) = RunSchtasks("/Query", "/TN", TaskName);
        return exit == 0;
    }

    public static (bool Ok, string Message) Enable()
    {
        var (exit, output) = RunSchtasks(
            "/Create", "/TN", TaskName,
            "/TR", $"\"{ExecutablePath}\" --tray",
            "/SC", "ONLOGON",
            "/RL", "HIGHEST",
            "/F");

        return exit == 0
            ? (true, "Автозапуск включён.")
            : (false, $"Не удалось создать задачу автозапуска (код {exit}). {output.Trim()}");
    }

    public static (bool Ok, string Message) Disable()
    {
        var (exit, output) = RunSchtasks("/Delete", "/TN", TaskName, "/F");
        return exit == 0
            ? (true, "Автозапуск выключен.")
            : (false, $"Не удалось удалить задачу автозапуска (код {exit}). {output.Trim()}");
    }

    private static (int ExitCode, string Output) RunSchtasks(params string[] arguments)
    {
        try
        {
            // ArgumentList lets .NET handle the quoting; /TR carries nested quotes.
            var psi = new ProcessStartInfo("schtasks.exe")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            foreach (var argument in arguments) psi.ArgumentList.Add(argument);

            using var p = Process.Start(psi);
            if (p is null) return (-1, "не удалось запустить schtasks.exe");

            string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(10000);
            return (p.ExitCode, output);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }
}
