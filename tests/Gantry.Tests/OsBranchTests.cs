using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Engine;
using Gantry.Engine.Testing;
using Gantry.Secrets;
using Xunit;

namespace Gantry.Tests;

public sealed class OsBranchTests
{
    [Fact]
    public void OsSelectorComposesAndPreservesInventoryOrder()
    {
        TargetHost[] targets =
        [
            Host("linux-z", TargetOs.Linux, "app"),
            Host("windows", TargetOs.Windows, "app"),
            Host("linux-b", TargetOs.Linux, "other"),
            Host("linux-a", TargetOs.Linux, "app")
        ];
        var linux = new OsSelector(TargetOs.Linux);
        var apps = new IntersectSelector(new GroupSelector("app"), linux);

        Assert.Equal(["linux-z", "linux-b", "linux-a"], linux.Resolve(targets).Select(target => target.Id));
        Assert.Equal(["linux-z", "linux-a"], apps.Resolve(targets).Select(target => target.Id));
        Assert.Equal("windows", Assert.Single(new ExceptSelector(new AllTargets(), linux).Resolve(targets)).Id);
        Assert.Equal("intersect(group 'app', os 'linux')", apps.ToString());
    }

    [Fact]
    public void WhenOsRequiresAtLeastOneBranch()
    {
        var builder = new PipelineBuilder("empty");

        Assert.Throws<ArgumentException>(() => builder.WhenOs());
    }

    [Fact]
    public async Task MixedOsBranchesUseTheirOwnProfilesAndNestedSelectorInventories()
    {
        var fixture = new Fixture(
            Host("linux", TargetOs.Linux, "entry"),
            Host("windows", TargetOs.Windows, "entry"),
            Host("linux-extra", TargetOs.Linux, "extra"),
            Host("windows-extra", TargetOs.Windows, "extra"));
        var pipeline = PipelineBuilder.Build("mixed", graph =>
            graph.Scope(new GroupSelector("entry"), outer => outer.WhenOs(
                linux: branch => branch.Session("Linux shell", _ => { }, shell =>
                {
                    shell.WriteFile(shell.Platform.Linux("/main"), new byte[] { 1 }, name: "Linux file");
                    shell.Scope(new ExactlyOneSelector(new GroupSelector("extra")), extra =>
                        extra.WriteFile(extra.Platform.Linux("/extra"), new byte[] { 2 }, name: "Linux extra"));
                }, shell: ShellKind.Sh),
                windows: branch => branch.Session("Windows shell", _ => { }, shell =>
                    shell.WriteFile(shell.Platform.Windows(@"C:\main"), new byte[] { 3 }, name: "Windows file")))));
        var request = fixture.Request(pipeline);

        var check = await fixture.Engine.CheckAsync(request);
        Assert.True(check.Succeeded, string.Join("\n", check.Diagnostics));
        Assert.All(fixture.Hosts, host => Assert.Empty(host.Sessions));

        var inspection = PipelineInspector.Inspect(request);
        var branch = Assert.Single(Assert.Single(inspection.Tree).Body!);
        Assert.Equal("whenOs", branch.Kind);
        Assert.Equal(TargetOs.Linux, branch.ThenOs);
        Assert.Equal(TargetOs.Windows, branch.OtherwiseOs);
        var linux = Assert.Single(branch.Then!);
        Assert.Equal("linux", Assert.Single(linux.ShellByTarget!).Key);
        Assert.Equal(ShellKind.Pwsh, Assert.Single(Assert.Single(branch.Otherwise!).ShellByTarget!).Value);
        Assert.Equal("linux-extra", Assert.Single(Assert.Single(linux.Body!, node => node.Kind == "scope").TargetIds!));
        Assert.Equal(["linux", "windows", "linux-extra"], inspection.Targets.Select(target => target.Id));

        var apply = await fixture.Engine.ApplyAsync(request);
        Assert.True(apply.Succeeded, string.Join("\n", apply.Diagnostics));
        Assert.Equal("linux-extra", Assert.Single(apply.Steps, step => step.Path[^1] == "Linux extra").TargetId);
        Assert.Equal("windows", Assert.Single(apply.Steps, step => step.Path[^1] == "Windows file").TargetId);
        Assert.Empty(fixture.Hosts[3].Sessions);
    }

    [Fact]
    public async Task WindowsOnlyBranchDoesNotConnectLinuxTargets()
    {
        var fixture = new Fixture(Host("linux", TargetOs.Linux), Host("windows", TargetOs.Windows));
        var pipeline = PipelineBuilder.Build("windows only", graph =>
            graph.WhenOs(windows: branch => branch.Scope(new AllTargets(), scope => scope.Assert(true, name: "Windows"))));

        var plan = await fixture.Engine.PlanAsync(fixture.Request(pipeline));

        Assert.True(plan.Succeeded, string.Join("\n", plan.Diagnostics));
        Assert.Equal("windows", Assert.Single(plan.TargetIds));
        Assert.Equal("windows", Assert.Single(plan.Steps).TargetId);
        Assert.Empty(fixture.Hosts[0].Sessions);
    }

