using System;
using System.Threading;

namespace Stremio.Playback;

// ExecutionContext carries one decoder view's diagnostic identity through the
// asynchronous source call. Parallel views and native retry slices remain separate.
internal sealed class MediaReadCorrelation : IDisposable
{
    private static readonly AsyncLocal<MediaReadCorrelation?> Current = new();
    private readonly MediaReadCorrelation? previous;
    private readonly MediaReadDiagnostics diagnostics;
    private readonly long readId;

    private MediaReadCorrelation(MediaReadDiagnostics diagnostics, long readId)
    {
        this.diagnostics = diagnostics;
        this.readId = readId;
        previous = Current.Value;
        Current.Value = this;
    }

    internal static MediaReadCorrelation Enter(MediaReadDiagnostics diagnostics, long readId) =>
        new(diagnostics, readId);

    internal static void Report(ulong nativeReadId, long position, int requestedBytes)
    {
        MediaReadCorrelation? scope = Current.Value;
        if (scope is null) return;
        try { scope.diagnostics.NativeReadStarted(scope.readId, nativeReadId, position, requestedBytes); }
        catch (Exception) { /* Optional correlation must never fail media delivery. */ }
    }

    public void Dispose()
    {
        if (ReferenceEquals(Current.Value, this)) Current.Value = previous;
    }
}
