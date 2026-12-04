using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Account;
using Stremio.Presentation;
using Stremio.Storage;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;

namespace Stremio
{
    public sealed partial class MainPage
    {
        private CancellationTokenSource? accountLinkCancellation;
        private bool traktAuthPending;
        private bool traktRefreshActive;
        private StremioLinkCode? activeLinkCode;

        private void ProfileMenuButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement anchor)
                return;

            Flyout flyout = RentFlyout(ShellFlyout.Profile, AttachProfileMenuLifetime);
            flyout.Placement = FlyoutPlacementMode.BottomEdgeAlignedRight;
            var presenterStyle = new Style(typeof(FlyoutPresenter));
            presenterStyle.Setters.Add(new Setter(
                Control.PaddingProperty,
                new Thickness(0)));
            presenterStyle.Setters.Add(new Setter(
                Control.BackgroundProperty,
                new SolidColorBrush(Colors.Transparent)));
            presenterStyle.Setters.Add(new Setter(
                Control.BorderThicknessProperty,
                new Thickness(0)));
            presenterStyle.Setters.Add(new Setter(
                FrameworkElement.MinWidthProperty,
                307d));
            flyout.FlyoutPresenterStyle = presenterStyle;

            var content = new StackPanel();
            content.Children.Add(CreateProfileAccountHeader(flyout));
            content.Children.Add(new Border
            {
                Height = 1,
                Margin = new Thickness(10, 2, 10, 4),
                Background = CreateShellBrush(0x24, 0xFF, 0xFF, 0xFF),
            });
            Button settingsItem = CreateProfileMenuButton(
                Localized("Settings", "Settings"),
                "settings",
                () =>
                {
                    pendingProfileMenuRouteFocus = ShellView.Settings;
                    flyout.Hide();
                    NavigateToShellView(ShellView.Settings);
                    UpdateSettingsSectionVisuals(nameof(GeneralSettingsSection));
                    SettingsScrollViewer.ChangeView(null, 0, null, true);
                });
            profileMenuEntry = settingsItem;
            content.Children.Add(settingsItem);
            content.Children.Add(CreateProfileMenuButton(
                Localized("Addons", "Addons"),
                "addons-outline",
                () =>
                {
                    flyout.Hide();
                    NavigateToShellView(ShellView.Addons);
                }));
            content.Children.Add(CreateProfileMenuButton(
                Localized("PlayUrlMagnetLink", "Play URL/Magnet link"),
                "magnet-link",
                () =>
                {
                    // Runs from Closed, after the Popup hands focus back to the
                    // profile button, so the search box can take it on Xbox.
                    pendingProfileMenuPlayUrl = true;
                    flyout.Hide();
                }));
            content.Children.Add(CreateProfileMenuButton(
                Localized("HelpFeedback", "Help & Feedback"),
                "help",
                async () =>
                {
                    flyout.Hide();
                    await TryLaunchExternalUriAsync(
                        new Uri("https://stremio.zendesk.com/"),
                        "Account menu URI launch failed");
                }));