    [Fact]
    public async Task OrdinaryWhenStillValidatesBothBranchesOnTheEnclosingTargets()
    {
        var fixture = new Fixture(Host("linux", TargetOs.Linux), Host("windows", TargetOs.Windows));
        var pipeline = PipelineBuilder.Build("ordinary conditional", graph => graph.When(true,
            then => then.ReadFile(then.Platform.Linux("/linux"), name: "Linux file"),
            otherwise => otherwise.ReadFile(otherwise.Platform.Windows(@"C:\windows"), name: "Windows file")));

        var check = await fixture.Engine.CheckAsync(fixture.Request(pipeline));

        Assert.False(check.Succeeded);
        Assert.Contains(check.Diagnostics, diagnostic => diagnostic.Code == "PLATFORM_MISSING" &&
            diagnostic.Message.Contains("Then / Linux file has no Windows profile", StringComparison.Ordinal));
        Assert.Contains(check.Diagnostics, diagnostic => diagnostic.Code == "PLATFORM_MISSING" &&
            diagnostic.Message.Contains("Otherwise / Windows file has no Linux profile", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InactiveBranchAndEmptyOptionalScopeDoNotCollectNestedTargets()
    {
        var fixture = new Fixture(Host("linux", TargetOs.Linux), Host("windows", TargetOs.Windows));
        var pipeline = PipelineBuilder.Build("skipped scopes", graph =>
        {
            graph.Scope(new HostSelector("linux"), outer =>
            {
                outer.WhenOs(windows: branch =>
                    branch.Scope(new ExactlyOneSelector(new AllTargets()), scope => scope.Assert(true)),
                    name: "Inactive OS");
                outer.Assert(true, name: "Active Linux");
            });
            graph.Scope(new GroupSelector("missing"), outer =>
                outer.Scope(new HostSelector("windows"), nested => nested.Session("Skipped session",
                    _ => { }, session => session.ReadExec(session.Platform.Linux(new ShellCommand("never"))))), optional: true);
        });
        var request = fixture.Request(pipeline);

        var inspection = PipelineInspector.Inspect(request);
        Assert.Equal("linux", Assert.Single(inspection.Targets).Id);
        var skippedBranch = Assert.Single(inspection.Tree[0].Body!, node => node.Name == "Inactive OS");
        Assert.Empty(Assert.Single(skippedBranch.Otherwise!).TargetIds!);
        Assert.Empty(Assert.Single(inspection.Tree[1].Body!).TargetIds!);

        var plan = await fixture.Engine.PlanAsync(request);

        Assert.True(plan.Succeeded, string.Join("\n", plan.Diagnostics));
        Assert.Equal("linux", Assert.Single(plan.TargetIds));
        Assert.Equal("Active Linux", Assert.Single(plan.Steps).Path[^1]);
        Assert.Empty(fixture.Hosts[1].Sessions);
    }

    [Fact]
    public async Task DeferredConditionKeepsNestedOsBranchesOnTheirOwnTargets()
    {
        var fixture = new Fixture(Host("linux", TargetOs.Linux), Host("windows", TargetOs.Windows));
        var pipeline = PipelineBuilder.Build("deferred branch", graph =>
        {
            var pending = graph.WaitUntil(new ShellCommand("wait"), _ => true,
                TimeSpan.FromMilliseconds(10), TimeSpan.FromSeconds(1));
            graph.When(graph.Compute(pending, result => result.ExitCode == 0),
                then => then.WhenOs(linux: branch => branch.Scope(new AllTargets(), scope =>
                    scope.WriteFile(scope.Platform.Linux("/result"), new byte[] { 1 }, name: "Deferred Linux"))));
        });

        var plan = await fixture.Engine.PlanAsync(fixture.Request(pipeline));

        Assert.True(plan.Succeeded, string.Join("\n", plan.Diagnostics));
        var deferred = Assert.Single(plan.Steps, step => step.Path[^1] == "Deferred Linux");
        Assert.Equal("linux", deferred.TargetId);
        Assert.Contains("Linux", deferred.Path);
        Assert.Equal(PlanDisposition.Deferred, deferred.Disposition);
    }

    private static TargetHost Host(string id, TargetOs os, params string[] groups) =>
        new(id, id, os) { Groups = groups };

    private sealed class Fixture
    {
        private readonly EnvironmentConfig _environment;

        public Fixture(params TargetHost[] targets)
        {
            var transport = new InMemoryTargetTransport();
            Hosts = targets.Select(transport.AddHost).ToArray();
            Engine = new GantryEngine(transport, new CompositeSecretResolver([]));
            _environment = new EnvironmentConfig("os branches") { Targets = targets };
        }

        public InMemoryTarget[] Hosts { get; }
        public GantryEngine Engine { get; }

        public EngineRequest Request(Pipeline pipeline) => new(pipeline, _environment);
    }
}
