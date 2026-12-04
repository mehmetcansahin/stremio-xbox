using System;
using System.Collections.Generic;
using System.Linq;
using Stremio.Playback;
using Windows.UI.Xaml;

namespace Stremio;

public sealed partial class MainPage
{
    private static readonly TimeSpan PlayerTrackStatusDuration = TimeSpan.FromSeconds(2);
    private const double PlayerTrackStatusCueGap = 8;
    private DispatcherTimer? playerTrackStatusTimer;
    private bool playerTrackStatusShowsSubtitles;

    // LB/RB switch tracks without opening a menu, so name the result on screen.
    private void ShowPlayerTrackStatus(bool subtitles)
    {
        if (PlayerSurface.Visibility != Visibility.Visible)
            return;

        playerTrackStatusShowsSubtitles = subtitles;
        PlayerTrackStatusText.Text = subtitles
            ? SubtitleTrackStatusText()
            : AudioTrackStatusText();
        PlayerTrackStatusSubtitlesIcon.Visibility = subtitles
            ? Visibility.Visible
            : Visibility.Collapsed;
        PlayerTrackStatusAudioIcon.Visibility = subtitles
            ? Visibility.Collapsed
            : Visibility.Visible;
        PlayerTrackStatus.Visibility = Visibility.Visible;
        PlacePlayerTrackStatus();

        if (playerTrackStatusTimer is null)
        {
            playerTrackStatusTimer = new DispatcherTimer { Interval = PlayerTrackStatusDuration };
            playerTrackStatusTimer.Tick += PlayerTrackStatusTimer_Tick;
        }
        // Restart, so each press keeps the latest label up for the full time.
        playerTrackStatusTimer.Stop();
        playerTrackStatusTimer.Start();
    }

    // A subtitle chosen with LB may load or fail after the label appeared;
    // keep a visible label in step without restarting its timer.
    private void RefreshPlayerTrackStatus()
    {
        if (PlayerTrackStatus.Visibility == Visibility.Visible &&
            playerTrackStatusShowsSubtitles)
        {
            PlayerTrackStatusText.Text = SubtitleTrackStatusText();
        }
    }

    // The subtitle list includes addon and torrent subtitles that are not
    // loaded yet; a pending LB choice is named while it loads.
    private string SubtitleTrackStatusText()
    {
        IReadOnlyList<PlaybackSubtitleMenuEntry> entries =
            playbackService.GetSubtitleMenu(playbackAttachmentHandle);
        PlaybackSubtitleMenuEntry? shown = PendingSubtitleCycleEntry(entries) ??
            entries.FirstOrDefault(entry => entry.IsSelected);
        return shown is not null
            ? FormatSubtitleMenuEntryLabel(shown)
            : entries.Count > 0
                ? Localized("Off", "Off")
                : Localized("NoSubtitleTracks", "No subtitle tracks");
    }

    private string AudioTrackStatusText()
    {
        IReadOnlyList<PlaybackTrackOption> tracks = playbackService.GetAudioTrackOptions();
        PlaybackTrackOption? selected = tracks.FirstOrDefault(track => track.IsSelected);
        return selected is not null
            ? selected.Label
            : tracks.Count > 0
                ? Localized("Off", "Off")
                : Localized("NoAudioTracks", "No audio tracks");
    }

    // Forced and sign cues placed at the top (line:0%) sit where the label
    // does; while any show, the label moves just below them. Called again
    // whenever those cues change size or the overlay is laid out.
    private void PlacePlayerTrackStatus()
    {
        double offset = 0;
        if (PlayerTrackStatus.Visibility == Visibility.Visible &&
            subtitleOverlayPresenter is not null &&
            subtitleOverlayPresenter.TryGetTopCueBand(out double cuesTop, out double cuesHeight))
        {
            double defaultTop = PlayerTrackStatus.Margin.Top;
            double height = PlayerTrackStatus.ActualHeight > 0
                ? PlayerTrackStatus.ActualHeight
                : PlayerTrackStatus.MinHeight;
            offset = PlayerTrackStatusPlacement.ResolveTop(
                defaultTop,
                height,
                PlayerSurface.ActualHeight,
                cuesTop,
                cuesHeight,
                PlayerTrackStatusCueGap) - defaultTop;
        }

        if (PlayerTrackStatusOffset.Y != offset)
            PlayerTrackStatusOffset.Y = offset;
    }

    private void PlayerTrackStatusTimer_Tick(object? sender, object e) =>
        HidePlayerTrackStatus();

    private void HidePlayerTrackStatus()
    {
        playerTrackStatusTimer?.Stop();
        PlayerTrackStatus.Visibility = Visibility.Collapsed;
        PlacePlayerTrackStatus();
    }

    private void ShutdownPlayerTrackStatus()
    {
        HidePlayerTrackStatus();
        if (playerTrackStatusTimer is not null)
            playerTrackStatusTimer.Tick -= PlayerTrackStatusTimer_Tick;
        playerTrackStatusTimer = null;
    }
}
