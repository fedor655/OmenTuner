using System.Management;

namespace OmenTuner.Hardware;

/// <summary>Static machine identity, queried once and cached.</summary>
public static class SystemProbe
{
    private static readonly Lazy<string> LazyModel = new(() =>
        First("Win32_ComputerSystem", "Model") ?? "Неизвестная модель");

    private static readonly Lazy<string> LazyCpu = new(() =>
        First("Win32_Processor", "Name") ?? "—");

    private static readonly Lazy<string> LazyBios = new(() =>
        First("Win32_BIOS", "SMBIOSBIOSVersion") ?? "—");

    private static readonly Lazy<string> LazyGpu = new(() =>
    {
        var names = All("Win32_VideoController", "Name")
            .Where(n => !n.Contains("Virtual", StringComparison.OrdinalIgnoreCase))
            .ToList();

        // Prefer the discrete adapter when both are present.
        return names.FirstOrDefault(n => n.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
               ?? names.FirstOrDefault()
               ?? "—";
    });

    public static string ModelName => LazyModel.Value;
    public static string CpuName => LazyCpu.Value;
    public static string BiosVersion => LazyBios.Value;
    public static string GpuName => LazyGpu.Value;

    private static string? First(string wmiClass, string property) =>
        All(wmiClass, property).FirstOrDefault();

    private static IEnumerable<string> All(string wmiClass, string property)
    {
        List<string> results = new();
        try
        {
            using var searcher = new ManagementObjectSearcher($"SELECT {property} FROM {wmiClass}");
            foreach (var o in searcher.Get())
            {
                using var mo = (ManagementObject)o;
                if (mo[property]?.ToString() is { Length: > 0 } value)
                    results.Add(value.Trim());
            }
        }
        catch
        {
            // WMI unavailable — callers fall back to a placeholder.
        }
        return results;
    }
}
