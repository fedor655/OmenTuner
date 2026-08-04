using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace OmenTuner.Hardware;

/// <summary>
/// Fallback GPU reader used only when the sensor kernel driver is unavailable.
/// Shells out to nvidia-smi, so it is polled sparingly.
/// </summary>
public static class NvidiaSmi
{
    private static readonly string[] CandidatePaths =
    {
        @"C:\Windows\System32\nvidia-smi.exe",
        @"C:\Program Files\NVIDIA Corporation\NVSMI\nvidia-smi.exe",
    };

    private static string? _resolved;
    private static bool _resolveAttempted;

    public static bool IsAvailable => ResolvePath() is not null;

    private static string? ResolvePath()
    {
        if (_resolveAttempted) return _resolved;
        _resolveAttempted = true;
        _resolved = CandidatePaths.FirstOrDefault(File.Exists);
        return _resolved;
    }

    public readonly record struct Reading(
        float? TemperatureC,
        float? LoadPercent,
        float? ClockMhz,
        float? PowerW,
        float? MemUsedMb,
        float? MemTotalMb,
        string? Name);

    public static Reading? Query()
    {
        var exe = ResolvePath();
        if (exe is null) return null;

        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                Arguments = "--query-gpu=name,temperature.gpu,utilization.gpu,clocks.sm," +
                            "power.draw,memory.used,memory.total --format=csv,noheader,nounits",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using var p = Process.Start(psi);
            if (p is null) return null;

            var output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(3000))
            {
                try { p.Kill(); } catch { /* already gone */ }
                return null;
            }

            var line = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (line is null) return null;

            var f = line.Split(',').Select(s => s.Trim()).ToArray();
            if (f.Length < 7) return null;

            return new Reading(
                TemperatureC: ParseFloat(f[1]),
                LoadPercent: ParseFloat(f[2]),
                ClockMhz: ParseFloat(f[3]),
                PowerW: ParseFloat(f[4]),
                MemUsedMb: ParseFloat(f[5]),
                MemTotalMb: ParseFloat(f[6]),
                Name: string.IsNullOrWhiteSpace(f[0]) ? null : f[0]);
        }
        catch
        {
            return null;
        }
    }

    private static float? ParseFloat(string s) =>
        float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
}
