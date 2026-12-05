using System.Net;
using System.Net.Http.Headers;
using System.Text;
using STool.Core.Configuration;
using STool.Core.Diagnostics;
using STool.Core.Translation;
using Xunit;

namespace STool.Core.Tests;

public sealed class TranslationClientsTests
{
    [Fact]
    public void Bing_DetectsHtmlCaptchaResponses()
    {
        Assert.True(BingTranslationClient.LooksLikeHtmlOrCaptcha("<!DOCTYPE html><html>captcha</html>", "text/html"));
        Assert.True(BingTranslationClient.LooksLikeHtmlOrCaptcha("  <html><body>blocked</body></html>", "application/json"));
        Assert.False(BingTranslationClient.LooksLikeHtmlOrCaptcha("""[{"translations":[{"text":"ok"}]}]""", "application/json"));
    }

    [Fact]
    public void Bing_ParsesValidResponseArray()
    {
        var translated = BingTranslationClient.ParseBingResponse("""[{"translations":[{"text":"你好世界","to":"zh-Hans"}]}]""");
        Assert.Equal("你好世界", translated);
    }

    [Fact]
    public async Task AiTranslationClient_StreamsSseDeltasAndFallsBackOn422()
    {
        var attempts = 0;
        var handler = new StubHandler((req, _) =>
        {
            attempts++;
            if (attempts == 1)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                {
                    Content = new StringContent("""{"error":{"message":"temperature not supported"}}""", Encoding.UTF8, "application/json")
                });
            }

            const string sse =
                "data: {\"choices\":[{\"delta\":{\"content\":\"你好\"}}]}\n\n" +
                ": keep-alive\n\n" +
                "data: {\"choices\":[{\"delta\":{\"content\":\"，世界\"}}]}\n\n" +
                "data: [DONE]\n\n";

            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8)
            };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(resp);
        });

        using var http = new HttpClient(handler);
        var logger = new DiagnosticLogger(new PortablePaths(Path.GetTempPath()));
        using var client = new AiTranslationClient(logger, http);

        var chunks = new List<string>();
        await foreach (var delta in client.StreamTranslateAsync(
                           "https://api.example.com/v1",
                           "sk-test",
                           "o3-mini",
                           "Hello, world",
                           new ResolvedTargetLanguage("zh-Hans", "简体中文", "中文")))
        {
            chunks.Add(delta);
        }

        Assert.Equal(2, attempts);
        Assert.Equal("你好，世界", string.Concat(chunks));
    }

    private sealed class StubHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            fn(request, cancellationToken);
    }
}
