using System.Collections.Concurrent;
using Gantry.Core.Abstractions;
using Gantry.Core.Model;
using Gantry.Secrets;

namespace Gantry.Engine;

public sealed class GantryEngine(ITargetTransport transport, ISecretResolver secrets, bool skipSecrets = false,
    Func<SecretProviderConfig, SecretProviderValidationError?>? providerValidator = null) : IGantryEngine
{
    private readonly PipelineChecker _checker = new(providerValidator);

    public bool SupportsApplyApproval => true;

    public async Task<CheckResult> CheckAsync(EngineRequest request, CancellationToken cancellationToken = default) =>
        (await CheckTimedAsync(request, cancellationToken).ConfigureAwait(false)).Result;

    public Task<(CheckResult Result, TimeSpan Duration)> CheckTimedAsync(
        EngineRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult(_checker.CheckTimed(request, cancellationToken));

    public Task<PlanResult> PlanAsync(
        EngineRequest request, IProgress<ExecutionEvent>? events = null, CancellationToken cancellationToken = default) =>
        PlanCoreAsync(request, events, cancellationToken, new ReconcileSelections(), null);

    private async Task<PlanResult> PlanCoreAsync(EngineRequest request, IProgress<ExecutionEvent>? events,
        CancellationToken cancellationToken, ReconcileSelections reconciles, PreflightConnections? connections)
    {
        var (check, duration) = _checker.CheckTimed(request, reconciles, cancellationToken);
        if (!check.Succeeded)
        {
            ReportRejected(request, events, ExecutionPhase.Plan, check.Diagnostics, duration);
            return new PlanResult([], check.Diagnostics);
        }

        using var run = new PipelineRun(request, transport, secrets, skipSecrets, ExecutionPhase.Plan, events, cancellationToken,
            reconciles, connections is null ? null : connections.OpenPreflightSessionAsync);
        await run.ExecuteAsync().ConfigureAwait(false);
        // A recovered preflight failure can produce a warning and still allow apply.
        if (connections is not null && run.Diagnostics.Count != 0)
            await connections.DisposeAsync().ConfigureAwait(false);
        return new PlanResult(run.PlannedSteps.ToArray(), [.. check.Diagnostics, .. run.Diagnostics])
        {
            TargetIds = run.TargetIds
        };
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

        await using var connections = request.ApproveApplyAsync is null && transport is IPreflightTargetTransport reusable
            ? new PreflightConnections(reusable)
            : null;
        var reconciles = new ReconcileSelections();
        var plan = await PlanCoreAsync(request, events, cancellationToken, reconciles, connections).ConfigureAwait(false);
        if (!plan.Succeeded)
            return new ApplyResult([], plan.Diagnostics);

        if (request.ApproveApplyAsync is { } approve)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var approved = await approve(plan, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!approved)
            {
                var declined = new Diagnostic("APPLY_DECLINED", DiagnosticSeverity.Error, "Apply was declined.");
                ReportRejected(request, events, ExecutionPhase.Apply, [declined], TimeSpan.Zero);
                return new ApplyResult([], [.. plan.Diagnostics, declined]);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var run = new PipelineRun(request, transport, secrets, false, ExecutionPhase.Apply, events, cancellationToken,
            reconciles, connections is null ? null : connections.OpenApplySessionAsync);
        await run.ExecuteAsync().ConfigureAwait(false);
        return new ApplyResult(run.AppliedSteps.ToArray(), [.. plan.Diagnostics, .. run.Diagnostics]);
    }

    private sealed class PreflightConnections(IPreflightTargetTransport transport) : IAsyncDisposable
    {
        private readonly ConcurrentDictionary<string, IAsyncDisposable> _connections = new(StringComparer.Ordinal);

        public async ValueTask<ITargetSession> OpenPreflightSessionAsync(TargetHost target, CancellationToken cancellationToken)
        {
            var opened = await transport.OpenPreflightSessionAsync(target, cancellationToken).ConfigureAwait(false);
            if (opened.Connection is { } connection && !_connections.TryAdd(target.Id, connection))
                await connection.DisposeAsync().ConfigureAwait(false);
            return opened.Session;
        }

        public async ValueTask<ITargetSession> OpenApplySessionAsync(TargetHost target, CancellationToken cancellationToken)
        {
            if (!_connections.TryRemove(target.Id, out var connection))
                return await transport.OpenSessionAsync(target, cancellationToken).ConfigureAwait(false);

            await using var handoff = connection;
            return await transport.OpenApplySessionAsync(target, connection, cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            var connections = _connections.Values;
            _connections.Clear();
            await Task.WhenAll(connections.Select(async connection => await connection.DisposeAsync().ConfigureAwait(false)))
                .ConfigureAwait(false);
        }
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
