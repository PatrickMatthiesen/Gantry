using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;

namespace Gantry.Engine;

internal sealed class TargetSelection(EngineRequest request)
{
    public bool Filtered => !string.IsNullOrEmpty(request.TargetFilter);

    public IReadOnlyList<TargetHost> Targets { get; } = Filter(request.Environment.Targets, request.TargetFilter);

    public IReadOnlyList<TargetHost> Resolve(TargetSelector selector) => selector.Resolve(Targets);

    public IReadOnlyList<TargetHost> Resolve(ScopeNode scope) =>
        scope.Export is null ? Resolve(scope.Targets) : ResolveExport(scope).Selected;

    public (IReadOnlyList<TargetHost> Producers, IReadOnlyList<TargetHost> Selected) ResolveExport(ScopeNode scope)
    {
        // A filter must not change the declared cardinality or membership of a producing scope.
        var producers = scope.Targets.Resolve(request.Environment.Targets);
        var selectedIds = Targets.Select(target => target.Id).ToHashSet(StringComparer.Ordinal);
        return (producers, producers.Where(target => selectedIds.Contains(target.Id)).ToArray());
    }

    private static IReadOnlyList<TargetHost> Filter(IReadOnlyList<TargetHost> candidates, string? pattern) =>
        string.IsNullOrEmpty(pattern)
            ? candidates
            : candidates.Where(target => TargetGlobMatcher.Matches(target, pattern)).ToArray();
}
