using System;
using System.Threading;
using System.Threading.Tasks;

namespace Stremio.Playback;

/// <summary>
/// Reads a media range without changing a shared stream cursor. Independent
/// Media Foundation readers can request different positions concurrently.
/// </summary>
public interface IPositionedMediaStream
{
    Task<int> ReadAtAsync(long position, Memory<byte> buffer, CancellationToken cancellationToken);
}
