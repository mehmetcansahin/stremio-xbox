using System;
using System.Threading;
using System.Threading.Tasks;

namespace Stremio.Platform;

public interface IPlatformProbe
{
    ValueTask<PlatformSnapshot> CaptureAsync(CancellationToken cancellationToken);
}

public sealed record PlatformSnapshot(
    string DeviceFamily,
    string Architecture,
    bool HasMediaPlaybackApis);

public enum PlatformFailure
{
    None,
    NotXbox,
    UnsupportedArchitecture,
    MissingMediaPlaybackApis
}

public sealed record PlatformReport(
    bool IsSupported,
    PlatformFailure Failure,
    string Message,
    bool IsDesktopDevelopment = false);

public sealed record PlatformGateOptions(bool AllowDesktopDevelopment)
{
    public static PlatformGateOptions StrictXbox { get; } = new(false);
}

public sealed class PlatformGate(
    IPlatformProbe probe,
    PlatformGateOptions? options = null)
{
    public async Task<PlatformReport> EvaluateAsync(CancellationToken cancellationToken)
    {
        PlatformSnapshot snapshot = await probe.CaptureAsync(cancellationToken);
        bool isXbox = string.Equals(
            snapshot.DeviceFamily,
            "Windows.Xbox",
            StringComparison.Ordinal);
        bool isDesktopDevelopment =
            (options ?? PlatformGateOptions.StrictXbox).AllowDesktopDevelopment &&
            string.Equals(
                snapshot.DeviceFamily,
                "Windows.Desktop",
                StringComparison.Ordinal);

        if (!isXbox && !isDesktopDevelopment)
            return new PlatformReport(false, PlatformFailure.NotXbox, "Bu prototip yalnızca Xbox üzerinde çalışır.");

        if (!string.Equals(snapshot.Architecture, "X64", StringComparison.OrdinalIgnoreCase))
            return new PlatformReport(false, PlatformFailure.UnsupportedArchitecture, "Uygulama paketi x64 olmalıdır.");

        if (!snapshot.HasMediaPlaybackApis)
            return new PlatformReport(false, PlatformFailure.MissingMediaPlaybackApis, "Gerekli Windows medya API'leri kullanılamıyor.");

        if (isDesktopDevelopment)
        {
            return new PlatformReport(
                true,
                PlatformFailure.None,
                "Windows masaüstü geliştirme modu hazır. Platforma özgü sonuçlar Xbox üzerinde doğrulanmalıdır.",
                IsDesktopDevelopment: true);
        }

        return new PlatformReport(true, PlatformFailure.None, "Xbox Series S/X platformu hazır.");
    }
}
