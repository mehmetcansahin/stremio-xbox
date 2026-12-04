using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Stremio.Navigation;
using Stremio.Playback;
using Stremio.Presentation;
using Stremio.Settings;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Media;

namespace Stremio;

public sealed partial class MainPage
{
    private readonly List<Action> subtitleAppearanceRefreshers = new();
    private bool subtitleAppearanceDialogOpen;

    private void SubtitleAppearanceSettingsHost_Loaded(object sender, RoutedEventArgs e)
    {
        if (SubtitleAppearanceSettingsHost.Child is null)
            SubtitleAppearanceSettingsHost.Child = CreateSubtitleAppearancePanel();
    }

    private void RefreshSubtitleAppearance()
    {
        foreach (Action refresh in subtitleAppearanceRefreshers.ToArray())
            refresh();
    }

    private void SelectSubtitleAppearance(string style)
    {
        userSettings = StremioSubtitleStyle.Apply(userSettings, style);
        SetSubtitleColorButton(SubtitleForegroundColorButton,
            SubtitleForegroundColorSwatch, SubtitleForegroundColorValue,
            userSettings.SubtitleForegroundColor, "#FFFFFFFF");
        SetSubtitleColorButton(SubtitleBackgroundColorButton,
            SubtitleBackgroundColorSwatch, SubtitleBackgroundColorValue,
            userSettings.SubtitleBackgroundColor, "#00000000");
        SetSubtitleColorButton(SubtitleOutlineColorButton,
            SubtitleOutlineColorSwatch, SubtitleOutlineColorValue,
            userSettings.SubtitleOutlineColor, "#FF000000");
        PersistUserSettings(SubtitleAppearanceSettingsHost);
    }

    private async Task ShowSubtitleAppearanceAsync()
    {
        if (subtitleAppearanceDialogOpen)
            return;
        subtitleAppearanceDialogOpen = true;
        ShowPlayerControls();
        StopPlayerControlsAutoHide();
        // TV: the 540 px view left the dialog about 390 px for content, which cut the Style row
        // in half (QA 567). A compact panel fits, and the scroller keeps larger text reachable.
        FrameworkElement panel = CreateSubtitleAppearancePanel(
            compact: shellLayout?.IsTelevision == true, out Action activate, out Action deactivate);
        try
        {
            var dialog = new ContentDialog
            {
                Title = Localized("SubtitleAppearanceTitle", "Subtitle appearance"),
                Content = new ScrollViewer
                {
                    Content = panel,
                    HorizontalScrollMode = ScrollMode.Disabled,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
                },
                CloseButtonText = Localized("Close", "Close"),
                DefaultButton = ContentDialogButton.Close,
                FlowDirection = App.InterfaceFlowDirection,
            };
            dialog.Opened += (_, _) => activate();
            await ShowDialogAsync(dialog, "Subtitle appearance dialog could not open");
        }
        finally
        {
            deactivate();
            subtitleAppearanceDialogOpen = false;
            if (PlayerSurface.Visibility == Visibility.Visible)
            {
                ShowPlayerControls();
                PlayerSubtitleButton.Focus(FocusState.Programmatic);
            }
        }
    }

    private FrameworkElement CreateSubtitleAppearancePanel() =>
        CreateSubtitleAppearancePanel(compact: false, out _, out _);

