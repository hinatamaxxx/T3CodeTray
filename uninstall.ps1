param(
    [switch]$KeepConfig
)

$ErrorActionPreference = "Stop"

$installDir = Join-Path $env:LOCALAPPDATA "T3CodeTray"
$installedExe = Join-Path $installDir "T3CodeTray.exe"

Write-Host "==> T3CodeTray を安全に終了します（T3 Code 本体は閉じません）..." -ForegroundColor Cyan
if (Test-Path $installedExe) {
    try {
        & $installedExe --exit
        Start-Sleep -Milliseconds 800
    } catch {}
}
Get-Process -Name "T3CodeTray" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 300

Write-Host "==> Windows 自動起動設定・アプリ一覧の登録を削除します..." -ForegroundColor Cyan
Remove-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "T3CodeTray" -ErrorAction SilentlyContinue
Remove-Item -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\T3CodeTray" -Recurse -Force -ErrorAction SilentlyContinue

Write-Host "==> スタートメニューのショートカットを削除します..." -ForegroundColor Cyan
$startMenuPrograms = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs"
Remove-Item -Path (Join-Path $startMenuPrograms "T3 Code Tray") -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -Path (Join-Path $startMenuPrograms "T3 Code Tray.lnk") -Force -ErrorAction SilentlyContinue

if (Test-Path $installDir) {
    if ($KeepConfig) {
        Write-Host "==> 実行ファイルを削除します（設定・ログは保持）..." -ForegroundColor Cyan
        Get-ChildItem -Path $installDir | Where-Object { $_.Name -notin @("config.json", "tray.log", "tray.log.old") } | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    } else {
        Write-Host "==> $installDir を削除します..." -ForegroundColor Cyan
        Remove-Item -Path $installDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Write-Host "アンインストールが完了しました。T3 Code 本体には影響ありません。" -ForegroundColor Green
