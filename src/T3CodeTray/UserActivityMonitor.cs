using System.Runtime.InteropServices;

namespace T3CodeTray;

public enum AutoUpdateBlockReason
{
    None,
    VoiceRecording,
    T3ForegroundActive,
    T3RecentlyFocused,
    AudioQueryFailed
}

public sealed record UserActivitySnapshot(
    bool IsT3CapturingAudio,
    bool IsT3Foreground,
    bool HasVisibleT3Window,
    TimeSpan SystemIdleDuration,
    DateTimeOffset LastT3ForegroundAt,
    DateTimeOffset ObservedAt,
    bool AudioQuerySucceeded = true,
    string? AudioQueryError = null,
    bool IsAnyAppCapturingAudio = false,
    DateTimeOffset LastAudioCaptureAt = default)
{
    public AutoUpdateBlockReason GetAutoUpdateBlockReason(TimeSpan foregroundIdleGrace, TimeSpan recentFocusGrace)
    {
        if (IsT3CapturingAudio)
        {
            return AutoUpdateBlockReason.VoiceRecording;
        }

        // Protects external voice dictation tools (e.g. Win+H / dictation apps) while T3 Code is focused,
        // even if the user speaks longer than foregroundIdleGrace without pressing keys.
        if (IsT3Foreground && IsAnyAppCapturingAudio)
        {
            return AutoUpdateBlockReason.VoiceRecording;
        }

        // Post-recording cooldown protects transcription/upload right after the mic stops.
        if (LastAudioCaptureAt != DateTimeOffset.MinValue)
        {
            var sinceAudio = ObservedAt - LastAudioCaptureAt;
            if (sinceAudio >= TimeSpan.Zero && sinceAudio < recentFocusGrace)
            {
                return AutoUpdateBlockReason.VoiceRecording;
            }
        }

        if (!AudioQuerySucceeded)
        {
            return AutoUpdateBlockReason.AudioQueryFailed;
        }

        if (IsT3Foreground)
        {
            if (SystemIdleDuration < foregroundIdleGrace)
            {
                return AutoUpdateBlockReason.T3ForegroundActive;
            }

            return AutoUpdateBlockReason.None;
        }

        if (HasVisibleT3Window && LastT3ForegroundAt != DateTimeOffset.MinValue)
        {
            var sinceFocus = ObservedAt - LastT3ForegroundAt;
            if (sinceFocus >= TimeSpan.Zero && sinceFocus < recentFocusGrace && SystemIdleDuration < recentFocusGrace)
            {
                return AutoUpdateBlockReason.T3RecentlyFocused;
            }
        }

        return AutoUpdateBlockReason.None;
    }

    public bool IsSafeToAutoUpdate(TimeSpan foregroundIdleGrace, TimeSpan recentFocusGrace) =>
        GetAutoUpdateBlockReason(foregroundIdleGrace, recentFocusGrace) == AutoUpdateBlockReason.None;
}

/// <summary>
/// Detects live user interaction with T3 Code (foreground focus, recent typing/pointer input via GetLastInputInfo,
/// and active WASAPI microphone capture sessions) so auto-updates never interrupt text composition or voice recording.
/// </summary>
public sealed class UserActivityMonitor
{
    private const int ECapture = 1;
    private const int DeviceStateActive = 0x00000001;
    private const int ClsCtxAll = 23;
    private const int AudioSessionStateActive = 1;
    internal const int HResultNotFound = unchecked((int)0x80070490);
    internal const int HResultAudioServiceNotRunning = unchecked((int)0x88890010);
    internal const int HResultDeviceInvalidated = unchecked((int)0x88890004);

    private long _lastT3ForegroundAtTicks; // UTC ticks, Volatile
    private long _lastAudioCaptureAtTicks; // UTC ticks, Volatile

    public bool RecordForegroundObservation(IReadOnlySet<uint> t3Pids, DateTimeOffset now)
    {
        bool isForeground = IsForegroundWindowOwnedBy(t3Pids);
        if (isForeground)
        {
            Volatile.Write(ref _lastT3ForegroundAtTicks, now.UtcTicks);
        }
        return isForeground;
    }

