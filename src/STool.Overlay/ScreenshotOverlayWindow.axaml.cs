using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using STool.Core.Ocr;
using STool.Platform.Windows;
using STool.Platform.Windows.Capture;

namespace STool.Overlay;

public sealed record ScreenshotSessionCallbacks(
    Func<byte[], Task<bool>> CopyImagePngAsync,
    Func<string, Task<bool>> CopyTextAsync,
    Action<OcrResult> OnOcrCompleted,
    Func<byte[], int, int, byte[], CancellationToken, Task<OcrResult>> RunOcrAsync,
    Func<byte[], int, int, CancellationToken, Task<InPlaceTranslationResult>> RunInPlaceTranslateAsync,
    Action<string, bool>? ShowSystemFeedback = null);

[SuppressMessage("Design", "CA1001", Justification = "Resources are disposed when overlay closes.")]
public partial class ScreenshotOverlayWindow : Window
{
    private enum DragMode
    {
        None,
        NewSelection,
        MoveSelection,
        ResizeN, ResizeS, ResizeW, ResizeE,
        ResizeNW, ResizeNE, ResizeSW, ResizeSE,
        DrawAnnotation
    }

    private static readonly IBrush InkBrush = new SolidColorBrush(Color.Parse("#18181D"));
    private static readonly IBrush AccentBrush = new SolidColorBrush(Color.Parse("#0066CC"));
    private static readonly IBrush WarningBrush = new SolidColorBrush(Color.Parse("#B45309"));
    private static readonly IBrush DangerBrush = new SolidColorBrush(Color.Parse("#C9372C"));

    private readonly CapturedDesktopFrame? _frame;
    private readonly IReadOnlyList<PhysicalRect> _snapRects = [];
    private readonly ScreenshotSessionCallbacks? _callbacks;
    private readonly AnnotationHistory _history = new();

    private WriteableBitmap? _desktopBitmap;
    private GlobalEscHook? _escHook;
    private CancellationTokenSource? _asyncTaskCts;

    private PhysicalRect? _selection;
    private DragMode _dragMode = DragMode.None;
    private Point _dragStartPhys;
    private PhysicalRect _dragOriginSelection = new(0, 0, 0, 0);

    private AnnotationTool _activeTool = AnnotationTool.None;
    private AnnotationSize _activeSize = AnnotationSize.Medium;
    private Color _activeColor = AnnotationPalette.Colors[0];
    private static readonly Cursor CrossCursor = new(StandardCursorType.Cross);
    private static readonly Cursor ArrowCursor = new(StandardCursorType.Arrow);
    private static readonly Cursor IbeamCursor = new(StandardCursorType.Ibeam);
    private static readonly Cursor TopLeftCursor = new(StandardCursorType.TopLeftCorner);
    private static readonly Cursor TopRightCursor = new(StandardCursorType.TopRightCorner);
    private static readonly Cursor SizeNsCursor = new(StandardCursorType.SizeNorthSouth);
    private static readonly Cursor SizeWeCursor = new(StandardCursorType.SizeWestEast);
    private static readonly Cursor SizeAllCursor = new(StandardCursorType.SizeAll);

    private readonly Action<PinWindow>? _onPinWindowCreated;
    private AnnotationItem? _inProgressAnnotation;
    private Point _pendingTextPhys;

    private InPlaceTranslationResult? _inPlaceResult;
    private bool _showInPlaceOverlay;
    private bool _isBusy;
    private bool _isClosing;
    private bool _isCloaked;
    private IDisposable? _uncloakFallbackTimer;

    public ScreenshotOverlayWindow()
    {
        InitializeComponent();
    }

    public ScreenshotOverlayWindow(
        CapturedDesktopFrame frame,
        IReadOnlyList<PhysicalRect> snapRects,
        ScreenshotSessionCallbacks callbacks,
        Action<PinWindow>? onPinWindowCreated = null) : this()
    {
        _frame = frame;
        _snapRects = snapRects;
        _callbacks = callbacks;
        _onPinWindowCreated = onPinWindowCreated;

        _desktopBitmap = AnnotationRenderer.CreateBitmapFromBgra(frame.BgraPixels, frame.Width, frame.Height);
        CaptureCanvas.DesktopFrame = frame;
        CaptureCanvas.DesktopBitmap = _desktopBitmap;
        CaptureCanvas.CommittedAnnotations = _history.Items;
        CaptureCanvas.ShowMagnifier = true;

        // Pre-populate cursor position & initial hovered window snap BEFORE Show()
        // so frame 1 renders directly in the snapped state (no full-dark -> bright-cutout bounce).
        if (WindowSnapService.TryGetCursorPosition() is { } cursor)
        {
            var px = Math.Clamp(cursor.X - frame.VirtualLeft, 0, Math.Max(0, frame.Width - 1));
            var py = Math.Clamp(cursor.Y - frame.VirtualTop, 0, Math.Max(0, frame.Height - 1));
            CaptureCanvas.PointerPhysical = new Point(px, py);
            CaptureCanvas.HoverSnapRect = FindSnapRectAt(px, py);
        }

        // Pre-configure position, logical dimensions, and DWM attributes BEFORE Show()
        // to eliminate post-show resize jumps, DWM fade/zoom transitions, and black-frame flash.
        var initialScale = ResolveInitialScale(frame.VirtualLeft, frame.VirtualTop);
        ApplyFrameLayout(frame, initialScale);
        SetCursorIfChanged(CrossCursor);
        Position = new PixelPoint(frame.VirtualLeft, frame.VirtualTop);
        if (TryGetPlatformHandle() is { Handle: var preShowHwnd } && preShowHwnd != 0)
        {
            WindowsDwmHelper.DisableNativeFrame(preShowHwnd);
            _isCloaked = WindowsDwmHelper.SetCloaked(preShowHwnd, true);
        }

        CaptureCanvas.FirstFrameRendered += OnFirstFrameRendered;

        BuildColorDots();
        UpdateToolbarVisuals();

        Opened += OnOverlayOpened;
        Closed += OnOverlayClosed;
        Deactivated += OnOverlayDeactivated;
        PointerPressed += OnOverlayPointerPressed;
        PointerMoved += OnOverlayPointerMoved;
        PointerReleased += OnOverlayPointerReleased;
        PointerCaptureLost += OnOverlayPointerCaptureLost;
        KeyDown += OnOverlayKeyDown;
        KeyUp += OnOverlayKeyUp;

        InlineTextBox.KeyDown += OnInlineTextBoxKeyDown;
        InlineTextBox.LostFocus += (_, _) => CommitInlineText();
    }