    private FrameworkElement CreateSubtitleAppearancePanel(bool compact, out Action activate, out Action deactivate)
    {
        var panel = new StackPanel { Width = 490, MaxWidth = 490, Spacing = compact ? 10 : 14 };
        var preview = new Grid { Height = compact ? 96 : 136, IsHitTestVisible = false };
        var gradient = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0), EndPoint = new Point(1, 1),
        };
        gradient.GradientStops.Add(new GradientStop
            { Color = Color.FromArgb(255, 25, 32, 49), Offset = 0 });
        gradient.GradientStops.Add(new GradientStop
            { Color = Color.FromArgb(255, 111, 125, 140), Offset = .55 });
        gradient.GradientStops.Add(new GradientStop
            { Color = Color.FromArgb(255, 201, 200, 190), Offset = 1 });
        preview.Background = gradient;
        panel.Children.Add(new Border { Child = preview, CornerRadius = new CornerRadius(8) });

        var sizeButtons = new Dictionary<int, ToggleButton>();
        panel.Children.Add(AppearanceLabel(Localized("SubtitleAppearanceSize", "Size")));
        var sizes = new Grid { ColumnSpacing = 8 };
        foreach (var option in new[]
        {
            (Percent: 80, Key: "SubtitleSizeSmall", Label: "Small"),
            (Percent: 100, Key: "SubtitleSizeMedium", Label: "Medium"),
            (Percent: 120, Key: "SubtitleSizeLarge", Label: "Large"),
        })
        {
            string label = Localized(option.Key, option.Label);
            var sample = new TextBlock
            {
                Text = "Aa", FontFamily = new FontFamily("Arial"),
                FontSize = 24 * option.Percent / 100d,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            ToggleButton button = AppearanceButton(label, sample, compact);
            button.Click += (_, _) =>
            {
                SelectComboTag(SubtitleSizeCombo, option.Percent.ToString(CultureInfo.InvariantCulture));
                RefreshSubtitleAppearance();
            };
            AddAppearanceColumn(sizes, button);
            sizeButtons.Add(option.Percent, button);
        }
        panel.Children.Add(sizes);

        // stremio-core's subtitlesBold: one switch, independent of the style preset.
        string boldLabel = Localized("SubtitleAppearanceBold", "Bold");
        var boldRow = new Grid();
        boldRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        boldRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        TextBlock boldHeading = AppearanceLabel(boldLabel);
        boldHeading.VerticalAlignment = VerticalAlignment.Center;
        boldRow.Children.Add(boldHeading);
        var boldToggle = new ToggleSwitch
        {
            IsOn = userSettings.SubtitleBold,
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(boldToggle, boldLabel);
        Grid.SetColumn(boldToggle, 1);
        boldToggle.Loaded += ToggleSwitchFocusRing_Loaded;
        boldToggle.Toggled += (_, _) =>
        {
            if (boldToggle.IsOn == userSettings.SubtitleBold)
                return;
            userSettings = userSettings with { SubtitleBold = boldToggle.IsOn };
            PersistUserSettings(SubtitleAppearanceSettingsHost);
        };
        boldRow.Children.Add(boldToggle);
        panel.Children.Add(boldRow);

        panel.Children.Add(AppearanceLabel(Localized("SubtitleAppearanceStyle", "Style")));
        var styles = new Grid { ColumnSpacing = 6 };
        var styleButtons = new Dictionary<string, ToggleButton>();
        foreach (var option in new[]
        {
            (Id: "shadow", Key: "SubtitleStyleShadow", Label: "Shadow"),
            (Id: "dark", Key: "SubtitleStyleDark", Label: "Dark"),
            (Id: "contrast", Key: "SubtitleStyleContrast", Label: "Contrast"),
            (Id: "light", Key: "SubtitleStyleLight", Label: "Light"),
            (Id: "custom", Key: "SubtitleStyleCustom", Label: "Custom"),
        })
        {
            string label = Localized(option.Key, option.Label);
            StremioSubtitleAppearance appearance = StremioSubtitleStyle.Resolve(
                StremioSubtitleStyle.Apply(userSettings, option.Id));
            var sample = new Border
            {
                Padding = new Thickness(8, 1, 8, 1),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Background = AppearanceBrush(appearance.Background),
                Child = new TextBlock
                {
                    Text = "Aa", FontFamily = new FontFamily("Arial"), FontSize = 23,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = AppearanceBrush(appearance.Foreground),
                },
            };
            ToggleButton button = AppearanceButton(label, sample, compact);
            button.Click += (_, _) => SelectSubtitleAppearance(option.Id);
            AddAppearanceColumn(styles, button);
            styleButtons.Add(option.Id, button);
        }
        panel.Children.Add(styles);

        // Use the player's renderer so this preview exercises the same masks,
        // line alignment and style switches as actual subtitle cues.
        SubtitleOverlayPresenter? presenter = null;
        var snapshot = new SubtitlePresentationSnapshot([
            new SubtitleCuePresentation("appearance-preview",
                [new SubtitleTextRun(Localized("SubtitleAppearancePreview",
                    "Your subtitles will look like this."))], false, TimeSpan.Zero),
        ]);
        void Refresh()
        {
            foreach (var entry in sizeButtons)
                entry.Value.IsChecked = entry.Key == userSettings.SubtitleSizePercent;
            foreach (var entry in styleButtons)
                entry.Value.IsChecked = entry.Key == userSettings.SubtitleStyle;
            boldToggle.IsOn = userSettings.SubtitleBold;
            StremioSubtitleAppearance appearance = StremioSubtitleStyle.Resolve(userSettings);
            if (styleButtons["custom"].Content is StackPanel customContent &&
                customContent.Children[0] is Grid customSampleHost &&
                customSampleHost.Children[0] is Border customSample)
            {
                customSample.Background = AppearanceBrush(userSettings.SubtitleBackgroundColor);
                ((TextBlock)customSample.Child).Foreground = AppearanceBrush(userSettings.SubtitleForegroundColor);
            }
            if (presenter is null || preview.ActualWidth <= 32)
                return;
            double scale = userSettings.SubtitleSizePercent / 100d;
            var metrics = new SubtitleLayoutMetrics(26 * scale, .6 * scale, 1.8 * scale,
                new ShellInsets(16, 16, 16, 28), preview.ActualWidth - 32);
            presenter.Update(snapshot, metrics, appearance.Foreground, appearance.Background,
                appearance.Outline, appearance.ShadowEnabled, appearance.OutlineEnabled,
                userSettings.SubtitleBold);
        }
        void Activate()
        {
            if (presenter is not null)
                return;
            presenter = new SubtitleOverlayPresenter(preview);
            subtitleAppearanceRefreshers.Add(Refresh);
            Refresh();
        }
        void Deactivate()
        {
            subtitleAppearanceRefreshers.Remove(Refresh);
            presenter?.Dispose();
            presenter = null;
        }
        activate = Activate;
        deactivate = Deactivate;
        panel.Loaded += (_, _) => Activate();
        panel.Unloaded += (_, _) => Deactivate();
        preview.SizeChanged += (_, _) => Refresh();
        return panel;
    }

    private static TextBlock AppearanceLabel(string text) => new()
    {
        Text = text, FontSize = 15, FontWeight = FontWeights.SemiBold,
    };

    private static ToggleButton AppearanceButton(string label, UIElement sample, bool compact)
    {
        var sampleHost = new Grid { Height = compact ? 28 : 36 };
        sampleHost.Children.Add(sample);
        var content = new StackPanel { Spacing = 5 };
        content.Children.Add(sampleHost);
        content.Children.Add(new TextBlock
        {
            Text = label, FontSize = 12, TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        });
        var button = new ToggleButton
        {
            Content = content, Padding = new Thickness(5), MinHeight = compact ? 60 : 78,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            UseSystemFocusVisuals = true,
            CornerRadius = new CornerRadius(6),
        };
        ApplyShellFocusRing(button);
        // Keep selected swatches in the app palette instead of the OS accent.
        Brush accent = (Brush)Application.Current.Resources["StremioAccentBrush"];
        button.Resources["ToggleButtonBackground"] = Application.Current.Resources["StremioSurfaceRaisedBrush"];
        button.Resources["ToggleButtonBackgroundChecked"] = accent;
        button.Resources["ToggleButtonBackgroundCheckedPointerOver"] = accent;
        button.Resources["ToggleButtonBorderBrushChecked"] = accent;
        AutomationProperties.SetName(button, label);
        return button;
    }

    private static void AddAppearanceColumn(Grid grid, FrameworkElement child)
    {
        Grid.SetColumn(child, grid.ColumnDefinitions.Count);
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(child);
    }

    private static SolidColorBrush AppearanceBrush(string value)
    {
        StremioSubtitleColor.TryParse(value, out var color);
        return new SolidColorBrush(Color.FromArgb(color.Alpha, color.Red, color.Green, color.Blue));
    }
}
