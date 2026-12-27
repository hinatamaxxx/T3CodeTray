using System.Diagnostics;
using System.Drawing.Drawing2D;
using Microsoft.Win32;

namespace T3CodeTray;

internal enum SupervisorState
{
    Stopped,
    RunningVisible,
    RunningHidden,
    Updating,
    RestartScheduled,
    PausedCrashLoop,
    ApplyingUpdate
}

public sealed class TrayApplicationContext : ApplicationContext
{
    private const uint CmdStatus = 100;
    private const uint CmdToggleWindow = 101;
    private const uint CmdRestartT3 = 102;
    private const uint CmdStartInTray = 103;
    private const uint CmdAutostart = 104;
    private const uint CmdCloseToTray = 105;
    private const uint CmdAutoRestart = 106;
    private const uint CmdOpenLog = 107;
    private const uint CmdOpenDataDir = 108;
    private const uint CmdUninstall = 109;
    private const uint CmdExitTrayOnly = 110;
    private const uint CmdQuitAll = 111;
    private const uint CmdAutoUpdateT3 = 112;
    private const uint CmdAutoResumeAgents = 113;
    private const uint CmdAutoUpdateAiClis = 114;
    private const uint CmdCheckT3Update = 115;
    private const uint CmdApplyPendingUpdate = 116;
    private const uint CmdUpdateAiClisNow = 117;

    private readonly AppConfig _config;
    private readonly AppLogger _logger;
    private readonly WindowTracker _windowTracker;
    private readonly CrashBackoffTracker _backoff;
    private readonly CloseInterceptor _closeInterceptor;
    private readonly SynchronizationContext _uiContext;
    private readonly NativePopupMenuHost _nativeMenuHost;
    private readonly ActiveWorkMonitor _activityMonitor;
    private readonly UserActivityMonitor _userActivityMonitor;
    private readonly AgentRecoveryManager _recovery;
    private readonly T3UpdateManager _t3Updater;
    private readonly AiCliUpdateManager _aiCliUpdater;

    private readonly NotifyIcon _notifyIcon;
    private readonly System.Windows.Forms.Timer _watchdogTimer;
    private readonly System.Windows.Forms.Timer _startupHideTimer;
    private readonly System.Windows.Forms.Timer _restartTimer;
    private readonly System.Windows.Forms.Timer _activityTimer;
    private readonly System.Windows.Forms.Timer _maintenanceTimer;

    private readonly NativeMethods.WinEventDelegate _winEventDelegate;
    private IntPtr _showEventHook = IntPtr.Zero;

    private readonly RegisteredWaitHandle? _showSignalRegistration;
    private readonly RegisteredWaitHandle? _exitSignalRegistration;

    private SupervisorState _state = SupervisorState.Stopped;
    private bool _wasT3Running;
    private bool _wasHiddenBeforeExit;
    private bool _intentionalExit;
    private bool _intentionalRestart;
    private bool _cleanedUp;
    private DateTimeOffset _runningSince = DateTimeOffset.MinValue;
    private DateTimeOffset _suppressInitialShowUntil = DateTimeOffset.MinValue;
    private DateTimeOffset _updateStartedAt = DateTimeOffset.MinValue;
    private DateTimeOffset _updateFinishedAt = DateTimeOffset.MinValue;
    private string? _cachedExePath;
    private string _lastTooltip = string.Empty;

    // Active work / auto-update / recovery state (UI thread only unless noted).
    private volatile ActiveWorkSnapshot _lastActivity = ActiveWorkSnapshot.Unknown("not queried yet");
    private volatile UserActivitySnapshot? _lastUserActivity;
    private AutoUpdateBlockReason _lastUserBlockReason = AutoUpdateBlockReason.None;
    private long _lastActivityAtTicks; // UTC ticks, Volatile
    private int _activityQueryInFlight; // Interlocked
    private volatile bool _applyingUpdate;
    private bool _recoveryPending;
    private volatile bool _recoveryInFlight;
    private bool _aiCliRunning;
    private DateTimeOffset _nextAutoApplyAllowedAt = DateTimeOffset.MinValue;
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    private readonly CancellationTokenSource _shutdownCts = new();

