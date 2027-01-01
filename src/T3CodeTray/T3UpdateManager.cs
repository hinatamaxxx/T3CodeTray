using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace T3CodeTray;

/// <summary>Semantic version comparison that understands T3 Code nightly versions.</summary>
public static class T3VersionComparer
{
    public static bool IsNewer(string? candidate, string? current) => Compare(candidate, current) > 0;

    /// <summary>Returns &gt;0 when a &gt; b, 0 when equal, &lt;0 when a &lt; b. Unparseable versions sort lowest.</summary>
    public static int Compare(string? a, string? b)
    {
        var pa = Parse(a);
        var pb = Parse(b);
        if (pa is null && pb is null) return 0;
        if (pa is null) return -1;
        if (pb is null) return 1;

        for (int i = 0; i < 3; i++)
        {
            int c = pa.Value.Core[i].CompareTo(pb.Value.Core[i]);
            if (c != 0) return c;
        }

        var preA = pa.Value.Pre;
        var preB = pb.Value.Pre;
        if (preA.Length == 0 && preB.Length == 0) return 0;
        if (preA.Length == 0) return 1;   // stable > prerelease
        if (preB.Length == 0) return -1;

        for (int i = 0; i < Math.Max(preA.Length, preB.Length); i++)
        {
            if (i >= preA.Length) return -1;
            if (i >= preB.Length) return 1;
            var x = preA[i];
            var y = preB[i];
            bool xNum = long.TryParse(x, NumberStyles.None, CultureInfo.InvariantCulture, out var xn);
            bool yNum = long.TryParse(y, NumberStyles.None, CultureInfo.InvariantCulture, out var yn);
            int c;
            if (xNum && yNum) c = xn.CompareTo(yn);
            else if (xNum) c = -1;
            else if (yNum) c = 1;
            else c = string.CompareOrdinal(x, y);
            if (c != 0) return c;
        }

        return 0;
    }

    internal static (long[] Core, string[] Pre)? Parse(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return null;
        }

        var v = version.Trim().Trim('\'', '"');
        if (v.StartsWith('v') || v.StartsWith('V'))
        {
            v = v[1..];
        }

        var plus = v.IndexOf('+');
        if (plus >= 0)
        {
            v = v[..plus];
        }

        string corePart = v;
        string prePart = string.Empty;
        var dash = v.IndexOf('-');
        if (dash >= 0)
        {
            corePart = v[..dash];
            prePart = v[(dash + 1)..];
        }

        var coreParts = corePart.Split('.');
        if (coreParts.Length is < 1 or > 4)
        {
            return null;
        }

        var core = new long[3];
        for (int i = 0; i < 3; i++)
        {
            if (i < coreParts.Length)
            {
                if (!long.TryParse(coreParts[i], NumberStyles.None, CultureInfo.InvariantCulture, out core[i]))
                {
                    return null;
                }
            }
        }

        var pre = prePart.Length == 0 ? Array.Empty<string>() : prePart.Split('.', StringSplitOptions.RemoveEmptyEntries);
        return (core, pre);
    }
}

public sealed record UpdateFileEntry(string Url, string? Sha512, long? Size);

public sealed record UpdateManifest(string Version, string Path, string Sha512, IReadOnlyList<UpdateFileEntry> Files);

public sealed record PendingUpdateInfo(string FileName, string Sha512, bool IsAdminRightsRequired);

public enum T3UpdateState
{
    Idle,
    Checking,
    Downloading,
    ReadyWaitingForIdle,
    Applying,
    Error
}

public sealed record ReadyUpdate(string Version, string InstallerPath, string Sha512, string Source);

/// <summary>
/// Checks, downloads and verifies T3 Code updates, and decides when it is safe to apply them.
/// Never modifies T3 Code files directly; the installer is the official signed NSIS installer.
/// </summary>
public sealed class T3UpdateManager
{
    private static readonly HttpClient SharedHttp = CreateHttpClient();

    private readonly AppConfig _config;
    private readonly AppLogger? _logger;
    private readonly string _t3HomeDir;
    private readonly string _downloadDir;
    private readonly string _pendingDir;
    private readonly string _installDir;
    private readonly SemaphoreSlim _checkLock = new(1, 1);
    private DateTimeOffset _idleSince = DateTimeOffset.MinValue;

