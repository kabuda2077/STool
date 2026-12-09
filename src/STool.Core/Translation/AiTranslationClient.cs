using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using STool.Core.AI;
using STool.Core.Diagnostics;

namespace STool.Core.Translation;

public enum TranslationErrorKind
{
    Configuration,
    Authentication,
    RateLimitOrQuota,
    NetworkOrService
}

public sealed class TranslationException(TranslationErrorKind kind, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public TranslationErrorKind Kind { get; } = kind;
}

public sealed class AiTranslationClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly DiagnosticLogger _logger;
    private readonly bool _ownsHttp;

    private static readonly TimeSpan SseLineReadTimeout = TimeSpan.FromSeconds(30);

    public AiTranslationClient(DiagnosticLogger logger, HttpClient? httpClient = null)
    {
        _logger = logger;
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        })
        {
            Timeout = TimeSpan.FromSeconds(90)
        };
    }

    public async IAsyncEnumerable<string> StreamTranslateAsync(
        string baseUrl,
        string apiKey,
        string model,
        string sourceText,
        ResolvedTargetLanguage target,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var check = AiConnectionClient.ValidateEndpoint(baseUrl, apiKey, requireKey: true);
        if (!check.Valid)
        {
            throw new TranslationException(TranslationErrorKind.Configuration, check.ErrorMessage!);
        }

        var trimmedModel = (model ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmedModel))
        {
            throw new TranslationException(TranslationErrorKind.Configuration, "当前 AI 连接未配置翻译模型");
        }

        var chunks = TextChunker.Split(sourceText, maxChars: 6000, maxUtf8Bytes: 14000);
        for (var c = 0; c < chunks.Count; c++)
        {
            if (c > 0)
            {
                yield return "\n";
            }

            await foreach (var delta in StreamSingleChunkAsync(
                               check.NormalizedUrl!,
                               check.TrimmedKey!,
                               trimmedModel,
                               chunks[c],
                               target,
                               cancellationToken))
            {
                yield return delta;
            }
        }
    }

    private async IAsyncEnumerable<string> StreamSingleChunkAsync(
        string normalizedUrl,
        string apiKey,
        string model,
        string chunk,
        ResolvedTargetLanguage target,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var systemPrompt =
            $"You are a precise professional translator. Translate the user's text into {target.PromptName}. " +
            "Preserve original paragraph breaks, inline code, and formatting. Output ONLY the translated text with no explanations or quotes.";

        var payloads = new object[]
        {
            new
            {
                model,
                messages = new[]
                {
                    new { role = "system", content = systemPrompt },
                    new { role = "user", content = chunk }
                },
                temperature = 0.2,
                stream = true
            },
            new
            {
                model,
                messages = new[]
                {
                    new { role = "system", content = systemPrompt },
                    new { role = "user", content = chunk }
                },
                stream = true
            }
        };

        HttpResponseMessage? response = null;
        try
        {
            for (var i = 0; i < payloads.Length; i++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, $"{normalizedUrl}/chat/completions");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                request.Content = new StringContent(JsonSerializer.Serialize(payloads[i]), Encoding.UTF8, "application/json");

                try
                {
                    response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (TaskCanceledException ex)
                {
                    throw new TranslationException(TranslationErrorKind.NetworkOrService, "请求超时，请检查网络", ex);
                }
                catch (HttpRequestException ex)
                {
                    throw new TranslationException(TranslationErrorKind.NetworkOrService, "无法连接 AI 服务", ex);
                }
                if (response.IsSuccessStatusCode)
                {
                    break;
                }

                var errBody = await response.Content.ReadAsStringAsync(cancellationToken);
                var statusCode = response.StatusCode;
                response.Dispose();
                response = null;

                if (statusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity && i == 0)
                {
                    _logger.Info("AiTranslate", $"Retrying without temperature after HTTP {(int)statusCode}");
                    continue;
                }

                var summary = AiConnectionClient.SummarizeHttpError(statusCode, errBody);
                _logger.Warn("AiTranslate", $"AI translation failed ({(int)statusCode}): {summary}");
                throw new TranslationException(ClassifyStatus(statusCode), summary);
            }

            if (response is null)
            {
                throw new TranslationException(TranslationErrorKind.NetworkOrService, "AI 翻译请求未能获得响应");
            }

            var contentType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
            if (contentType.Contains("application/json", StringComparison.OrdinalIgnoreCase))
            {
                // Some proxies ignore stream:true and return standard chat completion JSON.
                var json = await response.Content.ReadAsStringAsync(cancellationToken);
                var fullText = ExtractNonStreamingContent(json);
                if (!string.IsNullOrEmpty(fullText))
                {
                    yield return fullText;
                }

                yield break;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? line;
                using var lineTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                lineTimeoutCts.CancelAfter(SseLineReadTimeout);
                try
                {
                    line = await reader.ReadLineAsync(lineTimeoutCts.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TranslationException(TranslationErrorKind.NetworkOrService, "响应流超时，请重试");
                }

                if (line is null)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(line) || line.StartsWith(':'))
                {
                    continue;
                }

                if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var data = line[5..].Trim();
                if (string.IsNullOrEmpty(data) || string.Equals(data, "[DONE]", StringComparison.Ordinal))
                {
                    if (string.Equals(data, "[DONE]", StringComparison.Ordinal))
                    {
                        break;
                    }

                    continue;
                }

                var delta = ExtractSseDelta(data);
                if (!string.IsNullOrEmpty(delta))
                {
                    yield return delta;
                }
            }
        }
        finally
        {
            response?.Dispose();
        }
    }

    public static string? ExtractSseDelta(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
            {
                return null;
            }

            var first = choices[0];
            if (first.TryGetProperty("delta", out var delta) &&
                delta.ValueKind == JsonValueKind.Object &&
                delta.TryGetProperty("content", out var content) &&
                content.ValueKind == JsonValueKind.String)
            {
                return content.GetString();
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ExtractNonStreamingContent(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("choices", out var choices) &&
                choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() > 0 &&
                choices[0].TryGetProperty("message", out var msg) &&
                msg.TryGetProperty("content", out var content) &&
                content.ValueKind == JsonValueKind.String)
            {
                return content.GetString();
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    private static TranslationErrorKind ClassifyStatus(HttpStatusCode statusCode) => statusCode switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => TranslationErrorKind.Authentication,
        HttpStatusCode.TooManyRequests => TranslationErrorKind.RateLimitOrQuota,
        _ => TranslationErrorKind.NetworkOrService
    };

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }
}
