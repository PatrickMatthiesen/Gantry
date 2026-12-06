using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Testing;
using Xunit;

namespace Gantry.Tests;

public sealed class TargetFixtureTests
{
    [Fact]
    public async Task PredicateMatchesScriptEnvironmentAndTimeoutDuringPlanAndApply()
    {
        var fixture = new PipelineFixture().WithTarget(new TargetHost("node", "node", TargetOs.Linux));
        var target = fixture.Target("node");
        var environment = new Dictionary<string, string> { ["MODE"] = "probe" };
        var timeout = TimeSpan.FromSeconds(10);
        var command = new ShellCommand("inspect node", environment, timeout);
        var response = new CommandResult(0, "ready", "status detail");
        Func<ShellCommand, bool> matches = candidate =>
            candidate.Script.StartsWith("inspect ", StringComparison.Ordinal) &&
            candidate.Environment?.GetValueOrDefault("MODE") == "probe" &&
            candidate.Timeout == timeout;
        target.WithCommandResponse(matches, response);

        var pipeline = ReadCommand(command, response);
        (await fixture.PlanAsync(pipeline)).AssertSucceeded();
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded();

        target.AssertCommandInvoked(matches);
        target.AssertCommandInvoked(matches, count: 3);
        target.AssertCommandInvoked(candidate => candidate.Script == "missing", count: 0);
        Assert.Throws<InvalidOperationException>(() => target.AssertCommandInvoked(matches, count: 2));
        Assert.Throws<InvalidOperationException>(() => target.AssertCommandInvoked(candidate => candidate.Script == "missing"));

        environment["MODE"] = "changed";
        target.AssertCommandInvoked(matches, count: 3);
        Assert.All(target.Commands, recorded => Assert.Equal("probe", recorded.Environment!["MODE"]));
    }

    [Fact]
    public async Task PredicateRulesTakePrecedenceAndOnlyConsumeMatchingResponses()
    {
        var fixture = new PipelineFixture().WithTarget(new TargetHost("node", "node", TargetOs.Linux));
        var target = fixture.Target("node");
        var timeout = TimeSpan.FromSeconds(10);
        var first = new CommandResult(0, "first", "");
        var final = new CommandResult(0, "final", "");
        var overlapping = new CommandResult(0, "overlapping", "");
        var exact = new CommandResult(0, "exact", "");
        var replacement = new CommandResult(0, "replacement", "");
        var command = new ShellCommand("inspect node", new Dictionary<string, string> { ["MODE"] = "probe" }, timeout);
        var overlappingCommand = command with { Timeout = null };
        var exactCommand = command with { Environment = null };

        target.WithCommandResponse(command.Script, exact)
            .WithCommandResponses(candidate => candidate.Script == command.Script &&
                candidate.Environment?.GetValueOrDefault("MODE") == "probe" && candidate.Timeout == timeout,
                first, final)
            .WithCommandResponse(candidate => candidate.Script == command.Script &&
                candidate.Environment?.GetValueOrDefault("MODE") == "probe", overlapping);

        (await fixture.PlanAsync(ReadCommand(exactCommand, exact))).AssertSucceeded();
        (await fixture.PlanAsync(ReadCommand(overlappingCommand, overlapping))).AssertSucceeded();
        (await fixture.PlanAsync(ReadCommand(command, first))).AssertSucceeded();

        target.WithCommandResponse(command.Script, replacement);
        (await fixture.PlanAsync(ReadCommand(exactCommand, replacement))).AssertSucceeded();
        (await fixture.ApplyAsync(ReadCommand(command, final))).AssertSucceeded();
        (await fixture.PlanAsync(ReadCommand(overlappingCommand, overlapping))).AssertSucceeded();

        target.AssertCommandInvoked(command.Script, count: 7);
        target.AssertCommandInvoked(candidate => candidate.Timeout == timeout &&
            candidate.Environment?.GetValueOrDefault("MODE") == "probe", count: 3);

        target.WithService("app", ServiceState.Running);
        var builtInProbe = PipelineBuilder.Build("service", graph => graph.Scope(new AllTargets(), scope =>
        {
            var service = scope.ReadService(scope.Platform.Linux(new SystemdServiceSpec("app")));
            scope.Assert(scope.Compute(service, state => state == ServiceState.Running));
        }));
        (await fixture.PlanAsync(builtInProbe)).AssertSucceeded();

        // A matching predicate can also override the built-in simulation.
        var builtInCommand = target.Commands.Last();
        target.WithCommandResponse(candidate => candidate.Script == builtInCommand.Script,
            new CommandResult(0, "{\"state\":\"Stopped\"}", ""));
        var overrideProbe = PipelineBuilder.Build("service", graph => graph.Scope(new AllTargets(), scope =>
        {
            var service = scope.ReadService(scope.Platform.Linux(new SystemdServiceSpec("app")));
            scope.Assert(scope.Compute(service, state => state == ServiceState.Stopped));
        }));
        (await fixture.PlanAsync(overrideProbe)).AssertSucceeded();
    }

