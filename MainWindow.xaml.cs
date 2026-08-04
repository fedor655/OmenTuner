using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using OmenTuner.Config;
using OmenTuner.Control;
using OmenTuner.Diagnostics;
using OmenTuner.Hardware;
using OmenTuner.Startup;
using OmenTuner.Ui;

namespace OmenTuner;

public partial class MainWindow : Window
{
    private const int DwmwaUseImmersiveDarkMode = 20;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private readonly TunerService _service = App.Service;
    private readonly AppConfig _cfg = App.Config;
    private readonly TrayController _tray = new();

    private readonly MetricHistory _cpuHistory = new();
    private readonly MetricHistory _gpuHistory = new();
    private readonly MetricHistory _fan1History = new();
    private readonly MetricHistory _fan2History = new();

    private readonly DispatcherTimer _saveDebounce = new() { Interval = TimeSpan.FromMilliseconds(900) };

    private bool _loading = true;
    private bool _exiting;

    private sealed record InfoItem(string Label, string Value);

    public MainWindow(bool startHidden)
    {
        InitializeComponent();

        StyleCharts();
        LoadConfigIntoControls();
        WireTray();
        PopulateSystemInfo();
        UpdateStatusIndicators();

        _saveDebounce.Tick += (_, _) =>
        {
            _saveDebounce.Stop();
            _cfg.Save();
        };

        Curve.Curve = _cfg.Curve;
        Curve.CurveChanged += OnCurveChanged;

        _service.Updated += OnSensorsUpdated;

        _loading = false;

        if (startHidden) WindowState = WindowState.Minimized;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // Match the dark theme in the non-client area.
        var handle = new WindowInteropHelper(this).Handle;
        int enabled = 1;
        try { DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkMode, ref enabled, sizeof(int)); }
        catch { /* older Windows build — cosmetic only */ }
    }

    // ------------------------------------------------------------ appearance

    private void StyleCharts()
    {
        var hot = (Brush)FindResource("AccentBrush");
        var cool = (Brush)FindResource("CoolBrush");
        var good = (Brush)FindResource("GoodBrush");
        var warn = (Brush)FindResource("WarnBrush");

        CpuChart.LineBrush = hot;
        CpuChart.AreaBrush = new SolidColorBrush(Color.FromArgb(34, 0xE5, 0x48, 0x4D));
        GpuChart.LineBrush = cool;
        GpuChart.AreaBrush = new SolidColorBrush(Color.FromArgb(28, 0x4C, 0x9A, 0xFF));

        Fan1Chart.LineBrush = good;
        Fan1Chart.AreaBrush = new SolidColorBrush(Color.FromArgb(28, 0x3F, 0xB9, 0x50));
        Fan2Chart.LineBrush = warn;
        Fan2Chart.AreaBrush = null;

        Curve.LineBrush = hot;
    }

    private void UpdateStatusIndicators()
    {
        bool bios = _service.FanControlAvailable;
        BiosDot.Fill = (Brush)FindResource(bios ? "GoodBrush" : "AccentBrush");
        BiosStatus.Text = bios ? "BIOS подключён" : "BIOS недоступен";

        bool driver = _service.Sensors.DriverAvailable;
        DriverDot.Fill = (Brush)FindResource(driver ? "GoodBrush" : "WarnBrush");
        DriverStatus.Text = driver ? "Датчики активны" : "Датчики: резервный режим";

        ModelText.Text = SystemProbe.ModelName;

        if (!bios)
        {
            FanUnavailableBanner.Visibility = Visibility.Visible;
            FanUnavailableText.Text = _service.Bios.UnavailableReason ??
                "Интерфейс BIOS недоступен, управление вентиляторами отключено.";
            ModePills.IsEnabled = false;
        }
    }

    // --------------------------------------------------------------- config

    private void LoadConfigIntoControls()
    {
        _loading = true;

        (_cfg.Mode switch
        {
            FanMode.Curve => ModeCurve,
            FanMode.Manual => ModeManual,
            FanMode.Max => ModeMax,
            _ => ModeAuto,
        }).IsChecked = true;

        Fan1Slider.Value = _cfg.ManualFan1Percent;
        Fan2Slider.Value = _cfg.ManualFan2Percent;
        LinkFansCheck.IsChecked = _cfg.LinkFans;

        (_cfg.PerformanceMode switch
        {
            PerformanceMode.Performance => PerfPerformance,
            PerformanceMode.Cool => PerfCool,
            _ => PerfDefault,
        }).IsChecked = true;

        (_cfg.GpuPower switch
        {
            GpuPowerLevel.Minimum => GpuMin,
            GpuPowerLevel.Medium => GpuMed,
            _ => GpuMax,
        }).IsChecked = true;

        (_cfg.TrayMetric switch
        {
            "gpu" => TrayGpu,
            "fan" => TrayFan,
            _ => TrayCpu,
        }).IsChecked = true;

        StartMinimisedCheck.IsChecked = _cfg.StartMinimised;
        MinimiseToTrayCheck.IsChecked = _cfg.MinimiseToTray;
        RestoreModeCheck.IsChecked = _cfg.RestoreModeOnStart;
        ApplyPerfCheck.IsChecked = _cfg.ApplyPerformanceModeOnStart;
        ApplyGpuCheck.IsChecked = _cfg.ApplyGpuPowerOnStart;
        AutoStartCheck.IsChecked = AutoStart.IsEnabled();

        SafetySlider.Value = _cfg.SafetyTempC;
        MinPercentSlider.Value = _cfg.MinEffectivePercent;
        IntervalSlider.Value = _cfg.UpdateIntervalMs;

        SafetyValueText.Text = $"{_cfg.SafetyTempC} °C";
        MinPercentValueText.Text = $"{_cfg.MinEffectivePercent}%";
        IntervalValueText.Text = $"{_cfg.UpdateIntervalMs} мс";
        Fan1ValueText.Text = $"{_cfg.ManualFan1Percent}%";
        Fan2ValueText.Text = $"{_cfg.ManualFan2Percent}%";

        _loading = false;
        UpdateModePanels();
    }

    private void PopulateSystemInfo()
    {
        var items = new List<InfoItem>
        {
            new("Модель", SystemProbe.ModelName),
            new("Процессор", SystemProbe.CpuName),
            new("Видеокарта", _service.Latest?.GpuName ?? SystemProbe.GpuName),
            new("Версия BIOS", SystemProbe.BiosVersion),
        };

        if (_service.FanControlAvailable)
        {
            items.Add(new InfoItem("Вентиляторов", _service.FanCount.ToString()));

            if (_service.FanTable is { } table)
            {
                items.Add(new InfoItem("Максимальные обороты",
                    $"{table.MaxFan1 * 100} / {table.MaxFan2 * 100} RPM"));
                items.Add(new InfoItem("Уровней в штатной таблице", table.Levels.Count.ToString()));
            }

            if (_service.SystemData is { } sd)
                items.Add(new InfoItem("Версия теплового профиля", sd.ThermalPolicyVersion.ToString()));

            items.Add(new InfoItem("Схема режимов",
                _service.UsesLegacyPerformanceModes ? "устаревшая" : "современная"));
        }

        SystemInfoList.ItemsSource = items;
    }

    // ------------------------------------------------------------- sensors

    private void OnSensorsUpdated(SensorSnapshot snap)
    {
        if (_exiting) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () => Render(snap));
    }

    private void Render(SensorSnapshot snap)
    {
        if (_exiting) return;

        _cpuHistory.Add(snap.CpuTemp);
        _gpuHistory.Add(snap.GpuTemp);
        _fan1History.Add(snap.Fan1Rpm);
        _fan2History.Add(snap.Fan2Rpm);

        RenderTiles(snap);
        RenderCharts();
        RenderDetails(snap);
        RenderFanPage(snap);
        RenderTray(snap);
    }

    private void RenderTiles(SensorSnapshot snap)
    {
        TileCpuTemp.Text = Temp(snap.CpuTemp);
        TileCpuTemp.Foreground = TempColour(snap.CpuTemp);
        TileCpuSub.Text = Join(
            snap.CpuLoad is { } l ? $"{l:0}% загрузка" : null,
            snap.CpuPowerW is { } p ? $"{p:0} Вт" : null,
            snap.CpuTempFromBios ? "по BIOS" : null);

        TileGpuTemp.Text = Temp(snap.GpuTemp);
        TileGpuTemp.Foreground = TempColour(snap.GpuTemp);
        TileGpuSub.Text = Join(
            snap.GpuLoad is { } gl ? $"{gl:0}% загрузка" : null,
            snap.GpuPowerW is { } gp ? $"{gp:0} Вт" : null);

        TileFan1.Text = snap.Fan1Rpm is { } r1 ? r1.ToString(CultureInfo.InvariantCulture) : "—";
        TileFan1Sub.Text = snap.Fan1Rpm is null ? "нет данных" : "об/мин";
        TileFan2.Text = snap.Fan2Rpm is { } r2 ? r2.ToString(CultureInfo.InvariantCulture) : "—";
        TileFan2Sub.Text = snap.Fan2Rpm is null ? "нет данных" : "об/мин";

        if (snap.SystemPowerW is { } watts)
        {
            TilePower.Text = watts.ToString("0", CultureInfo.InvariantCulture);
            TilePower.Foreground = (Brush)FindResource("TextBrush");
            TilePowerSub.Text = "Вт · весь ноутбук";
        }
        else
        {
            TilePower.Text = "—";
            TilePower.Foreground = (Brush)FindResource("DimBrush");
            TilePowerSub.Text = snap.OnAcPower == true ? "от сети — не измеряется" : "нет данных";
        }

        OverviewSubtitle.Text = _cfg.Mode switch
        {
            FanMode.Auto => "Вентиляторы под управлением прошивки.",
            FanMode.Curve => "Вентиляторы по пользовательской кривой.",
            FanMode.Manual => "Вентиляторы на фиксированной скорости.",
            FanMode.Max => "Вентиляторы на максимуме.",
            _ => string.Empty,
        };
    }

    private void RenderCharts()
    {
        CpuChart.SetData(_cpuHistory.Snapshot(), 30, 100);
        GpuChart.SetData(_gpuHistory.Snapshot(), 30, 100);

        double fanMax = Math.Max(1000, _service.MaxRpm);
        Fan1Chart.SetData(_fan1History.Snapshot(), 0, fanMax);
        Fan2Chart.SetData(_fan2History.Snapshot(), 0, fanMax);

        TempLegend.Text = $"ЦП {Temp(_cpuHistory.Latest)}   ГП {Temp(_gpuHistory.Latest)}";
        FanLegend.Text = $"макс. {_service.MaxRpm} RPM";
    }

    private void RenderDetails(SensorSnapshot snap)
    {
        CpuLoadText.Text = snap.CpuLoad is { } l ? $"{l:0.#} %" : "—";
        CpuClockText.Text = snap.CpuClockMhz is { } c ? $"{c:0} МГц" : "—";
        CpuPowerText.Text = snap.CpuPowerW is { } p ? $"{p:0.#} Вт" : "—";

        GpuLoadText.Text = snap.GpuLoad is { } gl ? $"{gl:0.#} %" : "—";
        GpuClockText.Text = snap.GpuClockMhz is { } gc ? $"{gc:0} МГц" : "—";
        GpuPowerText.Text = snap.GpuPowerW is { } gp ? $"{gp:0.#} Вт" : "—";
        GpuHotspotText.Text = snap.GpuHotspot is { } hs ? $"{hs:0} °C" : "—";
        GpuMemText.Text = snap.GpuMemUsedMb is { } used && snap.GpuMemTotalMb is { } total
            ? $"{used / 1024:0.0} / {total / 1024:0.0} ГБ"
            : "—";

        PowerSystemText.Text = snap.SystemPowerW is { } sw
            ? $"{sw:0.#} Вт"
            : snap.OnAcPower == true ? "только от батареи" : "—";
        PowerGpuText.Text = snap.GpuPowerW is { } gw ? $"{gw:0.#} Вт" : "—";
        PowerCpuText.Text = snap.CpuPowerW is { } cw ? $"{cw:0.#} Вт" : "не читается";
        PowerSourceText.Text = snap.OnAcPower switch
        {
            true => snap.Battery?.IsCharging == true ? "сеть, идёт зарядка" : "сеть",
            false => "батарея",
            _ => "—",
        };

        RamText.Text = snap.RamUsedGb is { } ru && snap.RamTotalGb is { } rt
            ? $"{ru:0.0} / {rt:0.0} ГБ ({snap.RamLoadPercent:0}%)"
            : "—";

        StorageList.ItemsSource = snap.Storage
            .Select(s => new InfoItem(
                s.Name,
                Join(s.TemperatureC is { } t ? $"{t:0} °C" : null,
                     s.RemainingLifePercent is { } life ? $"ресурс {life:0}%" : null)))
            .ToList();

        if (snap.Battery is { } bat)
        {
            BatteryChargeText.Text = bat.ChargePercent is { } ch ? $"{ch:0.#} %" : "—";
            BatteryRateText.Text = DescribeBattery(bat);
            BatteryWearText.Text = bat.WearPercent is { } wear ? $"{wear:0.#} %" : "—";
        }
        else
        {
            BatteryChargeText.Text = BatteryRateText.Text = BatteryWearText.Text = "—";
        }
    }

    private void RenderFanPage(SensorSnapshot snap)
    {
        LiveFan1.Text = snap.Fan1Rpm is { } r1 ? $"{r1} RPM" : "—";
        LiveFan2.Text = snap.Fan2Rpm is { } r2 ? $"{r2} RPM" : "—";

        LiveTarget.Text = _cfg.Mode switch
        {
            FanMode.Auto => "прошивка",
            FanMode.Max => "100%",
            _ => _service.AppliedFan1Percent == _service.AppliedFan2Percent
                ? $"{_service.AppliedFan1Percent}%"
                : $"{_service.AppliedFan1Percent}% / {_service.AppliedFan2Percent}%",
        };

        Curve.CurrentTemp = snap.HottestCoreTemp;
        if (CurvePanel.Visibility == Visibility.Visible) Curve.InvalidateVisual();

        if (_service.SafetyEngaged)
        {
            SafetyBanner.Visibility = Visibility.Visible;
            SafetyText.Text = $"Сработал аварийный порог {_cfg.SafetyTempC} °C — вентиляторы принудительно на 100%.";
        }
        else
        {
            SafetyBanner.Visibility = Visibility.Collapsed;
        }

        FanPageSubtitle.Text = _service.FanControlAvailable
            ? $"Максимум {_service.MaxRpm} об/мин на вентилятор."
            : "Управление недоступно.";
    }

    private void RenderTray(SensorSnapshot snap)
    {
        string text;
        System.Drawing.Color colour;

        switch (_cfg.TrayMetric)
        {
            case "gpu":
                text = snap.GpuTemp is { } g ? $"{g:0}" : "–";
                colour = TrayColour(snap.GpuTemp);
                break;
            case "fan":
                int? rpm = snap.Fan1Rpm;
                text = rpm is { } r ? (r / 100).ToString(CultureInfo.InvariantCulture) : "–";
                colour = System.Drawing.Color.FromArgb(0x9E, 0xD3, 0xFF);
                break;
            default:
                text = snap.CpuTemp is { } c ? $"{c:0}" : "–";
                colour = TrayColour(snap.CpuTemp);
                break;
        }

        var tooltip = $"ЦП {Temp(snap.CpuTemp)}  ГП {Temp(snap.GpuTemp)}\n" +
                      $"{snap.Fan1Rpm ?? 0} / {snap.Fan2Rpm ?? 0} RPM · {ModeName(_cfg.Mode)}";

        _tray.Update(text, colour, tooltip);
    }

    // ------------------------------------------------------------ nav & UI

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (PageOverview is null) return; // fired during InitializeComponent

        string tag = (string)((RadioButton)sender).Tag;
        PageOverview.Visibility = tag == "overview" ? Visibility.Visible : Visibility.Collapsed;
        PageFans.Visibility = tag == "fans" ? Visibility.Visible : Visibility.Collapsed;
        PageSystem.Visibility = tag == "system" ? Visibility.Visible : Visibility.Collapsed;
        PageSettings.Visibility = tag == "settings" ? Visibility.Visible : Visibility.Collapsed;
        PageDiag.Visibility = tag == "diag" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FanMode_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || ManualPanel is null) return;

        var mode = (string)((RadioButton)sender).Tag switch
        {
            "curve" => FanMode.Curve,
            "manual" => FanMode.Manual,
            "max" => FanMode.Max,
            _ => FanMode.Auto,
        };

        _service.SetMode(mode);
        _tray.SetMode(mode);
        UpdateModePanels();
        _cfg.Save();
    }

    private void UpdateModePanels()
    {
        if (ManualPanel is null) return;

        ManualPanel.Visibility = _cfg.Mode == FanMode.Manual ? Visibility.Visible : Visibility.Collapsed;
        CurvePanel.Visibility = _cfg.Mode == FanMode.Curve ? Visibility.Visible : Visibility.Collapsed;
        _tray.SetMode(_cfg.Mode);

        ModeHint.Text = _cfg.Mode switch
        {
            FanMode.Auto => "Скоростью управляет прошивка по штатной таблице. Приложение только показывает данные.",
            FanMode.Curve => "Скорость рассчитывается по кривой из температуры. Значение переотправляется каждый цикл, " +
                             "потому что прошивка сбрасывает ручной режим через несколько секунд.",
            FanMode.Manual => "Фиксированные обороты. Аварийный порог продолжает работать.",
            FanMode.Max => "Штатный режим «максимальные обороты» из прошивки.",
            _ => string.Empty,
        };
    }

    private void FanSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || Fan1ValueText is null) return;

        if (_cfg.LinkFans && ReferenceEquals(sender, Fan1Slider))
            Fan2Slider.Value = Fan1Slider.Value;
        else if (_cfg.LinkFans && ReferenceEquals(sender, Fan2Slider))
            Fan1Slider.Value = Fan2Slider.Value;

        _cfg.ManualFan1Percent = (int)Math.Round(Fan1Slider.Value);
        _cfg.ManualFan2Percent = (int)Math.Round(Fan2Slider.Value);

        Fan1ValueText.Text = $"{_cfg.ManualFan1Percent}%";
        Fan2ValueText.Text = $"{_cfg.ManualFan2Percent}%";

        _service.NudgeFans();
        QueueSave();
    }

    private void LinkFans_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _cfg.LinkFans = LinkFansCheck.IsChecked == true;
        if (_cfg.LinkFans) Fan2Slider.Value = Fan1Slider.Value;
        QueueSave();
    }

    private void OnCurveChanged()
    {
        _service.NudgeFans();
        QueueSave();
    }

    private void CurvePreset_Click(object sender, RoutedEventArgs e)
    {
        var points = (string)((Button)sender).Tag switch
        {
            "quiet" => new List<CurvePoint>
            {
                new(45, 0), new(60, 15), new(70, 30), new(80, 50), new(88, 80), new(95, 100),
            },
            "aggressive" => new List<CurvePoint>
            {
                new(35, 20), new(45, 35), new(55, 50), new(65, 70), new(75, 90), new(85, 100),
            },
            _ => FanCurve.DefaultPoints(),
        };

        _cfg.Curve.Points = points;
        Curve.Curve = _cfg.Curve;
        Curve.InvalidateVisual();
        _service.NudgeFans();
        _cfg.Save();
    }

    private void Perf_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        var mode = (string)((RadioButton)sender).Tag switch
        {
            "performance" => PerformanceMode.Performance,
            "cool" => PerformanceMode.Cool,
            _ => PerformanceMode.Default,
        };

        // Runs off the UI thread: the BIOS lock may be held by the polling loop.
        Task.Run(() => _service.ApplyPerformanceMode(mode)).ContinueWith(t =>
        {
            if (!t.IsFaulted && !t.Result)
                _tray.ShowBalloon("OmenTuner", "Не удалось сменить режим производительности.");
        }, TaskScheduler.FromCurrentSynchronizationContext());

        QueueSave();
    }

    private void GpuPower_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        var level = (string)((RadioButton)sender).Tag switch
        {
            "min" => GpuPowerLevel.Minimum,
            "med" => GpuPowerLevel.Medium,
            _ => GpuPowerLevel.Maximum,
        };

        Task.Run(() => _service.ApplyGpuPower(level)).ContinueWith(t =>
        {
            if (!t.IsFaulted && !t.Result)
                _tray.ShowBalloon("OmenTuner", "Не удалось изменить питание видеокарты.");
        }, TaskScheduler.FromCurrentSynchronizationContext());

        QueueSave();
    }

    private void TrayMetric_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _cfg.TrayMetric = (string)((RadioButton)sender).Tag;
        QueueSave();
    }

    private void Setting_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        _cfg.StartMinimised = StartMinimisedCheck.IsChecked == true;
        _cfg.MinimiseToTray = MinimiseToTrayCheck.IsChecked == true;
        _cfg.RestoreModeOnStart = RestoreModeCheck.IsChecked == true;
        _cfg.ApplyPerformanceModeOnStart = ApplyPerfCheck.IsChecked == true;
        _cfg.ApplyGpuPowerOnStart = ApplyGpuCheck.IsChecked == true;
        QueueSave();
    }

    private void AutoStart_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        var (ok, message) = AutoStartCheck.IsChecked == true ? AutoStart.Enable() : AutoStart.Disable();
        if (!ok)
        {
            MessageBox.Show(message, "OmenTuner", MessageBoxButton.OK, MessageBoxImage.Warning);
            _loading = true;
            AutoStartCheck.IsChecked = AutoStart.IsEnabled();
            _loading = false;
        }
    }

    private void SafetySlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || SafetyValueText is null) return;
        _cfg.SafetyTempC = (int)Math.Round(SafetySlider.Value);
        SafetyValueText.Text = $"{_cfg.SafetyTempC} °C";
        QueueSave();
    }

    private void MinPercentSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || MinPercentValueText is null) return;
        _cfg.MinEffectivePercent = (int)Math.Round(MinPercentSlider.Value);
        MinPercentValueText.Text = $"{_cfg.MinEffectivePercent}%";
        _service.NudgeFans();
        QueueSave();
    }

    private void IntervalSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || IntervalValueText is null) return;
        _cfg.UpdateIntervalMs = (int)Math.Round(IntervalSlider.Value);
        IntervalValueText.Text = $"{_cfg.UpdateIntervalMs} мс";
        QueueSave();
    }

    private void OpenConfigFolder_Click(object sender, RoutedEventArgs e)
    {
        System.IO.Directory.CreateDirectory(AppConfig.Directory);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppConfig.Directory}\"") { UseShellExecute = true });
    }

    private void ResetSettings_Click(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show("Сбросить все настройки к значениям по умолчанию?",
            "OmenTuner", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        var fresh = new AppConfig();
        _cfg.Mode = fresh.Mode;
        _cfg.ManualFan1Percent = fresh.ManualFan1Percent;
        _cfg.ManualFan2Percent = fresh.ManualFan2Percent;
        _cfg.LinkFans = fresh.LinkFans;
        _cfg.Curve.Points = FanCurve.DefaultPoints();
        _cfg.SafetyTempC = fresh.SafetyTempC;
        _cfg.UpdateIntervalMs = fresh.UpdateIntervalMs;
        _cfg.MinEffectivePercent = fresh.MinEffectivePercent;
        _cfg.TrayMetric = fresh.TrayMetric;
        _cfg.StartMinimised = fresh.StartMinimised;
        _cfg.MinimiseToTray = fresh.MinimiseToTray;

        _service.SetMode(_cfg.Mode);
        LoadConfigIntoControls();
        Curve.InvalidateVisual();
        _cfg.Save();
    }

    // ---------------------------------------------------------- diagnostics

    private void RunProbe_Click(object sender, RoutedEventArgs e)
    {
        RunProbeButton.IsEnabled = false;
        DiagOutput.Text = "Опрос BIOS…";

        Task.Run(() => Probe.BiosReport(_service.Bios)).ContinueWith(t =>
        {
            DiagOutput.Text = t.IsFaulted ? "Ошибка: " + t.Exception?.GetBaseException().Message : t.Result;
            RunProbeButton.IsEnabled = true;
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void DumpSensors_Click(object sender, RoutedEventArgs e)
    {
        DiagOutput.Text = Probe.SensorReport(_service.Sensors);
    }

    private void CopyDiag_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(DiagOutput.Text);
        }
        catch
        {
            MessageBox.Show("Не удалось скопировать в буфер обмена.", "OmenTuner");
        }
    }

    // ----------------------------------------------------------------- tray

    private void WireTray()
    {
        _tray.ShowRequested += RestoreWindow;
        _tray.ExitRequested += ExitApplication;
        _tray.ModeRequested += mode =>
        {
            Dispatcher.Invoke(() =>
            {
                _loading = true;
                (mode switch
                {
                    FanMode.Curve => ModeCurve,
                    FanMode.Manual => ModeManual,
                    FanMode.Max => ModeMax,
                    _ => ModeAuto,
                }).IsChecked = true;
                _loading = false;

                _service.SetMode(mode);
                UpdateModePanels();
                _cfg.Save();
            });
        };
        _tray.SetMode(_cfg.Mode);
    }

    private void RestoreWindow()
    {
        Dispatcher.Invoke(() =>
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
            Topmost = true;
            Topmost = false;
        });
    }

    private void ExitApplication()
    {
        Dispatcher.Invoke(() =>
        {
            _exiting = true;
            _tray.Dispose();
            Application.Current.Shutdown();
        });
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == WindowState.Minimized && _cfg.MinimiseToTray) Hide();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_exiting && _cfg.MinimiseToTray)
        {
            // Closing the window keeps the fan policy running in the tray.
            e.Cancel = true;
            Hide();
            return;
        }

        _exiting = true;
        _service.Updated -= OnSensorsUpdated;
        _tray.Dispose();
        base.OnClosing(e);
        Application.Current.Shutdown();
    }

    // -------------------------------------------------------------- helpers

    private void QueueSave()
    {
        _saveDebounce.Stop();
        _saveDebounce.Start();
    }

    private static string DescribeBattery(BatteryInfo bat)
    {
        if (bat.OnAcPower == true)
            return bat.ChargeRateW is { } rate and > 0.1f
                ? $"зарядка, {rate:0.#} Вт"
                : bat.IsCharging ? "зарядка" : "от сети";

        string label = bat.DischargeRateW is { } d and > 0.1f ? $"разряд, {d:0.#} Вт" : "от батареи";
        return bat.Remaining is { } rem ? $"{label}, ~{rem:h\\:mm}" : label;
    }

    private static string Temp(double? value) => value is { } v ? $"{v:0}°" : "—";

    private Brush TempColour(double? value) => value switch
    {
        null => (Brush)FindResource("DimBrush"),
        < 60 => (Brush)FindResource("GoodBrush"),
        < 76 => (Brush)FindResource("TextBrush"),
        < 86 => (Brush)FindResource("WarnBrush"),
        _ => (Brush)FindResource("AccentBrush"),
    };

    private static System.Drawing.Color TrayColour(double? value) => value switch
    {
        null => System.Drawing.Color.Gray,
        < 60 => System.Drawing.Color.FromArgb(0x6E, 0xE7, 0x87),
        < 76 => System.Drawing.Color.White,
        < 86 => System.Drawing.Color.FromArgb(0xF5, 0xC2, 0x42),
        _ => System.Drawing.Color.FromArgb(0xFF, 0x6B, 0x6B),
    };

    private static string ModeName(FanMode mode) => mode switch
    {
        FanMode.Curve => "кривая",
        FanMode.Manual => "ручной",
        FanMode.Max => "максимум",
        _ => "авто",
    };

    private static string Join(params string?[] parts) =>
        string.Join(" · ", parts.Where(p => !string.IsNullOrEmpty(p)));
}
