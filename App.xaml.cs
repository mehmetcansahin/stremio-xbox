using System;
using System.Threading.Tasks;
using Stremio.Diagnostics;
using Stremio.Lifecycle;
using Stremio.Settings;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;
using Windows.Foundation;
using Windows.Globalization;
using Windows.Storage;
using Windows.System.Profile;
using Windows.UI;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using WinRT;

namespace Stremio
{
    /// <summary>
    /// Provides application-specific behavior to supplement the default <see cref="Application"/> class.
    /// </summary>
    public sealed partial class App : Application
    {
        // From Suspending until Resuming; UI thread only. XAML raises its
        // unhandled errors on the UI thread too.
        private static bool suspensionInProgress;

        /// <summary>
        /// Initializes the singleton application object. This is the first line of authored code
        /// executed, and as such is the logical equivalent of main() or WinMain().
        /// </summary>
        public App()
        {
            NativeAotRuntimeWarmup.EnsureWinRtReferenceTrackingReady();
            // Register first so a failure in the startup work below is recorded.
            UnhandledException += App_UnhandledException;
            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
                CrashLogWriter.TryRecord("background", args.ExceptionObject as Exception);
            TaskScheduler.UnobservedTaskException += (_, args) =>
                CrashLogWriter.TryRecordUnobserved(args.Exception);
            AppendEarlyDiagnostic("App constructor started");
            System.Threading.ThreadPool.GetMinThreads(
                out int minimumWorkerThreads,
                out int minimumCompletionPortThreads);
            System.Threading.ThreadPool.SetMinThreads(
                Math.Max(minimumWorkerThreads, 8),
                Math.Max(minimumCompletionPortThreads, 8));
            AppendEarlyDiagnostic("ThreadPool minimum concurrency configured");
            RestorePrimaryLanguageOverride();
            AppendEarlyDiagnostic("Primary language restored");
            InitializeComponent();
            AppendEarlyDiagnostic("App InitializeComponent completed");

            // Set this on the live Application, before a page can take focus.
            // The generated InitializeComponent does not apply App.xaml root
            // properties. Hiding CoreWindow.PointerCursor alone does not opt
            // out of Xbox's default gamepad-to-mouse emulation.
            if (string.Equals(
                AnalyticsInfo.VersionInfo.DeviceFamily,
                "Windows.Xbox",
                StringComparison.Ordinal))
            {
                RequiresPointerMode = ApplicationRequiresPointerMode.WhenRequested;
            }

            Suspending += OnSuspending;
            Resuming += OnResuming;
            EnteredBackground += OnEnteredBackground;
            LeavingBackground += OnLeavingBackground;
#if STREMIO_QA_CHANNEL
            SubscribeQaMemoryEvents();
#endif
            AppendEarlyDiagnostic("App constructor completed");
        }

        private static void App_UnhandledException(
            object sender,
            Windows.UI.Xaml.UnhandledExceptionEventArgs e)
        {
            // A Popup of a closed, collected flyout fails inside XAML when
            // the suspend wait deactivates the window (QA 436/466); see
            // SuspensionXamlErrorPolicy. Ending the app there only costs a
            // crash dump, so that one shape continues.
            bool canContinue = SuspensionXamlErrorPolicy.CanContinue(
                suspensionInProgress,
                e.Exception);
#if STREMIO_QA_CHANNEL
            QaDiagnostics.RecordLifecycle(
                "xaml-unhandled",
                $"continued={canContinue} suspending={suspensionInProgress} " +
                $"hr=0x{e.Exception?.HResult ?? 0:X8} " +
                $"managedStack={!string.IsNullOrWhiteSpace(e.Exception?.StackTrace)} " +
                QaDiagnostics.DescribeWindow());
#endif
            if (canContinue)
            {
                e.Handled = true;
                return;
            }

            // Handled stays false otherwise: the app still terminates, but
            // Release builds leave a bounded, message-free record for support.
            CrashLogWriter.TryRecord("xaml", e.Exception);
#if DEBUG
            Exception? exception = e.Exception;
            DebugNetworkTrace.TryAppend(
                $"Unhandled XAML exception: " +
                $"hr=0x{exception?.HResult ?? 0:X8} " +
                $"type={exception?.GetType().FullName ?? "<none>"} " +
                $"message={e.Message}");
#endif
        }

        /// <summary>
        /// The interface language's layout direction, fixed for the launch
        /// like its strings (Settings asks for a restart). The host Frame
        /// carries it to the page; a ContentDialog is not in the page's tree,
        /// so every dialog sets it too. Flyouts, tool tips and drop-downs take
        /// their anchor's direction.
        /// </summary>
        internal static FlowDirection InterfaceFlowDirection { get; private set; } =
            FlowDirection.LeftToRight;

