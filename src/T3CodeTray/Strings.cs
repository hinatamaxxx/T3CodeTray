using System.Globalization;

namespace T3CodeTray;

/// <summary>
/// Lightweight JA/EN localization following Windows UI language by default,
/// with optional explicit override via AppConfig.Language ("ja" or "en").
/// </summary>
public static class Strings
{
    private static volatile string? _languageOverride;

    public static void SetLanguage(string? language) =>
        _languageOverride = NormalizeLanguage(language);

    public static string? NormalizeLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return null;
        }

        var trimmed = language.Trim().ToLowerInvariant();
        if (trimmed.StartsWith("ja", StringComparison.Ordinal)) return "ja";
        if (trimmed.StartsWith("en", StringComparison.Ordinal)) return "en";
        return null;
    }

    public static bool IsJapanese => ResolveIsJapanese(_languageOverride, CultureInfo.CurrentUICulture);

    internal static bool ResolveIsJapanese(string? languageOverride, CultureInfo uiCulture)
    {
        var normalized = NormalizeLanguage(languageOverride);
        if (normalized is not null)
        {
            return normalized == "ja";
        }

        return string.Equals(uiCulture.TwoLetterISOLanguageName, "ja", StringComparison.OrdinalIgnoreCase);
    }

    public static string T(string ja, string en) => IsJapanese ? ja : en;

    public static string AgentResumePrompt => T(
        "T3 Code の再起動により前回の処理が中断されました。直前の作業状況（サブエージェントや変更ファイルを含む）を確認し、続きから自動で再開してください。",
        "Your previous run was interrupted by a T3 Code restart. Please check your recent progress (including any subagents and modified files) and resume from where you left off.");

    public static string UninstallConfirmTitle => T(
        "T3 Code Tray のアンインストール",
        "Uninstall T3 Code Tray");

    public static string UninstallConfirmBody => T(
        "T3 Code Tray をアンインストールしますか？\n\n" +
        "・自動起動登録、スタートメニュー、T3CodeTray の設定ファイルとログを削除します。\n" +
        "・T3 Code 本体および T3 Code の設定データには一切影響しません。",
        "Uninstall T3 Code Tray?\n\n" +
        "- Removes autostart registration, Start Menu shortcuts, and T3CodeTray's own config/logs.\n" +
        "- Does not touch T3 Code itself or any T3 Code data.");

    public static string UninstallCompleteBody => T(
        "T3 Code Tray をアンインストールしました。\nT3 Code 本体はそのままご利用いただけます。",
        "T3 Code Tray has been uninstalled.\nT3 Code itself was not modified and remains ready to use.");
}
