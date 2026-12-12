using System.Text;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Engine;
using Gantry.Samples.AnsibleMigration;
using Gantry.Testing;
using Xunit;

namespace Gantry.Tests;

public sealed class AnsibleMigrationTests
{
    private const string Web = "web-01";
    private const string ConfigPath = "/etc/nginx/conf.d/gantry-example.conf";
    private const string Write = "Write nginx configuration";
    private const string Guard = "Check nginx configuration change";
    private const string Reload = "Reload nginx on change";
    private const string PreviousConfig = "# previous config\n";
    private static readonly string ExpectedConfig = """
        server {
            listen 8080;
            server_name migrated.example.test;

            location / {
                return 200 "Migrated to Gantry\n";
            }
        }

        """.ReplaceLineEndings("\n");

    [Fact]
    public async Task NginxPlansWithoutWritesAndReloadsOnlyOnTheFirstApply()
    {
        var fixture = CreateFixture();
        var target = fixture.Target(Web).WithFile(ConfigPath, PreviousConfig).WithService("nginx", ServiceState.Running);
        var excluded = fixture.Target("db-01").WithFile(ConfigPath, PreviousConfig).WithService("nginx", ServiceState.Running);
        var pipeline = NginxPipeline.Build();

        var plan = await fixture.PlanAsync(pipeline);
        plan.AssertSucceeded().AssertChanged(Web, Write)
            .AssertStep(Web, Guard, PlanDisposition.Deferred)
            .AssertStep(Web, Reload, PlanDisposition.Deferred);
        Assert.All(plan.Steps, step => Assert.Equal(Web, step.TargetId));
        target.AssertFile(ConfigPath, PreviousConfig);
        target.AssertService("nginx", ServiceState.Running);
        Assert.Empty(target.ServiceActions);

        var first = await fixture.ApplyAsync(pipeline);
        first.AssertSucceeded().AssertChanged(Web, Write).AssertChanged(Web, Reload);
        Assert.All(first.Steps, step => Assert.Equal(Web, step.TargetId));
        target.AssertFile(ConfigPath, ExpectedConfig);
        Assert.Equal(("nginx", ServiceAction.Reload), Assert.Single(target.ServiceActions));

        var second = await fixture.ApplyAsync(pipeline);
        second.AssertSucceeded().AssertStep(Web, Write, StepOutcome.Unchanged);
        Assert.All(second.Steps, step => Assert.Equal(Web, step.TargetId));
        Assert.DoesNotContain(second.Steps, step => step.Path[^1] == Reload);
        Assert.DoesNotContain(second.Steps, step => step.Outcome == StepOutcome.Changed);
        target.AssertFile(ConfigPath, ExpectedConfig);
        target.AssertService("nginx", ServiceState.Running);
        Assert.Equal(("nginx", ServiceAction.Reload), Assert.Single(target.ServiceActions));
        excluded.AssertFile(ConfigPath, PreviousConfig);
        excluded.AssertService("nginx", ServiceState.Running);
        Assert.Empty(excluded.ServiceActions);
        Assert.Empty(excluded.Commands);
    }

    [Fact]
    public async Task UnchangedConfigLeavesStoppedNginxStopped()
    {
        var fixture = CreateFixture();
        var target = fixture.Target(Web).WithFile(ConfigPath, ExpectedConfig).WithService("nginx", ServiceState.Stopped);

        var apply = await fixture.ApplyAsync(NginxPipeline.Build());
        apply.AssertSucceeded().AssertStep(Web, Write, StepOutcome.Unchanged);
        Assert.DoesNotContain(apply.Steps, step => step.Path[^1] == Reload);
        target.AssertService("nginx", ServiceState.Stopped);
        Assert.Empty(target.ServiceActions);
    }

    [Fact]
    public async Task ChangedConfigStartsStoppedNginx()
    {
        var fixture = CreateFixture();
        var target = fixture.Target(Web).WithFile(ConfigPath, PreviousConfig).WithService("nginx", ServiceState.Stopped);

        var apply = await fixture.ApplyAsync(NginxPipeline.Build());
        apply.AssertSucceeded().AssertChanged(Web, Write).AssertChanged(Web, Reload);
        target.AssertFile(ConfigPath, ExpectedConfig);
        target.AssertService("nginx", ServiceState.Running);
        Assert.Equal(("nginx", ServiceAction.Start), Assert.Single(target.ServiceActions));
    }

    [Theory]
    [InlineData("root", UnixFileMode.UserRead | UnixFileMode.UserWrite)]
    [InlineData("daemon", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead)]
    public async Task MetadataOnlyDriftReloadsNginx(string group, UnixFileMode mode)
    {
        var fixture = CreateFixture();
        var target = fixture.Target(Web).WithFile(ConfigPath, ExpectedConfig).WithService("nginx", ServiceState.Running);
        var seed = PipelineBuilder.Build("seed", graph =>
            graph.Scope(new HostSelector(Web), scope =>
                scope.WriteFile(scope.Platform.Linux(ConfigPath),
                    new ReadOnlyMemory<byte>(Encoding.UTF8.GetBytes(ExpectedConfig)),
                    scope.Platform.Linux(new PosixFileAccess("root", group, mode)), name: "Set file metadata")));
        (await fixture.ApplyAsync(seed)).AssertSucceeded().AssertChanged(Web, "Set file metadata");
        target.AssertFile(ConfigPath, ExpectedConfig);

        var pipeline = NginxPipeline.Build();
        var first = await fixture.ApplyAsync(pipeline);
        first.AssertSucceeded().AssertChanged(Web, Write).AssertChanged(Web, Reload);
        target.AssertFile(ConfigPath, ExpectedConfig);
        Assert.Equal(("nginx", ServiceAction.Reload), Assert.Single(target.ServiceActions));

        var second = await fixture.ApplyAsync(pipeline);
        second.AssertSucceeded().AssertStep(Web, Write, StepOutcome.Unchanged);
        Assert.DoesNotContain(second.Steps, step => step.Path[^1] == Reload);
        Assert.Single(target.ServiceActions);
    }

    private static PipelineFixture CreateFixture()
    {
        var sample = Path.Combine(AppContext.BaseDirectory, "Fixtures", "AnsibleMigration");
        var environment = Assert.Single(new SolutionLoader().Load(sample).Environments);
        return new PipelineFixture(environment);
    }
}
