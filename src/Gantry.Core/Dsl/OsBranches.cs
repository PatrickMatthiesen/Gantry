using Gantry.Core.Ir;

namespace Gantry.Core.Dsl;

public abstract partial class StepBuilder
{
    /// <summary>Runs each supplied branch on targets with the corresponding inventory operating system.</summary>
    public void WhenOs(
        Action<ScopeBuilder>? linux = null,
        Action<ScopeBuilder>? windows = null,
        string? name = null)
    {
        if (linux is null && windows is null)
            throw new ArgumentException("At least one OS branch is required.");

        AddStep(new WhenNode(StepName(name, "When OS"), true,
            linux is null ? [] : BuildBlock(new ScopeBuilder(), linux),
            windows is null ? [] : BuildBlock(new ScopeBuilder(), windows))
        {
            IsOsBranch = true
        });
    }
}
