using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using STool.Core.Configuration;

namespace STool.App.DesignSystem.Controls;

/// <summary>
/// Borderless hotkey recorder capsule (DESIGN.md §5.1):
/// MinWidth 108px, single active recorder at a time, Esc cancels recording.
/// </summary>
public sealed class HotkeyCapsule : Button
{
    public static readonly StyledProperty<HotkeyBinding?> BindingValueProperty =
        AvaloniaProperty.Register<HotkeyCapsule, HotkeyBinding?>(nameof(BindingValue));

    public static readonly StyledProperty<bool> HasConflictProperty =
        AvaloniaProperty.Register<HotkeyCapsule, bool>(nameof(HasConflict), false);

    private static HotkeyCapsule? _activeRecorder;

    public static event Action<bool>? AnyRecordingChanged;

    public event Action<HotkeyBinding>? BindingCaptured;

    protected override Type StyleKeyOverride => typeof(Button);

    public HotkeyCapsule()
    {
        Classes.Add("hotkey-capsule");
        Focusable = true;
        UpdateDisplay();
    }

    public HotkeyBinding? BindingValue
    {
        get => GetValue(BindingValueProperty);
        set => SetValue(BindingValueProperty, value);
    }

    public bool HasConflict
    {
        get => GetValue(HasConflictProperty);
        set => SetValue(HasConflictProperty, value);
    }

    public bool IsRecording { get; private set; }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BindingValueProperty)
        {
            UpdateDisplay();
        }
        else if (change.Property == HasConflictProperty)
        {
            PseudoClasses.Set(":conflict", HasConflict);
        }
    }

    protected override void OnClick()
    {
        base.OnClick();
        if (IsRecording)
        {
            CancelRecording();
        }
        else
        {
            BeginRecording();
        }
    }

    protected override void OnLostFocus(RoutedEventArgs e)
    {
        base.OnLostFocus(e);
        if (IsRecording)
        {
            CancelRecording();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (!IsRecording)
        {
            base.OnKeyDown(e);
            return;
        }

        e.Handled = true;

        if (e.Key == Key.Escape)
        {
            CancelRecording();
            return;
        }

        // Ignore standalone modifier key presses.
        if (IsModifierKey(e.Key))
        {
            return;
        }

        var mods = ConvertModifiers(e.KeyModifiers);
        var vk = ConvertToVirtualKey(e.Key);
        if (vk == 0)
        {
            return;
        }

        // Require at least one modifier unless it's a function key (F1-F24).
        var isFunctionKey = vk is >= 0x70 and <= 0x87;
        if (mods == HotkeyModifiers.None && !isFunctionKey)
        {
            return;
        }

        var captured = new HotkeyBinding(mods, vk);
        EndRecordingInternal();
        BindingValue = captured;
        BindingCaptured?.Invoke(captured);
    }

    private void BeginRecording()
    {
        if (_activeRecorder is not null && _activeRecorder != this)
        {
            _activeRecorder.CancelRecording();
        }

        _activeRecorder = this;
        IsRecording = true;
        PseudoClasses.Set(":recording", true);
        Content = "按下快捷键…";
        Focus();
        AnyRecordingChanged?.Invoke(true);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        CancelRecording();
    }

    public void CancelRecording()
    {
        if (!IsRecording) return;
        EndRecordingInternal();
        UpdateDisplay();
    }

    private void EndRecordingInternal()
    {
        IsRecording = false;
        PseudoClasses.Set(":recording", false);
        if (_activeRecorder == this)
        {
            _activeRecorder = null;
            AnyRecordingChanged?.Invoke(false);
        }
    }

    private void UpdateDisplay()
    {
        if (IsRecording) return;
        Content = BindingValue?.ToDisplayString() ?? "未设置";
    }

    private static bool IsModifierKey(Key key) => key is
        Key.LeftCtrl or Key.RightCtrl or
        Key.LeftAlt or Key.RightAlt or
        Key.LeftShift or Key.RightShift or
        Key.LWin or Key.RWin or Key.System;

    private static HotkeyModifiers ConvertModifiers(KeyModifiers mods)
    {
        var result = HotkeyModifiers.None;
        if (mods.HasFlag(KeyModifiers.Alt)) result |= HotkeyModifiers.Alt;
        if (mods.HasFlag(KeyModifiers.Control)) result |= HotkeyModifiers.Control;
        if (mods.HasFlag(KeyModifiers.Shift)) result |= HotkeyModifiers.Shift;
        if (mods.HasFlag(KeyModifiers.Meta)) result |= HotkeyModifiers.Win;
        return result;
    }

    private static uint ConvertToVirtualKey(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => (uint)('0' + (key - Key.D0)),
        >= Key.A and <= Key.Z => (uint)('A' + (key - Key.A)),
        >= Key.F1 and <= Key.F24 => (uint)(0x70 + (key - Key.F1)),
        Key.Space => 0x20,
        Key.OemSemicolon => 0xBA,
        Key.OemPlus => 0xBB,
        Key.OemComma => 0xBC,
        Key.OemMinus => 0xBD,
        Key.OemPeriod => 0xBE,
        Key.OemQuestion => 0xBF,
        Key.OemTilde => 0xC0,
        Key.OemOpenBrackets => 0xDB,
        Key.OemPipe => 0xDC,
        Key.OemCloseBrackets => 0xDD,
        Key.OemQuotes => 0xDE,
        Key.Insert => 0x2D,
        Key.Delete => 0x2E,
        Key.Home => 0x24,
        Key.End => 0x23,
        Key.PageUp => 0x21,
        Key.PageDown => 0x22,
        _ => 0
    };
}
