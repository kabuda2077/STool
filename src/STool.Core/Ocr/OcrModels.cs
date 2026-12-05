using STool.Core.Translation;

namespace STool.Core.Ocr;

public enum OcrErrorKind
{
    None,
    NoTextDetected,
    EngineUnavailable,
    Configuration,
    Authentication,
    RateLimitOrQuota,
    NetworkOrService
}

public readonly record struct OcrBoundingBox(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;

    public OcrBoundingBox Union(OcrBoundingBox other)
    {
        var minX = Math.Min(X, other.X);
        var minY = Math.Min(Y, other.Y);
        var maxR = Math.Max(Right, other.Right);
        var maxB = Math.Max(Bottom, other.Bottom);
        return new OcrBoundingBox(minX, minY, Math.Max(0, maxR - minX), Math.Max(0, maxB - minY));
    }
}

public sealed record OcrTextLine(string Text, OcrBoundingBox Bounds);

public sealed record OcrResult(
    bool Success,
    string FullText,
    IReadOnlyList<OcrTextLine> Lines,
    OcrErrorKind ErrorKind = OcrErrorKind.None,
    string? ErrorMessage = null)
{
    public static OcrResult Ok(string fullText, IReadOnlyList<OcrTextLine> lines) =>
        new(true, fullText, lines, OcrErrorKind.None, null);

    public static OcrResult Fail(OcrErrorKind kind, string message) =>
        new(false, string.Empty, [], kind, message);
}

public interface ILocalOcrProvider
{
    Task<OcrResult> RecognizeAsync(
        byte[] bgraPixels,
        int width,
        int height,
        CancellationToken cancellationToken = default);
}

public sealed record MergedOcrBlock(string Text, OcrBoundingBox Bounds);

public sealed record TranslatedTextBlock(
    string SourceText,
    string TranslatedText,
    OcrBoundingBox Bounds);

public sealed record InPlaceTranslationResult(
    bool Success,
    IReadOnlyList<TranslatedTextBlock> Blocks,
    string CombinedPlainText,
    string? ErrorMessage = null,
    TranslationErrorKind? ErrorKind = null);
