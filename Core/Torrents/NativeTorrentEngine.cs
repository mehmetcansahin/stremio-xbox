using System;
using System.Buffers;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Stremio.Torrents;

internal sealed record NativeTorrentConfiguration(string Source, string SourceKind, string SavePath,
    string CachePath, long PayloadLimitBytes, long AuxiliaryLimitBytes, string[] Trackers, bool MetadataOnly)
{
    public TorrentEngineSettings? Settings { get; init; }
    public string? DiagnosticsDirectory { get; init; }
    public string? DiagnosticsRootDirectory { get; init; }
}

internal interface INativeTorrentEngine : IAsyncDisposable
{
    JsonDocument Metadata();
    JsonDocument Status();
    byte[] TorrentBlob();
    void SelectFile(int index);
    Task<int> ReadAtAsync(int fileIndex, long offset, Memory<byte> buffer, CancellationToken cancellationToken);
    JsonDocument Buffer(int fileIndex, long offset, long targetBytes, bool updateScheduling);
    void ResetReadWaits(int fileIndex) { }
    bool RefreshPeers();
    void AddTrackers(string[] trackers) { }
}

/// <summary>Owns one native token. Closing cancels and drains every call before releasing native state.</summary>
internal sealed class NativeTorrentEngine : INativeTorrentEngine
{
    private readonly ulong token;
    private readonly string ownedCachePath;
    private readonly string? diagnosticsDirectory;
    private readonly string? diagnosticsRoot;
    private byte[]? finalStatus;
    private readonly object gate = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int operations;
    private long nextReadId;
    private bool closing;
    private bool nativeClosed;
    private Task? closeTask;

