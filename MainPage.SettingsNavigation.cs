using System.Collections.Generic;
using Stremio.Navigation;
using Windows.Foundation;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace Stremio;

public sealed partial class MainPage
{
    // Projection XY focus skipped the right-column Settings rows (UI Language,
    // the Interface toggles, Default subtitles language) below a left control,
    // and SettingsScrollViewer stepped toward the far target with no visible
    // focus. Up/Down step through the rows instead; Left/Right, the first row
    // and an open drop-down keep native focus. Down from the last row stays:
    // nothing is below the form, and native XY jumped to the rail's Addons.
    private bool TryMoveSettingsRowFocus(DependencyObject? source, FocusNavigationDirection direction)
    {
        if (direction is not (FocusNavigationDirection.Up or FocusNavigationDirection.Down) ||
            !IsDescendantOf(source, SettingsContentPanel) ||
            FindVisualAncestor<ComboBox>(source) is { IsDropDownOpen: true })
            return false;
        var controls = new List<Control>();
        CollectSettingsRowControls(SettingsContentPanel, controls);
        int current = controls.FindIndex(control => IsDescendantOf(source, control));
        if (current < 0)
            return false;
        List<SettingsRowBounds> bounds = controls.ConvertAll(control =>
        {
            Rect rect = control.TransformToVisual(SettingsContentPanel)
                .TransformBounds(new Rect(0, 0, control.ActualWidth, control.ActualHeight));
            return new SettingsRowBounds(rect.Left, rect.Top, rect.Right, rect.Bottom);
        });
        int next = SettingsRowFocusPolicy.FindVerticalNeighbor(
            bounds, current, direction == FocusNavigationDirection.Down);
        // Keyboard state keeps the focus ring; the TV safe-viewport pass
        // scrolls the row into view.
        if (next < 0)
            return direction == FocusNavigationDirection.Down;
        if (!controls[next].Focus(FocusState.Keyboard))
            return false;
        // A row step is the user's directional move, so it is the position
        // Back returns to, as for native XY moves.
        ObserveShellContentFocus(controls[next]);
        return true;
    }

    private static void CollectSettingsRowControls(DependencyObject parent, List<Control> controls)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            if (VisualTreeHelper.GetChild(parent, i) is not UIElement { Visibility: Visibility.Visible } child)
                continue;
            if (child is Control { IsTabStop: true, IsEnabled: true } control)
            {
                if (control.ActualWidth > 0 && control.ActualHeight > 0)
                    controls.Add(control);
            }
            else if (child is not Control { IsEnabled: false })
            {
                CollectSettingsRowControls(child, controls);
            }
        }
    }
}
