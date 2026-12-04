using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Storage;
using Stremio.Torrents;
using Windows.Storage;

namespace Stremio.Platform;

public sealed class TorrentStorage : IAsyncDisposable
{
    private const string SessionFolderName = "TorrentPrototype";
    private const string EngineStateFolderName = "TorrentEngineState";
    private const string DiagnosticsFolderName = "TorrentDiagnostics";
    private const string MetadataCacheFolderName = "TorrentMetadata";
    private const string DhtCacheFileName = "dht_nodes.cache";
    private const ulong MaximumDhtCacheBytes = 4UL * 1024 * 1024;
    private readonly StorageBudgetEvaluator budgetEvaluator;
    private StorageFolder? sessionFolder;
    private StorageFolder? engineStateFolder;
    private StorageFolder? diagnosticsFolder;
    public StorageFolder? MetadataCacheFolder { get; private set; }

    public TorrentStorage(RingCacheOptions options)
    {
        budgetEvaluator = new StorageBudgetEvaluator(options);
    }

    public StorageFolder? SessionFolder => sessionFolder;

    public StorageFolder? EngineStateFolder => engineStateFolder;

    public StorageFolder? DiagnosticsFolder => diagnosticsFolder;

    public async Task<StorageCapacityReport> InitializeAsync(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        StorageFolder localCache = ApplicationData.Current.LocalCacheFolder;

        engineStateFolder = await localCache.CreateFolderAsync(
            EngineStateFolderName,
            CreationCollisionOption.OpenIfExists);
        await PruneEngineStateAsync(engineStateFolder, cancellationToken);
        MetadataCacheFolder = await localCache.CreateFolderAsync(
            MetadataCacheFolderName, CreationCollisionOption.OpenIfExists);
        await new TorrentMetadataDiskCache(MetadataCacheFolder.Path).PruneAsync(cancellationToken);
        diagnosticsFolder = await localCache.CreateFolderAsync(
            DiagnosticsFolderName,
            CreationCollisionOption.OpenIfExists);
        TorrentDiagnosticsBudget.PruneExisting(diagnosticsFolder.Path);

        IStorageItem? previousSession = await localCache.TryGetItemAsync(SessionFolderName);
        cancellationToken.ThrowIfCancellationRequested();
        if (previousSession is not null)
            await previousSession.DeleteAsync(StorageDeleteOption.PermanentDelete);

        long availableBytes = await GetAvailableFreeBytesAsync(localCache, cancellationToken);
        StorageCapacityReport report = budgetEvaluator.Evaluate(availableBytes, 0);
        if (!report.CanStart)
            return report;

        sessionFolder = await localCache.CreateFolderAsync(
            SessionFolderName,
            CreationCollisionOption.ReplaceExisting);
        return report;
    }

    public long GetCurrentSessionBytes()
    {
        // Payload, metadata, engine state and retained diagnostics all consume
        // the same session budget, including native log archives after close.
        return checked(FolderBytes(sessionFolder) + FolderBytes(MetadataCacheFolder)
            + FolderBytes(engineStateFolder) + FolderBytes(diagnosticsFolder));
    }

    private static long FolderBytes(StorageFolder? folder)
    {
        if (folder is null || !Directory.Exists(folder.Path)) return 0;
        long bytes = 0;
        try
        {
            foreach (string path in Directory.EnumerateFiles(folder.Path, "*", SearchOption.AllDirectories))
            {
                try { bytes = checked(bytes + new FileInfo(path).Length); }
                catch (FileNotFoundException) { /* A completed run may be pruned during observation. */ }
                catch (DirectoryNotFoundException) { }
            }
        }
        catch (DirectoryNotFoundException) { }
        return bytes;
    }

    public async Task CleanupAsync()
    {
        StorageFolder? folder = sessionFolder;
        sessionFolder = null;

        if (folder is null)
            return;

        try
        {
            await folder.DeleteAsync(StorageDeleteOption.PermanentDelete);
        }
        catch (FileNotFoundException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        await CleanupAsync();
        engineStateFolder = null;
        diagnosticsFolder = null;
        MetadataCacheFolder = null;
    }

    private static async Task PruneEngineStateAsync(
        StorageFolder folder,
        CancellationToken cancellationToken)
    {
        foreach (IStorageItem item in await folder.GetItemsAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item is IStorageFile file &&
                string.Equals(file.Name, DhtCacheFileName, StringComparison.OrdinalIgnoreCase))
            {
                Windows.Storage.FileProperties.BasicProperties properties =
                    await file.GetBasicPropertiesAsync();
                if (properties.Size > MaximumDhtCacheBytes)
                    await file.DeleteAsync(StorageDeleteOption.PermanentDelete);
                continue;
            }

            await item.DeleteAsync(StorageDeleteOption.PermanentDelete);
        }
    }

    private static async Task<long> GetAvailableFreeBytesAsync(
        StorageFolder folder,
        CancellationToken cancellationToken)
    {
        try
        {
            var properties = await folder.Properties.RetrievePropertiesAsync(
                new[] { "System.FreeSpace" });
            cancellationToken.ThrowIfCancellationRequested();

            if (properties.TryGetValue("System.FreeSpace", out object? value) &&
                value is ulong freeSpace)
            {
                return checked((long)Math.Min(freeSpace, long.MaxValue));
            }
        }
        catch (Exception)
        {
        }

        string? root = Path.GetPathRoot(folder.Path);
        if (!string.IsNullOrEmpty(root))
            return new DriveInfo(root).AvailableFreeSpace;

        throw new IOException("Xbox LocalCacheFolder için boş disk alanı belirlenemedi.");
    }
}
