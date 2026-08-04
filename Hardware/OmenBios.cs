using System.Management;

namespace OmenTuner.Hardware;

/// <summary>Top-level command selector passed to the HP BIOS WMI entry point.</summary>
public enum BiosCmd : uint
{
    Default = 0x00020008,
    Keyboard = 0x00020009,
    Legacy = 0x00000001,
    GpuMode = 0x00000002,
}

/// <summary>
/// Sub-command ("CommandType") understood by <see cref="BiosCmd.Default"/>.
/// Values marked tentative are only ever issued as zero-payload reads; an
/// unsupported one simply comes back with return code 3.
/// </summary>
public enum BiosOp : uint
{
    GetFanCount = 0x10,
    SetPerformanceMode = 0x1A,
    GetGpuStatus = 0x21,
    SetGpuPower = 0x22,
    GetTemperature = 0x23,
    GetMaxFan = 0x26,
    SetMaxFan = 0x27,
    GetSystemData = 0x28,
    GetFanType = 0x2C,      // tentative
    GetFanLevel = 0x2D,
    SetFanLevel = 0x2E,
    GetFanTable = 0x2F,
    SetFanTable = 0x32,
    GetThrottling = 0x35,   // tentative
}

public enum GpuPowerLevel { Minimum, Medium, Maximum }

public enum PerformanceMode { Default, Performance, Cool, Quiet }

public readonly record struct FanTableEntry(byte Fan1, byte Fan2, byte Temperature);

public sealed record FanTable(int FanCount, IReadOnlyList<FanTableEntry> Levels)
{
    public byte MaxFan1 => Levels.Count == 0 ? (byte)0 : Levels.Max(l => l.Fan1);
    public byte MaxFan2 => Levels.Count == 0 ? (byte)0 : Levels.Max(l => l.Fan2);
}

public sealed record GpuPowerStatus(byte CustomTgp, byte Ppab, byte DState, byte PeakTemperature);

public sealed record SystemDesignData(
    ushort StatusFlags,
    byte ThermalPolicyVersion,
    byte SupportFlags,
    byte DefaultCpuPowerLimit4,
    byte BiosOc,
    byte GpuModeSwitch);

/// <summary>Outcome of one raw BIOS WMI round-trip.</summary>
public readonly struct BiosResult
{
    public uint ReturnCode { get; }
    public byte[] Data { get; }

    public BiosResult(uint returnCode, byte[] data)
    {
        ReturnCode = returnCode;
        Data = data;
    }

    public bool Ok => ReturnCode == 0;

    public string Describe() => ReturnCode switch
    {
        0 => "OK",
        1 => "общая ошибка",
        2 => "неверные параметры",
        3 => "команда не поддерживается",
        4 => "доступ запрещён",
        5 => "буфер слишком мал",
        6 => "функция отключена в BIOS",
        _ => $"код 0x{ReturnCode:X2}",
    };

    public string HexDump(int take = 16)
    {
        if (Data.Length == 0) return "<нет данных>";
        return string.Join(' ', Data.Take(take).Select(b => b.ToString("X2")));
    }
}

/// <summary>
/// Thin, synchronous wrapper over the HP OMEN <c>hpqBIntM</c> WMI BIOS interface —
/// the same channel Omen Gaming Hub uses. Every call requires an elevated process.
/// </summary>
public sealed class OmenBios : IDisposable
{
    /// <summary>Shared secret the firmware expects: ASCII "SECU".</summary>
    private static readonly byte[] Signature = { 0x53, 0x45, 0x43, 0x55 };

    private readonly object _gate = new();
    private ManagementScope? _scope;
    private ManagementObject? _bios;
    private ManagementClass? _inputClass;
    private bool _disposed;

    public bool IsAvailable { get; private set; }
    public string? UnavailableReason { get; private set; }

    /// <summary>Connects to the interface. Safe to call repeatedly; returns false with a reason on failure.</summary>
    public bool Connect()
    {
        lock (_gate)
        {
            if (IsAvailable) return true;
            try
            {
                _scope = new ManagementScope(@"\\.\root\wmi");
                _scope.Connect();

                _inputClass = new ManagementClass(_scope, new ManagementPath("hpqBDataIn"), null);

                using var searcher = new ManagementObjectSearcher(_scope, new ObjectQuery("SELECT * FROM hpqBIntM"));
                _bios = searcher.Get().Cast<ManagementObject>().FirstOrDefault();

                if (_bios is null)
                {
                    UnavailableReason = "WMI-класс hpqBIntM не найден — модель не поддерживается " +
                                        "или не установлен драйвер HP Omen Custom Capability.";
                    return false;
                }

                IsAvailable = true;
                UnavailableReason = null;
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                UnavailableReason = "Отказано в доступе. Запустите приложение от имени администратора.";
                return false;
            }
            catch (ManagementException ex) when ((uint)ex.ErrorCode == 0x80041003)
            {
                UnavailableReason = "Отказано в доступе к root\\wmi. Запустите от имени администратора.";
                return false;
            }
            catch (Exception ex)
            {
                UnavailableReason = $"Не удалось подключиться к BIOS WMI: {ex.Message}";
                return false;
            }
        }
    }

