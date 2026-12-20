using System.Collections.Immutable;
using Gantry.Core.Ir;
using Gantry.Core.Model;

namespace Gantry.Core.Dsl;

public abstract partial class StepBuilder
{
    /// <summary>Reconciles each target with the operation selected from its effective inventory entry.</summary>
    /// <remarks>
    /// Each variant must add one standalone reconcile with a static probe and no dependencies.
    /// The selector runs during offline validation. It must be pure and return an exact variant key or null.
    /// Supply only constant, user-facing guidance in <paramref name="selectionHint"/>. Validation displays it when selection fails.
    /// </remarks>
    public ValueRef<ChangeResult> ReconcileByTarget(string kind, string name,
        IReadOnlyDictionary<string, Action<StepBuilder>> variants, Func<TargetHost, string?> select,
        string? selectionHint = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(variants);
        ArgumentNullException.ThrowIfNull(select);
        var nodes = ImmutableDictionary.CreateBuilder<string, ReconcileNode>(StringComparer.Ordinal);
        foreach (var (key, build) in variants)
        {
            if (string.IsNullOrWhiteSpace(key) || key.Any(char.IsControl) || build is null)
                throw new ArgumentException("Each reconcile variant requires a valid key and a builder callback.", nameof(variants));

            var builder = new VariantBuilder();
            build(builder);
            if (builder.Snapshot() is not [ReconcileNode { Probe.Reference: null, Dependencies.Count: 0 } reconcile])
                throw new ArgumentException("Each variant must add one reconcile with a static probe and no dependencies.", nameof(variants));

            if (reconcile.Name.Any(char.IsControl))
                throw new ArgumentException("Reconcile variant names must not contain control characters.", nameof(variants));

            nodes.Add(key, reconcile);
        }

        return AddOutput<ChangeResult>(name, name,
            output => new ReconcileByTargetNode(output.Name, kind, nodes.ToImmutable(), select, output, selectionHint));
    }

    private sealed class VariantBuilder : StepBuilder { }
}
