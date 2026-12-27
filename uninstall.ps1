param(
    [switch]$KeepConfig
)

$ErrorActionPreference = "Stop"

$isJa = [System.Globalization.CultureInfo]::CurrentUICulture.TwoLetterISOLanguageName -eq "ja"
function Msg([string]$ja, [string]$en) { if ($isJa) { $ja } else { $en } }

$installDir = Join-Path $env:LOCALAPPDATA "T3CodeTray"
$installedExe = Join-Path $installDir "T3CodeTray.exe"

Write-Host (Msg "==> T3CodeTray を安全に終了します（T3 Code 本体は閉じません）..." "==> Stopping T3CodeTray safely (T3 Code itself will stay open)...") -ForegroundColor Cyan
if (Test-Path $installedExe) {
    try {
        & $installedExe --exit
        Start-Sleep -Milliseconds 800
    } catch {}
}
Get-Process -Name "T3CodeTray" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 300

Write-Host (Msg "==> 自動起動設定および旧レジストリ登録を削除します..." "==> Removing autostart and any legacy registry entries...") -ForegroundColor Cyan
Remove-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "T3CodeTray" -ErrorAction SilentlyContinue
Remove-Item -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\T3CodeTray" -Recurse -Force -ErrorAction SilentlyContinue

Write-Host (Msg "==> スタートメニューのショートカットを削除します..." "==> Removing Start Menu shortcuts...") -ForegroundColor Cyan
$startMenuPrograms = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs"
Remove-Item -Path (Join-Path $startMenuPrograms "T3 Code Tray") -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -Path (Join-Path $startMenuPrograms "T3 Code Tray.lnk") -Force -ErrorAction SilentlyContinue

if (Test-Path $installDir) {
    if ($KeepConfig) {
        Write-Host (Msg "==> 実行ファイルを削除します（設定・ログは保持）..." "==> Removing binaries (keeping config and logs)...") -ForegroundColor Cyan
        Get-ChildItem -Path $installDir | Where-Object { $_.Name -notin @("config.json", "tray.log", "tray.log.old") } | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    } else {
        Write-Host (Msg "==> $installDir を削除します..." "==> Removing $installDir...") -ForegroundColor Cyan
        Remove-Item -Path $installDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Write-Host (Msg "アンインストールが完了しました。T3 Code 本体には影響ありません。" "Uninstall complete. T3 Code itself was not modified.") -ForegroundColor Green
