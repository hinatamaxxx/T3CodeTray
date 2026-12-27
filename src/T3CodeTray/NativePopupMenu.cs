namespace T3CodeTray;

internal sealed record NativeMenuItemSpec(
    uint Id,
    string Text,
    bool Enabled = true,
    bool Checked = false,
    bool IsDefault = false,
    bool IsSeparator = false)
{
    public static NativeMenuItemSpec Separator { get; } = new(0, string.Empty, IsSeparator: true);
}

internal sealed class NativePopupMenuHost : NativeWindow, IDisposable
{
    private readonly uint _taskbarCreatedMessage;
    private readonly Action? _onTaskbarCreated;
    private bool _disposed;

    public NativePopupMenuHost(Action? onTaskbarCreated = null)
    {
        _onTaskbarCreated = onTaskbarCreated;
        _taskbarCreatedMessage = NativeMethods.RegisterWindowMessage("TaskbarCreated");

        CreateHandle(new CreateParams
        {
            Caption = "T3CodeTrayMenuHost",
            Style = 0,
            ExStyle = 0
        });
    }

    protected override void WndProc(ref Message m)
    {
        if (_taskbarCreatedMessage != 0 && (uint)m.Msg == _taskbarCreatedMessage)
        {
            _onTaskbarCreated?.Invoke();
        }
        base.WndProc(ref m);
    }

    public uint ShowAtCursor(IReadOnlyList<NativeMenuItemSpec> items)
    {
        if (Handle == IntPtr.Zero)
        {
            return 0;
        }

        var hMenu = NativeMethods.CreatePopupMenu();
        if (hMenu == IntPtr.Zero)
        {
            return 0;
        }

        try
        {
            foreach (var item in items)
            {
                if (item.IsSeparator)
                {
                    NativeMethods.AppendMenu(hMenu, NativeMethods.MF_SEPARATOR, UIntPtr.Zero, null);
                    continue;
                }

                uint flags = NativeMethods.MF_STRING;
                if (!item.Enabled)
                {
                    flags |= NativeMethods.MF_GRAYED;
                }
                if (item.Checked)
                {
                    flags |= NativeMethods.MF_CHECKED;
                }

                NativeMethods.AppendMenu(hMenu, flags, new UIntPtr(item.Id), item.Text);
                if (item.IsDefault)
                {
                    NativeMethods.SetMenuDefaultItem(hMenu, item.Id, 0);
                }
            }

            NativeMethods.GetCursorPos(out var pt);
            NativeMethods.SetForegroundWindow(Handle);

            uint selected = NativeMethods.TrackPopupMenuEx(
                hMenu,
                NativeMethods.TPM_RETURNCMD | NativeMethods.TPM_RIGHTBUTTON | NativeMethods.TPM_NONOTIFY,
                pt.X,
                pt.Y,
                Handle,
                IntPtr.Zero);

            NativeMethods.PostMessage(Handle, NativeMethods.WM_NULL, IntPtr.Zero, IntPtr.Zero);
            return selected;
        }
        finally
        {
            NativeMethods.DestroyMenu(hMenu);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        if (Handle != IntPtr.Zero)
        {
            DestroyHandle();
        }
    }
}
