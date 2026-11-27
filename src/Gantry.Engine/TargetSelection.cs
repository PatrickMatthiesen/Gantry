using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;

namespace Gantry.Engine;

internal sealed class TargetSelection(EngineRequest request)
{
    public bool Filtered => !string.IsNullOrEmpty(request.TargetFilter);

    public IReadOnlyList<TargetHost> Targets { get; } = Filter(request.Environment.Targets, request.TargetFilter);

    public IReadOnlyList<TargetHost> Resolve(TargetSelector selector) => selector.Resolve(Targets);

    private static IReadOnlyList<TargetHost> Filter(IReadOnlyList<TargetHost> candidates, string? pattern) =>
        string.IsNullOrEmpty(pattern)
            ? candidates
            : candidates.Where(target => TargetGlobMatcher.Matches(target, pattern)).ToArray();
}
