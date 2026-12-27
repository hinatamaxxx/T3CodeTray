namespace T3CodeTray;

internal static class Program
{
    private const string SingleInstanceMutexName = @"Local\T3CodeTray_SingleInstance_v1";
    private const string ShowEventName = @"Local\T3CodeTray_ShowEvent_v1";
    private const string ExitOnlyEventName = @"Local\T3CodeTray_ExitOnlyEvent_v1";

    [STAThread]
    private static void Main(string[] args)
    {
        bool exitFlag = args.Any(a => a.Equals("--exit", StringComparison.OrdinalIgnoreCase));
        bool uninstallFlag = args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase));
        bool silentFlag = args.Any(a => a.Equals("--silent", StringComparison.OrdinalIgnoreCase));
        bool autostartFlag = args.Any(a => a.Equals("--autostart", StringComparison.OrdinalIgnoreCase));

        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        using var exitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ExitOnlyEventName);

        if (exitFlag)
        {
            exitSignal.Set();
            return;
        }

        ApplicationConfiguration.Initialize();
        NativeMethods.EnableNativeMenuDarkModeSupport();

        if (uninstallFlag)
        {
            Strings.SetLanguage(AppConfig.Load().Language);
            AppUninstaller.RunInteractiveUninstall(silentFlag, exitSignal);
            return;
        }

        using var mutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool isFirstInstance);
        if (!isFirstInstance)
        {
            // Second launch brings T3 Code to foreground.
            if (!autostartFlag)
            {
                showSignal.Set();
            }
            return;
        }

        var logger = new AppLogger();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            logger.Error("Unhandled UI thread exception (recovered)", e.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            logger.Error($"Unhandled domain exception (isTerminating={e.IsTerminating})", e.ExceptionObject as Exception);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            logger.Error("Unobserved task exception", e.Exception);
            e.SetObserved();
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            logger.Info("T3CodeTray process exiting.");
        };

        try
        {
            using var context = new TrayApplicationContext(autostartFlag, showSignal, exitSignal, logger);
            Application.Run(context);
        }
        catch (Exception ex)
        {
            logger.Error("Unhandled exception in T3CodeTray", ex);
        }
    }
}
