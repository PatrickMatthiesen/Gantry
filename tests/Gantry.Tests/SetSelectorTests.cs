using Gantry.Core.Ir;
using Gantry.Core.Model;
using Xunit;

namespace Gantry.Tests;

public sealed class SetSelectorTests
{
    [Fact]
    public void IntersectRequiresAtLeastTwoNonNullOperandsAndCopiesTheCollection()
    {
        var all = new AllTargets();
        var web = new GroupSelector("web");

        Assert.Throws<ArgumentNullException>(() => new IntersectSelector((IEnumerable<TargetSelector>)null!));
        Assert.Throws<ArgumentException>(() => new IntersectSelector());
        Assert.Throws<ArgumentException>(() => new IntersectSelector(all));
        Assert.Throws<ArgumentException>(() => new IntersectSelector(all, null!));

        TargetSelector[] operands = [all, web];
        var intersection = new IntersectSelector(operands);
        operands[1] = new HostSelector("replacement");

        Assert.Equal(new TargetSelector[] { all, web }, intersection.Selectors);
    }

    [Fact]
    public void ExceptRequiresBothOperands()
    {
        var all = new AllTargets();
        var web = new GroupSelector("web");

        Assert.Throws<ArgumentNullException>(() => new ExceptSelector(null!, web));
        Assert.Throws<ArgumentNullException>(() => new ExceptSelector(all, null!));

        var difference = new ExceptSelector(all, web);
        Assert.Same(all, difference.Include);
        Assert.Same(web, difference.Exclude);
    }

    [Theory]
    [InlineData("missing", 0)]
    [InlineData("web", 2)]
    public void EvaluatesCardinalityOperandsEvenAfterTheResultBecomesEmpty(string group, int count)
    {
        TargetHost[] inventory = [Host("b", "web"), Host("a", "web")];
        var all = new AllTargets();
        var empty = new HostSelector("missing");
        var exactlyOne = new ExactlyOneSelector(new GroupSelector(group));
        var intersection = new IntersectSelector(all, empty, exactlyOne);
        var difference = new ExceptSelector(empty, exactlyOne);

        Assert.Contains($"requires exactly one target, found {count}",
            Assert.Throws<InvalidOperationException>(() => intersection.Resolve(inventory)).Message);
        Assert.Contains($"requires exactly one target, found {count}",
            Assert.Throws<InvalidOperationException>(() => difference.Resolve(inventory)).Message);
    }

    [Fact]
    public void NestedSetSelectorsUseOrdinalIdsAndGroupsAndReturnFirstInventoryEntriesInOrder()
    {
        var z = Host("z", "web", "prod");
        var upper = Host("A", "web", "prod");
        var lower = Host("a", "web", "prod");
        var duplicate = Host("z", "web", "prod") with { Address = "duplicate.example.test" };
        var wrongCase = Host("wrong-case", "Web", "prod");
        var staging = Host("staging", "web", "stage");
        TargetHost[] inventory = [z, upper, lower, duplicate, wrongCase, staging];
        var intersection = new IntersectSelector(
            new UnionSelector(new HostSelector("a"), new HostSelector("A"), new GroupSelector("web"),
                new HostSelector("wrong-case")),
            new GroupSelector("prod"),
            new GroupSelector("web"));
        var difference = new ExceptSelector(intersection,
            new IntersectSelector(new GroupSelector("prod"), new HostSelector("A")));

        Assert.Collection(intersection.Resolve(inventory), host => Assert.Same(z, host),
            host => Assert.Same(upper, host), host => Assert.Same(lower, host));
        Assert.Collection(difference.Resolve(inventory), host => Assert.Same(z, host),
            host => Assert.Same(lower, host));
    }

    [Fact]
    public void SelectorTextShowsOperandBoundariesAndEscapesQuotedNames()
    {
        var selector = new ExceptSelector(
            new IntersectSelector(new GroupSelector("prod"),
                new UnionSelector(new GroupSelector("canary's, blue"), new HostSelector(@"web\east"))),
            new ExactlyOneSelector(new HostSelector("held")));

        Assert.Equal(
            """except(intersect(group 'prod', union(group 'canary\'s, blue', host 'web\\east')), exactly one(host 'held'))""",
            selector.ToString());
    }

    private static TargetHost Host(string id, params string[] groups) =>
        new(id, $"{id}.example.test", TargetOs.Linux) { Groups = groups };
}
