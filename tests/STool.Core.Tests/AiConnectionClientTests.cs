using System.Net;
using System.Text;
using STool.Core.AI;
using STool.Core.Configuration;
using STool.Core.Diagnostics;
using Xunit;

namespace STool.Core.Tests;

public sealed class AiConnectionClientTests
{
    [Fact]
    public void ValidateEndpoint_TrimsKeyAndNormalizesTrailingSlash()
    {
        var res = AiConnectionClient.ValidateEndpoint(" https://api.openai.com/v1/ ", "  sk-abc  ");

        Assert.True(res.Valid);
        Assert.Equal("https://api.openai.com/v1", res.NormalizedUrl);
        Assert.Equal("sk-abc", res.TrimmedKey);
    }

    [Fact]
    public void ValidateEndpoint_RejectsInvalidSchemeOrEmptyKey()
    {
        Assert.False(AiConnectionClient.ValidateEndpoint("ftp://example.com", "sk-1").Valid);
        Assert.False(AiConnectionClient.ValidateEndpoint("https://api.openai.com/v1", "   ").Valid);
        Assert.True(AiConnectionClient.ValidateEndpoint("https://api.openai.com/v1", "", requireKey: false).Valid);
    }

    [Fact]
    public void ParseModelList_ExtractsSortedUniqueIds()
    {
        const string json = """
        {
          "data": [
            { "id": "glm-4-plus" },
            { "id": "glm-4-flash" },
            { "id": "glm-4-flash" }
          ]
        }
        """;

        var models = AiConnectionClient.ParseModelList(json);

        Assert.Equal(["glm-4-flash", "glm-4-plus"], models);
    }

    [Fact]
    public async Task TestConnectionAsync_FallsBackWhenFirstPayloadReturns422()
    {
        var attempts = 0;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            attempts++;
            if (attempts == 1)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                {
                    Content = new StringContent("""{"error":{"message":"max_tokens unsupported"}}""", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"content":"OK"}}]}""", Encoding.UTF8, "application/json")
            });
        });

        using var http = new HttpClient(handler);
        var logger = new DiagnosticLogger(new PortablePaths(Path.GetTempPath()));
        using var client = new AiConnectionClient(logger, http);

        var result = await client.TestConnectionAsync("https://api.example.com/v1", " sk-key ", "o3-mini");

        Assert.True(result.Success);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public void SummarizeHttpError_FormatsCommonStatusCodesClearly()
    {
        Assert.Contains("401", AiConnectionClient.SummarizeHttpError(HttpStatusCode.Unauthorized, null));
        Assert.Contains("403", AiConnectionClient.SummarizeHttpError(HttpStatusCode.Forbidden, null));
        Assert.Contains("429", AiConnectionClient.SummarizeHttpError(HttpStatusCode.TooManyRequests, null));
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }
}