    /// <summary>Issues one BIOS call. <paramref name="outputSize"/> must be 0, 4, 128, 1024 or 4096.</summary>
    public BiosResult Send(BiosOp op, byte[]? data = null, int outputSize = 0, BiosCmd command = BiosCmd.Default)
        => Send((uint)op, data, outputSize, command);

    public BiosResult Send(uint commandType, byte[]? data = null, int outputSize = 0, BiosCmd command = BiosCmd.Default)
    {
        if (outputSize is not (0 or 4 or 128 or 1024 or 4096))
            throw new ArgumentOutOfRangeException(nameof(outputSize), outputSize, "Допустимые размеры: 0, 4, 128, 1024, 4096.");

        lock (_gate)
        {
            if (!IsAvailable && !Connect())
                throw new InvalidOperationException(UnavailableReason ?? "BIOS-интерфейс недоступен.");

            using var input = _inputClass!.CreateInstance()
                ?? throw new InvalidOperationException("Не удалось создать экземпляр hpqBDataIn.");

            input["Sign"] = Signature;
            input["Command"] = (uint)command;
            input["CommandType"] = commandType;

            if (data is { Length: > 0 })
            {
                input["hpqBData"] = data;
                input["Size"] = (uint)data.Length;
            }
            else
            {
                input["Size"] = 0u;
            }

            using var args = _bios!.GetMethodParameters("hpqBIOSInt" + outputSize);
            args["InData"] = input;

            using var result = _bios.InvokeMethod("hpqBIOSInt" + outputSize, args, null)
                ?? throw new InvalidOperationException("BIOS не вернул результат.");

            using var outData = (ManagementBaseObject)result["OutData"];

            var rc = Convert.ToUInt32(outData["rwReturnCode"]);
            var payload = ReadPayload(outData);
            return new BiosResult(rc, payload);
        }
    }

    private static byte[] ReadPayload(ManagementBaseObject outData)
    {
        foreach (var name in new[] { "Data", "hpqBData" })
        {
            try
            {
                if (outData[name] is byte[] bytes) return bytes;
            }
            catch
            {
                // The zero-size output class has no data property at all — try the next name.
            }
        }
        return Array.Empty<byte>();
    }

    // ---------------------------------------------------------------- reads

    /// <summary>Number of controllable fans, or null if the query failed.</summary>
    public int? GetFanCount()
    {
        var r = Send(BiosOp.GetFanCount, new byte[4], 4);
        return r.Ok && r.Data.Length > 0 ? r.Data[0] : null;
    }

    /// <summary>Current speed of each fan in RPM (firmware reports hundreds of RPM).</summary>
    public int[]? GetFanSpeeds()
    {
        var r = Send(BiosOp.GetFanLevel, new byte[4], 128);
        if (!r.Ok || r.Data.Length < 2) return null;
        return new[] { r.Data[0] * 100, r.Data[1] * 100 };
    }

    /// <summary>Raw per-fan level bytes (units of 100 RPM) as currently reported.</summary>
    public byte[]? GetFanLevels()
    {
        var r = Send(BiosOp.GetFanLevel, new byte[4], 128);
        if (!r.Ok || r.Data.Length < 2) return null;
        return new[] { r.Data[0], r.Data[1] };
    }

    /// <summary>The firmware's built-in fan curve, which also reveals each fan's maximum level.</summary>
    public FanTable? GetFanTable()
    {
        var r = Send(BiosOp.GetFanTable, new byte[4], 128);
        if (!r.Ok || r.Data.Length < 2) return null;

        int fanCount = r.Data[0];
        int levelCount = r.Data[1];
        var levels = new List<FanTableEntry>(levelCount);

        for (int i = 0; i < levelCount; i++)
        {
            int off = 2 + i * 3;
            if (off + 2 >= r.Data.Length) break;
            levels.Add(new FanTableEntry(r.Data[off], r.Data[off + 1], r.Data[off + 2]));
        }

        return new FanTable(fanCount, levels);
    }

