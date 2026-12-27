using System.Runtime.InteropServices;

namespace T3CodeTray;

public sealed class CloseInterceptor : IDisposable
{
    private readonly SynchronizationContext _uiContext;
    private readonly Action<IntPtr> _onCloseIntercepted;
    private readonly AppLogger _logger;

    private readonly NativeMethods.LowLevelHookProc _mouseProc;
    private readonly NativeMethods.LowLevelHookProc _keyboardProc;

    private IntPtr _mouseHook = IntPtr.Zero;
    private IntPtr _keyboardHook = IntPtr.Zero;
    private volatile HashSet<IntPtr> _trackedMainWindows = new();
    private long _swallowLButtonUpUntilTick;
    private bool _disposed;

    public volatile bool Enabled;

    public CloseInterceptor(
        SynchronizationContext uiContext,
        Action<IntPtr> onCloseIntercepted,
        AppLogger logger)
    {
        _uiContext = uiContext;
        _onCloseIntercepted = onCloseIntercepted;
        _logger = logger;
        _mouseProc = MouseHookCallback;
        _keyboardProc = KeyboardHookCallback;
    }

    public void Start()
    {
        if (_mouseHook != IntPtr.Zero || _keyboardHook != IntPtr.Zero)
        {
            return;
        }

        var moduleHandle = NativeMethods.GetModuleHandle(null);
        _mouseHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, _mouseProc, moduleHandle, 0);
        _keyboardHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _keyboardProc, moduleHandle, 0);

        if (_mouseHook == IntPtr.Zero)
        {
            _logger.Warn($"Failed to install WH_MOUSE_LL hook (err={Marshal.GetLastWin32Error()}).");
        }
        if (_keyboardHook == IntPtr.Zero)
        {
            _logger.Warn($"Failed to install WH_KEYBOARD_LL hook (err={Marshal.GetLastWin32Error()}).");
        }
    }

    public void ReinstallHooks()
    {
        if (_disposed)
        {
            return;
        }

        if (_mouseHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }
        if (_keyboardHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }

        Start();
    }

    public void UpdateTrackedMainWindows(IEnumerable<IntPtr> windows)
    {
        _trackedMainWindows = new HashSet<IntPtr>(windows);
    }

    internal static bool IsInTopRightCloseCandidateZone(
        int pointX,
        int pointY,
        int rectLeft,
        int rectTop,
        int rectRight,
        int rectBottom,
        uint dpi)
    {
        double scale = dpi == 0 ? 1.0 : dpi / 96.0;
        int candidateWidth = (int)Math.Ceiling(140 * scale);
        int candidateHeight = (int)Math.Ceiling(80 * scale);
        int topTolerance = (int)Math.Ceiling(16 * scale);

        if (pointX < rectLeft || pointX > rectRight + topTolerance)
        {
            return false;
        }

        if (pointY < rectTop - topTolerance || pointY > rectBottom)
        {
            return false;
        }

        return pointX >= rectRight - candidateWidth && pointY <= rectTop + candidateHeight;
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && Enabled)
        {
            int msg = wParam.ToInt32();

            if (msg == NativeMethods.WM_LBUTTONUP)
            {
                if (_swallowLButtonUpUntilTick > 0)
                {
                    long now = Environment.TickCount64;
                    bool shouldSwallow = now <= _swallowLButtonUpUntilTick;
                    _swallowLButtonUpUntilTick = 0;
                    if (shouldSwallow)
                    {
                        return new IntPtr(1);
                    }
                }
            }
            else if (msg == NativeMethods.WM_LBUTTONDOWN)
            {
                var tracked = _trackedMainWindows;
                if (tracked.Count > 0)
                {
                    var info = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                    var hitWnd = NativeMethods.WindowFromPoint(info.pt);
                    var root = hitWnd != IntPtr.Zero
                        ? NativeMethods.GetAncestor(hitWnd, NativeMethods.GA_ROOT)
                        : IntPtr.Zero;

                    if (root != IntPtr.Zero && tracked.Contains(root) &&
                        NativeMethods.GetWindowRect(root, out var rect))
                    {
                        uint dpi = NativeMethods.GetDpiForWindow(root);
                        if (IsInTopRightCloseCandidateZone(
                                info.pt.X, info.pt.Y,
                                rect.Left, rect.Top, rect.Right, rect.Bottom,
                                dpi))
                        {
                            var coordLParam = NativeMethods.MakeScreenPointLParam(info.pt.X, info.pt.Y);
                            var sendOk = NativeMethods.SendMessageTimeout(
                                root,
                                NativeMethods.WM_NCHITTEST,
                                IntPtr.Zero,
                                coordLParam,
                                NativeMethods.SMTO_ABORTIFHUNG,
                                30,
                                out var hitResult);

                            if (sendOk != IntPtr.Zero && hitResult.ToInt64() == NativeMethods.HTCLOSE)
                            {
                                _swallowLButtonUpUntilTick = Environment.TickCount64 + 2000;
                                _uiContext.Post(_ => _onCloseIntercepted(root), null);
                                return new IntPtr(1);
                            }
                        }
                    }
                }
            }
        }

        return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && Enabled)
        {
            int msg = wParam.ToInt32();
            if (msg == NativeMethods.WM_SYSKEYDOWN || msg == NativeMethods.WM_KEYDOWN)
            {
                var info = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
                if (info.vkCode == NativeMethods.VK_F4 && (info.flags & NativeMethods.LLKHF_ALTDOWN) != 0)
                {
                    var fg = NativeMethods.GetForegroundWindow();
                    if (fg != IntPtr.Zero && _trackedMainWindows.Contains(fg))
                    {
                        _uiContext.Post(_ => _onCloseIntercepted(fg), null);
                        return new IntPtr(1);
                    }
                }
            }
        }

        return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        Enabled = false;

        if (_mouseHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }

        if (_keyboardHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }
    }
}
