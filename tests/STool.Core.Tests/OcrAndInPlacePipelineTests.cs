using System.Net;
using System.Text;
using STool.Core.Configuration;
using STool.Core.Diagnostics;
using STool.Core.Ocr;
using STool.Core.Security;
using STool.Core.Translation;
using Xunit;

namespace STool.Core.Tests;

public sealed class OcrAndInPlacePipelineTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "STool_OcrTests_" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void OcrLineMerger_MergesParagraphLinesButKeepsSideBySideColumnsSeparate()
    {
        var lines = new List<OcrTextLine>
        {
            new("Hello world", new OcrBoundingBox(10, 10, 120, 20)),
            new("second line", new OcrBoundingBox(10, 36, 115, 20)),
            new("Right column", new OcrBoundingBox(300, 12, 130, 20))
        };

        var merged = OcrLineMerger.Merge(lines);

        Assert.Equal(2, merged.Count);
        Assert.Equal("Hello world second line", merged[0].Text);
        Assert.Equal("Right column", merged[1].Text);
    }

    [Fact]
    public void ParseTranslatedBlocks_StripsMarkdownFencesAndMatchesIds()
    {
        const string raw = """
            ```json
            [
              {"id": 1, "translation": "第二段"},
              {"id": 0, "translation": "第一段"}
            ]
            ```
            """;

        var parsed = AiVisionOcrClient.ParseTranslatedBlocks(raw, 2);

        Assert.Equal(["第一段", "第二段"], parsed);
    }

    [Fact]
    public async Task InPlacePipeline_Fatal401AuthError_TerminatesImmediatelyWithoutFallback()
    {
        var paths = new PortablePaths(_tempRoot);
        var logger = new DiagnosticLogger(paths);
        var protector = new PortableSecretProtector(paths);
        var store = new ConfigStore(paths);

        var cfg = AppConfig.CreateDefault();
        cfg.RecognitionTranslation.TranslationEngine = TranslationEngineKind.Ai;
        cfg.AiConnections.Add(new AiConnectionProfile
        {
            Id = "conn1",
            Name = "TestAI",
            BaseUrl = "https://api.example.com/v1",
            EncryptedApiKey = protector.Protect("sk-bad-key"),
            TranslationModel = "gpt-4o-mini"
        });
        cfg.RecognitionTranslation.TranslationConnectionId = "conn1";
        store.Save(cfg);

        var aiCalls = 0;
        var bingCalls = 0;

        using var aiHttp = new HttpClient(new StubHandler((_, _) =>
        {
            aiCalls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("""{"error":{"message":"invalid api key"}}""", Encoding.UTF8, "application/json")
            });
        }));
        using var bingHttp = new HttpClient(new StubHandler((_, _) =>
        {
            bingCalls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));

        using var aiClient = new AiVisionOcrClient(logger, aiHttp);
        using var bingClient = new BingTranslationClient(logger, bingHttp);
        var fakeLocalOcr = new StubLocalOcr(OcrResult.Ok("Hello", [new OcrTextLine("Hello", new OcrBoundingBox(0, 0, 50, 20))]));

        var pipeline = new InPlaceTranslationPipeline(store, protector, fakeLocalOcr, aiClient, bingClient);
        var result = await pipeline.TranslateInPlaceAsync(new byte[16], 2, 2);

        Assert.False(result.Success);
        Assert.Equal(TranslationErrorKind.Authentication, result.ErrorKind);
        Assert.Equal(1, aiCalls);
        Assert.Equal(0, bingCalls);
    }

    [Fact]
    public async Task InPlacePipeline_ZeroLinesFromLocalOcr_ReturnsFailureImmediately()
    {
        var paths = new PortablePaths(_tempRoot);
        var logger = new DiagnosticLogger(paths);
        var protector = new PortableSecretProtector(paths);
        var store = new ConfigStore(paths);

        using var aiClient = new AiVisionOcrClient(logger);
        using var bingClient = new BingTranslationClient(logger);
        var emptyOcr = new StubLocalOcr(OcrResult.Fail(OcrErrorKind.NoTextDetected, "未识别到文字"));

        var pipeline = new InPlaceTranslationPipeline(store, protector, emptyOcr, aiClient, bingClient);
        var result = await pipeline.TranslateInPlaceAsync(new byte[16], 2, 2);

        Assert.False(result.Success);
        Assert.Empty(result.Blocks);
    }

    [Fact]
    public async Task OcrService_AiVision_DetectsJpegMimeTypeFromEncodedBytes()
    {
        var paths = new PortablePaths(_tempRoot);
        var logger = new DiagnosticLogger(paths);
        var protector = new PortableSecretProtector(paths);
        var store = new ConfigStore(paths);

        var cfg = AppConfig.CreateDefault();
        cfg.RecognitionTranslation.OcrEngine = OcrEngineKind.AiVision;
        cfg.RecognitionTranslation.FallbackToLocalOcr = false;
        cfg.AiConnections.Add(new AiConnectionProfile
        {
            Id = "vision1",
            Name = "VisionAI",
            BaseUrl = "https://api.example.com/v1",
            EncryptedApiKey = protector.Protect("sk-valid-key"),
            VisionModel = "qwen-vl-ocr"
        });
        cfg.RecognitionTranslation.OcrConnectionId = "vision1";
        store.Save(cfg);

        string? capturedBody = null;
        using var http = new HttpClient(new StubHandler(async (req, ct) =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"choices":[{"message":{"content":"识别成功"}}]}""",
                    Encoding.UTF8,
                    "application/json")
            };
        }));

        using var aiVision = new AiVisionOcrClient(logger, http);
        var service = new OcrService(
            store,
            protector,
            new StubLocalOcr(OcrResult.Fail(OcrErrorKind.NoTextDetected, "unused")),
            aiVision);

        var fakeJpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10 };
        var result = await service.RecognizeAsync(new byte[16], 2, 2, fakeJpeg);

        Assert.True(result.Success);
        Assert.Equal("识别成功", result.FullText);
        Assert.NotNull(capturedBody);
        Assert.Contains("data:image/jpeg;base64,", capturedBody, StringComparison.Ordinal);
        Assert.Equal("image/png", OcrService.DetectImageMimeType([0x89, 0x50, 0x4E, 0x47]));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
        }
    }

    private sealed class StubLocalOcr(OcrResult result) : ILocalOcrProvider
    {
        public Task<OcrResult> RecognizeAsync(byte[] bgraPixels, int width, int height, CancellationToken cancellationToken = default) =>
            Task.FromResult(result);
    }

    private sealed class StubHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }
}
