using Gantry.Core.Abstractions;
using Gantry.Core.Model;
using Gantry.Secrets;

namespace Gantry.Engine;

public sealed class GantryEngine(ITargetTransport transport, ISecretResolver secrets, bool skipSecrets = false,
    Func<SecretProviderConfig, SecretProviderValidationError?>? providerValidator = null) : IGantryEngine
{
    private readonly PipelineChecker _checker = new(providerValidator);

    public async Task<CheckResult> CheckAsync(EngineRequest request, CancellationToken cancellationToken = default) =>
        (await CheckTimedAsync(request, cancellationToken).ConfigureAwait(false)).Result;

    public Task<(CheckResult Result, TimeSpan Duration)> CheckTimedAsync(
        EngineRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult(_checker.CheckTimed(request, cancellationToken));

    public async Task<PlanResult> PlanAsync(
        EngineRequest request, IProgress<ExecutionEvent>? events = null, CancellationToken cancellationToken = default)
    {
        var (check, duration) = await CheckTimedAsync(request, cancellationToken).ConfigureAwait(false);
        if (!check.Succeeded)
        {
            ReportRejected(request, events, ExecutionPhase.Plan, check.Diagnostics, duration);
            return new PlanResult([], check.Diagnostics);
        }

        using var run = new PipelineRun(request, transport, secrets, skipSecrets, ExecutionPhase.Plan, events, cancellationToken);
        await run.ExecuteAsync().ConfigureAwait(false);
        return new PlanResult(run.PlannedSteps.ToArray(), [.. check.Diagnostics, .. run.Diagnostics]);
    }

    public async Task<ApplyResult> ApplyAsync(
        EngineRequest request, IProgress<ExecutionEvent>? events = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (skipSecrets)
        {
            Diagnostic[] diagnostics = [new Diagnostic("APPLY_SKIP_SECRETS", DiagnosticSeverity.Error,
                "Apply requires secret resolution.")];
            ReportRejected(request, events, ExecutionPhase.Apply, diagnostics, TimeSpan.Zero);
            return new ApplyResult([], diagnostics);
        }

        var plan = await PlanAsync(request, events, cancellationToken).ConfigureAwait(false);
        if (!plan.Succeeded)
            return new ApplyResult([], plan.Diagnostics);

        using var run = new PipelineRun(request, transport, secrets, false, ExecutionPhase.Apply, events, cancellationToken);
        await run.ExecuteAsync().ConfigureAwait(false);
        return new ApplyResult(run.AppliedSteps.ToArray(), [.. plan.Diagnostics, .. run.Diagnostics]);
    }

    private static void ReportRejected(EngineRequest request, IProgress<ExecutionEvent>? events, ExecutionPhase phase,
        IReadOnlyList<Diagnostic> diagnostics, TimeSpan duration)
    {
        if (events is null)
            return;
        string[] path = [new SecretRedactor().Redact(request.Pipeline.Name)];
        events.Report(new ExecutionEvent(DateTimeOffset.UtcNow, phase, ExecutionEventKind.RunStarted, path));
        foreach (var diagnostic in diagnostics)
            events.Report(new ExecutionEvent(DateTimeOffset.UtcNow, phase, ExecutionEventKind.Diagnostic, path,
                Diagnostic: diagnostic));
        events.Report(new ExecutionEvent(DateTimeOffset.UtcNow, phase, ExecutionEventKind.RunCompleted, path, Duration: duration));
    }
}
