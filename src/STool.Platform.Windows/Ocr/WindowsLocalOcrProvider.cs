using System.Runtime.InteropServices.WindowsRuntime;
using STool.Core.Diagnostics;
using STool.Core.Ocr;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using CoreOcrResult = STool.Core.Ocr.OcrResult;

namespace STool.Platform.Windows.Ocr;

/// <summary>
/// Windows.Media.Ocr local provider (ARCHITECTURE.md §2.2):
/// - Picks best installed recognizer language automatically (never caches null engines).
/// - 0 recognized lines returns OcrResult.Fail(NoTextDetected), NEVER Success=true.
/// </summary>
public sealed class WindowsLocalOcrProvider : ILocalOcrProvider
{
    private readonly DiagnosticLogger _logger;

    public WindowsLocalOcrProvider(DiagnosticLogger logger)
    {
        _logger = logger;
    }

    public async Task<CoreOcrResult> RecognizeAsync(
        byte[] bgraPixels,
        int width,
        int height,
        CancellationToken cancellationToken = default)
    {
        if (bgraPixels.Length < width * height * 4 || width <= 0 || height <= 0)
        {
            return CoreOcrResult.Fail(OcrErrorKind.NoTextDetected, "截图区域无效");
        }

        var engine = CreateBestAvailableEngine();
        if (engine is null)
        {
            return CoreOcrResult.Fail(
                OcrErrorKind.EngineUnavailable,
                "当前系统未安装可用的 Windows 本地 OCR 语言包，请在系统设置中安装语言或切换 AI 视觉");
        }

        try
        {
            using var bitmap = new SoftwareBitmap(BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Premultiplied);
            bitmap.CopyFromBuffer(bgraPixels.AsBuffer());

            cancellationToken.ThrowIfCancellationRequested();
            var winResult = await engine.RecognizeAsync(bitmap).AsTask(cancellationToken);

            var lines = new List<OcrTextLine>();
            foreach (var line in winResult.Lines)
            {
                var text = line.Text?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(text) || line.Words.Count == 0)
                {
                    continue;
                }

                double minX = double.MaxValue, minY = double.MaxValue;
                double maxR = 0, maxB = 0;

                foreach (var word in line.Words)
                {
                    var r = word.BoundingRect;
                    if (r.X < minX) minX = r.X;
                    if (r.Y < minY) minY = r.Y;
                    if (r.X + r.Width > maxR) maxR = r.X + r.Width;
                    if (r.Y + r.Height > maxB) maxB = r.Y + r.Height;
                }

                if (maxR > minX && maxB > minY)
                {
                    lines.Add(new OcrTextLine(text, new OcrBoundingBox(minX, minY, maxR - minX, maxB - minY)));
                }
            }

            // ARCHITECTURE.md §2.2: 0 lines MUST NOT be reported as Success=true.
            if (lines.Count == 0)
            {
                return CoreOcrResult.Fail(OcrErrorKind.NoTextDetected, "未识别到文字");
            }

            var fullText = string.Join(Environment.NewLine, lines.Select(l => l.Text));
            return CoreOcrResult.Ok(fullText, lines);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Error("WindowsOcr", "Local OCR recognition failed", ex);
            return CoreOcrResult.Fail(OcrErrorKind.EngineUnavailable, $"本地文字识别失败：{ex.Message}");
        }
    }

    private static OcrEngine? CreateBestAvailableEngine()
    {
        // Try user profile language first; never permanently cache null engines.
        var fromProfile = OcrEngine.TryCreateFromUserProfileLanguages();
        if (fromProfile is not null)
        {
            return fromProfile;
        }

        var available = OcrEngine.AvailableRecognizerLanguages;
        if (available.Count == 0)
        {
            return null;
        }

        // Prefer Simplified Chinese, then English, then first installed language.
        var preferred =
            available.FirstOrDefault(l => l.LanguageTag.StartsWith("zh-Hans", StringComparison.OrdinalIgnoreCase)) ??
            available.FirstOrDefault(l => l.LanguageTag.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) ??
            available.FirstOrDefault(l => l.LanguageTag.StartsWith("en", StringComparison.OrdinalIgnoreCase)) ??
            available[0];

        return OcrEngine.TryCreateFromLanguage(new Language(preferred.LanguageTag));
    }
}
