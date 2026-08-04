using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using OmenTuner.Hardware;

namespace OmenTuner.Diagnostics;

/// <summary>
/// Read-only interrogation of the firmware interface. Used by the Diagnostics page
/// and by <c>OmenTuner.exe --probe</c> so the protocol can be verified on real hardware.
/// </summary>
public static class Probe
{
    public static string BiosReport(OmenBios bios)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== ИНТЕРФЕЙС HP OMEN BIOS (root\\wmi : hpqBIntM) ===");
        sb.AppendLine();

        if (!bios.Connect())
        {
            sb.AppendLine("НЕДОСТУПЕН: " + (bios.UnavailableReason ?? "причина неизвестна"));
            return sb.ToString();
        }

        sb.AppendLine("Подключение: OK");
        sb.AppendLine();

        sb.AppendLine("--- сырые ответы ---");
        Raw(sb, bios, "GetFanCount", BiosOp.GetFanCount, new byte[4], 4);
        Raw(sb, bios, "GetFanLevel", BiosOp.GetFanLevel, new byte[4], 128);
        Raw(sb, bios, "GetFanTable", BiosOp.GetFanTable, new byte[4], 128, 48);
        Raw(sb, bios, "GetTemperature", BiosOp.GetTemperature, new byte[] { 1, 0, 0, 0 }, 4);
        Raw(sb, bios, "GetMaxFan", BiosOp.GetMaxFan, new byte[4], 4);
        Raw(sb, bios, "GetGpuStatus", BiosOp.GetGpuStatus, new byte[4], 4);
        Raw(sb, bios, "GetSystemData", BiosOp.GetSystemData, new byte[4], 128, 16);
        Raw(sb, bios, "GetFanType?", BiosOp.GetFanType, new byte[4], 128, 8);
        Raw(sb, bios, "GetThrottling?", BiosOp.GetThrottling, new byte[4], 4);
        Raw(sb, bios, "FanSpeedAlt? 0x11", (BiosOp)0x11, new byte[4], 4);

        sb.AppendLine();
        sb.AppendLine("--- разбор ---");

