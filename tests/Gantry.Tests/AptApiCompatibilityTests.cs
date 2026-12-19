using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Modules.Apt;
using Xunit;

namespace Gantry.Tests;

public sealed class AptApiCompatibilityTests
{
    [Fact]
    public void OriginalOverloadsBindToMethodGroups()
    {
        Func<StepBuilder, string, AptPackageState, string?, bool, bool, bool, bool, string?, ValueRef<ChangeResult>>
            ensurePackage = AptPackageExtensions.EnsureAptPackage;
        Func<StepBuilder, IEnumerable<string>, AptPackageState, bool, bool, bool, bool, string?, ValueRef<ChangeResult>>
            ensurePackages = AptPackageExtensions.EnsureAptPackages;
        Func<StepBuilder, IReadOnlyDictionary<string, string>, bool, bool, string?, ValueRef<ChangeResult>>
            ensureVersions = AptPackageExtensions.EnsureAptPackages;
        Func<StepBuilder, AptUpgradeMode, bool, bool, bool, string?, ValueRef<ChangeResult>>
            ensureUpgrade = AptSystemUpgradeExtensions.EnsureAptSystemUpgrade;

        Delegate[] overloads = [ensurePackage, ensurePackages, ensureVersions, ensureUpgrade];
        Assert.All(overloads, overload =>
            Assert.All(overload.Method.GetParameters(), parameter => Assert.False(parameter.IsOptional)));
    }
}
