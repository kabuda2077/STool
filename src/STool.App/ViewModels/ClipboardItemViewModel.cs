using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using STool.Core.Clipboard;

namespace STool.App.ViewModels;

public sealed partial class ClipboardItemViewModel : ObservableObject
{
    private static readonly IBrush StarFilledBrush = new SolidColorBrush(Color.Parse("#D97706"));
    private static readonly IBrush StarMutedBrush = new SolidColorBrush(Color.Parse("#787886"));

    public ClipboardItemViewModel(ClipboardRecord record, string? fullImagePath)
    {
        Record = record;
        FullImagePath = fullImagePath;
        _isFavorite = record.IsFavorite;

        if (record.Kind == ClipboardItemKind.Image && !string.IsNullOrEmpty(fullImagePath) && File.Exists(fullImagePath))
        {
            try
            {
                using var fs = File.OpenRead(fullImagePath);
                Thumbnail = Bitmap.DecodeToWidth(fs, 120);
            }
            catch
            {
                // Ignore unreadable thumbnail.
            }
        }
    }

    public ClipboardRecord Record { get; }
    public long Id => Record.Id;
    public ClipboardItemKind Kind => Record.Kind;
    public string? FullImagePath { get; }
    public Bitmap? Thumbnail { get; }

    public bool IsText => Kind == ClipboardItemKind.Text;
    public bool IsImage => Kind == ClipboardItemKind.Image;
    public bool IsFiles => Kind == ClipboardItemKind.Files;

    public string PrimaryText => Kind switch
    {
        ClipboardItemKind.Text => Record.PreviewText,
        ClipboardItemKind.Image => $"{Record.ImageWidth} × {Record.ImageHeight} · {FormatBytes(Record.ByteSize)}",
        ClipboardItemKind.Files => Record.PreviewText,
        _ => Record.PreviewText
    };

    public string SecondaryText => Kind switch
    {
        ClipboardItemKind.Files when Record.FilePaths.Count > 0 => Record.FilePaths[0],
        _ => string.Empty
    };

    public bool HasSecondaryLine => !string.IsNullOrEmpty(SecondaryText);

    public string MetadataText
    {
        get
        {
            var parts = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(Record.SourceApp))
            {
                parts.Add(Record.SourceApp);
            }

            parts.Add(FormatRelativeTime(Record.UpdatedAtUtc));

            if (Kind == ClipboardItemKind.Text)
            {
                parts.Add($"{Record.TextContent.Length} 字");
            }
            else if (Kind == ClipboardItemKind.Files && Record.ByteSize > 0)
            {
                parts.Add(FormatBytes(Record.ByteSize));
            }

            return string.Join(" · ", parts);
        }
    }

    [ObservableProperty] private bool _isFavorite;

    public IBrush StarBrush => IsFavorite ? StarFilledBrush : StarMutedBrush;

    partial void OnIsFavoriteChanged(bool value) => OnPropertyChanged(nameof(StarBrush));

    public static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / (1024.0 * 1024.0):0.##} MB"
    };

    private static string FormatRelativeTime(DateTimeOffset utc)
    {
        var diff = DateTimeOffset.UtcNow - utc;
        if (diff.TotalSeconds < 60) return "刚刚";
        if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes} 分钟前";
        if (diff.TotalHours < 24) return $"{(int)diff.TotalHours} 小时前";
        var local = utc.ToLocalTime();
        return local.Year == DateTime.Now.Year
            ? local.ToString("MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)
            : local.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
    }
}
