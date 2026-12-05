using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using STool.Core.Diagnostics;

namespace STool.Core.Translation;

public sealed class BingTranslationClient : IDisposable
{
    private const string AuthUrl = "https://edge.microsoft.com/translate/auth";
    private const string TranslateBaseUrl = "https://api-edge.cognitive.microsofttranslator.com/translate?api-version=3.0&to=";

    private readonly HttpClient _http;
    private readonly DiagnosticLogger _logger;
    private readonly bool _ownsHttp;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly SemaphoreSlim _concurrencyGate = new(2, 2);

    private string? _cachedToken;
    private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;

    public BingTranslationClient(DiagnosticLogger logger, HttpClient? httpClient = null)
    {
        _logger = logger;
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
    }

    public async Task<string> TranslateAsync(
        string text,
        string targetBingCode,
        CancellationToken cancellationToken = default)
    {
        var chunks = TextChunker.Split(text, maxChars: 1800, maxUtf8Bytes: 3800);
        if (chunks.Count == 0)
        {
            return string.Empty;
        }

        var token = await GetAuthTokenAsync(forceRefresh: false, cancellationToken);
        var results = new string[chunks.Count];

        var tasks = chunks.Select(async (chunk, index) =>
        {
            await _concurrencyGate.WaitAsync(cancellationToken);
            try
            {
                results[index] = await TranslateChunkWithRetryAsync(chunk, targetBingCode, token, cancellationToken);
            }
            finally
            {
                _concurrencyGate.Release();
            }
        });

        await Task.WhenAll(tasks);
        return string.Concat(results);
    }

    private async Task<string> TranslateChunkWithRetryAsync(
        string chunk,
        string targetCode,
        string initialToken,
        CancellationToken cancellationToken)
    {
        var token = initialToken;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, TranslateBaseUrl + Uri.EscapeDataString(targetCode));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
            request.Content = new StringContent(
                JsonSerializer.Serialize(new[] { new { Text = chunk } }),
                Encoding.UTF8,
                "application/json");

            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (LooksLikeHtmlOrCaptcha(body, response.Content.Headers.ContentType?.MediaType))
            {
                _logger.Warn("BingTranslate", "Received HTML/captcha page from Bing endpoint.");
                throw new TranslationException(
                    TranslationErrorKind.NetworkOrService,
                    "Bing 翻译暂时受限或返回异常页面，请稍后重试或切换 AI 翻译");
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden && attempt == 0)
            {
                token = await GetAuthTokenAsync(forceRefresh: true, cancellationToken);
                continue;
            }

            if ((response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500) && attempt < 2)
            {
                await Task.Delay(350 * (attempt + 1), cancellationToken);
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new TranslationException(
                    TranslationErrorKind.NetworkOrService,
                    $"Bing 翻译请求失败（HTTP {(int)response.StatusCode}）");
            }

            return ParseBingResponse(body);
        }

        throw new TranslationException(TranslationErrorKind.NetworkOrService, "Bing 翻译重试失败，请稍后再试");
    }

    private async Task<string> GetAuthTokenAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        if (!forceRefresh && !string.IsNullOrEmpty(_cachedToken) && DateTimeOffset.UtcNow < _tokenExpiresAt)
        {
            return _cachedToken;
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!forceRefresh && !string.IsNullOrEmpty(_cachedToken) && DateTimeOffset.UtcNow < _tokenExpiresAt)
            {
                return _cachedToken;
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, AuthUrl);
            req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var tokenText = (await resp.Content.ReadAsStringAsync(cancellationToken)).Trim();

            if (!resp.IsSuccessStatusCode || string.IsNullOrWhiteSpace(tokenText) || LooksLikeHtmlOrCaptcha(tokenText, resp.Content.Headers.ContentType?.MediaType))
            {
                throw new TranslationException(
                    TranslationErrorKind.NetworkOrService,
                    "无法获取 Bing 翻译访问令牌，请检查网络或切换 AI 翻译");
            }

            _cachedToken = tokenText;
            _tokenExpiresAt = DateTimeOffset.UtcNow.AddMinutes(8);
            return tokenText;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    public static bool LooksLikeHtmlOrCaptcha(string? body, string? mediaType)
    {
        if (!string.IsNullOrEmpty(mediaType) && mediaType.Contains("html", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(body)) return false;
        var span = body.AsSpan().TrimStart();
        return span.StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) ||
               span.StartsWith("<html", StringComparison.OrdinalIgnoreCase) ||
               span.StartsWith("<head", StringComparison.OrdinalIgnoreCase);
    }

    public static string ParseBingResponse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            {
                throw new TranslationException(TranslationErrorKind.NetworkOrService, "Bing 翻译返回格式异常");
            }

            var first = doc.RootElement[0];
            if (!first.TryGetProperty("translations", out var translations) ||
                translations.ValueKind != JsonValueKind.Array ||
                translations.GetArrayLength() == 0)
            {
                throw new TranslationException(TranslationErrorKind.NetworkOrService, "Bing 翻译未返回有效译文");
            }

            return translations[0].GetProperty("text").GetString() ?? string.Empty;
        }
        catch (JsonException)
        {
            throw new TranslationException(TranslationErrorKind.NetworkOrService, "Bing 翻译返回了无法解析的内容");
        }
    }

    public void Dispose()
    {
        _tokenLock.Dispose();
        _concurrencyGate.Dispose();
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }
}
