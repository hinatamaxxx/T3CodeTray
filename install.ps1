param(
    [switch]$Autostart,
    [switch]$NoLaunch
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$projectPath = Join-Path $repoRoot "src\T3CodeTray\T3CodeTray.csproj"
$installDir = Join-Path $env:LOCALAPPDATA "T3CodeTray"
$installedExe = Join-Path $installDir "T3CodeTray.exe"

Write-Host "==> 既存の T3CodeTray が起動中であれば安全に終了します..." -ForegroundColor Cyan
if (Test-Path $installedExe) {
    try {
        & $installedExe --exit
        Start-Sleep -Milliseconds 600
    } catch {}
}
Get-Process -Name "T3CodeTray" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 300

Write-Host "==> T3CodeTray をビルドして $installDir へ配置します..." -ForegroundColor Cyan
New-Item -ItemType Directory -Path $installDir -Force | Out-Null

dotnet publish $projectPath `
    -c Release `
    -o $installDir `
    --nologo

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

# Resolve icon from installed T3 Code exe (if present) for Start Menu shortcuts.
$iconPath = $installedExe
$t3Candidates = @(
    (Join-Path $env:LOCALAPPDATA "Programs\t3code\T3 Code (Nightly).exe"),
    (Join-Path $env:LOCALAPPDATA "Programs\t3code\T3 Code.exe")
)
foreach ($c in $t3Candidates) {
    if (Test-Path $c) {
        $iconPath = $c
        break
    }
}

# Keep registry writes to an absolute minimum: never register HKCU\...\Uninstall,
# and only write HKCU\...\Run when -Autostart is explicitly requested (or enabled from the tray menu).
if ($Autostart) {
    Write-Host "==> Windows ログイン時の自動起動を登録します (HKCU Run)..." -ForegroundColor Cyan
    $runKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
    Set-ItemProperty -Path $runKey -Name "T3CodeTray" -Value "`"$installedExe`" --autostart"
}

Write-Host "==> スタートメニューへショートカットを配置します（起動・アンインストール）..." -ForegroundColor Cyan
$startMenuPrograms = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs"
$legacyShortcut = Join-Path $startMenuPrograms "T3 Code Tray.lnk"
if (Test-Path $legacyShortcut) {
    Remove-Item -Path $legacyShortcut -Force -ErrorAction SilentlyContinue
}
$startMenuFolder = Join-Path $startMenuPrograms "T3 Code Tray"
New-Item -ItemType Directory -Path $startMenuFolder -Force | Out-Null

$wshell = New-Object -ComObject WScript.Shell

$launchShortcut = $wshell.CreateShortcut((Join-Path $startMenuFolder "T3 Code Tray.lnk"))
$launchShortcut.TargetPath = $installedExe
$launchShortcut.WorkingDirectory = $installDir
$launchShortcut.IconLocation = "$iconPath,0"
$launchShortcut.Description = "T3 Code 通知領域常駐・クラッシュ自動復旧コンパニオン"
$launchShortcut.Save()

$uninstallShortcut = $wshell.CreateShortcut((Join-Path $startMenuFolder "T3 Code Tray をアンインストール.lnk"))
$uninstallShortcut.TargetPath = $installedExe
$uninstallShortcut.Arguments = "--uninstall"
$uninstallShortcut.WorkingDirectory = $env:TEMP
$uninstallShortcut.IconLocation = "$env:SystemRoot\System32\shell32.dll,131"
$uninstallShortcut.Description = "T3 Code Tray をアンインストール（T3 Code 本体には影響しません）"
$uninstallShortcut.Save()

Write-Host ""
Write-Host "インストールが完了しました: $installedExe" -ForegroundColor Green
Write-Host "・スタートメニュー: T3 Code Tray（起動／アンインストール）" -ForegroundColor Green
if ($Autostart) {
    Write-Host "・自動起動: ON（HKCU Run へ 1 項目のみ登録）" -ForegroundColor Green
} else {
    Write-Host "・レジストリ書き込み: なし（自動起動が必要な場合はトレイメニューから ON、または -Autostart 指定）" -ForegroundColor Green
}
Write-Host "※ T3 Code 本体のファイルは一切変更していません。" -ForegroundColor Green

if (-not $NoLaunch) {
    Write-Host "==> T3CodeTray を対話セッションで完全独立起動します..." -ForegroundColor Cyan
    $launched = $false
    try {
        # Launch via a temporary Interactive Scheduled Task so the process runs in the user's
        # desktop session (Session 1) and is completely detached from any terminal/agent Job Object.
        $tempTaskName = "T3CodeTray_OneShotLaunch"
        $action = New-ScheduledTaskAction -Execute $installedExe -WorkingDirectory $installDir
        $principal = New-ScheduledTaskPrincipal -UserId ([System.Security.Principal.WindowsIdentity]::GetCurrent().Name) -LogonType Interactive -RunLevel Limited
        $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Seconds 0)
        Register-ScheduledTask -TaskName $tempTaskName -Action $action -Principal $principal -Settings $settings -Force | Out-Null
        Start-ScheduledTask -TaskName $tempTaskName
        Start-Sleep -Milliseconds 1200
        Unregister-ScheduledTask -TaskName $tempTaskName -Confirm:$false -ErrorAction SilentlyContinue
        $launched = $true
    } catch {
        Write-Warning "タスクスケジューラ経由の起動に失敗したため通常起動へフォールバックします: $($_.Exception.Message)"
    }

    if (-not $launched) {
        Start-Process -FilePath $installedExe -WorkingDirectory $installDir
    }
}
