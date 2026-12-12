using System.Runtime.InteropServices;
using Gantry.Core.Ir;

namespace Gantry.Core.Dsl;

public sealed partial class ScopeBuilder
{
    private HostFactsBuilder? _facts;

    /// <summary>Requests host facts at this point in the scope.</summary>
    public HostFactsBuilder Facts => _facts ??= new(this);
}

public sealed class HostFactsBuilder
{
    private readonly ScopeBuilder _scope;

    internal HostFactsBuilder(ScopeBuilder scope) => _scope = scope;

    /// <summary>Reads the target operating system architecture.</summary>
    public ValueRef<Architecture> Architecture() => _scope.AddHostFact<Architecture>(HostFactKind.Architecture);

    /// <summary>Reads the total memory visible to the target operating system, in bytes.</summary>
    public ValueRef<long> TotalMemory() => _scope.AddHostFact<long>(HostFactKind.TotalMemory);

    /// <summary>Reads the Linux distribution ID. Returns null when unavailable or on Windows.</summary>
    public ValueRef<string?> Distribution() => _scope.AddHostFact<string?>(HostFactKind.Distribution);

    /// <summary>Reads the Linux distribution version ID or the Windows OS version.</summary>
    /// <remarks>Returns null when the distribution does not provide a version ID.</remarks>
    public ValueRef<string?> OsVersion() => _scope.AddHostFact<string?>(HostFactKind.OsVersion);
}

public abstract partial class StepBuilder
{
    internal ValueRef<T> AddHostFact<T>(HostFactKind kind)
    {
        var output = new ValueRef<T>(kind.ToString());
        var fact = new HostFactOutput(kind, output);
        if (_steps.Count > 0 && _steps[^1] is ReadHostFactsNode previous)
            _steps[^1] = previous with { Outputs = previous.Outputs.Add(fact) };
        else
            AddStep(new ReadHostFactsNode("Read host facts", [fact]));
        return output;
    }
}
