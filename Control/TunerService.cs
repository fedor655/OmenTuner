using OmenTuner.Config;
using OmenTuner.Hardware;

namespace OmenTuner.Control;

/// <summary>
/// The app's engine: polls sensors, holds the chosen fan policy against the
/// firmware (which reverts manual levels after a few seconds), and exposes the
/// results to the UI. Everything here runs off the UI thread.
/// </summary>
public sealed class TunerService : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly TemperatureSmoother _smoother = new();
    private readonly object _stateGate = new();

    private Task? _loop;
    private FanMode _lastAppliedMode = FanMode.Auto;

    /// <summary>Set from the UI thread, consumed once by the control loop. 1 = re-apply now.</summary>
    private int _modeDirty = 1;
    private bool _disposed;

    // Fan setpoints are latched by the firmware, so they only need rewriting when they
    // change. The heartbeat exists purely to re-assert control after sleep/resume.
    private static readonly TimeSpan FanHeartbeat = TimeSpan.FromSeconds(20);
    private byte _lastLevel1;
    private byte _lastLevel2;
    private DateTime _lastFanWrite = DateTime.MinValue;

    /// <summary>Starts false so the first pass always asserts a known state.</summary>
    private bool _firmwareControlled;

    /// <summary>Slowest level the fans can actually turn at, taken from the stock table.</summary>
    private byte _minSpinLevel = 20;

    public AppConfig Config { get; }
    public OmenBios Bios { get; } = new();
    public SensorHub Sensors { get; } = new();

    /// <summary>Firmware fan curve; also tells us each fan's maximum level.</summary>
    public FanTable? FanTable { get; private set; }

    public int FanCount { get; private set; } = 2;
    public bool UsesLegacyPerformanceModes { get; private set; }
    public SystemDesignData? SystemData { get; private set; }

    public SensorSnapshot? Latest { get; private set; }
    public int AppliedFan1Percent { get; private set; }
    public int AppliedFan2Percent { get; private set; }
    public bool SafetyEngaged { get; private set; }
    public string? LastError { get; private set; }

    /// <summary>Raised on a background thread after every poll.</summary>
    public event Action<SensorSnapshot>? Updated;

    public event Action<string>? Notice;

    public bool FanControlAvailable => Bios.IsAvailable;

    public TunerService(AppConfig config)
    {
        Config = config;
        Sensors.Bios = Bios;
    }

    public void Start()
    {
        Bios.Connect();
        Sensors.Open();

        if (Bios.IsAvailable)
        {
            SafeBios(() =>
            {
                FanTable = Bios.GetFanTable();
                FanCount = Bios.GetFanCount() ?? FanTable?.FanCount ?? 2;
                SystemData = Bios.GetSystemDesignData();

                // The lowest non-zero entry in the stock table is the slowest speed the
                // hardware will actually hold; anything below it stalls the fan.
                var lowest = FanTable?.Levels
                    .Select(l => l.Fan1)
                    .Where(v => v > 0)
                    .DefaultIfEmpty((byte)20)
                    .Min();

                if (lowest is > 0) _minSpinLevel = lowest.Value;
            });

            UsesLegacyPerformanceModes =
                Config.LegacyPerformanceModes ?? (SystemData?.ThermalPolicyVersion ?? 0) == 0;

            if (Config.ApplyPerformanceModeOnStart)
                ApplyPerformanceMode(Config.PerformanceMode);

            if (Config.ApplyGpuPowerOnStart)
                ApplyGpuPower(Config.GpuPower);

            if (!Config.RestoreModeOnStart)
                Config.Mode = FanMode.Auto;
        }
        else
        {
            Notice?.Invoke(Bios.UnavailableReason ?? "Управление вентиляторами недоступно.");
        }

        NudgeFans();
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    private async Task LoopAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Config.UpdateIntervalMs));

        // Take a first reading immediately rather than waiting a whole period.
        Tick();

        try
        {
            while (await timer.WaitForNextTickAsync(token))
                Tick();
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private void Tick()
    {
        SensorSnapshot snap;
        try
        {
            snap = Sensors.Read();
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return;
        }

        if (Bios.IsAvailable)
        {
            SafeBios(() =>
            {
                var speeds = Bios.GetFanSpeeds();
                if (speeds is { Length: >= 2 })
                {
                    snap.Fan1Rpm = speeds[0];
                    snap.Fan2Rpm = speeds[1];
                }
            });

            try
            {
                ApplyFanPolicy(snap);
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
            }
        }

        Latest = snap;
        Updated?.Invoke(snap);
    }

    // ------------------------------------------------------------ fan policy

    private void ApplyFanPolicy(SensorSnapshot snap)
    {
        FanMode mode;
        lock (_stateGate) mode = Config.Mode;

        bool nudged = Interlocked.Exchange(ref _modeDirty, 0) == 1;
        bool transitioned = nudged || mode != _lastAppliedMode;
        _lastAppliedMode = mode;

        switch (mode)
        {
            case FanMode.Auto:
                // Only on entry: re-sending every tick would fight the firmware's own curve.
                if (transitioned)
                {
                    Bios.SetMaxFan(false);
                    Bios.ReleaseToFirmware();
                    _firmwareControlled = true;
                    _lastLevel1 = _lastLevel2 = 0;
                }
                SafetyEngaged = false;
                AppliedFan1Percent = 0;
                AppliedFan2Percent = 0;
                _smoother.Reset();
                break;

            case FanMode.Max:
                if (transitioned) Bios.SetMaxFan(true);
                SafetyEngaged = false;
                AppliedFan1Percent = 100;
                AppliedFan2Percent = 100;
                _smoother.Reset();
                break;

            case FanMode.Manual:
                if (transitioned) Bios.SetMaxFan(false);
                ApplyPercentages(Config.ManualFan1Percent, Config.ManualFan2Percent, snap);
                _smoother.Reset();
                break;

            case FanMode.Curve:
                if (transitioned)
                {
                    Bios.SetMaxFan(false);
                    _smoother.Reset();
                }

                float? temp = snap.HottestCoreTemp;
                if (temp is null)
                {
                    // No temperature source: fail safe by handing control back.
                    ReleaseToFirmware();
                    AppliedFan1Percent = AppliedFan2Percent = 0;
                    break;
                }

                float smoothed = _smoother.Push(temp.Value);
                int percent = Config.Curve.Evaluate(smoothed);
                ApplyPercentages(percent, percent, snap);
                break;
        }
    }

    private void ApplyPercentages(int fan1Percent, int fan2Percent, SensorSnapshot snap)
    {
        // Thermal backstop: ignore the user's setting if anything is genuinely too hot.
        float? hottest = snap.HottestCoreTemp;
        if (hottest >= Config.SafetyTempC)
        {
            fan1Percent = 100;
            fan2Percent = 100;
            SafetyEngaged = true;
        }
        else if (SafetyEngaged && hottest is not null && hottest < Config.SafetyTempC - 5)
        {
            SafetyEngaged = false;
        }
        else if (SafetyEngaged)
        {
            fan1Percent = 100;
            fan2Percent = 100;
        }

        // Below the floor, hand the fans back rather than commanding a standstill:
        // a level of 0 stops them outright and the firmware never intervenes.
        if (Math.Max(fan1Percent, fan2Percent) < Config.MinEffectivePercent)
        {
            ReleaseToFirmware();
            AppliedFan1Percent = 0;
            AppliedFan2Percent = 0;
            return;
        }

        byte max1 = FanTable?.MaxFan1 is > 0 ? FanTable.MaxFan1 : (byte)55;
        byte max2 = FanTable?.MaxFan2 is > 0 ? FanTable.MaxFan2 : (byte)55;

        WriteLevels(LevelFor(fan1Percent, max1), LevelFor(fan2Percent, max2));

        AppliedFan1Percent = fan1Percent;
        AppliedFan2Percent = fan2Percent;
    }

    private byte LevelFor(int percent, byte maxLevel)
    {
        percent = Math.Clamp(percent, 0, 100);
        int level = (int)Math.Round(maxLevel * percent / 100.0);

        // Never emit 0 here — that is "stop", not "slow".
        return (byte)Math.Clamp(level, Math.Min(_minSpinLevel, maxLevel), maxLevel);
    }

    /// <summary>
    /// Writes a setpoint only when it actually changes. The firmware latches it, so the
    /// periodic heartbeat exists solely to re-assert control after a sleep/resume cycle.
    /// </summary>
    private void WriteLevels(byte level1, byte level2)
    {
        bool changed = _firmwareControlled || level1 != _lastLevel1 || level2 != _lastLevel2;
        bool heartbeat = DateTime.UtcNow - _lastFanWrite > FanHeartbeat;

        if (!changed && !heartbeat) return;

        if (!Bios.SetFanLevels(level1, level2)) return;

        _lastLevel1 = level1;
        _lastLevel2 = level2;
        _lastFanWrite = DateTime.UtcNow;
        _firmwareControlled = false;
    }

    private void ReleaseToFirmware()
    {
        if (_firmwareControlled) return;
        if (!Bios.ReleaseToFirmware()) return;

        _firmwareControlled = true;
        _lastLevel1 = _lastLevel2 = 0;
    }

    /// <summary>Highest RPM either fan can be commanded to, for display purposes.</summary>
    public int MaxRpm => (FanTable?.MaxFan1 is > 0 ? FanTable.MaxFan1 : (byte)55) * 100;

    // -------------------------------------------------------------- commands

    public void SetMode(FanMode mode)
    {
        lock (_stateGate) Config.Mode = mode;
        NudgeFans();
    }

    /// <summary>Forces the next tick to re-send levels, e.g. after a slider moves.</summary>
    public void NudgeFans() => Interlocked.Exchange(ref _modeDirty, 1);

    public bool ApplyPerformanceMode(PerformanceMode mode)
    {
        if (!Bios.IsAvailable) return false;
        bool ok = false;
        SafeBios(() => ok = Bios.SetPerformanceMode(mode, UsesLegacyPerformanceModes));
        if (ok) Config.PerformanceMode = mode;
        return ok;
    }

    public bool ApplyGpuPower(GpuPowerLevel level)
    {
        if (!Bios.IsAvailable) return false;
        bool ok = false;
        SafeBios(() => ok = Bios.SetGpuPower(level));
        if (ok) Config.GpuPower = level;
        return ok;
    }

    /// <summary>
    /// Hands the fans back to the firmware. Always called before the app exits — without it
    /// the last setpoint would stay latched with nothing left running to adjust it.
    /// </summary>
    public void RestoreFirmwareControl()
    {
        if (!Bios.IsAvailable) return;
        SafeBios(() =>
        {
            Bios.SetMaxFan(false);
            Bios.ReleaseToFirmware();
            _firmwareControlled = true;
        });
    }

    private void SafeBios(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _cts.Cancel(); } catch { /* already disposed */ }
        try { _loop?.Wait(TimeSpan.FromSeconds(3)); } catch { /* best effort */ }

        RestoreFirmwareControl();

        Sensors.Dispose();
        Bios.Dispose();
        _cts.Dispose();
    }
}
