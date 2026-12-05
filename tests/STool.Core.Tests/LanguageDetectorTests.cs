using STool.Core.Configuration;
using STool.Core.Translation;
using Xunit;

namespace STool.Core.Tests;

public sealed class LanguageDetectorTests
{
    [Fact]
    public void Detect_JapaneseWithHeavyKanji_DetectsJapaneseBeforeChinese()
    {
        var result = LanguageDetector.Detect("日本語の漢字変換テストです。設計仕様を確認してください。");
        Assert.Equal(DetectedScriptLanguage.Japanese, result);
    }

    [Fact]
    public void Detect_KoreanHangul_DetectsKorean()
    {
        var result = LanguageDetector.Detect("안녕하세요, 번역 테스트입니다.");
        Assert.Equal(DetectedScriptLanguage.Korean, result);
    }

    [Fact]
    public void Detect_MixedChineseEnglishTechnicalText_DetectsChinese()
    {
        var result = LanguageDetector.Detect("使用 Avalonia UI 和 .NET 10 重构 STool 桌面客户端");
        Assert.Equal(DetectedScriptLanguage.Chinese, result);
    }

    [Fact]
    public void Detect_PureEnglishText_DetectsEnglish()
    {
        var result = LanguageDetector.Detect("Minimalist craft utility built with Avalonia UI.");
        Assert.Equal(DetectedScriptLanguage.English, result);
    }

    [Fact]
    public void ResolveTarget_AutoZhEn_FlipsBetweenChineseAndEnglish()
    {
        var zhToEn = LanguageDetector.ResolveTarget("你好世界", TranslationLanguageMode.AutoZhEn);
        var enToZh = LanguageDetector.ResolveTarget("Hello world", TranslationLanguageMode.AutoZhEn);
        var jaToZh = LanguageDetector.ResolveTarget("こんにちは世界", TranslationLanguageMode.AutoZhEn);

        Assert.Equal("en", zhToEn.BingCode);
        Assert.Equal("zh-Hans", enToZh.BingCode);
        Assert.Equal("zh-Hans", jaToZh.BingCode);
    }
}
