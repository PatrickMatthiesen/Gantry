using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;

namespace Gantry.Engine;

internal sealed class TargetSelection
{
    private readonly IReadOnlyList<TargetHost> _inventory;
    private readonly TargetOs? _os;
    private readonly IReadOnlyDictionary<string, TargetHost>? _osInventory;
    private readonly IReadOnlyDictionary<string, TargetHost>? _osTargets;
    private TargetSelection? _linux;
    private TargetSelection? _windows;

    public TargetSelection(EngineRequest request)
        : this(request.Environment.Targets, Filter(request.Environment.Targets, request.TargetFilter),
            !string.IsNullOrEmpty(request.TargetFilter), active: true) { }

    private TargetSelection(IReadOnlyList<TargetHost> inventory, IReadOnlyList<TargetHost> targets,
        bool filtered, bool active, TargetOs? os = null)
    {
        _inventory = inventory;
        _os = os;
        Targets = targets;
        Filtered = filtered;
        IsActive = active;
        if (os is not null)
        {
            _osInventory = Index(inventory);
            _osTargets = filtered ? Index(targets) : _osInventory;
        }
    }

    private static Dictionary<string, TargetHost> Index(IReadOnlyList<TargetHost> targets)
    {
        // The checker still visits branches after reporting TARGET_DUPLICATE.
        var index = new Dictionary<string, TargetHost>(targets.Count, StringComparer.Ordinal);
        foreach (var target in targets)
            index.TryAdd(target.Id, target);
        return index;
    }

    public IReadOnlyList<TargetHost> Targets { get; }
    public bool Filtered { get; }
    public bool IsActive { get; }

    public TargetSelection ForOs(TargetOs os, bool active = true)
    {
        if (!active || !IsActive)
            return WithoutTargets();

        if (_os is { } current)
            return current == os ? this : WithoutTargets();

        return os == TargetOs.Linux
            ? _linux ??= RestrictTo(os)
            : _windows ??= RestrictTo(os);
    }

    private TargetSelection RestrictTo(TargetOs os)
    {
        var selector = new OsSelector(os);
        var inventory = selector.Resolve(_inventory);
        var targets = Filtered ? selector.Resolve(Targets) : inventory;
        return new TargetSelection(inventory, targets, Filtered, active: true, os: os);
    }

    public TargetSelection WithoutTargets() => new([], [], Filtered, active: false);

    public IReadOnlyList<TargetHost> Resolve(TargetSelector selector) => Resolve(selector, Targets, _osTargets);

    public IReadOnlyList<TargetHost> ResolveUnfiltered(TargetSelector selector) =>
        Resolve(selector, _inventory, _osInventory);

    private IReadOnlyList<TargetHost> Resolve(TargetSelector selector, IReadOnlyList<TargetHost> inventory,
        IReadOnlyDictionary<string, TargetHost>? osTargets)
    {
        if (!IsActive)
            return [];

        var matches = selector.Resolve(inventory);
        if (osTargets is null || ReferenceEquals(matches, inventory))
            return matches;

        // Keep custom selectors within the branch's inventory as well.
        var scoped = new List<TargetHost>(matches.Count);
        foreach (var target in matches)
            if (osTargets.TryGetValue(target.Id, out var eligible))
                scoped.Add(eligible);
        return scoped;
    }

    public IReadOnlyList<TargetHost> Resolve(ScopeNode scope) =>
        scope.Export is null ? Resolve(scope.Targets) : ResolveExport(scope).Selected;

    public (IReadOnlyList<TargetHost> Producers, IReadOnlyList<TargetHost> Selected) ResolveExport(ScopeNode scope)
    {
        // A filter must not change the declared cardinality or membership of a producing scope.
        var producers = ResolveUnfiltered(scope.Targets);
        var selectedIds = Targets.Select(target => target.Id).ToHashSet(StringComparer.Ordinal);
        return (producers, producers.Where(target => selectedIds.Contains(target.Id)).ToArray());
    }

    private static IReadOnlyList<TargetHost> Filter(IReadOnlyList<TargetHost> candidates, string? pattern) =>
        string.IsNullOrEmpty(pattern)
            ? candidates
            : candidates.Where(target => TargetGlobMatcher.Matches(target, pattern)).ToArray();
}
