namespace Stremio.Storage;

public enum StorageCapacityFailure
{
    None,
    InsufficientFreeSpace,
    SessionLimitExceeded
}

public sealed record StorageCapacityReport(
    bool CanStart,
    StorageCapacityFailure Failure,
    long AvailableFreeBytes,
    long CurrentSessionBytes);

public sealed class StorageBudgetEvaluator(RingCacheOptions options)
{
    public StorageCapacityReport Evaluate(long availableFreeBytes, long currentSessionBytes)
    {
        if (availableFreeBytes < options.MinimumFreeBytes)
        {
            return new StorageCapacityReport(
                false,
                StorageCapacityFailure.InsufficientFreeSpace,
                availableFreeBytes,
                currentSessionBytes);
        }

        if (currentSessionBytes > options.TotalBytes)
        {
            return new StorageCapacityReport(
                false,
                StorageCapacityFailure.SessionLimitExceeded,
                availableFreeBytes,
                currentSessionBytes);
        }

        // Free space already excludes allocated session files. Reserve only
        // their remaining growth, plus the free-space floor, at runtime.
        long allocatedBytes = currentSessionBytes > 0 ? currentSessionBytes : 0;
        long remainingSessionBytes = options.TotalBytes - allocatedBytes;
        if (availableFreeBytes - options.MinimumFreeBytes < remainingSessionBytes)
        {
            return new StorageCapacityReport(
                false,
                StorageCapacityFailure.InsufficientFreeSpace,
                availableFreeBytes,
                currentSessionBytes);
        }

        return new StorageCapacityReport(
            true,
            StorageCapacityFailure.None,
            availableFreeBytes,
            currentSessionBytes);
    }
}
