using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using STool.App.DesignSystem.Controls;
using STool.App.Services;

namespace STool.App.Views;

public partial class OcrResultWindow : Window
{
    private readonly Func<string, Task<bool>>? _copyTextAction;
    private readonly Action<string>? _sendToTranslateAction;

    public OcrResultWindow()
    {
        InitializeComponent();
    }

    public OcrResultWindow(
        string recognizedText,
        Func<string, Task<bool>> copyTextAction,
        Action<string> sendToTranslateAction) : this()
    {
        _copyTextAction = copyTextAction;
        _sendToTranslateAction = sendToTranslateAction;
        Icon = AppIconFactory.CreateAppIcon();
        ResultTextBox.Text = recognizedText;

        WindowChrome.PinToggled += pinned =>
            Feedback.Show(pinned ? "已置顶" : "已取消置顶", FeedbackTone.Normal);
        WindowChrome.CloseRequested += Close;

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        };
    }

    private void OnSendToTranslateClick(object? sender, RoutedEventArgs e)
    {
        var text = ResultTextBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(text)) return;

        _sendToTranslateAction?.Invoke(text);
        Close();
    }

    private async void OnCopyClick(object? sender, RoutedEventArgs e)
    {
        var text = ResultTextBox.Text ?? string.Empty;
        if (string.IsNullOrEmpty(text) || _copyTextAction is null) return;

        try
        {
            if (await _copyTextAction(text))
            {
                Feedback.Show("已复制", FeedbackTone.Normal);
            }
            else
            {
                Feedback.Show("剪贴板被占用，复制失败", FeedbackTone.Danger);
            }
        }
        catch (Exception ex)
        {
            Feedback.Show($"复制失败：{ex.Message}", FeedbackTone.Danger);
        }
    }
}