        private static void RestorePrimaryLanguageOverride()
        {
            string? stored = ApplicationData.Current.LocalSettings.Values[
                StremioUserSettings.StorageKey] as string;
            StremioUserSettings settings = StremioSettingsCodec.Deserialize(stored);
            ApplicationLanguages.PrimaryLanguageOverride =
                settings.InterfaceLanguage;
            InterfaceFlowDirection =
                StremioInterfaceLanguageDirection.IsRightToLeft(settings.InterfaceLanguage)
                    ? FlowDirection.RightToLeft
                    : FlowDirection.LeftToRight;
        }

        /// <inheritdoc/>
        protected override void OnLaunched(LaunchActivatedEventArgs e)
        {
            AppendEarlyDiagnostic("OnLaunched entered");
#if STREMIO_QA_CHANNEL
            // A guide media-panel resume also launches; existingPage tells it from a cold start.
            QaDiagnostics.RecordLifecycle(
                "launched",
                $"kind={e.Kind} previous={e.PreviousExecutionState} " +
                $"prelaunch={e.PrelaunchActivated} existingPage={GetCurrentMainPage() is not null} " +
                DescribeForQa());
#endif
            try
            {
                if (e.PrelaunchActivated == false)
                {
                    AppendEarlyDiagnostic("EnsureMainPage started");
                    MainPage page = EnsureMainPage();
                    AppendEarlyDiagnostic("EnsureMainPage completed");

                    // Ensure the current window is active
                    _ = MainPage.AppendRuntimeDiagnosticAsync(
                        "OnLaunched Window.Activate started",
                        exception: null);
                    AppendEarlyDiagnostic("OnLaunched Window.Activate started");
                    Window.Current.Activate();
                    ConfigureInitialWindow();
                    Window.Current.Activate();
                    AppendEarlyDiagnostic("OnLaunched Window.Activate completed");
                    _ = MainPage.AppendRuntimeDiagnosticAsync(
                        "OnLaunched Window.Activate completed",
                        exception: null);
                }
            }
            catch (Exception exception)
            {
                ShowStartupFailure(exception);
            }
        }

        private static void ConfigureXboxPresentationBounds()
        {
            if (string.Equals(
                AnalyticsInfo.VersionInfo.DeviceFamily,
                "Windows.Xbox",
                StringComparison.Ordinal))
            {
                _ = ApplicationView.GetForCurrentView().SetDesiredBoundsMode(
                    ApplicationViewBoundsMode.UseCoreWindow);
            }
        }

        private static void ConfigureInitialWindow()
        {
            string deviceFamily = AnalyticsInfo.VersionInfo.DeviceFamily;
            if (string.Equals(
                deviceFamily,
                "Windows.Desktop",
                StringComparison.Ordinal))
            {
                if (DesktopDevelopmentMode.IsEnabled)
                    ConfigureDesktopReferenceWindow();

                return;
            }

            if (!string.Equals(
                deviceFamily,
                "Windows.Xbox",
                StringComparison.Ordinal))
            {
                return;
            }

            ApplicationView.PreferredLaunchWindowingMode =
                ApplicationViewWindowingMode.FullScreen;
            _ = ApplicationView.GetForCurrentView().TryEnterFullScreenMode();
        }

        private static void ConfigureDesktopReferenceWindow()
        {
            // TryResizeView uses client-area dimensions. On the current Windows
            // title-bar metrics, a 1318x863 client produces the official
            // 1320x892 outer reference window used by visual QA.
            var referenceSize = new Size(1318, 863);
            ApplicationView.PreferredLaunchViewSize = referenceSize;
            ApplicationView.PreferredLaunchWindowingMode =
                ApplicationViewWindowingMode.PreferredLaunchViewSize;
            _ = ApplicationView.GetForCurrentView().TryResizeView(referenceSize);
        }

        protected override async void OnActivated(IActivatedEventArgs args)
        {
#if STREMIO_QA_CHANNEL
            QaDiagnostics.RecordLifecycle(
                "activated",
                $"kind={args.Kind} previous={args.PreviousExecutionState} " +
                $"existingPage={GetCurrentMainPage() is not null} " +
                DescribeForQa());
#endif
            try
            {
                if (args.Kind != ActivationKind.Protocol)
                    return;

                // Release NativeAOT hands the args over as a bare IInspectable,
                // so `is ProtocolActivatedEventArgs` never matches there.
                ProtocolActivatedEventArgs protocolArgs =
                    args.As<ProtocolActivatedEventArgs>();

                bool firstActivation = GetCurrentMainPage() is null;
                MainPage page = EnsureMainPage();
                Window.Current.Activate();
                if (firstActivation)
                    ConfigureInitialWindow();
                await page.HandleProtocolUriAsync(protocolArgs.Uri);
            }
            catch (Exception exception)
            {
                AppendEarlyDiagnostic(
                    $"OnActivated failed: {exception.GetType().FullName}: {exception.Message}");
                ShowStartupFailure(exception);
            }
        }

