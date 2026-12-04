using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using Stremio.Diagnostics;
using Stremio.Playback;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace Stremio;

public sealed partial class MainPage
{
    private MenuFlyout? playbackStatisticsMenu;
    private readonly List<TorrentStatisticsMenuRow> torrentStatisticsMenuRows = new();
    private TorrentStatisticsMenuRow? statisticsContiguousRow;
    private TorrentStatisticsMenuRow? statisticsBufferRow;
    private PlaybackAttachmentHandle statisticsPlaybackHandle;
    private bool statisticsSnapshotSubscribed;
    private long statisticsLastRefreshTimestamp;

    private bool IsTorrentStatisticsPlaybackActive() =>
        playbackAttachmentHandle.IsValid &&
        playbackCancellation is { IsCancellationRequested: false } &&
        playbackService.HasActivePlayback && torrentSession?.IsStreaming == true;

    private void ConfigurePlaybackStatisticsMenu(MenuFlyout flyout)
    {
        playbackStatisticsMenu = flyout;
        statisticsPlaybackHandle = playbackAttachmentHandle;

        // The native presenter owns scrolling and focus; only bound its height
        // to the available viewport instead of rebuilding it as values change.
        // This style replaces the implicit App.xaml presenter style, so it repeats
        // that style's 12 px corners (colours come from the theme keys).
        var presenterStyle = new Style(typeof(MenuFlyoutPresenter));
        presenterStyle.Setters.Add(new Setter(FrameworkElement.MaxHeightProperty,
            Math.Max(120, (shellLayout?.Height ?? ActualHeight) - 64)));
        presenterStyle.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(12)));
        flyout.MenuFlyoutPresenterStyle = presenterStyle;

        if (IsTorrentStatisticsPlaybackActive())
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            flyout.Items.Add(new MenuFlyoutItem
            {
                Text = Localized("TorrentStatisticsHeader", "Torrent"),
                IsEnabled = false,
            });
            AddTorrentStatisticsMenuRow(flyout,
                Localized("TorrentDownloadRate", "Download speed"),
                static (snapshot, culture) => TorrentStatisticsPresentation.FormatDownloadRate(
                    snapshot?.DownloadBytesPerSecond, culture));
            AddTorrentStatisticsMenuRow(flyout,
                Localized("TorrentPeers", "Peers (connected / known)"),
                static (snapshot, culture) => TorrentStatisticsPresentation.FormatPeers(
                    snapshot?.ConnectedPeers, snapshot?.KnownPeers, culture));
            AddTorrentStatisticsMenuRow(flyout,
                Localized("TorrentDataSendingPeers", "Peers sending data"),
                static (snapshot, culture) => TorrentStatisticsPresentation.FormatDataSendingPeers(
                    snapshot?.DataSendingPeers, culture));
            AddTorrentStatisticsMenuRow(flyout,
                Localized("TorrentSessionDownloaded", "Downloaded this session"),
                static (snapshot, culture) => TorrentStatisticsPresentation.FormatSessionDownloaded(
                    snapshot?.SessionDownloadedBytes, culture));
            AddTorrentStatisticsMenuRow(flyout,
                Localized("TorrentCacheAllocation", "Cache allocation / limit"),
                static (snapshot, culture) => TorrentStatisticsPresentation.FormatAllocatedCache(
                    snapshot?.CacheAllocatedBytes, snapshot?.CacheLimitBytes, culture));
            AddTorrentStatisticsMenuRow(flyout,
                Localized("TorrentCacheVerified", "Verified data in cache"),
                static (snapshot, culture) => TorrentStatisticsPresentation.FormatVerifiedCache(
                    snapshot?.CacheVerifiedBytes, culture));
            statisticsContiguousRow = AddTorrentStatisticsMenuRow(flyout,
                Localized("TorrentContiguousBytes", "Ready data in read window"),
                static (snapshot, culture) => TorrentStatisticsPresentation.FormatContiguousBytes(
                    snapshot?.TorrentContiguousBytes, culture));
            statisticsBufferRow = AddTorrentStatisticsMenuRow(flyout,
                Localized("TorrentReportedBuffer", "Buffer reported by player"),
                static (snapshot, culture) => TorrentStatisticsPresentation.FormatReportedBuffer(
                    snapshot?.ReportedBufferedAheadSeconds, culture));
            AddTorrentStatisticsMenuRow(flyout,
                Localized("TorrentEvictedPieces", "Evicted pieces"),
                static (snapshot, culture) => TorrentStatisticsPresentation.FormatEvictedPieces(
                    snapshot?.EvictedPieces, culture));
            AddTorrentStatisticsMenuRow(flyout,
                Localized("TorrentRedownloadedPieces", "Redownloaded pieces"),
                static (snapshot, culture) => TorrentStatisticsPresentation.FormatRedownloadedPieces(
                    snapshot?.RedownloadedPieces, culture));
        }
    }

    // Once per retained flyout (MainPage.Flyouts.cs). A flyout still closing
    // when the menu reopens is no longer playbackStatisticsMenu, so its late
    // Closed releases nothing of the new show.
    private void AttachPlaybackStatisticsMenuLifetime(MenuFlyout flyout)
    {
        flyout.Opened += (_, _) =>
        {
            if (!ReferenceEquals(playbackStatisticsMenu, flyout) ||
                torrentStatisticsMenuRows.Count == 0)
                return;
            diagnostics.SnapshotAvailable += PlaybackStatistics_SnapshotAvailable;
            statisticsSnapshotSubscribed = true;
            UpdateTorrentStatisticsMenu(diagnostics.Latest);
        };
        flyout.Closed += (_, _) =>
        {
            bool restoreFocus = ReferenceEquals(playbackStatisticsMenu, flyout);
            ReleasePlaybackStatisticsMenu(flyout);
            if (restoreFocus && PlayerSurface.Visibility == Visibility.Visible &&
                playbackService.HasActivePlayback)
            {
                // All rows are read-only. Explicitly return focus to the player
                // instead of the (now hidden) search box that opened playback.
                ShowPlayerControls();
                TryFocusControl(PlayerMoreButton);
            }
        };
    }

    private TorrentStatisticsMenuRow AddTorrentStatisticsMenuRow(MenuFlyout flyout, string label,
        Func<DiagnosticSnapshot?, CultureInfo, string> format)
    {
        MenuFlyoutItem item = AddReadOnlyMenuItem(flyout, label,
            TorrentStatisticsPresentation.Unavailable);
        var row = new TorrentStatisticsMenuRow(item, label + ": ", format);
        torrentStatisticsMenuRows.Add(row);
        return row;
    }

    private void PlaybackStatistics_SnapshotAvailable(object? sender, DiagnosticSnapshot snapshot)
    {
        if (playbackStatisticsMenu is null)
            return;
        if (statisticsPlaybackHandle != playbackAttachmentHandle ||
            !IsTorrentStatisticsPlaybackActive())
        {
            ClosePlaybackStatisticsMenu();
            return;
        }

        // An asynchronous diagnostics tick can finish just before the next tick.
        // Bound presentation updates even in that case, without another timer.
        long now = Stopwatch.GetTimestamp();
        if (statisticsLastRefreshTimestamp != 0 &&
            Stopwatch.GetElapsedTime(statisticsLastRefreshTimestamp, now) < TimeSpan.FromSeconds(1))
            return;
        UpdateTorrentStatisticsMenu(snapshot);
    }

    private void UpdateTorrentStatisticsMenu(DiagnosticSnapshot snapshot)
    {
        DiagnosticSnapshot? current = TorrentStatisticsPresentation.IsCurrentSnapshot(
            snapshot, playbackAttachmentHandle, IsTorrentStatisticsPlaybackActive()) ? snapshot : null;
        CultureInfo culture = CultureInfo.CurrentCulture;
        foreach (TorrentStatisticsMenuRow row in torrentStatisticsMenuRows)
            row.Update(current, culture);
        statisticsLastRefreshTimestamp = Stopwatch.GetTimestamp();
    }

    private void ClosePlaybackStatisticsMenu()
    {
        if (playbackStatisticsMenu is not { } flyout)
            return;
        ReleasePlaybackStatisticsMenu(flyout);
        flyout.Hide();
    }

    private void InvalidatePlaybackStatisticsBuffer()
    {
        diagnostics.InvalidateTorrentBuffer(playbackAttachmentHandle);
        // This is invalidation, not another sample: don't replay the diagnostics
        // event or reformat counters. A reopened menu must also see missing data.
        statisticsContiguousRow?.Clear();
        statisticsBufferRow?.Clear();
    }

    private void ReleasePlaybackStatisticsMenu(MenuFlyout flyout)
    {
        if (!ReferenceEquals(playbackStatisticsMenu, flyout))
            return;
        if (statisticsSnapshotSubscribed)
            diagnostics.SnapshotAvailable -= PlaybackStatistics_SnapshotAvailable;
        statisticsSnapshotSubscribed = false;
        playbackStatisticsMenu = null;
        statisticsPlaybackHandle = default;
        statisticsLastRefreshTimestamp = 0;
        statisticsContiguousRow = null;
        statisticsBufferRow = null;
        torrentStatisticsMenuRows.Clear();
    }

    private sealed class TorrentStatisticsMenuRow
    {
        private readonly MenuFlyoutItem item;
        private readonly string prefix;
        private readonly Func<DiagnosticSnapshot?, CultureInfo, string> format;
        private string lastValue = TorrentStatisticsPresentation.Unavailable;

        public TorrentStatisticsMenuRow(MenuFlyoutItem item, string prefix,
            Func<DiagnosticSnapshot?, CultureInfo, string> format)
        {
            this.item = item;
            this.prefix = prefix;
            this.format = format;
        }

        public void Update(DiagnosticSnapshot? snapshot, CultureInfo culture)
        {
            string value = format(snapshot, culture);
            SetValue(value);
        }

        public void Clear() => SetValue(TorrentStatisticsPresentation.Unavailable);

        private void SetValue(string value)
        {
            if (value == lastValue)
                return;
            item.Text = prefix + value;
            lastValue = value;
        }
    }
}
