using System;
using System.Text.Json;

namespace Stremio.Diagnostics;

/// <summary>
/// The memory figures the Xbox judges an app by, captured on the calling
/// thread. <see cref="UsageBytes"/>/<see cref="LimitBytes"/>/<see cref="Level"/>
/// are <c>Windows.System.MemoryManager</c>'s; the reports and GC numbers show
/// whether commit or the working set is what crosses the limit. A report
/// field is null when its API failed.
/// </summary>
public sealed record QaMemorySample(
    ulong UsageBytes,
    ulong LimitBytes,
    string Level,
    ulong? PrivateCommitBytes,
    ulong? PeakPrivateCommitBytes,
    ulong? TotalCommitBytes,
    ulong? PrivateWorkingSetBytes,
    ulong? TotalWorkingSetBytes,
    long ManagedHeapBytes,
    long GcCommittedBytes);

/// <summary>
/// One app lifecycle step (launch, background, suspend, resume, engine
/// start) with an optional memory sample. Kind <c>lifecycle</c>; never
/// throttled, since it carries no caller.
/// </summary>
public sealed class QaLifecycleRecord(string stage, QaMemorySample? memory = null)
    : QaDiagnosticRecord("lifecycle")
{
    public string Stage { get; } = stage ?? "";

    public QaMemorySample? Memory { get; } = memory;

    /// <summary>Free text such as activation kind or window state; redacted when written.</summary>
    public string? Detail { get; init; }

    public double? ElapsedMilliseconds { get; init; }

    /// <summary>Time left until <c>SuspendingOperation.Deadline</c> when the record was captured.</summary>
    public double? DeadlineMilliseconds { get; init; }

    /// <summary>The cleanup wait budget derived from the deadline.</summary>
    public double? BudgetMilliseconds { get; init; }

    public bool? TimedOut { get; init; }

    public ulong? OldLimitBytes { get; init; }

    public ulong? NewLimitBytes { get; init; }

    public override void WriteFields(Utf8JsonWriter json, string redactionSalt)
    {
        json.WriteString("stage", Stage);
        if (Detail is not null)
            json.WriteString("detail", QaDiagnosticRedaction.RedactText(Detail, redactionSalt));
        WriteMilliseconds(json, "elapsedMs", ElapsedMilliseconds);
        WriteMilliseconds(json, "deadlineMs", DeadlineMilliseconds);
        WriteMilliseconds(json, "budgetMs", BudgetMilliseconds);
        if (TimedOut is { } timedOut)
            json.WriteBoolean("timedOut", timedOut);
        WriteBytes(json, "oldLimitBytes", OldLimitBytes);
        WriteBytes(json, "newLimitBytes", NewLimitBytes);
        if (Memory is not { } memory)
            return;

        json.WriteStartObject("memory");
        json.WriteNumber("usageBytes", memory.UsageBytes);
        json.WriteNumber("limitBytes", memory.LimitBytes);
        json.WriteString("level", memory.Level);
        json.WriteBoolean("overLimit", memory.UsageBytes >= memory.LimitBytes);
        WriteBytes(json, "privateCommitBytes", memory.PrivateCommitBytes);
        WriteBytes(json, "peakPrivateCommitBytes", memory.PeakPrivateCommitBytes);
        WriteBytes(json, "totalCommitBytes", memory.TotalCommitBytes);
        WriteBytes(json, "privateWorkingSetBytes", memory.PrivateWorkingSetBytes);
        WriteBytes(json, "totalWorkingSetBytes", memory.TotalWorkingSetBytes);
        json.WriteNumber("managedHeapBytes", memory.ManagedHeapBytes);
        json.WriteNumber("gcCommittedBytes", memory.GcCommittedBytes);
        json.WriteEndObject();
    }

    private static void WriteMilliseconds(Utf8JsonWriter json, string name, double? value)
    {
        if (value is { } milliseconds)
            json.WriteNumber(name, Math.Round(milliseconds, 1, MidpointRounding.AwayFromZero));
    }

    private static void WriteBytes(Utf8JsonWriter json, string name, ulong? value)
    {
        if (value is { } bytes)
            json.WriteNumber(name, bytes);
    }
}
