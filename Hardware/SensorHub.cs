using System.Runtime.InteropServices;
using LibreHardwareMonitor.Hardware;

namespace OmenTuner.Hardware;

/// <summary>
/// Reads every temperature/load/power sensor on the machine.
/// Prefers the LibreHardwareMonitor kernel driver, but that driver reports 0 for several
/// Ryzen mobile sensors on this platform, so implausible readings are discarded and
/// filled in from the HP BIOS, nvidia-smi and Windows performance counters instead.
/// </summary>
public sealed class SensorHub : IDisposable
{
    /// <summary>
    /// Reading SMART data and battery capacity is slow and those values barely move,
    /// so they are refreshed only every Nth poll instead of every one.
    /// </summary>
    private const int SlowRefreshEveryTicks = 8;

    private readonly Computer _computer;
    private readonly object _gate = new();
    private bool _opened;
    private bool _disposed;
    private long _tick;

    private NvidiaSmi.Reading? _cachedSmi;
    private DateTime _lastSmiPoll = DateTime.MinValue;

    public bool DriverAvailable { get; private set; }
    public string? DriverError { get; private set; }

    /// <summary>Set by the caller so the fallback path can still report a CPU temperature.</summary>
    public OmenBios? Bios { get; set; }

    public SensorHub()
    {
        _computer = new Computer
        {
            IsCpuEnabled = true,
            IsGpuEnabled = true,
            IsMemoryEnabled = true,
            // This laptop exposes no SuperIO/LPC sensors, and probing for them is the most
            // invasive thing the driver does — nothing is lost by leaving it off.
            IsMotherboardEnabled = false,
            IsStorageEnabled = true,
            IsBatteryEnabled = true,
            IsControllerEnabled = false,
            IsNetworkEnabled = false,
            IsPsuEnabled = false,
        };
    }

    public void Open()
    {
        lock (_gate)
        {
            if (_opened) return;
            try
            {
                _computer.Open();
                _opened = true;
                foreach (var hw in _computer.Hardware) UpdateTree(hw);

                DriverAvailable = _computer.Hardware
                    .SelectMany(EnumerateSensors)
                    .Any(s => s.SensorType == SensorType.Temperature && Plausible(s.Value) is not null);

                if (!DriverAvailable)
                    DriverError = "Драйвер мониторинга не отдаёт температуры. Возможные причины: включена " +
                                  "изоляция ядра (Memory Integrity) или драйвер заблокирован. " +
                                  "Данные берутся из BIOS и nvidia-smi.";
            }
            catch (Exception ex)
            {
                DriverAvailable = false;
                DriverError = $"Не удалось запустить мониторинг: {ex.Message}. Используется резервный источник.";
            }
        }
    }

    private static IEnumerable<ISensor> EnumerateSensors(IHardware hw)
    {
        foreach (var s in hw.Sensors) yield return s;
        foreach (var sub in hw.SubHardware)
            foreach (var s in EnumerateSensors(sub))
                yield return s;
    }

    /// <summary>Rejects the zeroes and absurd values this platform's driver reports for dead sensors.</summary>
    private static float? Plausible(float? value) => value is > 0 and < 125 ? value : null;

    private static float? Positive(float? value) => value is > 0 ? value : null;

    /// <summary>Takes one consistent reading. Call from a background thread.</summary>
    public SensorSnapshot Read()
    {
        var snap = new SensorSnapshot();

        lock (_gate)
        {
            if (_opened)
            {
                try
                {
                    bool slowCycle = _tick++ % SlowRefreshEveryTicks == 0;

                    foreach (var hw in _computer.Hardware)
                    {
                        // Skipping Update leaves the previous readings in place, which is
                        // exactly what we want for these slow-moving values.
                        if (slowCycle || !IsSlowMoving(hw.HardwareType))
                            UpdateTree(hw);

                        Collect(hw, snap);
                    }
                }
                catch (Exception ex)
                {
                    DriverError = $"Ошибка чтения сенсоров: {ex.Message}";
                }
            }
        }

        ApplyFallbacks(snap);
        return snap;
    }

