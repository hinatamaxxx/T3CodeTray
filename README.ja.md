# T3 Code Tray Companion (`T3CodeTray`)

[English (README.md)](./README.md) | **日本語**

> **Unofficial Windows Companion App** — T3 Code（Ping Labs / T3 Tools）とは無関係の個人開発オープンソースツールです。製品名・商標は各権利者に帰属します。

**T3 Code 本体を一切改変せずに**、Windows 向けデスクトップ版 [T3 Code (`pingdotgg/t3code`)](https://github.com/pingdotgg/t3code) にシステムトレイ常駐・ログイン時自動起動・音声入力／作業中を避けた自動アップデート・クラッシュ復旧・AI CLI 自動更新を追加する軽量コンパニオンアプリです（.NET 10 / Windows 10・11）。

UI 言語は Windows の表示言語に合わせて **日本語 / 英語** を自動切替します（`config.json` の `"Language"` で手動固定も可能）。

## 本家 `pingdotgg/t3code` の開発状況について（2026年12月時点）

本リポジトリの機能の一部は、本家 [pingdotgg/t3code](https://github.com/pingdotgg/t3code) 側でもネイティブ実装が進んでいます：

- **× ボタンでトレイ格納（Close to Tray）**: 本家でも [PR #65805](https://github.com/pingdotgg/t3code/pull/65805) としてマージ済みです（`Settings → Labs → Keep running in tray`）。
  - ⚠️ **併用に関する注意**: 本家側の `Keep running in tray` を ON にすると、T3 Code 本体が `WM_CLOSE` をウィンドウ非表示に差し替えるため、`T3CodeTray` 側からの**自動アップデート・再起動・完全終了が機能しなくなります**。`T3CodeTray` を使う場合は本家側の `Keep running in tray` を OFF のまま（既定）でお使いください。逆にトレイ格納だけ欲しい場合は本家標準機能のみで十分です。
- **待機時の安全な自動アップデート（作業中・録音中・入力中ブロック）**: 本家で [PR #53055](https://github.com/pingdotgg/t3code/pull/53055) として開発中です（終了時の作業中エージェント保護は [PR #63532](https://github.com/pingdotgg/t3code/pull/63532)）。
- **本アプリが補う領域**: 本家の自動アップデートが Windows で安定するまでのつなぎに加え、本家にまだ搭載されていない **Windows ログイン時自動起動**・**クラッシュ時の自動再起動＋中断エージェント自動再開**・**AI CLI（Claude / Codex / agy / Grok）の待機時自動更新** をまとめて提供します。

## 機能一覧

1. **通知領域（システムトレイ）での起動・常駐（Windows 標準メニュー使用）**
   - 右クリックメニューは独自の WinForms 描画を使わず、Windows 標準の Win32 ネイティブポップアップメニュー（`CreatePopupMenu` / `TrackPopupMenuEx`、Windows 11 のライト／ダークテーマ自動追従）を使用します。
   - トレイアイコンを左クリックすると T3 Code の表示／非表示を切り替えられます。
2. **Windows ログイン時の自動起動（オプトイン・最小レジストリ設計）**
   - 通常インストール時・通常起動時には**レジストリを一切書き込みません**。
   - トレイメニューから「Windows ログイン時に自動起動」を ON にしたとき（または `install.ps1 -Autostart` 指定時）のみ、`HKCU\Software\Microsoft\Windows\CurrentVersion\Run` に 1 項目だけ登録し、OFF またはアンインストール時に即削除します。`HKCU\...\Uninstall` キーは作成しません。
3. **`×` ボタン（および `Alt+F4`）で閉じても裏で動き続ける（Close to Tray）**
   - DLL インジェクションや `app.asar` の改変は一切行わず、Windows 標準のアウトオブプロセス低レベルフック（`WH_MOUSE_LL` / `WH_KEYBOARD_LL`）と `WM_NCHITTEST (HTCLOSE)` により、T3 Code メインウィンドウの `×` クリックを検知して終了させずに非表示へ切り替えます。
   - 本当に終了したいときはトレイアイコンを右クリック → **「T3 Code とトレイを完全終了」** を選びます。
4. **クラッシュ時の自動再起動（T3 Code 自動アップデート対応）**
   - T3 Code プロセスの予期しない終了を監視し、自動で再起動します（短時間に繰り返し落ちる場合はクラッシュループ保護で一時停止）。
   - `%LOCALAPPDATA%\t3code-updater` や NSIS インストーラーの実行を検知すると自動で「アップデート中」待機モードに入り、更新を邪魔しません。
5. **T3 Code の自動アップデート（作業中・音声入力中・操作中は待機し、安全な待機時にだけ適用）**
   - 起動 2 分後と、その後 `T3UpdateCheckIntervalMinutes`（既定 60 分）ごとに更新を確認します。
   - まず T3 Code 自身がダウンロード済みの `%LOCALAPPDATA%\t3code-updater\pending\update-info.json` を調べ、インストーラーが存在し、現在より新しく、SHA-512 が一致すればそのまま再利用します。
   - 次に `resources\app-update.yml` と `desktop-settings.json` からチャンネル（`nightly` / `latest`）を判定し、GitHub Releases（`pingdotgg/t3code`）から最新版を取得します。
   - `statev2.sqlite` を**読み取り専用**で監視し、実行中・待機中のスレッド（run / run_attempt / provider_thread）、サブエージェント（未配信結果含む）、プロバイダーのターン、承認・質問待ち、ワークフロー、ターン後に継続中のバックグラウンド `tool_call` が **すべて 0 の状態が `IdleGraceSecondsBeforeUpdate`（既定 30 秒）続いたときだけ**適用します。DB が読めないときは「作業中」とみなし、決して適用しません。
   - さらに Windows 標準 API（WASAPI `eCapture`・`GetForegroundWindow`・`GetLastInputInfo`）で **T3 Code のマイク録音中／フォーカス中の外部音声入力／録音停止直後のクールダウン／前面操作中（既定 180 秒）／直近フォーカス中（既定 60 秒）** を検知し、音声入力やテキスト入力・操作中は絶対に再起動しません。終了要求（`WM_CLOSE`）直前にもバージョンと作業・入力状態を再確認します。
   - 適用時は T3 Code を通常の手順で閉じ（最大 20 秒待機、閉じなければ中止し同一バージョンの自動再試行は停止）、公式 NSIS インストーラーの SHA-512 と **Windows Authenticode 署名（発行元 `T3 Tools Inc`）** を検証してから `--updated /S` でサイレント実行し、終了コード 0 と更新後バージョンを確認後に元の表示状態で再起動します。
6. **再起動時に中断されたエージェントを自動復旧**
   - 作業中のトップレベルスレッド ID を `%LOCALAPPDATA%\T3CodeTray\recovery-snapshot.json` に記録し、クラッシュ再起動や手動即時アップデートの後、中断したスレッドだけに公式 CLI `~/.t3/bin/t3.cmd thread send` で再開を依頼します（LAN 公開時の `0.0.0.0` / `::` は自動で `127.0.0.1` に正規化）。
7. **AI CLI（Claude / Codex / agy / Grok）の自動更新**
   - T3 Code が待機中のときだけ `<cli> update`（必要に応じて WinGet フォールバック）を非表示で実行します。

## 設定（`%LOCALAPPDATA%\T3CodeTray\config.json`）

> ※ `config.json` は起動時に読み込まれます。手動で編集する場合（`Language` の変更など）は、一度トレイを終了してから編集・再起動してください。

| キー | 既定値 | 範囲 | 説明 |
| --- | --- | --- | --- |
| `Language` | `null` | `"ja"`, `"en"`, `null` | UI 言語の明示指定（`null` で Windows の表示言語に自動追従） |
| `StartInTray` | `true` | | 通知領域に隠した状態で起動 |
| `CloseToTray` | `true` | | `×` ボタン／`Alt+F4` で終了せずトレイへ格納 |
| `AutoRestartOnCrash` | `true` | | 予期しない終了時に自動再起動 |
| `AutoUpdateT3Code` | `true` | | T3 Code をアイドル時に自動アップデート |
| `T3UpdateCheckIntervalMinutes` | `60` | 10–1440 | 更新確認の間隔（分） |
| `IdleGraceSecondsBeforeUpdate` | `30` | 30–600 | 作業・操作 0 がこの秒数続いたら適用 |
| `ForegroundUserIdleSeconds` | `180` | 30–1800 | T3 Code が前面表示中に自動適用を許可するまでの無操作秒数 |
| `RecentFocusGraceSeconds` | `60` | 10–600 | T3 Code からフォーカスを外した直後・録音停止直後の保護猶予（秒） |
| `AutoResumeInterruptedAgents` | `true` | | 再起動後に中断したスレッドへ再開を依頼 |
| `AutoUpdateAiClis` | `true` | | AI CLI を自動更新 |
| `AiCliUpdateIntervalHours` | `6` | 1–168 | AI CLI の確認間隔（時間） |
| `AiCliTargets` | `["claude","codex","agy","grok"]` | | 更新する CLI（PATH 上のコマンド名） |
| `CustomT3HomeDir` | `null` | | T3 のホーム（既定 `%USERPROFILE%\.t3`） |

## 動作要件・ビルド・インストール

- **OS**: Windows 10 / 11 (x64 / ARM64)
- **ビルド要件**: [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)

```powershell
# テスト実行
dotnet run --project .\tests\T3CodeTray.Tests\T3CodeTray.Tests.csproj

# ビルド＆インストール（%LOCALAPPDATA%\T3CodeTray へ配置・レジストリ書き込みなし）
powershell -ExecutionPolicy Bypass -File .\install.ps1

# ログイン時自動起動も同時に登録したい場合（HKCU Run に 1 項目のみ登録）
powershell -ExecutionPolicy Bypass -File .\install.ps1 -Autostart
```

## アンインストール方法（どの方法でも T3 Code 本体には影響しません）

1. **スタートメニュー** → `T3 Code Tray` → **T3 Code Tray をアンインストール**
2. **通知領域アイコンを右クリック** → **アンインストール...**
3. PowerShell で `.\uninstall.ps1` を実行（`-KeepConfig` で設定・ログを保持）

## ライセンス

[MIT License](./LICENSE) — 個人による非商用オープンソースプロジェクトとして公開しています。T3 Code 本体のバイナリやアイコンは同梱せず、実行時にローカル導入済みの T3 Code からアイコンを参照します。
