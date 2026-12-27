# T3 Code Tray Companion (`T3CodeTray`)

> **Unofficial Windows Companion App** — This is an independent, community-built OSS tool and is **not affiliated with, endorsed by, or officially connected to Ping Labs / T3 Tools / T3 Code**. All product names and trademarks belong to their respective owners.

**T3 Code 本体を一切改変せずに**、Windows 向けデスクトップ版 [T3 Code (`pingdotgg/t3code`)](https://github.com/pingdotgg/t3code) にシステムトレイ常駐・ログイン時自動起動・音声入力／作業中を避けた自動アップデート・クラッシュ復旧・AI CLI 自動更新を追加する軽量コンパニオンアプリです（.NET 10 / Windows 10・11）。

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

5. **T3 Code の自動アップデート（作業中は待機し、アイドル時にだけ適用）**
   - 起動 2 分後と、その後 `T3UpdateCheckIntervalMinutes`（既定 60 分）ごとに更新を確認します。
   - まず T3 Code 自身がダウンロード済みの `%LOCALAPPDATA%\t3code-updater\pending\update-info.json` を調べ、インストーラーが存在し、現在より新しく、SHA-512 が一致すればそれをそのまま使います（再ダウンロードしません）。
   - 次に `resources\app-update.yml` と `desktop-settings.json` からチャンネル（`nightly` / `latest`）を判定し、GitHub Releases（`pingdotgg/t3code`）の `nightly.yml` / `latest.yml` から最新版を取得します。新しければ `%LOCALAPPDATA%\T3CodeTray\downloads\` に `.part` としてダウンロードし、SHA-512 を検証してから正式名へ置き換えます（古いインストーラーは自動削除）。
   - `statev2.sqlite` を**読み取り専用**で監視し、実行中・待機中のスレッド（run / run_attempt / provider_thread）、サブエージェント（未配信結果含む）、プロバイダーのターン、承認・質問待ち、ワークフロー、ターン後に継続中のバックグラウンド `tool_call` が **すべて 0 の状態が `IdleGraceSecondsBeforeUpdate`（既定 30 秒）続いたときだけ**適用します。DB が読めないときは「作業中」とみなし、決して適用しません。
   - さらに Windows 標準 API（WASAPI `eCapture`・`GetForegroundWindow`・`GetLastInputInfo`）で **T3 Code のマイク録音中／フォーカス中の外部音声入力／録音停止直後のクールダウン／前面操作中（既定 180 秒）／直近フォーカス中（既定 60 秒）** を検知し、音声入力やテキスト入力・操作中は絶対に再起動しません。終了要求（`WM_CLOSE`）直前にもバージョンと作業・入力状態を再確認します。
   - 適用時は T3 Code を通常の手順で閉じ（最大 20 秒待機、閉じなければ中止し同一バージョンの自動再試行は停止）、公式の NSIS インストーラーの SHA-512 と **Windows Authenticode 署名（発行元 `T3 Tools Inc`）** を検証してから `--updated /S` でサイレント実行し、終了コード 0 と更新後バージョンを確認後に T3 Code を元の表示状態（トレイ格納中ならトレイのまま）で再起動します。完了時に「T3 Code を <version> に自動アップデートしました」と通知します。失敗または未更新だったバージョンは自動で繰り返さず、手動適用またはより新しいバージョンが出たときに再開します。
   - 作業中でも急ぎで適用したい場合は、トレイメニューの **「待機中のアップデート（<version>）を今すぐ適用...（作業中スレッドは自動復旧）」** を選びます（確認ダイアログあり）。
6. **再起動時に中断されたエージェントを自動復旧**
   - 作業中のトップレベルスレッド ID（サブエージェントやデリゲートの子スレッドは親スレッドにまとめる）を `%LOCALAPPDATA%\T3CodeTray\recovery-snapshot.json` に記録します（作業中スレッドの集合が変わったときだけ書き込み、作業が 0 になれば削除、30 分を過ぎた記録は使いません）。
   - T3 Code がクラッシュから自動再起動したとき、または「今すぐ適用」で強制アップデートしたときは、`~/.t3/userdata/server-runtime.json` の PID と TCP ポートで T3 Code のローカルサーバーの起動完了を確認し（最大 60 秒＋3 秒の安定待ち）、記録したスレッドのうち **実行中ではなく、記録時刻以降に `interrupted` / `failed` になったもの（子サブエージェントの中断を含む）だけ** に、公式 CLI `~/.t3/bin/t3.cmd thread send <threadId> "…続きから自動で再開してください。"` を非表示で送ります（1 件あたり 30 秒でタイムアウト）。完了済みのスレッドには送りません。
7. **AI CLI（Claude / Codex / agy / Grok）の自動更新**
   - `AiCliTargets`（既定 `claude`, `codex`, `agy`, `grok`）を PATH から探し、見つかったものだけ `<cli> update` を実行し、前後の `<cli> --version` を比べて更新を判定します。
   - `grok update` が失敗した場合（WinGet でインストールされている場合など）は `winget upgrade --id xAI.GrokBuild --silent --accept-package-agreements --accept-source-agreements` で更新します。ほかの CLI も WinGet のパッケージフォルダーにあれば同じように WinGet で更新を試みます。
   - **T3 Code にスレッド・サブエージェント・ワークフローが 1 つでも動いている間、または T3 Code のアップデート中は実行しません。** 途中で作業が始まった場合も、残りの CLI は次の機会に回します。
   - `AiCliUpdateIntervalHours`（既定 6 時間）ごとに実行し、最終確認時刻を `%LOCALAPPDATA%\T3CodeTray\ai-cli-update-state.json` に保存するので、トレイを再起動しても確認を繰り返しません。コンソール窓は表示せず、1 つあたり 5 分でタイムアウトし、出力は `tray.log` に記録します。

### トレイメニュー（Windows 標準メニュー）に追加した項目

| 項目 | 内容 |
| --- | --- |
| 状態表示 | `状態: 実行中（作業中スレッド 2 / サブエージェント 1）`、`状態: アプデ待機中 (0.1.14-…)`、`状態: アップデート適用中...`、`状態: AI CLI 更新中...` など |
| T3 Code を自動アップデート（待機時に適用） | `AutoUpdateT3Code` の ON/OFF |
| 再起動時に中断エージェントを自動復旧 | `AutoResumeInterruptedAgents` の ON/OFF（OFF にすると記録も削除） |
| AI CLI（Claude/Codex/agy/Grok）を自動更新 | `AutoUpdateAiClis` の ON/OFF |
| T3 Code のアップデートを確認 | 今すぐ確認・ダウンロード（結果を通知） |
| 待機中のアップデートを今すぐ適用... | ダウンロード済みの更新があるときだけ表示。確認後、作業中スレッドを記録してから適用し、再起動後に自動復旧 |
| AI CLI を今すぐ確認・更新 | 作業中でなければ今すぐ更新（作業中なら延期を通知） |

### 設定（`%LOCALAPPDATA%\T3CodeTray\config.json`）

既存の `config.json` はそのまま読み込めます（新しい項目は既定値が入ります）。

| キー | 既定値 | 範囲 | 説明 |
| --- | --- | --- | --- |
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

### T3 Code の状態の読み取りについて

- `~/.t3/userdata/statev2.sqlite` は `Microsoft.Data.Sqlite` で `Mode=ReadOnly;Pooling=False;Default Timeout=2`（さらに `PRAGMA query_only`）で開き、問い合わせごとにすぐ閉じます。T3 Code のデータベースへ書き込むことはありません。
- 参照する主なテーブル: `orchestration_v2_projection_runs`（削除済みスレッドを除く）、`orchestration_v2_projection_run_attempts`、`orchestration_v2_projection_subagents`（未配信結果含む）、`orchestration_v2_projection_provider_turns`、`orchestration_v2_projection_provider_threads`、`orchestration_v2_projection_runtime_requests`、`orchestration_v2_thread_launch_workflows`、`orchestration_v2_effect_outbox`、`orchestration_v2_projection_nodes`（待機時のみ `kind = 'tool_call'`）、`workflow_runs`、`workflow_steps`、`projection_thread_sessions`、`projection_threads`。

## 動作要件・ビルド・インストール

- **OS**: Windows 10 / 11 (x64 / ARM64)
- **ビルド要件**: [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)（ソースから手元でビルドしてインストールできます）

```powershell
# テスト実行
dotnet run --project .\tests\T3CodeTray.Tests\T3CodeTray.Tests.csproj

# ビルド＆インストール（%LOCALAPPDATA%\T3CodeTray へ配置・レジストリ書き込みなし）
powershell -ExecutionPolicy Bypass -File .\install.ps1

# ログイン時自動起動も同時に登録したい場合（HKCU Run に 1 項目のみ登録）
powershell -ExecutionPolicy Bypass -File .\install.ps1 -Autostart
```

インストール時の配置内容（レジストリ最小設計）：
- `%LOCALAPPDATA%\T3CodeTray\T3CodeTray.exe` へ配置
- **スタートメニュー** (`T3 Code Tray` フォルダ内に「T3 Code Tray」「T3 Code Tray をアンインストール」を配置)
- **レジストリ書き込みは原則なし**（`-Autostart` 指定時またはトレイメニューで自動起動を ON にしたときのみ `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` に 1 値のみ書き込み）

## アンインストール方法（どの方法でも T3 Code 本体には影響しません）

以下のいずれかから簡単にアンインストールできます（`T3CodeTray` 自身の設定・ログおよび登録済みの自動起動エントリを削除します）：
1. **スタートメニュー** → `T3 Code Tray` → **T3 Code Tray をアンインストール**
2. **通知領域アイコンを右クリック** → **アンインストール...**
3. PowerShell で `.\uninstall.ps1` を実行（`-KeepConfig` を付けると設定・ログを残します）

## ライセンス

[MIT License](./LICENSE) — 個人による非商用オープンソースプロジェクトとして公開しています。T3 Code 本体のバイナリやアイコンは同梱せず、実行時にローカル導入済みの T3 Code からアイコンを参照します。