        private static MainPage EnsureMainPage()
        {
            AppendEarlyDiagnostic("GetCurrentMainPage started");
            MainPage? existing = GetCurrentMainPage();
            AppendEarlyDiagnostic("GetCurrentMainPage completed");
            if (existing is not null)
                return existing;

            ConfigureXboxPresentationBounds();
            AppendEarlyDiagnostic("MainPage construction started");
            var page = new MainPage();
            page.Visibility = Visibility.Collapsed;
            AppendEarlyDiagnostic("MainPage construction completed");
            AppendEarlyDiagnostic("Host Frame creation started");
            var hostFrame = new Frame
            {
                Background = new SolidColorBrush(Color.FromArgb(255, 16, 19, 28)),
                FlowDirection = InterfaceFlowDirection,
                Content = page,
            };
            Window.Current.Content = hostFrame;
            AppendEarlyDiagnostic("Host Frame creation completed");
            return page;
        }

        internal static void AppendEarlyDiagnostic(string message)
        {
#if DEBUG
            System.Diagnostics.Debug.WriteLine(
                $"{DateTimeOffset.UtcNow:O} {message}");
#endif
#if STREMIO_QA_CHANNEL
            QaDiagnostics.RecordEarly(message);
#endif
        }

        private static MainPage? GetCurrentMainPage()
        {
            if (Window.Current.Content is MainPage page)
                return page;
            if (Window.Current.Content is Page { Content: MainPage hostedPage })
                return hostedPage;
            if (Window.Current.Content is Frame { Content: MainPage framedPage })
                return framedPage;
            if (Window.Current.Content is Grid hostGrid &&
                hostGrid.Children.Count > 0 &&
                hostGrid.Children[0] is MainPage gridPage)
            {
                return gridPage;
            }

            return null;
        }

        private static void ShowStartupFailure(Exception exception)
        {
#if DEBUG
            string failureText = StartupFailureFormatter.Format(
                exception,
                includeTechnicalDetails: true);
#else
            string failureText = StartupFailureFormatter.Format(exception);
#endif
            var errorText = new TextBlock
            {
                Text = failureText,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 24,
                Foreground = new SolidColorBrush(Colors.White),
                Margin = new Thickness(56),
            };

            Window.Current.Content = new ScrollViewer
            {
                Background = new SolidColorBrush(Color.FromArgb(255, 16, 19, 28)),
                Content = errorText,
            };
            Window.Current.Activate();
        }

