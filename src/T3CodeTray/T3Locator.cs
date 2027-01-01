using System.Diagnostics;
using System.Text.Json;

namespace T3CodeTray;

public static class T3Locator
{
    public static string? FindT3Executable(string? customPath = null, IEnumerable<string>? additionalSearchDirs = null)
    {
        if (!string.IsNullOrWhiteSpace(customPath) && File.Exists(customPath))
        {
            return customPath;
        }

        // 1. Check already-running T3 Code processes first so Nightly vs Stable is matched automatically.
        var runningPath = TryGetRunningT3ExecutablePath();
        if (runningPath is not null)
        {
            return runningPath;
        }

        // 2. Probe standard installation directories.
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

        var candidateDirs = new List<string>();
        if (additionalSearchDirs is not null)
        {
            candidateDirs.AddRange(additionalSearchDirs);
        }
        if (!string.IsNullOrEmpty(localAppData))
        {
            candidateDirs.Add(Path.Combine(localAppData, "Programs", "t3code"));
            candidateDirs.Add(Path.Combine(localAppData, "Programs", "T3 Code"));
        }
        if (!string.IsNullOrEmpty(programFiles))
        {
            candidateDirs.Add(Path.Combine(programFiles, "t3code"));
            candidateDirs.Add(Path.Combine(programFiles, "T3 Code"));
        }

        return FindT3ExecutableInDirectories(candidateDirs);
    }

    public static string? FindT3ExecutableInDirectories(IEnumerable<string> directories)
    {
        string[] preferredNames = ["T3 Code (Nightly).exe", "T3 Code.exe"];

        foreach (var dir in directories.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            {
                continue;
            }

            foreach (var name in preferredNames)
            {
                var full = Path.Combine(dir, name);
                if (File.Exists(full))
                {
                    return full;
                }
            }

            try
            {
                var fallback = Directory.EnumerateFiles(dir, "T3 Code*.exe", SearchOption.TopDirectoryOnly)
                    .FirstOrDefault(IsT3MainExecutablePath);
                if (fallback is not null)
                {
                    return fallback;
                }
            }
            catch
            {
                // Ignore inaccessible directories.
            }
        }

        return null;
    }

    public static bool IsT3MainExecutablePath(string? fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return false;
        }

        var fileName = Path.GetFileName(fullPath);
        if (string.IsNullOrEmpty(fileName) || !fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (fileName.StartsWith("Uninstall", StringComparison.OrdinalIgnoreCase) ||
            fileName.Contains("Setup", StringComparison.OrdinalIgnoreCase) ||
            fileName.Contains("Updater", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return fileName.StartsWith("T3 Code", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsT3ProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return false;
        }

        if (processName.StartsWith("Uninstall", StringComparison.OrdinalIgnoreCase) ||
            processName.Contains("Setup", StringComparison.OrdinalIgnoreCase) ||
            processName.Contains("Updater", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return processName.StartsWith("T3 Code", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsUpdaterProcessInfo(string? processName, string? exePath)
    {
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            var normalized = exePath.Replace('/', '\\');
            if (normalized.Contains("\\t3code-updater\\", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (normalized.Contains("\\t3code\\resources\\elevate.exe", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var fileName = Path.GetFileName(normalized);
            if ((fileName.Contains("T3 Code", StringComparison.OrdinalIgnoreCase) ||
                 fileName.Contains("t3code", StringComparison.OrdinalIgnoreCase)) &&
                (fileName.Contains("Setup", StringComparison.OrdinalIgnoreCase) ||
                 fileName.StartsWith("Uninstall", StringComparison.OrdinalIgnoreCase) ||
                 fileName.Contains("Updater", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(processName))
        {
            if ((processName.Contains("T3 Code", StringComparison.OrdinalIgnoreCase) ||
                 processName.Contains("t3code", StringComparison.OrdinalIgnoreCase)) &&
                (processName.Contains("Setup", StringComparison.OrdinalIgnoreCase) ||
                 processName.StartsWith("Uninstall", StringComparison.OrdinalIgnoreCase) ||
                 processName.Contains("Updater", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsUpdaterRunning(string? updaterCacheDir = null)
    {
        try
        {
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    string? path = null;
                    try
                    {
                        path = proc.MainModule?.FileName;
                    }
                    catch
                    {
                        // Access denied for elevated/system processes; still inspect process name.
                    }

                    if (IsUpdaterProcessInfo(proc.ProcessName, path))
                    {
                        return true;
                    }
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch
        {
            // Ignore transient enumeration errors.
        }

        // Also check if a pending NSIS installer file in %LOCALAPPDATA%\t3code-updater\pending is currently locked (running).
        var pendingDir = updaterCacheDir ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "t3code-updater", "pending");

        if (Directory.Exists(pendingDir))
        {
            try
            {
                foreach (var exe in Directory.EnumerateFiles(pendingDir, "*.exe", SearchOption.TopDirectoryOnly))
                {
                    if (IsFileLockedForExclusiveAccess(exe))
                    {
                        return true;
                    }
                }
            }
            catch
            {
                // Ignore transient I/O errors during update.
            }
        }

        return false;
    }

    private static bool IsFileLockedForExclusiveAccess(string filePath)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Reads T3 Code's client-settings.json to check whether official native "Keep running in tray" is enabled.
    /// </summary>
    public static bool IsNativeKeepRunningInTrayEnabled(string t3HomeDir)
    {
        try
        {
            var path = Path.Combine(t3HomeDir, "userdata", "client-settings.json");
            if (!File.Exists(path))
            {
                return false;
            }

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(fs);
            return doc.RootElement.TryGetProperty("keepRunningInTray", out var prop) &&
                   prop.ValueKind == JsonValueKind.True;
        }
        catch
        {
            return false;
        }
    }

    private static string? TryGetRunningT3ExecutablePath()
    {
        try
        {
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    if (!IsT3ProcessName(proc.ProcessName))
                    {
                        continue;
                    }

                    var path = proc.MainModule?.FileName;
                    if (IsT3MainExecutablePath(path) && File.Exists(path))
                    {
                        return path;
                    }
                }
                catch
                {
                    // Ignore inaccessible processes.
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch
        {
            // Ignore enumeration failures.
        }

        return null;
    }
}
