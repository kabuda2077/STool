using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using STool.App.Services;
using STool.App.ViewModels;
using STool.Platform.Windows;

namespace STool.App.Views;

[SuppressMessage("Design", "CA1001", Justification = "Bitmap is disposed when the window closes.")]
public partial class ImageQuickLookWindow : Window
{
    private readonly string _imagePath = string.Empty;
    private readonly Func<Task>? _copyAction;
    private Bitmap? _bitmap;
    private bool _isSavingDialogOpen;

    public ImageQuickLookWindow()
    {
        InitializeComponent();
        WindowPresentationHelper.AttachDpiHairlines(this);
    }

    public ImageQuickLookWindow(
        string imagePath,
        int width,
        int height,
        long byteSize,
        Func<Task> copyAction) : this()
    {
        _imagePath = imagePath;
        _copyAction = copyAction;

        MetaText.Text = $"{width} × {height} · {ClipboardItemViewModel.FormatBytes(byteSize)}";

        try
        {
            if (File.Exists(imagePath))
            {
                using var fs = File.OpenRead(imagePath);
                _bitmap = new Bitmap(fs);
                PreviewImage.Source = _bitmap;
            }
        }
        catch
        {
            _bitmap?.Dispose();
            _bitmap = null;
        }

        KeyDown += OnQuickLookKeyDown;
        if (TryGetPlatformHandle()?.Handle is { } preHwnd and not 0)
        {
            WindowsDwmHelper.DisableNativeFrame(preHwnd);
        }

        Opened += (_, _) =>
        {
            if (TryGetPlatformHandle()?.Handle is { } hwnd and not 0)
            {
                WindowsDwmHelper.DisableNativeFrame(hwnd);
            }
        };
        Deactivated += (_, _) =>
        {
            if (!_isSavingDialogOpen)
            {
                Close();
            }
        };
        Closed += (_, _) =>
        {
            PreviewImage.Source = null;
            _bitmap?.Dispose();
            _bitmap = null;
        };
    }

    private void OnQuickLookKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Escape or Key.Space)
        {
            e.Handled = true;
            Close();
        }
    }

    private async void OnCopyClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (_copyAction is not null)
            {
                await _copyAction();
            }
        }
        catch
        {
        }

        Close();
    }

    private async void OnSaveAsClick(object? sender, RoutedEventArgs e)
    {
        if (!File.Exists(_imagePath)) return;

        _isSavingDialogOpen = true;
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "另存为图片",
                SuggestedFileName = $"STool_{DateTime.Now:yyyyMMdd_HHmmss}.png",
                DefaultExtension = "png",
                FileTypeChoices =
                [
                    new FilePickerFileType("PNG 图片") { Patterns = ["*.png"] }
                ]
            });

            if (file is not null)
            {
                await using var src = File.OpenRead(_imagePath);
                await using var dst = await file.OpenWriteAsync();
                await src.CopyToAsync(dst);
            }
        }
        catch
        {
        }
        finally
        {
            _isSavingDialogOpen = false;
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
