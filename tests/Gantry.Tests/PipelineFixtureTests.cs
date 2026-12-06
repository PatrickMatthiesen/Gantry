using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Testing;
using Gantry.Tests.Fixtures;
using Xunit;

namespace Gantry.Tests;

public sealed class PipelineFixtureTests
{
    private const string ConfigurationPath = "/etc/metrics/config";
    private const string CredentialsPath = "/etc/metrics/credentials";
    private const string AgentService = "metrics-agent";
    private const string VersionProbe = "metrics-agent --version";
    private const string Endpoint = "https://metrics.example.com";
    private static readonly SecretRef Credentials = new("vault", "metrics", "v2");

    [Fact]
    public async Task FactoryPlansWithoutMutatingAndAppliesToItsInventoryGroup()
    {
        var fixture = CreateFixture();
        var first = fixture.Target("metrics-01");
        var second = fixture.Target("metrics-02");
        var excluded = fixture.Target("db-01");

        var plan = await fixture.PlanAsync(MetricsProject.Build);

        plan.AssertSucceeded()
            .AssertChanged("metrics-01", "Write configuration")
            .AssertChanged("metrics-01", "Write credentials")
            .AssertChanged("metrics-01", "Start agent")
            .AssertStep("metrics-02", "Write configuration", PlanDisposition.NoChange)
            .AssertChanged("metrics-02", "Write credentials")
            .AssertStep("metrics-02", "Start agent", PlanDisposition.NoChange);
        Assert.DoesNotContain(plan.Steps, step => step.TargetId == "db-01");
        first.AssertFile(ConfigurationPath, "old configuration");
        first.AssertFileMissing(CredentialsPath);
        first.AssertService(AgentService, ServiceState.Stopped);
        first.AssertCommandInvoked(VersionProbe, count: 1);
        second.AssertFile(ConfigurationPath, Configuration("metrics-02"));
        second.AssertFileMissing(CredentialsPath);
        second.AssertService(AgentService, ServiceState.Running);
        excluded.AssertFileMissing(ConfigurationPath);
        Assert.Empty(excluded.Commands);

        var apply = await fixture.ApplyAsync(MetricsProject.Build);

        apply.AssertSucceeded()
            .AssertChanged("metrics-01", "Write configuration")
            .AssertChanged("metrics-01", "Write credentials")
            .AssertChanged("metrics-01", "Start agent")
            .AssertStep("metrics-02", "Write configuration", StepOutcome.Unchanged)
            .AssertChanged("metrics-02", "Write credentials")
            .AssertStep("metrics-02", "Start agent", StepOutcome.Unchanged);
        Assert.DoesNotContain(apply.Steps, step => step.TargetId == "db-01");
        first.AssertFile(ConfigurationPath, Configuration("metrics-01"));
        first.AssertFile(CredentialsPath, "fake-version-2");
        first.AssertService(AgentService, ServiceState.Running);
        // Apply runs an internal preflight plan before executing the pipeline.
        first.AssertCommandInvoked(VersionProbe, count: 3);
        second.AssertFile(ConfigurationPath, Configuration("metrics-02"));
        second.AssertFile(CredentialsPath, "fake-version-2");
        second.AssertService(AgentService, ServiceState.Running);
        second.AssertCommandInvoked(VersionProbe, count: 3);
        excluded.AssertFileMissing(ConfigurationPath);
        excluded.AssertFileMissing(CredentialsPath);
        Assert.Empty(excluded.Commands);

        var unchanged = await fixture.ApplyAsync(MetricsProject.Build);

        unchanged.AssertSucceeded();
        Assert.DoesNotContain(unchanged.Steps, step => step.Outcome == StepOutcome.Changed);
        unchanged.AssertStep("metrics-01", "Write configuration", StepOutcome.Unchanged)
            .AssertStep("metrics-01", "Write credentials", StepOutcome.Unchanged)
            .AssertStep("metrics-01", "Start agent", StepOutcome.Unchanged);
        first.AssertCommandInvoked(VersionProbe, count: 5);
    }