    [Fact]
    public async Task PredicateMatchesTheRecordedCaseInsensitiveEnvironmentSnapshot()
    {
        var fixture = new PipelineFixture().WithTarget(new TargetHost("node", "node", TargetOs.Linux));
        var target = fixture.Target("node");
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["MODE"] = "probe" };
        var response = new CommandResult(0, "ready", "");
        Func<ShellCommand, bool> predicate = command => command.Script == "inspect" &&
            command.Environment?.GetValueOrDefault("mode") == "probe";
        target.WithCommandResponse(predicate, response);

        (await fixture.PlanAsync(ReadCommand(new ShellCommand("inspect", environment), response))).AssertSucceeded();
        environment["MODE"] = "changed";

        target.AssertCommandInvoked(predicate, count: 1);
    }

    [Fact]
    public void PredicateOverloadsValidateArguments()
    {
        var target = new PipelineFixture().WithTarget(new TargetHost("node", "node", TargetOs.Linux)).Target("node");
        var response = new CommandResult(0, "", "");
        Func<ShellCommand, bool> predicate = _ => true;

        Assert.Throws<ArgumentNullException>(() => target.WithCommandResponse((Func<ShellCommand, bool>)null!, response));
        Assert.Throws<ArgumentNullException>(() => target.WithCommandResponse(predicate, null!));
        Assert.Throws<ArgumentNullException>(() => target.WithCommandResponses((Func<ShellCommand, bool>)null!, response));
        Assert.Throws<ArgumentNullException>(() => target.WithCommandResponses(predicate, null!));
        Assert.Throws<ArgumentException>(() => target.WithCommandResponses(predicate));
        Assert.Throws<ArgumentException>(() => target.WithCommandResponses(predicate, response, null!));
        Assert.Throws<ArgumentNullException>(() => target.AssertCommandInvoked((Func<ShellCommand, bool>)null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => target.AssertCommandInvoked(predicate, count: -1));
    }

    [Fact]
    public async Task FixtureUsesSuppliedInventoryAndInputValuesWithWindowsPaths()
    {
        var environment = new EnvironmentConfig("test")
        {
            Targets = [new TargetHost("windows", "example.invalid", TargetOs.Windows)],
            Inputs = new Dictionary<string, object?> { ["path"] = @"C:\config.bin" }
        };
        var fixture = new PipelineFixture(environment);
        var target = fixture.Target("windows");
        byte[] oldContent = [0xff, 0x00];
        target.WithFile(@"c:/CONFIG.bin", oldContent);
        oldContent[0] = 0;
        target.AssertFile(@"C:\config.bin", new byte[] { 0xff, 0x00 });

        var result = await fixture.ApplyAsync(inputs => PipelineBuilder.Build("binary", pipeline =>
            pipeline.Scope(new AllTargets(), scope => scope.WriteFile(
                scope.Platform.Windows(new PipelineInputs(inputs).Get("path", "")),
                new byte[] { 0, 0xff }, name: "Write binary"))));

        result.AssertSucceeded().AssertChanged("windows", "Write binary");
        target.AssertFile(@"c:/config.bin", new byte[] { 0, 0xff });
    }

    private static Pipeline ReadCommand(ShellCommand command, CommandResult expected) =>
        PipelineBuilder.Build("probe", graph => graph.Scope(new AllTargets(), scope =>
        {
            var probe = scope.ReadExec(command, name: "Inspect node");
            scope.Assert(scope.Compute(probe, result => result == expected), name: "Verify response");
        }));
}
