using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace T3CodeTray;

public sealed class RecoverySnapshot
{
    public DateTimeOffset SavedAt { get; set; }
    public List<string> ThreadIds { get; set; } = [];
    public string? Reason { get; set; }
}

public sealed record RecoveryResult(int Candidates, int Resumed, IReadOnlyList<string> ResumedThreadIds, string? Error = null);

/// <summary>
/// Remembers which top-level T3 Code threads were working, and after T3 Code restarts (crash or forced update)
/// asks those threads to continue via the official `t3 thread send` CLI.
/// </summary>
public sealed class AgentRecoveryManager
{
    public const string ResumeMessage =
        "T3 Code の再起動により前回の処理が中断されました。直前の作業状況（サブエージェントや変更ファイルを含む）を確認し、続きから自動で再開してください。";

    public static readonly TimeSpan DefaultSnapshotLifetime = TimeSpan.FromMinutes(30);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _snapshotPath;
    private readonly string _t3HomeDir;
    private readonly ActiveWorkMonitor _monitor;
    private readonly AppLogger? _logger;
    private readonly TimeSpan _lifetime;
    private readonly object _sync = new();
    private RecoverySnapshot? _current;
    private int _recoveryRunning;

    public AgentRecoveryManager(
        string t3HomeDir,
        ActiveWorkMonitor monitor,
        AppLogger? logger = null,
        string? snapshotPath = null,
        TimeSpan? lifetime = null)
    {
        _t3HomeDir = t3HomeDir;
        _monitor = monitor;
        _logger = logger;
        _snapshotPath = snapshotPath ?? Path.Combine(AppConfig.DefaultDataDirectory, "recovery-snapshot.json");
        _lifetime = lifetime ?? DefaultSnapshotLifetime;
        _current = LoadSnapshot(DateTimeOffset.UtcNow);
    }

    public string SnapshotPath => _snapshotPath;

    public bool IsRecoveryRunning => Volatile.Read(ref _recoveryRunning) != 0;

    public RecoverySnapshot? CurrentSnapshot
    {
        get { lock (_sync) { return _current; } }
    }

    /// <summary>
    /// Called from the periodic monitor. Writes only when the set of active top-level threads changes.
    /// When work drops to zero cleanly (query succeeded) the snapshot is cleared.
    /// Returns true when the on-disk snapshot changed.
    /// </summary>
    public bool ObserveActiveWork(ActiveWorkSnapshot snapshot, DateTimeOffset now)
    {
        if (!snapshot.QuerySucceeded || IsRecoveryRunning)
        {
            return false;
        }

        lock (_sync)
        {
            if (!snapshot.HasActiveWork || snapshot.ActiveTopLevelThreadIds.Count == 0)
            {
                if (_current is null)
                {
                    return false;
                }
                ClearSnapshotLocked();
                return true;
            }

            var ids = snapshot.ActiveTopLevelThreadIds.OrderBy(x => x, StringComparer.Ordinal).ToList();
            if (_current is not null && _current.ThreadIds.SequenceEqual(ids, StringComparer.Ordinal))
            {
                // Refresh the timestamp occasionally so long-running work does not expire.
                if (now - _current.SavedAt < TimeSpan.FromMinutes(5))
                {
                    return false;
                }
            }

            SaveSnapshotLocked(new RecoverySnapshot { SavedAt = now, ThreadIds = ids, Reason = "active-work" });
            return true;
        }
    }

    public void SaveSnapshot(IEnumerable<string> threadIds, DateTimeOffset now, string reason)
    {
        lock (_sync)
        {
            var ids = threadIds.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
            if (ids.Count == 0)
            {
                return;
            }
            SaveSnapshotLocked(new RecoverySnapshot { SavedAt = now, ThreadIds = ids, Reason = reason });
        }
    }

    public void ClearSnapshot()
    {
        lock (_sync)
        {
            ClearSnapshotLocked();
        }
    }

