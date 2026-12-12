using System.Collections.Immutable;

namespace Gantry.Core.Ir;

public enum HostFactKind
{
    Architecture,
    TotalMemory,
    Distribution,
    OsVersion
}

public sealed record HostFactOutput(HostFactKind Kind, ValueRef Output);

/// <summary>Reads a group of facts about the current target.</summary>
public sealed record ReadHostFactsNode(string Name, ImmutableArray<HostFactOutput> Outputs) : IrNode(Name);
