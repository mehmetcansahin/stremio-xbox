using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading;
using Windows.Storage;

namespace Stremio;

internal static class DebugNetworkTrace
{
#if DEBUG
    private static readonly ConcurrentQueue<byte[]> PendingLines = new();
    private static readonly AutoResetEvent PendingSignal = new(initialState: false);
    private const string FileName = "network-v146.log";
    private static int writerStarted;
#endif

    public static void TryAppend(string message)
    {
#if DEBUG
        try
        {
            string line = $"{DateTimeOffset.UtcNow:O} {message}{Environment.NewLine}";
            PendingLines.Enqueue(Encoding.UTF8.GetBytes(line));
            if (Interlocked.CompareExchange(ref writerStarted, 1, 0) == 0)
            {
                var writer = new Thread(WriterLoop)
                {
                    IsBackground = true,
                    Name = "Stremio debug trace writer",
                };
                writer.Start();
            }
            PendingSignal.Set();
        }
        catch (Exception)
        {
            // Diagnostic output must never affect startup or image loading.
        }
#endif
    }

    private static void WriterLoop()
    {
#if DEBUG
        try
        {
            string path = Path.Combine(
                ApplicationData.Current.LocalFolder.Path,
                FileName);
            using var stream = new FileStream(
                path,
                FileMode.Append,
                FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete);
            while (true)
            {
                PendingSignal.WaitOne();
                while (PendingLines.TryDequeue(out byte[]? bytes))
                    stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: false);
            }
        }
        catch (Exception)
        {
            // A diagnostics writer failure must not affect the app.
        }
#endif
    }
}