    /// <summary>Loads the on-disk snapshot; returns null when missing, corrupt, empty or expired.</summary>
    public RecoverySnapshot? LoadSnapshot(DateTimeOffset now)
    {
        try
        {
            if (!File.Exists(_snapshotPath))
            {
                return null;
            }

            var snap = JsonSerializer.Deserialize<RecoverySnapshot>(File.ReadAllText(_snapshotPath), JsonOptions);
            if (snap is null || snap.ThreadIds.Count == 0)
            {
                return null;
            }

            if (IsExpired(snap, now, _lifetime))
            {
                return null;
            }

            return snap;
        }
        catch
        {
            return null;
        }
    }

    public static bool IsExpired(RecoverySnapshot snap, DateTimeOffset now, TimeSpan lifetime) =>
        now - snap.SavedAt > lifetime || snap.SavedAt - now > TimeSpan.FromMinutes(5);

    private void SaveSnapshotLocked(RecoverySnapshot snap)
    {
        _current = snap;
        try
        {
            var dir = Path.GetDirectoryName(_snapshotPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            var tmp = _snapshotPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(snap, JsonOptions));
            File.Move(tmp, _snapshotPath, overwrite: true);
            _logger?.Info($"Recovery snapshot saved ({snap.ThreadIds.Count} thread(s), reason={snap.Reason}).");
        }
        catch (Exception ex)
        {
            _logger?.Warn($"Failed to save recovery snapshot: {ex.Message}");
        }
    }

    private void ClearSnapshotLocked()
    {
        _current = null;
        try
        {
            if (File.Exists(_snapshotPath))
            {
                File.Delete(_snapshotPath);
                _logger?.Info("Recovery snapshot cleared.");
            }
        }
        catch (Exception ex)
        {
            _logger?.Warn($"Failed to delete recovery snapshot: {ex.Message}");
        }
    }

