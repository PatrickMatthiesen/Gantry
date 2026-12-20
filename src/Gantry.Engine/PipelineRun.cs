using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Secrets;

namespace Gantry.Engine;

internal sealed partial class PipelineRun(
    EngineRequest request,
    ITargetTransport transport,
    ISecretResolver secrets,
    bool skipSecrets,
    ExecutionPhase phase,
    IProgress<ExecutionEvent>? events,
    CancellationToken cancellationToken,
    ReconcileSelections reconciles,
    Func<TargetHost, CancellationToken, ValueTask<ITargetSession>>? openInitialSession = null) : IDisposable
{
    private readonly ConcurrentDictionary<string, HostContext> _connected = new(StringComparer.Ordinal);
    private readonly TargetSelection _selection = new(request);
    private readonly SecretDriftDetector _drift = new();
    private readonly SecretRedactor _redactor = new();
    private readonly ConcurrentQueue<(SecretLease Lease, IDisposable Registration)> _activeSecrets = new();
    private readonly ConcurrentQueue<string> _unavailableCleanupTargets = new();
    private readonly ControllerValues _controller = new();
    private readonly bool _suppressSummaries = HasRedactedControllerValue(request.Pipeline.Body);
    private readonly int? _connectionLimit = ConnectionLimit(request.MaxConnections);
    private TargetHost[] _targets = [];
    private bool Planning => phase == ExecutionPhase.Plan;

    public IReadOnlyList<string> TargetIds => _targets.Select(target => _redactor.Redact(target.Id)).ToArray();
    public ConcurrentQueue<PlannedStep> PlannedSteps { get; } = new();
    public ConcurrentQueue<AppliedStep> AppliedSteps { get; } = new();
    public List<Diagnostic> Diagnostics { get; } = [];

    public async Task ExecuteAsync()
    {
        var started = Stopwatch.GetTimestamp();
        string[] path = [request.Pipeline.Name];
        var inventory = _selection.Targets;
        var selected = new HashSet<string>(StringComparer.Ordinal);
        CollectTargets(request.Pipeline.Body, inventory, _selection, selected);
        _targets = inventory.Where(target => selected.Contains(target.Id)).ToArray();
        Report(ExecutionEventKind.RunStarted, path);
        try
        {
            var connection = await Across(_targets, [],
                target => target.Id, path, new FailurePolicy.Continue(), async target =>
                {
                    var session = await (openInitialSession ?? transport.OpenSessionAsync)(target, cancellationToken)
                        .ConfigureAwait(false);
                    _connected[target.Id] = new HostContext(target, session, _controller);
                    if (target.Elevate && !await session.CheckElevationAsync(cancellationToken).ConfigureAwait(false))
                        throw new StepException("ELEVATION_REQUIRED", "The target session could not verify elevation.");
                }, "TARGET_CONNECTION", "Could not connect to or verify the target.",
                maxConcurrency: _connectionLimit).ConfigureAwait(false);
            if (connection.Succeeded)
            {
                var hosts = inventory.Where(target => _connected.ContainsKey(target.Id))
                    .Select(target => _connected[target.Id]).ToArray();
                var result = await Block(request.Pipeline.Body, hosts, _selection, null, [], path, new FailurePolicy.Stop())
                    .ConfigureAwait(false);
                foreach (var failure in result.Failures)
                    Record(failure, DiagnosticSeverity.Error);
            }
            else
            {
                foreach (var failure in connection.Failures)
                    Record(failure, DiagnosticSeverity.Error);
            }
        }
        finally
        {
            try
            {
                if (!Planning)
                    await RecoverStops(_connected.Values, path).ConfigureAwait(false);
            }
            finally
            {
                await CloseSessions(_connected.Values, path).ConfigureAwait(false);
            }
            foreach (var target in _unavailableCleanupTargets.Distinct(StringComparer.Ordinal))
                Record(UnavailableTransport(target, path), DiagnosticSeverity.Error);
            Report(ExecutionEventKind.RunCompleted, path, duration: Stopwatch.GetElapsedTime(started));
        }
    }

    private static int? ConnectionLimit(int? configured)
    {
        if (configured is null)
        {
            var setting = Environment.GetEnvironmentVariable("GANTRY_MAX_CONNECTIONS");
            if (string.Equals(setting?.Trim(), "unlimited", StringComparison.OrdinalIgnoreCase))
                return null;

            configured = int.TryParse(setting, NumberStyles.Integer, CultureInfo.InvariantCulture, out var limit) && limit >= 0
                ? limit
                : 100;
        }

        return configured == 0 ? null : configured;
    }

    private void CollectTargets(
        IReadOnlyList<IrNode> nodes, IReadOnlyList<TargetHost> inventory, TargetSelection selection,
        HashSet<string> selected)
    {
        foreach (var node in nodes)
        {
            switch (node)
            {
                case LocalStepNode:
                    break;
                case ScopeNode scope:
                    var targets = selection.Resolve(scope);
                    if (targets.Count == 0)
                        break;

                    selected.UnionWith(targets.Select(target => target.Id));
                    CollectTargets(scope.Body, targets, selection, selected);
                    if (scope.OnFailure is FailurePolicy.Rescue rescue)
                        CollectTargets(rescue.Body, targets, selection, selected);
                    break;
                case WhenNode { IsOsBranch: true } conditional:
                    CollectOsBranch(conditional.ThenBody, TargetOs.Linux);
                    CollectOsBranch(conditional.OtherwiseBody, TargetOs.Windows);
                    break;
                case WhenNode conditional:
                    CollectTargets(conditional.ThenBody, inventory, selection, selected);
                    CollectTargets(conditional.OtherwiseBody, inventory, selection, selected);
                    break;
                case SessionNode session:
                    selected.UnionWith(inventory.Select(target => target.Id));
                    CollectTargets(session.Init, inventory, selection, selected);
                    CollectTargets(session.Body, inventory, selection, selected);
                    if (session.OnFailure is FailurePolicy.Rescue sessionRescue)
                        CollectTargets(sessionRescue.Body, inventory, selection, selected);
                    break;
                default:
                    selected.UnionWith(inventory.Select(target => target.Id));
                    break;
            }
        }

        void CollectOsBranch(IReadOnlyList<IrNode> body, TargetOs os)
        {
            if (body.Count == 0)
                return;

            var cohort = inventory.Where(target => target.Os == os).ToArray();
            if (cohort.Length > 0)
                CollectTargets(body, cohort, selection.ForOs(os), selected);
        }
    }

    private async Task<BlockResult> Block(IReadOnlyList<IrNode> nodes, HostContext[] hosts,
        TargetSelection selection, HostExclusions? excluded, ScopeLimit[] limits, string[] parent, FailurePolicy policy)
    {
        var result = new BlockResult();
        HostExclusions? continuedExclusions = null;
        foreach (var node in nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (hosts.Length == 0 && node is not LocalStepNode)
                continue;

            string[] path = [.. parent, node.Name];
            var step = node switch
            {
                LocalStepNode local => await LocalStep(local, path).ConfigureAwait(false),
                ScopeNode scope => await Scope(scope, hosts, selection, excluded, limits, path).ConfigureAwait(false),
                SessionNode session => await Session(session, hosts, selection, excluded, limits, path).ConfigureAwait(false),
                WhenNode { IsOsBranch: true } conditional => await OsConditional(conditional, hosts, selection,
                    excluded, limits, path, policy).ConfigureAwait(false),
                WhenNode conditional => await Conditional(conditional, hosts, selection, excluded, limits, path, policy).ConfigureAwait(false),
                _ => await Across(hosts, limits, host => host.Id, path, policy, host => Leaf(node, host, path))
                    .ConfigureAwait(false)
            };
            result.Merge(step);
            if (step.Succeeded)
                continue;

            if (node is AssertNode { Gate: AssertionGate.Cohort })
            {
                result.Exclude(hosts);
                break;
            }
            if (policy is not FailurePolicy.Continue)
                break;
            continuedExclusions ??= new HostExclusions(excluded, result.FailedHosts);
            excluded = continuedExclusions;
            hosts = hosts.Where(host => !continuedExclusions.Contains(host.Id)).ToArray();
        }
        return result;
    }

    private async Task<BlockResult> Scope(ScopeNode scope, HostContext[] parentHosts,
        TargetSelection selection, HostExclusions? excluded, ScopeLimit[] limits, string[] path)
    {
        var selected = selection.Resolve(scope);
        var hosts = ScopeHosts(selected, parentHosts, excluded);
        if (hosts.Length == 0)
            return new BlockResult();

        var size = scope.Dispatch switch
        {
            DispatchPolicy.Serial => 1,
            DispatchPolicy.Batch batch => batch.Size,
            _ => hosts.Length
        };
        using var limit = new ScopeLimit(Math.Min(scope.MaxInFlight ?? size, Math.Min(size, hosts.Length)));
        ScopeLimit[] narrowed = [.. limits, limit];
        var started = Stopwatch.GetTimestamp();
        Report(ExecutionEventKind.ScopeStarted, path);
        try
        {
            var result = new BlockResult();
            var export = scope.Export;
            var values = export is null ? null : new Dictionary<string, object?>(StringComparer.Ordinal);
            // Share the selected targets' membership index across all cohorts.
            var cohortCandidates = selected.Count > Math.Min(size, hosts.Length) ? HostIds(selected) : null;
            foreach (var cohort in hosts.Chunk(size))
            {
                var cohortExcluded = cohortCandidates is null
                    ? excluded
                    : ExcludeOtherHosts(excluded, cohortCandidates, cohort);
                var forks = cohort.Select(host => host.Fork()).ToArray();
                var block = await Block(scope.Body, forks, selection, cohortExcluded,
                    narrowed, path, scope.OnFailure).ConfigureAwait(false);
                if (!block.Succeeded && !Planning && scope.OnFailure is FailurePolicy.Rescue rescue)
                    block = await Rescue(rescue, block, cohort, selection, cohortExcluded, narrowed, path).ConfigureAwait(false);

                if (block.Succeeded && export is not null && values is not null)
                {
                    // Retain exported values only, rather than each cohort's execution contexts.
                    foreach (var host in forks)
                    {
                        if (host.TryReadExport(export.Source, out var value))
                            values.Add(host.Id, value);
                    }
                }
                result.Merge(block);
                if (!block.Succeeded && scope.OnFailure is not FailurePolicy.Continue)
                    break;
            }
            if (result.Succeeded && export is not null && values is not null)
                result.Merge(PublishExport(export, values, selected, path));
            return result;
        }
        finally
        {
            Report(ExecutionEventKind.ScopeCompleted, path, duration: Stopwatch.GetElapsedTime(started));
        }
    }

    private HostContext[] ScopeHosts(IReadOnlyList<TargetHost> selected, HostContext[] parents,
        HostExclusions? excluded)
    {
        var available = parents.ToDictionary(host => host.Id, StringComparer.Ordinal);
        var canExpand = !parents.Any(host => host.RootSession.HasScopedIdentity);
        var hosts = new List<HostContext>();
        foreach (var target in selected)
        {
            if (available.TryGetValue(target.Id, out var parent))
                hosts.Add(parent);
            else if (canExpand && excluded?.Contains(target.Id) != true && _connected.TryGetValue(target.Id, out var outside))
                hosts.Add(outside);
        }
        return hosts.ToArray();
    }

    private static HashSet<string> HostIds(HostContext[] hosts) =>
        hosts.Select(host => host.Id).ToHashSet(StringComparer.Ordinal);

    private static HashSet<string> HostIds(IReadOnlyList<TargetHost> targets) =>
        targets.Select(target => target.Id).ToHashSet(StringComparer.Ordinal);

    private static HostExclusions? ExcludeOtherHosts(HostExclusions? inherited, HashSet<string> candidates,
        HostContext[] eligible)
    {
        var allowed = eligible.Length == 0 ? null : HostIds(eligible);
        return candidates.Count == (allowed?.Count ?? 0)
            ? inherited
            : new HostExclusions(inherited, candidates, allowed);
    }

    private async Task<BlockResult> Session(SessionNode session, HostContext[] parents,
        TargetSelection selection, HostExclusions? excluded, ScopeLimit[] limits, string[] path)
    {
        var candidates = HostIds(parents);
        var opened = new ConcurrentDictionary<string, HostContext>(StringComparer.Ordinal);
        var scopedRoots = session.HasScopedIdentity ? new ConcurrentDictionary<string, HostContext>(StringComparer.Ordinal) : null;
        var started = Stopwatch.GetTimestamp();
        Report(ExecutionEventKind.ScopeStarted, path);
        try
        {
            var opening = await Across(parents, limits, parent => parent.Id, path, session.OnFailure, async parent =>
            {
                var control = parent.RootSession;
                var shellParent = parent.Session;
                var kind = session.Shell ?? parent.ActiveSession.Kind;
                if (scopedRoots is not null)
                {
                    shellParent = session.RunAsUser is { } user
                        ? await OpenRunAsSession(parent.Target, user, cancellationToken).ConfigureAwait(false)
                        : await transport.OpenSessionAsync(parent.Target with { Elevate = true }, cancellationToken)
                            .ConfigureAwait(false);
                    control = new SessionHolder(shellParent, isScopedElevation: session.Elevate, runAsUser: session.RunAsUser);
                    scopedRoots[parent.Id] = parent.Fork(control, control);
                    await VerifyScopedIdentity(shellParent, control, cancellationToken).ConfigureAwait(false);
                }

                var shell = await shellParent.OpenChildSessionAsync(session.Name,
                        session.HasScopedIdentity ? kind : session.Shell, cancellationToken)
                    .ConfigureAwait(false);
                opened[parent.Id] = parent.Fork(new SessionHolder(shell, kind), control);
                await VerifyScopedIdentity(shell, control, cancellationToken).ConfigureAwait(false);
            }, "SESSION_OPEN", "Could not open the child session.",
                maxConcurrency: session.HasScopedIdentity ? _connectionLimit : null).ConfigureAwait(false);
            var children = parents.Where(parent => opened.ContainsKey(parent.Id) && !opening.FailedHosts.Contains(parent.Id))
                .Select(parent => opened[parent.Id]).ToArray();
            var sessionExcluded = ExcludeOtherHosts(excluded, candidates, children);

            var result = new BlockResult();
            if (opening.Succeeded || session.OnFailure is FailurePolicy.Continue)
            {
                var initialCounts = _connected.Values.ToDictionary(host => host.Id,
                    host => (host.Plan.Mutations, host.Plan.DeferredChecks));
                result.Merge(await Block(session.Init, children, selection, sessionExcluded, limits, [.. path, "Init"], session.OnFailure)
                    .ConfigureAwait(false));

                if (result.Succeeded || session.OnFailure is FailurePolicy.Continue)
                {
                    var ready = children.Where(child => !result.FailedHosts.Contains(child.Id)).ToArray();
                    if (Planning)
                    {
                        // A pending readiness check may gate the entire cohort or an external scope.
                        // Do not evaluate the body against only part of that cohort.
                        var pendingCheck = _connected.Values.Any(host =>
                            host.Plan.DeferredChecks != initialCounts[host.Id].DeferredChecks);
                        var deferred = pendingCheck ? ready : ready.Where(child =>
                            child.Plan.Mutations != initialCounts[child.Id].Mutations).ToArray();
                        DeferBlock(session.Body, deferred, selection, ExcludeOtherHosts(sessionExcluded, candidates, deferred),
                            path, "Pending session initialization.");
                        ready = ready.Except(deferred).ToArray();
                    }
                    result.Merge(await Block(session.Body, ready, selection, ExcludeOtherHosts(sessionExcluded, candidates, ready),
                        limits, path, session.OnFailure).ConfigureAwait(false));
                }
            }
            if ((!opening.Succeeded || !result.Succeeded) && !Planning && session.OnFailure is FailurePolicy.Rescue rescue)
            {
                var parentsById = parents.ToDictionary(parent => parent.Id, StringComparer.Ordinal);
                var rescueContexts = children.Select(child => parentsById[child.Id].Fork(child.ActiveSession, child.RootSession))
                    .ToArray();
                result = await Rescue(rescue, result, rescueContexts, selection, sessionExcluded, limits, path).ConfigureAwait(false);
            }
            result.Merge(opening);
            return result;
        }
        finally
        {
            await CloseSessions(opened.Values, path).ConfigureAwait(false);
            if (scopedRoots is not null)
                await CloseSessions(scopedRoots.Values, path).ConfigureAwait(false);
            Report(ExecutionEventKind.ScopeCompleted, path, duration: Stopwatch.GetElapsedTime(started));
        }
    }

    private async ValueTask<ITargetSession> OpenRunAsSession(TargetHost target, string user, CancellationToken token)
    {
        try
        {
            return await transport.OpenRunAsSessionAsync(target, user, token).ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            throw new StepException("RUN_AS_UNSUPPORTED", "The selected transport does not support named Linux sessions.");
        }
    }

    private static async ValueTask VerifyScopedIdentity(ITargetSession session, SessionHolder control, CancellationToken token)
    {
        if (control.RunAsUser is { } user && !await session.CheckRunAsAsync(user, token).ConfigureAwait(false))
            throw new StepException("RUN_AS_REQUIRED", "The session could not verify the requested Linux account.");
        if (control.IsScopedElevation && (!session.Target.Elevate || !await session.CheckElevationAsync(token).ConfigureAwait(false)))
            throw new StepException("ELEVATION_REQUIRED", "The elevated session could not verify elevation.");
    }

    private async Task<BlockResult> OsConditional(WhenNode conditional, HostContext[] hosts,
        TargetSelection selection, HostExclusions? excluded, ScopeLimit[] limits, string[] path, FailurePolicy policy)
    {
        var result = await Branch(conditional.ThenBody, TargetOs.Linux, conditional.ThenLabel).ConfigureAwait(false);
        if (result.Succeeded || policy is FailurePolicy.Continue)
            result.Merge(await Branch(conditional.OtherwiseBody, TargetOs.Windows, conditional.OtherwiseLabel).ConfigureAwait(false));
        return result;

        Task<BlockResult> Branch(IReadOnlyList<IrNode> body, TargetOs os, string label)
        {
            if (body.Count == 0)
                return Task.FromResult(new BlockResult());

            var cohort = hosts.Where(host => host.Os == os).Select(host => host.Fork()).ToArray();
            return cohort.Length == 0
                ? Task.FromResult(new BlockResult())
                : Block(body, cohort, selection.ForOs(os), excluded, limits, [.. path, label], policy);
        }
    }

    private async Task<BlockResult> Conditional(WhenNode conditional, HostContext[] hosts,
        TargetSelection selection, HostExclusions? excluded, ScopeLimit[] limits, string[] path, FailurePolicy policy)
    {
        var candidates = HostIds(hosts);
        var choices = new ConcurrentDictionary<string, bool>();
        var pending = new ConcurrentDictionary<string, byte>();
        var result = await Across(hosts, limits, host => host.Id, path, policy, host =>
        {
            try
            {
                choices[host.Id] = conditional.Condition.Resolve(host);
            }
            catch (DeferredValueException) when (Planning)
            {
                pending[host.Id] = 0;
                RecordPlan(host, path, PlanDisposition.Deferred, "Pending condition.");
            }
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        if (!result.Succeeded && policy is not FailurePolicy.Continue)
            return result;

        var undetermined = hosts.Where(host => pending.ContainsKey(host.Id)).ToArray();
        var pendingExcluded = ExcludeOtherHosts(excluded, candidates, undetermined);
        DeferBlock(conditional.ThenBody, undetermined, selection, pendingExcluded, [.. path, "Then"], "Pending condition.");
        DeferBlock(conditional.OtherwiseBody, undetermined, selection, pendingExcluded, [.. path, "Otherwise"], "Pending condition.");
        var thenHosts = hosts.Where(host => choices.TryGetValue(host.Id, out var choice) && choice)
            .Select(host => host.Fork()).ToArray();
        var otherwiseHosts = hosts.Where(host => choices.TryGetValue(host.Id, out var choice) && !choice)
            .Select(host => host.Fork()).ToArray();

        var then = await Block(conditional.ThenBody, thenHosts, selection, ExcludeOtherHosts(excluded, candidates, thenHosts),
            limits, [.. path, "Then"], policy).ConfigureAwait(false);
        result.Merge(then);
        if (then.Succeeded || policy is FailurePolicy.Continue)
            result.Merge(await Block(conditional.OtherwiseBody, otherwiseHosts, selection, ExcludeOtherHosts(excluded, candidates, otherwiseHosts),
                limits, [.. path, "Otherwise"], policy).ConfigureAwait(false));
        return result;
    }

    private void DeferBlock(IReadOnlyList<IrNode> nodes, HostContext[] hosts, TargetSelection selection,
        HostExclusions? excluded, string[] parent, string reason)
    {
        if (hosts.Length == 0)
            return;
        foreach (var node in nodes)
        {
            string[] path = [.. parent, node.Name];
            switch (node)
            {
                case ScopeNode scope:
                    var selected = selection.Resolve(scope);
                    var selectedHosts = ScopeHosts(selected, hosts, excluded);
                    var scopeExcluded = selected.Count == selectedHosts.Length
                        ? excluded
                        : ExcludeOtherHosts(excluded, HostIds(selected), selectedHosts);
                    DeferBlock(scope.Body, selectedHosts, selection, scopeExcluded, path, reason);
                    break;
                case SessionNode session:
                    DeferBlock(session.Init, hosts, selection, excluded, [.. path, "Init"], reason);
                    DeferBlock(session.Body, hosts, selection, excluded, path, reason);
                    break;
                case WhenNode { IsOsBranch: true } conditional:
                    DeferOsBranch(conditional.ThenBody, TargetOs.Linux, conditional.ThenLabel, path);
                    DeferOsBranch(conditional.OtherwiseBody, TargetOs.Windows, conditional.OtherwiseLabel, path);
                    break;
                case WhenNode conditional:
                    DeferBlock(conditional.ThenBody, hosts, selection, excluded, [.. path, "Then"], reason);
                    DeferBlock(conditional.OtherwiseBody, hosts, selection, excluded, [.. path, "Otherwise"], reason);
                    break;
                case ReconcileNode or ReconcileByTargetNode:
                    foreach (var host in hosts)
                    {
                        host.Defer(OutputOf(node)!);
                        RecordPlannedChange(node, host, PlanDisposition.Deferred);
                        MarkMutation(node, host);
                        RecordPlan(host, path, PlanDisposition.Deferred, reason,
                            reconcileKind: ReconcileKindOf(node), reconcileDetails: PlanReconcileDetails(node, host));
                    }
                    break;
                case WaitUntilNode wait:
                    foreach (var host in hosts)
                    {
                        host.Defer(wait.Output);
                        host.Plan.DeferredChecks++;
                        RecordPlan(host, path, PlanDisposition.Deferred, $"{DescribeWait(wait)} {reason}");
                    }
                    break;
                case ReadHostFactsNode facts:
                    foreach (var host in hosts)
                    {
                        DeferHostFacts(facts, host);
                        RecordPlan(host, path, PlanDisposition.Deferred, reason);
                    }
                    break;
                default:
                    foreach (var host in hosts)
                    {
                        if (node is AssertNode)
                            host.Plan.DeferredChecks++;
                        MarkMutation(node, host);
                        RecordPlan(host, path, PlanDisposition.Deferred, reason);
                    }
                    break;
            }
        }

        void DeferOsBranch(IReadOnlyList<IrNode> body, TargetOs os, string label, string[] path)
        {
            if (body.Count == 0)
                return;

            var cohort = hosts.Where(host => host.Os == os).ToArray();
            if (cohort.Length > 0)
                DeferBlock(body, cohort, selection.ForOs(os), excluded, [.. path, label], reason);
        }
    }

    private async Task<BlockResult> Rescue(FailurePolicy.Rescue rescue, BlockResult original, HostContext[] hosts,
        TargetSelection selection, HostExclusions? excluded, ScopeLimit[] limits, string[] path)
    {
        string[] rescuePath = [.. path, "Rescue"];
        var result = await Block(rescue.Body, hosts.Select(host => host.Fork()).ToArray(), selection,
            excluded, limits, rescuePath, new FailurePolicy.Continue()).ConfigureAwait(false);
        if (rescue.Report != RescueReport.Recovered || !result.Succeeded)
        {
            result.Merge(original);
            return result;
        }

        foreach (var failure in original.Failures)
            Record(failure, DiagnosticSeverity.Warning);
        foreach (var target in original.FailedHosts)
        {
            AppliedSteps.Enqueue(new AppliedStep(_redactor.Redact(target), RedactPath(rescuePath), StepOutcome.Recovered, TimeSpan.Zero));
            Report(ExecutionEventKind.StepCompleted, rescuePath, target, StepOutcome.Recovered);
        }
        return result;
    }

    private async Task<BlockResult> Across<T>(T[] items, ScopeLimit[] limits, Func<T, string> targetId, string[] path,
        FailurePolicy policy, Func<T, Task> action, string code = "STEP_FAILED", string message = "The step failed.",
        int? maxConcurrency = null)
    {
        var failures = new ConcurrentQueue<Failure>();
        var failed = 0;
        var degree = limits.Length == 0 ? items.Length : limits.Min(limit => limit.Count);
        degree = Math.Min(degree, maxConcurrency ?? degree);
        if (degree == 0)
            return new BlockResult();

        await Parallel.ForEachAsync(items, new ParallelOptions
        {
            MaxDegreeOfParallelism = degree,
            CancellationToken = cancellationToken
        }, async (item, token) =>
        {
            var acquired = 0;
            try
            {
                foreach (var limit in limits)
                {
                    await limit.Permit.WaitAsync(token).ConfigureAwait(false);
                    acquired++;
                }
                if (policy is not FailurePolicy.Continue && Volatile.Read(ref failed) != 0)
                    return;
                await action(item).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Interlocked.Exchange(ref failed, 1);
                var target = targetId(item);
                var reason = exception;
                string? reconcileKind = null;
                if (exception is TimedStepFailure timed)
                {
                    reason = timed.InnerException!;
                    reconcileKind = timed.ReconcileKind;
                    if (Planning)
                        Report(ExecutionEventKind.StepCompleted, path, target, StepOutcome.Failed, timed.Duration,
                            reconcileKind: reconcileKind);
                    else
                        RecordApply(target, path, StepOutcome.Failed, timed.Duration, reconcileKind: reconcileKind);
                }
                failures.Enqueue(reason switch
                {
                    TargetTransportUnavailableException => UnavailableTransport(target, path, reconcileKind),
                    SshTargetConnectionException ssh => new Failure(target, path,
                        SshDiagnosticCode(ssh.Failure) ?? code, ssh.Message, reconcileKind),
                    JinjaTemplate.VariablesException variables =>
                        new Failure(target, path, JinjaTemplate.VariablesException.Code, variables.Message, reconcileKind),
                    JinjaRenderException jinja => new Failure(target, path, "JINJA_RENDER_FAILED", jinja.Message, reconcileKind),
                    StepException step => new Failure(target, path, step.Code, step.Message, reconcileKind),
                    _ => new Failure(target, path, code, message, reconcileKind)
                });
            }
            finally
            {
                while (acquired > 0)
                    limits[--acquired].Permit.Release();
            }
        }).ConfigureAwait(false);

        return new BlockResult(failures);
    }

    private static Failure UnavailableTransport(string target, string[] path, string? reconcileKind = null) =>
        new(target, path, "TARGET_TRANSPORT_UNAVAILABLE",
            "No matching target transport is registered. Register a matching selector with AddTargetTransport().", reconcileKind);

    private static string? SshDiagnosticCode(SshConnectionFailure failure) => failure switch
    {
        SshConnectionFailure.IdentityMissing => "SSH_IDENTITY_MISSING",
        SshConnectionFailure.IdentityUnreadable => "SSH_IDENTITY_UNREADABLE",
        SshConnectionFailure.HostKeyPinMissing => "SSH_HOST_KEY_PIN_MISSING",
        SshConnectionFailure.HostKeyMismatch => "SSH_HOST_KEY_MISMATCH",
        SshConnectionFailure.HostKeyRejected => "SSH_HOST_KEY_REJECTED",
        SshConnectionFailure.AuthenticationFailed => "SSH_AUTHENTICATION_FAILED",
        SshConnectionFailure.Unreachable => "SSH_UNREACHABLE",
        SshConnectionFailure.ElevationFailed => "SSH_ELEVATION_FAILED",
        SshConnectionFailure.RunAsFailed => "SSH_RUN_AS_FAILED",
        _ => null
    };

    private async Task CloseSessions(IEnumerable<HostContext> hosts, string[] path)
    {
        var failures = await Task.WhenAll(hosts.Select(async host =>
        {
            try
            {
                await host.Session.DisposeAsync().ConfigureAwait(false);
                return null;
            }
            catch (Exception)
            {
                return new Failure(host.Id, path, "SESSION_CLOSE", "Could not close the target session.");
            }
        })).ConfigureAwait(false);
        foreach (var failure in failures)
        {
            if (failure is not null)
                Record(failure, DiagnosticSeverity.Error);
        }
    }

    private void Record(Failure failure, DiagnosticSeverity severity)
    {
        var path = string.Join(" / ", failure.Path);
        var target = failure.IsController ? "controller (local)" : failure.Target;
        var diagnostic = new Diagnostic(failure.Code, severity,
            _redactor.Redact($"{path} on '{target}': {failure.Message}"));
        Diagnostics.Add(diagnostic);
        Report(ExecutionEventKind.Diagnostic, failure.Path, failure.Target, diagnostic: diagnostic,
            isController: failure.IsController, reconcileKind: failure.ReconcileKind);
    }

    private void RecordPlan(HostContext host, string[] path, PlanDisposition disposition, string? summary = null,
        TimeSpan? duration = null, string? diff = null, string? reconcileKind = null, string? reconcileDetails = null) =>
        RecordPlan(host.Id, path, disposition, summary, duration, diff, reconcileKind: reconcileKind, reconcileDetails: reconcileDetails);

    private void RecordPlan(string target, string[] path, PlanDisposition disposition, string? summary = null,
        TimeSpan? duration = null, string? diff = null, bool isController = false, string? reconcileKind = null,
        string? reconcileDetails = null)
    {
        PlannedSteps.Enqueue(new PlannedStep(_redactor.Redact(target), RedactPath(path), disposition, ReportSummary(summary))
        {
            Diff = _suppressSummaries ? null : diff,
            IsController = isController,
            ReconcileKind = RedactText(reconcileKind),
            ReconcileDetails = ReportSummary(reconcileDetails)
        });
        Report(ExecutionEventKind.StepCompleted, path, target, duration: duration, disposition: disposition, summary: summary,
            diff: diff, isController: isController, reconcileKind: reconcileKind, reconcileDetails: reconcileDetails);
    }

    private void Report(ExecutionEventKind kind, string[] path, string? target = null, StepOutcome? outcome = null,
        TimeSpan? duration = null, Diagnostic? diagnostic = null, PlanDisposition? disposition = null, string? summary = null,
        string? diff = null, bool isController = false, string? reconcileKind = null, string? reconcileDetails = null) =>
        events?.Report(new ExecutionEvent(DateTimeOffset.UtcNow, phase, kind, RedactPath(path), RedactText(target), outcome, duration,
            diagnostic, disposition)
        {
            Summary = ReportSummary(summary), Diff = _suppressSummaries ? null : diff,
            IsController = isController, ReconcileKind = RedactText(reconcileKind),
            ReconcileDetails = ReportSummary(reconcileDetails)
        });

    private string[] RedactPath(string[] path) => Array.ConvertAll(path, _redactor.Redact);

    private string? RedactText(string? value) => value is null ? null : _redactor.Redact(value);

    private string? ReportSummary(string? value) => _suppressSummaries ? null : RedactText(value);

    public void Dispose()
    {
        while (_activeSecrets.TryDequeue(out var secret))
        {
            secret.Registration.Dispose();
            secret.Lease.Dispose();
        }
        _drift.Dispose();
    }

    private sealed class ScopeLimit(int count) : IDisposable
    {
        public int Count { get; } = count;
        public SemaphoreSlim Permit { get; } = new(count, count);

        public void Dispose() => Permit.Dispose();
    }

    private sealed class HostExclusions(HostExclusions? inherited, HashSet<string> candidates, HashSet<string>? allowed = null)
    {
        private HostExclusions? Inherited { get; } = inherited;
        private HashSet<string> Candidates { get; } = candidates;
        private HashSet<string>? Allowed { get; } = allowed;

        public bool Contains(string id)
        {
            for (HostExclusions? scope = this; scope is not null; scope = scope.Inherited)
            {
                if (scope.Candidates.Contains(id) && scope.Allowed?.Contains(id) != true)
                    return true;
            }
            return false;
        }
    }

    private sealed record Failure(string Target, string[] Path, string Code, string Message, string? ReconcileKind = null,
        bool IsController = false);

    private sealed class BlockResult
    {
        public BlockResult() { }

        public BlockResult(IEnumerable<Failure> failures)
        {
            Failures.AddRange(failures);
            FailedHosts.UnionWith(Failures.Where(failure => !failure.IsController).Select(failure => failure.Target));
        }

        public List<Failure> Failures { get; } = [];
        public HashSet<string> FailedHosts { get; } = new(StringComparer.Ordinal);
        public bool Succeeded => Failures.Count == 0;

        public void Merge(BlockResult other)
        {
            Failures.AddRange(other.Failures);
            FailedHosts.UnionWith(other.FailedHosts);
        }

        public void Exclude(IEnumerable<HostContext> hosts) => FailedHosts.UnionWith(hosts.Select(host => host.Id));
    }

    private sealed class StepException(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }

    private sealed class TimedStepFailure(Exception inner, TimeSpan duration, string? reconcileKind) : Exception(null, inner)
    {
        public TimeSpan Duration { get; } = duration;
        public string? ReconcileKind { get; } = reconcileKind;
    }

    private sealed class DeferredValueException : Exception;

    private sealed class ShellState
    {
        public bool DeferredCommand { get; set; }
    }

    private sealed class PlanState(StringComparer comparer)
    {
        public HashSet<string> Files { get; } = new(comparer);
        public HashSet<string> FileTrees { get; } = new(comparer);
        public HashSet<string> CreatedDirectories { get; } = new(comparer);
        public HashSet<string> Services { get; } = new(comparer);
        public bool StoppedService { get; set; }
        public bool UnknownEffects { get; set; }
        public bool PendingReboot { get; set; }
        public int Mutations { get; set; }
        public int DeferredChecks { get; set; }
    }

    private sealed class SessionHolder(ITargetSession session, ShellKind? kind = null, bool isScopedElevation = false,
        string? runAsUser = null)
    {
        public ITargetSession Session { get; set; } = session;
        public ShellKind Kind { get; } = kind ?? (session.Target.Os == TargetOs.Windows ? ShellKind.Pwsh : ShellKind.Sh);
        public bool IsScopedElevation { get; } = isScopedElevation;
        public string? RunAsUser { get; } = runAsUser;
        public bool HasScopedIdentity => IsScopedElevation || RunAsUser is not null;
        public ShellState State { get; } = new();
        public Dictionary<HostFactKind, object?>? Facts { get; set; }
    }

    private sealed class HostContext(
        TargetHost target, SessionHolder session, SessionHolder controlSession, Dictionary<ValueRef, object?> values,
        Dictionary<ValueRef<ChangeResult>, PlanDisposition> plannedChanges,
        Dictionary<string, ServiceSpec> stopped, Dictionary<string, ServiceSpec> uncertainStops, PlanState plan,
        ControllerValues controller) : IValueReader
    {
        public HostContext(TargetHost target, ITargetSession session, ControllerValues controller)
            : this(target, new SessionHolder(session), controller) { }

        private HostContext(TargetHost target, SessionHolder session, ControllerValues controller) : this(target, session, session, [], [],
            new Dictionary<string, ServiceSpec>(Comparer(target)), new Dictionary<string, ServiceSpec>(Comparer(target)),
            new PlanState(Comparer(target)), controller) { }

        public SessionHolder ActiveSession { get; } = session;
        public SessionHolder RootSession { get; } = controlSession;
        public ITargetSession Session => ActiveSession.Session;
        public ITargetSession ControlSession => RootSession.Session;
        public TargetHost Target => target;
        public TargetOs Os => target.Os;
        public string Id => target.Id;
        public Dictionary<string, ServiceSpec> Stopped { get; } = stopped;
        // Includes confirmed temporary stops until the enclosing settings change finishes.
        public Dictionary<string, ServiceSpec> UncertainStops { get; } = uncertainStops;
        public PlanState Plan { get; } = plan;
        public ShellState Shell => ActiveSession.State;
        public Dictionary<ValueRef<ChangeResult>, PlanDisposition> PlannedChanges { get; } = plannedChanges;

        public void ForgetStop(string name)
        {
            Stopped.Remove(name);
            UncertainStops.Remove(name);
        }

        public HostContext Fork(SessionHolder? child = null, SessionHolder? control = null) =>
            new(target, child ?? ActiveSession, control ?? RootSession, new Dictionary<ValueRef, object?>(values),
                new Dictionary<ValueRef<ChangeResult>, PlanDisposition>(PlannedChanges), Stopped, UncertainStops, Plan, controller);

        public void Set(ValueRef reference, object? value) => values[reference] = value;
        public void Defer(ValueRef reference) => Set(reference, DeferredValue);
        public bool IsDeferred(ValueRef reference) => TryGetValue(reference, out var value) &&
            ReferenceEquals(value, DeferredValue);

        public bool CanRead(ValueRef reference) => reference.IsTargetValue ||
            (TryGetValue(reference, out var value) && !ReferenceEquals(value, DeferredValue));

        private bool TryGetValue(ValueRef reference, out object? value) =>
            values.TryGetValue(reference, out value) || controller.TryGetValue(reference, out value);

        public bool TryReadExport(ValueRef reference, out object? value) =>
            values.TryGetValue(reference, out value) && !ReferenceEquals(value, DeferredValue);

        public T Read<T>(ValueRef<T> reference)
        {
            if (reference.TargetVariableName is { } variable)
                return (T)target.Variables[variable]!;
            if (reference.IsTargetValue)
                return (T)(object)target;

            if (!TryGetValue(reference, out var value))
                throw new KeyNotFoundException();
            if (ReferenceEquals(value, DeferredValue))
                throw new DeferredValueException();
            return (T)value!;
        }

        private static StringComparer Comparer(TargetHost target) => target.Os == TargetOs.Windows
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    }
}
