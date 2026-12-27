using T3CodeTray;

int passed = 0;
int failed = 0;

void RunTest(string name, Action test)
{
    try
    {
        test();
        Console.WriteLine($"[PASS] {name}");
        passed++;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[FAIL] {name}: {ex.Message}");
        failed++;
    }
}

void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

RunTest("AppConfig round-trip save/load and clamping", () =>
{
    var tempDir = Path.Combine(Path.GetTempPath(), "T3CodeTrayTest_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDir);
    try
    {
        var path = Path.Combine(tempDir, "config.json");
        var cfg = new AppConfig
        {
            StartInTray = false,
            CloseToTray = true,
            AutoRestartOnCrash = false,
            StartupHideTimeoutMs = 999999,
            CrashLoopMaxRestarts = 0,
            CustomT3ExePath = "   "
        };
        cfg.Save(path);

        var loaded = AppConfig.Load(path);
        Assert(loaded.StartInTray == false, "StartInTray mismatch");
        Assert(loaded.CloseToTray == true, "CloseToTray mismatch");
        Assert(loaded.AutoRestartOnCrash == false, "AutoRestartOnCrash mismatch");
        Assert(loaded.StartupHideTimeoutMs == 60000, "StartupHideTimeoutMs should clamp to 60000");
        Assert(loaded.CrashLoopMaxRestarts == 1, "CrashLoopMaxRestarts should clamp to 1");
        Assert(loaded.CustomT3ExePath is null, "Whitespace CustomT3ExePath should normalize to null");

        File.WriteAllText(path, "{ broken json");
        var fallback = AppConfig.Load(path);
        Assert(fallback.StartInTray && fallback.CloseToTray && fallback.AutoRestartOnCrash, "Corrupt JSON should return defaults");
    }
    finally
    {
        Directory.Delete(tempDir, recursive: true);
    }
});

RunTest("CrashBackoffTracker exponential delays, window pruning, and circuit breaker", () =>
{
    var tracker = new CrashBackoffTracker(maxRestartsInWindow: 3, windowSeconds: 60, stableResetSeconds: 60);
    var t0 = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    var d1 = tracker.RecordUnexpectedExit(t0);
    Assert(d1.Allowed && d1.Delay == TimeSpan.FromSeconds(2) && d1.RecentRestarts == 1, "Attempt 1 failed");

    var d2 = tracker.RecordUnexpectedExit(t0.AddSeconds(5));
    Assert(d2.Allowed && d2.Delay == TimeSpan.FromSeconds(3) && d2.RecentRestarts == 2, "Attempt 2 failed");

    var d3 = tracker.RecordUnexpectedExit(t0.AddSeconds(10));
    Assert(d3.Allowed && d3.Delay == TimeSpan.FromSeconds(5) && d3.RecentRestarts == 3, "Attempt 3 failed");

    var d4 = tracker.RecordUnexpectedExit(t0.AddSeconds(15));
    Assert(!d4.Allowed && tracker.IsPausedForCrashLoop, "Attempt 4 should trip crash-loop circuit breaker");

    // After sliding window passes, restarts are allowed again.
    var d5 = tracker.RecordUnexpectedExit(t0.AddSeconds(75));
    Assert(d5.Allowed && !tracker.IsPausedForCrashLoop && d5.RecentRestarts == 1, "Window expiration should re-allow restart");

    // Stable running resets history.
    tracker.NotifyStableRunning(t0.AddSeconds(150), t0.AddSeconds(75));
    var d6 = tracker.RecordUnexpectedExit(t0.AddSeconds(151));
    Assert(d6.Allowed && d6.Delay == TimeSpan.FromSeconds(2) && d6.RecentRestarts == 1, "Stable reset failed");
});

RunTest("T3Locator identifies Nightly/Stable exe and excludes uninstaller/setup", () =>
{
    var tempDir = Path.Combine(Path.GetTempPath(), "T3LocatorTest_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDir);
    try
    {
        File.WriteAllText(Path.Combine(tempDir, "Uninstall T3 Code (Nightly).exe"), "");
        Assert(T3Locator.FindT3ExecutableInDirectories([tempDir]) is null, "Should ignore uninstaller");

        var stablePath = Path.Combine(tempDir, "T3 Code.exe");
        File.WriteAllText(stablePath, "");
        Assert(string.Equals(T3Locator.FindT3ExecutableInDirectories([tempDir]), stablePath, StringComparison.OrdinalIgnoreCase), "Should find stable exe");

        var nightlyPath = Path.Combine(tempDir, "T3 Code (Nightly).exe");
        File.WriteAllText(nightlyPath, "");
        Assert(string.Equals(T3Locator.FindT3ExecutableInDirectories([tempDir]), nightlyPath, StringComparison.OrdinalIgnoreCase), "Should prefer Nightly if present");
    }
    finally
    {
        Directory.Delete(tempDir, recursive: true);
    }

    Assert(T3Locator.IsT3MainExecutablePath(@"C:\Users\u\AppData\Local\Programs\t3code\T3 Code (Nightly).exe"), "Nightly exe should match");
    Assert(T3Locator.IsT3MainExecutablePath(@"C:\Users\u\AppData\Local\Programs\t3code\T3 Code.exe"), "Stable exe should match");
    Assert(!T3Locator.IsT3MainExecutablePath(@"C:\Users\u\AppData\Local\Programs\t3code\Uninstall T3 Code (Nightly).exe"), "Uninstaller must not match");
    Assert(!T3Locator.IsT3MainExecutablePath(@"C:\Users\u\AppData\Local\t3code-updater\pending\T3 Code Setup.exe"), "Setup must not match");

    Assert(T3Locator.IsUpdaterProcessInfo("T3 Code Setup 0.1.14", @"C:\Users\u\AppData\Local\t3code-updater\pending\setup.exe"), "Updater path should match");
    Assert(T3Locator.IsUpdaterProcessInfo("elevate", @"C:\Users\u\AppData\Local\Programs\t3code\resources\elevate.exe"), "elevate.exe should match updater");
    Assert(!T3Locator.IsUpdaterProcessInfo("T3 Code (Nightly)", @"C:\Users\u\AppData\Local\Programs\t3code\T3 Code (Nightly).exe"), "Main app must not match updater");
});

RunTest("T3Locator detects actual installed T3 Code on this machine (when installed)", () =>
{
    var found = T3Locator.FindT3Executable();
    if (string.IsNullOrWhiteSpace(found))
    {
        Console.WriteLine("    (skipped: T3 Code not installed on this machine)");
        return;
    }
    Assert(File.Exists(found), $"Detected T3 Code path should exist: {found}");
});

RunTest("MakeScreenPointLParam handles positive and negative multi-monitor coordinates", () =>
{
    var pos = NativeMethods.MakeScreenPointLParam(1900, 20);
    int posVal = pos.ToInt32();
    short px = unchecked((short)(posVal & 0xFFFF));
    short py = unchecked((short)((posVal >> 16) & 0xFFFF));
    Assert(px == 1900 && py == 20, $"Positive coord unpack mismatch: ({px},{py})");

    var neg = NativeMethods.MakeScreenPointLParam(-120, -10);
    int negVal = neg.ToInt32();
    short nx = unchecked((short)(negVal & 0xFFFF));
    short ny = unchecked((short)((negVal >> 16) & 0xFFFF));
    Assert(nx == -120 && ny == -10, $"Negative coord unpack mismatch: ({nx},{ny})");
});

RunTest("CloseInterceptor top-right candidate zone respects DPI scaling", () =>
{
    // 100% DPI (96), window 100..1100 x 100..800
    Assert(CloseInterceptor.IsInTopRightCloseCandidateZone(1080, 120, 100, 100, 1100, 800, 96), "Top-right X should be inside candidate zone");
    Assert(!CloseInterceptor.IsInTopRightCloseCandidateZone(500, 400, 100, 100, 1100, 800, 96), "Center click must be outside candidate zone");
    Assert(!CloseInterceptor.IsInTopRightCloseCandidateZone(1080, 300, 100, 100, 1100, 800, 96), "Lower right must be outside candidate zone");

    // 200% DPI (192), candidate height scales to 160px
    Assert(CloseInterceptor.IsInTopRightCloseCandidateZone(1050, 210, 100, 100, 1100, 800, 192), "200% DPI close button should be inside scaled zone");
    Assert(!CloseInterceptor.IsInTopRightCloseCandidateZone(1050, 210, 100, 100, 1100, 800, 96), "100% DPI should reject y=+110");
});

RunTest("AppUninstaller self-cleanup command properly quotes paths with spaces", () =>
{
    var args = AppUninstaller.BuildSelfCleanupCmdArguments(@"C:\Users\My User\AppData\Local\T3CodeTray");
    Assert(args.Contains("rmdir /s /q \"C:\\Users\\My User\\AppData\\Local\\T3CodeTray\""), $"Unexpected cleanup args: {args}");
});

RunTest("NativePopupMenuHost creates and disposes Win32 window handle cleanly", () =>
{
    using var host = new NativePopupMenuHost();
    Assert(host.Handle != IntPtr.Zero, "Expected non-zero Win32 menu host handle");
});

string NewTempDir(string prefix)
{
    var dir = Path.Combine(Path.GetTempPath(), prefix + "_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    return dir;
}

void TryDeleteDir(string dir)
{
    try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
}

RunTest("AppConfig new fields: defaults, clamping, backward compatibility", () =>
{
    var dir = NewTempDir("T3CfgNew");
    try
    {
        var path = Path.Combine(dir, "config.json");
        // Old config.json written by the previous version (no new fields).
        File.WriteAllText(path, "{ \"StartInTray\": false, \"CloseToTray\": true, \"AutoRestartOnCrash\": true }");
        var old = AppConfig.Load(path);
        Assert(!old.StartInTray, "Old field should load");
        Assert(old.AutoUpdateT3Code && old.AutoResumeInterruptedAgents && old.AutoUpdateAiClis, "New toggles default to true");
        Assert(old.T3UpdateCheckIntervalMinutes == 60 && old.IdleGraceSecondsBeforeUpdate == 30 && old.AiCliUpdateIntervalHours == 6, "New numeric defaults");
        Assert(old.ForegroundUserIdleSeconds == 180 && old.RecentFocusGraceSeconds == 60, "User activity guard defaults");
        Assert(old.AiCliTargets.SequenceEqual(new[] { "claude", "codex", "agy", "grok" }), $"Default targets: {string.Join(",", old.AiCliTargets)}");
        Assert(old.CustomT3HomeDir is null, "CustomT3HomeDir default null");
        Assert(old.ResolveT3HomeDir().EndsWith(".t3", StringComparison.OrdinalIgnoreCase), "Default T3 home ends with .t3");

        var cfg = new AppConfig
        {
            AutoUpdateT3Code = false,
            T3UpdateCheckIntervalMinutes = 1,
            IdleGraceSecondsBeforeUpdate = 9999,
            ForegroundUserIdleSeconds = 5,
            RecentFocusGraceSeconds = 9999,
            AiCliUpdateIntervalHours = 0,
            AiCliTargets = ["claude", " Claude ", "", "grok"],
            CustomT3HomeDir = "  "
        };
        cfg.Save(path);
        var loaded = AppConfig.Load(path);
        Assert(!loaded.AutoUpdateT3Code, "AutoUpdateT3Code round-trip");
        Assert(loaded.T3UpdateCheckIntervalMinutes == 10, "Interval clamps to 10");
        Assert(loaded.IdleGraceSecondsBeforeUpdate == 600, "Grace clamps to 600");
        Assert(loaded.ForegroundUserIdleSeconds == 30, "ForegroundUserIdleSeconds clamps to 30");
        Assert(loaded.RecentFocusGraceSeconds == 600, "RecentFocusGraceSeconds clamps to 600");
        Assert(loaded.AiCliUpdateIntervalHours == 1, "AI CLI interval clamps to 1");
        Assert(loaded.AiCliTargets.SequenceEqual(new[] { "claude", "grok" }), $"Targets normalized: {string.Join(",", loaded.AiCliTargets)}");
        Assert(loaded.CustomT3HomeDir is null, "Whitespace home normalizes to null");

        File.WriteAllText(path, "{ \"AiCliTargets\": [\"codex\"], \"T3UpdateCheckIntervalMinutes\": 5000, \"CustomT3HomeDir\": \"D:\\\\t3\" }");
        var custom = AppConfig.Load(path);
        Assert(custom.AiCliTargets.SequenceEqual(new[] { "codex" }), "JSON targets replace defaults");
        Assert(custom.T3UpdateCheckIntervalMinutes == 1440, "Interval clamps to 1440");
        Assert(custom.ResolveT3HomeDir() == @"D:\t3", "Custom home resolves");

        // Legacy IdleGraceSecondsBeforeUpdate=15 upgrades to minimum safe 30s.
        File.WriteAllText(path, "{ \"IdleGraceSecondsBeforeUpdate\": 15 }");
        Assert(AppConfig.Load(path).IdleGraceSecondsBeforeUpdate == 30, "Legacy 15s grace clamps to 30s");

        File.WriteAllText(path, "{ \"AiCliTargets\": null }");
        Assert(AppConfig.Load(path).AiCliTargets.Count == 0, "Null targets normalize to empty list");
    }
    finally
    {
        TryDeleteDir(dir);
    }
});

RunTest("T3VersionComparer handles stable, nightly, equal and prerelease ordering", () =>
{
    Assert(T3VersionComparer.IsNewer("0.1.14-nightly.20261201.5530", "0.1.13-nightly.20261125.5258"), "Newer nightly core");
    Assert(T3VersionComparer.IsNewer("0.1.14", "0.1.14-nightly.20261201.5530"), "Stable > nightly of same core");
    Assert(!T3VersionComparer.IsNewer("0.1.14-nightly.20261201.5530", "0.1.14"), "Nightly < stable");
    Assert(T3VersionComparer.IsNewer("0.1.14-nightly.20261204.5706", "0.1.14-nightly.20261201.5530"), "Later nightly date");
    Assert(T3VersionComparer.IsNewer("0.1.14-nightly.20261204.5706", "0.1.14-nightly.20261204.5690"), "Later nightly build number");
    Assert(!T3VersionComparer.IsNewer("0.1.14-nightly.20261201.5530", "0.1.14-nightly.20261201.5530"), "Equal not newer");
    Assert(T3VersionComparer.Compare("v0.1.14", "0.1.14") == 0, "Leading v ignored");
    Assert(T3VersionComparer.IsNewer("0.1.10", "0.1.9"), "Numeric not lexical");
    Assert(T3VersionComparer.IsNewer("0.2.0-alpha", "0.1.99"), "Core wins over prerelease");
    Assert(T3VersionComparer.IsNewer("1.0.0-rc.1", "1.0.0-beta.11"), "rc > beta (lexical identifiers)");
    Assert(T3VersionComparer.IsNewer("1.0.0-beta.11", "1.0.0-beta.2"), "Numeric identifiers compared numerically");
    Assert(T3VersionComparer.IsNewer("0.1.13", null), "Anything > unknown");
    Assert(!T3VersionComparer.IsNewer("garbage", "0.1.0"), "Garbage never newer");
    Assert(T3VersionComparer.Compare("0.1.13.0", "0.1.13") == 0, "4-part ProductVersion equals 3-part");
});

RunTest("T3UpdateManager parses nightly.yml (files list) and legacy latest.yml (path/sha512)", () =>
{
    const string nightly =
        "version: '0.1.14-nightly.20261204.5706'\n" +
        "files:\n" +
        "  - url: T3-Code-0.1.14-nightly.20261204.5706-x64.exe\n" +
        "    sha512: X64HASH==\n" +
        "    size: 396025008\n" +
        "  - url: T3-Code-0.1.14-nightly.20261204.5706-arm64.exe\n" +
        "    sha512: ARMHASH==\n" +
        "    size: 370294072\n" +
        "releaseDate: '2026-12-04T10:19:56.666Z'\n";
    var x64 = T3UpdateManager.ParseUpdateYaml(nightly, System.Runtime.InteropServices.Architecture.X64);
    Assert(x64 is not null && x64.Version == "0.1.14-nightly.20261204.5706", "nightly version");
    Assert(x64!.Path == "T3-Code-0.1.14-nightly.20261204.5706-x64.exe" && x64.Sha512 == "X64HASH==", $"x64 selection: {x64.Path}");
    Assert(x64.Files.Count == 2 && x64.Files[0].Size == 396025008, "files parsed");
    var arm = T3UpdateManager.ParseUpdateYaml(nightly, System.Runtime.InteropServices.Architecture.Arm64);
    Assert(arm!.Path.EndsWith("-arm64.exe") && arm.Sha512 == "ARMHASH==", "arm64 selection");

    const string latest =
        "version: 0.1.14\r\n" +
        "files:\r\n" +
        "  - url: T3-Code-Setup-0.1.14.exe\r\n" +
        "    sha512: \"FILEHASH==\"\r\n" +
        "path: T3-Code-Setup-0.1.14.exe\r\n" +
        "sha512: TOPHASH==\r\n";
    var stable = T3UpdateManager.ParseUpdateYaml(latest);
    Assert(stable!.Version == "0.1.14" && stable.Path == "T3-Code-Setup-0.1.14.exe" && stable.Sha512 == "TOPHASH==", "legacy path/sha512 preferred");

    Assert(T3UpdateManager.ParseUpdateYaml("files:\n  - url: a.exe\n") is null, "missing version -> null");

    var info = T3UpdateManager.ParseUpdateInfoJson("{\"fileName\":\"T3-Code-0.1.14-nightly.20261201.5530-x64.exe\",\"sha512\":\"abc==\",\"isAdminRightsRequired\":false}");
    Assert(info is not null && info.FileName.StartsWith("T3-Code") && info.Sha512 == "abc==" && !info.IsAdminRightsRequired, "update-info.json parse");
    Assert(T3UpdateManager.ParseUpdateInfoJson("{ broken") is null, "broken update-info -> null");
    Assert(T3UpdateManager.ParseUpdateInfoJson("{\"fileName\":\"x.exe\"}") is null, "missing sha -> null");

    Assert(T3UpdateManager.ParseVersionFromInstallerName("T3-Code-0.1.14-nightly.20261201.5530-x64.exe") == "0.1.14-nightly.20261201.5530", "installer name version (nightly)");
    Assert(T3UpdateManager.ParseVersionFromInstallerName(@"C:\x\T3-Code-Setup-0.1.14.exe") == "0.1.14", "installer name version (stable)");
    Assert(T3UpdateManager.ParseVersionFromInstallerName("random.exe") is null, "no version");

    Assert(T3UpdateManager.NormalizeChannel("Nightly") == "nightly" && T3UpdateManager.NormalizeChannel("stable") == "latest", "channel normalize");
    var simple = T3UpdateManager.ParseSimpleYaml("owner: pingdotgg\nrepo: t3code\nchannel: nightly\npublisherName:\n  - T3 Tools Inc\n");
    Assert(simple["owner"] == "pingdotgg" && simple["channel"] == "nightly" && !simple.ContainsKey("publisherName"), "app-update.yml parse");
    var pubs = T3UpdateManager.ParsePublisherNames("owner: pingdotgg\npublisherName:\n  - T3 Tools Inc\n  - 'Other Org'\nchannel: nightly\n");
    Assert(pubs.SequenceEqual(new[] { "T3 Tools Inc", "Other Org" }), $"publisherName parse: {string.Join(",", pubs)}");
});

RunTest("T3UpdateManager SHA-512 verification and pending update reuse", () =>
{
    var dir = NewTempDir("T3UpdPending");
    try
    {
        var home = Path.Combine(dir, "home");
        Directory.CreateDirectory(Path.Combine(home, "userdata"));
        File.WriteAllText(Path.Combine(home, "userdata", "desktop-last-started-version"), "0.1.13-nightly.20261125.5258\n");
        var pending = Path.Combine(dir, "pending");
        Directory.CreateDirectory(pending);

        var exeName = "T3-Code-0.1.14-nightly.20261201.5530-x64.exe";
        var exePath = Path.Combine(pending, exeName);
        File.WriteAllBytes(exePath, System.Text.Encoding.UTF8.GetBytes("fake installer payload"));
        var hash = Convert.ToBase64String(System.Security.Cryptography.SHA512.HashData(File.ReadAllBytes(exePath)));
        Assert(T3UpdateManager.ComputeSha512Base64(exePath) == hash, "SHA-512 base64 matches");
        Assert(T3UpdateManager.VerifySha512(exePath, hash), "verify ok");
        Assert(!T3UpdateManager.VerifySha512(exePath, "AAAA"), "verify mismatch");
        Assert(!T3UpdateManager.VerifySha512(Path.Combine(pending, "missing.exe"), hash), "verify missing file");

        var cfg = new AppConfig { CustomT3HomeDir = home };
        var mgr = new T3UpdateManager(cfg, null, Path.Combine(dir, "downloads"), pending, Path.Combine(dir, "install"));
        var current = mgr.GetInstalledVersion(null);
        Assert(current == "0.1.13-nightly.20261125.5258", $"installed version from desktop-last-started-version: {current}");

        File.WriteAllText(Path.Combine(pending, "update-info.json"),
            $"{{\"fileName\":\"{exeName}\",\"sha512\":\"{hash}\",\"isAdminRightsRequired\":false}}");
        var ready = mgr.TryFindPendingUpdate(current);
        Assert(ready is not null && ready.Version == "0.1.14-nightly.20261201.5530" && ready.InstallerPath == exePath, "pending update reused");

        Assert(mgr.TryFindPendingUpdate("0.1.14-nightly.20261201.5530") is null, "not newer -> ignored");
        Assert(mgr.TryFindPendingUpdate("0.1.14") is null, "stable already installed -> ignored");

        File.WriteAllText(Path.Combine(pending, "update-info.json"),
            $"{{\"fileName\":\"{exeName}\",\"sha512\":\"WRONG==\",\"isAdminRightsRequired\":false}}");
        Assert(mgr.TryFindPendingUpdate(current) is null, "hash mismatch -> ignored");

        File.WriteAllText(Path.Combine(pending, "update-info.json"),
            $"{{\"fileName\":\"{exeName}\",\"sha512\":\"{hash}\",\"isAdminRightsRequired\":true}}");
        Assert(mgr.TryFindPendingUpdate(current) is null, "admin-required installer -> ignored");

        // Tampered file after caching: the cache keys on length + write time, so a rewrite is re-hashed.
        File.WriteAllBytes(exePath, System.Text.Encoding.UTF8.GetBytes("tampered installer payload!!"));
        Assert(!T3UpdateManager.VerifySha512(exePath, hash), "rewritten file is re-hashed");

        var installArgs = T3UpdateManager.BuildInstallerArguments();
        Assert(installArgs.Contains("/S"), "installer runs silently with /S");

        // M5: Authenticode signature check rejects unsigned/fake installers and accepts real signed T3 Code exe if present.
        var unsignedCheck = T3UpdateManager.VerifyAuthenticodeSignature(exePath, ["T3 Tools Inc"]);
        Assert(!unsignedCheck.Valid, "unsigned fake installer must fail Authenticode verification");
        var realT3Exe = T3Locator.FindT3Executable();
        if (!string.IsNullOrWhiteSpace(realT3Exe) && File.Exists(realT3Exe))
        {
            var signedCheck = T3UpdateManager.VerifyAuthenticodeSignature(realT3Exe, ["T3 Tools Inc"]);
            Assert(signedCheck.Valid, $"official T3 Code exe should pass Authenticode verification: {signedCheck.Error}");
            var wrongPub = T3UpdateManager.VerifyAuthenticodeSignature(realT3Exe, ["Untrusted Publisher"]);
            Assert(!wrongPub.Valid, "unexpected publisher must fail Authenticode verification");
        }
    }
    finally
    {
        TryDeleteDir(dir);
    }
});

RunTest("T3UpdateManager idle grace gating, no pre-arming, user guard, and exe version precedence", () =>
{
    var dir = NewTempDir("T3UpdIdle");
    try
    {
        var home = Path.Combine(dir, "home");
        Directory.CreateDirectory(Path.Combine(home, "userdata"));
        File.WriteAllText(Path.Combine(home, "userdata", "desktop-last-started-version"), "0.1.1-nightly.20200101.1\n");

        var pending = Path.Combine(dir, "pending");
        Directory.CreateDirectory(pending);
        var exeName = "T3-Code-0.1.99-nightly.20261231.9999-x64.exe";
        var installerPath = Path.Combine(pending, exeName);
        File.WriteAllBytes(installerPath, System.Text.Encoding.UTF8.GetBytes("fake installer for idle test"));
        var hash = Convert.ToBase64String(System.Security.Cryptography.SHA512.HashData(File.ReadAllBytes(installerPath)));
        File.WriteAllText(Path.Combine(pending, "update-info.json"),
            $"{{\"fileName\":\"{exeName}\",\"sha512\":\"{hash}\",\"isAdminRightsRequired\":false}}");

        var mgr = new T3UpdateManager(new AppConfig { CustomT3HomeDir = home }, null, Path.Combine(dir, "dl"), pending, Path.Combine(dir, "install"));

        // Real exe FileVersion must win over a stale desktop-last-started-version file.
        var realExe = T3Locator.FindT3Executable();
        if (!string.IsNullOrWhiteSpace(realExe) && File.Exists(realExe))
        {
            var exeVer = T3UpdateManager.GetExeVersion(realExe);
            if (exeVer is not null)
            {
                var installed = mgr.GetInstalledVersion(realExe);
                Assert(installed == exeVer, $"Expected exe version {exeVer} to beat stale desktop-last-started-version, got {installed}");
            }
        }

        var idle = new ActiveWorkSnapshot(true, 0, 0, 0, 0, Array.Empty<string>());
        var busy = new ActiveWorkSnapshot(true, 1, 0, 1, 0, new[] { "t1" });
        var unknown = ActiveWorkSnapshot.Unknown("busy");
        var t0 = new DateTimeOffset(2026, 12, 27, 0, 0, 0, TimeSpan.Zero);
        var grace = TimeSpan.FromSeconds(30);

        Assert(unknown.HasActiveWork && !unknown.IsConfirmedIdle, "unknown snapshot is treated as busy");
        Assert(busy.HasActiveWork && !idle.HasActiveWork && idle.IsConfirmedIdle, "snapshot flags");
        Assert(mgr.State == T3UpdateState.Idle && mgr.Ready is null, "initial state");

        // Pre-arming regression: being idle BEFORE an update is ready must NOT allow immediate apply once ready.
        Assert(!mgr.ObserveIdleAndShouldApply(idle, t0, grace), "no ready update -> never apply");
        Assert(!mgr.ObserveIdleAndShouldApply(idle, t0.AddMinutes(5), grace), "still no ready update");

        var adopted = mgr.TryAdoptPendingUpdate(null);
        Assert(adopted is not null && mgr.State == T3UpdateState.ReadyWaitingForIdle, "pending update adopted");

        // First observation after becoming ready starts the clock and must return false.
        var tReady = t0.AddMinutes(5).AddSeconds(1);
        Assert(!mgr.ObserveIdleAndShouldApply(idle, tReady, grace, userSafeToAutoUpdate: true), "must wait full grace after ready");
        Assert(!mgr.ObserveIdleAndShouldApply(idle, tReady.AddSeconds(29), grace, userSafeToAutoUpdate: true), "29s < 30s grace");

        // User starts voice recording or typing -> resets grace clock completely.
        Assert(!mgr.ObserveIdleAndShouldApply(idle, tReady.AddSeconds(30), grace, userSafeToAutoUpdate: false), "user activity blocks apply");
        Assert(!mgr.ObserveIdleAndShouldApply(idle, tReady.AddSeconds(35), grace, userSafeToAutoUpdate: true), "restart grace after user activity clears");
        Assert(!mgr.ObserveIdleAndShouldApply(idle, tReady.AddSeconds(64), grace, userSafeToAutoUpdate: true), "29s after user cleared -> still waiting");

        // Agent starts working -> resets grace clock again.
        Assert(!mgr.ObserveIdleAndShouldApply(busy, tReady.AddSeconds(65), grace, userSafeToAutoUpdate: true), "active agent blocks apply");
        Assert(!mgr.ObserveIdleAndShouldApply(idle, tReady.AddSeconds(70), grace, userSafeToAutoUpdate: true), "first idle tick after agent finishes");

        // Backward clock jump must reset grace instead of firing early.
        Assert(!mgr.ObserveIdleAndShouldApply(idle, tReady.AddSeconds(68), grace, userSafeToAutoUpdate: true), "backward clock jump resets grace");
        Assert(!mgr.ObserveIdleAndShouldApply(idle, tReady.AddSeconds(97), grace, userSafeToAutoUpdate: true), "29s after reset -> still waiting");
        Assert(mgr.ObserveIdleAndShouldApply(idle, tReady.AddSeconds(98), grace, userSafeToAutoUpdate: true), "full 30s continuous idle + user safe -> apply");

        // M3: Failed auto-apply suppresses repeated automatic retries of the exact same version.
        mgr.MarkApplying();
        mgr.MarkApplyFinished(success: false, error: "installer failed", blockAutoRetryForVersion: true);
        Assert(mgr.AutoApplyFailedVersion == adopted!.Version, "failed version recorded");
        Assert(!mgr.ObserveIdleAndShouldApply(idle, tReady.AddMinutes(5), grace, userSafeToAutoUpdate: true), "failed version must not auto-retry (t0)");
        Assert(!mgr.ObserveIdleAndShouldApply(idle, tReady.AddMinutes(6), grace, userSafeToAutoUpdate: true), "failed version must not auto-retry (t0+60s)");

        // Adopting a newer version clears the failed-version block.
        var newerName = "T3-Code-0.2.0-nightly.20261231.9999-x64.exe";
        var newerPath = Path.Combine(pending, newerName);
        File.WriteAllBytes(newerPath, System.Text.Encoding.UTF8.GetBytes("newer fake installer"));
        var newerHash = Convert.ToBase64String(System.Security.Cryptography.SHA512.HashData(File.ReadAllBytes(newerPath)));
        File.WriteAllText(Path.Combine(pending, "update-info.json"),
            $"{{\"fileName\":\"{newerName}\",\"sha512\":\"{newerHash}\",\"isAdminRightsRequired\":false}}");
        var newerAdopted = mgr.TryAdoptPendingUpdate(null);
        Assert(newerAdopted is not null && newerAdopted.Version == "0.2.0-nightly.20261231.9999" && mgr.AutoApplyFailedVersion is null, "newer version clears failed block");
        Assert(!mgr.ObserveIdleAndShouldApply(idle, tReady.AddMinutes(10), grace, userSafeToAutoUpdate: true), "newer version starts fresh grace");
        Assert(mgr.ObserveIdleAndShouldApply(idle, tReady.AddMinutes(10).AddSeconds(30), grace, userSafeToAutoUpdate: true), "newer version applies after grace");
    }
    finally
    {
        TryDeleteDir(dir);
    }
});

RunTest("UserActivityMonitor decision matrix: voice recording, external dictation, post-rec cooldown, foreground, tray hidden, tick wrap", () =>
{
    var fgGrace = TimeSpan.FromSeconds(180);
    var recentGrace = TimeSpan.FromSeconds(60);
    var t0 = new DateTimeOffset(2026, 12, 27, 1, 0, 0, TimeSpan.Zero);

    // Voice recording ALWAYS blocks, even if T3 is hidden in tray and user hasn't touched mouse for hours.
    var recordingHidden = new UserActivitySnapshot(
        IsT3CapturingAudio: true, IsT3Foreground: false, HasVisibleT3Window: false,
        SystemIdleDuration: TimeSpan.FromHours(5), LastT3ForegroundAt: DateTimeOffset.MinValue, ObservedAt: t0);
    Assert(recordingHidden.GetAutoUpdateBlockReason(fgGrace, recentGrace) == AutoUpdateBlockReason.VoiceRecording, "voice recording must block when hidden");
    Assert(!recordingHidden.IsSafeToAutoUpdate(fgGrace, recentGrace), "voice recording is never safe");

    // H2: External dictation app (e.g. Win+H / Aqua Voice) capturing mic while T3 is foreground blocks even past 180s idle.
    var externalDictationFg = new UserActivitySnapshot(
        IsT3CapturingAudio: false, IsT3Foreground: true, HasVisibleT3Window: true,
        SystemIdleDuration: TimeSpan.FromMinutes(10), LastT3ForegroundAt: t0, ObservedAt: t0,
        IsAnyAppCapturingAudio: true);
    Assert(externalDictationFg.GetAutoUpdateBlockReason(fgGrace, recentGrace) == AutoUpdateBlockReason.VoiceRecording, "external mic while T3 foreground must block");

    // External mic app in background (e.g. Discord) when T3 is NOT foreground must NOT permanently wedge auto-update.
    var externalMicBg = externalDictationFg with { IsT3Foreground = false, LastT3ForegroundAt = t0.AddMinutes(-10) };
    Assert(externalMicBg.GetAutoUpdateBlockReason(fgGrace, recentGrace) == AutoUpdateBlockReason.None, "background external mic must not block unfocused T3");

    // M5: Post-recording cooldown protects transcription/upload even after hiding to tray.
    var postRecordingCooldown = new UserActivitySnapshot(
        IsT3CapturingAudio: false, IsT3Foreground: false, HasVisibleT3Window: false,
        SystemIdleDuration: TimeSpan.FromMinutes(10), LastT3ForegroundAt: DateTimeOffset.MinValue, ObservedAt: t0,
        LastAudioCaptureAt: t0.AddSeconds(-20));
    Assert(postRecordingCooldown.GetAutoUpdateBlockReason(fgGrace, recentGrace) == AutoUpdateBlockReason.VoiceRecording, "post-recording cooldown must block for recentFocusGrace");
    var postRecordingExpired = postRecordingCooldown with { LastAudioCaptureAt = t0.AddSeconds(-61) };
    Assert(postRecordingExpired.GetAutoUpdateBlockReason(fgGrace, recentGrace) == AutoUpdateBlockReason.None, "expired post-recording cooldown clears");

    // L2: Verify exact AUDCLNT_E_SERVICE_NOT_RUNNING HRESULT constant.
    Assert(UserActivityMonitor.HResultAudioServiceNotRunning == unchecked((int)0x88890010), "AUDCLNT_E_SERVICE_NOT_RUNNING must be 0x88890010");

    // Failed audio query is fail-safe (blocks).
    var audioFail = new UserActivitySnapshot(
        IsT3CapturingAudio: false, IsT3Foreground: false, HasVisibleT3Window: false,
        SystemIdleDuration: TimeSpan.FromHours(5), LastT3ForegroundAt: DateTimeOffset.MinValue, ObservedAt: t0,
        AudioQuerySucceeded: false, AudioQueryError: "COM error");
    Assert(audioFail.GetAutoUpdateBlockReason(fgGrace, recentGrace) == AutoUpdateBlockReason.AudioQueryFailed, "audio failure must fail-safe");

    // Foreground T3 with active/recent typing or pointer input blocks for fgGrace (180s).
    var fgTyping = new UserActivitySnapshot(
        IsT3CapturingAudio: false, IsT3Foreground: true, HasVisibleT3Window: true,
        SystemIdleDuration: TimeSpan.FromSeconds(2), LastT3ForegroundAt: t0, ObservedAt: t0);
    Assert(fgTyping.GetAutoUpdateBlockReason(fgGrace, recentGrace) == AutoUpdateBlockReason.T3ForegroundActive, "foreground active input must block");

    var fgThinking = fgTyping with { SystemIdleDuration = TimeSpan.FromSeconds(179) };
    Assert(fgThinking.GetAutoUpdateBlockReason(fgGrace, recentGrace) == AutoUpdateBlockReason.T3ForegroundActive, "179s < 180s foreground grace must still block");

    var fgWalkedAway = fgTyping with { SystemIdleDuration = TimeSpan.FromSeconds(180) };
    Assert(fgWalkedAway.GetAutoUpdateBlockReason(fgGrace, recentGrace) == AutoUpdateBlockReason.None, "180s away with no mic -> safe to update");

    // Quick Alt+Tab away from a visible T3 window blocks for recentGrace (60s).
    var quickAltTab = new UserActivitySnapshot(
        IsT3CapturingAudio: false, IsT3Foreground: false, HasVisibleT3Window: true,
        SystemIdleDuration: TimeSpan.FromSeconds(3), LastT3ForegroundAt: t0.AddSeconds(-20), ObservedAt: t0);
    Assert(quickAltTab.GetAutoUpdateBlockReason(fgGrace, recentGrace) == AutoUpdateBlockReason.T3RecentlyFocused, "quick Alt+Tab must block");

    var longAltTab = quickAltTab with { LastT3ForegroundAt = t0.AddSeconds(-61) };
    Assert(longAltTab.GetAutoUpdateBlockReason(fgGrace, recentGrace) == AutoUpdateBlockReason.None, ">60s in another app -> safe");

    // Hidden to tray -> recent focus does not block (only audio capture or active agents block).
    var hiddenInTray = quickAltTab with { HasVisibleT3Window = false };
    Assert(hiddenInTray.GetAutoUpdateBlockReason(fgGrace, recentGrace) == AutoUpdateBlockReason.None, "hidden in tray without mic -> safe");

    // Backward clock jump (LastT3ForegroundAt > ObservedAt) must not wedge.
    var clockJump = quickAltTab with { LastT3ForegroundAt = t0.AddSeconds(30) };
    Assert(clockJump.GetAutoUpdateBlockReason(fgGrace, recentGrace) == AutoUpdateBlockReason.None, "future LastT3ForegroundAt must not wedge");

    // 32-bit GetTickCount wraparound handling.
    var wrapped = UserActivityMonitor.ComputeIdleDuration(currentTickCount: 100u, lastInputTickCount: uint.MaxValue - 400u);
    Assert(wrapped == TimeSpan.FromMilliseconds(501), $"Expected 501ms across uint wraparound, got {wrapped.TotalMilliseconds}ms");

    // Live WASAPI COM smoke test on a background ThreadPool thread (MTA).
    var probe = Task.Run(() => UserActivityMonitor.ProbeAudioCapture(new HashSet<uint> { (uint)Environment.ProcessId })).GetAwaiter().GetResult();
    Assert(probe.Succeeded && !probe.IsT3Capturing, $"Live WASAPI probe failed: ok={probe.Succeeded} cap={probe.IsT3Capturing} err={probe.Error}");
});

void CreateTestStateDb(string dbPath)
{
    using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath};Pooling=False");
    conn.Open();
    using var cmd = conn.CreateCommand();
    cmd.CommandText = @"
PRAGMA journal_mode=WAL;
CREATE TABLE orchestration_v2_projection_threads (thread_id TEXT PRIMARY KEY, project_id TEXT NOT NULL, title TEXT NOT NULL, deleted_at TEXT, payload_json TEXT NOT NULL);
CREATE TABLE orchestration_v2_projection_runs (run_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, ordinal INTEGER NOT NULL, status TEXT NOT NULL, requested_at TEXT NOT NULL, completed_at TEXT, payload_json TEXT NOT NULL);
CREATE TABLE orchestration_v2_projection_subagents (subagent_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, child_thread_id TEXT, status TEXT NOT NULL, completed_at TEXT, updated_at TEXT NOT NULL, payload_json TEXT NOT NULL);
CREATE TABLE orchestration_v2_projection_provider_turns (provider_turn_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, status TEXT NOT NULL, payload_json TEXT NOT NULL);
CREATE TABLE workflow_runs (run_id TEXT PRIMARY KEY, status TEXT NOT NULL, ended_at TEXT);

INSERT INTO orchestration_v2_projection_threads VALUES ('top-a','p','A',NULL,'{}');
INSERT INTO orchestration_v2_projection_threads VALUES ('top-b','p','B',NULL,'{}');
INSERT INTO orchestration_v2_projection_threads VALUES ('top-done','p','Done',NULL,'{}');
INSERT INTO orchestration_v2_projection_threads VALUES ('top-deleted','p','Deleted','2026-12-01T00:00:00Z','{}');
INSERT INTO orchestration_v2_projection_threads VALUES ('top-c','p','C',NULL,'{}');
INSERT INTO orchestration_v2_projection_threads VALUES ('thread:delegated-task:child-a','p','child a',NULL,'{""lineage"":{""parentThreadId"":""top-a""}}');
INSERT INTO orchestration_v2_projection_threads VALUES ('thread:subagent:nested-a','p','nested',NULL,'{}');
INSERT INTO orchestration_v2_projection_threads VALUES ('thread:delegated-task:orphan','p','orphan',NULL,'{}');
INSERT INTO orchestration_v2_projection_threads VALUES ('thread:delegated-task:lineage-only','p','lin',NULL,'{""lineage"":{""parentThreadId"":""top-c""}}');

INSERT INTO orchestration_v2_projection_runs VALUES ('r1','top-a',1,'completed','2026-12-05T00:00:00Z','2026-12-05T00:01:00Z','{}');
INSERT INTO orchestration_v2_projection_runs VALUES ('r2','thread:delegated-task:child-a',1,'running','2026-12-05T00:02:00Z',NULL,'{}');
INSERT INTO orchestration_v2_projection_runs VALUES ('r3','thread:subagent:nested-a',1,'running','2026-12-05T00:03:00Z',NULL,'{}');
INSERT INTO orchestration_v2_projection_subagents VALUES ('s1','top-a','thread:delegated-task:child-a','running',NULL,'2026-12-05T00:02:00Z','{}');
INSERT INTO orchestration_v2_projection_subagents VALUES ('s2','thread:delegated-task:child-a','thread:subagent:nested-a','running',NULL,'2026-12-05T00:03:00Z','{}');
INSERT INTO orchestration_v2_projection_runs VALUES ('r4','top-b',1,'running','2026-12-05T00:00:00Z',NULL,'{}');
INSERT INTO orchestration_v2_projection_provider_turns VALUES ('pt1','top-b','running','{}');
INSERT INTO orchestration_v2_projection_runs VALUES ('r5','top-done',1,'completed','2026-12-05T00:00:00Z','2026-12-05T00:05:00Z','{}');
INSERT INTO orchestration_v2_projection_runs VALUES ('r6','top-deleted',1,'running','2026-12-05T00:00:00Z',NULL,'{}');
INSERT INTO orchestration_v2_projection_runs VALUES ('r7','thread:delegated-task:orphan',1,'running','2026-12-05T00:00:00Z',NULL,'{}');
INSERT INTO orchestration_v2_projection_runs VALUES ('r8','thread:delegated-task:lineage-only',1,'queued','2026-12-05T00:00:00Z',NULL,'{}');
INSERT INTO workflow_runs VALUES ('w1','running',NULL);
INSERT INTO workflow_runs VALUES ('w2','completed','2026-12-05T00:00:00Z');
INSERT INTO workflow_runs VALUES ('w3','running','2026-12-05T00:00:00Z');
";
    cmd.ExecuteNonQuery();
}

void ExecSql(string dbPath, string sql)
{
    using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath};Pooling=False");
    conn.Open();
    using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.ExecuteNonQuery();
}

RunTest("ActiveWorkMonitor read-only snapshot maps subagent threads to top-level threads", () =>
{
    var dir = NewTempDir("T3Active");
    try
    {
        var db = Path.Combine(dir, "statev2.sqlite");
        CreateTestStateDb(db);

        // Keep a writer connection with an open transaction (like T3 Code) while we read.
        using (var writer = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db};Pooling=False"))
        {
            writer.Open();
            using var tx = writer.BeginTransaction();
            using (var w = writer.CreateCommand())
            {
                w.Transaction = tx;
                w.CommandText = "INSERT INTO workflow_runs VALUES ('w-uncommitted','running',NULL)";
                w.ExecuteNonQuery();
            }

            var snap = new ActiveWorkMonitor(db).GetSnapshot();
            Assert(snap.QuerySucceeded, $"query should succeed: {snap.Error}");
            Assert(snap.HasActiveWork, "should have active work");
            // runs: r2, r3, r4, r7, r8 (r6 is on a deleted thread)
            Assert(snap.ActiveRunCount == 5, $"ActiveRunCount={snap.ActiveRunCount}");
            Assert(snap.ActiveSubagentCount == 2, $"ActiveSubagentCount={snap.ActiveSubagentCount}");
            Assert(snap.ActiveTurnCount == 1, $"ActiveTurnCount={snap.ActiveTurnCount}");
            Assert(snap.ActiveWorkflowCount == 1, $"ActiveWorkflowCount={snap.ActiveWorkflowCount} (uncommitted rows must be invisible)");
            var ids = snap.ActiveTopLevelThreadIds.OrderBy(x => x).ToList();
            Assert(ids.SequenceEqual(new[] { "top-a", "top-b", "top-c" }), $"Top-level ids: {string.Join(",", ids)}");
            Assert(!ids.Any(i => i.StartsWith("thread:")), "child threads must not be reported");
            tx.Rollback();
        }

        ExecSql(db, "UPDATE orchestration_v2_projection_runs SET status='completed'; UPDATE orchestration_v2_projection_subagents SET status='completed'; UPDATE orchestration_v2_projection_provider_turns SET status='completed'; UPDATE workflow_runs SET status='completed', ended_at='x';");
        var idle = new ActiveWorkMonitor(db).GetSnapshot();
        Assert(idle.QuerySucceeded && !idle.HasActiveWork && idle.IsConfirmedIdle && idle.ActiveTopLevelThreadIds.Count == 0, "should be idle");

        // Connections must be closed immediately (Pooling=False): the DB file can be deleted right away.
        File.Delete(db);
        foreach (var side in new[] { db + "-wal", db + "-shm" })
        {
            if (File.Exists(side)) File.Delete(side);
        }
        Assert(!File.Exists(db), "DB file should be deletable (no lingering handle)");

        var missing = new ActiveWorkMonitor(db).GetSnapshot();
        Assert(!missing.QuerySucceeded && missing.HasActiveWork && !missing.IsConfirmedIdle, "missing DB must be treated as unknown/busy");
        Assert(!File.Exists(db), "read-only monitor must never create the DB");

        File.WriteAllText(db, "this is not a sqlite database");
        var corrupt = new ActiveWorkMonitor(db).GetSnapshot();
        Assert(!corrupt.QuerySucceeded && corrupt.HasActiveWork, "corrupt DB must be treated as unknown/busy");
    }
    finally
    {
        TryDeleteDir(dir);
    }
});

RunTest("ActiveWorkMonitor.GetInterruptedThreadsSince only returns interrupted, non-running threads", () =>
{
    var dir = NewTempDir("T3Interrupted");
    try
    {
        var db = Path.Combine(dir, "statev2.sqlite");
        CreateTestStateDb(db);
        // top-a: child + grandchild interrupted by the restart (parent run had completed earlier).
        ExecSql(db, "UPDATE orchestration_v2_projection_runs SET status='interrupted', completed_at='2026-12-05T01:00:00Z' WHERE run_id IN ('r2','r3');" +
                    "UPDATE orchestration_v2_projection_subagents SET status='interrupted', completed_at='2026-12-05T01:00:00Z' WHERE subagent_id IN ('s1','s2');");
        // top-b keeps running (T3 Code resumed it itself) -> skip.
        // top-c: own failed run.
        ExecSql(db, "INSERT INTO orchestration_v2_projection_runs VALUES ('r9','top-c',1,'failed','2026-12-05T00:50:00Z','2026-12-05T01:00:00Z','{}');" +
                    "UPDATE orchestration_v2_projection_runs SET status='completed', completed_at='2026-12-05T00:40:00Z' WHERE run_id='r8';");
        // top-old: interrupted long before the snapshot -> skip.
        ExecSql(db, "INSERT INTO orchestration_v2_projection_threads VALUES ('top-old','p','Old',NULL,'{}');" +
                    "INSERT INTO orchestration_v2_projection_runs VALUES ('r10','top-old',1,'interrupted','2026-11-01T00:00:00Z','2026-11-01T00:10:00Z','{}');");

        var monitor = new ActiveWorkMonitor(db);
        var since = DateTimeOffset.Parse("2026-12-05T00:30:00Z");
        var result = monitor.GetInterruptedThreadsSince(new[] { "top-a", "top-b", "top-c", "top-done", "top-old", "top-deleted", "unknown" }, since);
        Assert(result is not null, "query should succeed");
        var sorted = result!.OrderBy(x => x).ToList();
        Assert(sorted.SequenceEqual(new[] { "top-a", "top-c" }), $"Interrupted: {string.Join(",", sorted)}");

        var all = monitor.GetInterruptedThreadsSince(new[] { "top-old" });
        Assert(all is not null && all.Count == 1, "without since, old interrupted thread qualifies");

        Assert(new ActiveWorkMonitor(Path.Combine(dir, "nope.sqlite")).GetInterruptedThreadsSince(new[] { "x" }) is null, "missing DB -> null");
        Assert(monitor.GetInterruptedThreadsSince(Array.Empty<string>())!.Count == 0, "no candidates -> empty");
    }
    finally
    {
        TryDeleteDir(dir);
    }
});

RunTest("ActiveWorkMonitor fail-safe terminal denylist and extended v2 active tables", () =>
{
    var dir = NewTempDir("T3ActiveExt");
    try
    {
        var db = Path.Combine(dir, "statev2.sqlite");
        CreateTestStateDb(db);
        // Clear all initial active rows first.
        ExecSql(db, "UPDATE orchestration_v2_projection_runs SET status='completed'; UPDATE orchestration_v2_projection_subagents SET status='idle'; UPDATE orchestration_v2_projection_provider_turns SET status='completed'; UPDATE workflow_runs SET status='completed', ended_at='x';");
        // Create extended v2 tables.
        ExecSql(db, @"
CREATE TABLE orchestration_v2_projection_run_attempts (attempt_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, status TEXT NOT NULL);
CREATE TABLE orchestration_v2_projection_provider_threads (provider_thread_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, status TEXT NOT NULL);
CREATE TABLE orchestration_v2_projection_runtime_requests (runtime_request_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, status TEXT NOT NULL, resolved_at TEXT);
CREATE TABLE orchestration_v2_thread_launch_workflows (command_id TEXT PRIMARY KEY, thread_id TEXT, status TEXT NOT NULL);
CREATE TABLE orchestration_v2_effect_outbox (effect_id TEXT PRIMARY KEY, thread_id TEXT, status TEXT NOT NULL);
CREATE TABLE workflow_steps (run_id TEXT NOT NULL, name TEXT NOT NULL, status TEXT NOT NULL, ended_at TEXT);
CREATE TABLE projection_thread_sessions (thread_id TEXT PRIMARY KEY, status TEXT NOT NULL);
CREATE TABLE projection_threads (thread_id TEXT PRIMARY KEY, deleted_at TEXT, pending_approval_count INTEGER NOT NULL DEFAULT 0, pending_user_input_count INTEGER NOT NULL DEFAULT 0);
");

        var monitor = new ActiveWorkMonitor(db);
        Assert(monitor.GetSnapshot().IsConfirmedIdle, "extended schema starts idle");

        // 1. Unknown future active run status (e.g. waiting_for_children) and unjoined thread row (LEFT JOIN).
        ExecSql(db, "INSERT INTO orchestration_v2_projection_runs VALUES ('r-future','brand-new-thread',1,'waiting_for_children','2026-12-27T00:00:00Z',NULL,'{}');");
        var s1 = monitor.GetSnapshot();
        Assert(s1.HasActiveWork && s1.ActiveRunCount == 1 && s1.ActiveTopLevelThreadIds.Contains("brand-new-thread"), "future status + unjoined thread must be busy");
        ExecSql(db, "UPDATE orchestration_v2_projection_runs SET status='completed' WHERE run_id='r-future';");
        Assert(monitor.GetSnapshot().IsConfirmedIdle, "cleared after r-future completed");

        // 2. Active provider_threads ('active') even when runs/turns are momentarily 0.
        ExecSql(db, "INSERT INTO orchestration_v2_projection_provider_threads VALUES ('pt-1','top-a','active');");
        var s2 = monitor.GetSnapshot();
        Assert(s2.HasActiveWork && s2.ActiveAuxWorkCount == 1 && s2.ActiveTopLevelThreadIds.Contains("top-a"), "active provider_thread must block");
        ExecSql(db, "UPDATE orchestration_v2_projection_provider_threads SET status='idle' WHERE provider_thread_id='pt-1';");
        Assert(monitor.GetSnapshot().IsConfirmedIdle, "idle provider_thread clears");

        // 3. Pending runtime_request (approval / question waiting on user).
        ExecSql(db, "INSERT INTO orchestration_v2_projection_runtime_requests VALUES ('rr-1','top-a','pending',NULL);");
        Assert(monitor.GetSnapshot().HasActiveWork, "pending runtime request must block");
        ExecSql(db, "UPDATE orchestration_v2_projection_runtime_requests SET status='resolved', resolved_at='2026-12-27T00:01:00Z' WHERE runtime_request_id='rr-1';");
        Assert(monitor.GetSnapshot().IsConfirmedIdle, "resolved runtime request clears");

        // 4. Active run_attempt.
        ExecSql(db, "INSERT INTO orchestration_v2_projection_run_attempts VALUES ('ra-1','top-b','running');");
        Assert(monitor.GetSnapshot().HasActiveWork, "running run_attempt must block");
        ExecSql(db, "UPDATE orchestration_v2_projection_run_attempts SET status='completed' WHERE attempt_id='ra-1';");

        // 5. Pending effect outbox (failed outbox must NOT wedge).
        ExecSql(db, "INSERT INTO orchestration_v2_effect_outbox VALUES ('e-1','top-a','pending');");
        Assert(monitor.GetSnapshot().HasActiveWork, "pending outbox must block");
        ExecSql(db, "UPDATE orchestration_v2_effect_outbox SET status='failed' WHERE effect_id='e-1';");
        Assert(monitor.GetSnapshot().IsConfirmedIdle, "failed outbox must not wedge idle");

        // 6. Active workflow_steps.
        ExecSql(db, "INSERT INTO workflow_steps VALUES ('w-1','step1','running',NULL);");
        Assert(monitor.GetSnapshot().HasActiveWork, "active workflow_step must block");
        ExecSql(db, "UPDATE workflow_steps SET status='completed', ended_at='2026-12-27T00:02:00Z' WHERE run_id='w-1';");

        // 7. Pending approval in projection_threads.
        ExecSql(db, "INSERT INTO projection_threads VALUES ('top-a',NULL,1,0);");
        Assert(monitor.GetSnapshot().HasActiveWork, "pending_approval_count > 0 must block");
        ExecSql(db, "UPDATE projection_threads SET pending_approval_count=0 WHERE thread_id='top-a';");
        Assert(monitor.GetSnapshot().IsConfirmedIdle, "all cleared -> confirmed idle");

        // 8. H1: Background tool_call node outliving a completed run blocks idle, while orphaned todo_list running does NOT.
        ExecSql(db, "CREATE TABLE orchestration_v2_projection_nodes (node_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL, kind TEXT NOT NULL, status TEXT NOT NULL);");
        ExecSql(db, "INSERT INTO orchestration_v2_projection_nodes VALUES ('n-todo','top-a','todo_list','running');");
        Assert(monitor.GetSnapshot().IsConfirmedIdle, "orphaned running todo_list must NOT block idle");
        ExecSql(db, "INSERT INTO orchestration_v2_projection_nodes VALUES ('n-bg','top-a','tool_call','running');");
        var sBg = monitor.GetSnapshot();
        Assert(sBg.HasActiveWork && sBg.ActiveAuxWorkCount == 1 && sBg.ActiveTopLevelThreadIds.Contains("top-a"), "running background tool_call must block idle");
        ExecSql(db, "UPDATE orchestration_v2_projection_nodes SET status='completed' WHERE node_id='n-bg';");
        Assert(monitor.GetSnapshot().IsConfirmedIdle, "completed tool_call clears idle");

        // 9. L6: Subagent with undelivered completion_delivery_state ('pending'/'claimed') blocks idle.
        ExecSql(db, "ALTER TABLE orchestration_v2_projection_subagents ADD COLUMN completion_delivery_state TEXT;");
        ExecSql(db, "UPDATE orchestration_v2_projection_subagents SET status='completed', completion_delivery_state='pending' WHERE subagent_id='s1';");
        Assert(monitor.GetSnapshot().HasActiveWork, "pending subagent completion delivery must block idle");
        ExecSql(db, "UPDATE orchestration_v2_projection_subagents SET completion_delivery_state='delivered' WHERE subagent_id='s1';");
        Assert(monitor.GetSnapshot().IsConfirmedIdle, "delivered subagent completion clears idle");

        // 10. L7: Nullable provider_threads.thread_id must not throw.
        ExecSql(db, "CREATE TABLE orchestration_v2_projection_provider_threads_tmp (provider_thread_id TEXT PRIMARY KEY, thread_id TEXT, status TEXT NOT NULL); DROP TABLE orchestration_v2_projection_provider_threads; ALTER TABLE orchestration_v2_projection_provider_threads_tmp RENAME TO orchestration_v2_projection_provider_threads;");
        ExecSql(db, "INSERT INTO orchestration_v2_projection_provider_threads VALUES ('pt-null', NULL, 'active');");
        var sNullPt = monitor.GetSnapshot();
        Assert(sNullPt.QuerySucceeded && sNullPt.HasActiveWork, "null thread_id on active provider_thread must succeed and report busy");
        ExecSql(db, "UPDATE orchestration_v2_projection_provider_threads SET status='idle' WHERE provider_thread_id='pt-null';");
        Assert(monitor.GetSnapshot().IsConfirmedIdle, "all extended checks clear cleanly");
    }
    finally
    {
        TryDeleteDir(dir);
    }
});

RunTest("ActiveWorkMonitor reads the live statev2.sqlite read-only (smoke test)", () =>
{
    var live = ActiveWorkMonitor.ForT3Home(new AppConfig().ResolveT3HomeDir());
    if (!File.Exists(live.DatabasePath))
    {
        Console.WriteLine("    (skipped: no live statev2.sqlite)");
        return;
    }
    var snap = live.GetSnapshot();
    Assert(snap.QuerySucceeded, $"live read-only query failed: {snap.Error}");
    Assert(!snap.ActiveTopLevelThreadIds.Any(ActiveWorkMonitor.IsChildThreadId), "live: no child thread ids in top-level list");
    Console.WriteLine($"    live: runs={snap.ActiveRunCount} subagents={snap.ActiveSubagentCount} turns={snap.ActiveTurnCount} workflows={snap.ActiveWorkflowCount} topLevel={snap.ActiveTopLevelThreadIds.Count}");
});

RunTest("AgentRecoveryManager snapshot save/load/expiration and change throttling", () =>
{
    var dir = NewTempDir("T3Recovery");
    try
    {
        var snapPath = Path.Combine(dir, "recovery-snapshot.json");
        var monitor = new ActiveWorkMonitor(Path.Combine(dir, "statev2.sqlite"));
        var mgr = new AgentRecoveryManager(dir, monitor, null, snapPath, TimeSpan.FromMinutes(30));
        var t0 = DateTimeOffset.UtcNow;

        Assert(mgr.CurrentSnapshot is null && mgr.LoadSnapshot(t0) is null, "starts empty");

        var busy = new ActiveWorkSnapshot(true, 2, 1, 1, 0, new[] { "top-b", "top-a" });
        Assert(mgr.ObserveActiveWork(busy, t0), "first observation writes");
        var loaded = mgr.LoadSnapshot(t0.AddMinutes(1));
        Assert(loaded is not null && loaded.ThreadIds.SequenceEqual(new[] { "top-a", "top-b" }), "snapshot persisted (sorted)");

        Assert(!mgr.ObserveActiveWork(new ActiveWorkSnapshot(true, 2, 1, 1, 0, new[] { "top-a", "top-b" }), t0.AddSeconds(10)), "same set -> no write");
        Assert(mgr.ObserveActiveWork(new ActiveWorkSnapshot(true, 1, 0, 1, 0, new[] { "top-a" }), t0.AddSeconds(20)), "changed set -> write");
        Assert(!mgr.ObserveActiveWork(ActiveWorkSnapshot.Unknown("busy"), t0.AddSeconds(30)), "failed query must not clear");
        Assert(File.Exists(snapPath), "snapshot still present after failed query");

        Assert(mgr.LoadSnapshot(t0.AddMinutes(31)) is null, "expired after 30 minutes");
        Assert(mgr.LoadSnapshot(t0.AddMinutes(29)) is not null, "valid within 30 minutes");

        var mgr2 = new AgentRecoveryManager(dir, monitor, null, snapPath);
        Assert(mgr2.CurrentSnapshot is not null && mgr2.CurrentSnapshot.ThreadIds.Single() == "top-a", "fresh instance loads snapshot");

        Assert(mgr.ObserveActiveWork(new ActiveWorkSnapshot(true, 0, 0, 0, 0, Array.Empty<string>()), t0.AddSeconds(40)), "idle clears");
        Assert(!File.Exists(snapPath) && mgr.CurrentSnapshot is null, "snapshot removed when idle");

        mgr.SaveSnapshot(new[] { "x", "x", "y" }, t0, "forced-update");
        Assert(mgr.CurrentSnapshot!.ThreadIds.SequenceEqual(new[] { "x", "y" }) && mgr.CurrentSnapshot.Reason == "forced-update", "manual save dedupes");

        File.WriteAllText(snapPath, "{\"SavedAt\":\"2026-01-01T00:00:00+00:00\",\"ThreadIds\":[\"old\"]}");
        Assert(new AgentRecoveryManager(dir, monitor, null, snapPath).CurrentSnapshot is null, "stale snapshot ignored");
        File.WriteAllText(snapPath, "{ corrupt");
        Assert(new AgentRecoveryManager(dir, monitor, null, snapPath).CurrentSnapshot is null, "corrupt snapshot ignored");

        var args = AgentRecoveryManager.BuildResumeArguments("thread-1");
        Assert(args.Count == 4 && args[0] == "thread" && args[1] == "send" && args[2] == "thread-1" && args[3] == AgentRecoveryManager.ResumeMessage, "t3 thread send arguments");

        var runtime = Path.Combine(dir, "server-runtime.json");
        File.WriteAllText(runtime, "{\"version\":1,\"pid\":14792,\"host\":\"127.0.0.1\",\"port\":3773}");
        var info = AgentRecoveryManager.TryReadServerRuntime(runtime);
        Assert(info is not null && info.Value.Pid == 14792 && info.Value.Port == 3773 && info.Value.Host == "127.0.0.1", "server-runtime.json parse");
        File.WriteAllText(runtime, "{\"version\":1,\"pid\":14792,\"host\":\"0.0.0.0\",\"port\":3773}");
        Assert(AgentRecoveryManager.TryReadServerRuntime(runtime)!.Value.Host == "127.0.0.1", "LAN bind 0.0.0.0 normalizes to 127.0.0.1");
        Assert(AgentRecoveryManager.NormalizeConnectHost("::") == "127.0.0.1" && AgentRecoveryManager.NormalizeConnectHost("") == "127.0.0.1", "IPv6 wildcard / empty normalizes to 127.0.0.1");
        Assert(AgentRecoveryManager.TryReadServerRuntime(Path.Combine(dir, "none.json")) is null, "missing runtime -> null");

        Assert(AgentRecoveryManager.ResolveT3Cli(dir) is null, "no t3.cmd in temp home");
        Directory.CreateDirectory(Path.Combine(dir, "bin"));
        File.WriteAllText(Path.Combine(dir, "bin", "t3.cmd"), "@echo off");
        Assert(AgentRecoveryManager.ResolveT3Cli(dir) == Path.Combine(dir, "bin", "t3.cmd"), "t3.cmd resolved from home\\bin");
    }
    finally
    {
        TryDeleteDir(dir);
    }
});

RunTest("AgentRecoveryManager recovery with no snapshot is a no-op", () =>
{
    var dir = NewTempDir("T3RecoveryNoop");
    try
    {
        var mgr = new AgentRecoveryManager(dir, new ActiveWorkMonitor(Path.Combine(dir, "db.sqlite")), null, Path.Combine(dir, "snap.json"));
        var result = mgr.RecoverAfterRestartAsync(forcedRestart: true).GetAwaiter().GetResult();
        Assert(result.Candidates == 0 && result.Resumed == 0, "no snapshot -> nothing resumed");
    }
    finally
    {
        TryDeleteDir(dir);
    }
});

RunTest("AiCliUpdateManager version detection, target specs (incl. grok) and PATH resolution", () =>
{
    Assert(AiCliUpdateManager.NormalizeVersionOutput("grok 1.0.92 (b06756fd6256)\n") == "1.0.92", "grok version");
    Assert(AiCliUpdateManager.NormalizeVersionOutput("2.1.3 (Claude Code)") == "2.1.3", "claude version");
    Assert(AiCliUpdateManager.NormalizeVersionOutput("codex-cli 0.65.0-alpha.2") == "0.65.0-alpha.2", "codex version");
    Assert(AiCliUpdateManager.NormalizeVersionOutput("\n\n") is null, "empty -> null");
    Assert(AiCliUpdateManager.HasVersionChanged("1.0.92", "1.0.100"), "changed");
    Assert(!AiCliUpdateManager.HasVersionChanged("1.0.92", "1.0.92"), "unchanged");
    Assert(!AiCliUpdateManager.HasVersionChanged(null, "1.0.92") && !AiCliUpdateManager.HasVersionChanged("1.0.92", null), "unknown is not a change");

    foreach (var name in new[] { "claude", "codex", "agy", "grok" })
    {
        var spec = AiCliUpdateManager.GetTargetSpec(name);
        Assert(spec.UpdateArgs.SequenceEqual(new[] { "update" }) && spec.VersionArgs.SequenceEqual(new[] { "--version" }), $"{name} spec");
    }
    Assert(AiCliUpdateManager.GetTargetSpec("grok").WingetFallbackId == "xAI.GrokBuild", "grok winget fallback");
    Assert(AiCliUpdateManager.GetTargetSpec("claude").WingetFallbackId is null, "claude no fixed fallback");
    Assert(AiCliUpdateManager.BuildWingetUpgradeArguments("xAI.GrokBuild").SequenceEqual(
        new[] { "upgrade", "--id", "xAI.GrokBuild", "--silent", "--accept-package-agreements", "--accept-source-agreements" }), "winget args");
    Assert(AiCliUpdateManager.TryGetWingetPackageId(@"C:\Users\u\AppData\Local\Microsoft\WinGet\Packages\xAI.GrokBuild_Microsoft.Winget.Source_8wekyb3d8bbwe\grok.exe") == "xAI.GrokBuild", "winget id from path");
    Assert(AiCliUpdateManager.TryGetWingetPackageId(@"C:\Users\u\AppData\Local\agy\bin\agy.exe") is null, "non-winget path");

    var dir = NewTempDir("T3AiCliPath");
    try
    {
        var a = Path.Combine(dir, "a");
        var b = Path.Combine(dir, "b");
        Directory.CreateDirectory(a);
        Directory.CreateDirectory(b);
        File.WriteAllText(Path.Combine(a, "grok.cmd"), "@echo off");
        File.WriteAllText(Path.Combine(b, "grok.exe"), "");
        File.WriteAllText(Path.Combine(b, "codex.ps1"), "");
        var path = $"{Path.Combine(dir, "missing")};{a};{b}";
        Assert(AiCliUpdateManager.ResolveOnPath("grok", path, ".EXE;.CMD") == Path.Combine(a, "grok.cmd"), "first PATH dir wins");
        Assert(AiCliUpdateManager.ResolveOnPath("codex", path, ".EXE;.CMD;.PS1") is null, ".ps1 is never executed");
        Assert(AiCliUpdateManager.ResolveOnPath("nothere", path, ".EXE") is null, "missing -> null");
    }
    finally
    {
        TryDeleteDir(dir);
    }
});

RunTest("AiCliUpdateManager defers while busy, skips missing CLIs and tracks state", () =>
{
    var dir = NewTempDir("T3AiCliRun");
    try
    {
        var statePath = Path.Combine(dir, "ai-cli-update-state.json");
        var cfg = new AppConfig { AiCliTargets = ["t3tray-test-cli-that-does-not-exist"] };
        bool idle = false;
        var mgr = new AiCliUpdateManager(cfg, () => idle, null, statePath);

        var busy = mgr.RunUpdateCheckAsync(force: true).GetAwaiter().GetResult();
        Assert(!busy.Ran && busy.SkipReason == "busy", "busy -> deferred");
        Assert(!File.Exists(statePath), "no state written while deferred");

        idle = true;
        var run = mgr.RunUpdateCheckAsync(force: false).GetAwaiter().GetResult();
        Assert(run.Ran && run.Results.Count == 1 && !run.Results[0].Installed && !run.Results[0].Attempted, "missing CLI skipped cleanly");
        Assert(File.Exists(statePath) && mgr.LoadState().LastCheckedAt > DateTimeOffset.UtcNow.AddMinutes(-1), "state stamped");

        var notDue = mgr.RunUpdateCheckAsync(force: false).GetAwaiter().GetResult();
        Assert(!notDue.Ran && notDue.SkipReason == "not due", "interval respected across runs");

        cfg.AutoUpdateAiClis = false;
        Assert(mgr.RunUpdateCheckAsync(force: false).GetAwaiter().GetResult().SkipReason == "disabled", "disabled");

        var now = DateTimeOffset.UtcNow;
        Assert(AiCliUpdateManager.IsDue(new AiCliUpdateState(), now, TimeSpan.FromHours(6)), "never checked -> due");
        Assert(!AiCliUpdateManager.IsDue(new AiCliUpdateState { LastCheckedAt = now.AddHours(-1) }, now, TimeSpan.FromHours(6)), "1h ago -> not due");
        Assert(AiCliUpdateManager.IsDue(new AiCliUpdateState { LastCheckedAt = now.AddHours(-7) }, now, TimeSpan.FromHours(6)), "7h ago -> due");
        Assert(AiCliUpdateManager.IsDue(new AiCliUpdateState { LastCheckedAt = now.AddDays(2) }, now, TimeSpan.FromHours(6)), "clock skew -> due");
    }
    finally
    {
        TryDeleteDir(dir);
    }
});

RunTest("Strings localization auto-detects OS UI culture and honors AppConfig.Language override", () =>
{
    var ja = new System.Globalization.CultureInfo("ja-JP");
    var en = new System.Globalization.CultureInfo("en-US");
    var fr = new System.Globalization.CultureInfo("fr-FR");

    Assert(Strings.ResolveIsJapanese(null, ja), "ja-JP defaults to Japanese");
    Assert(!Strings.ResolveIsJapanese(null, en), "en-US defaults to English");
    Assert(!Strings.ResolveIsJapanese(null, fr), "non-Japanese defaults to English");
    Assert(Strings.ResolveIsJapanese("ja", en), "explicit ja overrides en-US");
    Assert(!Strings.ResolveIsJapanese("en-US", ja), "explicit en overrides ja-JP");
    Assert(Strings.NormalizeLanguage("  EN ") == "en" && Strings.NormalizeLanguage("ja-JP") == "ja" && Strings.NormalizeLanguage("unknown") is null, "NormalizeLanguage");

    try
    {
        Strings.SetLanguage("en");
        Assert(Strings.T("日本語", "English") == "English", "English string selected");
        Assert(AgentRecoveryManager.ResumeMessage.Contains("resume", StringComparison.OrdinalIgnoreCase), "English resume prompt");

        Strings.SetLanguage("ja");
        Assert(Strings.T("日本語", "English") == "日本語", "Japanese string selected");
        Assert(AgentRecoveryManager.ResumeMessage.Contains("再開"), "Japanese resume prompt");
    }
    finally
    {
        Strings.SetLanguage(null);
    }
});

RunTest("Installed AI CLIs resolve on PATH (informational)", () =>
{
    foreach (var name in new AppConfig().AiCliTargets)
    {
        Console.WriteLine($"    {name}: {AiCliUpdateManager.ResolveOnPath(name) ?? "(not installed)"}");
    }
});

Console.WriteLine($"\nSummary: {passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;
