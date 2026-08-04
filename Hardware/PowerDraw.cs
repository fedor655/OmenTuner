using System.Management;

namespace OmenTuner.Hardware;

public readonly record struct PowerReading(
    float? SystemWatts,
    bool? OnAcPower,
    bool Charging,
    bool Discharging,
    float? BatteryVolts,
    float? ChargeWatts);

/// <summary>
/// Whole-machine power draw, read from the battery controller.
/// While running on battery the pack's discharge rate *is* the laptop's total consumption.
/// On mains there is no equivalent sensor — nothing measures what the adapter delivers —
/// so total draw is simply unavailable and callers must show component figures instead.
/// </summary>
public static class PowerDraw
{
    private static readonly object Gate = new();
    private static readonly TimeSpan MinInterval = TimeSpan.FromMilliseconds(900);

    private static PowerReading _cached;
    private static DateTime _lastPoll = DateTime.MinValue;
    private static bool _unavailable;

    public static PowerReading Read()
    {
        lock (Gate)
        {
            if (_unavailable) return default;
            if (DateTime.UtcNow - _lastPoll < MinInterval) return _cached;
            _lastPoll = DateTime.UtcNow;

            try
            {
                using var searcher = new ManagementObjectSearcher(
                    @"\\.\root\wmi", "SELECT * FROM BatteryStatus");

                foreach (var o in searcher.Get())
                {
                    using var mo = (ManagementObject)o;

                    bool charging = ToBool(mo["Charging"]);
                    bool discharging = ToBool(mo["Discharging"]);
                    bool onAc = ToBool(mo["PowerOnline"]);

                    float? millivolts = Rate(mo["Voltage"]);
                    float? dischargeMw = Rate(mo["DischargeRate"]);
                    float? chargeMw = Rate(mo["ChargeRate"]);

                    _cached = new PowerReading(
                        SystemWatts: discharging && dischargeMw is > 0 ? dischargeMw / 1000f : null,
                        OnAcPower: onAc,
                        Charging: charging,
                        Discharging: discharging,
                        BatteryVolts: millivolts is > 0 ? millivolts / 1000f : null,
                        ChargeWatts: charging && chargeMw is > 0 ? chargeMw / 1000f : null);

                    return _cached;
                }

                _unavailable = true;
            }
            catch
            {
                // No battery, or the class is not exposed; stop retrying every tick.
                _unavailable = true;
            }

            return _cached;
        }
    }

    private static bool ToBool(object? value)
    {
        try { return value is not null && Convert.ToBoolean(value); }
        catch { return false; }
    }

    /// <summary>
    /// Rate fields are milliwatts, but report 0x80000000 ("unknown") when the controller
    /// has no figure — which reads back as either a huge unsigned or a negative signed value.
    /// </summary>
    private static float? Rate(object? value)
    {
        if (value is null) return null;
        try
        {
            long raw = Convert.ToInt64(value);
            if (raw <= 0 || raw >= 0x80000000L) return null;
            return raw > 300_000 ? null : raw; // sanity: no laptop pulls 300 W from its pack
        }
        catch
        {
            return null;
        }
    }
}
