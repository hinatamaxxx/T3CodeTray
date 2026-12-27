using System.Text.Json;

namespace T3CodeTray;

public sealed class AppConfig
{
    public bool StartInTray { get; set; } = true;
    public bool CloseToTray { get; set; } = true;
    public bool AutoRestartOnCrash { get; set; } = true;
    public bool NotifyOnAutoRestart { get; set; } = true;
    public string? CustomT3ExePath { get; set; }
    public int StartupHideTimeoutMs { get; set; } = 15000;
    public int CrashLoopMaxRestarts { get; set; } = 5;
    public int CrashLoopWindowSeconds { get; set; } = 60;

    // --- T3 Code auto-update (idle-aware) ---
    public bool AutoUpdateT3Code { get; set; } = true;
    public int T3UpdateCheckIntervalMinutes { get; set; } = 60;
    public int IdleGraceSecondsBeforeUpdate { get; set; } = 30;
    public int ForegroundUserIdleSeconds { get; set; } = 180;
    public int RecentFocusGraceSeconds { get; set; } = 60;

    // --- Interrupted agent recovery ---
    public bool AutoResumeInterruptedAgents { get; set; } = true;

    // --- AI CLI auto-update ---
    public bool AutoUpdateAiClis { get; set; } = true;
    public int AiCliUpdateIntervalHours { get; set; } = 6;
    public List<string> AiCliTargets { get; set; } = ["claude", "codex", "agy", "grok"];

    /// <summary>Overrides the T3 home directory (default: %USERPROFILE%\.t3).</summary>
    public string? CustomT3HomeDir { get; set; }

    /// <summary>Optional UI language override ("ja" or "en"). Null follows Windows UI language.</summary>
    public string? Language { get; set; }

    public static string DefaultT3HomeDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".t3");

    public string ResolveT3HomeDir() =>
        string.IsNullOrWhiteSpace(CustomT3HomeDir) ? DefaultT3HomeDir : CustomT3HomeDir!;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static string DefaultDataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "T3CodeTray");

    public static string DefaultConfigPath =>
        Path.Combine(DefaultDataDirectory, "config.json");

    public static AppConfig Load(string? path = null)
    {
        var filePath = path ?? DefaultConfigPath;
        try
        {
            if (!File.Exists(filePath))
            {
                return new AppConfig();
            }

            var json = File.ReadAllText(filePath);
            var loaded = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
            return Normalize(loaded ?? new AppConfig());
        }
        catch
        {
            return new AppConfig();
        }
    }

    public void Save(string? path = null)
    {
        var filePath = path ?? DefaultConfigPath;
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tempPath = filePath + ".tmp";
        var json = JsonSerializer.Serialize(Normalize(this), JsonOptions);
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, filePath, overwrite: true);
    }

    private static AppConfig Normalize(AppConfig cfg)
    {
        cfg.StartupHideTimeoutMs = Math.Clamp(cfg.StartupHideTimeoutMs, 2000, 60000);
        cfg.CrashLoopMaxRestarts = Math.Clamp(cfg.CrashLoopMaxRestarts, 1, 20);
        cfg.CrashLoopWindowSeconds = Math.Clamp(cfg.CrashLoopWindowSeconds, 10, 600);
        if (string.IsNullOrWhiteSpace(cfg.CustomT3ExePath))
        {
            cfg.CustomT3ExePath = null;
        }
        cfg.T3UpdateCheckIntervalMinutes = Math.Clamp(cfg.T3UpdateCheckIntervalMinutes, 10, 1440);
        cfg.IdleGraceSecondsBeforeUpdate = Math.Clamp(cfg.IdleGraceSecondsBeforeUpdate, 30, 600);
        cfg.ForegroundUserIdleSeconds = Math.Clamp(cfg.ForegroundUserIdleSeconds, 30, 1800);
        cfg.RecentFocusGraceSeconds = Math.Clamp(cfg.RecentFocusGraceSeconds, 10, 600);
        cfg.AiCliUpdateIntervalHours = Math.Clamp(cfg.AiCliUpdateIntervalHours, 1, 168);
        cfg.AiCliTargets = (cfg.AiCliTargets ?? [])
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (string.IsNullOrWhiteSpace(cfg.CustomT3HomeDir))
        {
            cfg.CustomT3HomeDir = null;
        }
        cfg.Language = Strings.NormalizeLanguage(cfg.Language);
        return cfg;
    }
}
