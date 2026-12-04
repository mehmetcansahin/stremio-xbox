using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel;
using Windows.Foundation.Metadata;
using Windows.System.Profile;
using Stremio.Platform;

namespace Stremio;

internal sealed class WindowsPlatformProbe : IPlatformProbe
{
    public ValueTask<PlatformSnapshot> CaptureAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        bool hasMediaApis =
            ApiInformation.IsTypePresent("Windows.Media.Playback.MediaPlayer")
            && ApiInformation.IsTypePresent("Windows.Media.Core.MediaSource")
            && ApiInformation.IsTypePresent("Windows.UI.Xaml.Controls.MediaPlayerElement");

        return ValueTask.FromResult(new PlatformSnapshot(
            AnalyticsInfo.VersionInfo.DeviceFamily,
            Package.Current.Id.Architecture.ToString(),
            hasMediaApis));
    }
}