    /// <summary>CPU temperature in °C as reported by the firmware. Works without any kernel driver.</summary>
    public int? GetCpuTemperature()
    {
        var r = Send(BiosOp.GetTemperature, new byte[] { 0x01, 0x00, 0x00, 0x00 }, 4);
        if (!r.Ok || r.Data.Length == 0) return null;
        int t = r.Data[0];
        return t is > 0 and < 125 ? t : null;
    }

    public bool? GetMaxFanEnabled()
    {
        var r = Send(BiosOp.GetMaxFan, new byte[4], 4);
        return r.Ok && r.Data.Length > 0 ? r.Data[0] != 0 : null;
    }

    public GpuPowerStatus? GetGpuPowerStatus()
    {
        var r = Send(BiosOp.GetGpuStatus, new byte[4], 4);
        if (!r.Ok || r.Data.Length < 4) return null;
        return new GpuPowerStatus(r.Data[0], r.Data[1], r.Data[2], r.Data[3]);
    }

    public SystemDesignData? GetSystemDesignData()
    {
        var r = Send(BiosOp.GetSystemData, new byte[4], 128);
        if (!r.Ok || r.Data.Length < 8) return null;
        return new SystemDesignData(
            StatusFlags: (ushort)(r.Data[0] | (r.Data[1] << 8)),
            ThermalPolicyVersion: r.Data[3],
            SupportFlags: r.Data[4],
            DefaultCpuPowerLimit4: r.Data[5],
            BiosOc: r.Data[6],
            GpuModeSwitch: r.Data[7]);
    }

    // --------------------------------------------------------------- writes

    /// <summary>
    /// Sets an explicit target speed for both fans, in units of 100 RPM.
    /// <para>
    /// The setpoint is latched: it holds indefinitely and the firmware will not take the
    /// fans back on its own, so <see cref="ReleaseToFirmware"/> is the only way out.
    /// </para>
    /// <para>
    /// A level of 0 means a genuine standstill, not "automatic" — measured on a 15-en1xxx,
    /// the fans stopped and stayed stopped while the CPU climbed past 80 °C. Callers must
    /// never send 0 as a way of relinquishing control.
    /// </para>
    /// </summary>
    public bool SetFanLevels(byte fan1, byte fan2)
        => Send(BiosOp.SetFanLevel, new[] { fan1, fan2 }).Ok;

    /// <summary>
    /// Hands the fans back to the firmware's own control loop.
    /// <para>
    /// Verified by measurement: after this call the speed converges on the same value from
    /// both a lower and a higher setpoint and then tracks temperature, which a latched
    /// setpoint does not do. Neither the thermal-policy command (0x1A), nor toggling
    /// max-fan (0x27), nor rewriting the fan table (0x32, unsupported) has this effect.
    /// </para>
    /// </summary>
    public bool ReleaseToFirmware()
        => Send(BiosOp.SetFanLevel, new byte[] { 0xFF, 0xFF }).Ok;

    public bool SetMaxFan(bool enabled)
        => Send(BiosOp.SetMaxFan, new[] { enabled ? (byte)0x01 : (byte)0x00 }).Ok;

    /// <summary>Switches the firmware thermal policy. Byte mapping depends on the policy generation.</summary>
    public bool SetPerformanceMode(PerformanceMode mode, bool legacy)
    {
        byte value = (byte)(legacy
            ? mode switch
            {
                PerformanceMode.Default => 0x00,
                PerformanceMode.Performance => 0x01,
                PerformanceMode.Cool => 0x02,
                PerformanceMode.Quiet => 0x03,
                _ => 0x00,
            }
            : mode switch
            {
                PerformanceMode.Default => 0x30,
                PerformanceMode.Performance => 0x31,
                PerformanceMode.Cool => 0x50,
                PerformanceMode.Quiet => 0x50,
                _ => 0x30,
            });

        return Send(BiosOp.SetPerformanceMode, new byte[] { 0xFF, value }).Ok;
    }

    /// <summary>Adjusts the discrete GPU's power envelope (cTGP / Dynamic Boost).</summary>
    public bool SetGpuPower(GpuPowerLevel level)
    {
        byte ctgp = level == GpuPowerLevel.Minimum ? (byte)0x00 : (byte)0x01;
        byte ppab = level == GpuPowerLevel.Maximum ? (byte)0x01 : (byte)0x00;
        return Send(BiosOp.SetGpuPower, new byte[] { ctgp, ppab, 0x01, 0x00 }).Ok;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_gate)
        {
            _bios?.Dispose();
            _inputClass?.Dispose();
            _bios = null;
            _inputClass = null;
            _scope = null;
            IsAvailable = false;
        }
    }
}
