using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.AnimatedVisuals;

namespace Asuka.App;

/// <summary>Overlays the native Find animation on a search TextBox without taking input.</summary>
public sealed class SearchField : Grid
{
    public SearchField()
    {
        var icon = new AnimatedIcon
        {
            Width = 16,
            Height = 16,
            Margin = new Thickness(10, 0, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Source = new AnimatedFindVisualSource(),
            FallbackIconSource = new FontIconSource { Glyph = "\uE721" },
        };
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        Canvas.SetZIndex(icon, 1);
        Children.Add(icon);

        var hovered = false;
        var focused = false;
        void UpdateIcon() => AnimatedIcon.SetState(icon,
            (hovered || focused) && FluentMotion.AreAnimationsEnabled ? "PointerOver" : "Normal");

        PointerEntered += (_, _) => { hovered = true; UpdateIcon(); };
        PointerExited += (_, _) => { hovered = false; UpdateIcon(); };
        GotFocus += (_, _) => { focused = true; UpdateIcon(); };
        LostFocus += (_, _) => { focused = false; UpdateIcon(); };
    }
}
