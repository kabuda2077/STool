using System.Runtime.CompilerServices;
using STool.Core.Configuration;
using STool.Core.Security;

namespace STool.Core.Translation;

public sealed class TranslationService
{
    private readonly ConfigStore _configStore;
    private readonly PortableSecretProtector _protector;
    private readonly BingTranslationClient _bingClient;
    private readonly AiTranslationClient _aiClient;

    public TranslationService(
        ConfigStore configStore,
        PortableSecretProtector protector,
        BingTranslationClient bingClient,
        AiTranslationClient aiClient)
    {
        _configStore = configStore;
        _protector = protector;
        _bingClient = bingClient;
        _aiClient = aiClient;
    }

    public async IAsyncEnumerable<string> TranslateAsync(
        string sourceText,
        TranslationEngineKind engine,
        TranslationLanguageMode languageMode,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceText))
        {
            yield break;
        }

        var target = LanguageDetector.ResolveTarget(sourceText, languageMode);

        if (engine == TranslationEngineKind.Bing)
        {
            var translated = await _bingClient.TranslateAsync(sourceText, target.BingCode, cancellationToken);
            yield return translated;
            yield break;
        }

        var config = _configStore.Current;
        var profile = ResolveAiTranslationProfile(config);
        if (profile is null)
        {
            throw new TranslationException(
                TranslationErrorKind.Configuration,
                "尚未配置可用的 AI 翻译连接，请前往设置添加或选择连接");
        }

        var secret = _protector.Unprotect(profile.EncryptedApiKey);
        if (!secret.IsSuccess)
        {
            throw new TranslationException(
                TranslationErrorKind.Configuration,
                secret.WarningMessage ?? "无法读取 AI 连接的 API Key，请前往设置检查");
        }

        if (string.IsNullOrWhiteSpace(secret.Value))
        {
            throw new TranslationException(
                TranslationErrorKind.Configuration,
                $"连接「{profile.Name}」尚未填写 API Key，请前往设置补充");
        }

        await foreach (var delta in _aiClient.StreamTranslateAsync(
                           profile.BaseUrl,
                           secret.Value,
                           profile.TranslationModel,
                           sourceText,
                           target,
                           cancellationToken))
        {
            yield return delta;
        }
    }

    private static AiConnectionProfile? ResolveAiTranslationProfile(AppConfig config)
    {
        var preferredId = config.RecognitionTranslation.TranslationConnectionId;
        if (!string.IsNullOrWhiteSpace(preferredId))
        {
            var exact = config.AiConnections.FirstOrDefault(c => string.Equals(c.Id, preferredId, StringComparison.Ordinal));
            if (exact is not null)
            {
                return exact;
            }
        }

        return config.AiConnections.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.TranslationModel));
    }
}