    public NativeTorrentEngine(NativeTorrentConfiguration configuration)
    {
        // Version 2 adds the logical read exports used by ReadAtAsync; a stale
        // version 1 DLL must fail here, not with a missing entry point on read.
        if (NativeTorrentInterop.Version() != 2) throw new NotSupportedException("Native libtorrent ABI version is unsupported.");
        ownedCachePath = Path.GetFullPath(configuration.CachePath);
        diagnosticsDirectory = configuration.DiagnosticsDirectory;
        diagnosticsRoot = configuration.DiagnosticsRootDirectory ?? configuration.DiagnosticsDirectory;
        string saveRoot=Path.GetFullPath(configuration.SavePath).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar;
        if (!ownedCachePath.StartsWith(saveRoot,StringComparison.OrdinalIgnoreCase))
            throw new IOException("The exclusive native cache must be a child of its session save directory.");
        if (Directory.Exists(ownedCachePath) && ((File.GetAttributes(ownedCachePath)&FileAttributes.ReparsePoint)!=0 || Directory.EnumerateFileSystemEntries(ownedCachePath).Any()))
            throw new IOException("The exclusive native cache directory is already in use.");
        Directory.CreateDirectory(configuration.SavePath);
        Directory.CreateDirectory(configuration.CachePath);
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("source", configuration.Source);
            json.WriteString("sourceKind", configuration.SourceKind);
            json.WriteString("savePath", configuration.SavePath);
            json.WriteString("cachePath", configuration.CachePath);
            json.WriteNumber("payloadLimitBytes", configuration.PayloadLimitBytes);
            json.WriteNumber("auxiliaryLimitBytes", configuration.AuxiliaryLimitBytes);
            json.WriteBoolean("metadataOnly", configuration.MetadataOnly);
            if (configuration.Settings is { } settings)
            {
                json.WriteNumber("maximumConnections", settings.MaximumConnections);
                json.WriteNumber("maximumHalfOpenConnections", settings.MaximumHalfOpenConnections);
                json.WriteNumber("connectionTimeoutSeconds", (int)Math.Ceiling(settings.ConnectionTimeout.TotalSeconds));
                json.WriteNumber("maximumUploadRate", settings.MaximumUploadRate);
                json.WriteNumber("uploadSlots", settings.UploadSlots);
                json.WriteBoolean("allowIncomingConnections", settings.AllowIncomingConnections);
                json.WriteBoolean("enableIpv6", settings.EnableIpv6);
                json.WriteBoolean("enableDht", settings.EnableDht);
                json.WriteBoolean("closeRedundantConnections", settings.CloseRedundantConnections);
            }
            json.WriteStartArray("trackers");
            foreach (string tracker in configuration.Trackers) json.WriteStringValue(tracker);
            json.WriteEndArray();
            json.WriteStartArray("peers"); json.WriteEndArray();
            json.WriteEndObject();
        }
        token = NativeTorrentInterop.Create(Encoding.UTF8.GetString(buffer.ToArray()));
        if (token == 0)
        {
            // nt_create returns zero only after its local C++ owner has unwound.
            // This directory was verified empty/exclusive before calling native.
            PreserveDiagnostics(closed:false);
            if (Directory.Exists(ownedCachePath)) Directory.Delete(ownedCachePath,recursive:true);
            throw new IOException("Native libtorrent session creation failed.");
        }
    }

    private void Enter()
    {
        lock (gate) { ObjectDisposedException.ThrowIf(closing, this); operations++; }
    }
    private void Exit()
    {
        lock (gate) { if (--operations == 0 && closing) drained.TrySetResult(); }
    }

    public unsafe JsonDocument Metadata() => ReadJson(NativeTorrentInterop.Metadata);
    public unsafe JsonDocument Status() => ReadJson(NativeTorrentInterop.Status);
    private unsafe JsonDocument ReadJson(NativeBufferCall call)
    {
        Enter();
        try { return JsonDocument.Parse(ReadBuffer(call, json: true)); }
        finally { Exit(); }
    }
    public unsafe byte[] TorrentBlob()
    {
        Enter();
        try { return ReadBuffer(NativeTorrentInterop.TorrentBlob, json: false); }
        finally { Exit(); }
    }
    private unsafe byte[] ReadBuffer(NativeBufferCall call, bool json)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            int required = call(token, null, 0);
            ThrowIfFailed(required);
            if (required <= 0 || required > 32 * 1024 * 1024)
                throw new InvalidDataException("Native response length is invalid.");
            var bytes = new byte[required];
            int written;
            fixed (byte* pointer = bytes) written = call(token, pointer, bytes.Length);
            ThrowIfFailed(written);
            if (written > bytes.Length) continue; // Snapshot grew between size and copy.
            if (json && (written < 1 || bytes[written - 1] != 0))
                throw new InvalidDataException("Native JSON response is not NUL terminated.");
            return bytes.AsSpan(0, written - (json ? 1 : 0)).ToArray();
        }
        throw new IOException("Native response repeatedly changed size.");
    }

    public void SelectFile(int index)
    {
        Enter(); try { ThrowIfFailed(NativeTorrentInterop.SelectFile(token, index)); } finally { Exit(); }
    }
    public bool RefreshPeers()
    {
        Enter(); try { int value = NativeTorrentInterop.RefreshPeers(token); ThrowIfFailed(value); return value > 0; }
        finally { Exit(); }
    }
    public void AddTrackers(string[] trackers)
    {
        if (trackers.Length == 0) return;
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output))
        {
            writer.WriteStartObject(); writer.WriteStartArray("trackers");
            foreach (string tracker in trackers) writer.WriteStringValue(tracker);
            writer.WriteEndArray(); writer.WriteEndObject();
        }
        Enter();
        try { ThrowIfFailed(NativeTorrentInterop.UpdatePeers(token, Encoding.UTF8.GetString(output.ToArray()))); }
        finally { Exit(); }
    }
    public unsafe JsonDocument Buffer(int fileIndex, long offset, long targetBytes, bool updateScheduling)
    {
        // The first call alone submits scheduling. The copy remains an observation.
        bool schedule = updateScheduling;
        return ReadJson((ulong id, byte* data, int capacity) =>
        {
            int result = NativeTorrentInterop.Buffer(id, fileIndex, offset, targetBytes, schedule ? 1 : 0, data, capacity);
            schedule = false;
            return result;
        });
    }
    public void ResetReadWaits(int fileIndex)
    {
        Enter();
        try { NativeTorrentInterop.ResetReadWaits(token, fileIndex); }
        finally { Exit(); }
    }
    public async Task<int> ReadAtAsync(int fileIndex, long offset, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        Enter();
        ulong readId = checked((ulong)Interlocked.Increment(ref nextReadId));
        try
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            // Register before queueing: a seek must fence even a worker that
            // has not reached its first bounded native read yet.
            NativeTorrentInterop.BeginRead(token, readId, fileIndex, offset);
            Stremio.Playback.MediaReadCorrelation.Report(readId, offset, buffer.Length);
            return await Task.Run(() => ReadCore(readId, fileIndex, offset, buffer, cancellation.Token)).ConfigureAwait(false);
        }
        finally
        {
            try { NativeTorrentInterop.EndRead(token, readId); }
            finally { Exit(); }
        }
    }
    private unsafe int ReadCore(ulong readId, int fileIndex, long offset, Memory<byte> buffer, CancellationToken cancellation)
    {
        using MemoryHandle pinned = buffer.Pin();
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            // One identity spans all bounded native slices, including the gaps
            // between them. Concurrent decoder views must not share wait state.
            int result = NativeTorrentInterop.ReadAtId(token, readId, fileIndex, offset, pinned.Pointer, buffer.Length, 500);
            cancellation.ThrowIfCancellationRequested();
            if (result == -3) continue;
            ThrowIfFailed(result);
            if (result > buffer.Length) throw new InvalidDataException("Native read exceeded its buffer.");
            return result;
        }
    }
    private unsafe void ThrowIfFailed(int result)
    {
        if (result >= 0) return;
        string? code = null;
        if (result is -5 or -6)
        {
            try
            {
                int required = NativeTorrentInterop.Status(token,null,0);
                if (required is > 0 and <= 65536)
                {
                    byte[] bytes = new byte[required];
                    int written;
                    fixed (byte* pointer = bytes) written = NativeTorrentInterop.Status(token,pointer,bytes.Length);
                    if (written > 0 && written <= bytes.Length && bytes[written-1] == 0)
                    {
                        using JsonDocument status = JsonDocument.Parse(bytes.AsMemory(0,written-1));
                        if (status.RootElement.TryGetProperty("errorCode",out var value)) code = value.GetString();
                    }
                }
            }
            catch (Exception) { /* Preserve the original native failure when diagnostics fail. */ }
        }
        if (code == "cache_exhausted") throw new TorrentSessionException(TorrentSessionError.CacheExhausted,
            "Torrent payload önbelleğinde güvenli bir tahliye adayı bulunamadı.");
        if (code == "unsupported_piece") throw new TorrentSessionException(TorrentSessionError.UnsupportedTorrent,
            "Torrent parça boyutu payload önbelleğiyle güvenli biçimde eşlenemiyor.");
        throw new IOException($"Native libtorrent returned error {result}.");
    }
    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (closeTask is { IsFaulted: true }) closeTask = null; // A failed close remains owned and retryable.
            if (closeTask is not null) return new(closeTask);
            closing = true;
            lifetime.Cancel();
            if (operations == 0) drained.TrySetResult();
            return new(closeTask = CloseCoreAsync());
        }
    }
    private async Task CloseCoreAsync()
    {
        await Task.Run(() => NativeTorrentInterop.Cancel(token)).ConfigureAwait(false);
        await drained.Task.ConfigureAwait(false);
        if (!nativeClosed)
        {
            CaptureFinalStatus();
            int result = await Task.Run(() => NativeTorrentInterop.Close(token)).ConfigureAwait(false);
            ThrowIfFailed(result);
            nativeClosed = true;
            PreserveDiagnostics();
        }
        // Every configuration owns a unique native-* directory. Reopen must not
        // accumulate several bounded backing files outside the one-session cap.
        if (Directory.Exists(ownedCachePath)) Directory.Delete(ownedCachePath, recursive: true);
    }
    private unsafe void CaptureFinalStatus()
    {
        try { finalStatus = ReadBuffer(NativeTorrentInterop.Status, json: true); }
        catch (Exception) { /* Diagnostic failure cannot skip native teardown. */ }
    }
    private void PreserveDiagnostics(bool closed=true)
    {
        if (diagnosticsDirectory is null || diagnosticsRoot is null) return;
        try
        {
            TorrentNativeDiagnosticArchive.Preserve(diagnosticsRoot,diagnosticsDirectory,ownedCachePath,finalStatus,closed);
        }
        catch (Exception) { /* Diagnostic file failure must not retain payload or prevent shutdown. */ }
    }
    private unsafe delegate int NativeBufferCall(ulong token, byte* buffer, int capacity);
}