    private double CurrentScale => Math.Max(0.25, RenderScaling);

    private double ResolveInitialScale(int virtualLeft, int virtualTop)
    {
        var screen = Screens.ScreenFromPoint(new PixelPoint(virtualLeft, virtualTop)) ?? Screens.Primary;
        var scaling = screen?.Scaling ?? RenderScaling;
        return Math.Max(0.25, scaling);
    }

    private void ApplyFrameLayout(CapturedDesktopFrame frame, double scale)
    {
        var logicalW = frame.Width / scale;
        var logicalH = frame.Height / scale;
        Width = logicalW;
        Height = logicalH;
        CaptureCanvas.Width = logicalW;
        CaptureCanvas.Height = logicalH;
        CaptureCanvas.PixelScale = scale;
    }

    private void OnOverlayOpened(object? sender, EventArgs e)
    {
        if (_frame is null) return;

        var scale = CurrentScale;
        if (Math.Abs(scale - CaptureCanvas.PixelScale) > 0.001)
        {
            ApplyFrameLayout(_frame, scale);
            CaptureCanvas.InvalidateVisual();
        }

        // Acquire foreground activation cleanly + ensure Win11 DWM frame disabled + install global WH_KEYBOARD_LL Esc fallback.
        if (TryGetPlatformHandle() is { Handle: var hwnd } && hwnd != 0)
        {
            WindowsDwmHelper.DisableNativeFrame(hwnd);
            if (!_isCloaked)
            {
                GlobalEscHook.EnsureForeground(hwnd);
            }
        }

        if (_isCloaked)
        {
            // Safety net in case compositor frame callback is delayed while cloaked.
            _uncloakFallbackTimer?.Dispose();
            _uncloakFallbackTimer = DispatcherTimer.RunOnce(UncloakIfNeeded, TimeSpan.FromMilliseconds(90));
        }
        else
        {
            Activate();
        }

        InstallEscHook();
    }

    private void OnFirstFrameRendered()
    {
        if (!_isCloaked || _isClosing) return;
        // Wait one compositor tick so Frame 1 is committed to the GPU front buffer before DWM reveals the window.
        RequestAnimationFrame(_ => UncloakIfNeeded());
    }

    private void UncloakIfNeeded()
    {
        _uncloakFallbackTimer?.Dispose();
        _uncloakFallbackTimer = null;

        if (!_isCloaked || _isClosing) return;
        _isCloaked = false;

        if (TryGetPlatformHandle() is { Handle: var hwnd } && hwnd != 0)
        {
            WindowsDwmHelper.SetCloaked(hwnd, false);
            GlobalEscHook.EnsureForeground(hwnd);
        }

        Activate();
    }

    private void OnOverlayDeactivated(object? sender, EventArgs e)
    {
        if (CaptureCanvas.IsPeekingOriginal)
        {
            CaptureCanvas.IsPeekingOriginal = false;
            CaptureCanvas.InvalidateVisual();
        }
    }

