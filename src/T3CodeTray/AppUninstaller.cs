using System.Diagnostics;
using Microsoft.Win32;

namespace T3CodeTray;

public static class AppUninstaller
{
    public const string UninstallRegistrySubKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\T3CodeTray";

    public static string StartMenuProgramsDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft", "Windows", "Start Menu", "Programs");

    public static string StartMenuFolder =>
        Path.Combine(StartMenuProgramsDir, "T3 Code Tray");

    public static string LegacyStartMenuShortcut =>
        Path.Combine(StartMenuProgramsDir, "T3 Code Tray.lnk");

    public static bool RunInteractiveUninstall(bool silent, EventWaitHandle? exitSignal = null)
    {
        if (!silent)
        {
            var result = MessageBox.Show(
                "T3 Code Tray をアンインストールしますか？\n\n" +
                "・自動起動登録、スタートメニュー、T3CodeTray の設定ファイルとログを削除します。\n" +
                "・T3 Code 本体および T3 Code の設定データには一切影響しません。",
                "T3 Code Tray のアンインストール",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2);

            if (result != DialogResult.Yes)
            {
                return false;
            }
        }

        // 1. Ask any running tray helper to restore hidden T3 Code windows and exit cleanly.
        try
        {
            exitSignal?.Set();
        }
        catch
        {
            // Ignore signaling errors.
        }

        WaitAndStopOtherTrayInstances();

        // 2. Remove registry entries (Run + Installed Apps / Uninstall).
        try
        {
            StartupRegistry.SetEnabled(false);
        }
        catch
        {
            // Ignore registry cleanup errors.
        }

        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(UninstallRegistrySubKey, throwOnMissingSubKey: false);
        }
        catch
        {
            // Ignore registry cleanup errors.
        }

        // 3. Remove Start Menu folder and legacy shortcut.
        TryDeleteDirectory(StartMenuFolder);
        TryDeleteFile(LegacyStartMenuShortcut);

        // 4. Inform user BEFORE scheduling delayed self-delete so the process exits right after OK.
        if (!silent)
        {
            MessageBox.Show(
                "T3 Code Tray をアンインストールしました。\nT3 Code 本体はそのままご利用いただけます。",
                "T3 Code Tray のアンインストール",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }

        // 5. Schedule deletion of %LOCALAPPDATA%\T3CodeTray after this process exits.
        var installDir = AppConfig.DefaultDataDirectory;
        ScheduleDirectoryCleanupAfterExit(installDir);

        return true;
    }

    private static void WaitAndStopOtherTrayInstances()
    {
        var currentPid = Environment.ProcessId;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(3);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var others = Process.GetProcessesByName("T3CodeTray")
                .Where(p => p.Id != currentPid)
                .ToList();

            foreach (var p in others)
            {
                p.Dispose();
            }

            if (others.Count == 0)
            {
                return;
            }

            Thread.Sleep(200);
        }

        foreach (var proc in Process.GetProcessesByName("T3CodeTray"))
        {
            try
            {
                if (proc.Id != currentPid)
                {
                    proc.Kill(entireProcessTree: false);
                }
            }
            catch
            {
                // Ignore if already exited.
            }
            finally
            {
                proc.Dispose();
            }
        }
    }

    internal static string BuildSelfCleanupCmdArguments(string installDir)
    {
        var escaped = installDir.Replace("\"", "\"\"");
        return $"/c ping 127.0.0.1 -n 3 > nul & rmdir /s /q \"{escaped}\"";
    }

    private static void ScheduleDirectoryCleanupAfterExit(string installDir)
    {
        if (!Directory.Exists(installDir))
        {
            return;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = BuildSelfCleanupCmdArguments(installDir),
                WorkingDirectory = Path.GetTempPath(),
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            Process.Start(psi);
        }
        catch
        {
            // Fallback: best-effort immediate cleanup of non-locked files.
            TryDeleteDirectory(installDir);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Ignore.
        }
    }
}
