using System;
using System.Globalization;
using System.Reflection;
using Stremio.Settings;
using Windows.ApplicationModel;
using Windows.Globalization;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace Stremio
{
    public sealed partial class MainPage
    {
        private StremioUserSettings userSettings = StremioUserSettings.Default;
        private bool restoringUserSettings = true;

        private void UpdateVersionInformation()
        {
            PackageVersion packageVersion = Package.Current.Id.Version;
            string appVersion = StremioVersionInfo.FormatPackageVersion(
                packageVersion.Major,
                packageVersion.Minor,
                packageVersion.Build,
                packageVersion.Revision);
            string? informationalVersion = typeof(MainPage).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                .InformationalVersion;

            AppVersionText.Text =
                $"{Localized("SettingsAppVersionLabel", "App Version")}: {appVersion}";
            BuildVersionText.Text =
                $"{Localized("SettingsBuildVersionLabel", "Build Version")}: " +
                StremioVersionInfo.GetBuildIdentifier(informationalVersion);
            ServerVersionText.Text =
                $"{Localized("SettingsServerVersionLabel", "Server Version")}: Native";
            ShellVersionText.Text =
                $"{Localized("SettingsShellVersionLabel", "Shell Version")}: Xbox UWP";
            PlatformBadgeText.Text = DesktopDevelopmentMode.IsEnabled
                ? "WINDOWS DEV • X64"
                : "XBOX • X64";
        }

        private void SettingsSectionButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || button.Tag is not string name)
                return;
            UpdateSettingsSectionVisuals(name);
            FrameworkElement? section = name switch
            {
                nameof(GeneralSettingsSection) => GeneralSettingsSection,
                nameof(InterfaceSettingsSection) => InterfaceSettingsSection,
                nameof(PlayerSettingsSection) => PlayerSettingsSection,
                nameof(StreamingSettingsSection) => StreamingSettingsSection,
                nameof(ShortcutsSettingsSection) => ShortcutsSettingsSection,
                _ => null,
            };
            if (section is not null)
                ScrollSettingsSectionToTop(section);
        }

        private void ScrollSettingsSectionToTop(FrameworkElement section)
        {
            SettingsScrollViewer.UpdateLayout();
            double relativeTop = section
                .TransformToVisual(SettingsScrollViewer)
                .TransformPoint(new Windows.Foundation.Point(0, 0))
                .Y;
            double targetOffset = StremioSettingsForm.SectionScrollOffset(
                SettingsScrollViewer.VerticalOffset,
                relativeTop,
                shellLayout?.IsTelevision == true
                    ? StremioSettingsForm.TelevisionSectionTopOffset
                    : StremioSettingsForm.SectionTopOffset);
            SettingsScrollViewer.ChangeView(null, targetOffset, null, true);
        }

        private void UpdateSettingsSectionVisuals(string selectedSection)
        {
            Brush selectedBackground = CreateShellBrush(0x14, 0xFF, 0xFF, 0xFF);
            Brush transparent = new SolidColorBrush(Colors.Transparent);
            Brush text = CreateShellBrush(0xE6, 0xFF, 0xFF, 0xFF);
            Brush muted = CreateShellBrush(0x99, 0xFF, 0xFF, 0xFF);
            Button[] buttons =
            {
                GeneralSettingsNavButton,
                InterfaceSettingsNavButton,
                PlayerSettingsNavButton,
                StreamingSettingsNavButton,
                ShortcutsSettingsNavButton,
            };

            foreach (Button button in buttons)
            {
                bool selected = string.Equals(
                    button.Tag?.ToString(),
                    selectedSection,
                    StringComparison.Ordinal);
                button.Background = selected ? selectedBackground : transparent;
                button.Foreground = selected ? text : muted;
            }
        }

        private void RestoreUserSettings()
        {
            userSettings = localStateStore.RestoreUserSettings();
            playbackService.SubtitleSizePercent = userSettings.SubtitleSizePercent;
            playbackService.DefaultSubtitleLanguage = userSettings.DefaultSubtitleLanguage;
            playbackService.SecondarySubtitleLanguage = userSettings.SecondarySubtitleLanguage;
            playbackService.DefaultAudioLanguage = userSettings.DefaultAudioLanguage;
            playbackService.SurroundSoundEnabled = userSettings.SurroundSound;
            playbackService.SubtitleForegroundColor = userSettings.SubtitleForegroundColor;
            playbackService.SubtitleBackgroundColor = userSettings.SubtitleBackgroundColor;
            playbackService.SubtitleOutlineColor = userSettings.SubtitleOutlineColor;
            restoringUserSettings = true;
            try
            {
                PopulateInterfaceLanguageCombo();
                PopulateMediaLanguageCombo(SubtitleLanguageCombo, includeNone: true);
                PopulateMediaLanguageCombo(
                    SecondarySubtitleLanguageCombo,
                    includeNone: true);
                PopulateMediaLanguageCombo(AudioLanguageCombo, includeNone: false);
                SelectComboTag(UiLanguageCombo, userSettings.InterfaceLanguage);
                EscapeFullscreenToggle.IsOn = userSettings.EscapeExitsFullScreen;
                BlurUnwatchedToggle.IsOn = userSettings.BlurUnwatchedEpisodeImages;
                GamepadSupportToggle.IsOn = true;
                SelectComboTag(
                    SubtitleLanguageCombo,
                    userSettings.DefaultSubtitleLanguage);
                SelectComboTag(
                    SecondarySubtitleLanguageCombo,
                    userSettings.SecondarySubtitleLanguage);
                SelectComboTag(
                    SubtitleSizeCombo,
                    userSettings.SubtitleSizePercent.ToString(CultureInfo.InvariantCulture));
                SelectComboTag(AudioLanguageCombo, userSettings.DefaultAudioLanguage);
                SetSubtitleColorButton(
                    SubtitleForegroundColorButton,
                    SubtitleForegroundColorSwatch,
                    SubtitleForegroundColorValue,
                    userSettings.SubtitleForegroundColor,
                    "#FFFFFFFF");
                SetSubtitleColorButton(
                    SubtitleBackgroundColorButton,
                    SubtitleBackgroundColorSwatch,
                    SubtitleBackgroundColorValue,
                    userSettings.SubtitleBackgroundColor,
                    "#00000000");
                SetSubtitleColorButton(
                    SubtitleOutlineColorButton,
                    SubtitleOutlineColorSwatch,
                    SubtitleOutlineColorValue,
                    userSettings.SubtitleOutlineColor,
                    "#FF000000");
                SurroundSoundToggle.IsOn = userSettings.SurroundSound;
                SelectComboTag(
                    SeekSecondsCombo,
                    userSettings.SeekSeconds.ToString(CultureInfo.InvariantCulture));
                SelectComboTag(
                    ShiftSeekSecondsCombo,
                    userSettings.ShiftSeekSeconds.ToString(CultureInfo.InvariantCulture));
                PlayInBackgroundToggle.IsOn = userSettings.PlayInBackground;
                PauseWhenMinimizedToggle.IsOn = userSettings.PauseWhenMinimized;
                AutoPlayNextEpisodeToggle.IsOn = userSettings.AutoPlayNextEpisode;
                SelectComboTag(
                    NextVideoPopupDurationCombo,
                    userSettings.NextVideoPopupDurationSeconds.ToString(
                        CultureInfo.InvariantCulture));
                SelectComboTag(
                    CacheSizeCombo,
                    userSettings.CacheSizeMiB.ToString(CultureInfo.InvariantCulture));
                SelectComboTag(TorrentProfileCombo, userSettings.TorrentProfile);
            }
            finally
            {
                restoringUserSettings = false;
            }
            RefreshSubtitleAppearance();
        }

        private void SettingsControl_SelectionChanged(
            object sender,
            SelectionChangedEventArgs e)
        {
            PersistUserSettings(sender);
        }

        private void SettingsControl_Toggled(object sender, RoutedEventArgs e)
        {
            PersistUserSettings(sender);
        }

        private async void SubtitleColorButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (sender is not Button button)
                return;

            string fallback;
            string title;
            Border swatch;
            TextBlock valueText;
            if (ReferenceEquals(button, SubtitleForegroundColorButton))
            {
                fallback = "#FFFFFFFF";
                title = Localized(
                    "SelectSubtitleTextColor",
                    "Select subtitles color");
                swatch = SubtitleForegroundColorSwatch;
                valueText = SubtitleForegroundColorValue;
            }
            else if (ReferenceEquals(button, SubtitleBackgroundColorButton))
            {
                fallback = "#00000000";
                title = Localized(
                    "SelectSubtitleBackgroundColor",
                    "Select subtitles background color");
                swatch = SubtitleBackgroundColorSwatch;
                valueText = SubtitleBackgroundColorValue;
            }
            else if (ReferenceEquals(button, SubtitleOutlineColorButton))
            {
                fallback = "#FF000000";
                title = Localized(
                    "SelectSubtitleOutlineColor",
                    "Select subtitles outline color");
                swatch = SubtitleOutlineColorSwatch;
                valueText = SubtitleOutlineColorValue;
            }
            else
            {
                return;
            }

            string currentValue = button.Tag as string ?? fallback;
            if (!StremioSubtitleColor.TryParse(
                    currentValue,
                    out StremioSubtitleColor currentColor))
            {
                StremioSubtitleColor.TryParse(fallback, out currentColor);
            }

            var picker = new ColorPicker
            {
                Color = Color.FromArgb(
                    currentColor.Alpha,
                    currentColor.Red,
                    currentColor.Green,
                    currentColor.Blue),
                IsAlphaEnabled = true,
                IsColorChannelTextInputVisible = true,
                IsHexInputVisible = true,
                IsColorSliderVisible = true,
                IsColorSpectrumVisible = true,
                ColorSpectrumShape = ColorSpectrumShape.Box,
                MinWidth = 560,
            };
            var dialog = new ContentDialog
            {
                Title = title,
                Content = picker,
                PrimaryButtonText = Localized("Save", "Save"),
                CloseButtonText = Localized("Cancel", "Cancel"),
                DefaultButton = ContentDialogButton.Primary,
                FlowDirection = App.InterfaceFlowDirection,
            };
            ContentDialogResult result = await ShowDialogAsync(
                dialog,
                "Subtitle color dialog could not open");
            if (result != ContentDialogResult.Primary)
                return;

            Color selected = picker.Color;
            string normalized = new StremioSubtitleColor(
                selected.A,
                selected.R,
                selected.G,
                selected.B).ToArgbHex();
            SetSubtitleColorButton(
                button,
                swatch,
                valueText,
                normalized,
                fallback);
            userSettings = userSettings with { SubtitleStyle = "custom" };
            PersistUserSettings(button);
        }

        private void PersistUserSettings(object sender)
        {
            if (restoringUserSettings)
                return;

            string primarySubtitle = GetComboTag(SubtitleLanguageCombo, "eng");
            string secondarySubtitle = GetComboTag(
                SecondarySubtitleLanguageCombo,
                string.Empty);
            userSettings = new StremioUserSettings
            {
                InterfaceLanguage = GetComboTag(UiLanguageCombo, "en-US"),
                EscapeExitsFullScreen = EscapeFullscreenToggle.IsOn,
                BlurUnwatchedEpisodeImages = BlurUnwatchedToggle.IsOn,
                GamepadSupport = true,
                DefaultSubtitleLanguage = primarySubtitle,
                SecondarySubtitleLanguage = secondarySubtitle,
                SubtitleSizePercent = GetComboInteger(SubtitleSizeCombo, 100),
                SubtitleStyle = userSettings.SubtitleStyle,
                SubtitleBold = userSettings.SubtitleBold,
                DefaultAudioLanguage = GetComboTag(AudioLanguageCombo, "eng"),
                SurroundSound = SurroundSoundToggle.IsOn,
                SeekSeconds = GetComboInteger(SeekSecondsCombo, 10),
                ShiftSeekSeconds = GetComboInteger(ShiftSeekSecondsCombo, 3),
                PlayInBackground = PlayInBackgroundToggle.IsOn,
                PauseWhenMinimized = PauseWhenMinimizedToggle.IsOn,
                SubtitleForegroundColor = GetSubtitleColorButtonValue(
                    SubtitleForegroundColorButton,
                    "#FFFFFFFF"),
                SubtitleBackgroundColor = GetSubtitleColorButtonValue(
                    SubtitleBackgroundColorButton,
                    "#00000000"),
                SubtitleOutlineColor = GetSubtitleColorButtonValue(
                    SubtitleOutlineColorButton,
                    "#FF000000"),
                AutoPlayNextEpisode = AutoPlayNextEpisodeToggle.IsOn,
                NextVideoPopupDurationSeconds = GetComboInteger(
                    NextVideoPopupDurationCombo,
                    35),
                CacheSizeMiB = GetComboInteger(
                    CacheSizeCombo,
                    StremioUserSettings.DefaultCacheSizeMiB),
                TorrentProfile = GetComboTag(TorrentProfileCombo, "default"),
            }.Normalize();
            localStateStore.PersistUserSettings(userSettings);
            playbackService.SubtitleSizePercent = userSettings.SubtitleSizePercent;
            playbackService.DefaultSubtitleLanguage = userSettings.DefaultSubtitleLanguage;
            playbackService.SecondarySubtitleLanguage = userSettings.SecondarySubtitleLanguage;
            playbackService.DefaultAudioLanguage = userSettings.DefaultAudioLanguage;
            playbackService.SurroundSoundEnabled = userSettings.SurroundSound;
            playbackService.SubtitleForegroundColor = userSettings.SubtitleForegroundColor;
            playbackService.SubtitleBackgroundColor = userSettings.SubtitleBackgroundColor;
            playbackService.SubtitleOutlineColor = userSettings.SubtitleOutlineColor;
            RefreshSubtitleAppearance();
            UpdateSubtitleOverlay();

            bool languageRestartRequired = ReferenceEquals(sender, UiLanguageCombo);
            if (languageRestartRequired)
            {
                // The strings and the layout direction (right to left for
                // Arabic, Persian, Hebrew and Urdu) change together at the
                // restart, in App.RestorePrimaryLanguageOverride.
                ApplicationLanguages.PrimaryLanguageOverride =
                    userSettings.InterfaceLanguage;
            }

            bool streamingRestartRequired = initialized &&
                (ReferenceEquals(sender, CacheSizeCombo) ||
                 ReferenceEquals(sender, TorrentProfileCombo));
            StremioSettingsSaveNotice notice = StremioSettingsForm.SaveNotice(
                languageRestartRequired,
                streamingRestartRequired);
            SettingsSaveStatusText.Text = notice switch
            {
                StremioSettingsSaveNotice.RestartForLanguage => Localized(
                    "SettingsSavedRestartLanguage",
                    "Saved. Restart Stremio to apply the interface language."),
                StremioSettingsSaveNotice.RestartForStreaming => Localized(
                    "SettingsSavedRestartStreaming",
                    "Saved. The streaming change takes effect after restarting Stremio."),
                _ => Localized("SettingsSaved", "Settings saved."),
            };
            SettingsSaveStatusText.Visibility = Visibility.Visible;
        }

        private static string GetSubtitleColorButtonValue(
            Button button,
            string fallback) =>
            StremioSubtitleColor.Normalize(button.Tag as string, fallback);

        private static void SetSubtitleColorButton(
            Button button,
            Border swatch,
            TextBlock valueText,
            string? value,
            string fallback)
        {
            string normalized = StremioSubtitleColor.Normalize(value, fallback);
            StremioSubtitleColor.TryParse(
                normalized,
                out StremioSubtitleColor parsed);
            button.Tag = normalized;
            valueText.Text = normalized;
            swatch.Background = new SolidColorBrush(Color.FromArgb(
                parsed.Alpha,
                parsed.Red,
                parsed.Green,
                parsed.Blue));
        }

        private static int GetComboInteger(ComboBox comboBox, int fallback) =>
            StremioSettingsForm.ParseInteger(
                GetComboTag(comboBox, fallback.ToString(CultureInfo.InvariantCulture)),
                fallback);

        private void PopulateMediaLanguageCombo(
            ComboBox comboBox,
            bool includeNone)
        {
            comboBox.Items.Clear();
            if (includeNone)
            {
                comboBox.Items.Add(new ComboBoxItem
                {
                Content = Localized("NoneOption", "None"),
                    Tag = string.Empty,
                });
            }

            // The interface language's own first, then by name.
            foreach (StremioLanguageOption language in StremioSettingsForm.MediaLanguages(
                userSettings.InterfaceLanguage,
                CultureInfo.CurrentCulture))
            {
                comboBox.Items.Add(new ComboBoxItem
                {
                    Content = language.Name,
                    Tag = language.Code,
                });
            }
        }

        private void PopulateInterfaceLanguageCombo()
        {
            UiLanguageCombo.Items.Clear();
            // The current language first, then by name.
            foreach (StremioInterfaceLanguage language in StremioSettingsForm.InterfaceLanguages(
                userSettings.InterfaceLanguage,
                CultureInfo.CurrentCulture))
            {
                UiLanguageCombo.Items.Add(new ComboBoxItem
                {
                    Content = language.Name,
                    Tag = language.Locale,
                });
            }
        }

        private async void ReloadStreamingEngineButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (sender is not Button button || !button.IsEnabled)
                return;

            button.IsEnabled = false;
            StreamingStatusValueText.Text = Localized(
                "StreamingStatusReloading",
                "Reloading");
            SettingsSaveStatusText.Text = Localized(
                "StreamingReloading",
                "Reloading the native Xbox streaming engine...");
            SettingsSaveStatusText.Visibility = Visibility.Visible;
            try
            {
                await ShutdownAsync();
                await InitializePrototypeAsync();
                if (torrentSession is null)
                {
                    throw new InvalidOperationException(
                        "The native Xbox streaming engine did not restart.");
                }

                StreamingStatusValueText.Text = Localized(
                    "StreamingStatusOnline",
                    "Online");
                StreamingStatusValueText.Foreground =
                    CreateShellBrush(0xFF, 0x3C, 0xEA, 0xA0);
                SettingsSaveStatusText.Text = Localized(
                    "StreamingReloaded",
                    "Native Xbox streaming engine reloaded.");
            }
            catch (Exception exception)
            {
                await AppendRuntimeDiagnosticAsync(
                    "Streaming engine reload failed",
                    exception);
                StreamingStatusValueText.Text = Localized(
                    "StreamingStatusError",
                    "Error");
                StreamingStatusValueText.Foreground =
                    CreateShellBrush(0xFF, 0xE4, 0x5C, 0x75);
                SettingsSaveStatusText.Text = Localized(
                    "GenericErrorStatus",
                    "Something went wrong!");
            }
            finally
            {
                button.IsEnabled = true;
            }
        }
    }
}
