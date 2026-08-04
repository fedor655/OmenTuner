using System.Management;

namespace OmenTuner.Hardware;

/// <summary>
/// Effective CPU frequency derived from Windows performance counters.
/// Needed because the sensor driver reports no core clocks at all on this Ryzen mobile part:
/// current MHz = base MHz × (% processor performance / 100), which correctly exceeds base under boost.
/// </summary>
public static class CpuClockCounter
{
    private static readonly object Gate = new();
    private static readonly TimeSpan MinInterval = TimeSpan.FromMilliseconds(900);

    private static float? _cached;
    private static DateTime _lastPoll = DateTime.MinValue;
    private static bool _unavailable;

    public static float? CurrentMhz()
    {
        lock (Gate)
        {
            if (_unavailable) return null;
            if (DateTime.UtcNow - _lastPoll < MinInterval) return _cached;
            _lastPoll = DateTime.UtcNow;

            try
            {
                using var searcher = new ManagementObjectSearcher(
                    "SELECT Name, PercentProcessorPerformance, ProcessorFrequency " +
                    "FROM Win32_PerfFormattedData_Counters_ProcessorInformation");

                ManagementObject? total = null;
                foreach (var o in searcher.Get())
                {
                    var mo = (ManagementObject)o;
                    if (mo["Name"]?.ToString()?.EndsWith("_Total", StringComparison.Ordinal) == true)
                    {
                        total = mo;
                        break;
                    }
                    mo.Dispose();
                }

                if (total is null)
                {
                    _unavailable = true;
                    return null;
                }

                using (total)
                {
                    double percent = Convert.ToDouble(total["PercentProcessorPerformance"]);
                    double baseMhz = Convert.ToDouble(total["ProcessorFrequency"]);

                    _cached = baseMhz > 0 && percent > 0
                        ? (float)(baseMhz * percent / 100.0)
                        : null;
                }
            }
            catch
            {
                // Perf counters can be disabled or corrupt; stop trying rather than retry every tick.
                _unavailable = true;
                _cached = null;
            }

            return _cached;
        }
    }
}