        try
        {
            var count = bios.GetFanCount();
            sb.AppendLine($"Вентиляторов: {Show(count)}");

            var speeds = bios.GetFanSpeeds();
            sb.AppendLine(speeds is { Length: >= 2 }
                ? $"Обороты: {speeds[0]} / {speeds[1]} RPM"
                : "Обороты: не прочитаны");

            var temp = bios.GetCpuTemperature();
            sb.AppendLine($"Температура ЦП по BIOS: {Show(temp)} °C");

            var maxFan = bios.GetMaxFanEnabled();
            sb.AppendLine($"Режим «максимум»: {(maxFan is null ? "неизвестно" : maxFan.Value ? "включён" : "выключен")}");

            var gpu = bios.GetGpuPowerStatus();
            sb.AppendLine(gpu is null
                ? "Питание ГП: не прочитано"
                : $"Питание ГП: cTGP={gpu.CustomTgp} PPAB={gpu.Ppab} DState={gpu.DState} PeakTemp={gpu.PeakTemperature}");

            var sd = bios.GetSystemDesignData();
            if (sd is null)
            {
                sb.AppendLine("Системные данные: не прочитаны");
            }
            else
            {
                sb.AppendLine($"Версия теплового профиля: {sd.ThermalPolicyVersion} " +
                              $"({(sd.ThermalPolicyVersion == 0 ? "устаревшая схема кодов" : "современная схема кодов")})");
                sb.AppendLine($"Флаги статуса: 0x{sd.StatusFlags:X4}, поддержка: 0x{sd.SupportFlags:X2}, " +
                              $"BIOS OC: {sd.BiosOc}, переключение ГП: {sd.GpuModeSwitch}");
            }

            var table = bios.GetFanTable();
            if (table is null)
            {
                sb.AppendLine("Штатная таблица оборотов: не прочитана");
            }
            else
            {
                sb.AppendLine();
                sb.AppendLine($"Штатная таблица оборотов ({table.FanCount} вент., {table.Levels.Count} уровней):");
                sb.AppendLine("  порог  вент.1      вент.2");
                foreach (var lvl in table.Levels)
                    sb.AppendLine($"  {lvl.Temperature,5}   {lvl.Fan1 * 100,5} RPM  {lvl.Fan2 * 100,5} RPM");
                sb.AppendLine($"Максимум: {table.MaxFan1 * 100} / {table.MaxFan2 * 100} RPM");
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine("Ошибка разбора: " + ex.Message);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Verifies the write path without changing anything audible: re-sends each fan's
    /// current level, then hands control straight back to the firmware.
    /// </summary>
    public static string WriteTest(OmenBios bios)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== ПРОВЕРКА ЗАПИСИ (обороты не меняются) ===");
        sb.AppendLine();

        if (!bios.Connect())
        {
            sb.AppendLine("Пропущено: BIOS недоступен.");
            return sb.ToString();
        }

        try
        {
            var before = bios.GetFanLevels();
            if (before is not { Length: >= 2 })
            {
                sb.AppendLine("Пропущено: не удалось прочитать текущие уровни.");
                return sb.ToString();
            }

            sb.AppendLine($"Текущие уровни: {before[0]} / {before[1]} ({before[0] * 100} / {before[1] * 100} RPM)");

            bool ok = bios.SetFanLevels(before[0], before[1]);
            sb.AppendLine($"SetFanLevel (0x2E) теми же значениями: {(ok ? "принято" : "ОТКЛОНЕНО")}");

            Thread.Sleep(600);
            var after = bios.GetFanLevels();
            sb.AppendLine(after is { Length: >= 2 }
                ? $"После записи: {after[0]} / {after[1]}"
                : "После записи: прочитать не удалось");

            bool restored = bios.ReleaseToFirmware() && bios.SetMaxFan(false);
            sb.AppendLine($"Возврат под управление прошивки: {(restored ? "выполнен" : "НЕ ВЫПОЛНЕН")}");
        }
        catch (Exception ex)
        {
            sb.AppendLine("ИСКЛЮЧЕНИЕ: " + ex.Message);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Characterises how the firmware treats manual fan levels: whether a single write
    /// expires on its own, and what a (0,0) write actually means. Takes about a minute
    /// and audibly changes fan speed.
    /// </summary>
    public static string FanBehaviourTest(OmenBios bios)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== ТЕСТ ПОВЕДЕНИЯ ВЕНТИЛЯТОРОВ ===");
        sb.AppendLine();

        if (!bios.Connect())
        {
            sb.AppendLine("Пропущено: BIOS недоступен.");
            return sb.ToString();
        }

        void Sample(string tag, int seconds)
        {
            for (int i = 0; i < seconds; i++)
            {
                var levels = bios.GetFanLevels();
                var temp = bios.GetCpuTemperature();
                sb.AppendLine(levels is { Length: >= 2 }
                    ? $"    {tag} t+{i,2}s : {levels[0] * 100,5} / {levels[1] * 100,5} RPM   ЦП {temp?.ToString() ?? "?"} °C"
                    : $"    {tag} t+{i,2}s : чтение не удалось");
                Thread.Sleep(1000);
            }
            sb.AppendLine();
        }

        try
        {
            sb.AppendLine("[1] Базовая линия — управляет прошивка, приложение молчит");
            Sample("base ", 5);

            sb.AppendLine("[2] Одна отправка SetFanLevels(30,30). Истекает ли ручной режим сам?");
            sb.AppendLine($"    результат отправки: {(bios.SetFanLevels(30, 30) ? "принято" : "отклонено")}");
            Sample("man30", 18);

            sb.AppendLine("[3] Одна отправка SetFanLevels(0,0) — именно это делает режим «Авто»");
            sb.AppendLine($"    результат отправки: {(bios.SetFanLevels(0, 0) ? "принято" : "отклонено")}");
            Sample("zero ", 18);

            sb.AppendLine("[4] SetMaxFan(false) поверх, наблюдаем ещё немного");
            sb.AppendLine($"    результат отправки: {(bios.SetMaxFan(false) ? "принято" : "отклонено")}");
            Sample("after", 10);
        }
        catch (Exception ex)
        {
            sb.AppendLine("ИСКЛЮЧЕНИЕ: " + ex.Message);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Gets the fans spinning again, then determines which command actually hands control
    /// back to the firmware. Writing (0,0) does not — it commands a genuine standstill.
    /// </summary>
    public static string FanRestoreTest(OmenBios bios)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== ВОЗВРАТ УПРАВЛЕНИЯ ПРОШИВКЕ ===");
        sb.AppendLine();

        if (!bios.Connect())
        {
            sb.AppendLine("BIOS недоступен.");
            return sb.ToString();
        }

        const byte SafeLevel = 35;

        string Sample(string tag, int seconds)
        {
            string last = "?";
            for (int i = 0; i < seconds; i++)
            {
                var levels = bios.GetFanLevels();
                var temp = bios.GetCpuTemperature();
                last = levels is { Length: >= 2 } ? $"{levels[0]}/{levels[1]}" : "?";
                sb.AppendLine(levels is { Length: >= 2 }
                    ? $"    {tag} t+{i,2}s : {levels[0] * 100,5} / {levels[1] * 100,5} RPM   ЦП {temp?.ToString() ?? "?"} °C"
                    : $"    {tag} t+{i,2}s : чтение не удалось");
                Thread.Sleep(1000);
            }
            sb.AppendLine();
            return last;
        }

        try
        {
            sb.AppendLine($"[0] СНАЧАЛА БЕЗОПАСНОСТЬ: принудительно {SafeLevel * 100} об/мин");
            sb.AppendLine($"    отправка: {(bios.SetFanLevels(SafeLevel, SafeLevel) ? "принято" : "отклонено")}");
            Sample("safe ", 6);

            // If the firmware reclaims control, speed will drift away from our forced value
            // toward whatever its own curve wants for the current temperature.
            sb.AppendLine("[A] SetPerformanceMode / 0x1A [FF,30] (в OmenHwCtl эта команда зовётся SetFanMode)");
            sb.AppendLine($"    отправка: {(bios.SetPerformanceMode(PerformanceMode.Default, legacy: false) ? "принято" : "отклонено")}");
            var afterA = Sample("modeA", 14);

            if (afterA == $"{SafeLevel}/{SafeLevel}")
            {
                sb.AppendLine("    -> уровни не изменились: способ A не сработал");

                sb.AppendLine("[B] SetMaxFan(true) -> пауза -> SetMaxFan(false)");
                sb.AppendLine($"    вкл: {(bios.SetMaxFan(true) ? "принято" : "отклонено")}");
                Sample("maxOn", 5);
                sb.AppendLine($"    выкл: {(bios.SetMaxFan(false) ? "принято" : "отклонено")}");
                var afterB = Sample("maxOff", 14);

                if (afterB is "0/0" or "35/35")
                {
                    sb.AppendLine("    -> способ B тоже не сработал");
                    sb.AppendLine("[C] Возврат исходной таблицы оборотов (0x32)");
                    var table = bios.Send(BiosOp.GetFanTable, new byte[4], 128);
                    if (table.Ok && table.Data.Length >= 128)
                    {
                        var payload = table.Data.Take(128).ToArray();
                        var write = bios.Send(BiosOp.SetFanTable, payload);
                        sb.AppendLine($"    отправка таблицы: rc={write.ReturnCode} ({write.Describe()})");
                        Sample("tableC", 14);
                    }
                    else
                    {
                        sb.AppendLine("    таблицу прочитать не удалось, пропуск");
                    }
                }
            }
            else
            {
                sb.AppendLine("    -> уровни изменились сами: способ A СРАБОТАЛ");
            }

            sb.AppendLine("[Z] Финальная страховка: если обороты всё ещё нулевые, ставим их вручную");
            var final = bios.GetFanLevels();
            if (final is { Length: >= 2 } && final[0] == 0 && final[1] == 0)
            {
                bios.SetFanLevels(SafeLevel, SafeLevel);
                sb.AppendLine($"    вентиляторы стояли — выставлено {SafeLevel * 100} об/мин");
            }
            else
            {
                sb.AppendLine($"    вентиляторы вращаются: {(final is { Length: >= 2 } ? $"{final[0] * 100}/{final[1] * 100} RPM" : "?")}");
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine("ИСКЛЮЧЕНИЕ: " + ex.Message);
            try { bios.SetFanLevels(SafeLevel, SafeLevel); } catch { /* last resort */ }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Tries candidate payloads that might mean "resume automatic control", staying within
    /// the two commands whose semantics are known (fan level 0x2E and fan mode 0x1A).
    /// A candidate worked if the speed drifts away from the latched setpoint on its own.
    /// </summary>
    public static string AutoCandidateTest(OmenBios bios)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== ПОИСК КОМАНДЫ «ВЕРНУТЬ АВТОМАТИКУ» ===");
        sb.AppendLine();

        if (!bios.Connect())
        {
            sb.AppendLine("BIOS недоступен.");
            return sb.ToString();
        }

        const byte Latched = 35;

        (byte, byte)? Levels()
        {
            var l = bios.GetFanLevels();
            return l is { Length: >= 2 } ? (l[0], l[1]) : null;
        }

        void Candidate(string label, Func<BiosResult> send)
        {
            // Re-latch to a known value so every candidate starts from the same state.
            bios.SetFanLevels(Latched, Latched);
            Thread.Sleep(4000);

            BiosResult result;
            try { result = send(); }
            catch (Exception ex) { sb.AppendLine($"  {label,-26} ИСКЛЮЧЕНИЕ: {ex.Message}"); return; }

            var trace = new List<string>();
            bool moved = false;
            for (int i = 0; i < 8; i++)
            {
                Thread.Sleep(1000);
                var now = Levels();
                if (now is null) { trace.Add("?"); continue; }
                trace.Add($"{now.Value.Item1}");
                if (now.Value.Item1 != Latched) moved = true;
            }

            sb.AppendLine($"  {label,-26} rc={result.ReturnCode} ({result.Describe(),-26}) " +
                          $"{(moved ? "ОТПУСТИЛО" : "держит")}  [{string.Join(' ', trace)}]");
        }

        try
        {
            Candidate("0x2E FF FF", () => bios.Send(BiosOp.SetFanLevel, new byte[] { 0xFF, 0xFF }));
            Candidate("0x2E 00 00 00 00", () => bios.Send(BiosOp.SetFanLevel, new byte[] { 0, 0, 0, 0 }));
            Candidate("0x1A 00 30", () => bios.Send(BiosOp.SetPerformanceMode, new byte[] { 0x00, 0x30 }));
            Candidate("0x1A FF 00", () => bios.Send(BiosOp.SetPerformanceMode, new byte[] { 0xFF, 0x00 }));
            Candidate("0x1A FF 10", () => bios.Send(BiosOp.SetPerformanceMode, new byte[] { 0xFF, 0x10 }));
            Candidate("0x1A FF 50", () => bios.Send(BiosOp.SetPerformanceMode, new byte[] { 0xFF, 0x50 }));
        }
        catch (Exception ex)
        {
            sb.AppendLine("ИСКЛЮЧЕНИЕ: " + ex.Message);
        }
        finally
        {
            // Never leave the machine with stopped fans.
            var final = Levels();
            if (final is null || final.Value.Item1 < 20)
            {
                bios.SetFanLevels(Latched, Latched);
                sb.AppendLine($"\nВентиляторы возвращены на {Latched * 100} об/мин.");
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Confirms that 0x2E FF FF really hands control back rather than latching some value:
    /// approaches from a low and a high setpoint and checks both converge on the same speed.
    /// </summary>
    public static string ConfirmAutoRelease(OmenBios bios)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== ПОДТВЕРЖДЕНИЕ: 0x2E FF FF ОТДАЁТ УПРАВЛЕНИЕ ===");
        sb.AppendLine();

        if (!bios.Connect())
        {
            sb.AppendLine("BIOS недоступен.");
            return sb.ToString();
        }

        int Converge(string tag, byte from, int seconds)
        {
            sb.AppendLine($"  Заход с {from * 100} об/мин:");
            bios.SetFanLevels(from, from);
            Thread.Sleep(6000);

            var release = bios.Send(BiosOp.SetFanLevel, new byte[] { 0xFF, 0xFF });
            sb.AppendLine($"    отпускаем (rc={release.ReturnCode}):");

            int last = -1;
            for (int i = 0; i < seconds; i++)
            {
                Thread.Sleep(1000);
                var levels = bios.GetFanLevels();
                var temp = bios.GetCpuTemperature();
                if (levels is { Length: >= 2 })
                {
                    last = levels[0];
                    if (i % 3 == 0 || i == seconds - 1)
                        sb.AppendLine($"      {tag} t+{i,2}s : {levels[0] * 100,5} RPM   ЦП {temp?.ToString() ?? "?"} °C");
                }
            }
            sb.AppendLine();
            return last;
        }

        try
        {
            int fromLow = Converge("low ", 18, 26);
            int fromHigh = Converge("high", 52, 26);

            sb.AppendLine($"  Итог: снизу пришли к {fromLow * 100} об/мин, сверху — к {fromHigh * 100} об/мин.");
            int gap = Math.Abs(fromLow - fromHigh);
            sb.AppendLine(gap <= 4
                ? $"  Расхождение {gap * 100} об/мин — ПОДТВЕРЖДЕНО: управляет прошивка, а не наша уставка."
                : $"  Расхождение {gap * 100} об/мин — НЕ подтверждено, значения не сошлись.");
        }
        catch (Exception ex)
        {
            sb.AppendLine("ИСКЛЮЧЕНИЕ: " + ex.Message);
            try { bios.SetFanLevels(35, 35); } catch { /* last resort */ }
        }

        return sb.ToString();
    }

    private static void Raw(StringBuilder sb, OmenBios bios, string label, BiosOp op,
                            byte[] data, int outSize, int show = 16)
    {
        try
        {
            var r = bios.Send(op, data, outSize);
            sb.AppendLine($"  {label,-20} 0x{(uint)op:X2}  rc={r.ReturnCode} ({r.Describe(),-28}) {r.HexDump(show)}");
        }
        catch (Exception ex)
        {
            sb.AppendLine($"  {label,-20} 0x{(uint)op:X2}  ИСКЛЮЧЕНИЕ: {ex.Message}");
        }
    }

    /// <summary>What the app actually derives from the raw sensors — verifies the name mapping.</summary>
    public static string SnapshotReport(SensorHub hub)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== РАЗОБРАННЫЙ СНИМОК (то, что увидит интерфейс) ===");
        sb.AppendLine();

        var s = hub.Read();

        sb.AppendLine($"ЦП температура      {Num(s.CpuTemp, "°C")}{(s.CpuTempFromBios ? "  (из BIOS)" : "")}");
        sb.AppendLine($"ЦП загрузка         {Num(s.CpuLoad, "%")}");
        sb.AppendLine($"ЦП частота          {Num(s.CpuClockMhz, "МГц")}");
        sb.AppendLine($"ЦП мощность         {Num(s.CpuPowerW, "Вт")}");
        sb.AppendLine($"ГП температура      {Num(s.GpuTemp, "°C")}");
        sb.AppendLine($"ГП hot spot         {Num(s.GpuHotspot, "°C")}");
        sb.AppendLine($"ГП загрузка         {Num(s.GpuLoad, "%")}");
        sb.AppendLine($"ГП частота          {Num(s.GpuClockMhz, "МГц")}");
        sb.AppendLine($"ГП мощность         {Num(s.GpuPowerW, "Вт")}");
        sb.AppendLine($"ГП память           {Num(s.GpuMemUsedMb, "МБ")} из {Num(s.GpuMemTotalMb, "МБ")}");
        sb.AppendLine($"ОЗУ                 {Num(s.RamUsedGb, "ГБ")} из {Num(s.RamTotalGb, "ГБ")} ({Num(s.RamLoadPercent, "%")})");
        sb.AppendLine($"Для кривой берётся  {Num(s.HottestCoreTemp, "°C")}");
        sb.AppendLine();

        foreach (var disk in s.Storage)
            sb.AppendLine($"Накопитель          {disk.Name}: {Num(disk.TemperatureC, "°C")}, " +
                          $"занято {Num(disk.UsedPercent, "%")}, ресурс {Num(disk.RemainingLifePercent, "%")}");

        if (s.Battery is { } b)
        {
            sb.AppendLine();
            sb.AppendLine($"Батарея заряд       {Num(b.ChargePercent, "%")}");
            sb.AppendLine($"Батарея питание     {(b.OnAcPower switch { true => "от сети", false => "от батареи", _ => "неизвестно" })}");
            sb.AppendLine($"Батарея износ       {Num(b.WearPercent, "%")}");
            sb.AppendLine($"Батарея ёмкость     {Num(b.FullChargedCapacityWh, "Вт·ч")} из {Num(b.DesignedCapacityWh, "Вт·ч")}");
            sb.AppendLine($"Батарея остаток     {(b.Remaining is { } r ? $"{r:h\\:mm}" : "—")}");
        }

        return sb.ToString();
    }

    private static string Num(float? value, string unit) =>
        value is { } v ? $"{v:0.##} {unit}" : "—";

    public static string SensorReport(SensorHub hub)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== ДАТЧИКИ ===");
        sb.AppendLine();
        sb.AppendLine(hub.DriverAvailable
            ? "Драйвер мониторинга: работает"
            : "Драйвер мониторинга: НЕ работает — " + (hub.DriverError ?? "причина неизвестна"));
        sb.AppendLine();

        string? lastHw = null;
        foreach (var (hw, sensor, type, value) in hub.DumpAll().OrderBy(x => x.Hardware).ThenBy(x => x.Type.ToString()))
        {
            if (hw != lastHw)
            {
                sb.AppendLine();
                sb.AppendLine($"[{hw}]");
                lastHw = hw;
            }
            sb.AppendLine($"  {type,-12} {sensor,-34} {(value.HasValue ? value.Value.ToString("0.##") : "—")}");
        }

        if (lastHw is null)
            sb.AppendLine("Ни одного датчика не найдено.");

        return sb.ToString();
    }

    // ------------------------------------------------------------- console

    private const int AttachParentProcess = -1;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AllocConsole();

    /// <summary>
    /// Entry point for <c>--probe</c>. Writes the report to a file and, when launched from a
    /// console, echoes it there too. Elevating via UAC spawns a process with no parent console,
    /// so the file is the reliable output.
    /// </summary>
    public static void RunConsole(bool silent = false, bool writeTest = false,
                                  bool fanTest = false, bool restoreTest = false,
                                  bool autoTest = false, bool confirmAuto = false)
    {
        bool hasConsole = AttachConsole(AttachParentProcess);
        if (hasConsole)
        {
            try
            {
                var stdout = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
                Console.SetOut(stdout);
            }
            catch
            {
                hasConsole = false;
            }
        }

        var report = new StringBuilder();
        report.AppendLine($"OmenTuner — отчёт диагностики, {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        report.AppendLine($"Модель: {SystemProbe.ModelName}");
        report.AppendLine($"BIOS: {SystemProbe.BiosVersion}");
        report.AppendLine($"ЦП: {SystemProbe.CpuName}");
        report.AppendLine($"ГП: {SystemProbe.GpuName}");
        report.AppendLine($"Администратор: {IsElevated()}");
        report.AppendLine();

        using var bios = new OmenBios();
        report.AppendLine(BiosReport(bios));

        if (writeTest) report.AppendLine(WriteTest(bios));
        if (fanTest) report.AppendLine(FanBehaviourTest(bios));
        if (restoreTest) report.AppendLine(FanRestoreTest(bios));
        if (autoTest) report.AppendLine(AutoCandidateTest(bios));
        if (confirmAuto) report.AppendLine(ConfirmAutoRelease(bios));

        using var sensors = new SensorHub { Bios = bios };
        sensors.Open();
        report.AppendLine(SnapshotReport(sensors));
        report.AppendLine(SensorReport(sensors));

        var text = report.ToString();
        string path = Path.Combine(Config.AppConfig.Directory, "probe.txt");

        try
        {
            System.IO.Directory.CreateDirectory(Config.AppConfig.Directory);
            // BOM so editors and shells that default to the ANSI codepage still read it correctly.
            File.WriteAllText(path, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        }
        catch (Exception ex)
        {
            text += Environment.NewLine + "Не удалось сохранить отчёт: " + ex.Message;
        }

        if (hasConsole)
        {
            Console.WriteLine();
            Console.WriteLine(text);
            Console.WriteLine("Отчёт сохранён: " + path);
            Console.Out.Flush();
        }
        else if (!silent)
        {
            // Launched without a console (e.g. elevated from Explorer): show the file instead.
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path)
                {
                    UseShellExecute = true,
                });
            }
            catch
            {
                // Nothing more we can do; the file is written either way.
            }
        }
    }

    private static bool IsElevated()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(identity)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static string Show<T>(T? value) where T : struct =>
        value?.ToString() ?? "не прочитано";
}
