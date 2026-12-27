namespace T3CodeTray;

public readonly record struct RestartDecision(bool Allowed, TimeSpan Delay, int RecentRestarts);

public sealed class CrashBackoffTracker
{
    private readonly int _maxRestartsInWindow;
    private readonly TimeSpan _window;
    private readonly TimeSpan _stableResetDuration;
    private readonly List<DateTimeOffset> _restartTimestamps = new();

    private static readonly int[] BackoffSeconds = [2, 3, 5, 8, 12];

    public bool IsPausedForCrashLoop { get; private set; }

    public CrashBackoffTracker(int maxRestartsInWindow = 5, int windowSeconds = 60, int stableResetSeconds = 60)
    {
        _maxRestartsInWindow = Math.Max(1, maxRestartsInWindow);
        _window = TimeSpan.FromSeconds(Math.Max(10, windowSeconds));
        _stableResetDuration = TimeSpan.FromSeconds(Math.Max(15, stableResetSeconds));
    }

    public RestartDecision RecordUnexpectedExit(DateTimeOffset now)
    {
        Prune(now);

        if (_restartTimestamps.Count >= _maxRestartsInWindow)
        {
            IsPausedForCrashLoop = true;
            return new RestartDecision(false, TimeSpan.Zero, _restartTimestamps.Count);
        }

        var attemptIndex = _restartTimestamps.Count;
        var delaySec = BackoffSeconds[Math.Min(attemptIndex, BackoffSeconds.Length - 1)];
        _restartTimestamps.Add(now);
        IsPausedForCrashLoop = false;
        return new RestartDecision(true, TimeSpan.FromSeconds(delaySec), _restartTimestamps.Count);
    }

    public void NotifyStableRunning(DateTimeOffset now, DateTimeOffset runningSince)
    {
        if (now - runningSince >= _stableResetDuration && (_restartTimestamps.Count > 0 || IsPausedForCrashLoop))
        {
            Reset();
        }
    }

    public void Reset()
    {
        _restartTimestamps.Clear();
        IsPausedForCrashLoop = false;
    }

    private void Prune(DateTimeOffset now)
    {
        var cutoff = now - _window;
        _restartTimestamps.RemoveAll(ts => ts < cutoff);
    }
}
