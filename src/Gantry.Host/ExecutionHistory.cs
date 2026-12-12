using System.Collections.Concurrent;
using Gantry.Core.Abstractions;
using Gantry.Core.Model;
using Gantry.Host;
using Gantry.Secrets;

namespace Gantry.Cli;

internal sealed class ExecutionHistory(ExecutionPhase phase, IReadOnlyList<Func<ExecutionHistoryRecord, Task>> loggers)
{
    private readonly DateTimeOffset _timestamp = DateTimeOffset.UtcNow;
    private readonly ConcurrentQueue<Entry> _observed = new();
    private readonly SecretRedactor _redactor = new();
    private Entry[] _resultSteps = [];
    private IReadOnlyList<string> _selectedTargets = [];
    private string _outcome = "failed";
    private int _exitCode = 1;
    private int _errors;
    private int _warnings;

    public string? PipelineName { get; set; }
    public string? EnvironmentName { get; set; }

    public void Observe(ExecutionEvent value)
    {
        if (value.TargetId is not { } targetId)
            return;

        if (value.Kind == ExecutionEventKind.Diagnostic && value.Diagnostic is { } diagnostic)
            _observed.Enqueue(new Entry(targetId, value.IsController, Severity: diagnostic.Severity));
        if (value.Kind == ExecutionEventKind.StepCompleted && value.Phase == phase &&
            (Classify(value.Disposition) ?? Classify(value.Outcome)) is { } step)
            _observed.Enqueue(new Entry(targetId, value.IsController, step));
    }

    public void Complete(PlanResult result)
    {
        _resultSteps = result.Steps.Select(step =>
            new Entry(step.TargetId, step.IsController, Classify(step.Disposition))).ToArray();
        _selectedTargets = result.TargetIds;
        Complete(result.Succeeded, result.Diagnostics);
    }

    public void Complete(ApplyResult result)
    {
        _resultSteps = result.Steps.Select(step =>
            new Entry(step.TargetId, step.IsController, Classify(step.Outcome))).ToArray();
        Complete(result.Succeeded, result.Diagnostics);
    }

    public void MarkCancelled()
    {
        _outcome = "cancelled";
        _exitCode = 130;
    }

    public Task WriteAsync(TimeSpan duration)
    {
        var artifact = CreateArtifact(duration);
        return Task.WhenAll(loggers.Select(logger => WriteAsync(logger, artifact)));
    }

    private static async Task WriteAsync(Func<ExecutionHistoryRecord, Task> logger, ExecutionHistoryRecord artifact)
    {
        try
        {
            await logger(artifact);
        }
        catch (Exception)
        {
            ExecutionHistorySinks.Warn("A Gantry execution history logger failed.");
        }
    }

    private void Complete(bool succeeded, IReadOnlyList<Diagnostic> diagnostics)
    {
        _errors = diagnostics.Count(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        _warnings = diagnostics.Count(diagnostic => diagnostic.Severity == DiagnosticSeverity.Warning);
        _exitCode = succeeded ? 0 : 1;
        _outcome = succeeded ? "succeeded"
            : diagnostics.Any(diagnostic => diagnostic.Code == "APPLY_DECLINED") ? "declined"
            : "failed";
    }

    private ExecutionHistoryRecord CreateArtifact(TimeSpan duration) => new(phase == ExecutionPhase.Plan ? "plan" : "apply", _outcome)
    {
        Timestamp = _timestamp,
        Pipeline = CleanIdentifier(PipelineName),
        Environment = CleanIdentifier(EnvironmentName),
        ExitCode = _exitCode,
        DurationMs = duration.TotalMilliseconds,
        Errors = _errors,
        Warnings = _warnings,
        Targets = Array.AsReadOnly(_resultSteps
            .Concat(_selectedTargets.Select(targetId => new Entry(targetId, IsController: false)))
            // Plan failures have no disposition and therefore do not appear in PlanResult.Steps.
            // When a run is interrupted, the events can also be the only record of completed steps.
            .Concat(_observed.Where(entry => entry.Severity.HasValue || _resultSteps.Length == 0 ||
                (phase == ExecutionPhase.Plan && entry.Outcome == StepKind.Failed)))
            .GroupBy(entry => (entry.TargetId, entry.IsController))
            .OrderBy(group => group.Key.IsController)
            .ThenBy(group => group.Key.TargetId, StringComparer.Ordinal)
            .Select(group => new ExecutionHistoryTarget
            {
                TargetId = group.Key.IsController ? null : CleanIdentifier(group.Key.TargetId),
                IsController = group.Key.IsController,
                Steps = group.Count(entry => entry.Outcome.HasValue),
                Changed = group.Count(entry => entry.Outcome == StepKind.Changed),
                Unchanged = group.Count(entry => entry.Outcome == StepKind.Unchanged),
                Deferred = group.Count(entry => entry.Outcome == StepKind.Deferred),
                Skipped = group.Count(entry => entry.Outcome == StepKind.Skipped),
                Failed = group.Count(entry => entry.Outcome == StepKind.Failed),
                Recovered = group.Count(entry => entry.Outcome == StepKind.Recovered),
                Errors = group.Count(entry => entry.Severity == DiagnosticSeverity.Error),
                Warnings = group.Count(entry => entry.Severity == DiagnosticSeverity.Warning)
            }).ToArray())
    };

    private string? CleanIdentifier(string? value) => value switch
    {
        null => null,
        { Length: > 0 and <= 128 } when
            value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-') &&
            _redactor.Redact(value) == value => value,
        _ => "[redacted]"
    };

    private static StepKind? Classify(PlanDisposition? disposition) => disposition switch
    {
        PlanDisposition.NoChange => StepKind.Unchanged,
        PlanDisposition.Change => StepKind.Changed,
        PlanDisposition.Deferred => StepKind.Deferred,
        PlanDisposition.Skipped => StepKind.Skipped,
        _ => null
    };

    private static StepKind? Classify(StepOutcome? outcome) => outcome switch
    {
        StepOutcome.Unchanged => StepKind.Unchanged,
        StepOutcome.Changed => StepKind.Changed,
        StepOutcome.Skipped => StepKind.Skipped,
        StepOutcome.Failed => StepKind.Failed,
        StepOutcome.Recovered => StepKind.Recovered,
        _ => null
    };

    private enum StepKind
    {
        Changed,
        Unchanged,
        Deferred,
        Skipped,
        Failed,
        Recovered
    }

    private readonly record struct Entry(
        string TargetId, bool IsController, StepKind? Outcome = null, DiagnosticSeverity? Severity = null);
}