    private static bool IsSlowMoving(HardwareType type) =>
        type is HardwareType.Storage or HardwareType.Battery;

    private static void UpdateTree(IHardware hw)
    {
        hw.Update();
        foreach (var sub in hw.SubHardware) UpdateTree(sub);
    }

    private void Collect(IHardware hw, SensorSnapshot snap)
    {
        switch (hw.HardwareType)
        {
            case HardwareType.Cpu:
                CollectCpu(hw, snap);
                break;
            case HardwareType.GpuNvidia:
                CollectDiscreteGpu(hw, snap);
                break;
            case HardwareType.GpuAmd:
            case HardwareType.GpuIntel:
                CollectIntegratedGpu(hw, snap);
                break;
            case HardwareType.Memory:
                CollectMemory(hw, snap);
                break;
            case HardwareType.Storage:
                CollectStorage(hw, snap);
                break;
            case HardwareType.Battery:
                CollectBattery(hw, snap);
                break;
        }
    }

    private static void CollectCpu(IHardware hw, SensorSnapshot snap)
    {
        var sensors = EnumerateSensors(hw).ToList();

        snap.CpuTemp =
            Find(sensors, SensorType.Temperature, "Core (Tctl/Tdie)")
            ?? Find(sensors, SensorType.Temperature, "CPU Package")
            ?? Find(sensors, SensorType.Temperature, "Core (Tdie)")
            ?? Find(sensors, SensorType.Temperature, "CCD1 (Tdie)")
            ?? sensors.Where(s => s.SensorType == SensorType.Temperature)
                      .Select(s => Plausible(s.Value))
                      .Where(v => v.HasValue)
                      .DefaultIfEmpty(null)
                      .Max();

        snap.CpuLoad = Find(sensors, SensorType.Load, "CPU Total");

        snap.CpuPowerW = Positive(FindRaw(sensors, SensorType.Power, "Package"))
                         ?? Positive(FindRaw(sensors, SensorType.Power, "CPU Package"));

        var coreClocks = sensors
            .Where(s => s.SensorType == SensorType.Clock && s.Name.StartsWith("Core #", StringComparison.Ordinal)
                        && !s.Name.Contains("Effective", StringComparison.Ordinal))
            .Select(s => Positive(s.Value))
            .Where(v => v.HasValue)
            .Select(v => v!.Value)
            .ToArray();

        if (coreClocks.Length > 0)
        {
            snap.CoreClocks = coreClocks;
            snap.CpuClockMhz = coreClocks.Max();
        }

        var coreLoads = sensors
            .Where(s => s.SensorType == SensorType.Load &&
                        s.Name.StartsWith("CPU Core #", StringComparison.Ordinal))
            .Select(s => s.Value)
            .Where(v => v.HasValue)
            .Select(v => v!.Value)
            .ToArray();

        if (coreLoads.Length > 0) snap.CoreLoads = coreLoads;
    }

    private static void CollectDiscreteGpu(IHardware hw, SensorSnapshot snap)
    {
        var sensors = EnumerateSensors(hw).ToList();
        snap.GpuName = hw.Name;
        snap.GpuTemp = Find(sensors, SensorType.Temperature, "GPU Core");
        snap.GpuHotspot = Find(sensors, SensorType.Temperature, "GPU Hot Spot");
        snap.GpuLoad = FindRaw(sensors, SensorType.Load, "GPU Core");
        snap.GpuClockMhz = Positive(FindRaw(sensors, SensorType.Clock, "GPU Core"));
        snap.GpuPowerW = Positive(FindRaw(sensors, SensorType.Power, "GPU Package"))
                         ?? Positive(FindRaw(sensors, SensorType.Power, "GPU Power"));
        snap.GpuMemUsedMb = FindRaw(sensors, SensorType.SmallData, "GPU Memory Used");
        snap.GpuMemTotalMb = FindRaw(sensors, SensorType.SmallData, "GPU Memory Total");
    }

