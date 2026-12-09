using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using STool.Core.AI;
using STool.Core.Diagnostics;
using STool.Core.Translation;

namespace STool.Core.Ocr;

public sealed class AiVisionOcrClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly DiagnosticLogger _logger;
    private readonly bool _ownsHttp;

    public AiVisionOcrClient(DiagnosticLogger logger, HttpClient? httpClient = null)
    {
        _logger = logger;
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        })
        {
            Timeout = TimeSpan.FromSeconds(60)
        };
    }

    public async Task<OcrResult> RecognizeImageAsync(
        string baseUrl,
        string apiKey,
        string visionModel,
        byte[] imageBytes,
        string mimeType = "image/png",
        CancellationToken cancellationToken = default)
    {
        var check = AiConnectionClient.ValidateEndpoint(baseUrl, apiKey, requireKey: true);
        if (!check.Valid)
        {
            return OcrResult.Fail(OcrErrorKind.Configuration, check.ErrorMessage!);
        }

        var trimmedModel = (visionModel ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmedModel))
        {
            return OcrResult.Fail(OcrErrorKind.Configuration, "当前 AI 连接未配置视觉模型");
        }

        var dataUri = $"data:{mimeType};base64,{Convert.ToBase64String(imageBytes)}";
        var payloads = new object[]
        {
            new
            {
                model = trimmedModel,
                messages = new object[]
                {
                    new
                    {
                        role = "user",
                        content = new object[]
                        {
                            new { type = "text", text = "Extract all readable text from this image accurately, preserving line breaks. Output ONLY the extracted text without explanations or markdown fences." },
                            new { type = "image_url", image_url = new { url = dataUri } }
                        }
                    }
                },
                temperature = 0.0,
                stream = false
            },
            new
            {
                model = trimmedModel,
                messages = new object[]
                {
                    new
                    {
                        role = "user",
                        content = new object[]
                        {
                            new { type = "text", text = "Extract all readable text from this image accurately, preserving line breaks. Output ONLY the extracted text without explanations or markdown fences." },
                            new { type = "image_url", image_url = new { url = dataUri } }
                        }
                    }
                },
                stream = false
            }
        };

        try
        {
            HttpStatusCode lastStatus = 0;
            string lastBody = string.Empty;

            for (var i = 0; i < payloads.Length; i++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{check.NormalizedUrl}/chat/completions");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", check.TrimmedKey);
                req.Content = new StringContent(JsonSerializer.Serialize(payloads[i]), Encoding.UTF8, "application/json");

                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                var body = await resp.Content.ReadAsStringAsync(cancellationToken);
                lastStatus = resp.StatusCode;
                lastBody = body;

                if (resp.IsSuccessStatusCode)
                {
                    var text = ExtractMessageContent(body)?.Trim() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        return OcrResult.Fail(OcrErrorKind.NoTextDetected, "未识别到文字");
                    }

                    var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                        .Select(l => new OcrTextLine(l.Trim(), new OcrBoundingBox(0, 0, 0, 0)))
                        .ToList();
                    return OcrResult.Ok(text, lines);
                }

                if (resp.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity && i == 0)
                {
                    continue;
                }

                break;
            }

            var summary = AiConnectionClient.SummarizeHttpError(lastStatus, lastBody);
            _logger.Warn("AiVisionOcr", $"Vision OCR failed ({(int)lastStatus}): {summary}");
            return OcrResult.Fail(ClassifyOcrStatus(lastStatus), summary);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return OcrResult.Fail(OcrErrorKind.NetworkOrService, "请求超时，请检查网络");
        }
        catch (HttpRequestException ex)
        {
            _logger.Error("AiVisionOcr", "Vision OCR network error", ex);
            return OcrResult.Fail(OcrErrorKind.NetworkOrService, "无法连接服务器");
        }
    }

    public async Task<IReadOnlyList<string>> TranslateStructuredBlocksAsync(
        string baseUrl,
        string apiKey,
        string model,
        IReadOnlyList<string> blocks,
        ResolvedTargetLanguage target,
        CancellationToken cancellationToken = default)
    {
        var check = AiConnectionClient.ValidateEndpoint(baseUrl, apiKey, requireKey: true);
        if (!check.Valid)
        {
            throw new TranslationException(TranslationErrorKind.Configuration, check.ErrorMessage!);
        }

        if (string.IsNullOrWhiteSpace(model))
        {
            throw new TranslationException(TranslationErrorKind.Configuration, "当前 AI 连接未配置翻译模型");
        }

        var numbered = blocks.Select((text, id) => new { id, text }).ToArray();
        var userJson = JsonSerializer.Serialize(numbered);
        var systemPrompt =
            $"You receive OCR text blocks as a JSON array of {{\"id\": number, \"text\": string}}. " +
            $"Fix minor OCR glitches and translate each item into {target.PromptName}. " +
            "Return ONLY a valid JSON array of {\"id\": number, \"translation\": string} matching every id in order. No markdown fences or commentary.";

        var payloads = new object[]
        {
            new
            {
                model = model.Trim(),
                messages = new[]
                {
                    new { role = "system", content = systemPrompt },
                    new { role = "user", content = userJson }
                },
                temperature = 0.2,
                stream = false
            },
            new
            {
                model = model.Trim(),
                messages = new[]
                {
                    new { role = "system", content = systemPrompt },
                    new { role = "user", content = userJson }
                },
                stream = false
            }
        };

        HttpStatusCode lastStatus = 0;
        string lastBody = string.Empty;

        for (var i = 0; i < payloads.Length; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{check.NormalizedUrl}/chat/completions");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", check.TrimmedKey);
            req.Content = new StringContent(JsonSerializer.Serialize(payloads[i]), Encoding.UTF8, "application/json");

            HttpResponseMessage resp;
            try
            {
                resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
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
                throw new TranslationException(TranslationErrorKind.NetworkOrService, "无法连接服务器", ex);
            }

            using (resp)
            {
                var body = await resp.Content.ReadAsStringAsync(cancellationToken);
                lastStatus = resp.StatusCode;
                lastBody = body;

                if (resp.IsSuccessStatusCode)
                {
                    var content = ExtractMessageContent(body) ?? string.Empty;
                    return ParseTranslatedBlocks(content, blocks.Count);
                }

                if (resp.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity && i == 0)
                {
                    continue;
                }

                break;
            }
        }

        var summary = AiConnectionClient.SummarizeHttpError(lastStatus, lastBody);
        var kind = lastStatus switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => TranslationErrorKind.Authentication,
            HttpStatusCode.TooManyRequests => TranslationErrorKind.RateLimitOrQuota,
            _ => TranslationErrorKind.NetworkOrService
        };
        throw new TranslationException(kind, summary);
    }

    public static IReadOnlyList<string> ParseTranslatedBlocks(string rawContent, int expectedCount)
    {
        var cleaned = rawContent.Trim();
        if (cleaned.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNl = cleaned.IndexOf('\n');
            if (firstNl > 0) cleaned = cleaned[(firstNl + 1)..];
            if (cleaned.EndsWith("```", StringComparison.Ordinal)) cleaned = cleaned[..^3];
            cleaned = cleaned.Trim();
        }

        var startBracket = cleaned.IndexOf('[');
        var endBracket = cleaned.LastIndexOf(']');
        if (startBracket >= 0 && endBracket > startBracket)
        {
            cleaned = cleaned[startBracket..(endBracket + 1)];
        }

        var result = new string[expectedCount];
        try
        {
            using var doc = JsonDocument.Parse(cleaned);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                var idx = 0;
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.Object)
                    {
                        var id = el.TryGetProperty("id", out var idProp) && idProp.TryGetInt32(out var parsedId)
                            ? parsedId
                            : idx;
                        var text = el.TryGetProperty("translation", out var trProp) && trProp.ValueKind == JsonValueKind.String
                                ? trProp.GetString()
                            : el.TryGetProperty("text", out var txProp) && txProp.ValueKind == JsonValueKind.String
                                ? txProp.GetString()
                            : null;
                        if (id >= 0 && id < expectedCount && !string.IsNullOrWhiteSpace(text))
                        {
                            result[id] = text.Trim();
                        }
                    }
                    else if (el.ValueKind == JsonValueKind.String && idx < expectedCount)
                    {
                        result[idx] = el.GetString()?.Trim() ?? string.Empty;
                    }

                    idx++;
                }
            }
        }
        catch (JsonException)
        {
            // Fallback: split lines cleanly if model didn't honor JSON strictly.
            var lines = rawContent.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < Math.Min(expectedCount, lines.Length); i++)
            {
                result[i] = lines[i].Trim();
            }
        }

        return result;
    }

    private static string? ExtractMessageContent(string json)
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

    private static OcrErrorKind ClassifyOcrStatus(HttpStatusCode code) => code switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => OcrErrorKind.Authentication,
        HttpStatusCode.TooManyRequests => OcrErrorKind.RateLimitOrQuota,
        _ => OcrErrorKind.NetworkOrService
    };

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }
}
