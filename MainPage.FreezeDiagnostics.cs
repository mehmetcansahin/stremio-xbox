#if STREMIO_QA_CHANNEL
using System;
using System.IO;
using System.Threading.Tasks;
using Stremio.Playback;
using Windows.Storage;

namespace Stremio
{
    public sealed partial class MainPage
    {
        private const string FreezeTraceMarkerFileName = "qa-media-freeze-trace.enabled";
        private const string FreezeTraceDirectoryName = "PlaybackFreezeDiagnostics";

        // Launch arms only the freeze trace, so launch, browse and HTTP
        // playback are traced too. The surface probe mode stays a torrent
        // start decision below.
        private async Task EnableFreezeTraceIfRequestedAsync()
        {
            try
            {
                StorageFolder localFolder = ApplicationData.Current.LocalFolder;
                if (await localFolder.TryGetItemAsync(FreezeTraceMarkerFileName) is IStorageFile)
                    playbackService.EnableFreezeDiagnostics(
                        Path.Combine(localFolder.Path, FreezeTraceDirectoryName));
            }
            catch (Exception error)
            {
                App.AppendEarlyDiagnostic($"Playback freeze tracing unavailable: {error.GetType().Name}");
            }
        }

        private async Task EnableFreezeDiagnosticsIfRequestedAsync()
        {
            try
            {
                StorageFolder localFolder = ApplicationData.Current.LocalFolder;
                PlaybackSurfaceProbeMode surfaceMode = PlaybackSurfaceProbeMode.Ordinary;
                if (await localFolder.TryGetItemAsync("qa-media-surface-probe.mode") is IStorageFile modeFile)
                {
                    var properties = await modeFile.GetBasicPropertiesAsync();
                    if (properties.Size <= 64)
                        surfaceMode = PlaybackSurfaceProbeModeParser.Parse(await FileIO.ReadTextAsync(modeFile));
                }
                if (surfaceMode != PlaybackSurfaceProbeMode.Ordinary ||
                    await localFolder.TryGetItemAsync(FreezeTraceMarkerFileName) is IStorageFile)
                    playbackService.EnableFreezeDiagnostics(
                        Path.Combine(localFolder.Path, FreezeTraceDirectoryName));
                playbackService.ConfigureSurfaceProbe(surfaceMode);
            }
            catch (Exception error)
            {
                // Optional QA tracing must not prevent the application from opening.
                App.AppendEarlyDiagnostic($"Playback freeze tracing unavailable: {error.GetType().Name}");
            }
        }
    }
}
#endif
