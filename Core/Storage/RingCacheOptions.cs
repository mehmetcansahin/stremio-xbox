using System;

namespace Stremio.Storage;

public sealed record RingCacheOptions
{
    public RingCacheOptions(long payloadBytes, long auxiliaryBytes, long minimumFreeBytes)
    {
        if (payloadBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(payloadBytes));
        if (auxiliaryBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(auxiliaryBytes));
        if (minimumFreeBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(minimumFreeBytes));

        PayloadBytes = payloadBytes;
        AuxiliaryBytes = auxiliaryBytes;
        MinimumFreeBytes = minimumFreeBytes;
    }

    public long PayloadBytes { get; }

    public long AuxiliaryBytes { get; }

    public long MinimumFreeBytes { get; }

    public static RingCacheOptions XboxPrototype { get; } = new(
        payloadBytes: 2048L * 1024 * 1024,
        auxiliaryBytes: 50L * 1024 * 1024,
        minimumFreeBytes: 1024L * 1024 * 1024);

    public long TotalBytes => checked(PayloadBytes + AuxiliaryBytes);
}
