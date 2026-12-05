using STool.Core.Configuration;

namespace STool.Core.Translation;

public enum DetectedScriptLanguage
{
    Unknown,
    Chinese,
    English,
    Japanese,
    Korean
}

public sealed record ResolvedTargetLanguage(
    string BingCode,
    string PromptName,
    string DisplayLabel);

public static class LanguageDetector
{
    public static DetectedScriptLanguage Detect(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return DetectedScriptLanguage.Unknown;
        }

        var kanaCount = 0;
        var hangulCount = 0;
        var cjkCount = 0;
        var latinCount = 0;

        foreach (var ch in text)
        {
            if (IsJapaneseKana(ch))
            {
                kanaCount++;
            }
            else if (IsKoreanHangul(ch))
            {
                hangulCount++;
            }
            else if (IsCjkIdeograph(ch))
            {
                cjkCount++;
            }
            else if (IsLatinLetter(ch))
            {
                latinCount++;
            }
        }

        var totalScript = kanaCount + hangulCount + cjkCount + latinCount;
        if (totalScript == 0)
        {
            return DetectedScriptLanguage.Unknown;
        }

        // ARCHITECTURE.md §2.1: Detect Japanese Kana and Korean Hangul BEFORE CJK/Latin ratio
        // so Japanese sentences containing Kanji are never misclassified as Chinese.
        if (kanaCount > 0 && (kanaCount >= 2 || (double)kanaCount / totalScript >= 0.03))
        {
            return DetectedScriptLanguage.Japanese;
        }

        if (hangulCount > 0 && (hangulCount >= 2 || hangulCount >= cjkCount))
        {
            return DetectedScriptLanguage.Korean;
        }

        if (cjkCount > 0)
        {
            if (latinCount == 0)
            {
                return DetectedScriptLanguage.Chinese;
            }

            // Mixed Chinese-English technical text with >= 20% CJK characters is treated as Chinese.
            var cjkRatio = (double)cjkCount / (cjkCount + latinCount);
            if (cjkRatio >= 0.20)
            {
                return DetectedScriptLanguage.Chinese;
            }
        }

        return latinCount > 0 ? DetectedScriptLanguage.English : DetectedScriptLanguage.Unknown;
    }

    public static ResolvedTargetLanguage ResolveTarget(string text, TranslationLanguageMode mode) => mode switch
    {
        TranslationLanguageMode.ToZh => new("zh-Hans", "简体中文", "中文"),
        TranslationLanguageMode.ToEn => new("en", "English", "英文"),
        TranslationLanguageMode.ToJa => new("ja", "日本語", "日文"),
        TranslationLanguageMode.ToKo => new("ko", "한국어", "韩文"),
        TranslationLanguageMode.AutoZhEn => Detect(text) == DetectedScriptLanguage.Chinese
            ? new("en", "English", "英文")
            : new("zh-Hans", "简体中文", "中文"),
        _ => new("zh-Hans", "简体中文", "中文")
    };

    private static bool IsJapaneseKana(char ch) =>
        (ch >= '\u3040' && ch <= '\u309F') || // Hiragana
        (ch >= '\u30A0' && ch <= '\u30FF') || // Katakana
        (ch >= '\u31F0' && ch <= '\u31FF') || // Katakana Phonetic Extensions
        (ch >= '\uFF66' && ch <= '\uFF9F');   // Halfwidth Katakana

    private static bool IsKoreanHangul(char ch) =>
        (ch >= '\uAC00' && ch <= '\uD7AF') || // Hangul Syllables
        (ch >= '\u1100' && ch <= '\u11FF') || // Hangul Jamo
        (ch >= '\u3130' && ch <= '\u318F');   // Hangul Compatibility Jamo

    private static bool IsCjkIdeograph(char ch) =>
        (ch >= '\u4E00' && ch <= '\u9FFF') || // CJK Unified Ideographs
        (ch >= '\u3400' && ch <= '\u4DBF');   // CJK Extension A

    private static bool IsLatinLetter(char ch) =>
        (ch >= 'A' && ch <= 'Z') ||
        (ch >= 'a' && ch <= 'z') ||
        (ch >= '\u00C0' && ch <= '\u024F');
}
