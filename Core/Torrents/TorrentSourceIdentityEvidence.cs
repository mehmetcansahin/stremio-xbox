using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Stremio.Torrents;

/// <summary>Bounded, local-only identity evidence; never stores a magnet, endpoint or filename.</summary>
internal sealed class TorrentSourceIdentityEvidence
{
    internal const int MaximumArtifactBytes = 4096;
    private readonly object gate = new();
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private readonly string path;
    private readonly string diagnosticsRoot;
    private readonly string runId;
    private readonly HashObservation requested;
    private HashObservation? resolved;
    private FileObservation? selected;
    private ResumeObservation? resume;
    private bool selectionAttempted;
    private bool? selectionMatchesResolved;
    private int revision = 1;
    private int writtenRevision;

    internal TorrentSourceIdentityEvidence(string runDirectory, string runId, InfoHashes requestedHashes,string? diagnosticsRoot=null)
    {
        if (!Guid.TryParseExact(runId, "N", out _))
            throw new ArgumentException("A diagnostic run ID is required.", nameof(runId));
        path = Path.Combine(runDirectory, "source-identity.json");
        this.diagnosticsRoot = diagnosticsRoot ?? runDirectory;
        this.runId = runId;
        requested = HashObservation.Capture(requestedHashes);
    }

    internal void RecordResolved(TorrentDescriptor torrent)
    {
        lock (gate)
        {
            if (resolved is not null)
                return;
            resolved = HashObservation.Capture(torrent.InfoHashes);
            revision++;
        }
        _ = FlushAsync();
    }

    internal void RecordSelectedFile(TorrentDescriptor selectedTorrent, int index,
        string selectedPath, long selectedLength, long selectedOffset)
    {
        lock (gate)
        {
            if (selectionAttempted)
                return;
            selectionAttempted = true;
            selectionMatchesResolved = resolved is not null &&
                resolved.V1 == selectedTorrent.InfoHashes.V1?.ToHex() &&
                resolved.V2 == selectedTorrent.InfoHashes.V2?.ToHex() &&
                index >= 0 && index < selectedTorrent.Files.Count &&
                selectedTorrent.Files[index].Path == selectedPath &&
                selectedTorrent.Files[index].Length == selectedLength &&
                selectedTorrent.Files[index].OffsetInTorrent == selectedOffset;
            if (selectionMatchesResolved == true)
            {
                selected = new FileObservation(index, selectedLength, selectedOffset,
                    selectedTorrent.PieceLength,
                    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(selectedPath))),
                    DateTimeOffset.UtcNow, Stopwatch.GetTimestamp());
            }
            revision++;
        }
        _ = FlushAsync();
    }

    internal void RecordResume(TimeSpan position)
    {
        lock (gate)
        {
            // This file describes the first requested resume, not later manual seeks.
            if (resume is not null)
                return;
            resume = new ResumeObservation(Math.Max(0, position.Ticks),
                DateTimeOffset.UtcNow, Stopwatch.GetTimestamp());
            revision++;
        }
        _ = FlushAsync();
    }

    internal async Task FlushAsync()
    {
        // At most four stage updates per run. A queued write captures the newest
        // revision after obtaining the gate, so an earlier task cannot overwrite it.
        await writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            byte[] bytes;
            int capturedRevision;
            lock (gate)
            {
                capturedRevision = revision;
                if (capturedRevision <= writtenRevision)
                    return;
                bytes = SerializeLocked();
            }
            if (await TorrentDiagnosticsBudget.WriteFileAsync(diagnosticsRoot,path,bytes).ConfigureAwait(false))
                writtenRevision = capturedRevision;
        }
        catch
        {
            // A diagnostic storage failure must not change metadata or playback.
            // Missing/incomplete stages remain unavailable evidence to the reader.
        }
        finally { writeGate.Release(); }
    }

    private byte[] SerializeLocked()
    {
        using var buffer = new MemoryStream(2048);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("schema", "stremio.torrent-source-identity.v1");
            writer.WriteString("runId", runId);
            writer.WriteNumber("revision", revision);
            writer.WriteNumber("timestampFrequency", Stopwatch.Frequency);
            WriteHashes(writer, "requested", requested);
            WriteHashes(writer, "resolved", resolved);
            if (resolved is null)
                writer.WriteNull("resolvedMatchesRequested");
            else
                writer.WriteBoolean("resolvedMatchesRequested",
                    (requested.V1 is null || requested.V1 == resolved.V1) &&
                    (requested.V2 is null || requested.V2 == resolved.V2));
            if (selectionMatchesResolved.HasValue)
                writer.WriteBoolean("selectionMatchesResolved", selectionMatchesResolved.Value);
            else
                writer.WriteNull("selectionMatchesResolved");
            if (selected is null)
                writer.WriteNull("selectedFile");
            else
            {
                writer.WriteStartObject("selectedFile");
                writer.WriteNumber("index", selected.Index);
                writer.WriteNumber("lengthBytes", selected.Length);
                writer.WriteNumber("offsetInTorrent", selected.Offset);
                writer.WriteNumber("pieceLengthBytes", selected.PieceLength);
                writer.WriteString("pathSha256", selected.PathSha256);
                writer.WriteString("recordedAtUtc", selected.RecordedAtUtc);
                writer.WriteNumber("timestamp", selected.Timestamp);
                writer.WriteEndObject();
            }
            if (resume is null)
                writer.WriteNull("resume");
            else
            {
                writer.WriteStartObject("resume");
                writer.WriteNumber("positionTicks", resume.PositionTicks);
                writer.WriteNumber("positionSeconds", TimeSpan.FromTicks(resume.PositionTicks).TotalSeconds);
                writer.WriteString("recordedAtUtc", resume.RecordedAtUtc);
                writer.WriteNumber("timestamp", resume.Timestamp);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
        if (buffer.Length > MaximumArtifactBytes)
            throw new InvalidOperationException("Source evidence exceeded its fixed bound.");
        return buffer.ToArray();
    }

    private static void WriteHashes(Utf8JsonWriter writer, string name, HashObservation? value)
    {
        if (value is null)
        {
            writer.WriteNull(name);
            return;
        }
        writer.WriteStartObject(name);
        writer.WriteString("v1", value.V1);
        writer.WriteString("v2", value.V2);
        writer.WriteString("recordedAtUtc", value.RecordedAtUtc);
        writer.WriteNumber("timestamp", value.Timestamp);
        writer.WriteEndObject();
    }

    private sealed record HashObservation(string? V1, string? V2, DateTimeOffset RecordedAtUtc, long Timestamp)
    {
        internal static HashObservation Capture(InfoHashes hashes) => new(
            hashes.V1?.ToHex(), hashes.V2?.ToHex(), DateTimeOffset.UtcNow, Stopwatch.GetTimestamp());
    }

    private sealed record FileObservation(int Index, long Length, long Offset, int PieceLength,
        string PathSha256, DateTimeOffset RecordedAtUtc, long Timestamp);
    private sealed record ResumeObservation(long PositionTicks, DateTimeOffset RecordedAtUtc, long Timestamp);
}
