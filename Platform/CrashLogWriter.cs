using System;
using System.Collections.Generic;
using System.Diagnostics;
using Stremio.Diagnostics;
using Stremio.Settings;
using Stremio.Storage;
using Windows.ApplicationModel;
using Windows.Storage;

namespace Stremio;

/// <summary>
/// Writes <see cref="CrashLog"/> entries to LocalState in every build channel.
/// The files can be collected through the Xbox Device Portal.
/// </summary>
internal static class CrashLogWriter
{
    private static readonly object WriteGate = new();
    private static readonly HashSet<string> RecordedUnobservedSignatures = [];

    public static void TryRecord(string source, Exception? exception) =>
        TryRecord(source, exception, CrashLog.FileName);

    /// <summary>
    /// Records an unobserved task fault once per signature and process. They
    /// arrive on the finalizer thread and repeat, e.g. for every HTTP worker
    /// abandoned after a timeout, so each is written only the first time.
    /// </summary>
    public static void TryRecordUnobserved(Exception? exception)
    {
        if (exception is null)
            return;

        try
        {
            lock (WriteGate)
            {
                if (!RecordedUnobservedSignatures.Add(CrashLog.Signature(exception)))
                    return;
            }
        }
        catch (Exception signatureFailure)
        {
            Debug.WriteLine(signatureFailure);
            return;
        }

        TryRecord("unobserved-task", exception, CrashLog.UnobservedTaskFileName);
    }

    private static void TryRecord(string source, Exception? exception, string fileName)
    {
        if (exception is null)
            return;

        try
        {
            string entry = CrashLog.FormatEntry(
                source,
                exception,
                DateTimeOffset.UtcNow,
                ReadAppVersion());
            string folder = ApplicationData.Current.LocalFolder.Path;
            lock (WriteGate)
            {
                AtomicTextFileStore.Write(
                    folder,
                    fileName,
                    CrashLog.Append(
                        AtomicTextFileStore.Read(folder, fileName),
                        entry));
            }
        }
        catch (Exception logFailure)
        {
            // Recording a crash must never raise or replace the original one.
            Debug.WriteLine(logFailure);
        }
#if STREMIO_QA_CHANNEL
        QaDiagnostics.RecordCrash(
            source,
            exception,
            fatal: fileName == CrashLog.FileName);
#endif
    }

    internal static string ReadAppVersion()
    {
        try
        {
            PackageVersion version = Package.Current.Id.Version;
            return StremioVersionInfo.FormatPackageVersion(
                version.Major,
                version.Minor,
                version.Build,
                version.Revision);
        }
        catch (Exception)
        {
            return "unknown";
        }
    }
}
