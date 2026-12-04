using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Stremio.Torrents;

internal static class TorrentNativeDiagnosticArchive
{
    internal static void Preserve(string root,string runDirectory,string cacheDirectory,byte[]? status,bool closed)
    {
        string destination=Path.Combine(runDirectory,Path.GetFileName(cacheDirectory));
        Directory.CreateDirectory(destination);
        // Native order streams exceed the managed quota: retain bounded tails and critical final counters.
        foreach (string name in new[]{"native-events.ndjson","native-events.previous.ndjson",
            "native-request-order.ndjson","native-request-order.previous.ndjson"})
        {
            string source=Path.Combine(cacheDirectory,name);
            if (!File.Exists(source)) continue;
            var retained=new Queue<byte[]>();
            long bytes=0,droppedBytes=0,droppedRecords=0;
            byte[]? shutdown=null,requestOrderFooter=null;
            foreach (string line in File.ReadLines(source))
            {
                byte[] record=Encoding.UTF8.GetBytes(line+"\n");
                try
                {
                    using JsonDocument value=JsonDocument.Parse(line);
                    if (value.RootElement.TryGetProperty("event",out var kind))
                    {
                        if (kind.ValueEquals("shutdown_complete")) shutdown=record;
                        else if (kind.ValueEquals("request_order_stop") || kind.ValueEquals("request_order_closed")) requestOrderFooter=record;
                    }
                }
                catch (JsonException) { droppedRecords++; droppedBytes+=record.Length; continue; }
                if (record.Length>512*1024) { droppedRecords++; droppedBytes+=record.Length; continue; }
                retained.Enqueue(record); bytes+=record.Length;
                while (bytes>512*1024) { byte[] old=retained.Dequeue(); bytes-=old.Length; droppedBytes+=old.Length; droppedRecords++; }
            }
            if (droppedRecords>0) TorrentDiagnosticsBudget.RecordLoss(root,droppedRecords,droppedBytes);
            using var output=new MemoryStream();
            foreach (byte[] record in retained) output.Write(record);
            if (!TorrentDiagnosticsBudget.WriteFileAsync(root,Path.Combine(destination,name),
                new System.ReadOnlyMemory<byte>(output.GetBuffer(),0,(int)output.Length),critical:false).GetAwaiter().GetResult()
                && (shutdown is not null || requestOrderFooter is not null))
            {
                output.SetLength(0); output.Position=0;
                if (requestOrderFooter is not null) output.Write(requestOrderFooter);
                if (shutdown is not null) output.Write(shutdown);
                TorrentDiagnosticsBudget.WriteFileAsync(root,Path.Combine(destination,name),
                    new System.ReadOnlyMemory<byte>(output.GetBuffer(),0,(int)output.Length),critical:true).GetAwaiter().GetResult();
            }
        }
        if (status is {Length:<=16*1024})
            TorrentDiagnosticsBudget.WriteFileAsync(root,Path.Combine(destination,"native-final-status.json"),status).GetAwaiter().GetResult();
        else if (status is not null) TorrentDiagnosticsBudget.RecordLoss(root,1,status.Length);
        string marker=closed?"native-close.json":"native-create-failed.json";
        byte[] contents=Encoding.UTF8.GetBytes(closed?"{\"nativeCloseReturned\":true,\"result\":0}":"{\"nativeCreateReturned\":true,\"result\":0}");
        TorrentDiagnosticsBudget.WriteFileAsync(root,Path.Combine(destination,marker),contents).GetAwaiter().GetResult();
    }
}
