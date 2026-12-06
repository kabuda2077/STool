using STool.Core.Configuration;
using STool.Core.Security;
using STool.Core.Translation;

namespace STool.Core.Ocr;

public sealed class OcrService
{
    private readonly ConfigStore _configStore;
    private readonly PortableSecretProtector _protector;
    private readonly ILocalOcrProvider _localOcr;
    private readonly AiVisionOcrClient _aiVisionClient;

    public OcrService(
        ConfigStore configStore,
        PortableSecretProtector protector,
        ILocalOcrProvider localOcr,
        AiVisionOcrClient aiVisionClient)
    {
        _configStore = configStore;
        _protector = protector;
        _localOcr = localOcr;
        _aiVisionClient = aiVisionClient;
    }

    public async Task<OcrResult> RecognizeAsync(
        byte[] bgraPixels,
        int width,
        int height,
        byte[] encodedImageBytes,
        CancellationToken cancellationToken = default)
    {
        var cfg = _configStore.Current;
        if (cfg.RecognitionTranslation.OcrEngine == OcrEngineKind.WindowsLocal)
        {
            return await _localOcr.RecognizeAsync(bgraPixels, width, height, cancellationToken);
        }

        var profile = ResolveVisionProfile(cfg);
        if (profile is null)
        {
            if (cfg.RecognitionTranslation.FallbackToLocalOcr)
            {
                return await _localOcr.RecognizeAsync(bgraPixels, width, height, cancellationToken);
            }

            return OcrResult.Fail(OcrErrorKind.Configuration, "尚未配置 AI 视觉连接，请前往设置添加");
        }

        var secret = _protector.Unprotect(profile.EncryptedApiKey);
        if (!secret.IsSuccess || string.IsNullOrWhiteSpace(secret.Value))
        {
            if (cfg.RecognitionTranslation.FallbackToLocalOcr)
            {
                return await _localOcr.RecognizeAsync(bgraPixels, width, height, cancellationToken);
            }

            return OcrResult.Fail(OcrErrorKind.Configuration, secret.WarningMessage ?? $"连接「{profile.Name}」未填写 API Key");
        }

        var aiResult = await _aiVisionClient.RecognizeImageAsync(
            profile.BaseUrl,
            secret.Value,
            profile.VisionModel,
            encodedImageBytes,
            DetectImageMimeType(encodedImageBytes),
            cancellationToken);

        if (aiResult.Success || !cfg.RecognitionTranslation.FallbackToLocalOcr)
        {
            return aiResult;
        }

        return await _localOcr.RecognizeAsync(bgraPixels, width, height, cancellationToken);
    }

    private static AiConnectionProfile? ResolveVisionProfile(AppConfig cfg)
    {
        var id = cfg.RecognitionTranslation.OcrConnectionId;
        if (!string.IsNullOrWhiteSpace(id))
        {
            var exact = cfg.AiConnections.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.Ordinal));
            if (exact is not null) return exact;
        }

        return cfg.AiConnections.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.VisionModel));
    }

    public static string DetectImageMimeType(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            return "image/jpeg";
        }

        if (bytes.Length >= 12 &&
            bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F' &&
            bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
        {
            return "image/webp";
        }

        return "image/png";
    }
}

/// <summary>
/// Unified in-place screenshot translation pipeline (ARCHITECTURE.md §2.1):
/// Local OCR coordinates -> spatial line merge -> one-step AI denoise+translate (or Bing if AI not active).
/// Fatal auth/quota/network errors terminate immediately with zero blind retry/fallback cascades.
/// </summary>
public sealed class InPlaceTranslationPipeline
{
    private readonly ConfigStore _configStore;
    private readonly PortableSecretProtector _protector;
    private readonly ILocalOcrProvider _localOcr;
    private readonly AiVisionOcrClient _aiClient;
    private readonly BingTranslationClient _bingClient;

    public InPlaceTranslationPipeline(
        ConfigStore configStore,
        PortableSecretProtector protector,
        ILocalOcrProvider localOcr,
        AiVisionOcrClient aiClient,
        BingTranslationClient bingClient)
    {
        _configStore = configStore;
        _protector = protector;
        _localOcr = localOcr;
        _aiClient = aiClient;
        _bingClient = bingClient;
    }

