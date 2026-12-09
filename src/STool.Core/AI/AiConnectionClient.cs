using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using STool.Core.Diagnostics;

namespace STool.Core.AI;

public sealed record AiModelsResult(
    bool Success,
    IReadOnlyList<string> Models,
    string Message);

public sealed record AiTestResult(
    bool Success,
    long LatencyMs,
    string Message);

public sealed class AiConnectionClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly DiagnosticLogger _logger;
    private readonly bool _ownsHttpClient;

    public AiConnectionClient(DiagnosticLogger logger, HttpClient? httpClient = null)
    {
        _logger = logger;
        _ownsHttpClient = httpClient is null;
        _http = httpClient ?? new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        })
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    public static (bool Valid, string? NormalizedUrl, string? TrimmedKey, string? ErrorMessage) ValidateEndpoint(
        string? baseUrl,
        string? apiKey,
        bool requireKey = true)
    {
        var trimmedUrl = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(trimmedUrl))
        {
            return (false, null, null, "请先填写接口地址");
        }

        if (!Uri.TryCreate(trimmedUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrWhiteSpace(uri.Host))
        {
            return (false, null, null, "地址需以 http:// 或 https:// 开头");
        }

        var trimmedKey = (apiKey ?? string.Empty).Trim();
        if (requireKey && string.IsNullOrWhiteSpace(trimmedKey))
        {
            return (false, trimmedUrl, null, "请先填写 API Key");
        }

        return (true, trimmedUrl, trimmedKey, null);
    }

    public async Task<AiModelsResult> FetchModelsAsync(
        string baseUrl,
        string apiKey,
        CancellationToken cancellationToken = default)
    {
        var check = ValidateEndpoint(baseUrl, apiKey, requireKey: true);
        if (!check.Valid)
        {
            return new AiModelsResult(false, [], check.ErrorMessage!);
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{check.NormalizedUrl}/models");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", check.TrimmedKey);

            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var summary = SummarizeHttpError(response.StatusCode, body);
                _logger.Warn("AI", $"FetchModels failed ({(int)response.StatusCode}): {summary}");
                return new AiModelsResult(false, [], summary);
            }

            var models = ParseModelList(body);
            if (models.Count == 0)
            {
                return new AiModelsResult(false, [], "接口未返回可用模型列表");
            }

            return new AiModelsResult(true, models, $"已获取 {models.Count} 个模型");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.Warn("AI", "FetchModels timed out");
            return new AiModelsResult(false, [], "请求超时，请检查网络");
        }
        catch (HttpRequestException ex)
        {
            _logger.Error("AI", "FetchModels network error", ex);
            return new AiModelsResult(false, [], "无法连接服务器");
        }
        catch (Exception ex)
        {
            _logger.Error("AI", "FetchModels unexpected error", ex);
            return new AiModelsResult(false, [], $"获取模型失败：{ex.Message}");
        }
    }

    public async Task<AiTestResult> TestConnectionAsync(
        string baseUrl,
        string apiKey,
        string model,
        CancellationToken cancellationToken = default)
    {
        var check = ValidateEndpoint(baseUrl, apiKey, requireKey: true);
        if (!check.Valid)
        {
            return new AiTestResult(false, 0, check.ErrorMessage!);
        }

        var trimmedModel = (model ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmedModel))
        {
            return new AiTestResult(false, 0, "请先填写或选择一个模型");
        }

        var sw = Stopwatch.StartNew();
        try
        {
            // Try standard max_tokens first; fall back on 400/422 proxies or reasoning models that reject max_tokens.
            var payloads = new object[]
            {
                new
                {
                    model = trimmedModel,
                    messages = new[] { new { role = "user", content = "Reply OK." } },
                    max_tokens = 8,
                    stream = false
                },
                new
                {
                    model = trimmedModel,
                    messages = new[] { new { role = "user", content = "Reply OK." } },
                    stream = false
                }
            };

            HttpStatusCode lastStatus = 0;
            string lastBody = string.Empty;

            for (var i = 0; i < payloads.Length; i++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, $"{check.NormalizedUrl}/chat/completions");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", check.TrimmedKey);
                request.Content = new StringContent(JsonSerializer.Serialize(payloads[i]), Encoding.UTF8, "application/json");

                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                lastStatus = response.StatusCode;
                lastBody = body;

                if (response.IsSuccessStatusCode)
                {
                    sw.Stop();
                    return new AiTestResult(true, sw.ElapsedMilliseconds, $"连接正常 · {sw.ElapsedMilliseconds} ms");
                }

                if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity && i == 0)
                {
                    _logger.Info("AI", $"TestConnection retrying without max_tokens after HTTP {(int)response.StatusCode}");
                    continue;
                }

                break;
            }

            sw.Stop();
            var summary = SummarizeHttpError(lastStatus, lastBody);
            _logger.Warn("AI", $"TestConnection failed ({(int)lastStatus}): {summary}");
            return new AiTestResult(false, sw.ElapsedMilliseconds, summary);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            sw.Stop();
            throw;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            sw.Stop();
            return new AiTestResult(false, sw.ElapsedMilliseconds, "请求超时，请检查网络");
        }
        catch (HttpRequestException ex)
        {
            sw.Stop();
            _logger.Error("AI", "TestConnection network error", ex);
            return new AiTestResult(false, sw.ElapsedMilliseconds, "无法连接服务器");
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.Error("AI", "TestConnection unexpected error", ex);
            return new AiTestResult(false, sw.ElapsedMilliseconds, $"测试失败：{ex.Message}");
        }
    }

    public static IReadOnlyList<string> ParseModelList(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var set = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in data.EnumerateArray())
            {
                if (item.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
                {
                    var id = idProp.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(id))
                    {
                        set.Add(id);
                    }
                }
            }

            return [.. set];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string SummarizeHttpError(HttpStatusCode statusCode, string? responseBody)
    {
        var serverMessage = ExtractErrorMessage(responseBody);
        return statusCode switch
        {
            HttpStatusCode.Unauthorized => "401 API Key 无效",
            HttpStatusCode.Forbidden => "403 无权访问",
            HttpStatusCode.NotFound => "404 接口或模型不存在",
            HttpStatusCode.TooManyRequests => "429 请求限流或额度不足",
            >= HttpStatusCode.InternalServerError => $"{(int)statusCode} 服务端异常",
            _ => string.IsNullOrWhiteSpace(serverMessage)
                ? $"HTTP {(int)statusCode} 请求失败"
                : $"HTTP {(int)statusCode}：{serverMessage}"
        };
    }

    private static string? ExtractErrorMessage(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err))
            {
                if (err.ValueKind == JsonValueKind.Object &&
                    err.TryGetProperty("message", out var msg) &&
                    msg.ValueKind == JsonValueKind.String)
                {
                    return SanitizeServerMessage(msg.GetString());
                }

                if (err.ValueKind == JsonValueKind.String)
                {
                    return SanitizeServerMessage(err.GetString());
                }
            }
        }
        catch (JsonException)
        {
            // Ignore non-JSON error bodies.
        }

        return null;
    }

    private static string? SanitizeServerMessage(string? raw)
    {
        var s = raw?.Trim();
        if (string.IsNullOrEmpty(s)) return null;
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\b(sk|pk|key)-[A-Za-z0-9_\-]{8,}\b", "$1-***");
        return s.Length > 80 ? s[..80] + "…" : s;
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _http.Dispose();
        }
    }
}
