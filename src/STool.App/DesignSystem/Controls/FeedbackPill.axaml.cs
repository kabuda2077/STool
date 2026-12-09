using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace STool.App.DesignSystem.Controls;

public enum FeedbackTone
{
    Normal,
    Success,
    Warning,
    Danger
}

/// <summary>
/// Unified in-window feedback pill (DESIGN.md §4.2):
/// - Positioned 44px above bottom edge
/// - Normal / Success: pure text with NO dot
/// - Warning: 6px amber dot; Danger: 6px red dot
/// </summary>
public partial class FeedbackPill : UserControl
{
    private static readonly IBrush WarningBrush = new SolidColorBrush(Color.Parse("#B45309"));
    private static readonly IBrush DangerBrush = new SolidColorBrush(Color.Parse("#C9372C"));

    private readonly DispatcherTimer _hideTimer;
    private readonly DispatcherTimer _collapseTimer;

    public FeedbackPill()
    {
        InitializeComponent();

        _collapseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _collapseTimer.Tick += (_, _) =>
        {
            _collapseTimer.Stop();
            if (PillHost.Opacity <= 0.01)
            {
                PillHost.IsVisible = false;
            }
        };

        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2400) };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            PillHost.Opacity = 0;
            _collapseTimer.Stop();
            _collapseTimer.Start();
        };
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _hideTimer.Stop();
        _collapseTimer.Stop();
    }

    public void Show(string message, FeedbackTone tone = FeedbackTone.Normal, int durationMs = 2400)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (VisualRoot is null) return;
            _hideTimer.Stop();
            _collapseTimer.Stop();

            MessageText.Text = message;
            switch (tone)
            {
                case FeedbackTone.Warning:
                    ToneDot.Fill = WarningBrush;
                    ToneDot.IsVisible = true;
                    break;
                case FeedbackTone.Danger:
                    ToneDot.Fill = DangerBrush;
                    ToneDot.IsVisible = true;
                    break;
                default:
                    // DESIGN.md §4.2: Normal and Success are strictly pure text without dot.
                    ToneDot.IsVisible = false;
                    break;
            }

            PillHost.IsVisible = true;
            PillHost.Opacity = 1;

            _hideTimer.Interval = TimeSpan.FromMilliseconds(durationMs);
            _hideTimer.Start();
        });
    }
}
