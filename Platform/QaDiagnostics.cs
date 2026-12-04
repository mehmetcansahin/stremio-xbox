#if STREMIO_QA_CHANNEL
using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Stremio.Diagnostics;
using Windows.Storage;
using Windows.System;
using Windows.System.Profile;
using Windows.UI.Core;
using Windows.UI.Xaml;

namespace Stremio;

/// <summary>
/// QA channel only: the process-wide <see cref="QaDiagnosticLog"/> in
/// LocalState\QaDiagnostics. Production builds compile none of this, and
/// every call site sits inside <c>#if STREMIO_QA_CHANNEL</c>.
/// </summary>
internal static class QaDiagnostics
{
    private static readonly TimeSpan CrashFlushTimeout = TimeSpan.FromSeconds(1);
    private static readonly Lazy<QaDiagnosticLog?> OpenedLog = new(TryOpen);

    private static QaDiagnosticLog? Log => OpenedLog.Value;

    public static void RecordEarly(string message) =>
        Record(new QaMessageRecord("early", message));

    public static void RecordTrace(string message) =>
        Record(new QaMessageRecord("trace", message));

    public static void RecordRuntime(string context, Exception? exception, string caller, int callerLine) =>
        Record(new QaMessageRecord("runtime", context, exception, caller, callerLine));

    /// <summary>
    /// Mirrors a crash-log entry with what that file omits (messages, every
    /// inner exception). A fatal source waits briefly so the line is on disk
    /// before the process ends.
    /// </summary>
    public static void RecordCrash(string source, Exception exception, bool fatal)
    {
        Record(new QaMessageRecord("crash", source, exception));
        if (fatal)
            Log?.TryFlush(CrashFlushTimeout);
    }

    public static void Record(QaDiagnosticRecord? record)
    {
        if (record is null)
            return;
#if DEBUG
        if (record is QaMessageRecord message)
        {
            Debug.WriteLine(message.Exception is null
                ? $"{record.Utc:O} {message.Message}"
                : $"{record.Utc:O} {message.Message}: {message.Exception}");
        }
#endif
        try
        {
            Log?.Record(record);
        }
        catch (Exception)
        {
            // QA diagnostics must never affect the app.
        }
    }

    /// <summary>A lifecycle line with a memory sample taken now.</summary>
    public static void RecordLifecycle(string stage, string? detail = null) =>
        Record(new QaLifecycleRecord(stage, CaptureMemory()) { Detail = detail });

    public static Task FlushAsync(TimeSpan timeout) =>
        Log is { } current
            ? Task.WhenAny(current.FlushAsync(), Task.Delay(timeout))
            : Task.CompletedTask;

    /// <summary>
    /// MemoryManager's usage/limit/level plus the commit and working-set
    /// reports, so a log shows which one the Xbox budget counts. Null when
    /// MemoryManager itself fails; never throws.
    /// </summary>
    public static QaMemorySample? CaptureMemory()
    {
        try
        {
            ulong? privateCommit = null, peakPrivateCommit = null, totalCommit = null;
            ulong? privateWorkingSet = null, totalWorkingSet = null;
            try
            {
                AppMemoryReport app = MemoryManager.GetAppMemoryReport();
                privateCommit = app.PrivateCommitUsage;
                peakPrivateCommit = app.PeakPrivateCommitUsage;
                totalCommit = app.TotalCommitUsage;
            }
            catch (Exception)
            {
            }
            try
            {
                ProcessMemoryReport process = MemoryManager.GetProcessMemoryReport();
                privateWorkingSet = process.PrivateWorkingSetUsage;
                totalWorkingSet = process.TotalWorkingSetUsage;
            }
            catch (Exception)
            {
            }

            return new QaMemorySample(
                MemoryManager.AppMemoryUsage,
                MemoryManager.AppMemoryUsageLimit,
                Describe(MemoryManager.AppMemoryUsageLevel),
                privateCommit,
                peakPrivateCommit,
                totalCommit,
                privateWorkingSet,
                totalWorkingSet,
                GC.GetTotalMemory(forceFullCollection: false),
                GC.GetGCMemoryInfo().TotalCommittedBytes);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Window visibility and activation mode; UI thread only. A media-panel
    /// resume shows up as visible=False.
    /// </summary>
    public static string DescribeWindow()
    {
        try
        {
            Window? window = Window.Current;
            if (window is null)
                return "window=none";

            string activation = window.CoreWindow?.ActivationMode switch
            {
                CoreWindowActivationMode.None => "None",
                CoreWindowActivationMode.Deactivated => "Deactivated",
                CoreWindowActivationMode.ActivatedNotForeground => "ActivatedNotForeground",
                CoreWindowActivationMode.ActivatedInForeground => "ActivatedInForeground",
                null => "no-core-window",
                _ => "unknown",
            };
            return $"visible={window.Visible} activation={activation}";
        }
        catch (Exception error)
        {
            return "window=" + error.GetType().Name;
        }
    }

    // Explicit names: enum formatting must not depend on NativeAOT metadata.
    public static string Describe(AppMemoryUsageLevel level) => level switch
    {
        AppMemoryUsageLevel.Low => "Low",
        AppMemoryUsageLevel.Medium => "Medium",
        AppMemoryUsageLevel.High => "High",
        AppMemoryUsageLevel.OverLimit => "OverLimit",
        _ => "Level" + ((int)level).ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    private static QaDiagnosticLog? TryOpen()
    {
        try
        {
            var opened = new QaDiagnosticLog(Path.Combine(
                ApplicationData.Current.LocalFolder.Path,
                QaDiagnosticLog.DirectoryName));
            opened.Record(new QaMessageRecord("log-open",
                $"Stremio QA v{CrashLogWriter.ReadAppVersion()} on {AnalyticsInfo.VersionInfo.DeviceFamily}; " +
                $"pid={Environment.ProcessId}"));
            return opened;
        }
        catch (Exception error)
        {
            Debug.WriteLine(error);
            return null;
        }
    }
}
#endif
