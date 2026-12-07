using Avalonia;
using Avalonia.Media;

namespace STool.App.DesignSystem.Controls;

/// <summary>
/// XAML-bindable attached property for setting RenderOptions.EdgeMode="Aliased" on straight 1px hairline dividers.
/// </summary>
public static class RenderOptionsHelper
{
    public static readonly AttachedProperty<bool> AliasedProperty =
        AvaloniaProperty.RegisterAttached<Visual, bool>("Aliased", typeof(RenderOptionsHelper));

    static RenderOptionsHelper()
    {
        AliasedProperty.Changed.AddClassHandler<Visual>((visual, args) =>
        {
            if (args.NewValue is bool aliased)
            {
                RenderOptions.SetEdgeMode(visual, aliased ? EdgeMode.Aliased : EdgeMode.Unspecified);
            }
        });
    }

    public static bool GetAliased(Visual visual) => visual.GetValue(AliasedProperty);
    public static void SetAliased(Visual visual, bool value) => visual.SetValue(AliasedProperty, value);
}
