using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Gantry.Core.Abstractions;
using Gantry.Core.Model;
using Gantry.Secrets;

namespace Gantry.Cli;

internal sealed class ExecutionHistory(ExecutionOptions options, ExecutionPhase phase)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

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

    public async Task WriteAsync(TimeSpan duration)
    {
        var artifact = CreateArtifact(duration);
        if (options.HistoryDirectory is { } directory)
            WriteDirectory(directory, artifact);
        if (options.HistoryJsonl is { } path)
            await ExecutionHistorySinks.AppendAsync(path, artifact);
        await Task.WhenAll(
            ExecutionHistorySinks.PostAsync(options.HistoryHttps, artifact, splunk: false),
            ExecutionHistorySinks.PostAsync(options.HistorySplunk, artifact, splunk: true));
    }

    private void WriteDirectory(string directory, object artifact)
    {
        string? temporary = null;
        try
        {
            var destination = Directory.CreateDirectory(directory).FullName;
            var stamp = _timestamp.ToString("yyyyMMdd'T'HHmmssfffffff'Z'", CultureInfo.InvariantCulture);
            var name = $"{stamp}-{Guid.NewGuid():N}";
            var stagingPath = Path.Combine(destination, $".{name}.tmp");
            using (var stream = new FileStream(stagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                temporary = stagingPath;
                JsonSerializer.Serialize(stream, artifact, JsonOptions);
            }
            File.Move(temporary, Path.Combine(destination, $"{name}.json"), overwrite: false);
            temporary = null;
        }
        catch (Exception exception) when (ExecutionHistorySinks.IsWriteFailure(exception))
        {
            ExecutionHistorySinks.Warn("Gantry could not save execution history.");
        }
        finally
        {
            if (temporary is not null)
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (Exception exception) when (ExecutionHistorySinks.IsWriteFailure(exception))
                {
                    // The prior warning already reports the history failure.
                }
            }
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

    private object CreateArtifact(TimeSpan duration) => new
    {
        schemaVersion = 1,
        timestamp = _timestamp,
        phase = phase == ExecutionPhase.Plan ? "plan" : "apply",
        pipeline = CleanIdentifier(PipelineName),
        environment = CleanIdentifier(EnvironmentName),
        outcome = _outcome,
        exitCode = _exitCode,
        durationMs = duration.TotalMilliseconds,
        errors = _errors,
        warnings = _warnings,
        targets = _resultSteps
            .Concat(_selectedTargets.Select(targetId => new Entry(targetId, IsController: false)))
            // Plan failures have no disposition and therefore do not appear in PlanResult.Steps.
            // When a run is interrupted, the events can also be the only record of completed steps.
            .Concat(_observed.Where(entry => entry.Severity.HasValue || _resultSteps.Length == 0 ||
                (phase == ExecutionPhase.Plan && entry.Outcome == StepKind.Failed)))
            .GroupBy(entry => (entry.TargetId, entry.IsController))
            .OrderBy(group => group.Key.IsController)
            .ThenBy(group => group.Key.TargetId, StringComparer.Ordinal)
            .Select(group => new
            {
                targetId = group.Key.IsController ? null : CleanIdentifier(group.Key.TargetId),
                group.Key.IsController,
                steps = group.Count(entry => entry.Outcome.HasValue),
                changed = group.Count(entry => entry.Outcome == StepKind.Changed),
                unchanged = group.Count(entry => entry.Outcome == StepKind.Unchanged),
                deferred = group.Count(entry => entry.Outcome == StepKind.Deferred),
                skipped = group.Count(entry => entry.Outcome == StepKind.Skipped),
                failed = group.Count(entry => entry.Outcome == StepKind.Failed),
                recovered = group.Count(entry => entry.Outcome == StepKind.Recovered),
                errors = group.Count(entry => entry.Severity == DiagnosticSeverity.Error),
                warnings = group.Count(entry => entry.Severity == DiagnosticSeverity.Warning)
            }).ToArray()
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