    [Fact]
    public async Task IdempotencyHelperRunsTwoAppliesAgainstTheSameTargetState()
    {
        var fixture = CreateFixture();
        var pipeline = MetricsProject.Build(new Dictionary<string, object?>
        {
            ["endpoint"] = Endpoint,
            ["credentials"] = Credentials
        });

        var secondApply = await fixture.AssertIdempotentAsync(pipeline);

        secondApply.AssertSucceeded()
            .AssertStep("metrics-01", "Write configuration", StepOutcome.Unchanged)
            .AssertStep("metrics-01", "Write credentials", StepOutcome.Unchanged)
            .AssertStep("metrics-01", "Start agent", StepOutcome.Unchanged);
        fixture.Target("metrics-01").AssertCommandInvoked(VersionProbe, count: 4);
        fixture.Target("metrics-01").AssertFile(CredentialsPath, "fake-version-2");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnhandledReadCommandFailsPlanAndApplyEvenWithoutAPipelineAssertion(bool usePredicate)
    {
        var fixture = new PipelineFixture().WithTarget(Linux("a", "metrics"));
        const string script = "metrics-agent --check-config";
        if (usePredicate)
            fixture.Target("a").WithCommandResponse(command => command.Script == script && command.Timeout == TimeSpan.FromSeconds(5),
                new CommandResult(0, "", ""));
        var pipeline = PipelineBuilder.Build("probe", graph =>
            graph.Scope(new AllTargets(), scope => scope.ReadExec(new ShellCommand(script), name: "Check config")));

        var plan = await fixture.PlanAsync(pipeline);
        Assert.False(plan.Succeeded);
        Assert.Contains(plan.Diagnostics, diagnostic => diagnostic.Code == "UNHANDLED_COMMAND");
        Assert.Throws<InvalidOperationException>(() => plan.AssertSucceeded());

        var apply = await fixture.ApplyAsync(pipeline);
        Assert.False(apply.Succeeded);
        Assert.Contains(apply.Diagnostics, diagnostic => diagnostic.Code == "UNHANDLED_COMMAND");
        Assert.Throws<InvalidOperationException>(() => apply.AssertSucceeded());
        fixture.Target("a").AssertCommandInvoked(script, count: 2);
    }

    [Fact]
    public async Task UnhandledApplyOnlyCommandIsDeferredDuringPlanButFailsApply()
    {
        var fixture = new PipelineFixture().WithTarget(Linux("a", "metrics"));
        const string script = "metrics-agent --reload";
        var pipeline = PipelineBuilder.Build("reload", graph =>
            graph.Scope(new AllTargets(), scope => scope.ExecWrite(new ShellCommand(script), name: "Reload config")));

        var plan = await fixture.PlanAsync(pipeline);
        plan.AssertSucceeded().AssertStep("a", "Reload config", PlanDisposition.Deferred);
        Assert.DoesNotContain(fixture.Target("a").Commands, command => command.Script == script);

        var apply = await fixture.ApplyAsync(pipeline);
        Assert.False(apply.Succeeded);
        Assert.Throws<InvalidOperationException>(() => apply.AssertSucceeded());
        fixture.Target("a").AssertCommandInvoked(script, count: 1);
    }

    [Fact]
    public async Task IdempotencyHelperRejectsACommandThatChangesOnEveryApply()
    {
        const string script = "metrics-agent --reload";
        var fixture = new PipelineFixture().WithTarget(Linux("a", "metrics"),
            target => target.WithCommandResponse(script, new CommandResult(0, "", "")));
        var pipeline = PipelineBuilder.Build("reload", graph =>
            graph.Scope(new AllTargets(), scope => scope.ExecWrite(new ShellCommand(script), name: "Reload config")));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.AssertIdempotentAsync(pipeline));

        Assert.Contains("Reload config", error.Message);
        fixture.Target("a").AssertCommandInvoked(script, count: 2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StrictModeRejectsAnUnhandledCommandEvenWhenThePipelineRecovers(bool usePredicate)
    {
        const string script = "metrics-agent --reload";
        var fixture = new PipelineFixture().WithTarget(Linux("a", "metrics"));
        var target = fixture.Target("a");
        if (usePredicate)
            target.WithCommandResponse(command => command.Script == script && command.Timeout == TimeSpan.FromSeconds(5),
                new CommandResult(0, "", ""));
        var pipeline = PipelineBuilder.Build("reload", graph =>
            graph.Scope(new AllTargets(),
                scope => scope.ExecWrite(new ShellCommand(script), name: "Reload config"),
                onFailure: StepBuilder.Rescue(rescue => rescue.Assert(true), RescueReport.Recovered)));

        var unhandled = await fixture.ApplyAsync(pipeline);

        Assert.Contains(unhandled.Steps, step => step.Outcome == StepOutcome.Recovered);
        Assert.Contains(unhandled.Diagnostics, diagnostic => diagnostic.Code == "UNHANDLED_COMMAND");
        Assert.Throws<InvalidOperationException>(() => unhandled.AssertSucceeded());

        var failure = new CommandResult(1, "", "reload failed");
        if (usePredicate)
            target.WithCommandResponse(command => command.Script == script, failure);
        else
            target.WithCommandResponse(script, failure);
        var configuredFailure = await fixture.ApplyAsync(pipeline);

        configuredFailure.AssertSucceeded();
        Assert.Contains(configuredFailure.Steps, step => step.Outcome == StepOutcome.Recovered);
        Assert.DoesNotContain(configuredFailure.Diagnostics, diagnostic => diagnostic.Code == "UNHANDLED_COMMAND");
        target.AssertCommandInvoked(command => command.Script == script, count: 2);
    }

    [Theory]
    [InlineData("ghp_fixture1234", false, false)]
    [InlineData("ordinary-fixture-secret", true, false)]
    [InlineData("ordinary-fixture-secret", true, true)]
    public async Task ThrowingPredicateFailsFixtureEvenWhenThePipelineRecovers(string targetId, bool configureSecret, bool replaceSecret)
    {
        const string script = "metrics-agent --reload";
        const string privateDetail = "private predicate exception detail";
        var fixture = new PipelineFixture().WithTarget(Linux(targetId, "metrics"));
        var reference = new SecretRef("vault", "redaction-test");
        if (configureSecret)
            fixture.WithSecret(reference, targetId);
        var target = fixture.Target(targetId);
        var shouldThrow = true;
        target.WithCommandResponse(command => command.Script == script &&
            (shouldThrow ? throw new InvalidOperationException(privateDetail) : false), new CommandResult(0, "", ""));
        target.WithCommandResponse(script, new CommandResult(0, "", ""));
        var pipeline = PipelineBuilder.Build("reload", graph =>
        {
            if (configureSecret)
                graph.WriteSecretFile(graph.Platform.Linux("/secret"), reference,
                    graph.Platform.Linux(new PosixFileAccess(null, null, UnixFileMode.UserRead | UnixFileMode.UserWrite)));
            graph.Scope(new AllTargets(),
                scope => scope.ExecWrite(new ShellCommand(script), name: "Reload config"),
                onFailure: StepBuilder.Rescue(rescue => rescue.Assert(true), RescueReport.Recovered));
        });

        const string replacement = "replacement-fixture-secret";
        var failed = await fixture.ApplyAsync(_ =>
        {
            if (replaceSecret)
                fixture.WithSecret(reference, replacement);
            return pipeline;
        });

        Assert.Contains(failed.Steps, step => step.Outcome == StepOutcome.Recovered);
        var diagnostic = Assert.Single(failed.Diagnostics, item => item.Code == "COMMAND_PREDICATE_FAILED");
        Assert.Contains(configureSecret ? "'[REDACTED]'" : "'[redacted]'", diagnostic.Message);
        Assert.DoesNotContain(failed.Diagnostics, item => item.Message.Contains(privateDetail, StringComparison.Ordinal));
        Assert.DoesNotContain(failed.Diagnostics, item => item.Message.Contains(targetId, StringComparison.Ordinal));
        var error = Assert.Throws<InvalidOperationException>(() => failed.AssertSucceeded());
        Assert.DoesNotContain(targetId, error.Message);
        if (configureSecret)
            target.AssertFile("/secret", targetId);

        shouldThrow = false;
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded();
        if (replaceSecret)
            target.AssertFile("/secret", replacement);
    }

    [Fact]
    public async Task IdempotencyHelperRebuildsTheFactoryForEachApply()
    {
        var fixture = new PipelineFixture().WithTarget(Linux("a", "metrics"));
        var builds = 0;
        Pipeline Build(IReadOnlyDictionary<string, object?> inputs)
        {
            var content = System.Text.Encoding.UTF8.GetBytes($"build {++builds}");
            return PipelineBuilder.Build("changing factory", graph =>
                graph.Scope(new AllTargets(), scope => scope.WriteFile(
                    scope.Platform.Linux(ConfigurationPath), content, name: "Write configuration")));
        }

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.AssertIdempotentAsync(Build));

        Assert.Contains("Write configuration", error.Message);
        Assert.Equal(2, builds);
        fixture.Target("a").AssertFile(ConfigurationPath, "build 2");
    }

    [Fact]
    public async Task SecretFixtureRejectsProviderIdsThatDifferOnlyByCase()
    {
        var fixture = CreateFixture();

        Assert.Throws<ArgumentException>(() =>
            fixture.WithSecret(new SecretRef("Vault", "metrics", "v2"), "wrong value"));

        var apply = await fixture.ApplyAsync(MetricsProject.Build);

        apply.AssertSucceeded();
        fixture.Target("metrics-01").AssertFile(CredentialsPath, "fake-version-2");
        fixture.Target("metrics-02").AssertFile(CredentialsPath, "fake-version-2");
    }

    [Fact]
    public async Task AssertionsRejectIncorrectStepAndTargetExpectations()
    {
        var fixture = CreateFixture();
        var plan = await fixture.PlanAsync(MetricsProject.Build);

        plan.AssertSucceeded();
        Assert.Throws<InvalidOperationException>(() => plan.AssertChanged("metrics-02", "Write configuration"));
        Assert.Throws<InvalidOperationException>(() => plan.AssertStep("db-01", "Write configuration", PlanDisposition.Change));
        Assert.Throws<InvalidOperationException>(() => fixture.Target("metrics-01").AssertFile(ConfigurationPath, "wrong content"));
        Assert.Throws<InvalidOperationException>(() => fixture.Target("metrics-01").AssertFileMissing(ConfigurationPath));
        Assert.Throws<InvalidOperationException>(() => fixture.Target("metrics-01").AssertService(AgentService, ServiceState.Running));
        Assert.Throws<InvalidOperationException>(() => fixture.Target("metrics-01").AssertCommandInvoked(VersionProbe, count: 2));

        var apply = await fixture.ApplyAsync(MetricsProject.Build);
        apply.AssertSucceeded();
        Assert.Throws<InvalidOperationException>(() => apply.AssertChanged("metrics-02", "Write configuration"));
        Assert.Throws<InvalidOperationException>(() => apply.AssertStep("metrics-01", "Missing step", StepOutcome.Changed));
    }

    private static PipelineFixture CreateFixture() => new PipelineFixture()
        .WithInput("endpoint", Endpoint)
        .WithInput("credentials", Credentials)
        .WithSecret(new SecretRef("vault", "metrics"), "fake-latest")
        .WithSecret(Credentials, "fake-version-2")
        .WithTarget(Linux("metrics-01", "metrics"), target => target
            .WithFile(ConfigurationPath, "old configuration")
            .WithService(AgentService, ServiceState.Stopped)
            .WithCommandResponse(VersionProbe, new CommandResult(0, "1.4.0\n", "")))
        .WithTarget(Linux("metrics-02", "metrics"), target => target
            .WithFile(ConfigurationPath, Configuration("metrics-02"))
            .WithService(AgentService, ServiceState.Running)
            .WithCommandResponse(VersionProbe, new CommandResult(0, "1.4.0\n", "")))
        .WithTarget(Linux("db-01", "database"));

    private static TargetHost Linux(string id, string group) =>
        new(id, $"{id}.example.com", TargetOs.Linux)
        {
            Groups = [group],
            Variables = new Dictionary<string, object?> { ["fqdn"] = $"{id}.example.com" }
        };

    private static string Configuration(string id) => $"endpoint={Endpoint}\nhost={id}.example.com\n";
}
