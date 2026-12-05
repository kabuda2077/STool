using System.Text.Json;

namespace STool.Core.Clipboard;

public enum ClipboardItemKind
{
    Text = 0,
    Image = 1,
    Files = 2
}

public enum ClipboardFilterKind
{
    All = 0,
    Text = 1,
    Image = 2,
    Files = 3,
    Favorites = 4
}

public sealed record ClipboardRecord(
    long Id,
    ClipboardItemKind Kind,
    string TextContent,
    string PreviewText,
    IReadOnlyList<string> FilePaths,
    string? ImageRelativePath,
    int ImageWidth,
    int ImageHeight,
    long ByteSize,
    string ContentHash,
    string SourceApp,
    bool IsFavorite,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

public sealed record ClipboardCapturePayload(
    ClipboardItemKind Kind,
    string TextContent,
    IReadOnlyList<string> FilePaths,
    byte[]? ImagePngBytes,
    int ImageWidth,
    int ImageHeight,
    string SourceApp)
{
    public const int MaxImageBytes = 20 * 1024 * 1024;

    public static ClipboardCapturePayload FromText(string text, string sourceApp) =>
        new(ClipboardItemKind.Text, text, [], null, 0, 0, sourceApp);

    public static ClipboardCapturePayload FromImage(byte[] pngBytes, int width, int height, string sourceApp) =>
        new(ClipboardItemKind.Image, string.Empty, [], pngBytes, width, height, sourceApp);

    public static ClipboardCapturePayload FromFiles(IReadOnlyList<string> files, string sourceApp) =>
        new(ClipboardItemKind.Files, string.Empty, files, null, 0, 0, sourceApp);

    public string SerializeFilePaths() => JsonSerializer.Serialize(FilePaths);
}
