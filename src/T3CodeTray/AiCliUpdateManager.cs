using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace T3CodeTray;

public sealed record AiCliUpdateResult(
    string Target,
    bool Installed,
    bool Attempted,
    bool Succeeded,
    string? VersionBefore,
    string? VersionAfter,
    string? Message)
{
    public bool VersionChanged => AiCliUpdateManager.HasVersionChanged(VersionBefore, VersionAfter);
}

public sealed record AiCliUpdateSummary(bool Ran, string? SkipReason, IReadOnlyList<AiCliUpdateResult> Results)
{
    public int UpdatedCount => Results.Count(r => r.VersionChanged);
}

public sealed class AiCliUpdateState
{
    public DateTimeOffset LastCheckedAt { get; set; } = DateTimeOffset.MinValue;
    public Dictionary<string, string> LastVersions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Updates the AI CLIs used by T3 Code (claude / codex / agy / grok, configurable) only while T3 Code is idle.
/// All processes are hidden (CreateNoWindow) and run off the UI thread.
/// </summary>
public sealed class AiCliUpdateManager
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    private static readonly TimeSpan PerToolTimeout = TimeSpan.FromMinutes(5);

    private readonly AppConfig _config;
    private readonly AppLogger? _logger;
    private readonly string _statePath;
    private readonly Func<bool> _canRunNow;
    private readonly SemaphoreSlim _runLock = new(1, 1);

    public AiCliUpdateManager(AppConfig config, Func<bool> canRunNow, AppLogger? logger = null, string? statePath = null)
    {
        _config = config;
        _canRunNow = canRunNow;
        _logger = logger;
        _statePath = statePath ?? Path.Combine(AppConfig.DefaultDataDirectory, "ai-cli-update-state.json");
    }

    public bool IsRunning => _runLock.CurrentCount == 0;

    public string? CurrentTarget { get; private set; }

    // ---------------- Built-in targets ----------------

    internal sealed record CliTargetSpec(string Name, string[] UpdateArgs, string[] VersionArgs, string? WingetFallbackId);

    internal static CliTargetSpec GetTargetSpec(string name) => name.Trim().ToLowerInvariant() switch
    {
        "claude" => new("claude", ["update"], ["--version"], null),
        "codex" => new("codex", ["update"], ["--version"], null),
        "agy" => new("agy", ["update"], ["--version"], null),
        "grok" => new("grok", ["update"], ["--version"], "xAI.GrokBuild"),
        var other => new(other, ["update"], ["--version"], null)
    };

    internal static IReadOnlyList<string> BuildWingetUpgradeArguments(string packageId) =>
        ["upgrade", "--id", packageId, "--silent", "--accept-package-agreements", "--accept-source-agreements"];

    /// <summary>Extracts a WinGet package id from a path like ...\WinGet\Packages\xAI.GrokBuild_Microsoft.Winget.Source_8wekyb3d8bbwe\grok.exe.</summary>
    internal static string? TryGetWingetPackageId(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return null;
        var m = Regex.Match(exePath, @"[\\/]WinGet[\\/]Packages[\\/]([^\\/_]+)_", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return m.Success ? m.Groups[1].Value : null;
    }

    // ---------------- PATH resolution ----------------

    public static string? ResolveOnPath(string command, string? pathEnv = null, string? pathExtEnv = null)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        if (Path.IsPathRooted(command)) return File.Exists(command) ? command : null;

        var exts = (pathExtEnv ?? Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD")
            .Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(e => e.Trim().ToLowerInvariant())
            .Where(e => e.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                        e.Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
                        e.Equals(".bat", StringComparison.OrdinalIgnoreCase) ||
                        e.Equals(".com", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.Equals(".exe", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ToList();

        var dirs = (pathEnv ?? GetEffectivePath()).Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var rawDir in dirs)
        {
            var dir = Environment.ExpandEnvironmentVariables(rawDir.Trim().Trim('"'));
            if (dir.Length == 0) continue;
            foreach (var ext in exts)
            {
                try
                {
                    var candidate = Path.Combine(dir, command + ext);
                    if (File.Exists(candidate)) return candidate;
                }
                catch
                {
                    // Ignore malformed PATH entries.
                }
            }
        }
        return null;
    }

    /// <summary>
    /// The tray may have been started before a CLI installer updated PATH, so merge the current
    /// machine + user PATH from the registry with the process PATH.
    /// </summary>
    private static string GetEffectivePath()
    {
        var parts = new List<string>();
        void Add(string? p)
        {
            if (string.IsNullOrWhiteSpace(p)) return;
            foreach (var s in p.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!parts.Contains(s, StringComparer.OrdinalIgnoreCase)) parts.Add(s);
            }
        }
        Add(Environment.GetEnvironmentVariable("PATH"));
        try { Add(Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User)); } catch { /* ignore */ }
        try { Add(Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine)); } catch { /* ignore */ }
        return string.Join(';', parts);
    }

