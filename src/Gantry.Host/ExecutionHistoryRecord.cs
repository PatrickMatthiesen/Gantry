namespace Gantry.Host;

/// <summary>A sanitized summary of one plan or apply execution.</summary>
public sealed class ExecutionHistoryRecord
{
    internal ExecutionHistoryRecord(string phase, string outcome)
    {
        Phase = phase;
        Outcome = outcome;
    }

    public int SchemaVersion => 1;
    public DateTimeOffset Timestamp { get; internal init; }
    public string Phase { get; }
    public string? Pipeline { get; internal init; }
    public string? Environment { get; internal init; }
    public string Outcome { get; }
    public int ExitCode { get; internal init; }
    public double DurationMs { get; internal init; }
    public int Errors { get; internal init; }
    public int Warnings { get; internal init; }
    public IReadOnlyList<ExecutionHistoryTarget> Targets { get; internal init; } = [];
}

/// <summary>Step and diagnostic counts for a target or the controller in an execution history record.</summary>
public sealed class ExecutionHistoryTarget
{
    internal ExecutionHistoryTarget() { }

    public string? TargetId { get; internal init; }
    public bool IsController { get; internal init; }
    public int Steps { get; internal init; }
    public int Changed { get; internal init; }
    public int Unchanged { get; internal init; }
    public int Deferred { get; internal init; }
    public int Skipped { get; internal init; }
    public int Failed { get; internal init; }
    public int Recovered { get; internal init; }
    public int Errors { get; internal init; }
    public int Warnings { get; internal init; }
}
