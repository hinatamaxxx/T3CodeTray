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
}