    public T3UpdateManager(
        AppConfig config,
        AppLogger? logger = null,
        string? downloadDir = null,
        string? pendingDir = null,
        string? installDir = null)
    {
        _config = config;
        _logger = logger;
        _t3HomeDir = config.ResolveT3HomeDir();
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _downloadDir = downloadDir ?? Path.Combine(AppConfig.DefaultDataDirectory, "downloads");
        _pendingDir = pendingDir ?? Path.Combine(localAppData, "t3code-updater", "pending");
        _installDir = installDir ?? Path.Combine(localAppData, "Programs", "t3code");
    }

    public T3UpdateState State { get; private set; } = T3UpdateState.Idle;
    public ReadyUpdate? Ready { get; private set; }
    public string? LastError { get; private set; }
    public DateTimeOffset LastCheckedAt { get; private set; } = DateTimeOffset.MinValue;
    public string? LatestKnownVersion { get; private set; }
    public string? AutoApplyFailedVersion { get; private set; }

    public bool IsChecking => _checkLock.CurrentCount == 0;

    // ---------------- Version / channel detection ----------------

    public string? GetInstalledVersion(string? t3ExePath)
    {
        // Authoritative: the executable currently on disk.
        // desktop-last-started-version can become stale across T3 Code versions and is only a fallback.
        var exeVersion = GetExeVersion(t3ExePath);
        if (exeVersion is not null)
        {
            return exeVersion;
        }

        try
        {
            var file = Path.Combine(_t3HomeDir, "userdata", "desktop-last-started-version");
            if (File.Exists(file))
            {
                var v = File.ReadAllText(file).Trim();
                if (T3VersionComparer.Parse(v) is not null)
                {
                    return v;
                }
            }
        }
        catch
        {
            // fall through
        }

        return null;
    }

