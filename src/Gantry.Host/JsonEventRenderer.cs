using System.Text.Json;
using System.Text.Json.Serialization;
using Gantry.Core.Abstractions;
using Gantry.Core.Model;
using Gantry.Engine;

namespace Gantry.Host;

public sealed class JsonEventRenderer(TextWriter output) : IProgress<ExecutionEvent>
{
    public const int SchemaVersion = 1;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly object _sync = new();

    internal ResolvedEnvironment? EnvironmentResolution { get; set; }

    public void Report(ExecutionEvent value) => Write(new
    {
        SchemaVersion,
        type = "event",
        value.Timestamp,
        value.Phase,
        value.Kind,
        value.Path,
        value.TargetId,
        isController = value.IsController ? true : (bool?)null,
        value.Outcome,
        durationMs = value.Duration?.TotalMilliseconds,
        value.Diagnostic,
        value.Disposition,
        value.Summary,
        value.Diff,
        value.ReconcileKind,
        value.ReconcileDetails,
        value.Changed
    });

    public void Render(CheckResult result, TimeSpan elapsed) => Render(result, elapsed, explain: false);

    public void Render(CheckResult result, TimeSpan elapsed, bool explain) =>
        Summary("check", result.Succeeded, result.Diagnostics, elapsed, provenance: explain ? result.Provenance : null);

    internal void RenderCheckAll(IReadOnlyList<CheckAllEntry> entries, TimeSpan elapsed) => Write(new
    {
        SchemaVersion,
        type = "summary",
        phase = "check",
        succeeded = entries.All(entry => entry.Result.Succeeded),
        durationMs = elapsed.TotalMilliseconds,
        results = entries.Select(entry => new
        {
            entry.Pipeline,
            entry.Environment,
            entry.Result.Succeeded,
            entry.Result.Diagnostics
        })
    });

    public void Render(PlanResult result, TimeSpan elapsed) =>
        Summary("plan", result.Succeeded, result.Diagnostics, elapsed, result.Steps);

    public void Render(ApplyResult result, TimeSpan elapsed) => Summary("apply",
        result.Succeeded, result.Diagnostics, elapsed,
        result.Steps.Select(step => new
        {
            step.TargetId,
            isController = step.IsController ? true : (bool?)null,
            step.Path,
            step.Outcome,
            durationMs = step.Duration.TotalMilliseconds,
            step.Summary,
            step.ReconcileKind,
            step.Changed
        }));

    public void Render(SolutionManifest solution, IReadOnlyList<string> pipelines) =>
        Render(SolutionListing.Create(solution, pipelines.Select(name => (name, (string?)null))));

    internal void Render(SolutionListing listing) => Write(new
    {
        SchemaVersion,
        type = "summary",
        phase = "list",
        succeeded = true,
        solution = listing.Solution.Name,
        environments = listing.Solution.Environments.Select(environment => environment.Name),
        listing.Pipelines,
        listing.Projects,
        listing.UnassignedPipelines
    });

    internal void Render(PipelineInspection inspection, IReadOnlyList<Diagnostic> diagnostics, TimeSpan elapsed) =>
        RenderShow(inspection, diagnostics, elapsed);

    internal void RenderShowFailure(IReadOnlyList<Diagnostic> diagnostics, TimeSpan elapsed) =>
        RenderShow(null, diagnostics, elapsed);

    private void RenderShow(PipelineInspection? inspection, IReadOnlyList<Diagnostic> diagnostics, TimeSpan elapsed) =>
        Write(new
        {
            SchemaVersion,
            type = "summary",
            phase = "show",
            succeeded = inspection is not null,
            environment = EnvironmentResolution?.Environment.Name,
            environmentResolution = EnvironmentResolution?.Reason,
            protectedEnvironment = EnvironmentResolution?.Environment.Protected,
            durationMs = elapsed.TotalMilliseconds,
            diagnostics,
            pipeline = inspection?.Pipeline,
            targets = inspection?.Targets,
            tree = inspection?.Tree
        });

    internal void RenderFailure(string phase, Diagnostic diagnostic, TimeSpan elapsed) =>
        Summary(phase, false, [diagnostic], elapsed);

    private void Summary(string phase, bool succeeded, IReadOnlyList<Diagnostic> diagnostics, TimeSpan elapsed,
        object? steps = null, IReadOnlyList<ResolvedValueInfo>? provenance = null) =>
        Write(new
        {
            SchemaVersion,
            type = "summary",
            phase,
            succeeded,
            environment = EnvironmentResolution?.Environment.Name,
            environmentResolution = EnvironmentResolution?.Reason,
            durationMs = elapsed.TotalMilliseconds,
            diagnostics,
            steps,
            provenance
        });

    private void Write<T>(T value)
    {
        lock (_sync)
        {
            var line = JsonSerializer.Serialize(value, Options);
            // Escape the legacy Actions command prefix without changing the decoded JSON value.
            if (string.Equals(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"), "true", StringComparison.OrdinalIgnoreCase))
                line = line.Replace("##[", "##\\u005B", StringComparison.Ordinal);
            output.WriteLine(line);
            output.Flush();
        }
    }
}