    public TrayApplicationContext(
        bool launchedViaAutostart,
        EventWaitHandle showSignal,
        EventWaitHandle exitSignal,
        AppLogger logger)
    {
        _logger = logger;
        _config = AppConfig.Load();
        Strings.SetLanguage(_config.Language);
        _windowTracker = new WindowTracker();
        _backoff = new CrashBackoffTracker(_config.CrashLoopMaxRestarts, _config.CrashLoopWindowSeconds);
        _uiContext = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _nativeMenuHost = new NativePopupMenuHost(OnTaskbarCreated);

        _closeInterceptor = new CloseInterceptor(_uiContext, OnCloseIntercepted, _logger)
        {
            Enabled = _config.CloseToTray
        };
        _closeInterceptor.Start();

        _winEventDelegate = OnWinEventShow;

        var t3Home = _config.ResolveT3HomeDir();
        _activityMonitor = ActiveWorkMonitor.ForT3Home(t3Home);
        _userActivityMonitor = new UserActivityMonitor();
        _recovery = new AgentRecoveryManager(t3Home, _activityMonitor, _logger);
        _t3Updater = new T3UpdateManager(_config, _logger);
        _aiCliUpdater = new AiCliUpdateManager(_config, CanRunAiCliUpdateNow, _logger);
        if (_config.AutoResumeInterruptedAgents && _recovery.CurrentSnapshot is not null)
        {
            // A fresh snapshot survived a tray/T3 shutdown (crash, reboot): resume once T3 Code is up.
            _recoveryPending = true;
            _logger.Info($"Found recovery snapshot with {_recovery.CurrentSnapshot.ThreadIds.Count} thread(s); recovery will run when T3 Code is ready.");
        }

        _cachedExePath = T3Locator.FindT3Executable(_config.CustomT3ExePath);
        _notifyIcon = new NotifyIcon
        {
            Icon = LoadTrayIcon(_cachedExePath),
            Text = "T3 Code Tray",
            Visible = true,
            ContextMenuStrip = null // Use Windows native Win32 popup menu instead of WinForms ContextMenuStrip.
        };
        _notifyIcon.MouseUp += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                ToggleT3Window();
            }
            else if (e.Button == MouseButtons.Right)
            {
                ShowNativeContextMenu();
            }
        };

        _startupHideTimer = new System.Windows.Forms.Timer { Interval = 100 };
        _startupHideTimer.Tick += (_, _) => EnforceStartupHide();

        _restartTimer = new System.Windows.Forms.Timer { Interval = 2000 };
        _restartTimer.Tick += (_, _) =>
        {
            _restartTimer.Stop();
            ExecuteScheduledRestart();
        };

        _watchdogTimer = new System.Windows.Forms.Timer { Interval = 1500 };
        _watchdogTimer.Tick += (_, _) => WatchdogTick();

        _activityTimer = new System.Windows.Forms.Timer { Interval = 5000 };
        _activityTimer.Tick += (_, _) => BeginActivityQuery();

        _maintenanceTimer = new System.Windows.Forms.Timer { Interval = 60_000 };
        _maintenanceTimer.Tick += (_, _) => MaintenanceTick();

        _showSignalRegistration = ThreadPool.RegisterWaitForSingleObject(
            showSignal,
            (_, _) => _uiContext.Post(_ => ShowOrLaunchT3(), null),
            null,
            Timeout.Infinite,
            executeOnlyOnce: false);

        _exitSignalRegistration = ThreadPool.RegisterWaitForSingleObject(
            exitSignal,
            (_, _) => _uiContext.Post(_ => ExitTrayOnly(), null),
            null,
            Timeout.Infinite,
            executeOnlyOnce: false);

        _logger.Info($"T3CodeTray started (autostart={launchedViaAutostart}, startInTray={_config.StartInTray}, closeToTray={_config.CloseToTray}, autoRestart={_config.AutoRestartOnCrash}).");

        SystemEvents.SessionEnding += OnSessionEnding;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;

        InitializeOnStartup(launchedViaAutostart);
        _watchdogTimer.Start();
        _activityTimer.Start();
        _maintenanceTimer.Start();
        BeginActivityQuery();
    }

    private void OnTaskbarCreated()
    {
        if (_cleanedUp)
        {
            return;
        }
        _logger.Info("Explorer taskbar recreated; restoring tray icon.");
        _notifyIcon.Visible = false;
        _notifyIcon.Visible = true;
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            _logger.Info("System resumed from sleep; refreshing hooks and window state.");
            _uiContext.Post(_ =>
            {
                if (_cleanedUp) return;
                _closeInterceptor.ReinstallHooks();
                RefreshWindowState();
            }, null);
        }
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionUnlock)
        {
            _uiContext.Post(_ =>
            {
                if (_cleanedUp) return;
                _closeInterceptor.ReinstallHooks();
                RefreshWindowState();
            }, null);
        }
    }

    private void ShowNativeContextMenu()
    {
        var (_, toggleText) = GetStateLabels(_state);
        var statusText = BuildStatusText();
        bool autostartEnabled = StartupRegistry.IsEnabled();
        var ready = _t3Updater.Ready;
        bool showApplyNow = ready is not null && !_applyingUpdate && !_t3Updater.IsChecking && _t3Updater.State == T3UpdateState.ReadyWaitingForIdle;

        var items = new List<NativeMenuItemSpec>
        {
            new(CmdStatus, statusText, Enabled: false),
            NativeMenuItemSpec.Separator,
            new(CmdToggleWindow, toggleText, Enabled: !_applyingUpdate, IsDefault: true),
            new(CmdRestartT3, Strings.T("T3 Code を再起動", "Restart T3 Code"), Enabled: !_applyingUpdate),
            NativeMenuItemSpec.Separator,
            new(CmdStartInTray, Strings.T("通知領域で起動する", "Start hidden in tray"), Checked: _config.StartInTray),
            new(CmdAutostart, Strings.T("Windows ログイン時に自動起動", "Launch at Windows sign-in"), Checked: autostartEnabled),
            new(CmdCloseToTray, Strings.T("× ボタンで閉じずにトレイへ格納", "Close button minimizes to tray"), Checked: _config.CloseToTray),
            new(CmdAutoRestart, Strings.T("クラッシュ時に自動再起動", "Auto-restart on crash"), Checked: _config.AutoRestartOnCrash),
            new(CmdAutoUpdateT3, Strings.T("T3 Code を自動アップデート（待機時に適用）", "Auto-update T3 Code (apply when idle)"), Checked: _config.AutoUpdateT3Code),
            new(CmdAutoResumeAgents, Strings.T("再起動時に中断エージェントを自動復旧", "Auto-resume interrupted agents on restart"), Checked: _config.AutoResumeInterruptedAgents),
            new(CmdAutoUpdateAiClis, Strings.T("AI CLI（Claude/Codex/agy/Grok）を自動更新", "Auto-update AI CLIs (Claude/Codex/agy/Grok)"), Checked: _config.AutoUpdateAiClis),
            NativeMenuItemSpec.Separator,
            new(CmdCheckT3Update,
                _t3Updater.IsChecking
                    ? Strings.T("T3 Code のアップデートを確認中...", "Checking for T3 Code updates...")
                    : Strings.T("T3 Code のアップデートを確認", "Check for T3 Code updates"),
                Enabled: !_t3Updater.IsChecking && !_applyingUpdate),
        };
        if (showApplyNow)
        {
            items.Add(new(CmdApplyPendingUpdate, Strings.T(
                $"待機中のアップデート（{ready!.Version}）を今すぐ適用...（作業中スレッドは自動復旧）",
                $"Apply pending update ({ready!.Version}) now... (active threads auto-resume)")));
        }
        items.AddRange(new[]
        {
            new NativeMenuItemSpec(CmdUpdateAiClisNow,
                _aiCliRunning
                    ? Strings.T("AI CLI を更新中...", "Updating AI CLIs...")
                    : Strings.T("AI CLI を今すぐ確認・更新", "Check & update AI CLIs now"),
                Enabled: !_aiCliRunning && !_applyingUpdate),
            NativeMenuItemSpec.Separator,
            new(CmdOpenLog, Strings.T("ログを開く", "Open log file")),
            new(CmdOpenDataDir, Strings.T("設定フォルダを開く", "Open data folder")),
            new(CmdUninstall, Strings.T("アンインストール...", "Uninstall..."), Enabled: !_applyingUpdate),
            NativeMenuItemSpec.Separator,
            new(CmdExitTrayOnly, Strings.T("トレイのみ終了（T3 Code は維持）", "Exit tray helper only (keep T3 Code)"), Enabled: !_applyingUpdate),
            new(CmdQuitAll, Strings.T("T3 Code とトレイを完全終了", "Quit T3 Code and tray"), Enabled: !_applyingUpdate)
        });

        uint cmd = _nativeMenuHost.ShowAtCursor(items);
        switch (cmd)
        {
            case CmdToggleWindow:
                ToggleT3Window();
                break;
            case CmdRestartT3:
                RestartT3Manually();
                break;
            case CmdStartInTray:
                _config.StartInTray = !_config.StartInTray;
                SaveConfigSafe();
                break;
            case CmdAutostart:
                ToggleWindowsAutostart(!autostartEnabled);
                break;
            case CmdCloseToTray:
                _config.CloseToTray = !_config.CloseToTray;
                _closeInterceptor.Enabled = _config.CloseToTray;
                SaveConfigSafe();
                break;
            case CmdAutoRestart:
                _config.AutoRestartOnCrash = !_config.AutoRestartOnCrash;
                if (_config.AutoRestartOnCrash)
                {
                    _backoff.Reset();
                }
                SaveConfigSafe();
                break;
            case CmdAutoUpdateT3:
                _config.AutoUpdateT3Code = !_config.AutoUpdateT3Code;
                _t3Updater.ResetIdleTracking();
                SaveConfigSafe();
                break;
            case CmdAutoResumeAgents:
                _config.AutoResumeInterruptedAgents = !_config.AutoResumeInterruptedAgents;
                if (!_config.AutoResumeInterruptedAgents)
                {
                    _recoveryPending = false;
                    _recovery.ClearSnapshot();
                }
                SaveConfigSafe();
                break;
            case CmdAutoUpdateAiClis:
                _config.AutoUpdateAiClis = !_config.AutoUpdateAiClis;
                SaveConfigSafe();
                break;
            case CmdCheckT3Update:
                CheckT3UpdateAsync(manual: true);
                break;
            case CmdApplyPendingUpdate:
                ConfirmAndApplyPendingUpdateNow();
                break;
            case CmdUpdateAiClisNow:
                RunAiCliUpdateAsync(force: true);
                break;
            case CmdOpenLog:
                OpenPathInShell(_logger.LogPath);
                break;
            case CmdOpenDataDir:
                Directory.CreateDirectory(AppConfig.DefaultDataDirectory);
                OpenPathInShell(AppConfig.DefaultDataDirectory);
                break;
            case CmdUninstall:
                UninstallFromTray();
                break;
            case CmdExitTrayOnly:
                ExitTrayOnly();
                break;
            case CmdQuitAll:
                QuitT3AndTray();
                break;
        }
    }

    private void UninstallFromTray()
    {
        if (_applyingUpdate)
        {
            _logger.Info("Ignoring UninstallFromTray while T3 Code update is being applied.");
            return;
        }

        var result = MessageBox.Show(
            Strings.UninstallConfirmBody,
            Strings.UninstallConfirmTitle,
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button2);

        if (result != DialogResult.Yes)
        {
            return;
        }

        if (_applyingUpdate)
        {
            _logger.Info("Ignoring UninstallFromTray confirmation because T3 Code update started while dialog was open.");
            return;
        }

        _logger.Info("Uninstall confirmed from tray menu.");
        _intentionalExit = true;
        _watchdogTimer.Stop();
        _restartTimer.Stop();
        StopStartupHideSuppression();
        _closeInterceptor.Enabled = false;

        // Restore T3 Code if currently hidden before removing the tray helper.
        if (_windowTracker.IsT3Running())
        {
            var mainWindows = _windowTracker.FindMainWindows();
            if (!_windowTracker.HasAnyVisibleMainWindow(mainWindows))
            {
                _windowTracker.ShowMainWindows();
            }
        }

        _notifyIcon.Visible = false;

        // Show completion notice BEFORE scheduling delayed directory cleanup so the user reading the dialog
        // cannot hold T3CodeTray.exe locked past the cleanup timer; also disable logging so ProcessExit
        // never recreates tray.log inside the deleted directory.
        MessageBox.Show(
            Strings.UninstallCompleteBody,
            Strings.UninstallConfirmTitle,
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);

        _logger.Disable();
        AppUninstaller.RunInteractiveUninstall(silent: true);
        CleanupAndExit();
    }

    private void OnSessionEnding(object sender, SessionEndingEventArgs e)
    {
        _logger.Info($"Windows session ending ({e.Reason}); pausing watchdog.");
        _intentionalExit = true;
        _watchdogTimer.Stop();
        _restartTimer.Stop();
        StopStartupHideSuppression();
        _closeInterceptor.Enabled = false;
    }

    private void InitializeOnStartup(bool launchedViaAutostart)
    {
        if (_windowTracker.IsT3Running())
        {
            _wasT3Running = true;
            _runningSince = DateTimeOffset.UtcNow;
            if (_recoveryPending)
            {
                _recoveryPending = false;
                _logger.Info("Cleared pending recovery flag because T3 Code is already running.");
            }
            RefreshWindowState();
            _logger.Info("Attached to already-running T3 Code instance.");
        }
        else
        {
            bool hideOnLaunch = _config.StartInTray || launchedViaAutostart;
            LaunchT3(hideOnLaunch);
        }
    }

    private void OnCloseIntercepted(IntPtr hwnd)
    {
        if (_intentionalExit || _intentionalRestart)
        {
            return;
        }

        _logger.Info($"Intercepted close on HWND 0x{hwnd.ToInt64():X}; hiding T3 Code to tray.");
        _windowTracker.HideWindow(hwnd);
        RefreshWindowState();
    }

    private void BeginStartupHideSuppression()
    {
        _suppressInitialShowUntil = DateTimeOffset.UtcNow.AddMilliseconds(_config.StartupHideTimeoutMs);
        if (_showEventHook == IntPtr.Zero)
        {
            _showEventHook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_OBJECT_SHOW,
                NativeMethods.EVENT_OBJECT_SHOW,
                IntPtr.Zero,
                _winEventDelegate,
                0,
                0,
                NativeMethods.WINEVENT_OUTOFCONTEXT);
        }
        _startupHideTimer.Start();
    }

    private void StopStartupHideSuppression()
    {
        _suppressInitialShowUntil = DateTimeOffset.MinValue;
        _startupHideTimer.Stop();
        if (_showEventHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_showEventHook);
            _showEventHook = IntPtr.Zero;
        }
    }

    private void OnWinEventShow(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (idObject != NativeMethods.OBJID_WINDOW || hwnd == IntPtr.Zero)
        {
            return;
        }

        if (DateTimeOffset.UtcNow > _suppressInitialShowUntil)
        {
            StopStartupHideSuppression();
            return;
        }

        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        if (_windowTracker.GetT3ProcessIds().Contains(pid))
        {
            var cls = NativeMethods.GetWindowClassName(hwnd);
            if (string.Equals(cls, "Chrome_WidgetWin_1", StringComparison.Ordinal))
            {
                NativeMethods.ShowWindow(hwnd, NativeMethods.SW_HIDE);
            }
        }
    }

    private void EnforceStartupHide()
    {
        if (DateTimeOffset.UtcNow > _suppressInitialShowUntil)
        {
            StopStartupHideSuppression();
            RefreshWindowState();
            return;
        }

        int hidden = _windowTracker.HideAllVisibleT3Windows();
        if (hidden > 0)
        {
            var shortenedDeadline = DateTimeOffset.UtcNow.AddMilliseconds(2500);
            if (shortenedDeadline < _suppressInitialShowUntil)
            {
                _suppressInitialShowUntil = shortenedDeadline;
            }
        }
    }

    private void LaunchT3(bool hideOnStart)
    {
        var exePath = T3Locator.FindT3Executable(_config.CustomT3ExePath) ?? _cachedExePath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            _logger.Error("T3 Code executable not found.");
            UpdateStatus(SupervisorState.Stopped);
            _notifyIcon.ShowBalloonTip(
                4000,
                Strings.T("T3 Code が見つかりません", "T3 Code not found"),
                Strings.T(
                    "T3 Code の実行ファイルを検出できませんでした。インストール状態を確認してください。",
                    "Could not locate the T3 Code executable. Please verify your installation."),
                ToolTipIcon.Warning);
            return;
        }

        _cachedExePath = exePath;

        try
        {
            if (hideOnStart)
            {
                BeginStartupHideSuppression();
            }
            else
            {
                StopStartupHideSuppression();
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory,
                UseShellExecute = true
            };
            Process.Start(startInfo);
            _wasT3Running = true;
            _runningSince = DateTimeOffset.UtcNow;
            _logger.Info($"Launched T3 Code: {exePath} (hideOnStart={hideOnStart})");
            UpdateStatus(hideOnStart ? SupervisorState.RunningHidden : SupervisorState.RunningVisible);
            StartRecoveryIfPending(forced: false);
        }
        catch (Exception ex)
        {
            StopStartupHideSuppression();
            _logger.Error("Failed to launch T3 Code", ex);
            UpdateStatus(SupervisorState.Stopped);
        }
    }

    private void ToggleT3Window()
    {
        if (_applyingUpdate)
        {
            _logger.Info("Ignoring ToggleT3Window while T3 Code update is being applied.");
            return;
        }

        if (!_windowTracker.IsT3Running())
        {
            _backoff.Reset();
            LaunchT3(hideOnStart: false);
            return;
        }

        var mainWindows = _windowTracker.FindMainWindows();
        if (_windowTracker.HasAnyVisibleMainWindow(mainWindows))
        {
            StopStartupHideSuppression();
            _windowTracker.HideAllMainWindows();
            RefreshWindowState();
        }
        else
        {
            ShowOrLaunchT3();
        }
    }

    private void ShowOrLaunchT3()
    {
        if (_applyingUpdate)
        {
            _logger.Info("Ignoring ShowOrLaunchT3 while T3 Code update is being applied.");
            return;
        }

        StopStartupHideSuppression();
        if (!_windowTracker.IsT3Running())
        {
            _backoff.Reset();
            LaunchT3(hideOnStart: false);
            return;
        }

        if (!_windowTracker.ShowMainWindows())
        {
            var exe = T3Locator.FindT3Executable(_config.CustomT3ExePath) ?? _cachedExePath;
            if (!string.IsNullOrWhiteSpace(exe) && File.Exists(exe))
            {
                try
                {
                    Process.Start(new ProcessStartInfo { FileName = exe, UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    _logger.Warn($"Fallback reveal failed: {ex.Message}");
                }
            }
        }

        RefreshWindowState();
    }

    private void RestartT3Manually()
    {
        if (_applyingUpdate)
        {
            _logger.Info("Ignoring RestartT3Manually while T3 Code update is being applied.");
            return;
        }

        _backoff.Reset();
        _intentionalRestart = true;
        _restartTimer.Stop();
        StopStartupHideSuppression();
        _closeInterceptor.Enabled = false;

        _logger.Info("Manual restart requested.");
        if (_config.AutoResumeInterruptedAgents && _recovery.CurrentSnapshot is not null)
        {
            _recoveryPending = true;
        }
        if (_windowTracker.IsT3Running())
        {
            _windowTracker.RequestGracefulClose();
        }

        Task.Run(async () =>
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(8);
            while (_windowTracker.IsT3Running() && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(250);
            }

            _uiContext.Post(_ =>
            {
                _intentionalRestart = false;
                _closeInterceptor.Enabled = _config.CloseToTray;
                LaunchT3(hideOnStart: false);
            }, null);
        });
    }

    private void WatchdogTick()
    {
        if (_intentionalExit || _intentionalRestart || _applyingUpdate)
        {
            return;
        }

        var pids = _windowTracker.GetT3ProcessIds();
        bool isRunning = pids.Count > 0;
        var now = DateTimeOffset.UtcNow;

        if (isRunning)
        {
            if (!_wasT3Running)
            {
                _runningSince = now;
                _logger.Info("Detected T3 Code running.");
                StartRecoveryIfPending(forced: false);
            }

            _wasT3Running = true;
            _updateStartedAt = DateTimeOffset.MinValue;
            _updateFinishedAt = DateTimeOffset.MinValue;
            _restartTimer.Stop();

            var detected = T3Locator.FindT3Executable(_config.CustomT3ExePath);
            if (!string.IsNullOrWhiteSpace(detected))
            {
                _cachedExePath = detected;
            }

            _backoff.NotifyStableRunning(now, _runningSince);

            var mainWindows = _windowTracker.FindMainWindows(pids);
            _closeInterceptor.UpdateTrackedMainWindows(mainWindows);
            _userActivityMonitor.RecordForegroundObservation(pids, now);

            bool anyVisible = _windowTracker.HasAnyVisibleMainWindow(mainWindows);
            _wasHiddenBeforeExit = !anyVisible && mainWindows.Count > 0;
            UpdateStatus(anyVisible ? SupervisorState.RunningVisible : SupervisorState.RunningHidden);
            return;
        }

        _closeInterceptor.UpdateTrackedMainWindows(Array.Empty<IntPtr>());
        StopStartupHideSuppression();

        if (T3Locator.IsUpdaterRunning())
        {
            if (_state != SupervisorState.Updating)
            {
                _logger.Info("T3 Code updater detected; pausing auto-restart until update finishes.");
                _updateStartedAt = now;
            }
            _updateFinishedAt = DateTimeOffset.MinValue;
            _restartTimer.Stop();
            _wasT3Running = false;
            UpdateStatus(SupervisorState.Updating);
            return;
        }

        if (_state == SupervisorState.Updating)
        {
            if (_updateFinishedAt == DateTimeOffset.MinValue)
            {
                _updateFinishedAt = now;
                _logger.Info("Updater process exited; waiting briefly for T3 Code to relaunch itself.");
                return;
            }

            if (now - _updateFinishedAt < TimeSpan.FromSeconds(6))
            {
                return;
            }

            _logger.Info("T3 Code did not auto-relaunch after update; launching updated T3 Code.");
            _updateStartedAt = DateTimeOffset.MinValue;
            _updateFinishedAt = DateTimeOffset.MinValue;
            _backoff.Reset();
            LaunchT3(hideOnStart: _wasHiddenBeforeExit && _config.StartInTray);
            return;
        }

        if (_wasT3Running)
        {
            _wasT3Running = false;
            _logger.Warn("T3 Code exited unexpectedly.");
            if (_config.AutoResumeInterruptedAgents && _recovery.CurrentSnapshot is not null)
            {
                _recoveryPending = true;
                _logger.Info("Active agents were running at exit; they will be resumed after T3 Code restarts.");
            }

            if (!_config.AutoRestartOnCrash)
            {
                UpdateStatus(SupervisorState.Stopped);
                return;
            }

            var decision = _backoff.RecordUnexpectedExit(now);
            if (!decision.Allowed)
            {
                _logger.Error("Crash-loop protection tripped; pausing automatic restarts.");
                UpdateStatus(SupervisorState.PausedCrashLoop);
                _notifyIcon.ShowBalloonTip(
                    5000,
                    Strings.T("T3 Code の自動再起動を一時停止しました", "T3 Code auto-restart paused"),
                    Strings.T(
                        "短時間に繰り返し終了したため保護機能を働かせました。トレイメニューから手動で再起動してください。",
                        "T3 Code exited repeatedly in a short window. Restart it manually from the tray menu."),
                    ToolTipIcon.Warning);
                return;
            }

            _logger.Info($"Scheduling auto-restart in {decision.Delay.TotalSeconds:0}s (attempt {decision.RecentRestarts}).");
            UpdateStatus(SupervisorState.RestartScheduled);
            _restartTimer.Interval = (int)Math.Max(2000, decision.Delay.TotalMilliseconds);
            _restartTimer.Start();
        }
        else if (_state != SupervisorState.RestartScheduled && _state != SupervisorState.PausedCrashLoop)
        {
            UpdateStatus(SupervisorState.Stopped);
        }
    }

    private void ExecuteScheduledRestart()
    {
        if (_intentionalExit || _intentionalRestart || _windowTracker.IsT3Running())
        {
            return;
        }

        if (T3Locator.IsUpdaterRunning())
        {
            _logger.Info("Updater detected at restart time; deferring to updater.");
            _updateStartedAt = DateTimeOffset.UtcNow;
            UpdateStatus(SupervisorState.Updating);
            return;
        }

        bool restartHidden = _wasHiddenBeforeExit;
        LaunchT3(hideOnStart: restartHidden);

        if (_config.NotifyOnAutoRestart)
        {
            _notifyIcon.ShowBalloonTip(
                3000,
                Strings.T("T3 Code を自動再起動しました", "T3 Code restarted automatically"),
                restartHidden
                    ? Strings.T("終了を検知したため通知領域で再起動しました。", "Unexpected exit detected; relaunched hidden in the tray.")
                    : Strings.T("終了を検知したため自動で再起動しました。", "Unexpected exit detected; relaunched automatically."),
                ToolTipIcon.Info);
        }
    }

    private void RefreshWindowState()
    {
        var pids = _windowTracker.GetT3ProcessIds();
        if (pids.Count == 0)
        {
            _closeInterceptor.UpdateTrackedMainWindows(Array.Empty<IntPtr>());
            UpdateStatus(SupervisorState.Stopped);
            return;
        }

        var mainWindows = _windowTracker.FindMainWindows(pids);
        _closeInterceptor.UpdateTrackedMainWindows(mainWindows);
        bool anyVisible = _windowTracker.HasAnyVisibleMainWindow(mainWindows);
        _wasHiddenBeforeExit = !anyVisible && mainWindows.Count > 0;
        UpdateStatus(anyVisible ? SupervisorState.RunningVisible : SupervisorState.RunningHidden);
    }

    private static (string statusText, string toggleText) GetStateLabels(SupervisorState state) => state switch
    {
        SupervisorState.RunningVisible => (Strings.T("状態: 実行中", "Status: Running"), Strings.T("T3 Code をトレイへ隠す", "Hide T3 Code to tray")),
        SupervisorState.RunningHidden => (Strings.T("状態: 実行中（トレイ格納中）", "Status: Running (in tray)"), Strings.T("T3 Code を表示", "Show T3 Code")),
        SupervisorState.Updating => (Strings.T("状態: アップデート中...", "Status: Updating..."), Strings.T("T3 Code を表示", "Show T3 Code")),
        SupervisorState.RestartScheduled => (Strings.T("状態: 再起動待機中...", "Status: Restart scheduled..."), Strings.T("T3 Code を起動", "Launch T3 Code")),
        SupervisorState.PausedCrashLoop => (Strings.T("状態: 自動再起動一時停止（連続終了検知）", "Status: Auto-restart paused (crash loop)"), Strings.T("T3 Code を起動", "Launch T3 Code")),
        SupervisorState.ApplyingUpdate => (Strings.T("状態: アップデート適用中...", "Status: Applying update..."), Strings.T("T3 Code を表示", "Show T3 Code")),
        _ => (Strings.T("状態: 停止中", "Status: Stopped"), Strings.T("T3 Code を起動", "Launch T3 Code"))
    };

    private void UpdateStatus(SupervisorState state)
    {
        _state = state;
        var tooltip = state switch
        {
            SupervisorState.RunningVisible => Strings.T("T3 Code Tray — 実行中", "T3 Code Tray — Running"),
            SupervisorState.RunningHidden => Strings.T("T3 Code Tray — トレイ格納中", "T3 Code Tray — Hidden in tray"),
            SupervisorState.Updating => Strings.T("T3 Code Tray — アップデート中", "T3 Code Tray — Updating"),
            SupervisorState.RestartScheduled => Strings.T("T3 Code Tray — 再起動待機中", "T3 Code Tray — Restarting"),
            SupervisorState.PausedCrashLoop => Strings.T("T3 Code Tray — 再起動一時停止", "T3 Code Tray — Restart paused"),
            SupervisorState.ApplyingUpdate => Strings.T("T3 Code Tray — アップデート適用中", "T3 Code Tray — Applying update"),
            _ => Strings.T("T3 Code Tray — 停止中", "T3 Code Tray — Stopped")
        };

        var trimmed = tooltip.Length > 63 ? tooltip[..63] : tooltip;
        if (!string.Equals(_lastTooltip, trimmed, StringComparison.Ordinal))
        {
            _lastTooltip = trimmed;
            _notifyIcon.Text = trimmed;
        }
    }

    // ======================= Active work / updates / recovery =======================

    private bool IsT3RunningState =>
        _state is SupervisorState.RunningVisible or SupervisorState.RunningHidden;

    private string BuildStatusText()
    {
        if (_applyingUpdate || _state == SupervisorState.ApplyingUpdate)
        {
            return Strings.T("状態: アップデート適用中...", "Status: Applying update...");
        }

        if (_aiCliRunning)
        {
            var target = _aiCliUpdater.CurrentTarget;
            return target is null
                ? Strings.T("状態: AI CLI 更新中...", "Status: Updating AI CLIs...")
                : Strings.T($"状態: AI CLI 更新中...（{target}）", $"Status: Updating AI CLI ({target})...");
        }

        var (baseText, _) = GetStateLabels(_state);
        if (!IsT3RunningState)
        {
            return baseText;
        }

        var activity = _lastActivity;
        var ready = _t3Updater.Ready;
        if (ready is not null && _t3Updater.State == T3UpdateState.ReadyWaitingForIdle && _config.AutoUpdateT3Code)
        {
            if (activity.HasActiveWork)
            {
                return Strings.T($"状態: アプデ待機中 ({ready.Version} / 作業中)", $"Status: Update pending ({ready.Version} / busy)");
            }

            var block = GetCurrentUserBlockReason(_lastUserActivity);
            return block switch
            {
                AutoUpdateBlockReason.VoiceRecording => Strings.T($"状態: アプデ待機中 ({ready.Version} / 音声入力中)", $"Status: Update pending ({ready.Version} / recording)"),
                AutoUpdateBlockReason.AudioQueryFailed => Strings.T($"状態: アプデ待機中 ({ready.Version} / 音声確認待ち)", $"Status: Update pending ({ready.Version} / audio check)"),
                AutoUpdateBlockReason.T3ForegroundActive or AutoUpdateBlockReason.T3RecentlyFocused => Strings.T($"状態: アプデ待機中 ({ready.Version} / 操作中)", $"Status: Update pending ({ready.Version} / active)"),
                _ => Strings.T($"状態: アプデ待機中 ({ready.Version})", $"Status: Update pending ({ready.Version})")
            };
        }

        if (activity.QuerySucceeded && activity.HasActiveWork)
        {
            int threads = activity.ActiveTopLevelThreadIds.Count;
            int subagents = activity.ActiveSubagentCount;
            var parts = new List<string>();
            if (threads > 0) parts.Add(Strings.T($"作業中スレッド {threads}", $"{threads} thread(s)"));
            if (subagents > 0) parts.Add(Strings.T($"サブエージェント {subagents}", $"{subagents} subagent(s)"));
            if (activity.ActiveWorkflowCount > 0) parts.Add(Strings.T($"ワークフロー {activity.ActiveWorkflowCount}", $"{activity.ActiveWorkflowCount} workflow(s)"));
            if (parts.Count == 0 && activity.ActiveAuxWorkCount > 0) parts.Add(Strings.T("エージェント処理中", "agent active"));
            if (parts.Count > 0)
            {
                return Strings.T($"状態: 実行中（{string.Join(" / ", parts)}）", $"Status: Running ({string.Join(" / ", parts)})");
            }
        }

        return baseText;
    }

    private AutoUpdateBlockReason GetCurrentUserBlockReason(UserActivitySnapshot? userSnap)
    {
        if (userSnap is null)
        {
            return AutoUpdateBlockReason.T3ForegroundActive;
        }

        return userSnap.GetAutoUpdateBlockReason(
            TimeSpan.FromSeconds(_config.ForegroundUserIdleSeconds),
            TimeSpan.FromSeconds(_config.RecentFocusGraceSeconds));
    }

    private void BeginActivityQuery()
    {
        if (_cleanedUp || Interlocked.Exchange(ref _activityQueryInFlight, 1) != 0)
        {
            return;
        }

        Task.Run(() =>
        {
            ActiveWorkSnapshot snap;
            UserActivitySnapshot userSnap;
            var now = DateTimeOffset.UtcNow;
            try
            {
                snap = _activityMonitor.GetSnapshot();
            }
            catch (Exception ex)
            {
                snap = ActiveWorkSnapshot.Unknown(ex.Message);
            }

            try
            {
                userSnap = _userActivityMonitor.GetSnapshot(_windowTracker, now);
            }
            catch (Exception ex)
            {
                userSnap = new UserActivitySnapshot(
                    IsT3CapturingAudio: false,
                    IsT3Foreground: true,
                    HasVisibleT3Window: true,
                    SystemIdleDuration: TimeSpan.Zero,
                    LastT3ForegroundAt: now,
                    ObservedAt: now,
                    AudioQuerySucceeded: false,
                    AudioQueryError: ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _activityQueryInFlight, 0);
            }

            _uiContext.Post(_ => OnActivitySnapshot(snap, userSnap), null);
        });
    }

    private void OnActivitySnapshot(ActiveWorkSnapshot snap, UserActivitySnapshot userSnap)
    {
        if (_cleanedUp)
        {
            return;
        }

        try
        {
            var previous = _lastActivity;
            _lastActivity = snap;
            _lastUserActivity = userSnap;
            var now = DateTimeOffset.UtcNow;
            Volatile.Write(ref _lastActivityAtTicks, now.UtcTicks);

            if (previous.QuerySucceeded != snap.QuerySucceeded && !snap.QuerySucceeded)
            {
                _logger.Warn($"Active work query failed (treated as busy): {snap.Error}");
            }
            else if (snap.QuerySucceeded && (previous.ActiveTopLevelThreadIds.Count != snap.ActiveTopLevelThreadIds.Count ||
                                             previous.ActiveSubagentCount != snap.ActiveSubagentCount ||
                                             previous.ActiveAuxWorkCount != snap.ActiveAuxWorkCount))
            {
                _logger.Info($"Active work: runs={snap.ActiveRunCount}, subagents={snap.ActiveSubagentCount}, turns={snap.ActiveTurnCount}, workflows={snap.ActiveWorkflowCount}, aux={snap.ActiveAuxWorkCount}, topLevelThreads={snap.ActiveTopLevelThreadIds.Count}.");
            }

            // Keep the recovery snapshot up to date only while T3 Code is up and stable.
            if (_config.AutoResumeInterruptedAgents && IsT3RunningState && _wasT3Running &&
                !_applyingUpdate && !_recoveryPending && !_recoveryInFlight && !_intentionalRestart && !_intentionalExit &&
                _windowTracker.IsT3Running())
            {
                _recovery.ObserveActiveWork(snap, now);
            }

            var blockReason = GetCurrentUserBlockReason(userSnap);
            if (_t3Updater.Ready is not null && _t3Updater.State == T3UpdateState.ReadyWaitingForIdle && _config.AutoUpdateT3Code)
            {
                if (blockReason != _lastUserBlockReason)
                {
                    if (blockReason != AutoUpdateBlockReason.None)
                    {
                        _logger.Info($"Deferring T3 Code auto-update while user activity guard is active: {blockReason}" +
                            (userSnap.AudioQueryError is not null ? $" ({userSnap.AudioQueryError})" : string.Empty));
                    }
                    else
                    {
                        _logger.Info("User activity guard cleared; idle grace countdown can proceed.");
                    }
                }
            }
            _lastUserBlockReason = blockReason;

            if (_config.AutoUpdateT3Code && !_applyingUpdate && !_intentionalRestart && !_recoveryInFlight && !_aiCliRunning &&
                IsT3RunningState && now >= _nextAutoApplyAllowedAt &&
                _t3Updater.ObserveIdleAndShouldApply(
                    snap,
                    now,
                    TimeSpan.FromSeconds(_config.IdleGraceSecondsBeforeUpdate),
                    userSafeToAutoUpdate: blockReason == AutoUpdateBlockReason.None))
            {
                _logger.Info("T3 Code has been confirmed idle (no active agents, voice recording, or active user interaction) for the grace period; applying the pending update.");
                ApplyPendingUpdateAsync(forced: false);
            }
        }
        catch (Exception ex)
        {
            _logger.Error("Active work handling failed", ex);
        }
    }

    private void MaintenanceTick()
    {
        if (_cleanedUp || _intentionalExit)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;

        // T3 Code update check: first ~2 minutes after start, then every configured interval.
        if (_config.AutoUpdateT3Code && !_applyingUpdate && !_t3Updater.IsChecking)
        {
            bool firstCheckDue = _t3Updater.LastCheckedAt == DateTimeOffset.MinValue && now - _startedAt >= TimeSpan.FromMinutes(2);
            bool periodicDue = _t3Updater.LastCheckedAt != DateTimeOffset.MinValue &&
                now - _t3Updater.LastCheckedAt >= TimeSpan.FromMinutes(_config.T3UpdateCheckIntervalMinutes);
            if (firstCheckDue || periodicDue)
            {
                CheckT3UpdateAsync(manual: false);
            }
            else if (_t3Updater.Ready is null)
            {
                var exe = _cachedExePath ?? T3Locator.FindT3Executable(_config.CustomT3ExePath);
                _ = Task.Run(() => _t3Updater.TryAdoptPendingUpdate(exe));
            }
        }

        // AI CLI update: only when due and T3 Code is confirmed idle.
        if (_config.AutoUpdateAiClis && !_aiCliRunning && now - _startedAt >= TimeSpan.FromMinutes(3) && CanRunAiCliUpdateNow())
        {
            RunAiCliUpdateAsync(force: false);
        }
    }

    /// <summary>Called from a background thread by AiCliUpdateManager; reads only immutable snapshots / flags.</summary>
    private bool CanRunAiCliUpdateNow()
    {
        var activity = _lastActivity;
        return activity.IsConfirmedIdle &&
            !_applyingUpdate &&
            !_recoveryInFlight &&
            _t3Updater.State != T3UpdateState.Applying &&
            DateTimeOffset.UtcNow.UtcTicks - Volatile.Read(ref _lastActivityAtTicks) < TimeSpan.FromSeconds(30).Ticks;
    }

    private async void CheckT3UpdateAsync(bool manual)
    {
        try
        {
            if (_t3Updater.IsChecking)
            {
                return;
            }

            var exe = _cachedExePath ?? T3Locator.FindT3Executable(_config.CustomT3ExePath);
            var ready = await Task.Run(() => _t3Updater.CheckAndDownloadAsync(exe, _shutdownCts.Token));
            if (_cleanedUp)
            {
                return;
            }

            if (!manual)
            {
                return;
            }

            if (ready is not null)
            {
                bool busy = _lastActivity.HasActiveWork;
                string body;
                if (!_config.AutoUpdateT3Code)
                {
                    body = Strings.T(
                        $"{ready.Version} をダウンロード済みです。トレイメニューの「待機中のアップデート（{ready.Version}）を今すぐ適用...」から適用できます。",
                        $"{ready.Version} is downloaded. Use 'Apply pending update ({ready.Version}) now...' in the tray menu to install it.");
                }
                else
                {
                    body = busy
                        ? Strings.T(
                            $"{ready.Version} をダウンロード済みです。作業中のスレッドが終わり次第、自動で適用します。",
                            $"{ready.Version} is downloaded. It will install automatically once active work finishes.")
                        : Strings.T(
                            $"{ready.Version} をダウンロード済みです。T3 Code が待機状態になると自動で適用します。",
                            $"{ready.Version} is downloaded. It will install automatically once T3 Code is idle.");
                }
                _notifyIcon.ShowBalloonTip(
                    5000,
                    Strings.T("T3 Code のアップデートを準備しました", "T3 Code update ready"),
                    body,
                    ToolTipIcon.Info);
            }
            else if (_t3Updater.LastError is not null)
            {
                _notifyIcon.ShowBalloonTip(
                    5000,
                    Strings.T("T3 Code のアップデート確認に失敗しました", "T3 Code update check failed"),
                    _t3Updater.LastError,
                    ToolTipIcon.Warning);
            }
            else
            {
                var current = _t3Updater.GetInstalledVersion(exe) ?? Strings.T("不明", "unknown");
                _notifyIcon.ShowBalloonTip(
                    4000,
                    Strings.T("T3 Code は最新です", "T3 Code is up to date"),
                    Strings.T($"現在のバージョン: {current}", $"Current version: {current}"),
                    ToolTipIcon.Info);
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
        catch (Exception ex)
        {
            _logger.Error("T3 Code update check failed", ex);
        }
    }

    private void ConfirmAndApplyPendingUpdateNow()
    {
        var ready = _t3Updater.Ready;
        if (ready is null || _applyingUpdate || _t3Updater.IsChecking)
        {
            return;
        }

        var activity = _lastActivity;
        string workText = activity.QuerySucceeded
            ? Strings.T(
                $"作業中スレッド {activity.ActiveTopLevelThreadIds.Count} / サブエージェント {activity.ActiveSubagentCount}",
                $"{activity.ActiveTopLevelThreadIds.Count} active thread(s) / {activity.ActiveSubagentCount} subagent(s)")
            : Strings.T("作業状況を確認できませんでした", "Could not verify active work");

        var result = MessageBox.Show(
            Strings.T(
                $"T3 Code {ready.Version} を今すぐ適用しますか？\n\n" +
                $"現在の状況: {workText}\n\n" +
                "・T3 Code を一度終了してアップデートし、自動で再起動します。\n" +
                (_config.AutoResumeInterruptedAgents
                    ? "・中断された作業中スレッドには、再起動後に続きを再開するよう自動でメッセージを送ります。"
                    : "・「再起動時に中断エージェントを自動復旧」が OFF のため、中断した作業は自動で再開されません。"),
                $"Apply T3 Code {ready.Version} now?\n\n" +
                $"Current status: {workText}\n\n" +
                "- T3 Code will close, install the update, and relaunch automatically.\n" +
                (_config.AutoResumeInterruptedAgents
                    ? "- Interrupted active threads will automatically receive a resume prompt after restart."
                    : "- 'Auto-resume interrupted agents' is OFF, so interrupted work will not be resumed automatically.")),
            Strings.T("T3 Code のアップデート", "Update T3 Code"),
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button2);

        if (result == DialogResult.Yes)
        {
            ApplyPendingUpdateAsync(forced: true);
        }
    }

    private async void ApplyPendingUpdateAsync(bool forced)
    {
        var ready = _t3Updater.Ready;
        if (ready is null || _applyingUpdate || _t3Updater.IsChecking || _cleanedUp)
        {
            return;
        }

        _applyingUpdate = true;
        bool enteredApplyPhase = false;
        bool wasRunning = false;
        bool wasHidden = _config.StartInTray;
        bool success = false;
        bool blockAutoRetry = false;
        string message = string.Empty;

        try
        {
            // Re-verify after setting _applyingUpdate so a concurrent update check cannot overlap.
            if (_t3Updater.IsChecking)
            {
                _logger.Info("Deferring T3 Code update apply while an update check is in progress.");
                return;
            }

            // Check installed version BEFORE closing T3 Code to prevent phantom restarts when already up to date.
            var exeBeforeClose = T3Locator.FindT3Executable(_config.CustomT3ExePath) ?? _cachedExePath;
            var installedBeforeClose = _t3Updater.GetInstalledVersion(exeBeforeClose);
            if (installedBeforeClose is not null && !T3VersionComparer.IsNewer(ready.Version, installedBeforeClose))
            {
                _logger.Info($"T3 Code is already at {installedBeforeClose}; clearing pending update {ready.Version} without restarting.");
                _t3Updater.MarkApplyFinished(success: true);
                return;
            }

            if (!forced)
            {
                // Final fresh pre-close safety gate with timeout to eliminate TOCTOU races with
                // newly started agents, voice recording, or active typing/focus.
                ActiveWorkSnapshot freshActivity;
                UserActivitySnapshot freshUser;
                try
                {
                    (freshActivity, freshUser) = await Task.Run(() =>
                    {
                        var now = DateTimeOffset.UtcNow;
                        return (_activityMonitor.GetSnapshot(), _userActivityMonitor.GetSnapshot(_windowTracker, now));
                    }).WaitAsync(TimeSpan.FromSeconds(15), _shutdownCts.Token);
                }
                catch (TimeoutException)
                {
                    _logger.Warn("Deferring T3 Code auto-update: pre-close activity probe timed out.");
                    _t3Updater.ResetIdleTracking();
                    return;
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                if (_cleanedUp || _intentionalExit)
                {
                    return;
                }

                _lastActivity = freshActivity;
                _lastUserActivity = freshUser;
                Volatile.Write(ref _lastActivityAtTicks, DateTimeOffset.UtcNow.UtcTicks);

                var freshBlock = GetCurrentUserBlockReason(freshUser);
                if (!freshActivity.IsConfirmedIdle || freshBlock != AutoUpdateBlockReason.None)
                {
                    _logger.Info($"Deferring T3 Code auto-update at pre-close gate (activeWork={!freshActivity.IsConfirmedIdle}, userBlock={freshBlock}).");
                    _t3Updater.ResetIdleTracking();
                    return;
                }
            }

            enteredApplyPhase = true;
            _intentionalRestart = true;
            _restartTimer.Stop();
            StopStartupHideSuppression();
            _closeInterceptor.Enabled = false;
            _t3Updater.MarkApplying();
            UpdateStatus(SupervisorState.ApplyingUpdate);

            wasRunning = _windowTracker.IsT3Running();
            wasHidden = wasRunning
                ? !_windowTracker.HasAnyVisibleMainWindow(_windowTracker.FindMainWindows())
                : _config.StartInTray;
            _logger.Info($"Applying T3 Code update {ready.Version} (forced={forced}, wasRunning={wasRunning}, wasHidden={wasHidden}).");

            if (forced && _config.AutoResumeInterruptedAgents)
            {
                var fresh = await Task.Run(() => _activityMonitor.GetSnapshot());
                var ids = fresh.QuerySucceeded ? fresh.ActiveTopLevelThreadIds : _lastActivity.ActiveTopLevelThreadIds;
                if (ids.Count > 0)
                {
                    _recovery.SaveSnapshot(ids, DateTimeOffset.UtcNow, "forced-update");
                }
                _recoveryPending = _recovery.CurrentSnapshot is not null;
            }

            if (wasRunning)
            {
                _windowTracker.RequestGracefulClose();
                var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
                while (_windowTracker.IsT3Running() && DateTimeOffset.UtcNow < deadline)
                {
                    await Task.Delay(500);
                }

                if (_windowTracker.IsT3Running())
                {
                    blockAutoRetry = !forced;
                    message = Strings.T(
                        "T3 Code が 20 秒以内に終了しなかったため、アップデートを中止しました。",
                        "T3 Code did not exit within 20 seconds; update aborted.");
                    _logger.Warn(message);
                    return;
                }
            }

            // T3 Code's own updater may install its pending update on quit; let it finish first.
            var updaterDeadline = DateTimeOffset.UtcNow.AddMinutes(5);
            while (T3Locator.IsUpdaterRunning() && DateTimeOffset.UtcNow < updaterDeadline)
            {
                await Task.Delay(1000);
            }

            var exe = T3Locator.FindT3Executable(_config.CustomT3ExePath) ?? _cachedExePath;
            var installedNow = T3UpdateManager.GetExeVersion(exe);
            if (installedNow is not null && !T3VersionComparer.IsNewer(ready.Version, installedNow))
            {
                _logger.Info($"T3 Code is already at {installedNow}; skipping installer.");
                success = true;
            }
            else if (_windowTracker.IsT3Running())
            {
                // Guard against T3 Code being relaunched (still on the old version) before NSIS runs.
                message = Strings.T(
                    "インストーラー実行前に T3 Code が再起動されたため、アップデートを中止しました。",
                    "T3 Code was relaunched before the installer ran; update aborted.");
                _logger.Warn(message);
                return;
            }
            else
            {
                var (ok, msg) = await Task.Run(() => _t3Updater.RunInstallerAsync(ready, _shutdownCts.Token));
                if (!ok)
                {
                    success = false;
                    blockAutoRetry = !forced;
                    message = msg;
                    _logger.Error($"T3 Code installer failed: {msg}");
                }
                else
                {
                    var exeAfter = T3Locator.FindT3Executable(_config.CustomT3ExePath) ?? exe;
                    var installedAfter = T3UpdateManager.GetExeVersion(exeAfter);
                    if (installedAfter is not null && !T3VersionComparer.IsNewer(ready.Version, installedAfter))
                    {
                        success = true;
                        message = "ok";
                    }
                    else
                    {
                        success = false;
                        blockAutoRetry = !forced;
                        message = Strings.T(
                            $"インストーラーは完了しましたが、バージョンが {ready.Version} に更新されませんでした（現在: {installedAfter ?? "不明"}）。",
                            $"Installer finished, but the installed version did not update to {ready.Version} (current: {installedAfter ?? "unknown"}).");
                        _logger.Warn(message);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            message = ex.Message;
            blockAutoRetry = !forced;
            _logger.Error("Applying T3 Code update failed", ex);
        }
        finally
        {
            _applyingUpdate = false;

            if (enteredApplyPhase)
            {
                _t3Updater.MarkApplyFinished(success, success ? null : message, blockAutoRetryForVersion: blockAutoRetry);
                if (!success)
                {
                    // Avoid repeatedly closing T3 Code if the update cannot be applied right now.
                    _nextAutoApplyAllowedAt = DateTimeOffset.UtcNow.AddMinutes(30);
                }
                _intentionalRestart = false;
                _closeInterceptor.Enabled = _config.CloseToTray;
                _backoff.Reset();

                if (!_cleanedUp && !_intentionalExit)
                {
                    if (!_windowTracker.IsT3Running())
                    {
                        if (wasRunning)
                        {
                            LaunchT3(hideOnStart: wasHidden);
                        }
                        else
                        {
                            RefreshWindowState();
                        }
                    }
                    else
                    {
                        _wasT3Running = true;
                        _runningSince = DateTimeOffset.UtcNow;
                        RefreshWindowState();
                        StartRecoveryIfPending(forced: true);
                    }

                    if (success)
                    {
                        _notifyIcon.ShowBalloonTip(
                            5000,
                            Strings.T("T3 Code をアップデートしました", "T3 Code updated"),
                            Strings.T(
                                $"T3 Code を {ready.Version} に自動アップデートしました",
                                $"Updated T3 Code to {ready.Version}."),
                            ToolTipIcon.Info);
                    }
                    else if (!string.IsNullOrEmpty(message))
                    {
                        _notifyIcon.ShowBalloonTip(
                            5000,
                            Strings.T("T3 Code のアップデートを適用できませんでした", "Could not apply T3 Code update"),
                            message,
                            ToolTipIcon.Warning);
                    }
                }
            }
        }
    }

    private void StartRecoveryIfPending(bool forced)
    {
        if (!_recoveryPending || _recoveryInFlight || !_config.AutoResumeInterruptedAgents || _cleanedUp)
        {
            return;
        }

        _recoveryPending = false;
        _recoveryInFlight = true;
        _logger.Info("Starting interrupted agent recovery.");

        Task.Run(async () =>
        {
            RecoveryResult result;
            try
            {
                result = await _recovery.RecoverAfterRestartAsync(forced, _shutdownCts.Token);
            }
            catch (Exception ex)
            {
                result = new RecoveryResult(0, 0, Array.Empty<string>(), ex.Message);
            }

            _uiContext.Post(_ =>
            {
                _recoveryInFlight = false;
                if (_cleanedUp)
                {
                    return;
                }

                if (result.Resumed > 0)
                {
                    _notifyIcon.ShowBalloonTip(
                        5000,
                        Strings.T("中断したエージェントを再開しました", "Resumed interrupted agents"),
                        Strings.T(
                            $"中断されていた {result.Resumed} 件のスレッドに続きの再開を依頼しました。",
                            $"Sent resume requests to {result.Resumed} interrupted thread(s)."),
                        ToolTipIcon.Info);
                }
            }, null);
        });
    }

    private async void RunAiCliUpdateAsync(bool force)
    {
        if (_aiCliRunning || _cleanedUp)
        {
            return;
        }

        if (force && !CanRunAiCliUpdateNow())
        {
            _notifyIcon.ShowBalloonTip(
                4000,
                Strings.T("AI CLI の更新を延期しました", "AI CLI update deferred"),
                Strings.T(
                    "T3 Code で作業中のスレッドやサブエージェントがあるため、終わってから更新します。",
                    "T3 Code has active threads or subagents. Updates will run once work finishes."),
                ToolTipIcon.Info);
            return;
        }

        _aiCliRunning = true;
        try
        {
            var summary = await Task.Run(() => _aiCliUpdater.RunUpdateCheckAsync(force, _shutdownCts.Token));
            if (_cleanedUp)
            {
                return;
            }

            if (summary.Ran && summary.UpdatedCount > 0)
            {
                var lines = summary.Results.Where(r => r.VersionChanged)
                    .Select(r => $"{r.Target}: {r.VersionBefore} → {r.VersionAfter}");
                _notifyIcon.ShowBalloonTip(
                    5000,
                    Strings.T("AI CLI を更新しました", "AI CLIs updated"),
                    string.Join("\n", lines),
                    ToolTipIcon.Info);
            }
            else if (force && summary.Ran)
            {
                var installed = summary.Results.Where(r => r.Installed).ToList();
                var failed = installed.Where(r => !r.Succeeded).Select(r => r.Target).ToList();
                _notifyIcon.ShowBalloonTip(
                    4000,
                    Strings.T("AI CLI の確認が完了しました", "AI CLI check complete"),
                    failed.Count > 0
                        ? Strings.T(
                            $"最新、または更新に失敗: {string.Join(", ", failed)}（詳細はログ）",
                            $"Up to date, or failed to update: {string.Join(", ", failed)} (see log)")
                        : Strings.T(
                            $"すべて最新です（{string.Join(", ", installed.Select(r => $"{r.Target} {r.VersionAfter}"))}）",
                            $"All up to date ({string.Join(", ", installed.Select(r => $"{r.Target} {r.VersionAfter}"))})"),
                    ToolTipIcon.Info);
            }
            else if (force && !summary.Ran)
            {
                _notifyIcon.ShowBalloonTip(
                    4000,
                    Strings.T("AI CLI の更新を延期しました", "AI CLI update deferred"),
                    Strings.T(
                        "T3 Code が作業中のため、終わってから更新します。",
                        "T3 Code is currently busy. Updates will run once it is idle."),
                    ToolTipIcon.Info);
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
        catch (Exception ex)
        {
            _logger.Error("AI CLI update failed", ex);
        }
        finally
        {
            _aiCliRunning = false;
        }
    }

    private void ToggleWindowsAutostart(bool enable)
    {
        try
        {
            StartupRegistry.SetEnabled(enable);
            _logger.Info($"Windows login autostart set to {enable}.");
        }
        catch (Exception ex)
        {
            _logger.Error("Failed to toggle Windows autostart", ex);
        }
    }

    private void SaveConfigSafe()
    {
        try
        {
            _config.Save();
        }
        catch (Exception ex)
        {
            _logger.Error("Failed to save config", ex);
        }
    }

    private void ExitTrayOnly()
    {
        if (_applyingUpdate)
        {
            _logger.Info("Ignoring ExitTrayOnly while T3 Code update is being applied.");
            return;
        }

        _logger.Info("Exiting tray helper only (restoring hidden T3 Code window if needed).");
        _intentionalExit = true;
        _watchdogTimer.Stop();
        _restartTimer.Stop();
        StopStartupHideSuppression();
        _closeInterceptor.Enabled = false;

        if (_windowTracker.IsT3Running())
        {
            var mainWindows = _windowTracker.FindMainWindows();
            if (!_windowTracker.HasAnyVisibleMainWindow(mainWindows))
            {
                _windowTracker.ShowMainWindows();
            }
        }

        CleanupAndExit();
    }

    private void QuitT3AndTray()
    {
        if (_applyingUpdate)
        {
            _logger.Info("Ignoring QuitT3AndTray while T3 Code update is being applied.");
            return;
        }

        _logger.Info("Full shutdown requested (T3 Code + Tray).");
        _recovery.ClearSnapshot();
        _intentionalExit = true;
        _watchdogTimer.Stop();
        _restartTimer.Stop();
        StopStartupHideSuppression();
        _closeInterceptor.Enabled = false;

        if (_windowTracker.IsT3Running())
        {
            _windowTracker.RequestGracefulClose();
            Task.Run(async () =>
            {
                var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
                while (_windowTracker.IsT3Running() && DateTimeOffset.UtcNow < deadline)
                {
                    await Task.Delay(200);
                }
                _uiContext.Post(_ => CleanupAndExit(), null);
            });
        }
        else
        {
            CleanupAndExit();
        }
    }

    private void CleanupAndExit()
    {
        CleanupResources();
        ExitThread();
    }

    private void CleanupResources()
    {
        if (_cleanedUp)
        {
            return;
        }
        _cleanedUp = true;

        SystemEvents.SessionEnding -= OnSessionEnding;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        _watchdogTimer.Stop();
        _watchdogTimer.Dispose();
        _restartTimer.Stop();
        _restartTimer.Dispose();
        _activityTimer.Stop();
        _activityTimer.Dispose();
        _maintenanceTimer.Stop();
        _maintenanceTimer.Dispose();
        try { _shutdownCts.Cancel(); } catch { /* ignore */ }
        StopStartupHideSuppression();
        _startupHideTimer.Dispose();
        _showSignalRegistration?.Unregister(null);
        _exitSignalRegistration?.Unregister(null);
        _closeInterceptor.Dispose();
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _nativeMenuHost.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            CleanupResources();
        }
        base.Dispose(disposing);
    }

    private static Icon LoadTrayIcon(string? t3ExePath)
    {
        if (!string.IsNullOrWhiteSpace(t3ExePath) && File.Exists(t3ExePath))
        {
            try
            {
                var extracted = Icon.ExtractAssociatedIcon(t3ExePath);
                if (extracted is not null)
                {
                    return extracted;
                }
            }
            catch
            {
                // Fall back to generated icon.
            }
        }

        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var bg = new SolidBrush(Color.FromArgb(24, 24, 28));
            g.FillEllipse(bg, 1, 1, 30, 30);
            using var font = new Font("Segoe UI", 12, FontStyle.Bold, GraphicsUnit.Pixel);
            using var fg = new SolidBrush(Color.White);
            var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString("T3", font, fg, new RectangleF(0, 1, 32, 32), sf);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    private static void OpenPathInShell(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch
        {
            // Ignore shell open failures.
        }
    }
}