    private void InstallEscHook()
    {
        _escHook?.Dispose();
        _escHook = new GlobalEscHook(() =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (InlineTextBox.IsVisible)
                {
                    CancelInlineText();
                }
                else
                {
                    CloseSafely();
                }
            });
        });
        _escHook.Install();
    }

    private void UninstallEscHook()
    {
        _escHook?.Dispose();
        _escHook = null;
    }

    private void OnOverlayClosed(object? sender, EventArgs e)
    {
        _isClosing = true;
        ReleaseResources();
    }

    public void ReleaseResources()
    {
        _uncloakFallbackTimer?.Dispose();
        _uncloakFallbackTimer = null;
        CaptureCanvas.FirstFrameRendered -= OnFirstFrameRendered;
        UninstallEscHook();
        _asyncTaskCts?.Cancel();
        _asyncTaskCts?.Dispose();
        _asyncTaskCts = null;

        // Clear all visual references BEFORE disposing bitmaps to avoid Skia use-after-dispose.
        CaptureCanvas.ReleaseResources();
        _inProgressAnnotation?.DisposeCachedResources();
        _inProgressAnnotation = null;
        _history.Clear();
        _inPlaceResult = null;
        _desktopBitmap?.Dispose();
        _desktopBitmap = null;
    }

    public void CloseSafely()
    {
        if (_isClosing) return;
        _isClosing = true;
        UninstallEscHook();
        Close();
    }

    private void BuildColorDots()
    {
        ColorDotsPanel.Children.Clear();
        for (var i = 0; i < AnnotationPalette.Colors.Length; i++)
        {
            var color = AnnotationPalette.Colors[i];
            var isWhite = color == Colors.White;

            var inner = new Ellipse
            {
                Width = 14,
                Height = 14,
                Fill = new SolidColorBrush(color),
                Stroke = isWhite ? new SolidColorBrush(Color.FromArgb(128, 0, 0, 0)) : null,
                StrokeThickness = isWhite ? 1 : 0
            };

            var ring = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(11),
                BorderThickness = new Thickness(1.5),
                BorderBrush = color == _activeColor ? AccentBrush : Brushes.Transparent,
                Child = inner
            };

            var btn = new Button
            {
                Classes = { "color-dot" },
                Content = ring,
                Tag = color
            };
            btn.Click += (_, _) =>
            {
                _activeColor = color;
                RefreshColorDotRings();
                if (InlineTextBox.IsVisible)
                {
                    InlineTextBox.Foreground = new SolidColorBrush(_activeColor);
                }
            };
            ColorDotsPanel.Children.Add(btn);
        }
    }

    private void RefreshColorDotRings()
    {
        foreach (var child in ColorDotsPanel.Children)
        {
            if (child is Button { Tag: Color c, Content: Border ring })
            {
                ring.BorderBrush = c == _activeColor ? AccentBrush : Brushes.Transparent;
            }
        }
    }

    private void OnOverlayPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_frame is null) return;
        if (IsOverUiChrome(e.Source as Visual)) return;

        var props = e.GetCurrentPoint(this).Properties;
        if (props.IsRightButtonPressed)
        {
            CloseSafely();
            return;
        }

        if (!props.IsLeftButtonPressed) return;

        if (InlineTextBox.IsVisible)
        {
            CommitInlineText();
        }

        var logicalPt = e.GetPosition(CaptureCanvas);
        var physPt = ToPhysical(logicalPt);

        // Double-click inside selection with no active tool -> copy & close
        if (e.ClickCount == 2 && _selection is { } curSel && _activeTool == AnnotationTool.None &&
            curSel.Contains((int)physPt.X, (int)physPt.Y))
        {
            _ = ConfirmAndCopyAsync();
            return;
        }

        if (_selection is null)
        {
            _dragMode = DragMode.NewSelection;
            _dragStartPhys = physPt;
            CaptureCanvas.ShowMagnifier = true;
            e.Pointer.Capture(this);
            return;
        }

        // If annotation tool is active and click is inside selection -> start drawing annotation
        if (_activeTool != AnnotationTool.None && _selection.Contains((int)physPt.X, (int)physPt.Y))
        {
            if (_activeTool == AnnotationTool.Text)
            {
                BeginInlineText(physPt, logicalPt);
                e.Handled = true;
                return;
            }

            _dragMode = DragMode.DrawAnnotation;
            _dragStartPhys = physPt;
            _inProgressAnnotation = new AnnotationItem
            {
                Tool = _activeTool,
                Color = _activeColor,
                StrokeWidth = AnnotationPalette.GetStrokeWidth(_activeSize),
                MosaicBlockSize = AnnotationPalette.GetMosaicBlockSize(_activeSize),
                Start = physPt,
                End = physPt
            };
            _inProgressAnnotation.Points.Add(physPt);
            CaptureCanvas.ActiveAnnotation = _inProgressAnnotation;
            e.Pointer.Capture(this);
            CaptureCanvas.InvalidateVisual();
            return;
        }

        // Hit-test resize handles or move selection
        var hit = HitTestSelection(_selection, logicalPt);
        if (hit != DragMode.None)
        {
            _dragMode = hit;
            _dragStartPhys = physPt;
            _dragOriginSelection = _selection;
            CaptureCanvas.ShowMagnifier = hit != DragMode.MoveSelection;
            MainToolbar.IsVisible = false;
            AnnotationSubbar.IsVisible = false;
            e.Pointer.Capture(this);
            return;
        }

        // Clicking outside existing selection starts a new selection if no tool active
        if (_activeTool == AnnotationTool.None)
        {
            ClearInPlaceOverlay();
            _history.Clear();
            _selection = null;
            CaptureCanvas.Selection = null;
            MainToolbar.IsVisible = false;
            AnnotationSubbar.IsVisible = false;
            _dragMode = DragMode.NewSelection;
            _dragStartPhys = physPt;
            CaptureCanvas.ShowMagnifier = true;
            e.Pointer.Capture(this);
            CaptureCanvas.InvalidateVisual();
        }
    }

    private void OnOverlayPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_frame is null) return;
        var logicalPt = e.GetPosition(CaptureCanvas);
        var physPt = ToPhysical(logicalPt);
        CaptureCanvas.PointerPhysical = physPt;

        if (_dragMode == DragMode.None)
        {
            if (IsOverUiChrome(e.Source as Visual))
            {
                SetCursorIfChanged(ArrowCursor);
                return;
            }

            if (_selection is null)
            {
                SetCursorIfChanged(CrossCursor);
                CaptureCanvas.HoverSnapRect = FindSnapRectAt((int)physPt.X, (int)physPt.Y);
                CaptureCanvas.ShowMagnifier = true;
                CaptureCanvas.InvalidateVisual();
            }
            else
            {
                UpdateCursorForPoint(logicalPt);
            }
            return;
        }

        if (_dragMode == DragMode.NewSelection)
        {
            var r = BuildClampedRect(_dragStartPhys, physPt);
            if (r.Width >= 4 && r.Height >= 4)
            {
                _selection = r;
                CaptureCanvas.Selection = r;
                CaptureCanvas.HoverSnapRect = null;
            }
            CaptureCanvas.InvalidateVisual();
            return;
        }

        if (_dragMode == DragMode.DrawAnnotation && _inProgressAnnotation is not null)
        {
            _inProgressAnnotation.End = physPt;
            if (_inProgressAnnotation.Tool == AnnotationTool.Pen)
            {
                var pts = _inProgressAnnotation.Points;
                if (pts.Count == 0 ||
                    Math.Abs(physPt.X - pts[^1].X) + Math.Abs(physPt.Y - pts[^1].Y) >= 2.0)
                {
                    pts.Add(physPt);
                }
            }
            CaptureCanvas.InvalidateVisual();
            return;
        }

        if (_dragMode == DragMode.MoveSelection)
        {
            if (_showInPlaceOverlay || _inPlaceResult is not null) ClearInPlaceOverlay();
            var dx = (int)Math.Round(physPt.X - _dragStartPhys.X);
            var dy = (int)Math.Round(physPt.Y - _dragStartPhys.Y);
            var nx = Math.Clamp(_dragOriginSelection.X + dx, 0, Math.Max(0, _frame.Width - _dragOriginSelection.Width));
            var ny = Math.Clamp(_dragOriginSelection.Y + dy, 0, Math.Max(0, _frame.Height - _dragOriginSelection.Height));
            _selection = new PhysicalRect(nx, ny, _dragOriginSelection.Width, _dragOriginSelection.Height);
            CaptureCanvas.Selection = _selection;
            CaptureCanvas.InvalidateVisual();
            return;
        }

        // Resize handles
        if (_showInPlaceOverlay || _inPlaceResult is not null) ClearInPlaceOverlay();
        _selection = ComputeResizedSelection(_dragOriginSelection, _dragMode, physPt - _dragStartPhys);
        CaptureCanvas.Selection = _selection;
        CaptureCanvas.InvalidateVisual();
    }

    private void OnOverlayPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_dragMode == DragMode.None) return;

        var mode = _dragMode;
        _dragMode = DragMode.None;
        if (mode == DragMode.DrawAnnotation && _inProgressAnnotation is not null)
        {
            _inProgressAnnotation.DisposeCachedResources();
            _inProgressAnnotation = null;
            CaptureCanvas.ActiveAnnotation = null;
        }

        CaptureCanvas.ShowMagnifier = _selection is null;
        PositionToolbarsAndHints();
        CaptureCanvas.InvalidateVisual();
    }

    private void OnOverlayPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_dragMode == DragMode.None) return;

        // Clear _dragMode BEFORE releasing pointer capture: Avalonia raises PointerCaptureLost
        // synchronously inside Capture(null), which must see DragMode.None so it does not discard
        // the in-progress annotation or cancel single-click window snap before commit.
        var mode = _dragMode;
        _dragMode = DragMode.None;
        e.Pointer.Capture(null);

        if (mode == DragMode.NewSelection)
        {
            if (_selection is null && CaptureCanvas.HoverSnapRect is { } snap)
            {
                // Single click selected the hovered window!
                _selection = snap;
                CaptureCanvas.Selection = snap;
                CaptureCanvas.HoverSnapRect = null;
            }

            CaptureCanvas.ShowMagnifier = _selection is null;
            PositionToolbarsAndHints();
            UpdateCursorForPoint(e.GetPosition(CaptureCanvas));
            CaptureCanvas.InvalidateVisual();
            return;
        }

        if (mode == DragMode.DrawAnnotation && _inProgressAnnotation is not null)
        {
            var item = _inProgressAnnotation;
            _inProgressAnnotation = null;
            CaptureCanvas.ActiveAnnotation = null;

            var releasePhys = ToPhysical(e.GetPosition(CaptureCanvas));
            item.End = releasePhys;
            if (item.Tool == AnnotationTool.Pen &&
                (item.Points.Count == 0 ||
                 Math.Abs(releasePhys.X - item.Points[^1].X) + Math.Abs(releasePhys.Y - item.Points[^1].Y) >= 1.0))
            {
                item.Points.Add(releasePhys);
            }

            var valid = item.Tool == AnnotationTool.Pen
                ? item.Points.Count >= 2
                : Math.Abs(item.End.X - item.Start.X) >= 3 || Math.Abs(item.End.Y - item.Start.Y) >= 3;
            if (valid)
            {
                _history.Commit(item);
                UpdateToolbarVisuals();
            }
            else
            {
                item.DisposeCachedResources();
            }

            CaptureCanvas.InvalidateVisual();
            return;
        }

        CaptureCanvas.ShowMagnifier = false;
        PositionToolbarsAndHints();
        CaptureCanvas.InvalidateVisual();
    }

    private void OnOverlayKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.LeftCtrl or Key.RightCtrl)
        {
            if (_showInPlaceOverlay && !CaptureCanvas.IsPeekingOriginal)
            {
                CaptureCanvas.IsPeekingOriginal = true;
                CaptureCanvas.InvalidateVisual();
            }
            return;
        }

        if (InlineTextBox.IsVisible) return;

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseSafely();
            return;
        }

        if (e.Key == Key.Enter && _selection is not null)
        {
            e.Handled = true;
            _ = ConfirmAndCopyAsync();
            return;
        }

        if (e.Key == Key.C &&
            e.KeyModifiers == KeyModifiers.None &&
            _selection is null &&
            CaptureCanvas.PointerPhysical is { } pt &&
            _frame is not null)
        {
            e.Handled = true;
            var (r, g, b) = _frame.SampleRgb((int)pt.X, (int)pt.Y);
            var hex = $"#{r:X2}{g:X2}{b:X2}";
            _ = CopyColorAndCloseAsync(hex);
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.Z)
        {
            e.Handled = true;
            if (_history.Undo())
            {
                UpdateToolbarVisuals();
                CaptureCanvas.InvalidateVisual();
            }
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.Y)
        {
            e.Handled = true;
            if (_history.Redo())
            {
                UpdateToolbarVisuals();
                CaptureCanvas.InvalidateVisual();
            }
        }
    }

    private void OnOverlayKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.LeftCtrl or Key.RightCtrl && CaptureCanvas.IsPeekingOriginal)
        {
            CaptureCanvas.IsPeekingOriginal = false;
            CaptureCanvas.InvalidateVisual();
        }
    }

    private void BeginInlineText(Point physPt, Point logicalPt)
    {
        _pendingTextPhys = physPt;
        InlineTextBox.Text = string.Empty;
        InlineTextBox.FontSize = AnnotationPalette.GetFontSize(_activeSize) / CurrentScale;
        InlineTextBox.Foreground = new SolidColorBrush(_activeColor);
        Canvas.SetLeft(InlineTextBox, logicalPt.X);
        Canvas.SetTop(InlineTextBox, logicalPt.Y);
        InlineTextBox.IsVisible = true;
        InlineTextBox.Focus();
    }

    private void OnInlineTextBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitInlineText();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelInlineText();
        }
    }

    private void CommitInlineText()
    {
        if (!InlineTextBox.IsVisible) return;
        var text = InlineTextBox.Text?.Trim();
        InlineTextBox.IsVisible = false;

        if (!string.IsNullOrWhiteSpace(text))
        {
            _history.Commit(new AnnotationItem
            {
                Tool = AnnotationTool.Text,
                Color = _activeColor,
                FontSize = AnnotationPalette.GetFontSize(_activeSize),
                Start = _pendingTextPhys,
                End = _pendingTextPhys,
                Text = text
            });
            UpdateToolbarVisuals();
            CaptureCanvas.InvalidateVisual();
        }
    }

    private void CancelInlineText()
    {
        InlineTextBox.Text = string.Empty;
        InlineTextBox.IsVisible = false;
    }

    private void OnToolClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !Enum.TryParse<AnnotationTool>(tag, out var tool))
            return;

        _activeTool = _activeTool == tool ? AnnotationTool.None : tool;
        UpdateToolbarVisuals();
        PositionToolbarsAndHints();
    }

    private void OnSizeClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string s } && int.TryParse(s, out var idx))
        {
            _activeSize = (AnnotationSize)Math.Clamp(idx, 0, 2);
            BtnSizeThin.Classes.Set("active", _activeSize == AnnotationSize.Thin);
            BtnSizeMed.Classes.Set("active", _activeSize == AnnotationSize.Medium);
            BtnSizeThick.Classes.Set("active", _activeSize == AnnotationSize.Thick);
        }
    }

    private void OnUndoClick(object? sender, RoutedEventArgs e)
    {
        if (_history.Undo())
        {
            UpdateToolbarVisuals();
            CaptureCanvas.InvalidateVisual();
        }
    }

    private void OnRedoClick(object? sender, RoutedEventArgs e)
    {
        if (_history.Redo())
        {
            UpdateToolbarVisuals();
            CaptureCanvas.InvalidateVisual();
        }
    }

    private void OnPinClick(object? sender, RoutedEventArgs e)
    {
        if (_isBusy || _isClosing || _frame is null || _selection is not { } sel) return;
        CommitInlineText();

        Bitmap? pinBmp = null;
        try
        {
            using var composite = AnnotationRenderer.RenderCompositeSelection(_frame, sel, _history.Items, _inPlaceResult?.Blocks, _showInPlaceOverlay);
            using var ms = new MemoryStream();
            composite.Save(ms);
            ms.Position = 0;
            pinBmp = new Bitmap(ms);

            var pinPos = new PixelPoint(_frame.VirtualLeft + sel.X, _frame.VirtualTop + sel.Y);
            var pinWin = new PinWindow(pinBmp, pinPos, CurrentScale);
            pinBmp = null; // Ownership transferred to PinWindow
            _onPinWindowCreated?.Invoke(pinWin);
            CloseSafely();
            pinWin.Show();
        }
        catch (Exception ex)
        {
            pinBmp?.Dispose();
            ShowOverlayStatus($"钉图失败：{ex.Message}", isWarning: false, isError: true);
        }
    }

    private async void OnOcrClick(object? sender, RoutedEventArgs e)
    {
        if (_isBusy || _isClosing || _frame is null || _selection is not { } sel || _callbacks is null) return;
        CommitInlineText();

        _isBusy = true;
        ShowOverlayStatus("正在识别文字…", isWarning: false, isError: false);

        var prevCts = _asyncTaskCts;
        _asyncTaskCts = new CancellationTokenSource();
        try { prevCts?.Cancel(); } catch { }
        prevCts?.Dispose();

        try
        {
            var token = _asyncTaskCts.Token;
            var (cropped, encodedForVision) = await Task.Run(() =>
            {
                var crop = _frame.CropBgra(sel);
                var (scaledBgra, sw, sh) = CapturedDesktopFrame.DownscaleIfNeeded(crop, sel.Width, sel.Height, 1920);
                var encoded = CapturedDesktopFrame.EncodeBgraToJpegOrPng(scaledBgra, sw, sh, quality: 0.88f);
                return (crop, encoded);
            }, token);

            var result = await _callbacks.RunOcrAsync(cropped, sel.Width, sel.Height, encodedForVision, token);
            if (_isClosing) return;

            if (result.Success)
            {
                CloseSafely();
                _callbacks.OnOcrCompleted(result);
            }
            else
            {
                ShowOverlayStatus(result.ErrorMessage ?? "未识别到文字", isWarning: true, isError: false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!_isClosing)
            {
                ShowOverlayStatus($"识别失败：{ex.Message}", isWarning: false, isError: true);
            }
        }
        finally
        {
            _isBusy = false;
        }
    }

    private async void OnInPlaceTranslateClick(object? sender, RoutedEventArgs e)
    {
        if (_isBusy || _isClosing || _frame is null || _selection is not { } sel || _callbacks is null) return;
        CommitInlineText();

        // Toggle off if already active
        if (_showInPlaceOverlay && _inPlaceResult is { Success: true })
        {
            _showInPlaceOverlay = false;
            CaptureCanvas.ShowInPlaceBlocks = false;
            UpdateToolbarVisuals();
            PositionToolbarsAndHints();
            CaptureCanvas.InvalidateVisual();
            return;
        }

        _isBusy = true;
        ShowOverlayStatus("正在原位翻译…", isWarning: false, isError: false);

        var prevCts = _asyncTaskCts;
        _asyncTaskCts = new CancellationTokenSource();
        try { prevCts?.Cancel(); } catch { }
        prevCts?.Dispose();

        try
        {
            var token = _asyncTaskCts.Token;
            var cropped = await Task.Run(() => _frame.CropBgra(sel), token);
            var result = await _callbacks.RunInPlaceTranslateAsync(cropped, sel.Width, sel.Height, token);
            if (_isClosing) return;

            if (result.Success && result.Blocks.Count > 0)
            {
                _inPlaceResult = result;
                _showInPlaceOverlay = true;
                CaptureCanvas.InPlaceBlocks = result.Blocks;
                CaptureCanvas.ShowInPlaceBlocks = true;
                HideOverlayStatus();
                UpdateToolbarVisuals();
                PositionToolbarsAndHints();
                CaptureCanvas.InvalidateVisual();
            }
            else
            {
                ShowOverlayStatus(result.ErrorMessage ?? "未识别到可翻译的文字", isWarning: false, isError: true);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!_isClosing)
            {
                ShowOverlayStatus($"原位翻译失败：{ex.Message}", isWarning: false, isError: true);
            }
        }
        finally
        {
            _isBusy = false;
        }
    }

    private async void OnCopyTranslatedTextClick(object? sender, RoutedEventArgs e)
    {
        if (_isBusy || _isClosing || _callbacks is null || _inPlaceResult is null || string.IsNullOrWhiteSpace(_inPlaceResult.CombinedPlainText))
            return;

        _isBusy = true;
        try
        {
            if (await _callbacks.CopyTextAsync(_inPlaceResult.CombinedPlainText))
            {
                CloseSafely();
                _callbacks.ShowSystemFeedback?.Invoke("已复制译文", false);
            }
            else if (!_isClosing)
            {
                ShowOverlayStatus("复制失败，请重试", isWarning: false, isError: true);
            }
        }
        catch (Exception ex)
        {
            if (!_isClosing)
            {
                ShowOverlayStatus($"复制失败：{ex.Message}", isWarning: false, isError: true);
            }
        }
        finally
        {
            _isBusy = false;
        }
    }

    private async void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        if (_isBusy || _isClosing || _frame is null || _selection is not { } sel) return;
        CommitInlineText();

        // ARCHITECTURE.md §2.3: Bind proper Owner on Save dialog; cancel restores selection & annotations intact.
        _isBusy = true;
        UninstallEscHook();
        Topmost = false;
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "保存截图",
                SuggestedFileName = $"STool_{DateTime.Now:yyyyMMdd_HHmmss}.png",
                DefaultExtension = "png",
                FileTypeChoices =
                [
                    new FilePickerFileType("PNG 图片") { Patterns = ["*.png"] }
                ]
            });

            if (file is not null && !_isClosing)
            {
                byte[] pngBytes;
                using (var composite = AnnotationRenderer.RenderCompositeSelection(_frame, sel, _history.Items, _inPlaceResult?.Blocks, _showInPlaceOverlay))
                using (var ms = new MemoryStream())
                {
                    composite.Save(ms);
                    pngBytes = ms.ToArray();
                }

                await using var dst = await file.OpenWriteAsync();
                await dst.WriteAsync(pngBytes);
                await dst.FlushAsync();
                CloseSafely();
                _callbacks?.ShowSystemFeedback?.Invoke("已保存截图", false);
                return;
            }
        }
        catch (Exception ex)
        {
            if (!_isClosing)
            {
                ShowOverlayStatus($"保存失败：{ex.Message}", isWarning: false, isError: true);
            }
        }
        finally
        {
            _isBusy = false;
            if (!_isClosing)
            {
                Topmost = true;
                Activate();
                InstallEscHook();
            }
        }
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => CloseSafely();

    private void OnConfirmClick(object? sender, RoutedEventArgs e) => _ = ConfirmAndCopyAsync();

    private async Task ConfirmAndCopyAsync()
    {
        if (_isBusy || _isClosing || _frame is null || _selection is not { } sel || _callbacks is null) return;
        CommitInlineText();

        _isBusy = true;
        try
        {
            byte[] pngBytes;
            using (var composite = AnnotationRenderer.RenderCompositeSelection(_frame, sel, _history.Items, _inPlaceResult?.Blocks, _showInPlaceOverlay))
            using (var ms = new MemoryStream())
            {
                composite.Save(ms);
                pngBytes = ms.ToArray();
            }

            if (await _callbacks.CopyImagePngAsync(pngBytes))
            {
                CloseSafely();
                _callbacks.ShowSystemFeedback?.Invoke("已复制截图", false);
            }
            else if (!_isClosing)
            {
                ShowOverlayStatus("复制失败，请重试", isWarning: false, isError: true);
            }
        }
        catch (Exception ex)
        {
            if (!_isClosing)
            {
                ShowOverlayStatus($"截图复制失败：{ex.Message}", isWarning: false, isError: true);
            }
        }
        finally
        {
            _isBusy = false;
        }
    }

    private async Task CopyColorAndCloseAsync(string hex)
    {
        if (_isBusy || _isClosing || _callbacks is null) return;
        _isBusy = true;
        try
        {
            if (await _callbacks.CopyTextAsync(hex))
            {
                CloseSafely();
                _callbacks.ShowSystemFeedback?.Invoke($"已复制 {hex}", false);
            }
            else if (!_isClosing)
            {
                ShowOverlayStatus("复制失败，请重试", isWarning: false, isError: true);
            }
        }
        catch (Exception ex)
        {
            if (!_isClosing)
            {
                ShowOverlayStatus($"复制失败：{ex.Message}", isWarning: false, isError: true);
            }
        }
        finally
        {
            _isBusy = false;
        }
    }

    private void ClearInPlaceOverlay()
    {
        _inPlaceResult = null;
        _showInPlaceOverlay = false;
        CaptureCanvas.InPlaceBlocks = null;
        CaptureCanvas.ShowInPlaceBlocks = false;
        CaptureCanvas.IsPeekingOriginal = false;
        PeekHintPill.IsVisible = false;
    }

    private void UpdateToolbarVisuals()
    {
        SetToolBtnState(BtnRect, IcoRect, _activeTool == AnnotationTool.Rectangle);
        SetToolBtnState(BtnEllipse, IcoEllipse, _activeTool == AnnotationTool.Ellipse);
        SetToolBtnState(BtnArrow, IcoArrow, _activeTool == AnnotationTool.Arrow);
        SetToolBtnState(BtnPen, IcoPen, _activeTool == AnnotationTool.Pen);
        SetToolBtnState(BtnText, IcoText, _activeTool == AnnotationTool.Text);
        SetToolBtnState(BtnMosaic, IcoMosaic, _activeTool == AnnotationTool.Mosaic);

        BtnUndo.IsEnabled = _history.CanUndo;
        BtnRedo.IsEnabled = _history.CanRedo;

        BtnTranslate.Classes.Set("active", _showInPlaceOverlay);
        IcoTranslate.StrokeBrush = _showInPlaceOverlay ? AccentBrush : InkBrush;
        BtnCopyTransText.IsVisible = _showInPlaceOverlay && _inPlaceResult is { Success: true };
    }

    private static void SetToolBtnState(Button btn, OverlayIcon icon, bool active)
    {
        btn.Classes.Set("active", active);
        icon.StrokeBrush = active ? AccentBrush : InkBrush;
    }

    private void PositionToolbarsAndHints()
    {
        if (_selection is not { } sel || _frame is null)
        {
            MainToolbar.IsVisible = false;
            AnnotationSubbar.IsVisible = false;
            PeekHintPill.IsVisible = false;
            return;
        }

        var inv = 1.0 / CurrentScale;
        var logicalW = _frame.Width * inv;
        var logicalH = _frame.Height * inv;
        var selRect = new Rect(sel.X * inv, sel.Y * inv, sel.Width * inv, sel.Height * inv);

        MainToolbar.IsVisible = true;
        MainToolbar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var tbW = MainToolbar.DesiredSize.Width;
        var tbH = MainToolbar.DesiredSize.Height;

        var showSub = _activeTool != AnnotationTool.None;
        AnnotationSubbar.IsVisible = showSub;
        double subW = 0, subH = 0;
        if (showSub)
        {
            AnnotationSubbar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            subW = AnnotationSubbar.DesiredSize.Width;
            subH = AnnotationSubbar.DesiredSize.Height;
        }

        var totalStackH = tbH + (showSub ? subH + 6 : 0);
        var tbX = Math.Clamp(Math.Round(selRect.Right - tbW), 8, Math.Max(8, logicalW - tbW - 8));

        double tbY;
        bool placeBelow = selRect.Bottom + 10 + totalStackH <= logicalH - 8;
        if (placeBelow)
        {
            tbY = selRect.Bottom + 10;
        }
        else if (selRect.Top - 10 - totalStackH >= 8)
        {
            tbY = selRect.Top - 10 - tbH;
        }
        else
        {
            tbY = Math.Max(8, selRect.Bottom - tbH - 8);
        }

        Canvas.SetLeft(MainToolbar, tbX);
        Canvas.SetTop(MainToolbar, tbY);

        if (showSub)
        {
            var subX = Math.Clamp(tbX, 8, Math.Max(8, logicalW - subW - 8));
            var subY = placeBelow ? tbY + tbH + 6 : tbY - subH - 6;
            Canvas.SetLeft(AnnotationSubbar, subX);
            Canvas.SetTop(AnnotationSubbar, Math.Clamp(subY, 8, Math.Max(8, logicalH - subH - 8)));
        }

        // Peek hint top-right inside selection
        PeekHintPill.IsVisible = _showInPlaceOverlay;
        if (_showInPlaceOverlay)
        {
            PeekHintPill.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var pw = PeekHintPill.DesiredSize.Width;
            Canvas.SetLeft(PeekHintPill, Math.Max(selRect.Left + 8, selRect.Right - pw - 8));
            Canvas.SetTop(PeekHintPill, selRect.Top + 8);
        }
    }

    private void ShowOverlayStatus(string message, bool isWarning, bool isError)
    {
        StatusText.Text = message;
        if (isError)
        {
            StatusDot.Fill = DangerBrush;
            StatusDot.IsVisible = true;
        }
        else if (isWarning)
        {
            StatusDot.Fill = WarningBrush;
            StatusDot.IsVisible = true;
        }
        else
        {
            StatusDot.IsVisible = false;
        }

        StatusPill.IsVisible = true;
        StatusPill.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var pw = StatusPill.DesiredSize.Width;
        Canvas.SetLeft(StatusPill, Math.Max(8, (Width - pw) * 0.5));
        Canvas.SetTop(StatusPill, 20);
    }

    private void HideOverlayStatus() => StatusPill.IsVisible = false;

    private PhysicalRect? FindSnapRectAt(int px, int py)
    {
        foreach (var r in _snapRects)
        {
            if (r.Contains(px, py)) return r;
        }

        return null;
    }

    private Point ToPhysical(Point logical) => new(logical.X * CurrentScale, logical.Y * CurrentScale);

    private PhysicalRect BuildClampedRect(Point a, Point b)
    {
        var maxW = _frame?.Width ?? 1;
        var maxH = _frame?.Height ?? 1;
        var x0 = Math.Clamp((int)Math.Round(Math.Min(a.X, b.X)), 0, maxW - 1);
        var y0 = Math.Clamp((int)Math.Round(Math.Min(a.Y, b.Y)), 0, maxH - 1);
        var x1 = Math.Clamp((int)Math.Round(Math.Max(a.X, b.X)), x0 + 1, maxW);
        var y1 = Math.Clamp((int)Math.Round(Math.Max(a.Y, b.Y)), y0 + 1, maxH);
        return new PhysicalRect(x0, y0, x1 - x0, y1 - y0);
    }

    private PhysicalRect ComputeResizedSelection(PhysicalRect orig, DragMode mode, Vector delta)
    {
        var maxW = _frame?.Width ?? 1;
        var maxH = _frame?.Height ?? 1;
        int l = orig.X, t = orig.Y, r = orig.Right, b = orig.Bottom;
        int dx = (int)Math.Round(delta.X), dy = (int)Math.Round(delta.Y);

        if (mode is DragMode.ResizeW or DragMode.ResizeNW or DragMode.ResizeSW) l = Math.Clamp(l + dx, 0, r - 10);
        if (mode is DragMode.ResizeE or DragMode.ResizeNE or DragMode.ResizeSE) r = Math.Clamp(r + dx, l + 10, maxW);
        if (mode is DragMode.ResizeN or DragMode.ResizeNW or DragMode.ResizeNE) t = Math.Clamp(t + dy, 0, b - 10);
        if (mode is DragMode.ResizeS or DragMode.ResizeSW or DragMode.ResizeSE) b = Math.Clamp(b + dy, t + 10, maxH);

        return new PhysicalRect(l, t, Math.Max(10, r - l), Math.Max(10, b - t));
    }

    private DragMode HitTestSelection(PhysicalRect sel, Point logicalPt)
    {
        var inv = 1.0 / CurrentScale;
        var r = new Rect(sel.X * inv, sel.Y * inv, sel.Width * inv, sel.Height * inv);
        const double hit = 8.0;

        bool nearL = Math.Abs(logicalPt.X - r.Left) <= hit;
        bool nearR = Math.Abs(logicalPt.X - r.Right) <= hit;
        bool nearT = Math.Abs(logicalPt.Y - r.Top) <= hit;
        bool nearB = Math.Abs(logicalPt.Y - r.Bottom) <= hit;
        bool inX = logicalPt.X >= r.Left - hit && logicalPt.X <= r.Right + hit;
        bool inY = logicalPt.Y >= r.Top - hit && logicalPt.Y <= r.Bottom + hit;

        if (nearL && nearT) return DragMode.ResizeNW;
        if (nearR && nearT) return DragMode.ResizeNE;
        if (nearL && nearB) return DragMode.ResizeSW;
        if (nearR && nearB) return DragMode.ResizeSE;
        if (nearT && inX) return DragMode.ResizeN;
        if (nearB && inX) return DragMode.ResizeS;
        if (nearL && inY) return DragMode.ResizeW;
        if (nearR && inY) return DragMode.ResizeE;

        return r.Contains(logicalPt) ? DragMode.MoveSelection : DragMode.None;
    }

    private void SetCursorIfChanged(Cursor desired)
    {
        if (!ReferenceEquals(Cursor, desired))
        {
            Cursor = desired;
        }
    }

    private void UpdateCursorForPoint(Point logicalPt)
    {
        if (_selection is null)
        {
            SetCursorIfChanged(CrossCursor);
            return;
        }

        if (_activeTool != AnnotationTool.None)
        {
            var inv = 1.0 / CurrentScale;
            var r = new Rect(_selection.X * inv, _selection.Y * inv, _selection.Width * inv, _selection.Height * inv);
            SetCursorIfChanged(r.Contains(logicalPt)
                ? (_activeTool == AnnotationTool.Text ? IbeamCursor : CrossCursor)
                : ArrowCursor);
            return;
        }

        var nextCursor = HitTestSelection(_selection, logicalPt) switch
        {
            DragMode.ResizeNW or DragMode.ResizeSE => TopLeftCursor,
            DragMode.ResizeNE or DragMode.ResizeSW => TopRightCursor,
            DragMode.ResizeN or DragMode.ResizeS => SizeNsCursor,
            DragMode.ResizeW or DragMode.ResizeE => SizeWeCursor,
            DragMode.MoveSelection => SizeAllCursor,
            _ => ArrowCursor
        };
        SetCursorIfChanged(nextCursor);
    }

    private bool IsOverUiChrome(Visual? source)
    {
        var cur = source;
        while (cur is not null)
        {
            if (cur == MainToolbar || cur == AnnotationSubbar || cur == InlineTextBox) return true;
            cur = Avalonia.VisualTree.VisualExtensions.GetVisualParent(cur);
        }

        return false;
    }
}
