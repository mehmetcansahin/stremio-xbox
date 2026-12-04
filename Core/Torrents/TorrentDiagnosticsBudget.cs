using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Stremio.Torrents;

/// <summary>One shared disk quota, including nested native evidence and active managed writers.</summary>
internal sealed class TorrentDiagnosticsBudget : IDisposable
{
    internal const long CapacityBytes = 2L * 1024 * 1024;
    private const long EvidenceReserveBytes = 128 * 1024;
    private const long LossMarkerReserveBytes = 1024;
    private static readonly ConcurrentDictionary<string, State> States = new(StringComparer.OrdinalIgnoreCase);
    private readonly State state;
    private readonly string runDirectory;
    private readonly Dictionary<FileStream,long> pendingAppendRollback = new();
    private bool disposed;

    private TorrentDiagnosticsBudget(State state,string directory)
    { this.state=state; runDirectory=directory; }

    internal static TorrentDiagnosticsBudget RegisterRun(string root,string runDirectory)
    {
        State state = Get(root);
        string path = state.CheckPath(runDirectory);
        state.Gate.Wait();
        try
        {
            if (!state.Active.Add(path)) throw new InvalidOperationException("This diagnostic run already has an active writer.");
            state.MakeRoom(0,EvidenceReserveBytes);
            return new(state,path);
        }
        finally { state.Gate.Release(); }
    }

    internal static void PruneExisting(string root)
    {
        State state=Get(root); state.Gate.Wait();
        try { state.MakeRoom(0,LossMarkerReserveBytes); }
        finally { state.Gate.Release(); }
    }

    internal async Task<bool> AppendAsync(FileStream stream,byte[] payload,CancellationToken token)
    {
        state.CheckPath(stream.Name);
        await state.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // A prior failed append may also have failed rollback (file lock,
            // disk error). Repair its uncommitted tail before any retry can
            // append a new JSON record or return a quota-only drop.
            token.ThrowIfCancellationRequested();
            if (pendingAppendRollback.TryGetValue(stream,out long committed))
            {
                stream.SetLength(committed); stream.Position=committed;
                pendingAppendRollback.Remove(stream);
            }
            long bytes=payload.Length+1L;
            if (!state.MakeRoom(bytes,EvidenceReserveBytes)) { state.Lost(1,bytes); return false; }
            long original=stream.Length;
            try
            {
                byte[] line=new byte[payload.Length+1];
                payload.CopyTo(line,0); line[^1]=(byte)'\n';
                await stream.WriteAsync(line,token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
                return true;
            }
            catch (Exception error)
            {
                pendingAppendRollback[stream]=original;
                try
                {
                    stream.SetLength(original); stream.Position=original;
                    pendingAppendRollback.Remove(stream);
                }
                catch (Exception rollbackError)
                {
                    // Preserve the primary write/cancellation failure even if
                    // a held range also prevents rollback. Never report commit.
                    error.Data["diagnosticAppendRollbackFailure"] = rollbackError.GetType().Name;
                    error.Data["diagnosticAppendRollbackHResult"] = rollbackError.HResult;
                }
                throw;
            }
        }
        finally { state.Gate.Release(); }
    }

    internal static async Task<bool> WriteFileAsync(string root,string path,ReadOnlyMemory<byte> bytes,
        CancellationToken token=default,bool critical=true)
    {
        State state=Get(root); path=state.CheckPath(path);
        await state.Gate.WaitAsync(token).ConfigureAwait(false);
        string temporary=path+".budget-tmp";
        Exception? writeFailure=null;
        try
        {
            long oldTemporary=File.Exists(temporary)?new FileInfo(temporary).Length:0;
            if (!state.MakeRoom(Math.Max(0,bytes.Length-oldTemporary),critical?LossMarkerReserveBytes:EvidenceReserveBytes))
            { state.Lost(1,bytes.Length); return false; }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(temporary,bytes.ToArray(),token).ConfigureAwait(false);
            File.Move(temporary,path,overwrite:true);
            return true;
        }
        catch (Exception error) { writeFailure=error; throw; }
        finally
        {
            try
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
            catch (Exception) when (writeFailure is not null)
            {
                // Keep the primary failure if cleanup also fails. A leftover
                // temporary file remains counted by the shared quota.
            }
            finally { state.Gate.Release(); }
        }
    }

