using Gantry.Core.Ir;
using Gantry.Core.Model;

namespace Gantry.Core.Abstractions;

public interface IGantryEngine
{
    /// <summary>Performs local validation without opening a target connection or resolving secrets.</summary>
    Task<CheckResult> CheckAsync(EngineRequest request, CancellationToken cancellationToken = default);

    /// <summary>Runs read-only probes and describes proposed or deferred mutations.</summary>
    Task<PlanResult> PlanAsync(
        EngineRequest request,
        IProgress<ExecutionEvent>? events = null,
        CancellationToken cancellationToken = default);

    /// <summary>Validates and executes against current target state.</summary>
    Task<ApplyResult> ApplyAsync(
        EngineRequest request,
        IProgress<ExecutionEvent>? events = null,
        CancellationToken cancellationToken = default);
}

public sealed record EngineRequest(Pipeline Pipeline, EnvironmentConfig Environment);

public sealed record CheckResult(IReadOnlyList<Diagnostic> Diagnostics)
{
    public bool Succeeded => Diagnostics.All(diagnostic => diagnostic.Severity != DiagnosticSeverity.Error);
}

public sealed record PlanResult(IReadOnlyList<PlannedStep> Steps, IReadOnlyList<Diagnostic> Diagnostics)
{
    public bool Succeeded => Diagnostics.All(diagnostic => diagnostic.Severity != DiagnosticSeverity.Error);
}

public sealed record ApplyResult(IReadOnlyList<AppliedStep> Steps, IReadOnlyList<Diagnostic> Diagnostics)
{
    public bool Succeeded => Diagnostics.All(diagnostic => diagnostic.Severity != DiagnosticSeverity.Error);
}

public enum PlanDisposition
{
    NoChange,
    Change,
    Deferred,
    Skipped
}

public enum StepOutcome
{
    Unchanged,
    Changed,
    Skipped,
    Failed,
    Recovered
}

/// <summary>Contains sanitized display text only.</summary>
public sealed record PlannedStep(string TargetId, IReadOnlyList<string> Path, PlanDisposition Disposition, string? Summary = null);

/// <summary>Contains sanitized display text only.</summary>
public sealed record AppliedStep(string TargetId, IReadOnlyList<string> Path, StepOutcome Outcome, TimeSpan Duration);

public enum ExecutionPhase
{
    Check,
    Plan,
    Apply
}

public enum ExecutionEventKind
{
    RunStarted,
    RunCompleted,
    ScopeStarted,
    ScopeCompleted,
    StepStarted,
    StepCompleted,
    Diagnostic
}

/// <summary>A record for live rendering or one NDJSON line. Omit raw command output and secret material.</summary>
public sealed record ExecutionEvent(
    DateTimeOffset Timestamp,
    ExecutionPhase Phase,
    ExecutionEventKind Kind,
    IReadOnlyList<string> Path,
    string? TargetId = null,
    StepOutcome? Outcome = null,
    TimeSpan? Duration = null,
    Diagnostic? Diagnostic = null,
    PlanDisposition? Disposition = null);
