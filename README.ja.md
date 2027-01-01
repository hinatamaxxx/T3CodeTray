# T3 Code Tray Companion (`T3CodeTray`)

[English (README.md)](./README.md) | **日本語**

> **Unofficial Windows Companion App** — T3 Code（Ping Labs / T3 Tools）とは無関係の個人開発オープンソースツールです。製品名・商標は各権利者に帰属します。

Windows 向けデスクトップ版 [T3 Code (`pingdotgg/t3code`)](https://github.com/pingdotgg/t3code) 用の軽量コンパニオンアプリ（.NET 10 / Windows 10・11）です。**グローバル入力フックなし・最小レジストリ設計・T3 Code 本体の改変なし**で動作します。

UI 言語は Windows の表示言語に合わせて **日本語 / 英語** を自動切替します（`config.json` の `"Language"` で手動固定も可能）。

## 本家 T3 Code（`0.1.19+` / 2027年1月時点）への仕様統合について

T3 Code 本体へ公式実装された機能は **`T3CodeTray` から削除して本家本体の機能へ委譲**しました：

- **× ボタンでトレイ格納（`keepRunningInTray`）** → **本家機能へ委譲**（`Settings → Labs → Keep running in tray`、[PR #65805](https://github.com/pingdotgg/t3code/pull/65805)）。これにより `T3CodeTray` 側の低レベル入力フック（`WH_MOUSE_LL`/`WH_KEYBOARD_LL`）を完全撤廃しました。
- **AI CLI 自動更新（`autoUpdateProviders`）** → **本家機能へ委譲**（`Settings → Providers → Automatically update provider CLIs`）。
- **中断スレッドの自動継続（`continueThreadsAfterServerUpdate`）** → **本家機能へ委譲**（既定 ON。アップデート・クラッシュ・PC 再起動後の中断スレッド自動再開に対応）。`AgentRecoveryManager` を `T3CodeTray` から削除しました。

### `T3CodeTray` が担う機能（本家デスクトップ版にまだ無い領域）

1. **Windows ログイン時の自動起動 ＆ トレイ隠蔽起動（オプトイン・最小レジストリ設計）**
   - 通常インストール時・通常起動時には**レジストリを一切書き込みません**（`HKCU\...\Uninstall` キーは作成しません）。
   - トレイメニューから「Windows ログイン時に自動起動」を ON（または `install.ps1 -Autostart` 指定）にしたときだけ、`HKCU\Software\Microsoft\Windows\CurrentVersion\Run` に 1 項目だけ登録し、OFF またはアンインストール時に即削除します。
   - 起動直後のウィンドウを静かに隠すため、本家のトレイ常駐と組み合わせてログイン時から静かに常駐できます。
2. **正常終了を見分けるクラッシュ自動再起動**
   - T3 Code メインプロセスのハンドルと終了コードを監視し、**本家のトレイメニュー「Quit」などからの正常終了（終了コード 0）では自動再起動しません**。
   - 異常終了（非 0）時だけ指数バックオフ＋クラッシュループ保護付きで自動再起動し、中断スレッドの再開は本家の `continueThreadsAfterServerUpdate` に委ねます。
3. **作業中・音声入力中・操作中を避けた自動アップデート（本家 `keepRunningInTray` 完全対応）**
   - 本家 [PR #53055](https://github.com/pingdotgg/t3code/pull/53055) がマージされるまでのつなぎとして、`%LOCALAPPDATA%\t3code-updater\pending` と GitHub Releases（`nightly` / `latest`）を確認し、安全な待機時にだけ自動適用します。
   - **`statev2.sqlite` 読み取り専用監視**: run / run_attempt / subagent（未配信結果含む）/ provider_turn / provider_thread / 承認・質問待ち / launch_workflow / effect_outbox / workflow / ターン後継続中のバックグラウンド `tool_call` がすべて 0 になるまで待機します。
   - **音声録音・操作ガード**: WASAPI（`eCapture`）・`GetForegroundWindow`・`GetLastInputInfo` で、T3 Code のマイク録音中・フォーカス中の外部音声入力・録音停止直後のクールダウン（60 秒）・前面操作中（180 秒）・直近フォーカス（60 秒）を検知し、入力や録音を絶対に中断しません。
   - **終了前の事前署名検証**: T3 Code を閉じる前に SHA-512 と **Windows Authenticode 署名（発行元 `T3 Tools Inc`）** を検証し、破損・未署名インストーラーによる無駄な再起動も防ぎます。
   - **本家 `keepRunningInTray` 対応**: `~/.t3/userdata/client-settings.json` の `keepRunningInTray: true` を自動判別し、本家のトレイ常駐が ON のままでも自動アップデート・手動再起動・完全終了が正しく動作します。

## 設定（`%LOCALAPPDATA%\T3CodeTray\config.json`）

> ※ `config.json` は起動時に読み込まれます。手動で編集する場合（`Language` の変更など）は、一度トレイを終了してから編集・再起動してください。旧設定キー（`CloseToTray`、`AutoUpdateAiClis`、`AutoResumeInterruptedAgents` 等）は安全に無視されます。

| キー | 既定値 | 範囲 | 説明 |
| --- | --- | --- | --- |
| `Language` | `null` | `"ja"`, `"en"`, `null` | UI 言語の明示指定（`null` で Windows の表示言語に自動追従） |
| `StartInTray` | `true` | | 起動時のウィンドウを隠してトレイで開始 |
| `AutoRestartOnCrash` | `true` | | 異常終了（終了コード非 0）時に自動再起動 |
| `AutoUpdateT3Code` | `true` | | T3 Code を安全な待機時に自動アップデート |
| `T3UpdateCheckIntervalMinutes` | `60` | 10–1440 | 更新確認の間隔（分） |
| `IdleGraceSecondsBeforeUpdate` | `30` | 30–600 | 作業・操作 0 がこの秒数続いたら適用 |
| `ForegroundUserIdleSeconds` | `180` | 30–1800 | T3 Code が前面表示中に自動適用を許可するまでの無操作秒数 |
| `RecentFocusGraceSeconds` | `60` | 10–600 | T3 Code からフォーカスを外した直後・録音停止直後の保護猶予（秒） |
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
