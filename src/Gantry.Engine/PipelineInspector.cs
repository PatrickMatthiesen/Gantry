using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;

namespace Gantry.Engine;

public sealed record PipelineInspection(
    string Pipeline, IReadOnlyList<PipelineTarget> Targets, IReadOnlyList<PipelineNode> Tree);

public sealed record PipelineTarget(string Id, string Address, TargetOs Os, IReadOnlyList<string> Groups,
    string Proxy, IReadOnlyDictionary<string, string> Variables);

public sealed record PipelineNode(string Kind, string Name)
{
    public string? Dispatch { get; init; }
    public int? BatchSize { get; init; }
    public int? MaxInFlight { get; init; }
    public bool? Optional { get; init; }
    public IReadOnlyList<string>? TargetIds { get; init; }
    public string? Shell { get; init; }
    public string? RunAsUser { get; init; }
    public IReadOnlyDictionary<string, ShellKind>? ShellByTarget { get; init; }
    public IReadOnlyList<PipelineNode>? Init { get; init; }
    public IReadOnlyList<PipelineNode>? Body { get; init; }
    public IReadOnlyList<PipelineNode>? Then { get; init; }
    public IReadOnlyList<PipelineNode>? Otherwise { get; init; }
    public PipelineRescue? TryRescue { get; init; }
    public string? ReconcileKind { get; init; }
    public IReadOnlyList<HostFactKind>? Facts { get; init; }
    public double? IntervalMs { get; init; }
    public double? TimeoutMs { get; init; }
}

public sealed record PipelineRescue(RescueReport Report, IReadOnlyList<PipelineNode> Rescue);

public static class PipelineInspector
{
    /// <summary>Describes a validated pipeline without executing operations or evaluating conditions.</summary>
    public static PipelineInspection Inspect(EngineRequest request, CancellationToken cancellationToken = default)
    {
        var selection = new TargetSelection(request);
        using var redaction = new ConfigurationRedaction(request, selection.Targets);
        var selected = new HashSet<string>(StringComparer.Ordinal);
        var tree = Block(request.Pipeline.Body, selection.Targets, new Dictionary<string, ShellKind>());
        var targets = selection.Targets.Where(target => selected.Contains(target.Id)).Select(target =>
            new PipelineTarget(target.Id, target.Address, target.Os, target.Groups,
                SolutionLoader.SelectedProxyId(target, request.Environment.DefaultProxy) ?? target.ResolvedProxy?.Id ?? "none",
                target.Variables.ToDictionary(entry => entry.Key, entry =>
                    ConfigurationRedaction.DisplayValue(entry.Key, target.Id, entry.Value,
                        target.VariableOrigins.GetValueOrDefault(entry.Key) ?? new ConfigOrigin(ConfigLayer.Target, null, null),
                        redaction.MaskVariable(target, entry.Key))
                        .DisplayValue, StringComparer.Ordinal))).ToArray();
        return new PipelineInspection(redaction.RedactText(request.Pipeline.Name), targets, tree);

        PipelineNode[] Block(IReadOnlyList<IrNode> nodes, IReadOnlyList<TargetHost> hosts,
            IReadOnlyDictionary<string, ShellKind> parentShells) =>
            nodes.Select(node => Describe(node, hosts, parentShells)).ToArray();

        PipelineNode Describe(IrNode node, IReadOnlyList<TargetHost> hosts, IReadOnlyDictionary<string, ShellKind> parentShells)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = redaction.RedactText(node.Name);
            switch (node)
            {
                case ScopeNode scope:
                    var scoped = selection.Resolve(scope);
                    var ids = scoped.Select(host => host.Id).ToArray();
                    selected.UnionWith(ids);
                    var scopeShells = scoped.Where(host => parentShells.ContainsKey(host.Id))
                        .ToDictionary(host => host.Id, host => parentShells[host.Id], StringComparer.Ordinal);
                    return new PipelineNode("scope", name)
                    {
                        Dispatch = scope.Dispatch switch
                        {
                            DispatchPolicy.Serial => "serial",
                            DispatchPolicy.Batch => "batch",
                            _ => "all"
                        },
                        BatchSize = (scope.Dispatch as DispatchPolicy.Batch)?.Size,
                        MaxInFlight = scope.MaxInFlight,
                        Optional = scope.Optional,
                        TargetIds = ids,
                        Body = Block(scope.Body, scoped, scopeShells),
                        TryRescue = Rescue(scope.OnFailure, scoped, scopeShells)
                    };

                case SessionNode session:
                    selected.UnionWith(hosts.Select(host => host.Id));
                    var shells = hosts.ToDictionary(host => host.Id, host => session.Shell ??
                        parentShells.GetValueOrDefault(host.Id, host.Os == TargetOs.Windows ? ShellKind.Pwsh : ShellKind.Sh),
                        StringComparer.Ordinal);
                    var sessionKind = session.RunAsUser is not null ? "runAsSession" : session.Elevate ? "elevatedSession" : "session";
                    return new PipelineNode(sessionKind, name)
                    {
                        Shell = session.Shell?.ToString().ToLowerInvariant() ?? "inherited",
                        RunAsUser = session.RunAsUser is { } user ? redaction.RedactText(user) : null,
                        ShellByTarget = shells,
                        Init = Block(session.Init, hosts, shells),
                        Body = Block(session.Body, hosts, shells),
                        TryRescue = Rescue(session.OnFailure, hosts, shells)
                    };

                case WhenNode conditional:
                    return new PipelineNode("when", name)
                    {
                        Then = Block(conditional.ThenBody, hosts, parentShells),
                        Otherwise = Block(conditional.OtherwiseBody, hosts, parentShells)
                    };

                case LocalStepNode local:
                    return new PipelineNode(local.IsReadOnly ? "localRead" : "localAction", name);

                case ReconcileNode reconcile:
                    selected.UnionWith(hosts.Select(host => host.Id));
                    return new PipelineNode("reconcile", name)
                    {
                        ReconcileKind = redaction.RedactText(reconcile.Kind)
                    };

                case ReadHostFactsNode facts:
                    selected.UnionWith(hosts.Select(host => host.Id));
                    return new PipelineNode("readHostFacts", name)
                    {
                        Facts = facts.Outputs.Select(output => output.Kind).Distinct().ToArray()
                    };

                case WaitUntilNode wait:
                    selected.UnionWith(hosts.Select(host => host.Id));
                    return new PipelineNode("waitUntil", name)
                    {
                        IntervalMs = wait.Interval.TotalMilliseconds,
                        TimeoutMs = wait.Timeout.TotalMilliseconds
                    };

                default:
                    selected.UnionWith(hosts.Select(host => host.Id));
                    var typeName = node.GetType().Name;
                    var kind = node is ComputeNode ? "compute" : char.ToLowerInvariant(typeName[0]) + typeName[1..^4];
                    return new PipelineNode(kind, name);
            }
        }

        PipelineRescue? Rescue(FailurePolicy policy, IReadOnlyList<TargetHost> hosts,
            IReadOnlyDictionary<string, ShellKind> shells) => policy is FailurePolicy.Rescue rescue
                ? new PipelineRescue(rescue.Report, Block(rescue.Body, hosts, shells))
                : null;
    }
}