    internal static void RecordLoss(string root,long records,long bytes)
    {
        State state=Get(root); state.Gate.Wait();
        try { state.Lost(records,bytes); }
        finally { state.Gate.Release(); }
    }

    public void Dispose()
    {
        state.Gate.Wait();
        try { if (!disposed) { disposed=true; pendingAppendRollback.Clear(); state.Active.Remove(runDirectory); } }
        finally { state.Gate.Release(); }
    }

    private static State Get(string root) => States.GetOrAdd(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)),path=>new State(path));
    private sealed class State(string root)
    {
        internal readonly SemaphoreSlim Gate=new(1,1);
        internal readonly HashSet<string> Active=new(StringComparer.OrdinalIgnoreCase);
        private long droppedRecords,droppedBytes,prunedRuns;
        private bool lossLoaded;
        internal string CheckPath(string path)
        {
            string full=Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (!full.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
                throw new IOException("Diagnostic output must remain inside its quota root.");
            return full;
        }
        internal long Bytes() => !Directory.Exists(root)?0:Directory.EnumerateFiles(root,"*",new EnumerationOptions
            { RecurseSubdirectories=true,AttributesToSkip=FileAttributes.ReparsePoint }).Sum(file=>new FileInfo(file).Length);
        internal bool MakeRoom(long additional,long reserve)
        {
            Directory.CreateDirectory(root);
            LoadLossMarker();
            if (Bytes()+additional<=CapacityBytes-reserve) return true;
            foreach (DirectoryInfo directory in new DirectoryInfo(root).EnumerateDirectories("run-*")
                .Where(item=>(item.Attributes&FileAttributes.ReparsePoint)==0&&!Active.Contains(item.FullName))
                .OrderBy(item=>item.LastWriteTimeUtc))
            {
                string candidate=CheckPath(directory.FullName);
                if (Active.Any(path=>path.StartsWith(candidate+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))) continue;
                directory.Delete(recursive:true); prunedRuns++;
                if (Bytes()+additional<=CapacityBytes-reserve) { WriteLossMarker(); return true; }
            }
            WriteLossMarker();
            return Bytes()+additional<=CapacityBytes-reserve;
        }
        internal void Lost(long records,long bytes)
        {
            LoadLossMarker();
            droppedRecords=Math.Min(long.MaxValue-records,droppedRecords)+records;
            droppedBytes=Math.Min(long.MaxValue-bytes,droppedBytes)+bytes;
            WriteLossMarker();
        }
        private void LoadLossMarker()
        {
            if (lossLoaded) return;
            lossLoaded=true;
            string path=Path.Combine(root,"diagnostics-quota.json");
            if (!File.Exists(path)) return;
            try
            {
                using JsonDocument value=JsonDocument.Parse(File.ReadAllBytes(path));
                droppedRecords=Math.Max(0,value.RootElement.GetProperty("droppedRecords").GetInt64());
                droppedBytes=Math.Max(0,value.RootElement.GetProperty("droppedBytes").GetInt64());
                prunedRuns=Math.Max(0,value.RootElement.GetProperty("prunedRuns").GetInt64());
            }
            catch (Exception) { droppedRecords=1; }
        }
        private void WriteLossMarker()
        {
            Directory.CreateDirectory(root);
            using var output=new MemoryStream();
            using (var writer=new Utf8JsonWriter(output))
            {
                writer.WriteStartObject(); writer.WriteNumber("capacityBytes",CapacityBytes);
                writer.WriteNumber("droppedRecords",droppedRecords); writer.WriteNumber("droppedBytes",droppedBytes);
                writer.WriteNumber("prunedRuns",prunedRuns); writer.WriteBoolean("evidenceComplete",droppedRecords==0&&prunedRuns==0);
                writer.WriteEndObject();
            }
            string path=Path.Combine(root,"diagnostics-quota.json");
            long old=File.Exists(path)?new FileInfo(path).Length:0;
            byte[] bytes=output.ToArray();
            if (Bytes()-old+bytes.Length<=CapacityBytes) File.WriteAllBytes(path,bytes);
        }
    }
}
