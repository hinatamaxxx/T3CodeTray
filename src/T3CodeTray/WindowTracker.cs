using System.Diagnostics;

namespace T3CodeTray;

public sealed class WindowTracker
{
    public HashSet<uint> GetT3ProcessIds()
    {
        var pids = new HashSet<uint>();
        try
        {
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    if (!T3Locator.IsT3ProcessName(proc.ProcessName))
                    {
                        continue;
                    }

                    string? path = null;
                    try
                    {
                        path = proc.MainModule?.FileName;
                    }
                    catch
                    {
                        // Process name already matched T3 Code*.
                    }

                    if (path is null || T3Locator.IsT3MainExecutablePath(path))
                    {
                        pids.Add((uint)proc.Id);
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
            // Ignore transient process enumeration failures.
        }

        return pids;
    }

    public bool IsT3Running() => GetT3ProcessIds().Count > 0;

    public List<IntPtr> FindMainWindows(HashSet<uint>? pids = null)
    {
        pids ??= GetT3ProcessIds();
        var result = new List<IntPtr>();
        if (pids.Count == 0)
        {
            return result;
        }

        NativeMethods.EnumWindows((hwnd, _) =>
        {
            NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
            if (!pids.Contains(pid))
            {
                return true;
            }

            if (IsT3MainWindow(hwnd))
            {
                result.Add(hwnd);
            }

            return true;
        }, IntPtr.Zero);

        return result;
    }

    public List<IntPtr> FindAllVisibleTopLevelWindows(HashSet<uint>? pids = null)
    {
        pids ??= GetT3ProcessIds();
        var result = new List<IntPtr>();
        if (pids.Count == 0)
        {
            return result;
        }

        NativeMethods.EnumWindows((hwnd, _) =>
        {
            NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
            if (!pids.Contains(pid) || !NativeMethods.IsWindowVisible(hwnd))
            {
                return true;
            }

            var className = NativeMethods.GetWindowClassName(hwnd);
            if (string.Equals(className, "Chrome_WidgetWin_1", StringComparison.Ordinal))
            {
                result.Add(hwnd);
            }

            return true;
        }, IntPtr.Zero);

        return result;
    }

    public bool IsT3MainWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
        {
            return false;
        }

        var className = NativeMethods.GetWindowClassName(hwnd);
        if (!string.Equals(className, "Chrome_WidgetWin_1", StringComparison.Ordinal))
        {
            return false;
        }

        if (NativeMethods.GetWindow(hwnd, NativeMethods.GW_OWNER) != IntPtr.Zero)
        {
            return false;
        }

        int exStyle = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
        if ((exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0)
        {
            return false;
        }

        int style = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_STYLE);
        if ((style & NativeMethods.WS_MINIMIZEBOX) == 0)
        {
            return false;
        }

        var title = NativeMethods.GetWindowTitle(hwnd);
        if (title.StartsWith("DevTools", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!NativeMethods.IsIconic(hwnd) && NativeMethods.GetWindowRect(hwnd, out var rect))
        {
            if (rect.Width < 300 || rect.Height < 200)
            {
                return false;
            }
        }

        return true;
    }

    public bool HasAnyVisibleMainWindow(List<IntPtr> mainWindows) =>
        mainWindows.Any(h => NativeMethods.IsWindow(h) && NativeMethods.IsWindowVisible(h));

    public void HideWindow(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero && NativeMethods.IsWindow(hwnd))
        {
            NativeMethods.ShowWindow(hwnd, NativeMethods.SW_HIDE);
        }
    }

    public int HideAllMainWindows()
    {
        int count = 0;
        foreach (var hwnd in FindMainWindows())
        {
            if (NativeMethods.IsWindowVisible(hwnd))
            {
                NativeMethods.ShowWindow(hwnd, NativeMethods.SW_HIDE);
                count++;
            }
        }
        return count;
    }

    public int HideAllVisibleT3Windows()
    {
        int count = 0;
        foreach (var hwnd in FindAllVisibleTopLevelWindows())
        {
            NativeMethods.ShowWindow(hwnd, NativeMethods.SW_HIDE);
            count++;
        }
        return count;
    }

    public bool ShowMainWindows()
    {
        var windows = FindMainWindows();
        if (windows.Count == 0)
        {
            return false;
        }

        foreach (var hwnd in windows)
        {
            if (!NativeMethods.IsWindow(hwnd))
            {
                continue;
            }

            if (NativeMethods.IsIconic(hwnd))
            {
                NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE);
            }
            else
            {
                NativeMethods.ShowWindow(hwnd, NativeMethods.SW_SHOW);
            }

            NativeMethods.BringWindowToTop(hwnd);
            NativeMethods.SetForegroundWindow(hwnd);
        }

        return true;
    }

    public void RequestGracefulClose()
    {
        foreach (var hwnd in FindMainWindows())
        {
            if (NativeMethods.IsWindow(hwnd))
            {
                NativeMethods.PostMessage(hwnd, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            }
        }
    }

    /// <summary>
    /// Returns the Electron main browser process PID (the process owning a main T3 Code window), if found.
    /// </summary>
    public uint? FindMainBrowserProcessId(HashSet<uint>? pids = null)
    {
        var mainWindows = FindMainWindows(pids);
        foreach (var hwnd in mainWindows)
        {
            if (NativeMethods.IsWindow(hwnd))
            {
                _ = NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
                if (pid != 0)
                {
                    return pid;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Opens a live OS handle to <paramref name="pid"/> immediately so its ExitCode remains readable
    /// even after the process exits (Process.GetProcessById alone opens the handle lazily).
    /// </summary>
    internal static Process? OpenTrackedProcess(uint pid)
    {
        Process? proc = null;
        try
        {
            proc = Process.GetProcessById((int)pid);
            // Force eager Win32 handle acquisition while the process is alive; also prevents PID reuse confusion.
            _ = proc.SafeHandle;
            return proc;
        }
        catch
        {
            try { proc?.Dispose(); } catch { /* ignore */ }
            return null;
        }
    }

    internal static int? TryReadExitedProcessCode(Process? proc, int waitMs = 200)
    {
        if (proc is null)
        {
            return null;
        }

        try
        {
            if (!proc.HasExited && waitMs > 0)
            {
                proc.WaitForExit(waitMs);
            }
            return proc.HasExited ? proc.ExitCode : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Terminates running T3 Code processes individually when official native "Keep running in tray"
    /// intercepts WM_CLOSE. Never uses entireProcessTree so detached external apps (editors, terminals)
    /// launched from T3 Code are untouched, and re-verifies process name right before Kill to guard PID reuse.
    /// </summary>
    public int StopT3Processes()
    {
        var pids = GetT3ProcessIds();
        if (pids.Count == 0)
        {
            return 0;
        }

        int stopped = 0;
        var mainPid = FindMainBrowserProcessId(pids);
        var ordered = mainPid.HasValue
            ? new[] { mainPid.Value }.Concat(pids.Where(p => p != mainPid.Value))
            : pids;

        foreach (var pid in ordered)
        {
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                if (!proc.HasExited && T3Locator.IsT3ProcessName(proc.ProcessName))
                {
                    proc.Kill();
                    stopped++;
                }
            }
            catch
            {
                // Already exited or inaccessible.
            }
        }

        return stopped;
    }
}
