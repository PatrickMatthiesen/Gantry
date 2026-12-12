using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Engine;
using Gantry.Testing;
using Xunit;

namespace Gantry.Tests;

public sealed class SelectorPipelineTests
{
    [Theory]
    [InlineData(true, "canray", "canary")]
    [InlineData(false, "canray-1", "canary-1")]
    public async Task UnknownExclusionFailsEvenWhenAnotherBranchSelectsTargets(
        bool useGroup, string typo, string known)
    {
        var fixture = new PipelineFixture()
            .WithTarget(Host("web-1", "web"))
            .WithTarget(Host("web-fallback"))
            .WithTarget(Host("canary-1", "web", "canary"))
            .WithTargetFilter("web-*");
        TargetSelector unknown = useGroup ? new GroupSelector(typo) : new HostSelector(typo);
        var selector = new UnionSelector(new HostSelector("web-fallback"),
            new IntersectSelector(new GroupSelector("web"),
                new ExceptSelector(new AllTargets(), new UnionSelector(new GroupSelector("canary"), unknown))));
        var pipeline = PipelineBuilder.Build("rollout", graph =>
            graph.Scope(selector, scope => scope.ExecWrite(new ShellCommand("deploy")), name: "Rollout"));

        var plan = await fixture.PlanAsync(pipeline);

        Assert.False(plan.Succeeded);
        Assert.Empty(plan.Steps);
        var diagnostic = Assert.Single(plan.Diagnostics);
        Assert.Equal("SELECTOR_EXCLUSION_UNKNOWN", diagnostic.Code);
        Assert.Contains("Rollout", diagnostic.Message);
        Assert.Contains($"'{typo}'", diagnostic.Message);
        Assert.Contains($"'{known}'", diagnostic.Suggestion);
    }

    [Fact]
    public async Task DispatchesCanaryBeforeRemainingProductionHosts()
    {
        var fixture = new PipelineFixture()
            .WithTarget(Host("web-z", "web", "prod"))
            .WithTarget(Host("canary", "web", "prod", "canary"))
            .WithTarget(Host("web-a", "web", "prod"))
            .WithTarget(Host("stage", "web", "stage"))
            .WithTarget(Host("database", "prod"));
        var productionWeb = new IntersectSelector(new GroupSelector("web"), new GroupSelector("prod"));
        var canary = new GroupSelector("canary");
        var pipeline = PipelineBuilder.Build("rollout", graph =>
        {
            graph.Scope(new IntersectSelector(productionWeb, canary),
                scope => scope.ExecWrite(new ShellCommand("deploy"), name: "Deploy canary"));
            graph.Scope(new ExceptSelector(productionWeb, canary),
                scope => scope.ExecWrite(new ShellCommand("deploy"), name: "Deploy remaining"),
                dispatch: new DispatchPolicy.Serial());
        });
        foreach (var id in new[] { "web-z", "canary", "web-a" })
            fixture.Target(id).WithCommandResponse("deploy", new CommandResult(0, "", ""));

        var apply = (await fixture.ApplyAsync(pipeline)).AssertSucceeded();

        Assert.Equal(new[]
        {
            ("canary", "Deploy canary"),
            ("web-z", "Deploy remaining"),
            ("web-a", "Deploy remaining")
        }, apply.Steps.Select(step => (step.TargetId, step.Path[^1])));
        Assert.Empty(fixture.Target("stage").Commands);
        Assert.Empty(fixture.Target("database").Commands);
    }

    [Fact]
    public async Task NestedSelectorCanExpandBeyondItsParentWithoutReenteringInactiveCohorts()
    {
        var environment = new EnvironmentConfig("test")
        {
            Targets =
            [
                Host("web-z", "web", "prod"),
                Host("web-a", "web", "prod"),
                Host("held", "web", "prod", "hold"),
                Host("stage", "web", "stage"),
                Host("database", "prod")
            ]
        };
        var fixture = new PipelineFixture(environment);
        var productionWeb = new IntersectSelector(new GroupSelector("web"), new GroupSelector("prod"));
        var pipeline = PipelineBuilder.Build("nested", graph =>
            graph.Scope(productionWeb, outer =>
            {
                outer.ExecWrite(new ShellCommand("before"), name: "Before");
                outer.Scope(new ExceptSelector(new GroupSelector("web"), new GroupSelector("hold")),
                    inner => inner.ExecWrite(new ShellCommand("deploy"), name: "Deploy"),
                    dispatch: new DispatchPolicy.Serial(), name: "Nested");
                outer.ExecWrite(new ShellCommand("after"), name: "After");
            }, dispatch: new DispatchPolicy.Serial(), name: "Outer"));
        var success = new CommandResult(0, "", "");
        foreach (var id in new[] { "web-z", "web-a", "held" })
            fixture.Target(id).WithCommandResponse("before", success).WithCommandResponse("after", success);
        foreach (var id in new[] { "web-z", "web-a", "stage" })
            fixture.Target(id).WithCommandResponse("deploy", success);

        var apply = (await fixture.ApplyAsync(pipeline)).AssertSucceeded();

        Assert.Equal(new[]
        {
            ("web-z", "Before"), ("web-z", "Deploy"), ("stage", "Deploy"), ("web-z", "After"),
            ("web-a", "Before"), ("web-a", "Deploy"), ("stage", "Deploy"), ("web-a", "After"),
            ("held", "Before"), ("stage", "Deploy"), ("held", "After")
        }, apply.Steps.Select(step => (step.TargetId, step.Path[^1])));

        var inspection = PipelineInspector.Inspect(new EngineRequest(pipeline, environment));
        var outer = Assert.Single(inspection.Tree);
        Assert.Equal(new[] { "web-z", "web-a", "held", "stage" }, inspection.Targets.Select(target => target.Id));
        Assert.Equal(new[] { "web-z", "web-a", "held" }, outer.TargetIds);
        var nested = Assert.Single(outer.Body!, node => node.Kind == "scope");
        Assert.Equal(new[] { "web-z", "web-a", "stage" }, nested.TargetIds);
    }