internal static partial class NativeTorrentInterop
{
    private const string Library = "Stremio.NativeTorrent.dll";
    [LibraryImport(Library, EntryPoint = "nt_version")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int Version();
    [LibraryImport(Library, EntryPoint = "nt_create", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial ulong Create(string configuration);
    [LibraryImport(Library, EntryPoint = "nt_metadata")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial int Metadata(ulong token, byte* buffer, int capacity);
    [LibraryImport(Library, EntryPoint = "nt_status")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial int Status(ulong token, byte* buffer, int capacity);
    [LibraryImport(Library, EntryPoint = "nt_get_torrent_blob")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial int TorrentBlob(ulong token, byte* buffer, int capacity);
    [LibraryImport(Library, EntryPoint = "nt_select_file")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int SelectFile(ulong token, int fileIndex);
    [LibraryImport(Library, EntryPoint = "nt_read_at")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial int ReadAt(ulong token, int fileIndex, long offset, void* buffer, int count, int timeoutMs);
    [LibraryImport(Library, EntryPoint = "nt_read_at_id")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial int ReadAtId(ulong token, ulong readId, int fileIndex, long offset, void* buffer, int count, int timeoutMs);
    [LibraryImport(Library, EntryPoint = "nt_begin_read")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void BeginRead(ulong token, ulong readId, int fileIndex, long offset);
    [LibraryImport(Library, EntryPoint = "nt_end_read")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void EndRead(ulong token, ulong readId);
    [LibraryImport(Library, EntryPoint = "nt_reset_read_waits")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void ResetReadWaits(ulong token, int fileIndex);
    [LibraryImport(Library, EntryPoint = "nt_buffer")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial int Buffer(ulong token, int fileIndex, long offset, long targetBytes, int updateScheduling, byte* buffer, int capacity);
    [LibraryImport(Library, EntryPoint = "nt_refresh_peers")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int RefreshPeers(ulong token);
    [LibraryImport(Library, EntryPoint = "nt_update_peers", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int UpdatePeers(ulong token, string json);
    [LibraryImport(Library, EntryPoint = "nt_cancel")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void Cancel(ulong token);
    [LibraryImport(Library, EntryPoint = "nt_close")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int Close(ulong token);
}