    /// <summary>
    /// Runs the full recovery flow after T3 Code restarted. Safe to call from a background task.
    /// </summary>
    public async Task<RecoveryResult> RecoverAfterRestartAsync(bool forcedRestart, CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _recoveryRunning, 1) != 0)
        {
            return new RecoveryResult(0, 0, Array.Empty<string>(), "recovery already running");
        }

        try
        {
            var snap = LoadSnapshot(DateTimeOffset.UtcNow);
            lock (_sync)
            {
                snap ??= _current is not null && !IsExpired(_current, DateTimeOffset.UtcNow, _lifetime) ? _current : null;
            }

            if (snap is null)
            {
                return new RecoveryResult(0, 0, Array.Empty<string>());
            }

            _logger?.Info($"Agent recovery: {snap.ThreadIds.Count} candidate thread(s) from snapshot saved {snap.SavedAt:O} (forced={forcedRestart}).");

            var ready = await WaitForServerReadyAsync(TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
            if (!ready)
            {
                _logger?.Warn("Agent recovery: T3 Code server did not become ready within 60s; keeping snapshot for later.");
                return new RecoveryResult(snap.ThreadIds.Count, 0, Array.Empty<string>(), "server not ready");
            }

            await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);

            // Allow T3 Code a few seconds to mark stale runs interrupted.
            IReadOnlyList<string>? toResume = null;
            for (int attempt = 0; attempt < 5 && !ct.IsCancellationRequested; attempt++)
            {
                toResume = _monitor.GetInterruptedThreadsSince(snap.ThreadIds, snap.SavedAt.AddMinutes(-1));
                if (toResume is not null && toResume.Count > 0)
                {
                    break;
                }
                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            }

            if (toResume is null)
            {
                _logger?.Warn("Agent recovery: could not read statev2.sqlite; skipping resume.");
                return new RecoveryResult(snap.ThreadIds.Count, 0, Array.Empty<string>(), "db unavailable");
            }

            var cli = ResolveT3Cli(_t3HomeDir);
            var resumed = new List<string>();
            if (toResume.Count > 0 && cli is null)
            {
                _logger?.Warn("Agent recovery: t3.cmd not found; cannot resume threads.");
            }
            else
            {
                foreach (var threadId in toResume)
                {
                    ct.ThrowIfCancellationRequested();
                    if (await SendResumeAsync(cli!, threadId, ct).ConfigureAwait(false))
                    {
                        resumed.Add(threadId);
                    }
                }
            }

            ClearSnapshot();
            _logger?.Info($"Agent recovery finished: resumed {resumed.Count}/{snap.ThreadIds.Count} thread(s).");
            return new RecoveryResult(snap.ThreadIds.Count, resumed.Count, resumed);
        }
        catch (OperationCanceledException)
        {
            return new RecoveryResult(0, 0, Array.Empty<string>(), "cancelled");
        }
        catch (Exception ex)
        {
            _logger?.Error("Agent recovery failed", ex);
            return new RecoveryResult(0, 0, Array.Empty<string>(), ex.Message);
        }
        finally
        {
            Volatile.Write(ref _recoveryRunning, 0);
        }
    }

    public static string? ResolveT3Cli(string t3HomeDir)
    {
        var path = Path.Combine(t3HomeDir, "bin", "t3.cmd");
        return File.Exists(path) ? path : null;
    }

    internal static IReadOnlyList<string> BuildResumeArguments(string threadId) =>
        ["thread", "send", threadId, ResumeMessage];

    private async Task<bool> SendResumeAsync(string cliPath, string threadId, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = cliPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = _t3HomeDir
            };
            foreach (var arg in BuildResumeArguments(threadId))
            {
                psi.ArgumentList.Add(arg);
            }

            var result = await ProcessRunner.RunAsync(psi, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            if (result.TimedOut)
            {
                _logger?.Warn($"Agent recovery: t3 thread send timed out for {threadId}.");
                return false;
            }
            if (result.ExitCode != 0)
            {
                _logger?.Warn($"Agent recovery: t3 thread send failed for {threadId} (exit {result.ExitCode}): {Trim(result.StdErr)}");
                return false;
            }

            _logger?.Info($"Agent recovery: resume message sent to {threadId}.");
            return true;
        }
        catch (Exception ex)
        {
            _logger?.Error($"Agent recovery: failed to run t3 for {threadId}", ex);
            return false;
        }
    }

    private static string Trim(string s) => s.Length > 400 ? s[..400] : s.Trim();

    public async Task<bool> WaitForServerReadyAsync(TimeSpan timeout, CancellationToken ct)
    {
        var runtimePath = Path.Combine(_t3HomeDir, "userdata", "server-runtime.json");
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            var info = TryReadServerRuntime(runtimePath);
            if (info is not null && IsProcessAlive(info.Value.Pid) && await CanConnectAsync(info.Value.Host, info.Value.Port).ConfigureAwait(false))
            {
                return true;
            }
            await Task.Delay(1000, ct).ConfigureAwait(false);
        }
        return false;
    }

    internal static (int Pid, string Host, int Port)? TryReadServerRuntime(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(fs);
            var root = doc.RootElement;
            if (!root.TryGetProperty("pid", out var pidEl) || !root.TryGetProperty("port", out var portEl))
            {
                return null;
            }
            var rawHost = root.TryGetProperty("host", out var hostEl) ? hostEl.GetString() : null;
            var host = NormalizeConnectHost(rawHost);
            return (pidEl.GetInt32(), host, portEl.GetInt32());
        }
        catch
        {
            return null;
        }
    }

    internal static string NormalizeConnectHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return "127.0.0.1";
        }

        var trimmed = host.Trim();
        return trimmed is "0.0.0.0" or "::" or "[::]" ? "127.0.0.1" : trimmed;
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> CanConnectAsync(string host, int port)
    {
        try
        {
            using var client = new TcpClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await client.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }
}