    public async Task<InPlaceTranslationResult> TranslateInPlaceAsync(
        byte[] bgraPixels,
        int width,
        int height,
        CancellationToken cancellationToken = default)
    {
        var ocr = await _localOcr.RecognizeAsync(bgraPixels, width, height, cancellationToken);
        if (!ocr.Success || ocr.Lines.Count == 0)
        {
            return new InPlaceTranslationResult(
                false,
                [],
                string.Empty,
                ocr.ErrorMessage ?? "未识别到可翻译的文字");
        }

        var merged = OcrLineMerger.Merge(ocr.Lines);
        if (merged.Count == 0)
        {
            return new InPlaceTranslationResult(false, [], string.Empty, "未识别到可翻译的文字");
        }

        var combinedSource = string.Join("\n", merged.Select(m => m.Text));
        var cfg = _configStore.Current;
        var target = LanguageDetector.ResolveTarget(combinedSource, cfg.RecognitionTranslation.DefaultLanguage);

        try
        {
            var translatedTexts = new List<string>(merged.Count);
            var useAi = cfg.RecognitionTranslation.TranslationEngine == TranslationEngineKind.Ai;

            if (useAi)
            {
                var profile = ResolveTranslationProfile(cfg);
                if (profile is null)
                {
                    return new InPlaceTranslationResult(
                        false, [], string.Empty, "未配置 AI 翻译连接，请前往设置检查", TranslationErrorKind.Configuration);
                }

                var secret = _protector.Unprotect(profile.EncryptedApiKey);
                if (!secret.IsSuccess || string.IsNullOrWhiteSpace(secret.Value))
                {
                    return new InPlaceTranslationResult(
                        false, [], string.Empty, secret.WarningMessage ?? $"连接「{profile.Name}」未填写 API Key", TranslationErrorKind.Configuration);
                }

                var batch = await _aiClient.TranslateStructuredBlocksAsync(
                    profile.BaseUrl,
                    secret.Value,
                    profile.TranslationModel,
                    merged.Select(m => m.Text).ToList(),
                    target,
                    cancellationToken);

                translatedTexts.AddRange(batch);
            }
            else
            {
                // Translate merged blocks cleanly via Bing with separator sentinel (single roundtrip for speed)
                const string separator = "\n[[[STOOL_BLK]]]\n";
                var joined = string.Join(separator, merged.Select(m => m.Text));
                var translated = await _bingClient.TranslateAsync(joined, target.BingCode, cancellationToken);
                var parts = translated.Split("[[[STOOL_BLK]]]", StringSplitOptions.None);

                if (parts.Length == merged.Count)
                {
                    translatedTexts.AddRange(parts.Select(p => p.Trim()));
                }
                else
                {
                    // Clean individual block translation if separator was altered.
                    foreach (var blk in merged)
                    {
                        var single = await _bingClient.TranslateAsync(blk.Text, target.BingCode, cancellationToken);
                        translatedTexts.Add(single.Trim());
                    }
                }
            }

            var outputBlocks = new List<TranslatedTextBlock>(merged.Count);
            for (var i = 0; i < merged.Count; i++)
            {
                var tr = i < translatedTexts.Count && !string.IsNullOrWhiteSpace(translatedTexts[i])
                    ? translatedTexts[i]
                    : merged[i].Text;
                outputBlocks.Add(new TranslatedTextBlock(merged[i].Text, tr, merged[i].Bounds));
            }

            var combinedPlain = string.Join(Environment.NewLine, outputBlocks.Select(b => b.TranslatedText));
            return new InPlaceTranslationResult(true, outputBlocks, combinedPlain);
        }
        catch (TranslationException ex)
        {
            // Fatal auth/quota/network errors terminate immediately — NO blind fallback cascade.
            return new InPlaceTranslationResult(false, [], string.Empty, ex.Message, ex.Kind);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new InPlaceTranslationResult(false, [], string.Empty, $"原位翻译失败：{ex.Message}", TranslationErrorKind.NetworkOrService);
        }
    }

    private static AiConnectionProfile? ResolveTranslationProfile(AppConfig cfg)
    {
        var id = cfg.RecognitionTranslation.TranslationConnectionId;
        if (!string.IsNullOrWhiteSpace(id))
        {
            var exact = cfg.AiConnections.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.Ordinal));
            if (exact is not null) return exact;
        }

        return cfg.AiConnections.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.TranslationModel));
    }
}
