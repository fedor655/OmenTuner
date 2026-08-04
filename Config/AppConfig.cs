using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using OmenTuner.Control;
using OmenTuner.Hardware;

namespace OmenTuner.Config;

public enum FanMode
{
    /// <summary>Hands control back to the firmware.</summary>
    Auto,
    /// <summary>Firmware "max fan" switch — both fans flat out.</summary>
    Max,
    /// <summary>Fixed user-chosen speed, re-applied continuously.</summary>
    Manual,
    /// <summary>Speed derived from temperature via <see cref="FanCurve"/>.</summary>
    Curve,
}

public sealed class AppConfig
{
    // ---- fan control
    public FanMode Mode { get; set; } = FanMode.Auto;
    public int ManualFan1Percent { get; set; } = 40;
    public int ManualFan2Percent { get; set; } = 40;
    public bool LinkFans { get; set; } = true;
    public FanCurve Curve { get; set; } = new();

    /// <summary>Above this temperature the fans go to 100% regardless of mode or curve.</summary>
    public int SafetyTempC { get; set; } = 92;

    /// <summary>Poll/re-apply period. The firmware drops manual levels after a few seconds.</summary>
    public int UpdateIntervalMs { get; set; } = 1500;

    /// <summary>Percentages below this are sent as 0 (firmware auto) since fans cannot spin that slowly.</summary>
    public int MinEffectivePercent { get; set; } = 8;

    // ---- firmware settings
    public PerformanceMode PerformanceMode { get; set; } = PerformanceMode.Default;
    public GpuPowerLevel GpuPower { get; set; } = GpuPowerLevel.Maximum;
    public bool ApplyPerformanceModeOnStart { get; set; }
    public bool ApplyGpuPowerOnStart { get; set; }

    /// <summary>Null means "detect from the firmware's thermal policy version".</summary>
    public bool? LegacyPerformanceModes { get; set; }

    // ---- app behaviour
    public bool StartMinimised { get; set; }
    public bool MinimiseToTray { get; set; } = true;
    public bool RestoreModeOnStart { get; set; } = true;
    public string TrayMetric { get; set; } = "cpu"; // cpu | gpu | fan

    // ------------------------------------------------------------------ io

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string Directory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OmenTuner");

    public static string FilePath => Path.Combine(Directory, "config.json");

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json, Options);
                if (cfg is not null)
                {
                    cfg.Curve.Normalise();
                    cfg.Sanitise();
                    return cfg;
                }
            }
        }
        catch
        {
            // Corrupt or unreadable config must never stop the app from starting.
        }

        return new AppConfig();
    }

    public void Save()
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Options));
        }
        catch
        {
            // Losing settings is preferable to crashing on shutdown.
        }
    }

    private void Sanitise()
    {
        ManualFan1Percent = Math.Clamp(ManualFan1Percent, 0, 100);
        ManualFan2Percent = Math.Clamp(ManualFan2Percent, 0, 100);
        SafetyTempC = Math.Clamp(SafetyTempC, 70, 105);
        UpdateIntervalMs = Math.Clamp(UpdateIntervalMs, 500, 10000);
        MinEffectivePercent = Math.Clamp(MinEffectivePercent, 0, 50);
    }
}