        /// <summary>
        /// Invoked when application execution is being suspended. Application state is saved
        /// without knowing whether the application will be terminated or resumed with the contents
        /// of memory still intact.
        /// </summary>
        /// <param name="sender">The source of the suspend request.</param>
        /// <param name="e">Details about the suspend request.</param>
        private async void OnSuspending(object sender, SuspendingEventArgs e)
        {
            suspensionInProgress = true;
#if DEBUG
            DebugNetworkTrace.TryAppend("Application suspending");
#endif
            SuspendingDeferral deferral = e.SuspendingOperation.GetDeferral();
            DateTimeOffset deadline = e.SuspendingOperation.Deadline;
            // The deferral must complete before the deadline, so the cleanup
            // wait shrinks when the system gives less than the usual time.
            TimeSpan cleanupBudget = SuspensionCleanupTimeout.GetBudget(
                deadline,
                DateTimeOffset.Now);
#if STREMIO_QA_CHANNEL
            AppendEarlyDiagnostic("Application suspending");
            QaDiagnostics.Record(new QaLifecycleRecord(
                "suspending",
                QaDiagnostics.CaptureMemory())
            {
                Detail = DescribeForQa(),
                DeadlineMilliseconds = (deadline - DateTimeOffset.Now).TotalMilliseconds,
                BudgetMilliseconds = cleanupBudget.TotalMilliseconds,
            });
            long qaCleanupStarted = 0;
            Task? qaCleanup = null;
#endif

            try
            {
                // Playback always stops here: the package has no
                // backgroundMediaPlayback capability (QA 443-449).
                if (GetCurrentMainPage() is MainPage page)
                {
                    Task timeout = Task.Delay(cleanupBudget);
                    Task cleanup = page.ShutdownAsync();
#if STREMIO_QA_CHANNEL
                    qaCleanupStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                    qaCleanup = cleanup;
                    // Already complete: an earlier release was never undone,
                    // e.g. the guide's media panel resumed the app hidden.
                    QaDiagnostics.RecordLifecycle(
                        "suspend-shutdown-start",
                        cleanup.IsCompleted ? "already-released" : "started");
#endif
                    await SuspensionCleanupTimeout.WaitAsync(
                        cleanup,
                        timeout).ConfigureAwait(false);
                }
            }
            catch (Exception error)
            {
                System.Diagnostics.Debug.WriteLine(error);
            }
            finally
            {
#if STREMIO_QA_CHANNEL
                if (qaCleanup is not null)
                {
                    QaDiagnostics.Record(new QaLifecycleRecord(
                        "suspend-shutdown-end",
                        QaDiagnostics.CaptureMemory())
                    {
                        Detail = qaCleanup.IsFaulted ? "faulted" : null,
                        ElapsedMilliseconds = System.Diagnostics.Stopwatch
                            .GetElapsedTime(qaCleanupStarted).TotalMilliseconds,
                        DeadlineMilliseconds = (deadline - DateTimeOffset.Now).TotalMilliseconds,
                        TimedOut = !qaCleanup.IsCompleted,
                    });
                }
                // A suspended app can be terminated; put queued lines on disk first.
                await QaDiagnostics.FlushAsync(TimeSpan.FromMilliseconds(250));
#endif
                deferral.Complete();
            }
        }

        private void OnResuming(object? sender, object e)
        {
            suspensionInProgress = false;
#if DEBUG
            DebugNetworkTrace.TryAppend("Application resuming");
#endif
#if STREMIO_QA_CHANNEL
            AppendEarlyDiagnostic("Application resuming");
            QaDiagnostics.RecordLifecycle("resuming", DescribeForQa());
#endif
            // Restart nothing here. The guide's media panel resumes the app
            // without showing it and suspends it again about 10 s later;
            // anything started now runs hidden, in a window the shell then
            // ends. LeavingBackground restores what the suspend released once
            // the app is visible.
        }

        private void OnEnteredBackground(object sender, EnteredBackgroundEventArgs e)
        {
#if STREMIO_QA_CHANNEL
            AppendEarlyDiagnostic("Application entered background");
            QaDiagnostics.RecordLifecycle("entered-background", DescribeForQa());
#endif
            try
            {
                GetCurrentMainPage()?.EnterBackground();
            }
            catch (Exception error)
            {
                System.Diagnostics.Debug.WriteLine(error);
            }
        }

        private void OnLeavingBackground(object sender, LeavingBackgroundEventArgs e)
        {
#if STREMIO_QA_CHANNEL
            AppendEarlyDiagnostic("Application leaving background");
            QaDiagnostics.RecordLifecycle("leaving-background", DescribeForQa());
#endif
            try
            {
                GetCurrentMainPage()?.LeaveBackground();
            }
            catch (Exception error)
            {
                System.Diagnostics.Debug.WriteLine(error);
            }
        }

#if STREMIO_QA_CHANNEL
        // Window state plus any media session the app holds; UI thread only.
        private static string DescribeForQa() =>
            QaDiagnostics.DescribeWindow() + " " +
            (GetCurrentMainPage()?.DescribeMediaSession() ?? "page=none");

        // The Xbox lowers the limit to 128 MB while media keeps playing in the
        // background; these lines show the limit at every transition.
        private static void SubscribeQaMemoryEvents()
        {
            try
            {
                Windows.System.MemoryManager.AppMemoryUsageLimitChanging += (_, args) =>
                    QaDiagnostics.Record(new QaLifecycleRecord(
                        "memory-limit-changing",
                        QaDiagnostics.CaptureMemory())
                    {
                        OldLimitBytes = args.OldLimit,
                        NewLimitBytes = args.NewLimit,
                    });
                Windows.System.MemoryManager.AppMemoryUsageIncreased += (_, _) =>
                    QaDiagnostics.RecordLifecycle("memory-usage-increased");
                Windows.System.MemoryManager.AppMemoryUsageDecreased += (_, _) =>
                    QaDiagnostics.RecordLifecycle("memory-usage-decreased");
            }
            catch (Exception error)
            {
                AppendEarlyDiagnostic(
                    "Memory event subscription failed: " + error.GetType().FullName);
            }
        }
#endif
    }
}