    // ---------------- Version helpers ----------------

    private static readonly Regex VersionToken = new(@"\d+\.\d+(?:\.\d+)?(?:[-+][0-9A-Za-z.\-]+)?", RegexOptions.CultureInvariant);

    /// <summary>Normalizes "--version" output to a version token (e.g. "grok 1.0.92 (b06756f)" -> "1.0.92").</summary>
    public static string? NormalizeVersionOutput(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        var firstLine = output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
        if (firstLine is null) return null;
        var m = VersionToken.Match(firstLine);
        return m.Success ? m.Value : firstLine;
    }

    public static bool HasVersionChanged(string? before, string? after) =>
        !string.IsNullOrWhiteSpace(before) && !string.IsNullOrWhiteSpace(after) &&
        !string.Equals(before.Trim(), after.Trim(), StringComparison.Ordinal);

    // ---------------- State ----------------

    public AiCliUpdateState LoadState()
    {
        try
        {
            if (File.Exists(_statePath))
            {
                return JsonSerializer.Deserialize<AiCliUpdateState>(File.ReadAllText(_statePath), JsonOptions) ?? new AiCliUpdateState();
            }
        }
        catch
        {
            // ignore corrupt state
        }
        return new AiCliUpdateState();
    }

    private void SaveState(AiCliUpdateState state)
    {
        try
        {
            var dir = Path.GetDirectoryName(_statePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = _statePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(state, JsonOptions));
            File.Move(tmp, _statePath, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger?.Warn($"Failed to save AI CLI update state: {ex.Message}");
        }
    }

    public static bool IsDue(AiCliUpdateState state, DateTimeOffset now, TimeSpan interval) =>
        state.LastCheckedAt == DateTimeOffset.MinValue || now - state.LastCheckedAt >= interval || state.LastCheckedAt > now.AddMinutes(5);

    public bool IsDue(DateTimeOffset now) => IsDue(LoadState(), now, TimeSpan.FromHours(_config.AiCliUpdateIntervalHours));

    // ---------------- Run ----------------

    public async Task<AiCliUpdateSummary> RunUpdateCheckAsync(bool force, CancellationToken ct = default)
    {
        if (!force && !_config.AutoUpdateAiClis)
        {
            return new AiCliUpdateSummary(false, "disabled", Array.Empty<AiCliUpdateResult>());
        }

        if (!await _runLock.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return new AiCliUpdateSummary(false, "already running", Array.Empty<AiCliUpdateResult>());
        }

        try
        {
            var now = DateTimeOffset.UtcNow;
            var state = LoadState();
            if (!force && !IsDue(state, now, TimeSpan.FromHours(_config.AiCliUpdateIntervalHours)))
            {
                return new AiCliUpdateSummary(false, "not due", Array.Empty<AiCliUpdateResult>());
            }

            if (!_canRunNow())
            {
                _logger?.Info("AI CLI update deferred: T3 Code has active work (or an update is in progress).");
                return new AiCliUpdateSummary(false, "busy", Array.Empty<AiCliUpdateResult>());
            }

            var results = new List<AiCliUpdateResult>();
            foreach (var target in _config.AiCliTargets.ToList())
            {
                ct.ThrowIfCancellationRequested();
                if (!_canRunNow())
                {
                    _logger?.Info("AI CLI update paused: T3 Code became busy; remaining targets deferred.");
                    // Do not stamp LastCheckedAt so the remaining targets are retried soon.
                    SaveState(state);
                    return new AiCliUpdateSummary(true, "interrupted by activity", results);
                }

                CurrentTarget = target;
                var result = await UpdateOneAsync(GetTargetSpec(target), ct).ConfigureAwait(false);
                results.Add(result);
                if (result.VersionAfter is not null)
                {
                    state.LastVersions[result.Target] = result.VersionAfter;
                }
            }

            state.LastCheckedAt = DateTimeOffset.UtcNow;
            SaveState(state);
            return new AiCliUpdateSummary(true, null, results);
        }
        finally
        {
            CurrentTarget = null;
            _runLock.Release();
        }
    }

    private async Task<AiCliUpdateResult> UpdateOneAsync(CliTargetSpec spec, CancellationToken ct)
    {
        var exe = ResolveOnPath(spec.Name);
        if (exe is null)
        {
            _logger?.Info($"AI CLI '{spec.Name}' not found on PATH; skipping.");
            return new AiCliUpdateResult(spec.Name, false, false, false, null, null, "not installed");
        }

        var before = await GetVersionAsync(exe, spec, ct).ConfigureAwait(false);
        _logger?.Info($"AI CLI '{spec.Name}' ({exe}) version before update: {before ?? "unknown"}.");

        var run = await RunHiddenAsync(exe, spec.UpdateArgs, ct).ConfigureAwait(false);
        LogOutput(spec.Name + " " + string.Join(' ', spec.UpdateArgs), run);
        bool ok = !run.TimedOut && run.ExitCode == 0;
        string? message = ok ? null : (run.TimedOut ? "timeout" : $"exit {run.ExitCode}");

        var wingetId = spec.WingetFallbackId ?? TryGetWingetPackageId(exe);
        bool mentionsWinget = (run.StdOut + run.StdErr).Contains("winget", StringComparison.OrdinalIgnoreCase);
        if (wingetId is not null && (!ok || mentionsWinget))
        {
            var afterFirst = await GetVersionAsync(exe, spec, ct).ConfigureAwait(false);
            if (!HasVersionChanged(before, afterFirst))
            {
                var winget = ResolveOnPath("winget");
                if (winget is not null)
                {
                    _logger?.Info($"AI CLI '{spec.Name}': falling back to winget upgrade --id {wingetId}.");
                    var w = await RunHiddenAsync(winget, BuildWingetUpgradeArguments(wingetId), ct).ConfigureAwait(false);
                    LogOutput("winget upgrade " + wingetId, w);
                    // winget returns non-zero when no update is available (0x8A15002B); treat that as success.
                    ok = !w.TimedOut && (w.ExitCode == 0 || unchecked((uint)w.ExitCode) == 0x8A15002B);
                    message = ok ? "winget" : (w.TimedOut ? "winget timeout" : $"winget exit {w.ExitCode}");
                    exe = ResolveOnPath(spec.Name) ?? exe;
                }
            }
        }

        var after = await GetVersionAsync(exe, spec, ct).ConfigureAwait(false);
        if (HasVersionChanged(before, after))
        {
            _logger?.Info($"AI CLI '{spec.Name}' updated: {before} -> {after}.");
        }
        else
        {
            _logger?.Info($"AI CLI '{spec.Name}' up to date ({after ?? before ?? "unknown"}){(ok ? string.Empty : ", update command failed: " + message)}.");
        }

        return new AiCliUpdateResult(spec.Name, true, true, ok, before, after, message);
    }

    private async Task<string?> GetVersionAsync(string exe, CliTargetSpec spec, CancellationToken ct)
    {
        try
        {
            var r = await ProcessRunner.RunAsync(CreatePsi(exe, spec.VersionArgs), TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            if (r.TimedOut || r.ExitCode != 0) return null;
            return NormalizeVersionOutput(string.IsNullOrWhiteSpace(r.StdOut) ? r.StdErr : r.StdOut);
        }
        catch
        {
            return null;
        }
    }

    private Task<ProcessRunResult> RunHiddenAsync(string exe, IReadOnlyList<string> args, CancellationToken ct) =>
        ProcessRunner.RunAsync(CreatePsi(exe, args), PerToolTimeout, ct);

    private static ProcessStartInfo CreatePsi(string exe, IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["CI"] = "1";
        psi.Environment["NO_COLOR"] = "1";
        psi.Environment["PATH"] = GetEffectivePath();
        return psi;
    }

    private void LogOutput(string label, ProcessRunResult r)
    {
        static string Clip(string s)
        {
            s = s.Trim();
            return s.Length > 1500 ? s[..1500] + "..." : s;
        }
        _logger?.Info($"[{label}] exit={r.ExitCode} timedOut={r.TimedOut} stdout={Clip(r.StdOut)} stderr={Clip(r.StdErr)}");
    }
}