    private static void CollectIntegratedGpu(IHardware hw, SensorSnapshot snap)
    {
        var sensors = EnumerateSensors(hw).ToList();
        snap.IgpuTemp ??= Find(sensors, SensorType.Temperature, "GPU Core")
                          ?? Find(sensors, SensorType.Temperature, "GPU Temperature");
        snap.IgpuLoad ??= FindRaw(sensors, SensorType.Load, "GPU Core");
    }

    private static void CollectMemory(IHardware hw, SensorSnapshot snap)
    {
        // LibreHardwareMonitor exposes both "Total Memory" (physical) and "Virtual Memory";
        // only the physical one belongs on the dashboard.
        if (hw.Name.Contains("Virtual", StringComparison.OrdinalIgnoreCase)) return;

        var sensors = EnumerateSensors(hw).ToList();
        snap.RamLoadPercent = FindRaw(sensors, SensorType.Load, "Memory");

        var used = FindRaw(sensors, SensorType.Data, "Memory Used");
        var available = FindRaw(sensors, SensorType.Data, "Memory Available");

        snap.RamUsedGb = used;
        if (used.HasValue && available.HasValue) snap.RamTotalGb = used + available;
    }

    /// <summary>Threshold sensors describe limits, not the current state, and must not be read as temperatures.</summary>
    private static bool IsThreshold(string name) =>
        name.Contains("Warning", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Critical", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Limit", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Max", StringComparison.OrdinalIgnoreCase);

    private static void CollectStorage(IHardware hw, SensorSnapshot snap)
    {
        var sensors = EnumerateSensors(hw).ToList();

        // NVMe drives report "Composite Temperature"; SATA drives report plain "Temperature".
        float? temperature =
            Find(sensors, SensorType.Temperature, "Composite Temperature")
            ?? Find(sensors, SensorType.Temperature, "Temperature")
            ?? sensors.Where(s => s.SensorType == SensorType.Temperature && !IsThreshold(s.Name))
                      .Select(s => Plausible(s.Value))
                      .Where(v => v.HasValue)
                      .DefaultIfEmpty(null)
                      .Max();

        var item = new StorageInfo(
            Name: hw.Name,
            TemperatureC: temperature,
            UsedPercent: FindRaw(sensors, SensorType.Load, "Used Space"),
            RemainingLifePercent: FindRaw(sensors, SensorType.Level, "Life")
                                  ?? FindRaw(sensors, SensorType.Level, "Remaining Life"));

        snap.Storage = snap.Storage.Append(item).ToList();
    }

    private static void CollectBattery(IHardware hw, SensorSnapshot snap)
    {
        var sensors = EnumerateSensors(hw).ToList();

        // LibreHardwareMonitor reports battery energy in mWh.
        float? designed = FindRaw(sensors, SensorType.Energy, "Designed Capacity");
        float? full = FindRaw(sensors, SensorType.Energy, "Fully-Charged Capacity")
                      ?? FindRaw(sensors, SensorType.Energy, "Full Charged Capacity");
        float? remainingMinutes = FindRaw(sensors, SensorType.TimeSpan, "Remaining Time (Estimated)");

        var power = ReadPowerStatus();

        snap.Battery = new BatteryInfo(
            ChargePercent: FindRaw(sensors, SensorType.Level, "Charge Level") ?? power.ChargePercent,
            Voltage: FindRaw(sensors, SensorType.Voltage, "Voltage"),
            ChargeRateW: FindRaw(sensors, SensorType.Power, "Charge Rate"),
            DischargeRateW: FindRaw(sensors, SensorType.Power, "Discharge Rate"),
            DesignedCapacityWh: designed.HasValue ? designed / 1000f : null,
            FullChargedCapacityWh: full.HasValue ? full / 1000f : null,
            DegradationPercent: FindRaw(sensors, SensorType.Level, "Degradation Level"),
            OnAcPower: power.OnAc,
            Remaining: remainingMinutes is > 0
                ? TimeSpan.FromSeconds(remainingMinutes.Value)
                : power.Remaining);
    }

    /// <summary>Fills anything the driver could not provide from BIOS, nvidia-smi and Windows counters.</summary>
    private void ApplyFallbacks(SensorSnapshot snap)
    {
        // The battery controller is the only thing on the machine that measures total draw.
        var power = PowerDraw.Read();
        snap.SystemPowerW = power.SystemWatts;
        snap.OnAcPower = power.OnAcPower;

        if (snap.Battery is { } battery)
        {
            snap.Battery = battery with
            {
                ChargeRateW = battery.ChargeRateW ?? power.ChargeWatts,
                DischargeRateW = battery.DischargeRateW ?? power.SystemWatts,
                OnAcPower = battery.OnAcPower ?? power.OnAcPower,
                Voltage = battery.Voltage ?? power.BatteryVolts,
            };
        }

        if (snap.CpuTemp is null && Bios is { IsAvailable: true })
        {
            try
            {
                snap.CpuTemp = Bios.GetCpuTemperature();
                snap.CpuTempFromBios = snap.CpuTemp.HasValue;
            }
            catch
            {
                // BIOS busy — skip this cycle.
            }
        }

        // The driver reports null core clocks on Ryzen mobile; derive from the boost ratio instead.
        snap.CpuClockMhz ??= CpuClockCounter.CurrentMhz();

        if (snap.GpuTemp is null)
        {
            // nvidia-smi spawns a process, so throttle it well below the UI refresh rate.
            if (DateTime.UtcNow - _lastSmiPoll > TimeSpan.FromSeconds(3))
            {
                _lastSmiPoll = DateTime.UtcNow;
                _cachedSmi = NvidiaSmi.Query();
            }

            if (_cachedSmi is { } smi)
            {
                snap.GpuTemp = smi.TemperatureC;
                snap.GpuLoad ??= smi.LoadPercent;
                snap.GpuClockMhz ??= smi.ClockMhz;
                snap.GpuPowerW ??= smi.PowerW;
                snap.GpuMemUsedMb ??= smi.MemUsedMb;
                snap.GpuMemTotalMb ??= smi.MemTotalMb;
                snap.GpuName ??= smi.Name;
            }
        }
    }

    /// <summary>Temperature lookup: applies the plausibility filter.</summary>
    private static float? Find(IEnumerable<ISensor> sensors, SensorType type, string name) =>
        Plausible(FindRaw(sensors, type, name));

    /// <summary>Raw lookup for values where zero is a legitimate reading.</summary>
    private static float? FindRaw(IEnumerable<ISensor> sensors, SensorType type, string name) =>
        sensors.FirstOrDefault(s => s.SensorType == type &&
                                    string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))?.Value;

