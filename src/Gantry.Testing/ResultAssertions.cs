using Gantry.Core.Abstractions;
using Gantry.Core.Model;

namespace Gantry.Testing;

/// <summary>Assertion helpers that require no test framework.</summary>
public static class ResultAssertions
{
    public static PlanResult AssertSucceeded(this PlanResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (!result.Succeeded)
            throw Failure("Plan", result.Diagnostics);
        return result;
    }

    public static ApplyResult AssertSucceeded(this ApplyResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (!result.Succeeded)
            throw Failure("Apply", result.Diagnostics);
        return result;
    }

    public static PlanResult AssertChanged(this PlanResult result, string targetId, string stepName) =>
        result.AssertStep(targetId, stepName, PlanDisposition.Change);

    public static ApplyResult AssertChanged(this ApplyResult result, string targetId, string stepName) =>
        result.AssertStep(targetId, stepName, StepOutcome.Changed);

    /// <summary>Matches one step by exact target ID and final path segment. Duplicate matches are an error.</summary>
    public static PlanResult AssertStep(this PlanResult result, string targetId, string stepName, PlanDisposition expected)
    {
        ArgumentNullException.ThrowIfNull(result);
        AssertStep(result.Steps.Select(step => (step.TargetId, step.Path, step.Disposition)), targetId, stepName, expected);
        return result;
    }

    /// <summary>Matches one step by exact target ID and final path segment. Duplicate matches are an error.</summary>
    public static ApplyResult AssertStep(this ApplyResult result, string targetId, string stepName, StepOutcome expected)
    {
        ArgumentNullException.ThrowIfNull(result);
        AssertStep(result.Steps.Select(step => (step.TargetId, step.Path, step.Outcome)), targetId, stepName, expected);
        return result;
    }

    /// <summary>Requires the reconcile kind and planned change state (null when pending).</summary>
    public static PlanResult AssertReconcile(this PlanResult result, string targetId, string stepName,
        string kind, bool? changed)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        AssertStep(result.Steps.Select(step => (step.TargetId, step.Path, (step.ReconcileKind, step.Changed))),
            targetId, stepName, ((string?)kind, changed));
        return result;
    }

    /// <summary>Requires the reconcile kind and applied change state.</summary>
    public static ApplyResult AssertReconcile(this ApplyResult result, string targetId, string stepName,
        string kind, bool? changed)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        AssertStep(result.Steps.Select(step => (step.TargetId, step.Path, (step.ReconcileKind, step.Changed))),
            targetId, stepName, ((string?)kind, changed));
        return result;
    }

    private static void AssertStep<T>(IEnumerable<(string TargetId, IReadOnlyList<string> Path, T Outcome)> steps,
        string targetId, string stepName, T expected)
    {
        var matches = steps.Where(step => step.TargetId == targetId && step.Path.Count > 0 && step.Path[^1] == stepName)
            .ToArray();
        if (matches.Length != 1)
            throw new InvalidOperationException(
                $"Expected a unique step named '{stepName}' on target '{targetId}', but found {matches.Length}.");
        var actual = matches[0].Outcome;
        if (!EqualityComparer<T>.Default.Equals(actual, expected))
            throw new InvalidOperationException(
                $"Expected step '{stepName}' on target '{targetId}' to have outcome {expected}, but it was {actual}.");
    }

    private static InvalidOperationException Failure(string phase, IReadOnlyList<Diagnostic> diagnostics)
    {
        var errors = diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}").Distinct();
        return new InvalidOperationException($"{phase} failed.{Environment.NewLine}{string.Join(Environment.NewLine, errors)}");
    }
}