    public UserActivitySnapshot GetSnapshot(WindowTracker windowTracker, DateTimeOffset now)
    {
        var pids = windowTracker.GetT3ProcessIds();
        bool isForeground = RecordForegroundObservation(pids, now);
        bool hasVisibleWindow = pids.Count > 0 && windowTracker.FindAllVisibleTopLevelWindows(pids).Count > 0;
        var systemIdle = GetSystemIdleDuration();
        var (t3Capturing, anyCapturing, audioOk, audioError) = ProbeAudioCapture(pids);

        if (t3Capturing || (isForeground && anyCapturing))
        {
            Volatile.Write(ref _lastAudioCaptureAtTicks, now.UtcTicks);
        }

        var lastForegroundAt = ReadClampedTimestamp(ref _lastT3ForegroundAtTicks, now);
        var lastAudioCaptureAt = ReadClampedTimestamp(ref _lastAudioCaptureAtTicks, now);

        return new UserActivitySnapshot(
            IsT3CapturingAudio: t3Capturing,
            IsT3Foreground: isForeground,
            HasVisibleT3Window: hasVisibleWindow,
            SystemIdleDuration: systemIdle,
            LastT3ForegroundAt: lastForegroundAt,
            ObservedAt: now,
            AudioQuerySucceeded: audioOk,
            AudioQueryError: audioError,
            IsAnyAppCapturingAudio: anyCapturing,
            LastAudioCaptureAt: lastAudioCaptureAt);
    }

    private static DateTimeOffset ReadClampedTimestamp(ref long ticksField, DateTimeOffset now)
    {
        long ticks = Volatile.Read(ref ticksField);
        if (ticks <= 0)
        {
            return DateTimeOffset.MinValue;
        }

        var ts = new DateTimeOffset(ticks, TimeSpan.Zero);
        if (ts > now)
        {
            ts = now;
            Volatile.Write(ref ticksField, now.UtcTicks);
        }
        return ts;
    }

    internal static bool IsForegroundWindowOwnedBy(IReadOnlySet<uint> pids)
    {
        if (pids.Count == 0)
        {
            return false;
        }

        var fg = NativeMethods.GetForegroundWindow();
        if (fg == IntPtr.Zero)
        {
            return false;
        }

        _ = NativeMethods.GetWindowThreadProcessId(fg, out var pid);
        return pid != 0 && pids.Contains(pid);
    }

    internal static TimeSpan GetSystemIdleDuration()
    {
        var info = new NativeMethods.LASTINPUTINFO
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.LASTINPUTINFO>()
        };
        if (!NativeMethods.GetLastInputInfo(ref info))
        {
            // Fail-safe: assume user is currently active if Win32 query fails.
            return TimeSpan.Zero;
        }