    /// <summary>
    /// Electron-builder stores the full version (incl. nightly suffix) in FileVersion and a 4-part number in ProductVersion.
    /// </summary>
    public static string? GetExeVersion(string? t3ExePath)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(t3ExePath) && File.Exists(t3ExePath))
            {
                var info = FileVersionInfo.GetVersionInfo(t3ExePath);
                foreach (var v in new[] { info.FileVersion, info.ProductVersion })
                {
                    if (!string.IsNullOrWhiteSpace(v) && T3VersionComparer.Parse(v.Trim()) is not null)
                    {
                        return v.Trim();
                    }
                }
            }
        }
        catch
        {
            // ignore
        }

        return null;
    }

    public (string Owner, string Repo, string Channel) GetChannelInfo()
    {
        string owner = "pingdotgg";
        string repo = "t3code";
        string channel = "latest";

        try
        {
            var yml = Path.Combine(_installDir, "resources", "app-update.yml");
            if (File.Exists(yml))
            {
                var map = ParseSimpleYaml(File.ReadAllText(yml));
                if (map.TryGetValue("owner", out var o) && !string.IsNullOrWhiteSpace(o)) owner = o;
                if (map.TryGetValue("repo", out var r) && !string.IsNullOrWhiteSpace(r)) repo = r;
                if (map.TryGetValue("channel", out var c) && !string.IsNullOrWhiteSpace(c)) channel = c;
            }
        }
        catch
        {
            // ignore
        }

        try
        {
            var settings = Path.Combine(_t3HomeDir, "userdata", "desktop-settings.json");
            if (File.Exists(settings))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(settings));
                if (doc.RootElement.TryGetProperty("updateChannel", out var ch) && ch.ValueKind == JsonValueKind.String)
                {
                    var s = ch.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) channel = s!;
                }
            }
        }
        catch
        {
            // ignore
        }

        return (owner, repo, NormalizeChannel(channel));
    }

    public IReadOnlyList<string> GetAllowedPublisherNames()
    {
        try
        {
            var yml = Path.Combine(_installDir, "resources", "app-update.yml");
            if (File.Exists(yml))
            {
                var parsed = ParsePublisherNames(File.ReadAllText(yml));
                if (parsed.Count > 0)
                {
                    return parsed;
                }
            }
        }
        catch
        {
            // fall through to default
        }

        return ["T3 Tools Inc"];
    }

    internal static IReadOnlyList<string> ParsePublisherNames(string text)
    {
        var list = new List<string>();
        bool inPublishers = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0 || line.TrimStart().StartsWith('#')) continue;

            if (!char.IsWhiteSpace(line[0]) && !line.StartsWith('-'))
            {
                inPublishers = line.StartsWith("publisherName:", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inPublishers) continue;
            var trimmed = line.Trim();
            if (trimmed.StartsWith("- "))
            {
                var value = Unquote(trimmed[2..].Trim());
                if (!string.IsNullOrWhiteSpace(value))
                {
                    list.Add(value);
                }
            }
        }
        return list;
    }

    internal static string NormalizeChannel(string channel) =>
        channel.Trim().ToLowerInvariant() switch
        {
            "nightly" => "nightly",
            "beta" => "beta",
            "alpha" => "alpha",
            _ => "latest"
        };

    // ---------------- Parsers ----------------

    /// <summary>Parses top-level "key: value" pairs of a simple YAML document.</summary>
    internal static Dictionary<string, string> ParseSimpleYaml(string text)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0 || char.IsWhiteSpace(line[0]) || line.StartsWith('#') || line.StartsWith('-'))
            {
                continue;
            }
            var idx = line.IndexOf(':');
            if (idx <= 0)
            {
                continue;
            }
            var key = line[..idx].Trim();
            var value = Unquote(line[(idx + 1)..].Trim());
            if (value.Length > 0)
            {
                map[key] = value;
            }
        }
        return map;
    }

    private static string Unquote(string v)
    {
        if (v.Length >= 2 && ((v[0] == '\'' && v[^1] == '\'') || (v[0] == '"' && v[^1] == '"')))
        {
            return v[1..^1];
        }
        return v;
    }

    /// <summary>Parses electron-builder latest.yml / nightly.yml.</summary>
    public static UpdateManifest? ParseUpdateYaml(string text, Architecture? arch = null)
    {
        var top = ParseSimpleYaml(text);
        if (!top.TryGetValue("version", out var version) || string.IsNullOrWhiteSpace(version))
        {
            return null;
        }

        var files = new List<UpdateFileEntry>();
        string? url = null, sha = null;
        long? size = null;
        bool inFiles = false;

        void Flush()
        {
            if (url is not null)
            {
                files.Add(new UpdateFileEntry(url, sha, size));
            }
            url = null; sha = null; size = null;
        }

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;

            if (!char.IsWhiteSpace(line[0]) && !line.StartsWith('-'))
            {
                if (inFiles) Flush();
                inFiles = line.StartsWith("files:", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inFiles) continue;

            var trimmed = line.Trim();
            if (trimmed.StartsWith("- "))
            {
                Flush();
                trimmed = trimmed[2..].Trim();
            }

            var idx = trimmed.IndexOf(':');
            if (idx <= 0) continue;
            var key = trimmed[..idx].Trim();
            var value = Unquote(trimmed[(idx + 1)..].Trim());
            switch (key)
            {
                case "url": url = value; break;
                case "sha512": sha = value; break;
                case "size":
                    if (long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var s)) size = s;
                    break;
            }
        }
        if (inFiles) Flush();

        top.TryGetValue("path", out var path);
        top.TryGetValue("sha512", out var topSha);

        if (string.IsNullOrWhiteSpace(path))
        {
            var selected = SelectFileForArchitecture(files, arch ?? RuntimeInformation.OSArchitecture);
            if (selected is null)
            {
                return null;
            }
            path = selected.Url;
            topSha = selected.Sha512;
        }
        else if (string.IsNullOrWhiteSpace(topSha))
        {
            topSha = files.FirstOrDefault(f => string.Equals(f.Url, path, StringComparison.OrdinalIgnoreCase))?.Sha512;
        }

        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(topSha))
        {
            return null;
        }

        return new UpdateManifest(version, path!, topSha!, files);
    }

    internal static UpdateFileEntry? SelectFileForArchitecture(IReadOnlyList<UpdateFileEntry> files, Architecture arch)
    {
        var exes = files.Where(f => f.Url.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).ToList();
        string token = arch switch
        {
            Architecture.Arm64 => "-arm64",
            Architecture.X86 => "-ia32",
            _ => "-x64"
        };
        return exes.FirstOrDefault(f => f.Url.Contains(token + ".exe", StringComparison.OrdinalIgnoreCase))
            ?? exes.FirstOrDefault(f => !f.Url.Contains("-arm64", StringComparison.OrdinalIgnoreCase) && !f.Url.Contains("-ia32", StringComparison.OrdinalIgnoreCase))
            ?? exes.FirstOrDefault();
    }

    public static PendingUpdateInfo? ParseUpdateInfoJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var fileName = root.TryGetProperty("fileName", out var f) ? f.GetString() : null;
            var sha = root.TryGetProperty("sha512", out var s) ? s.GetString() : null;
            bool admin = root.TryGetProperty("isAdminRightsRequired", out var a) && a.ValueKind == JsonValueKind.True;
            if (string.IsNullOrWhiteSpace(fileName) || string.IsNullOrWhiteSpace(sha))
            {
                return null;
            }
            return new PendingUpdateInfo(fileName!, sha!, admin);
        }
        catch
        {
            return null;
        }
    }

    private static readonly Regex InstallerVersionRegex = new(
        @"(\d+\.\d+\.\d+(?:-[0-9A-Za-z.]+)?)(?:-(?:x64|arm64|ia32|x86))?\.exe$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string? ParseVersionFromInstallerName(string fileName)
    {
        var m = InstallerVersionRegex.Match(Path.GetFileName(fileName));
        return m.Success ? m.Groups[1].Value : null;
    }

    public static string ComputeSha512Base64(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        using var sha = SHA512.Create();
        return Convert.ToBase64String(sha.ComputeHash(fs));
    }

    private static readonly Dictionary<string, (long Length, DateTime WriteUtc, string Hash)> HashCache =
        new(StringComparer.OrdinalIgnoreCase);

    public static bool VerifySha512(string filePath, string expectedBase64)
    {
        if (!File.Exists(filePath) || string.IsNullOrWhiteSpace(expectedBase64))
        {
            return false;
        }

        try
        {
            var fi = new FileInfo(filePath);
            string actual;
            lock (HashCache)
            {
                if (HashCache.TryGetValue(fi.FullName, out var cached) && cached.Length == fi.Length && cached.WriteUtc == fi.LastWriteTimeUtc)
                {
                    actual = cached.Hash;
                    return string.Equals(actual, expectedBase64.Trim(), StringComparison.Ordinal);
                }
            }

            actual = ComputeSha512Base64(filePath);
            lock (HashCache)
            {
                HashCache[fi.FullName] = (fi.Length, fi.LastWriteTimeUtc, actual);
            }
            return string.Equals(actual, expectedBase64.Trim(), StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    // ---------------- Pending update reuse ----------------

    /// <summary>Reuses an installer T3 Code's own updater already downloaded and verified.</summary>
    public ReadyUpdate? TryFindPendingUpdate(string? currentVersion)
    {
        try
        {
            var infoPath = Path.Combine(_pendingDir, "update-info.json");
            if (!File.Exists(infoPath))
            {
                return null;
            }

            var info = ParseUpdateInfoJson(File.ReadAllText(infoPath));
            if (info is null || info.IsAdminRightsRequired)
            {
                return null;
            }

            var installer = Path.Combine(_pendingDir, Path.GetFileName(info.FileName));
            var version = ParseVersionFromInstallerName(info.FileName);
            if (!File.Exists(installer) || version is null || !T3VersionComparer.IsNewer(version, currentVersion))
            {
                return null;
            }

            if (!VerifySha512(installer, info.Sha512))
            {
                _logger?.Warn($"Pending T3 Code installer SHA-512 mismatch: {installer}");
                return null;
            }

            return new ReadyUpdate(version, installer, info.Sha512, "t3code-updater");
        }
        catch (Exception ex)
        {
            _logger?.Warn($"Pending update inspection failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Adopts a verified installer already downloaded by T3 Code's built-in updater without hitting the network.
    /// </summary>
    public ReadyUpdate? TryAdoptPendingUpdate(string? t3ExePath)
    {
        if (!_checkLock.Wait(0))
        {
            return Ready;
        }

        try
        {
            if (State == T3UpdateState.Applying)
            {
                return Ready;
            }

            var current = GetInstalledVersion(t3ExePath);
            if (Ready is not null && (!File.Exists(Ready.InstallerPath) || !T3VersionComparer.IsNewer(Ready.Version, current)))
            {
                Ready = null;
                _idleSince = DateTimeOffset.MinValue;
                if (State == T3UpdateState.ReadyWaitingForIdle)
                {
                    State = T3UpdateState.Idle;
                }
            }

            var pending = TryFindPendingUpdate(current);
            if (pending is not null && (Ready is null || T3VersionComparer.IsNewer(pending.Version, Ready.Version)))
            {
                if (AutoApplyFailedVersion is not null && T3VersionComparer.IsNewer(pending.Version, AutoApplyFailedVersion))
                {
                    AutoApplyFailedVersion = null;
                }
                Ready = pending;
                State = T3UpdateState.ReadyWaitingForIdle;
                _idleSince = DateTimeOffset.MinValue;
            }

            return Ready;
        }
        finally
        {
            _checkLock.Release();
        }
    }

    // ---------------- Check & download ----------------

    /// <summary>Checks pending dir, then GitHub; downloads & verifies if newer. Returns the ready update (if any).</summary>
    public async Task<ReadyUpdate?> CheckAndDownloadAsync(string? t3ExePath, CancellationToken ct = default)
    {
        if (!await _checkLock.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return Ready;
        }

        var previousState = State;
        try
        {
            if (State == T3UpdateState.Applying)
            {
                return Ready;
            }

            State = T3UpdateState.Checking;
            LastError = null;
            var current = GetInstalledVersion(t3ExePath);
            _logger?.Info($"T3 Code update check: installed={current ?? "unknown"}.");

            // Drop a stale ready entry (e.g. T3 updated itself in the meantime).
            if (Ready is not null && (!File.Exists(Ready.InstallerPath) || !T3VersionComparer.IsNewer(Ready.Version, current)))
            {
                Ready = null;
            }

            var candidates = new List<ReadyUpdate>();
            if (Ready is not null) candidates.Add(Ready);
            var pending = TryFindPendingUpdate(current);
            if (pending is not null) candidates.Add(pending);

            var (owner, repo, channel) = GetChannelInfo();
            UpdateManifest? manifest = null;
            string? exeUrl = null;
            try
            {
                (manifest, exeUrl) = await FetchLatestManifestAsync(owner, repo, channel, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.Warn($"GitHub release check failed: {ex.Message}");
                LastError = ex.Message;
            }

            LastCheckedAt = DateTimeOffset.UtcNow;

            if (manifest is null && LastError is null)
            {
                LastError = Strings.T(
                    $"GitHub リリースに {channel}.yml が見つかりませんでした",
                    $"Could not find {channel}.yml in GitHub releases");
                _logger?.Warn(LastError);
            }

            if (manifest is not null)
            {
                LatestKnownVersion = manifest.Version;
                bool newerThanCandidates = candidates.All(c => T3VersionComparer.IsNewer(manifest.Version, c.Version));
                if (T3VersionComparer.IsNewer(manifest.Version, current) && newerThanCandidates && exeUrl is not null)
                {
                    var existing = Path.Combine(_downloadDir, Path.GetFileName(manifest.Path));
                    if (VerifySha512(existing, manifest.Sha512))
                    {
                        candidates.Add(new ReadyUpdate(manifest.Version, existing, manifest.Sha512, "download"));
                    }
                    else
                    {
                        State = T3UpdateState.Downloading;
                        var downloaded = await DownloadInstallerAsync(exeUrl, manifest, ct).ConfigureAwait(false);
                        if (downloaded is not null)
                        {
                            candidates.Add(downloaded);
                        }
                    }
                }
            }

            var best = candidates
                .Where(c => T3VersionComparer.IsNewer(c.Version, current))
                .OrderByDescending(c => c.Version, Comparer<string>.Create(T3VersionComparer.Compare))
                .FirstOrDefault();

            var previousReadyVersion = Ready?.Version;
            Ready = best;
            if (best is not null)
            {
                CleanupOldDownloads(best.InstallerPath);
                if (AutoApplyFailedVersion is not null && T3VersionComparer.IsNewer(best.Version, AutoApplyFailedVersion))
                {
                    AutoApplyFailedVersion = null;
                }
                if (State != T3UpdateState.ReadyWaitingForIdle ||
                    !string.Equals(previousReadyVersion, best.Version, StringComparison.Ordinal))
                {
                    // Always require a fresh full idle grace window after an update becomes ready.
                    _idleSince = DateTimeOffset.MinValue;
                }
                State = T3UpdateState.ReadyWaitingForIdle;
                _logger?.Info($"T3 Code update ready: {best.Version} ({best.Source}) -> {best.InstallerPath}");
            }
            else
            {
                CleanupOldDownloads(null);
                _idleSince = DateTimeOffset.MinValue;
                State = LastError is null ? T3UpdateState.Idle : T3UpdateState.Error;
            }

            return best;
        }
        catch (OperationCanceledException)
        {
            State = previousState == T3UpdateState.Applying ? previousState : (Ready is not null ? T3UpdateState.ReadyWaitingForIdle : T3UpdateState.Idle);
            throw;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            State = Ready is not null ? T3UpdateState.ReadyWaitingForIdle : T3UpdateState.Error;
            _logger?.Error("T3 Code update check failed", ex);
            return Ready;
        }
        finally
        {
            _checkLock.Release();
        }
    }

    private async Task<(UpdateManifest? Manifest, string? ExeUrl)> FetchLatestManifestAsync(
        string owner, string repo, string channel, CancellationToken ct)
    {
        var ymlName = channel + ".yml";

        if (channel == "latest")
        {
            // Stable channel: query /releases/latest directly so nightly floods cannot push the stable release out of the page window.
            var latestUrl = $"https://api.github.com/repos/{owner}/{repo}/releases/latest";
            using var req = new HttpRequestMessage(HttpMethod.Get, latestUrl);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            using var resp = await SharedHttp.SendAsync(req, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            return await TryExtractManifestFromReleaseAsync(doc.RootElement, ymlName, ct).ConfigureAwait(false);
        }

        var url = $"https://api.github.com/repos/{owner}/{repo}/releases?per_page=15";
        using (var req = new HttpRequestMessage(HttpMethod.Get, url))
        {
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            using var resp = await SharedHttp.SendAsync(req, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

            foreach (var release in doc.RootElement.EnumerateArray())
            {
                if (release.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True) continue;
                var found = await TryExtractManifestFromReleaseAsync(release, ymlName, ct).ConfigureAwait(false);
                if (found.Manifest is not null)
                {
                    return found;
                }
            }
        }

        return (null, null);
    }

    private static async Task<(UpdateManifest? Manifest, string? ExeUrl)> TryExtractManifestFromReleaseAsync(
        JsonElement release, string ymlName, CancellationToken ct)
    {
        if (!release.TryGetProperty("assets", out var assets)) return (null, null);

        string? ymlUrl = null;
        var assetUrls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var asset in assets.EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString() ?? string.Empty;
            var dl = asset.GetProperty("browser_download_url").GetString() ?? string.Empty;
            assetUrls[name] = dl;
            if (string.Equals(name, ymlName, StringComparison.OrdinalIgnoreCase)) ymlUrl = dl;
        }

        if (ymlUrl is null) return (null, null);

        var ymlText = await SharedHttp.GetStringAsync(ymlUrl, ct).ConfigureAwait(false);
        var manifest = ParseUpdateYaml(ymlText);
        if (manifest is null) return (null, null);

        assetUrls.TryGetValue(Path.GetFileName(manifest.Path), out var exeUrl);
        if (exeUrl is null)
        {
            // electron-builder sometimes replaces spaces with dashes in asset names.
            exeUrl = assetUrls.FirstOrDefault(kv => string.Equals(kv.Key.Replace(' ', '-'), manifest.Path.Replace(' ', '-'), StringComparison.OrdinalIgnoreCase)).Value;
        }
        return (manifest, exeUrl);
    }

    private async Task<ReadyUpdate?> DownloadInstallerAsync(string exeUrl, UpdateManifest manifest, CancellationToken ct)
    {
        Directory.CreateDirectory(_downloadDir);
        var fileName = Path.GetFileName(manifest.Path);
        var finalPath = Path.Combine(_downloadDir, fileName);
        var partPath = finalPath + ".part";

        try
        {
            _logger?.Info($"Downloading T3 Code {manifest.Version} from {exeUrl}");
            using (var resp = await SharedHttp.GetAsync(exeUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var dst = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true);
                await src.CopyToAsync(dst, 1 << 20, ct).ConfigureAwait(false);
            }

            if (!VerifySha512(partPath, manifest.Sha512))
            {
                _logger?.Error($"Downloaded installer SHA-512 mismatch; discarding {partPath}");
                TryDelete(partPath);
                LastError = "SHA-512 mismatch";
                return null;
            }

            File.Move(partPath, finalPath, overwrite: true);
            _logger?.Info($"T3 Code {manifest.Version} downloaded and verified.");
            return new ReadyUpdate(manifest.Version, finalPath, manifest.Sha512, "download");
        }
        catch
        {
            TryDelete(partPath);
            throw;
        }
    }

    private void CleanupOldDownloads(string? keepPath)
    {
        try
        {
            if (!Directory.Exists(_downloadDir)) return;
            foreach (var file in Directory.EnumerateFiles(_downloadDir))
            {
                if (keepPath is not null && string.Equals(Path.GetFullPath(file), Path.GetFullPath(keepPath), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (file.EndsWith(".part", StringComparison.OrdinalIgnoreCase) && IsChecking && State == T3UpdateState.Downloading)
                {
                    continue;
                }
                TryDelete(file);
            }
        }
        catch
        {
            // ignore
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* ignore */ }
    }

    // ---------------- Idle-aware application ----------------

    /// <summary>
    /// Feeds an active-work and user-activity observation. Returns true once an update is ready AND
    /// T3 Code has been confirmed idle (no active agents and no user input/focus/voice recording)
    /// continuously for at least <paramref name="grace"/>.
    /// </summary>
    public bool ObserveIdleAndShouldApply(
        ActiveWorkSnapshot snapshot,
        DateTimeOffset now,
        TimeSpan grace,
        bool userSafeToAutoUpdate = true)
    {
        if (Ready is null ||
            State != T3UpdateState.ReadyWaitingForIdle ||
            IsChecking ||
            !snapshot.IsConfirmedIdle ||
            !userSafeToAutoUpdate)
        {
            _idleSince = DateTimeOffset.MinValue;
            return false;
        }

        // Never auto-retry a version whose installer already failed or exited without updating the binary.
        if (AutoApplyFailedVersion is not null && !T3VersionComparer.IsNewer(Ready.Version, AutoApplyFailedVersion))
        {
            _idleSince = DateTimeOffset.MinValue;
            return false;
        }

        if (_idleSince == DateTimeOffset.MinValue || now < _idleSince)
        {
            _idleSince = now;
            return false;
        }

        return now - _idleSince >= grace;
    }

    public void ResetIdleTracking() => _idleSince = DateTimeOffset.MinValue;

    public void MarkApplying()
    {
        State = T3UpdateState.Applying;
        _idleSince = DateTimeOffset.MinValue;
    }

    public void MarkApplyFinished(bool success, string? error = null, bool blockAutoRetryForVersion = false)
    {
        if (success)
        {
            Ready = null;
            AutoApplyFailedVersion = null;
            State = T3UpdateState.Idle;
            LastError = null;
        }
        else
        {
            LastError = error;
            if (blockAutoRetryForVersion && Ready is not null)
            {
                AutoApplyFailedVersion = Ready.Version;
            }
            State = Ready is not null && File.Exists(Ready.InstallerPath) ? T3UpdateState.ReadyWaitingForIdle : T3UpdateState.Error;
        }
    }

    internal static IReadOnlyList<string> BuildInstallerArguments() => ["--updated", "/S"];

    /// <summary>
    /// Freshly verifies SHA-512 and Windows Authenticode signature before closing T3 Code or running the installer.
    /// </summary>
    public (bool Valid, string? Error) VerifyInstallerIntegrity(ReadyUpdate update)
    {
        bool hashOk;
        try
        {
            hashOk = File.Exists(update.InstallerPath) &&
                string.Equals(ComputeSha512Base64(update.InstallerPath), update.Sha512.Trim(), StringComparison.Ordinal);
        }
        catch
        {
            hashOk = false;
        }
        if (!hashOk)
        {
            return (false, Strings.T(
                "インストーラーの SHA-512 検証に失敗しました",
                "Installer SHA-512 verification failed"));
        }

        var allowedPublishers = GetAllowedPublisherNames();
        var (sigOk, sigError) = VerifyAuthenticodeSignature(update.InstallerPath, allowedPublishers);
        if (!sigOk)
        {
            _logger?.Error($"Installer Authenticode verification failed ({update.InstallerPath}): {sigError}");
            return (false, Strings.T(
                $"インストーラーの署名検証に失敗しました: {sigError}",
                $"Installer signature verification failed: {sigError}"));
        }

        return (true, null);
    }

    /// <summary>Re-verifies and runs the NSIS installer silently. Returns (success, message).</summary>
    public async Task<(bool Success, string Message)> RunInstallerAsync(ReadyUpdate update, CancellationToken ct = default)
    {
        var (valid, verifyError) = VerifyInstallerIntegrity(update);
        if (!valid)
        {
            return (false, verifyError ?? "Installer verification failed");
        }

        var psi = new ProcessStartInfo
        {
            FileName = update.InstallerPath,
            WorkingDirectory = Path.GetDirectoryName(update.InstallerPath) ?? Environment.CurrentDirectory,
        };
        foreach (var a in BuildInstallerArguments())
        {
            psi.ArgumentList.Add(a);
        }

        _logger?.Info($"Running T3 Code installer silently: {update.InstallerPath}");
        var result = await ProcessRunner.RunAsync(psi, TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
        if (result.TimedOut)
        {
            return (false, Strings.T(
                "インストーラーが 5 分以内に終了しませんでした",
                "Installer did not finish within 5 minutes"));
        }
        if (result.ExitCode != 0)
        {
            return (false, Strings.T(
                $"インストーラーが終了コード {result.ExitCode} で失敗しました",
                $"Installer exited with code {result.ExitCode}"));
        }
        return (true, "ok");
    }

    /// <summary>
    /// Verifies that <paramref name="filePath"/> carries a valid Windows Authenticode signature
    /// signed by one of <paramref name="allowedPublishers"/>.
    /// </summary>
    public static (bool Valid, string? Error) VerifyAuthenticodeSignature(
        string filePath,
        IReadOnlyList<string> allowedPublishers)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return (false, "file not found");
        }

        var actionId = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
        IntPtr filePathPtr = IntPtr.Zero;
        IntPtr fileInfoPtr = IntPtr.Zero;
        try
        {
            filePathPtr = Marshal.StringToCoTaskMemUni(filePath);
            var fileInfo = new WINTRUST_FILE_INFO
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
                pcwszFilePath = filePathPtr,
                hFile = IntPtr.Zero,
                pgKnownSubject = IntPtr.Zero
            };
            fileInfoPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WINTRUST_FILE_INFO>());
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, false);

            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = 2,             // WTD_UI_NONE
                fdwRevocationChecks = 0,    // WTD_REVOKE_NONE (offline-safe chain verification)
                dwUnionChoice = 1,          // WTD_CHOICE_FILE
                pUnion = fileInfoPtr,
                dwStateAction = 1,          // WTD_STATEACTION_VERIFY
                dwProvFlags = 0x00000010    // WTD_REVOCATION_CHECK_NONE
            };

            int hr = WinVerifyTrust(IntPtr.Zero, ref actionId, ref data);
            try
            {
                data.dwStateAction = 2; // WTD_STATEACTION_CLOSE
                _ = WinVerifyTrust(IntPtr.Zero, ref actionId, ref data);
            }
            catch
            {
                // Ignore state close failure.
            }

            if (hr != 0)
            {
                return (false, $"WinVerifyTrust failed (0x{hr:X8})");
            }

            if (allowedPublishers.Count > 0)
            {
#pragma warning disable SYSLIB0057 // CreateFromSignedFile extracts the Authenticode signer cert on Windows.
                using var baseCert = X509Certificate.CreateFromSignedFile(filePath);
                using var cert2 = new X509Certificate2(baseCert);
#pragma warning restore SYSLIB0057
                var signerName = cert2.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
                if (string.IsNullOrWhiteSpace(signerName) ||
                    !allowedPublishers.Any(p => string.Equals(p.Trim(), signerName.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    return (false, $"unexpected signer '{signerName ?? "unknown"}'");
                }
            }

            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (fileInfoPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(fileInfoPtr);
            if (filePathPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(filePathPtr);
        }
    }

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WINTRUST_DATA pWVTData);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public IntPtr pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pUnion;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    private static HttpClient CreateHttpClient()
    {
        var http = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        })
        {
            Timeout = TimeSpan.FromMinutes(30)
        };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("T3CodeTray", "1.0"));
        return http;
    }
}