    [Fact]
    public async Task MapExportUsesSetMembershipAndRequiresAllProducersAfterFiltering()
    {
        var fixture = ExportFixture().WithTargetFilter("lab-*");
        var producers = ProductionProducers();
        IReadOnlyDictionary<string, string>? exported = null;
        var pipeline = PipelineBuilder.Build("collect", graph =>
        {
            var output = graph.ScopeOutputs(producers, scope =>
                scope.Compute(scope.Target(), target => target.Id, name: "Produce"));
            graph.LocalRead(output, (values, _) =>
            {
                exported = values;
                return ValueTask.FromResult(values.Count);
            });
        });

        var plan = (await fixture.PlanAsync(pipeline)).AssertSucceeded();
        Assert.Equal(new[] { "lab-a", "lab-z" }, plan.Steps.Where(step => step.Path[^1] == "Produce")
            .Select(step => step.TargetId).Order(StringComparer.Ordinal));
        Assert.NotNull(exported);
        Assert.Equal(new[] { "lab-a", "lab-z" }, exported.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("lab-a", exported["lab-a"]);
        Assert.Equal("lab-z", exported["lab-z"]);

        fixture.WithTargetFilter("lab-a");
        var rejected = await fixture.PlanAsync(pipeline);

        Assert.False(rejected.Succeeded);
        Assert.Empty(rejected.Steps);
        var diagnostic = Assert.Single(rejected.Diagnostics);
        Assert.Equal("SCOPE_EXPORT_TARGET_FILTER", diagnostic.Code);
        Assert.Contains("lab-z", diagnostic.Message);
    }

    [Fact]
    public async Task FilterCannotReduceASetSelectorToAValidScalarExport()
    {
        var fixture = ExportFixture().WithTargetFilter("lab-a");
        var pipeline = PipelineBuilder.Build("collect one", graph =>
            graph.ScopeOutput(ProductionProducers(), scope => scope.Compute(() => 1)));

        var plan = await fixture.PlanAsync(pipeline);

        Assert.False(plan.Succeeded);
        Assert.Empty(plan.Steps);
        var diagnostic = Assert.Single(plan.Diagnostics);
        Assert.Equal("SCOPE_EXPORT_CARDINALITY", diagnostic.Code);
        Assert.Contains("found 2", diagnostic.Message);
    }

    [Fact]
    public async Task ExportExclusionCardinalityUsesTheFullInventoryWhileRegularScopesUseTheFilter()
    {
        TargetHost[] targets = [Host("kept", "web"), Host("excluded", "web", "hold")];
        var environment = new EnvironmentConfig("test") { Targets = targets };
        var fixture = new PipelineFixture(environment).WithTargetFilter("kept");
        var selector = new ExceptSelector(new GroupSelector("web"),
            new ExactlyOneSelector(new GroupSelector("hold")));
        var pipeline = PipelineBuilder.Build("collect one", graph =>
            graph.ScopeOutput(selector, scope => scope.Compute(scope.Target(), target => target.Id, name: "Produce")));

        var plan = (await fixture.PlanAsync(pipeline)).AssertSucceeded();

        Assert.Equal("kept", Assert.Single(plan.Steps, step => step.Path[^1] == "Produce").TargetId);
        var inspection = PipelineInspector.Inspect(new EngineRequest(pipeline, environment) { TargetFilter = "kept" });
        Assert.Equal("kept", Assert.Single(inspection.Targets).Id);
        Assert.Equal("kept", Assert.Single(Assert.Single(inspection.Tree).TargetIds!));

        var regular = PipelineBuilder.Build("collect one", graph =>
            graph.Scope(selector, scope => scope.Compute(scope.Target(), target => target.Id)));
        var rejected = await fixture.PlanAsync(regular);

        Assert.False(rejected.Succeeded);
        Assert.Empty(rejected.Steps);
        var diagnostic = Assert.Single(rejected.Diagnostics, diagnostic => diagnostic.Code == "SELECTOR_CARDINALITY");
        Assert.Contains("group 'hold'", diagnostic.Message);
        Assert.Contains("found 0", diagnostic.Message);
    }

    private static PipelineFixture ExportFixture() => new PipelineFixture()
        .WithTarget(Host("lab-z", "web", "prod"))
        .WithTarget(Host("held", "web", "prod", "hold"))
        .WithTarget(Host("lab-stray", "web", "stage"))
        .WithTarget(Host("lab-a", "web", "prod"));

    private static ExceptSelector ProductionProducers() =>
        new(new IntersectSelector(new GroupSelector("web"), new GroupSelector("prod")), new GroupSelector("hold"));

    private static TargetHost Host(string id, params string[] groups) =>
        new(id, $"{id}.example.test", TargetOs.Linux) { Groups = groups };
}
