using System.Text.Json;
using System.Text.Json.Serialization;
using Gantry.Core.Ir;
using Gantry.Core.Model;

namespace Gantry.Core.Abstractions;

public interface IGantryEngine
{
    /// <summary>Indicates that <see cref="ApplyAsync"/> honors <see cref="EngineRequest.ApproveApplyAsync"/>.</summary>
    bool SupportsApplyApproval => false;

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

public sealed record EngineRequest(Pipeline Pipeline, EnvironmentConfig Environment)
{
    /// <summary>Restricts targets by a case-insensitive glob on target ID or address.</summary>
    public string? TargetFilter { get; init; }

    /// <summary>Limits concurrent startup and elevated session connection setup. Zero allows unlimited concurrency.
    /// Null uses GANTRY_MAX_CONNECTIONS or the default of 100.</summary>
    public int? MaxConnections
    {
        get;
        init
        {
            if (value is < 0)
                throw new ArgumentOutOfRangeException(nameof(MaxConnections), value, "The connection limit cannot be negative.");
            field = value;
        }
    }

    /// <summary>Optional approval of the successful preflight plan. An engine that supports approval must
    /// await this callback once before starting apply. A false result or cancellation must end apply without writes.</summary>
    [JsonIgnore]
    public Func<PlanResult, CancellationToken, ValueTask<bool>>? ApproveApplyAsync { get; init; }

    /// <summary>Masks all input and target variable values in check and inspection output.</summary>
    public bool RedactConfigurationValues { get; init; }
}

public sealed record CheckResult(IReadOnlyList<Diagnostic> Diagnostics)
{
    public IReadOnlyList<ResolvedValueInfo> Provenance { get; init; } = [];
    public bool Succeeded => Diagnostics.All(diagnostic => diagnostic.Severity != DiagnosticSeverity.Error);
}

/// <summary>Contains sanitized display text only. Use FromValue to convert a raw configuration value.</summary>
public sealed record ResolvedValueInfo(string Key, string Scope, string DisplayValue, ConfigOrigin Origin)
{
    private const string Redacted = "[redacted]";
    private static readonly JsonSerializerOptions DisplayOptions = new()
    {
        Converters = { new SecretDisplayConverter() }
    };

    /// <summary>Formats a manifest value and redacts secret references, including references in collections.</summary>
    public static ResolvedValueInfo FromValue(string key, string scope, object? value, ConfigOrigin origin) =>
        new(key, scope, value switch
        {
            string text => text,
            SecretRef => Redacted,
            _ => JsonSerializer.Serialize(value, DisplayOptions)
        }, origin);

    private sealed class SecretDisplayConverter : JsonConverter<SecretRef>
    {
        public override SecretRef Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, SecretRef value, JsonSerializerOptions options) =>
            writer.WriteStringValue(Redacted);
    }
}

public sealed record PlanResult(IReadOnlyList<PlannedStep> Steps, IReadOnlyList<Diagnostic> Diagnostics)
{
    /// <summary>Sanitized IDs of the selected targets, including targets with no recorded steps.</summary>
    public IReadOnlyList<string> TargetIds { get; init; } = [];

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
public sealed record PlannedStep(string TargetId, IReadOnlyList<string> Path, PlanDisposition Disposition, string? Summary = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsController { get; init; }

    /// <summary>Sanitized, bounded file content diff for a definite plan change.</summary>
    public string? Diff { get; init; }
    public string? ReconcileKind { get; init; }
    /// <summary>Sanitized static display text supplied by the reconcile operation for the plan.</summary>
    public string? ReconcileDetails { get; init; }
    public bool? Changed => ReconcileKind is null ? null : Disposition switch
    {
        PlanDisposition.Change => true,
        PlanDisposition.NoChange => false,
        _ => null
    };
}

/// <summary>Contains sanitized display text only.</summary>
public sealed record AppliedStep(string TargetId, IReadOnlyList<string> Path, StepOutcome Outcome, TimeSpan Duration)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsController { get; init; }

    public string? Summary { get; init; }
    public string? ReconcileKind { get; init; }
    public bool? Changed => ReconcileKind is null ? null : Outcome switch
    {
        StepOutcome.Changed => true,
        StepOutcome.Unchanged => false,
        _ => null
    };
}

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
    PlanDisposition? Disposition = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsController { get; init; }

    public string? Summary { get; init; }

    /// <summary>Sanitized, bounded file content diff for a definite plan change.</summary>
    public string? Diff { get; init; }
    public string? ReconcileKind { get; init; }
    /// <summary>Sanitized static display text supplied by the reconcile operation for the plan.</summary>
    public string? ReconcileDetails { get; init; }
    public bool? Changed => ReconcileKind is null ? null : (Disposition, Outcome) switch
    {
        (PlanDisposition.Change, _) or (_, StepOutcome.Changed) => true,
        (PlanDisposition.NoChange, _) or (_, StepOutcome.Unchanged) => false,
        _ => null
    };
}