    /// <summary>Full sensor listing, used by the diagnostics view.</summary>
    public IEnumerable<(string Hardware, string Sensor, SensorType Type, float? Value)> DumpAll()
    {
        lock (_gate)
        {
            if (!_opened) yield break;
            foreach (var hw in _computer.Hardware)
                foreach (var s in EnumerateSensors(hw))
                    yield return (hw.Name, s.Name, s.SensorType, s.Value);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_gate)
        {
            try { if (_opened) _computer.Close(); } catch { /* driver already unloaded */ }
            _opened = false;
        }
    }

    // ------------------------------------------------------------ power state

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte AcLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    private static (bool? OnAc, float? ChargePercent, TimeSpan? Remaining) ReadPowerStatus()
    {
        try
        {
            if (!GetSystemPowerStatus(out var status)) return (null, null, null);

            bool? onAc = status.AcLineStatus switch { 0 => false, 1 => true, _ => null };
            float? charge = status.BatteryLifePercent <= 100 ? status.BatteryLifePercent : null;
            TimeSpan? remaining = status.BatteryLifeTime > 0
                ? TimeSpan.FromSeconds(status.BatteryLifeTime)
                : null;

            return (onAc, charge, remaining);
        }
        catch
        {
            return (null, null, null);
        }
    }

}
