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
        if (bgraPixels.Length < (long)width * height * 4 || width <= 0 || height <= 0)
        {
            return CoreOcrResult.Fail(OcrErrorKind.NoTextDetected, "截图区域无效");
        }

        try
        {
            var engine = CreateBestAvailableEngine();
            if (engine is null)
            {
                return CoreOcrResult.Fail(
                    OcrErrorKind.EngineUnavailable,
                    "缺少本地 OCR 语言包，请安装或切换 AI 视觉");
            }

            var maxDim = (int)Math.Max(1u, OcrEngine.MaxImageDimension);
            var ocrPixels = bgraPixels;
            var ocrW = width;
            var ocrH = height;
            double scaleBackX = 1.0;
            double scaleBackY = 1.0;

            if (width > maxDim || height > maxDim)
            {
                var scale = (double)maxDim / Math.Max(width, height);
                ocrW = Math.Max(1, (int)Math.Floor(width * scale));
                ocrH = Math.Max(1, (int)Math.Floor(height * scale));
                ocrPixels = DownscaleBgraBilinear(bgraPixels, width, height, ocrW, ocrH);
                scaleBackX = (double)width / ocrW;
                scaleBackY = (double)height / ocrH;
            }

            using var bitmap = new SoftwareBitmap(BitmapPixelFormat.Bgra8, ocrW, ocrH, BitmapAlphaMode.Premultiplied);
            bitmap.CopyFromBuffer(ocrPixels.AsBuffer());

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
                    lines.Add(new OcrTextLine(
                        text,
                        new OcrBoundingBox(
                            minX * scaleBackX,
                            minY * scaleBackY,
                            (maxR - minX) * scaleBackX,
                            (maxB - minY) * scaleBackY)));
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

    private static byte[] DownscaleBgraBilinear(byte[] src, int srcW, int srcH, int dstW, int dstH)
    {
        var dst = new byte[dstW * dstH * 4];
        var xRatio = (double)srcW / dstW;
        var yRatio = (double)srcH / dstH;

        for (var y = 0; y < dstH; y++)
        {
            var sy = (y + 0.5) * yRatio - 0.5;
            var y0 = Math.Clamp((int)Math.Floor(sy), 0, srcH - 1);
            var y1 = Math.Clamp(y0 + 1, 0, srcH - 1);
            var fy = Math.Clamp(sy - y0, 0.0, 1.0);
            var row0 = y0 * srcW * 4;
            var row1 = y1 * srcW * 4;
            var dstRow = y * dstW * 4;

            for (var x = 0; x < dstW; x++)
            {
                var sx = (x + 0.5) * xRatio - 0.5;
                var x0 = Math.Clamp((int)Math.Floor(sx), 0, srcW - 1);
                var x1 = Math.Clamp(x0 + 1, 0, srcW - 1);
                var fx = Math.Clamp(sx - x0, 0.0, 1.0);

                var i00 = row0 + x0 * 4;
                var i10 = row0 + x1 * 4;
                var i01 = row1 + x0 * 4;
                var i11 = row1 + x1 * 4;
                var d = dstRow + x * 4;

                var w00 = (1.0 - fx) * (1.0 - fy);
                var w10 = fx * (1.0 - fy);
                var w01 = (1.0 - fx) * fy;
                var w11 = fx * fy;

                dst[d] = (byte)(src[i00] * w00 + src[i10] * w10 + src[i01] * w01 + src[i11] * w11);
                dst[d + 1] = (byte)(src[i00 + 1] * w00 + src[i10 + 1] * w10 + src[i01 + 1] * w01 + src[i11 + 1] * w11);
                dst[d + 2] = (byte)(src[i00 + 2] * w00 + src[i10 + 2] * w10 + src[i01 + 2] * w01 + src[i11 + 2] * w11);
                dst[d + 3] = 255;
            }
        }

        return dst;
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
