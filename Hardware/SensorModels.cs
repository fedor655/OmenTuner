namespace OmenTuner.Hardware;

public sealed record StorageInfo(string Name, float? TemperatureC, float? UsedPercent, float? RemainingLifePercent);

public sealed record BatteryInfo(
    float? ChargePercent,
    float? Voltage,
    float? ChargeRateW,
    float? DischargeRateW,
    float? DesignedCapacityWh,
    float? FullChargedCapacityWh,
    float? DegradationPercent,
    bool? OnAcPower,
    TimeSpan? Remaining)
{
    /// <summary>
    /// How much of the original capacity the pack has lost. Prefers the firmware's own
    /// degradation figure and falls back to comparing full-charge against design capacity.
    /// </summary>
    public float? WearPercent
    {
        get
        {
            if (DegradationPercent is { } d and >= 0) return d;
            if (DesignedCapacityWh is > 0 && FullChargedCapacityWh is > 0)
                return MathF.Max(0f, 100f - FullChargedCapacityWh.Value / DesignedCapacityWh.Value * 100f);
            return null;
        }
    }

    public bool IsCharging => OnAcPower == true && ChargePercent is null or < 99.5f;
}

/// <summary>One consistent reading of every sensor the app tracks.</summary>
public sealed class SensorSnapshot
{
    public DateTime Timestamp { get; init; } = DateTime.Now;

    // CPU
    public float? CpuTemp { get; set; }
    public float? CpuLoad { get; set; }
    public float? CpuClockMhz { get; set; }
    public float? CpuPowerW { get; set; }
    public float[]? CoreLoads { get; set; }
    public float[]? CoreClocks { get; set; }

    /// <summary>True when the CPU temperature came from the firmware rather than the sensor driver.</summary>
    public bool CpuTempFromBios { get; set; }

    // Discrete GPU
    public float? GpuTemp { get; set; }
    public float? GpuHotspot { get; set; }
    public float? GpuLoad { get; set; }
    public float? GpuClockMhz { get; set; }
    public float? GpuPowerW { get; set; }
    public float? GpuMemUsedMb { get; set; }
    public float? GpuMemTotalMb { get; set; }
    public string? GpuName { get; set; }

    // Integrated GPU
    public float? IgpuTemp { get; set; }
    public float? IgpuLoad { get; set; }

    // Memory
    public float? RamUsedGb { get; set; }
    public float? RamTotalGb { get; set; }
    public float? RamLoadPercent { get; set; }

    public IReadOnlyList<StorageInfo> Storage { get; set; } = Array.Empty<StorageInfo>();
    public BatteryInfo? Battery { get; set; }

    /// <summary>
    /// Whole-laptop draw in watts, measured by the battery controller. Only available while
    /// running on battery — nothing on the machine measures what the mains adapter delivers.
    /// </summary>
    public float? SystemPowerW { get; set; }

    public bool? OnAcPower { get; set; }

    // Fans (from the BIOS interface, not the sensor driver)
    public int? Fan1Rpm { get; set; }
    public int? Fan2Rpm { get; set; }

    /// <summary>Drives the custom fan curve: whichever of CPU/GPU is currently hotter.</summary>
    public float? HottestCoreTemp
    {
        get
        {
            float? a = CpuTemp, b = GpuTemp;
            if (a is null) return b;
            if (b is null) return a;
            return MathF.Max(a.Value, b.Value);
        }
    }
}