        return ComputeIdleDuration(NativeMethods.GetTickCount(), info.dwTime);
    }

    internal static TimeSpan ComputeIdleDuration(uint currentTickCount, uint lastInputTickCount)
    {
        uint elapsedMs = unchecked(currentTickCount - lastInputTickCount);
        return TimeSpan.FromMilliseconds(elapsedMs);
    }

    private static bool IsBenignAudioHResult(int hr) =>
        hr == HResultNotFound || hr == HResultAudioServiceNotRunning || hr == HResultDeviceInvalidated;

    internal static (bool IsT3Capturing, bool IsAnyAppCapturing, bool Succeeded, string? Error) ProbeAudioCapture(IReadOnlySet<uint> t3Pids)
    {
        if (t3Pids.Count == 0)
        {
            return (false, false, true, null);
        }

        IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            int hr = enumerator.EnumAudioEndpoints(ECapture, DeviceStateActive, out var collection);
            if (hr == HResultNotFound || hr == HResultAudioServiceNotRunning)
            {
                return (false, false, true, null);
            }

            if (hr < 0 || collection is null)
            {
                return (false, false, false, $"EnumAudioEndpoints failed (0x{hr:X8})");
            }

            try
            {
                int countHr = collection.GetCount(out uint deviceCount);
                if (countHr < 0)
                {
                    return (false, false, false, $"IMMDeviceCollection.GetCount failed (0x{countHr:X8})");
                }

                bool anyCapturing = false;
                string? firstError = null;
                void RecordError(string op, int errHr)
                {
                    if (firstError is null && !IsBenignAudioHResult(errHr))
                    {
                        firstError = $"{op} failed (0x{errHr:X8})";
                    }
                }

                Guid iidMgr2 = typeof(IAudioSessionManager2).GUID;
                for (uint i = 0; i < deviceCount; i++)
                {
                    int itemHr = collection.Item(i, out var device);
                    if (itemHr < 0 || device is null)
                    {
                        RecordError("IMMDeviceCollection.Item", itemHr);
                        continue;
                    }

                    try
                    {
                        int actHr = device.Activate(ref iidMgr2, ClsCtxAll, IntPtr.Zero, out var mgrObj);
                        if (actHr < 0 || mgrObj is null)
                        {
                            RecordError("IMMDevice.Activate", actHr);
                            continue;
                        }

                        try
                        {
                            var mgr = (IAudioSessionManager2)mgrObj;
                            int enumHr = mgr.GetSessionEnumerator(out var sessionEnum);
                            if (enumHr < 0 || sessionEnum is null)
                            {
                                RecordError("IAudioSessionManager2.GetSessionEnumerator", enumHr);
                                continue;
                            }

                            try
                            {
                                int scHr = sessionEnum.GetCount(out int sessionCount);
                                if (scHr < 0)
                                {
                                    RecordError("IAudioSessionEnumerator.GetCount", scHr);
                                    continue;
                                }

                                for (int s = 0; s < sessionCount; s++)
                                {
                                    int sessHr = sessionEnum.GetSession(s, out var ctrl);
                                    if (sessHr < 0 || ctrl is null)
                                    {
                                        RecordError("IAudioSessionEnumerator.GetSession", sessHr);
                                        continue;
                                    }

                                    try
                                    {
                                        if (ctrl is IAudioSessionControl2 ctrl2)
                                        {
                                            int stateHr = ctrl2.GetState(out int state);
                                            if (stateHr < 0)
                                            {
                                                RecordError("IAudioSessionControl2.GetState", stateHr);
                                                continue;
                                            }

                                            if (state == AudioSessionStateActive)
                                            {
                                                int pidHr = ctrl2.GetProcessId(out uint pid);
                                                if (pidHr < 0)
                                                {
                                                    RecordError("IAudioSessionControl2.GetProcessId", pidHr);
                                                    continue;
                                                }

                                                if (pid != 0)
                                                {
                                                    anyCapturing = true;
                                                    if (t3Pids.Contains(pid))
                                                    {
                                                        return (true, true, true, null);
                                                    }
                                                }
                                            }
                                        }
                                    }
                                    finally
                                    {
                                        Marshal.ReleaseComObject(ctrl);
                                    }
                                }
                            }
                            finally
                            {
                                Marshal.ReleaseComObject(sessionEnum);
                            }
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(mgrObj);
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(device);
                    }
                }

                if (firstError is not null)
                {
                    return (false, anyCapturing, false, firstError);
                }

                return (false, anyCapturing, true, null);
            }
            finally
            {
                Marshal.ReleaseComObject(collection);
            }
        }
        catch (COMException ex) when (ex.HResult == HResultNotFound || ex.HResult == HResultAudioServiceNotRunning)
        {
            return (false, false, true, null);
        }
        catch (Exception ex)
        {
            return (false, false, false, $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (enumerator is not null)
            {
                Marshal.ReleaseComObject(enumerator);
            }
        }
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject { }

    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IMMDeviceCollection? ppDevices);
    }

    [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig]
        int GetCount(out uint pcDevices);

        [PreserveSig]
        int Item(uint nDevice, out IMMDevice? ppDevice);
    }

    [Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(
            ref Guid iid,
            int dwClsCtx,
            IntPtr pActivationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object? ppInterface);
    }

    [Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig]
        int GetAudioSessionControl(IntPtr audioSessionGuid, uint streamFlags, out IntPtr sessionControl);

        [PreserveSig]
        int GetSimpleAudioVolume(IntPtr audioSessionGuid, uint streamFlags, out IntPtr audioVolume);

        [PreserveSig]
        int GetSessionEnumerator(out IAudioSessionEnumerator? sessionEnum);
    }

    [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig]
        int GetCount(out int sessionCount);

        [PreserveSig]
        int GetSession(int sessionCount, out IAudioSessionControl? session);
    }

    [Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl
    {
        [PreserveSig]
        int GetState(out int pRetVal);
    }

    [Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        [PreserveSig] int GetState(out int pRetVal);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string? pRetVal);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string? pRetVal);
        [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetGroupingParam(out Guid pRetVal);
        [PreserveSig] int SetGroupingParam(ref Guid @override, ref Guid eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr newNotifications);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr newNotifications);
        [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string? pRetVal);
        [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string? pRetVal);
        [PreserveSig] int GetProcessId(out uint pRetVal);
    }
}
