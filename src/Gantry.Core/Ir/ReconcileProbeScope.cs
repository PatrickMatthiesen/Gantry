using System.Collections.Immutable;

namespace Gantry.Core.Ir;

/// <summary>Limits which known filesystem mutations invalidate a reconcile probe during planning.</summary>
/// <remarks>
/// Files name individual paths. Directories also cover their descendants. Use target paths and prefer absolute
/// paths when known. Opaque mutations, service changes, pending reboots, shell state and declared dependencies
/// can still defer the probe.
/// </remarks>
public sealed class ReconcileProbeScope(IEnumerable<string>? files = null, IEnumerable<string>? directories = null)
{
    public ImmutableArray<string> Files { get; } = CopyPaths(files);
    public ImmutableArray<string> Directories { get; } = CopyPaths(directories);

    private static ImmutableArray<string> CopyPaths(IEnumerable<string>? paths)
    {
        if (paths is null)
            return [];

        return paths.Select(path =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            return path;
        }).ToImmutableArray();
    }
}
