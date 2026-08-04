using System.Windows;
using System.Windows.Threading;
using OmenTuner.Config;
using OmenTuner.Control;
using OmenTuner.Diagnostics;

namespace OmenTuner;

public partial class App : Application
{
    private static Mutex? _instanceLock;

    public static AppConfig Config { get; private set; } = new();
    public static TunerService Service { get; private set; } = null!;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (HasSwitch(e.Args, "--probe"))
        {
            Probe.RunConsole(
                silent: HasSwitch(e.Args, "--silent"),
                writeTest: HasSwitch(e.Args, "--write-test"),
                fanTest: HasSwitch(e.Args, "--fan-test"),
                restoreTest: HasSwitch(e.Args, "--restore-test"),
                autoTest: HasSwitch(e.Args, "--auto-test"),
                confirmAuto: HasSwitch(e.Args, "--confirm-auto"));
            Shutdown();
            return;
        }

        _instanceLock = new Mutex(true, @"Global\OmenTuner.Instance", out bool isFirst);
        if (!isFirst)
        {
            MessageBox.Show("OmenTuner уже запущен — значок находится в области уведомлений.",
                            "OmenTuner", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnUnhandledException;

        Config = AppConfig.Load();
        Service = new TunerService(Config);
        Service.Start();

        // Fan setpoints are latched by the firmware, so a crash would otherwise leave the
        // fans frozen at whatever was last commanded with nothing left to adjust them.
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Service?.RestoreFirmwareControl();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => Service?.RestoreFirmwareControl();

        bool startHidden = Config.StartMinimised || HasSwitch(e.Args, "--tray");

        var window = new MainWindow(startHidden);
        MainWindow = window;
        if (!startHidden) window.Show();
    }

    private static void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show($"Непредвиденная ошибка:\n\n{e.Exception.Message}\n\n{e.Exception.StackTrace}",
                        "OmenTuner", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // Disposing the service hands the fans back to the firmware.
        Service?.Dispose();
        Config.Save();
        _instanceLock?.Dispose();
        base.OnExit(e);
    }

    private static bool HasSwitch(string[] args, string name) =>
        args.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
}