            flyout.Content = new Border
            {
                Width = 307,
                Margin = new Thickness(0, 16, 0, 0),
                Padding = new Thickness(12, 12, 12, 22),
                CornerRadius = new CornerRadius(12),
                Background = CreateShellBrush(0xFF, 0x20, 0x1C, 0x3D),
                BorderBrush = CreateShellBrush(0x2C, 0x9B, 0x82, 0xFF),
                BorderThickness = new Thickness(1),
                Child = new ScrollViewer
                {
                    Content = content,
                    MaxHeight = Math.Max(120, (shellLayout?.Height ?? 540) - (shellLayout?.HeaderHeight ?? 77) - 56),
                    VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                },
            };
            if (shellLayout is not null)
                ApplyResponsiveTypography(content, shellLayout);
            flyout.ShowAt(anchor);
        }

        // The route a profile menu item opened, waiting for the menu to
        // finish closing; any directional move by the user cancels it.
        private ShellView? pendingProfileMenuRouteFocus;

        // The item the profile menu opens on. The flyout's own first focus was
        // the header's Log out, so a second A press signed out (QA 567).
        private Button? profileMenuEntry;

        // Play URL/Magnet link was chosen; it runs once the menu has closed.
        private bool pendingProfileMenuPlayUrl;

        // Once per retained flyout (MainPage.Flyouts.cs). While the menu
        // closes, its Popup hands focus back to the profile button, and the
        // route's own entry focus runs on the dispatcher, so whichever came
        // last won (QA 470: Settings opened on Sign out 1 time in 4). Closed
        // is raised after the Popup's hand-back, when the presenter unloads,
        // so focusing the route's entry from there gives the same result
        // every time.
        private void AttachProfileMenuLifetime(Flyout flyout)
        {
            flyout.Opened += (_, _) => profileMenuEntry?.Focus(FocusState.Keyboard);
            flyout.Closed += (_, _) =>
            {
                if (pendingProfileMenuPlayUrl)
                {
                    pendingProfileMenuPlayUrl = false;
                    _ = Dispatcher.RunAsync(CoreDispatcherPriority.Low, async () => await PlayClipboardLinkAsync());
                    return;
                }
                if (pendingProfileMenuRouteFocus is null)
                    return;
                _ = Dispatcher.RunAsync(CoreDispatcherPriority.Low, () =>
                {
                    ShellView? view = pendingProfileMenuRouteFocus;
                    pendingProfileMenuRouteFocus = null;
                    if (view == currentShellView)
                        TryFocusControl(DefaultFocusControl(currentShellView));
                });
            };
        }

        private Grid CreateProfileAccountHeader(Flyout flyout)
        {
            var header = new Grid
            {
                Height = shellLayout?.FlexibleText == true ? double.NaN : 78,
                MinHeight = 78,
                Padding = new Thickness(4, 4, 4, 6),
            };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(58) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var avatar = new Grid
            {
                Width = 54,
                Height = 54,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
            };
            avatar.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(27),
                Background = CreateShellBrush(0xFF, 0x34, 0x2E, 0x59),
                BorderBrush = CreateShellBrush(0xFF, 0x8C, 0x6C, 0xFF),
                BorderThickness = new Thickness(2),
            });
            avatar.Children.Add(OfficialIcon("person-outline-accent", 26));
            if (accountService.SignedInUser?.AvatarUri is not null)
            {
                var avatarImage = new Image
                {
                    Stretch = Stretch.UniformToFill,
                };
                avatar.Children.Add(avatarImage);
                CancellationToken cancellationToken =
                    shellCancellation?.Token ?? CancellationToken.None;
                _ = LoadProfileMenuAvatarImageAsync(
                    avatarImage,
                    accountService.SignedInUser,
                    cancellationToken);
            }
            header.Children.Add(avatar);

            var identity = new StackPanel
            {
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(identity, 1);
            StremioAccountPresence presence = accountService.Presence;
            var identityText = new TextBlock
            {
                Text = accountService.SignedInUser?.Email ?? (presence == StremioAccountPresence.Saved
                    ? Localized("AccountAuthentication", "Stremio account")
                    : Localized("AnonymousUser", "Anonymous user")),
                FontSize = 15,
                Foreground = CreateShellBrush(0xFF, 0xFF, 0xFF, 0xFF),
                // One line: TV typography wraps text, which broke a long address mid-word.
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            if (accountService.SignedInUser is not null)
            {
                identityText.Tapped += async (_, _) =>
                {
                    flyout.Hide();
                    await TryLaunchExternalUriAsync(
                        new Uri("https://www.stremio.com/acc-settings"),
                        "Account settings URI launch failed");
                };
            }
            identity.Children.Add(identityText);
            // A HyperlinkButton without a NavigateUri: App.xaml's implicit style gives it the
            // Settings link look, which a Style cast in code would lose under Release NativeAOT.
            var accountButton = new HyperlinkButton
            {
                Content = StremioAccountPanel.For(presence, accountService.SignedInUser).Action switch
                {
                    StremioAccountAction.SignOut => Localized("LogOut", "Log out"),
                    StremioAccountAction.RemoveFromDevice => Localized(
                        "RemoveAccountFromXbox",
                        "Remove account from this Xbox"),
                    _ => Localized("LoginOrSignup", "Log in / Sign up"),
                },
                Margin = new Thickness(-8, 1, 0, 0),
            };
            accountButton.Click += async (_, _) =>
            {
                flyout.Hide();
                // A saved account that did not load (offline at the start) or
                // a removal that did not finish is removed from here too.
                if (accountService.Presence is not StremioAccountPresence.None)
                {
                    // A failed sign-out is reported on the account panel.
                    if (!await SignOutAccountAsync())
                        ShowAccountSettings();
                    return;
                }
                ShowAccountSettings();
                AccountActionButton_Click(AccountActionButton, new RoutedEventArgs());
            };
            identity.Children.Add(accountButton);
            header.Children.Add(identity);
            return header;
        }

        private async Task LoadProfileMenuAvatarImageAsync(
            Image target,
            StremioAccountUser user,
            CancellationToken cancellationToken)
        {
            try
            {
                if (user.AvatarUri is null)
                    return;

                ImageSource source = await remoteImagePipeline.LoadRemoteImageSourceAsync(
                    user.AvatarUri,
                    decodePixelWidth: 108,
                    cancellationToken: cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (accountService.SignedInUser?.Id == user.Id)
                    target.Source = source;
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                await AppendRuntimeDiagnosticAsync(
                    "Profile menu avatar load failed",
                    exception);
            }
        }

        /// <summary>An icon from Assets/Icons, the official @stremio/stremio-icons set.</summary>
        private static Image OfficialIcon(string name, double size, double opacity = 1) => new()
        {
            Source = new SvgImageSource(new Uri($"ms-appx:///Assets/Icons/{name}.svg")),
            Width = size,
            Height = size,
            Opacity = opacity,
            VerticalAlignment = VerticalAlignment.Center,
        };

        // stremio-web NavMenu's icons: settings, addons-outline, magnet-link and help.
        private Button CreateProfileMenuButton(
            string label,
            string icon,
            Action action)
        {
            var content = new Grid();
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Image iconImage = OfficialIcon(icon, 23, opacity: 0.66);
            iconImage.HorizontalAlignment = HorizontalAlignment.Left;
            content.Children.Add(iconImage);
            var text = new TextBlock
            {
                Text = label,
                FontSize = 16,
                Foreground = CreateShellBrush(0xFF, 0xFF, 0xFF, 0xFF),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(text, 1);
            content.Children.Add(text);

            var button = new Button
            {
                Height = 50,
                Padding = new Thickness(10, 0, 10, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(8),
                Content = content,
            };
            ApplyShellFocusRing(button);
            AutomationProperties.SetName(button, label);
            button.Click += (_, _) => action();
            return button;
        }

        // At the start, before the local data is restored: an account removal
        // that an earlier run began and could not finish finishes first.
        // False while it still cannot: what it would clear stays unread, and
        // the account panel offers the removal again.
        private bool FinishInterruptedAccountRemoval()
        {
            try
            {
                accountService.FinishInterruptedRemoval();
                return true;
            }
            catch (Exception exception) when (
                exception is StremioCredentialRemovalException or StremioAccountDataRemovalException)
            {
                _ = AppendRuntimeDiagnosticAsync(
                    "Interrupted account removal could not finish",
                    exception);
                return false;
            }
        }

        private async Task RestoreAccountSessionAsync(CancellationToken cancellationToken)
        {
            string? authKey = accountService.LoadSavedSession();
            if (authKey is null)
            {
                UpdateAccountUi();
                return;
            }

            // The saved account can be removed while its user loads, and
            // after that failed, offline too.
            UpdateAccountUi(Localized(
                "AccountLoadingStatus",
                "Loading ..."));
            try
            {
                // False when a removal or a sign-in meanwhile replaced it.
                if (!await accountService.RestoreAccountSessionAsync(authKey, cancellationToken))
                    return;
                UpdateAccountUi(Localized(
                    "AccountRestoredStatus",
                    "Account restored. Library and addons are synchronized."));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (StremioApiException exception) when (exception.Code is 401 or 403)
            {
                try
                {
                    accountService.ClearAccountSession();
                    UpdateAccountUi(Localized(
                        "AccountSavedSessionExpiredStatus",
                        "Your saved session expired. Link the account again."));
                }
                catch (StremioCredentialRemovalException removalFailure)
                {
                    await ShowCredentialRemovalFailureAsync(
                        "Expired account session could not be cleared",
                        removalFailure);
                }
                catch (StremioAccountDataRemovalException removalFailure)
                {
                    await ShowAccountDataRemovalFailureAsync(
                        "Expired account data could not be cleared",
                        removalFailure);
                }
            }
            catch (Exception exception)
            {
                UpdateAccountUi(Localized(
                    "AccountRestoreFailedStatus",
                    "The account could not be synchronized. You can retry from here."));
                await AppendRuntimeDiagnosticAsync("Account restore failed", exception);
            }
        }

        private async void AccountActionButton_Click(object sender, RoutedEventArgs e)
        {
            // Signs out, or removes a saved account that did not load or a
            // removal that did not finish.
            if (accountService.Presence is not StremioAccountPresence.None)
            {
                await SignOutAccountAsync();
                return;
            }

            if (shellCancellation is null)
                return;

            AccountActionButton.IsEnabled = false;
            try
            {
                await ShowAccountAuthenticationDialogAsync(shellCancellation.Token);
            }
            catch (OperationCanceledException) when (shellCancellation.IsCancellationRequested)
            {
            }
            finally
            {
                AccountActionButton.IsEnabled = true;
            }
        }

        // True once the account is gone from this Xbox. False when its saved
        // auth key or its saved data could not be removed: that is no
        // sign-out, so the account panel says why and offers it again. The
        // server hears of the sign-out only after this Xbox forgot it.
        private async Task<bool> SignOutAccountAsync()
        {
            accountLinkCancellation?.Cancel();
            Task serverSignOut;
            try
            {
                serverSignOut = accountService.SignOutAccountAsync(shellCancellation?.Token);
            }
            catch (StremioAccountDataRemovalException exception)
            {
                await ShowAccountDataRemovalFailureAsync(
                    "Account data removal failed",
                    exception);
                return false;
            }
            catch (StremioCredentialRemovalException exception)
            {
                await ShowCredentialRemovalFailureAsync(
                    "Account sign-out failed",
                    exception);
                return false;
            }
            activeLinkCode = null;
            AccountLinkPanel.Visibility = Visibility.Collapsed;
            UpdateAccountUi(Localized("SignedOutOnXbox", "Signed out on this Xbox."));
            if (shellCancellation is not null)
                await LoadHomeAsync(shellCancellation.Token);
            await serverSignOut;
            return true;
        }

        // Never reported as a sign-out: the saved auth key is still on this
        // Xbox. The next start finishes the removal before it reads the data.
        private async Task ShowCredentialRemovalFailureAsync(
            string diagnosticContext,
            StremioCredentialRemovalException exception)
        {
            UpdateAccountUi(Localized(
                "AccountCredentialRemovalFailedStatus",
                "The saved sign-in could not be removed from this Xbox. Try again."));
            await AppendRuntimeDiagnosticAsync(diagnosticContext, exception);
        }

        // Never reported as a sign-out either. When the account had already
        // left the views, the Board loads again with the default addons,
        // without holding a dialog open; the saved data stays unread until a
        // retry or the next start clears it.
        private async Task ShowAccountDataRemovalFailureAsync(
            string diagnosticContext,
            StremioAccountDataRemovalException exception)
        {
            UpdateAccountUi(Localized(
                "AccountDataClearFailedStatus",
                "The account data on this Xbox could not be cleared. Try again."));
            if (accountService.Presence == StremioAccountPresence.RemovalPending &&
                shellCancellation is not null)
            {
                _ = LoadHomeAsync(shellCancellation.Token);
            }
            await AppendRuntimeDiagnosticAsync(diagnosticContext, exception);
        }

        // The account panel heads Settings' General section.
        private void ShowAccountSettings()
        {
            NavigateToShellView(ShellView.Settings);
            UpdateSettingsSectionVisuals(nameof(GeneralSettingsSection));
            SettingsScrollViewer.ChangeView(null, 0, null, true);
        }

        // The account service resets the local data on sign-out, on an
        // expired session and on a new sign-in: it empties the data here,
        // puts back the default addons, has the views refreshed, then clears
        // the saved copies itself (StremioLocalStateStore.ClearAccountData).
        void IStremioAccountLocalState.ClearLocalAccountData()
        {
            searchHistory.Clear();
            ClearNotificationCounts();

            LibraryItems.Clear();
            ContinueWatchingItems.Clear();
            libraryTombstones.Clear();
            ResetCalendarEpisodeReleases();

            // Core starts an empty StreamsBucket on sign-out and sign-in.
            streamsBucket.Clear();
        }

        void IStremioAccountLocalState.RefreshAfterLocalAccountReset()
        {
            RefreshInstalledAddonCards();
            ClearPendingAddonInput();
            // Home rows came from the previous addon set, e.g. Trakt lists.
            HomeCatalogRows.Clear();

            ApplyLibraryFilter();
            SynchronizeAllLibraryFlags();
            BuildCalendar();
            UpdateContinueWatchingVisibility();
        }

        private async Task ShowAccountAuthenticationDialogAsync(
            CancellationToken cancellationToken)
        {
            var modeSelector = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                SelectedIndex = 0,
                Margin = new Thickness(0, 0, 0, 14),
            };
            modeSelector.PreviewKeyDown += ControllerComboBox_PreviewKeyDown;
            modeSelector.Items.Add(new ComboBoxItem
            {
                Content = Localized("LogIn", "Log in"),
                Tag = "login",
            });
            modeSelector.Items.Add(new ComboBoxItem
            {
                Content = Localized("SignUp", "Sign up"),
                Tag = "signup",
            });

            var emailBox = new TextBox
            {
                Header = Localized("Email", "Email"),
                PlaceholderText = "name@example.com",
                Margin = new Thickness(0, 0, 0, 12),
            };
            AutomationProperties.SetName(emailBox, Localized("Email", "Email"));
            var passwordBox = new PasswordBox
            {
                Header = Localized("Password", "Password"),
                PasswordRevealMode = PasswordRevealMode.Peek,
                Margin = new Thickness(0, 0, 0, 12),
            };
            var confirmPasswordBox = new PasswordBox
            {
                Header = Localized("ConfirmPassword", "Confirm password"),
                PasswordRevealMode = PasswordRevealMode.Peek,
                Margin = new Thickness(0, 0, 0, 8),
                Visibility = Visibility.Collapsed,
            };
            var termsCheckBox = new CheckBox
            {
                Content = Localized("AcceptTerms", "I accept the Terms of Service"),
                Visibility = Visibility.Collapsed,
            };
            var termsLink = new HyperlinkButton
            {
                Content = Localized("TermsOfService", "Terms of Service"),
                NavigateUri = new Uri("https://www.stremio.com/tos"),
                HorizontalAlignment = HorizontalAlignment.Left,
                Visibility = Visibility.Collapsed,
            };
            var privacyCheckBox = new CheckBox
            {
                Content = Localized("AcceptPrivacy", "I accept the Privacy Policy"),
                Visibility = Visibility.Collapsed,
            };
            var privacyLink = new HyperlinkButton
            {
                Content = Localized("PrivacyPolicy", "Privacy Policy"),
                NavigateUri = new Uri("https://www.stremio.com/privacy"),
                HorizontalAlignment = HorizontalAlignment.Left,
                Visibility = Visibility.Collapsed,
            };
            var marketingCheckBox = new CheckBox
            {
                Content = Localized(
                    "MarketingConsent",
                    "Send me Stremio product news (optional)"),
                Visibility = Visibility.Collapsed,
            };
            var errorText = new TextBlock
            {
                Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 130, 146)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 10, 0, 0),
                Visibility = Visibility.Collapsed,
            };
            var form = new StackPanel { Width = 420 };
            form.Children.Add(modeSelector);
            form.Children.Add(emailBox);
            form.Children.Add(passwordBox);
            form.Children.Add(confirmPasswordBox);
            form.Children.Add(termsCheckBox);
            form.Children.Add(termsLink);
            form.Children.Add(privacyCheckBox);
            form.Children.Add(privacyLink);
            form.Children.Add(marketingCheckBox);
            form.Children.Add(errorText);

            var dialog = new ContentDialog
            {
                Title = Localized("AccountAuthentication", "Stremio account"),
                Content = form,
                PrimaryButtonText = Localized("LogIn", "Log in"),
                SecondaryButtonText = Localized("UseQrCode", "Use QR code"),
                CloseButtonText = Localized("Cancel", "Cancel"),
                DefaultButton = ContentDialogButton.Primary,
                FlowDirection = App.InterfaceFlowDirection,
            };

            bool authenticationCompleted = false;
            bool IsSignup() =>
                (modeSelector.SelectedItem as ComboBoxItem)?.Tag as string == "signup";
            void UpdateMode()
            {
                bool signup = IsSignup();
                confirmPasswordBox.Visibility = signup
                    ? Visibility.Visible
                    : Visibility.Collapsed;
                termsCheckBox.Visibility = signup ? Visibility.Visible : Visibility.Collapsed;
                termsLink.Visibility = signup ? Visibility.Visible : Visibility.Collapsed;
                privacyCheckBox.Visibility = signup ? Visibility.Visible : Visibility.Collapsed;
                privacyLink.Visibility = signup ? Visibility.Visible : Visibility.Collapsed;
                marketingCheckBox.Visibility = signup ? Visibility.Visible : Visibility.Collapsed;
                dialog.PrimaryButtonText = signup
                    ? Localized("SignUp", "Sign up")
                    : Localized("LogIn", "Log in");
                errorText.Visibility = Visibility.Collapsed;
            }
            modeSelector.SelectionChanged += (_, _) => UpdateMode();

            dialog.PrimaryButtonClick += async (_, args) =>
            {
                ContentDialogButtonClickDeferral deferral = args.GetDeferral();
                try
                {
                    errorText.Visibility = Visibility.Collapsed;
                    string email = emailBox.Text.Trim();
                    bool signup = IsSignup();
                    StremioAuthenticationFormError formError = StremioAccountForm.Validate(
                        email,
                        passwordBox.Password,
                        signup,
                        confirmPasswordBox.Password,
                        termsCheckBox.IsChecked == true,
                        privacyCheckBox.IsChecked == true);
                    if (formError != StremioAuthenticationFormError.None)
                    {
                        args.Cancel = true;
                        errorText.Text = formError switch
                        {
                            StremioAuthenticationFormError.InvalidEmail => Localized(
                                "InvalidEmail",
                                "Enter a valid email address."),
                            StremioAuthenticationFormError.MissingPassword => Localized(
                                "InvalidPassword",
                                "Enter your password."),
                            StremioAuthenticationFormError.PasswordMismatch => Localized(
                                "PasswordsDoNotMatch",
                                "The passwords do not match."),
                            _ => Localized(
                                "AcceptTermsAndPrivacy",
                                "Accept the Terms of Service and Privacy Policy to create an account."),
                        };
                        errorText.Visibility = Visibility.Visible;
                        return;
                    }

                    dialog.IsPrimaryButtonEnabled = false;
                    StremioAccountSession session = signup
                        ? await accountApiClient.RegisterAsync(
                            email,
                            passwordBox.Password,
                            marketingCheckBox.IsChecked == true,
                            cancellationToken)
                        : await accountApiClient.LoginAsync(
                            email,
                            passwordBox.Password,
                            cancellationToken);
                    await CompleteAccountAuthenticationAsync(session, cancellationToken);
                    authenticationCompleted = true;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                }
                catch (StremioAccountDataRemovalException exception)
                {
                    // The previous data is still saved, so the new account is
                    // not signed in; the dialog can try again.
                    args.Cancel = true;
                    errorText.Text = Localized(
                        "AccountDataClearFailedStatus",
                        "The account data on this Xbox could not be cleared. Try again.");
                    errorText.Visibility = Visibility.Visible;
                    await ShowAccountDataRemovalFailureAsync(
                        "Sign-in data removal failed",
                        exception);
                }
                catch (Exception exception)
                {
                    args.Cancel = true;
                    errorText.Text = Localized(
                        "AccountAuthenticationFailed",
                        "Authentication failed. Check your connection and try again.");
                    errorText.Visibility = Visibility.Visible;
                    await AppendRuntimeDiagnosticAsync(
                        "Direct account authentication failed",
                        exception);
                }
                finally
                {
                    deferral.Complete();
                    if (!authenticationCompleted)
                    {
                        await Dispatcher.RunAsync(
                            Windows.UI.Core.CoreDispatcherPriority.Low,
                            () => dialog.IsPrimaryButtonEnabled = true);
                    }
                }
            };

            ContentDialogResult result = await ShowDialogAsync(
                dialog,
                "Account dialog could not open");
            if (result == ContentDialogResult.Secondary && !authenticationCompleted)
                await StartAccountLinkAsync(cancellationToken);
        }

        private async Task<AccountAuthenticationCompletion> CompleteAccountAuthenticationAsync(
            StremioAccountSession session,
            CancellationToken cancellationToken)
        {
            AccountAuthenticationCompletion completion =
                await accountService.CompleteAccountAuthenticationAsync(
                    session,
                    cancellationToken);

            activeLinkCode = null;
            AccountLinkPanel.Visibility = Visibility.Collapsed;
            if (completion.IsSynchronized)
            {
                UpdateAccountUi(Localized(
                    "AccountAuthenticated",
                    "Account connected. Library and addons are synchronized."));
            }
            else
            {
                UpdateAccountUi(Localized(
                    "AccountSyncDeferred",
                    "Account connected. Synchronization failed; select Sync account to retry."));
                if (completion.SynchronizationException is not null)
                {
                    await AppendRuntimeDiagnosticAsync(
                        "Post-authentication account sync deferred",
                        completion.SynchronizationException);
                }
            }

            // The sign-in reset cleared Home rows built from the previous addon
            // set. Reload without holding the account dialog or link flow open.
            _ = LoadHomeAsync(shellCancellation?.Token ?? cancellationToken);
            return completion;
        }

        private async Task StartAccountLinkAsync(CancellationToken shellToken)
        {

            accountLinkCancellation?.Cancel();
            accountLinkCancellation?.Dispose();
            accountLinkCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                shellToken);
            CancellationToken token = accountLinkCancellation.Token;
            AccountActionButton.IsEnabled = false;
            AccountStatusText.Text = Localized(
                "AccountLoadingStatus",
                "Loading ...");
            try
            {
                activeLinkCode = await accountApiClient.CreateLinkCodeAsync(token);
                AccountLinkCodeText.Text = activeLinkCode.Code;
                AccountLinkUrlText.Text = activeLinkCode.Link.AbsoluteUri;
                AccountQrImage.Source = new BitmapImage(activeLinkCode.QrCode);
                AccountLinkPanel.Visibility = Visibility.Visible;
                AccountLinkProgressRing.IsActive = true;

                StremioAccountSession? session = await accountService.PollAccountLinkAsync(
                    activeLinkCode,
                    remaining => AccountStatusText.Text =
                        Localized("LoginExpiresInStatus", "Expires in") +
                        " " + StremioAccountForm.LinkExpiry(remaining),
                    token);
                if (session is not null)
                {
                    await CompleteAccountAuthenticationAsync(session, token);
                    return;
                }

                AccountStatusText.Text = Localized(
                    "RequestNewLoginLinkStatus",
                    "Request a new link");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (StremioAccountDataRemovalException exception)
            {
                // The previous data is still saved, so the linked account is
                // not signed in.
                activeLinkCode = null;
                AccountLinkPanel.Visibility = Visibility.Collapsed;
                await ShowAccountDataRemovalFailureAsync(
                    "Linked account data removal failed",
                    exception);
            }
            catch (Exception exception)
            {
                AccountStatusText.Text = Localized(
                    "AccountAuthenticationFailed",
                    "Authentication failed. Check your connection and try again.");
                await AppendRuntimeDiagnosticAsync("Account linking failed", exception);
            }
            finally
            {
                AccountLinkProgressRing.IsActive = false;
                AccountActionButton.IsEnabled = true;
            }
        }

        private async void AccountOpenLinkButton_Click(object sender, RoutedEventArgs e)
        {
            if (activeLinkCode is not null)
                _ = await TryLaunchExternalUriAsync(
                    activeLinkCode.Link,
                    "Account link URI launch failed");
        }

        private void AccountCancelLinkButton_Click(object sender, RoutedEventArgs e)
        {
            accountLinkCancellation?.Cancel();
            activeLinkCode = null;
            AccountLinkProgressRing.IsActive = false;
            AccountLinkPanel.Visibility = Visibility.Collapsed;
            UpdateAccountUi(Localized(
                "AccountLinkCancelledStatus",
                "Account linking was cancelled."));
        }

        private async void AccountSyncButton_Click(object sender, RoutedEventArgs e)
        {
            if (shellCancellation is null)
                return;

            AccountSyncButton.IsEnabled = false;
            try
            {
                if (accountService.SignedInUser is null)
                {
                    // A saved account whose user did not load at the start
                    // (offline) loads now; the restore reports how it went.
                    await RestoreAccountSessionAsync(shellCancellation.Token);
                    if (accountService.SignedInUser is not null)
                        await LoadHomeAsync(shellCancellation.Token);
                    return;
                }

                string? authKey = accountService.TryLoadAuthKey();
                if (string.IsNullOrWhiteSpace(authKey))
                    return;
                AccountStatusText.Text = Localized(
                    "SyncAddonsStatus",
                    "Sync Addons");
                await accountService.SynchronizeAccountAsync(authKey, shellCancellation.Token);
                UpdateAccountUi(Localized(
                    "AccountSynchronizedStatus",
                    "Library and addons synchronized."));
                await LoadHomeAsync(shellCancellation.Token);
            }
            catch (OperationCanceledException) when (shellCancellation.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                UpdateAccountUi(Localized(
                    "AccountSyncFailedStatus",
                    "Account synchronization failed. Try again."));
                await AppendRuntimeDiagnosticAsync("Account sync failed", exception);
            }
            finally
            {
                AccountSyncButton.IsEnabled = true;
            }
        }

        IReadOnlyList<StremioLibraryItem> IStremioAccountLocalState.BuildLocalAccountLibrary() =>
            StremioAccountLibrary.BuildLocalAccountLibrary(
                LibraryItems,
                ContinueWatchingItems,
                libraryTombstones,
                SameMedia);

        void IStremioAccountLocalState.ApplyAccountLibrary(IReadOnlyList<StremioLibraryItem> items)
        {
            StremioAccountLibrary.ApplyAccountLibrary(
                items,
                LibraryItems,
                ContinueWatchingItems,
                libraryTombstones,
                metadata => new StremioMediaCard(metadata));
            PersistLibrary();
            PersistLibraryTombstones();
            PersistContinueWatching();
            ApplyLibraryFilter();
            SynchronizeAllLibraryFlags();
            BuildCalendar();
            UpdateContinueWatchingVisibility();
        }

        void IStremioAccountLocalState.RefreshInstalledAddonCards() =>
            RefreshInstalledAddonCards();

        Task IStremioAccountLocalState.TryPushAddonCollectionAsync(
            CancellationToken cancellationToken) =>
            TryPushAddonCollectionAsync(cancellationToken);

        Task IStremioAccountLocalState.LoadLibraryNotificationsAsync(
            CancellationToken cancellationToken) =>
            LoadLibraryNotificationsAsync(cancellationToken);

        private void UpdateAccountUi(string? status = null)
        {
            StremioAccountUser? signedInUser = accountService.SignedInUser;
            StremioAccountPresence presence = accountService.Presence;
            // Which rows and actions show is Core; the text stays here.
            StremioAccountPanel panel = StremioAccountPanel.For(presence, signedInUser);
            if (signedInUser is not null)
            {
                AccountDisplayNameText.Text = signedInUser.DisplayName;
                AccountStatusText.Text = status ?? signedInUser.Email;
            }
            else if (presence == StremioAccountPresence.Saved)
            {
                AccountDisplayNameText.Text = Localized("AccountAuthentication", "Stremio account");
                AccountStatusText.Text = status ?? Localized(
                    "AccountRestoreFailedStatus",
                    "The account could not be synchronized. You can retry from here.");
            }
            else
            {
                AccountDisplayNameText.Text = Localized("LocalXboxProfile", "Local Xbox profile");
                AccountStatusText.Text = status ?? (presence == StremioAccountPresence.RemovalPending
                    ? Localized(
                        "AccountDataClearFailedStatus",
                        "The account data on this Xbox could not be cleared. Try again.")
                    : Localized(
                        "LinkAccountSyncHelp",
                        "Link your Stremio account to sync your library and addons."));
            }
            AccountActionButton.Content = panel.Action switch
            {
                StremioAccountAction.SignOut => Localized("SignOut", "Sign out"),
                StremioAccountAction.RemoveFromDevice => Localized(
                    "RemoveAccountFromXbox",
                    "Remove account from this Xbox"),
                _ => Localized("LinkAccount", "Link account"),
            };
            AccountSyncButton.Visibility = ShownIf(panel.ShowsSync);
            AccountAvatarImage.Source = null;
            if (signedInUser?.AvatarUri is not null)
            {
                CancellationToken cancellationToken =
                    shellCancellation?.Token ?? CancellationToken.None;
                _ = LoadAccountAvatarImageAsync(signedInUser, cancellationToken);
            }
            TraktActionButton.Content = panel.TraktConnected
                ? Localized("LogOut", "Log out")
                : Localized("Authenticate", "Authenticate");
            TraktActionButton.IsEnabled = panel.SignedIn;
            DataExportButton.Visibility = ShownIf(panel.ShowsAccountLinks);
            CalendarSubscribeButton.Visibility = ShownIf(panel.ShowsAccountLinks);
            DeleteAccountLink.Visibility = ShownIf(panel.ShowsAccountLinks);
            ChangePasswordButton.Visibility = ShownIf(panel.ShowsChangePassword);
        }

        private static Visibility ShownIf(bool shown) =>
            shown ? Visibility.Visible : Visibility.Collapsed;

        private async Task LoadAccountAvatarImageAsync(
            StremioAccountUser user,
            CancellationToken cancellationToken)
        {
            try
            {
                if (user.AvatarUri is null)
                    return;
                ImageSource source = await remoteImagePipeline.LoadRemoteImageSourceAsync(
                    user.AvatarUri,
                    decodePixelWidth: 160,
                    cancellationToken: cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (accountService.SignedInUser?.Id == user.Id)
                    AccountAvatarImage.Source = source;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                await AppendRuntimeDiagnosticAsync("Account avatar load failed", exception);
            }
        }

        private async void DataExportButton_Click(object sender, RoutedEventArgs e)
        {
            string? authKey = accountService.TryLoadAuthKey();
            if (accountService.SignedInUser is null || string.IsNullOrWhiteSpace(authKey))
            {
                UpdateAccountUi(Localized(
                    "DataExportRequiresAccountStatus",
                    "Link your Stremio account before exporting data."));
                return;
            }

            DataExportButton.IsEnabled = false;
            try
            {
                Uri exportUri = await accountApiClient.ExportDataAsync(
                    authKey,
                    shellCancellation?.Token ?? CancellationToken.None);
                if (!await TryLaunchExternalUriAsync(
                        exportUri,
                        "Data export URI launch failed"))
                    UpdateAccountUi(Localized(
                        "DataExportOpenFailedStatus",
                        "The exported data could not be opened."));
            }
            catch (OperationCanceledException) when (
                shellCancellation?.IsCancellationRequested == true)
            {
            }
            catch (Exception exception)
            {
                UpdateAccountUi(Localized(
                    "DataExportFailedStatus",
                    "User data could not be exported. Try again."));
                await AppendRuntimeDiagnosticAsync("User data export failed", exception);
            }
            finally
            {
                DataExportButton.IsEnabled = true;
            }
        }

        private async void ChangePasswordButton_Click(object sender, RoutedEventArgs e)
        {
            if (accountService.SignedInUser is null ||
                string.IsNullOrWhiteSpace(accountService.SignedInUser.Email))
                return;

            bool launched = await TryLaunchExternalUriAsync(
                StremioAccountForm.PasswordResetUri(accountService.SignedInUser.Email),
                "Password reset URI launch failed");
            if (!launched)
                UpdateAccountUi(Localized(
                    "PasswordResetOpenFailedStatus",
                    "The password reset page could not be opened."));
        }

        private async void TraktActionButton_Click(object sender, RoutedEventArgs e)
        {
            if (accountService.SignedInUser is null)
            {
                UpdateAccountUi(Localized(
                    "TraktRequiresAccountStatus",
                    "Link your Stremio account before connecting Trakt."));
                return;
            }

            string? authKey = accountService.TryLoadAuthKey();
            if (string.IsNullOrWhiteSpace(authKey))
            {
                UpdateAccountUi(Localized(
                    "TraktSessionExpiredStatus",
                    "Your Stremio session has expired. Link the account again."));
                return;
            }

            TraktActionButton.IsEnabled = false;
            try
            {
                if (accountService.SignedInUser.HasActiveTrakt)
                {
                    await accountService.LogoutTraktAsync(
                        authKey,
                        shellCancellation?.Token ?? CancellationToken.None);
                    await TryPushAddonCollectionAsync(
                        shellCancellation?.Token ?? CancellationToken.None);
                    UpdateAccountUi(Localized(
                        "TraktDisconnectedStatus",
                        "Trakt scrobbling was disconnected."));
                    return;
                }

                if (string.IsNullOrWhiteSpace(accountService.SignedInUser.Id))
                {
                    UpdateAccountUi(Localized(
                        "AccountMissingUserIdStatus",
                        "The Stremio account has no valid user identifier."));
                    return;
                }

                traktAuthPending = true;
                Uri authUri = StremioTraktAddon.BuildTraktAuthUri(accountService.SignedInUser.Id);
                bool launched = await TryLaunchExternalUriAsync(
                    authUri,
                    "Trakt authentication URI launch failed");
                if (!launched)
                {
                    traktAuthPending = false;
                    UpdateAccountUi(Localized(
                        "TraktAuthenticationOpenFailedStatus",
                        "The Trakt authentication page could not be opened."));
                }
                else
                {
                    UpdateAccountUi(Localized(
                        "TraktCompleteInBrowserStatus",
                        "Complete Trakt authentication in the browser, then return here."));
                }
            }
            catch (OperationCanceledException) when (
                shellCancellation?.IsCancellationRequested == true)
            {
            }
            catch (Exception exception)
            {
                UpdateAccountUi(Localized(
                    "TraktUpdateFailedStatus",
                    "Trakt could not be updated. Try again."));
                await AppendRuntimeDiagnosticAsync("Trakt action failed", exception);
            }
            finally
            {
                TraktActionButton.IsEnabled = accountService.SignedInUser is not null;
            }
        }

        private async Task RefreshTraktAfterActivationAsync()
        {
            if (traktRefreshActive || !traktAuthPending)
                return;

            string? authKey = accountService.TryLoadAuthKey();
            if (string.IsNullOrWhiteSpace(authKey))
                return;

            traktRefreshActive = true;
            try
            {
                StremioAccountUser? user = await accountService.RefreshSignedInUserAsync(
                    authKey,
                    shellCancellation?.Token ?? CancellationToken.None);
                if (user is null)
                    return;
                if (!user.HasActiveTrakt)
                {
                    UpdateAccountUi(Localized(
                        "TraktAuthenticationPendingStatus",
                        "Trakt authentication has not completed yet."));
                    return;
                }

                await accountService.EnsureTraktAddonAsync(
                    shellCancellation?.Token ?? CancellationToken.None);
                traktAuthPending = false;
                UpdateAccountUi(Localized(
                    "TraktConnectedStatus",
                    "Trakt scrobbling is connected."));
            }
            catch (OperationCanceledException) when (
                shellCancellation?.IsCancellationRequested == true)
            {
            }
            catch (Exception exception)
            {
                UpdateAccountUi(Localized(
                    "TraktRefreshFailedStatus",
                    "Trakt status could not be refreshed. Return to retry."));
                await AppendRuntimeDiagnosticAsync("Trakt refresh failed", exception);
            }
            finally
            {
                traktRefreshActive = false;
            }
        }
    }
}
