using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Stremio.Diagnostics;

/// <summary>
/// Bounded crash history kept in the app's LocalState for support. Entries
/// record exception types, HRESULTs and stack frames only: exception messages
/// can carry stream URLs and addon credentials, so they are never written.
/// </summary>
public static class CrashLog
{
    public const string FileName = "crash-log.v1.txt";
    /// <summary>
    /// Unobserved task faults do not end the app, so they are kept apart and
    /// cannot push real crashes out of <see cref="FileName"/>.
    /// </summary>
    public const string UnobservedTaskFileName = "unobserved-tasks.v1.txt";
    public const int MaximumEntries = 20;
    public const int MaximumEntryLength = 8 * 1024;
    private const int MaximumExceptions = 4;
    private const string EntrySeparator = "\n---\n";

    public static string FormatEntry(
        string source,
        Exception exception,
        DateTimeOffset timestamp,
        string appVersion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentNullException.ThrowIfNull(exception);

        var entry = new StringBuilder();
        entry.Append(timestamp.UtcDateTime.ToString("O", CultureInfo.InvariantCulture))
            .Append(' ').Append(source)
            .Append(" v").Append(appVersion)
            .Append('\n');

        // Breadth-first, so every fault inside an AggregateException (for
        // example from Task.WhenAll) is recorded, not only the first.
        var pending = new Queue<Exception>();
        pending.Enqueue(exception);
        for (int count = 0; pending.Count > 0 && count < MaximumExceptions; count++)
        {
            Exception current = pending.Dequeue();
            entry.Append(count == 0 ? "exception: " : "inner: ")
                .Append(current.GetType().FullName)
                .Append(" hr=0x")
                .Append(current.HResult.ToString("X8", CultureInfo.InvariantCulture))
                .Append('\n');
            string? stackTrace = current.StackTrace;
            if (!string.IsNullOrWhiteSpace(stackTrace))
                entry.Append(stackTrace.TrimEnd()).Append('\n');
            if (current is AggregateException aggregate)
            {
                foreach (Exception inner in aggregate.InnerExceptions)
                    pending.Enqueue(inner);
            }
            else if (current.InnerException is { } inner)
            {
                pending.Enqueue(inner);
            }
        }

        string text = entry.ToString().TrimEnd();
        return text.Length > MaximumEntryLength
            ? text[..MaximumEntryLength]
            : text;
    }

    public static string Append(string? existing, string entry)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entry);
        IEnumerable<string> entries = Split(existing).Append(entry);
        return string.Join(EntrySeparator, entries.TakeLast(MaximumEntries));
    }

    /// <summary>
    /// Identifies a repeated fault: the first non-aggregate exception's type
    /// and its top stack frame.
    /// </summary>
    public static string Signature(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        Exception root = exception;
        while (root is AggregateException { InnerExceptions.Count: > 0 } aggregate)
            root = aggregate.InnerExceptions[0];
        string frame = root.StackTrace?.Split('\n', 2)[0].Trim() ?? "";
        return $"{root.GetType().FullName}|{frame}";
    }

    public static IReadOnlyList<string> Split(string? stored) =>
        string.IsNullOrWhiteSpace(stored)
            ? []
            : stored.Replace("\r\n", "\n", StringComparison.Ordinal)
                .Split(EntrySeparator, StringSplitOptions.RemoveEmptyEntries)
                .Select(entry => entry.Trim())
                .Where(entry => entry.Length > 0)
                .ToArray();
}
