using System.Text.Json;
using System.Text.RegularExpressions;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Modules.Docker;
using Gantry.Testing;
using Xunit;

namespace Gantry.Tests;

public sealed class DockerComposeTests
{
    private const string Name = "Ensure stack";
    private const string ComposeFile = "compose.yaml";
    private static readonly string Hash = new('a', 64);
    private static readonly string OldHash = new('b', 64);
    private static readonly CommandResult Success = new(0, "", "");

    [Theory]
    [InlineData(ComposeStackState.Running, "missing", true, "up")]
    [InlineData(ComposeStackState.Running, "exited", true, "up")]
    [InlineData(ComposeStackState.Running, "running", false, "up")]
    [InlineData(ComposeStackState.Stopped, "running", true, "stop")]
    [InlineData(ComposeStackState.Stopped, "exited", false, "stop")]
    [InlineData(ComposeStackState.Stopped, "missing", false, "stop")]
    [InlineData(ComposeStackState.Absent, "running", true, "down")]
    [InlineData(ComposeStackState.Absent, "exited", true, "down")]
    [InlineData(ComposeStackState.Absent, "missing", false, "down")]
    public async Task PlanAndApplyReconcileDesiredState(
        ComposeStackState desired, string state, bool changed, string verb)
    {
        var pipeline = Build(desired);
        var before = Snapshot(containers: state == "missing" ? [] : [Container(state)]);
        var probe = Probe(pipeline);
        var fixture = Fixture(pipeline, before);
        var target = fixture.Target("node");
        var mutation = changed ? Apply(pipeline, before) : null;
        if (mutation is not null)
        {
            AssertArgument(verb, mutation);
            target.WithCommandResponse(mutation, desired == ComposeStackState.Absent ? Snapshot() : Success);
        }

        var plan = await fixture.PlanAsync(pipeline);

        plan.AssertSucceeded().AssertStep("node", Name, changed ? PlanDisposition.Change : PlanDisposition.NoChange);
        var step = Assert.Single(plan.Steps);
        Assert.Equal(changed, step.Changed);
        Assert.NotNull(step.Summary);
        Assert.False(string.IsNullOrWhiteSpace(step.Summary));
        Assert.DoesNotContain(Hash, step.Summary);
        Assert.Equal(probe, Assert.Single(target.Commands).Script);

        var apply = await fixture.ApplyAsync(pipeline);

        apply.AssertSucceeded()
            .AssertStep("node", Name, changed ? StepOutcome.Changed : StepOutcome.Unchanged);
        Assert.Equal(changed, Assert.Single(apply.Steps).Changed);
        target.AssertCommandInvoked(probe, 3);
        if (mutation is not null)
            target.AssertCommandInvoked(mutation, 1);
        Assert.Equal(changed ? 4 : 3, target.Commands.Count);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("stopped")]
    [InlineData("stopped-unhealthy")]
    [InlineData("unhealthy")]
    [InlineData("paused")]
    [InlineData("dead")]
    [InlineData("removing")]
    [InlineData("starting")]
    [InlineData("config")]
    [InlineData("replicas")]
    public async Task RunningStackRepairsDriftAndConverges(string drift)
    {
        var pipeline = PipelineBuilder.Build("Compose", graph =>
            graph.EnsureComposeStack(ComposeFile, wait: true, name: Name));
        var replicas = drift == "replicas" ? 2 : 1;
        var before = Snapshot(replicas: replicas, containers: drift switch
        {
            "missing" => [],
            "stopped" => [Container("exited")],
            "stopped-unhealthy" => [Container("exited", "unhealthy")],
            "unhealthy" => [Container(health: "unhealthy")],
            "paused" or "dead" or "removing" => [Container(drift)],
            "starting" => [Container(health: "starting")],
            "config" => [Container(hash: OldHash)],
            _ => [Container()]
        });
        var after = Snapshot(replicas: replicas, containers: replicas == 1
            ? [Container()]
            : [Container(), Container(id: new string('2', 64))]);
        var mutation = Apply(pipeline, before);
        AssertArgument("up", mutation);
        AssertArgument("--wait", mutation);
        Assert.Equal(drift is "unhealthy" or "paused" or "dead" or "removing", HasArgument("--force-recreate", mutation));
        var summary = Node(pipeline).Evaluate(before, new NoValues()).Summary!;
        Assert.Contains(drift switch
        {
            "missing" or "replicas" => "replica count",
            "config" => "configuration drift",
            _ => "stopped or unhealthy containers"
        }, summary);
        var fixture = Fixture(pipeline, before, before, after);
        var target = fixture.Target("node").WithCommandResponse(mutation, Success);

        var first = await fixture.ApplyAsync(pipeline);
        first.AssertSucceeded().AssertChanged("node", Name);

        var second = await fixture.ApplyAsync(pipeline);
        second.AssertSucceeded().AssertStep("node", Name, StepOutcome.Unchanged);
        Assert.NotEqual(Assert.Single(first.Steps).Summary, Assert.Single(second.Steps).Summary);
        target.AssertCommandInvoked(mutation, 1);
        target.AssertCommandInvoked(Probe(pipeline), 4);
    }

    [Fact]
    public async Task StartingHealthCheckWithoutWaitDoesNotRequireMutation()
    {
        var pipeline = Build();
        var fixture = Fixture(pipeline, Snapshot(containers: [Container(health: "starting")]));

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertStep("node", Name, StepOutcome.Unchanged);
        Assert.All(fixture.Target("node").Commands, command => Assert.Equal(Probe(pipeline), command.Script));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task CompletedDependencyMustHaveExitedSuccessfully(int exitCode, bool changed)
    {
        var pipeline = Build();
        var services = new Dictionary<string, object>
        {
            ["web"] = new
            {
                image = "nginx:alpine",
                depends_on = new Dictionary<string, object>
                {
                    ["init"] = new { condition = "service_completed_successfully", required = true }
                }
            },
            ["init"] = new { image = "busybox", command = new[] { "true" } }
        };
        var before = Snapshot(services: services, containers:
            [Container(), Container("exited", service: "init", exitCode: exitCode, id: new string('2', 64))]);
        var fixture = Fixture(pipeline, before);

        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertStep("node", Name,
            changed ? PlanDisposition.Change : PlanDisposition.NoChange);
        if (changed)
        {
            var mutation = Apply(pipeline, before);
            AssertArgument("up", mutation);
            fixture.Target("node").WithCommandResponse(mutation, Success);
        }
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertStep("node", Name,
            changed ? StepOutcome.Changed : StepOutcome.Unchanged);
    }

    [Theory]
    [InlineData(TargetOs.Linux)]
    [InlineData(TargetOs.Windows)]
    public async Task OptionalDependencyInDisabledProfileDoesNotRequireContainer(TargetOs os)
    {
        var pipeline = Build();
        var services = new Dictionary<string, object>
        {
            ["web"] = new
            {
                image = "nginx:alpine",
                depends_on = new Dictionary<string, object>
                {
                    ["optional"] = new { condition = "service_completed_successfully", required = false }
                }
            }
        };
        var before = Snapshot(os, declared: ["web", "optional"], services: services, containers: [Container()]);
        var fixture = Fixture(pipeline, os, before);

        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertStep("node", Name, PlanDisposition.NoChange);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertStep("node", Name, StepOutcome.Unchanged);
        Assert.All(fixture.Target("node").Commands, command => Assert.Equal(Probe(pipeline, os), command.Script));
    }

    [Theory]
    [InlineData(TargetOs.Linux, false)]
    [InlineData(TargetOs.Linux, true)]
    [InlineData(TargetOs.Windows, false)]
    [InlineData(TargetOs.Windows, true)]
    public async Task SharedNetworkNamespaceUsesExactResolvedServiceHash(TargetOs os, bool changed)
    {
        var pipeline = Build();
        var resolvedHash = new string('c', 64);
        var services = new Dictionary<string, object>
        {
            ["web"] = new { image = "nginx:alpine", network_mode = "service:backend" },
            ["backend"] = new { image = "busybox" }
        };
        var before = Snapshot(os, services: services,
            expectedHashes: new Dictionary<string, string> { ["web"] = resolvedHash },
            containers:
            [
                Container(hash: changed ? Hash : resolvedHash),
                Container(service: "backend", id: new string('2', 64))
            ]);
        var fixture = Fixture(pipeline, os, before);
        var target = fixture.Target("node");
        if (changed)
        {
            var mutation = Apply(pipeline, before);
            AssertArgument("up", mutation);
            Assert.Contains("configuration drift", Node(pipeline).Evaluate(before, new NoValues()).Summary);
            target.WithCommandResponse(mutation, Success);
        }

        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertStep("node", Name,
            changed ? PlanDisposition.Change : PlanDisposition.NoChange);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertStep("node", Name,
            changed ? StepOutcome.Changed : StepOutcome.Unchanged);
    }

    [Fact]
    public async Task ApplyUsesFreshProbeAndSkipsMutationIfStackHasConverged()
    {
        var pipeline = Build();
        var before = Snapshot();
        var after = Snapshot(containers: [Container()]);
        var fixture = Fixture(pipeline, before, after);

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertStep("node", Name, StepOutcome.Unchanged);

        fixture.Target("node").AssertCommandInvoked(Probe(pipeline), 2);
        Assert.Equal(2, fixture.Target("node").Commands.Count);
    }

    [Theory]
    [InlineData("/etc/motd", "compose.yaml", "/app", false)]
    [InlineData("/etc/motd", "/app/compose.yaml", null, false)]
    [InlineData("/app/compose.yaml", "compose.yaml", "/app", true)]
    [InlineData("/app/compose.yaml", "/app/compose.yaml", null, true)]
    [InlineData("/override/extra.yaml", "compose.yaml", "/app", true)]
    [InlineData("/private/env", "compose.yaml", "/app", true)]
    [InlineData("/private/env", "/app/compose.yaml", null, true)]
    [InlineData("/app/relative-include.env", "compose.yaml", "/app", true)]
    [InlineData("/app/runtime.env", "/app/compose.yaml", null, true)]
    [InlineData("runtime.env", "compose.yaml", null, true)]
    [InlineData("/app-other/relative-include.env", "compose.yaml", "/app", false)]
    public async Task PlanOnlyDefersForComposeInputs(string changedPath, string composeFile,
        string? workingDirectory, bool deferred)
    {
        var pipeline = PipelineBuilder.Build("Compose inputs", graph =>
        {
            graph.WriteFile(graph.Platform.Linux(changedPath), "updated"u8.ToArray());
            graph.EnsureComposeStack([composeFile, "/override/extra.yaml"],
                workingDirectory: workingDirectory, envFile: "/private/env", name: Name);
        });
        var fixture = Fixture(pipeline, Snapshot(containers: [Container()]));
        var target = fixture.Target("node").WithFile(changedPath, "old");

        (await fixture.PlanAsync(pipeline)).AssertSucceeded()
            .AssertStep("node", Name, deferred ? PlanDisposition.Deferred : PlanDisposition.NoChange);

        target.AssertCommandInvoked(Probe(pipeline), deferred ? 0 : 1);
        target.AssertFile(changedPath, "old");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ChangedFileDependencyForcesRecreationAndDefersPlan(bool changed, bool transform)
    {
        const string path = "/app/compose.yaml";
        const string desired = "services: {}";
        ValueRef<ChangeResult>? file = null;
        var pipeline = PipelineBuilder.Build("Compose", graph =>
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(desired);
            file = transform
                ? graph.TransformFile(graph.Platform.Linux(path), _ => bytes)
                : graph.WriteFile(graph.Platform.Linux(path), bytes);
            graph.EnsureComposeStack(path, recreateOnChange: [file], name: Name);
        });
        var before = Snapshot(containers: [Container()]);
        var fixture = Fixture(pipeline, before);
        var target = fixture.Target("node").WithFile(path, changed ? "old" : desired);
        var node = Node(pipeline);
        Assert.Contains(file!, node.Dependencies);
        var values = new ChangeValues(file!, changed);
        var decision = node.Evaluate(before, values);
        Assert.Equal(changed, decision.Changed);
        string? mutation = null;
        if (changed)
        {
            Assert.Contains("changed recreation trigger", decision.Summary);
            mutation = node.BuildApply(decision.State, values).Script;
            AssertArgument("up", mutation);
            AssertArgument("--force-recreate", mutation);
            target.WithCommandResponse(mutation, Success);
        }

        var plan = await fixture.PlanAsync(pipeline);

        // Change references represent actual apply results, even for a file that plans no change.
        plan.AssertSucceeded().AssertStep("node", Name, PlanDisposition.Deferred);
        Assert.Null(Assert.Single(plan.Steps, step => step.Path[^1] == Name).Changed);
        target.AssertCommandInvoked(Probe(pipeline), 0);
        target.AssertFile(path, changed ? "old" : desired);

        var apply = await fixture.ApplyAsync(pipeline);

        apply.AssertSucceeded().AssertStep("node", Name, changed ? StepOutcome.Changed : StepOutcome.Unchanged);
        target.AssertFile(path, desired);
        if (mutation is not null)
            target.AssertCommandInvoked(mutation, 1);
        Assert.Equal(changed ? 2 : 1, target.Commands.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecreationTriggerDoesNotStartStackWithoutDesiredReplicas(bool disabledProfiles)
    {
        const string path = "/app/compose.yaml";
        ValueRef<ChangeResult>? trigger = null;
        var pipeline = PipelineBuilder.Build("Compose", graph =>
        {
            trigger = graph.WriteFile(graph.Platform.Linux(path), "services: {}"u8.ToArray());
            graph.EnsureComposeStack(path, recreateOnChange: [trigger], name: Name);
        });
        var before = Snapshot(replicas: 0, declared: ["web"],
            services: disabledProfiles ? new Dictionary<string, object>() : null);
        Assert.False(Node(pipeline).Evaluate(before, new ChangeValues(trigger!, true)).Changed);
        var fixture = Fixture(pipeline, before);
        var target = fixture.Target("node").WithFile(path, "old");

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertStep("node", Name, StepOutcome.Unchanged);
        target.AssertFile(path, "services: {}");
        Assert.Equal(Probe(pipeline), Assert.Single(target.Commands).Script);
    }

    [Theory]
    [InlineData(TargetOs.Linux)]
    [InlineData(TargetOs.Windows)]
    public async Task ProbeAndApplyUseSameComposeProjectOptions(TargetOs os)
    {
        var directory = os == TargetOs.Linux ? "/srv/O'Brien app" : @"C:\O'Brien app";
        const string first = "compose O'Brien.yaml";
        const string second = "compose.override.yaml";
        const string env = "env $HOME.conf";
        var pipeline = PipelineBuilder.Build("Compose", graph =>
            graph.EnsureComposeStack([first, second], workingDirectory: directory, projectName: "demo",
                envFile: env, profiles: ["web", "extra"], pull: ComposePullPolicy.Always,
                removeOrphans: true, wait: true, waitTimeout: TimeSpan.FromSeconds(37), name: Name));
        var before = Snapshot(os);
        var probe = Probe(pipeline, os);
        var mutation = Apply(pipeline, before);
        foreach (var script in new[] { probe, mutation })
        {
            // These values must remain literal in both shells, including the apostrophe and dollar sign.
            Assert.Contains(Quote(os, first), script);
            Assert.Contains(Quote(os, second), script);
            Assert.Contains(Quote(os, env), script);
            Assert.Contains(Quote(os, directory), script);
            Assert.True(script.IndexOf(Quote(os, first), StringComparison.Ordinal) <
                script.IndexOf(Quote(os, second), StringComparison.Ordinal));
            AssertArgument("--env-file", script);
            AssertArgument("--profile", script);
            AssertArgument("extra", script);
            AssertArgument("demo", script);
        }

        AssertArgument("config", probe);
        AssertArgument("--format", probe);
        AssertArgument("--hash", probe);
        AssertArgument("ps", probe);
        AssertArgument("--all", probe);
        AssertArgument("--quiet", probe);
        AssertArgument("inspect", probe);
        Assert.False(HasArgument("--force-recreate", probe));
        var stdinFile = os == TargetOs.Linux ? "'-f' '-'" : "'-f', '-'";
        Assert.Contains(probe.Split('\n'), line =>
            line.Contains(stdinFile, StringComparison.Ordinal) &&
            line.Contains(Quote(os, "--project-name"), StringComparison.Ordinal) &&
            line.Contains(Quote(os, "demo"), StringComparison.Ordinal) &&
            line.Contains(Quote(os, "--env-file"), StringComparison.Ordinal) &&
            line.Contains(Quote(os, env), StringComparison.Ordinal) &&
            line.Contains(Quote(os, "--profile"), StringComparison.Ordinal) &&
            line.Contains(Quote(os, "*"), StringComparison.Ordinal) &&
            line.Contains(Quote(os, "config"), StringComparison.Ordinal) &&
            line.Contains(Quote(os, "--no-consistency"), StringComparison.Ordinal) &&
            line.Contains(Quote(os, "--no-normalize"), StringComparison.Ordinal) &&
            line.Contains(Quote(os, "--hash"), StringComparison.Ordinal));
        var declarationArguments = string.Join(os == TargetOs.Linux ? " " : ", ",
            new[] { "--profile", "*", "config", "--no-consistency", "--services" }.Select(arg => Quote(os, arg)));
        Assert.Contains(probe.Split('\n'), line =>
            line.Contains(declarationArguments, StringComparison.Ordinal) &&
            line.Contains(Quote(os, first), StringComparison.Ordinal) &&
            line.Contains(Quote(os, second), StringComparison.Ordinal) &&
            !line.Contains(Quote(os, "extra"), StringComparison.Ordinal));
        AssertArgument("up", mutation);
        AssertArgument("--pull", mutation);
        AssertArgument("always", mutation);
        AssertArgument("--remove-orphans", mutation);
        AssertArgument("--wait", mutation);
        AssertArgument("--wait-timeout", mutation);
        AssertArgument("37", mutation);
        var fixture = Fixture(pipeline, os, before);
        var target = fixture.Target("node").WithCommandResponse(mutation, Success);

        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertChanged("node", Name);
        Assert.Equal(probe, Assert.Single(target.Commands).Script);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertChanged("node", Name);
        target.AssertCommandInvoked(mutation, 1);
        Assert.All(target.Commands, command => Assert.Equal("false", command.Environment?["COMPOSE_IGNORE_ORPHANS"]));
    }

    [Theory]
    [InlineData(ComposePullPolicy.Missing, "missing")]
    [InlineData(ComposePullPolicy.Never, "never")]
    [InlineData(ComposePullPolicy.Always, "always")]
    public void RunningMutationPassesPullPolicy(ComposePullPolicy policy, string value)
    {
        var pipeline = PipelineBuilder.Build("Compose", graph =>
            graph.EnsureComposeStack(ComposeFile, pull: policy, name: Name));
        var mutation = Apply(pipeline, Snapshot());
        AssertArgument("--pull", mutation);
        AssertArgument(value, mutation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AbsentMutationOnlyRemovesVolumesIfRequested(bool removeVolumes)
    {
        var pipeline = PipelineBuilder.Build("Compose", graph =>
            graph.EnsureComposeStack(ComposeFile, ComposeStackState.Absent,
                removeVolumes: removeVolumes, removeOrphans: true, name: Name));
        var mutation = Apply(pipeline, Snapshot(containers: [Container()]));
        AssertArgument("down", mutation);
        AssertArgument("--remove-orphans", mutation);
        Assert.Equal(removeVolumes, HasArgument("--volumes", mutation));
    }

    [Theory]
    [InlineData(TargetOs.Linux, ComposeStackState.Running, false)]
    [InlineData(TargetOs.Linux, ComposeStackState.Absent, false)]
    [InlineData(TargetOs.Windows, ComposeStackState.Running, false)]
    [InlineData(TargetOs.Windows, ComposeStackState.Absent, false)]
    [InlineData(TargetOs.Linux, ComposeStackState.Running, true)]
    [InlineData(TargetOs.Linux, ComposeStackState.Absent, true)]
    [InlineData(TargetOs.Windows, ComposeStackState.Running, true)]
    [InlineData(TargetOs.Windows, ComposeStackState.Absent, true)]
    public void ProbeAndMutationRespectOrphanRemovalOption(TargetOs os, ComposeStackState state, bool removeOrphans)
    {
        var pipeline = PipelineBuilder.Build("Compose", graph =>
            graph.EnsureComposeStack(ComposeFile, state, removeOrphans: removeOrphans, name: Name));
        var before = state == ComposeStackState.Running ? Snapshot(os) : Snapshot(os, containers: [Container()]);
        var node = Node(pipeline);
        var probe = os == TargetOs.Windows ? node.Probe.Windows : node.Probe.Linux;
        var values = new NoValues();
        var plan = node.Evaluate(before, values);
        Assert.True(plan.Changed);
        var mutation = node.BuildApply(plan.State, values);

        AssertArgument(state == ComposeStackState.Running ? "up" : "down", mutation.Script);
        Assert.Contains(Quote(os, removeOrphans ? "--remove-orphans" : "--remove-orphans=false"), mutation.Script);
        Assert.DoesNotContain(Quote(os, removeOrphans ? "--remove-orphans=false" : "--remove-orphans"), mutation.Script);
        var expectedEnvironment = removeOrphans ? "false" : null;
        Assert.Equal(expectedEnvironment, probe.Environment?.GetValueOrDefault("COMPOSE_IGNORE_ORPHANS"));
        Assert.Equal(expectedEnvironment, mutation.Environment?.GetValueOrDefault("COMPOSE_IGNORE_ORPHANS"));
    }

    [Theory]
    [InlineData(TargetOs.Linux, false)]
    [InlineData(TargetOs.Linux, true)]
    [InlineData(TargetOs.Windows, false)]
    [InlineData(TargetOs.Windows, true)]
    public async Task AbsentRemovesStandaloneDeclaredResourcesAndConverges(TargetOs os, bool removeVolumes)
    {
        var pipeline = PipelineBuilder.Build("Compose", graph =>
            graph.EnsureComposeStack(ComposeFile, ComposeStackState.Absent,
                removeVolumes: removeVolumes, name: Name));
        var before = Snapshot(os, networks: [Resource("demo_default", "default")],
            volumes: removeVolumes ? [Resource("custom-data", "data")] : []);
        var after = Snapshot(os);
        var mutation = Apply(pipeline, before);
        var probe = Probe(pipeline, os);
        Assert.Contains(Quote(os, "network"), probe);
        AssertArgument("ls", probe);
        Assert.Contains("label=com.docker.compose.project", probe);
        Assert.Equal(removeVolumes, probe.Contains(Quote(os, "volume"), StringComparison.Ordinal));
        AssertArgument("down", mutation);
        Assert.True(mutation.IndexOf(Quote(os, "down"), StringComparison.Ordinal) <
            mutation.LastIndexOf("gantry-compose-config", StringComparison.Ordinal));
        Assert.Equal(removeVolumes, HasArgument("--volumes", mutation));
        var fixture = Fixture(pipeline, os, before, before, after);
        var target = fixture.Target("node").WithCommandResponse(mutation, after);

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertChanged("node", Name);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertStep("node", Name, StepOutcome.Unchanged);
        target.AssertCommandInvoked(mutation, 1);
    }

    [Theory]
    [InlineData(TargetOs.Linux, false)]
    [InlineData(TargetOs.Windows, false)]
    [InlineData(TargetOs.Linux, true)]
    [InlineData(TargetOs.Windows, true)]
    public async Task AbsentFailsWhenDownLeavesAStandaloneResource(TargetOs os, bool remainingVolume)
    {
        var pipeline = PipelineBuilder.Build("Compose", graph =>
            graph.EnsureComposeStack(ComposeFile, ComposeStackState.Absent, removeVolumes: remainingVolume, name: Name));
        var before = Snapshot(os, containers: [Container()]);
        var after = Snapshot(os, networks: remainingVolume ? [] : [Resource("demo_default", "default")],
            volumes: remainingVolume ? [Resource("custom-data", "data")] : []);
        var mutation = Apply(pipeline, before);
        var fixture = Fixture(pipeline, os, before);
        var target = fixture.Target("node").WithCommandResponse(mutation, after);

        var apply = await fixture.ApplyAsync(pipeline);

        Assert.False(apply.Succeeded);
        apply.AssertStep("node", Name, StepOutcome.Failed);
        target.AssertCommandInvoked(mutation, 1);
        target.AssertCommandInvoked(Probe(pipeline, os), 2);
    }

    [Fact]
    public void PowerShellProbeTrimsNativeOutputAndDrainsBothStreams()
    {
        var probe = Probe(Build(ComposeStackState.Absent), TargetOs.Windows);
        Assert.Contains("StandardOutput.ReadToEndAsync()", probe);
        Assert.Contains("StandardError.ReadToEndAsync()", probe);
        Assert.Contains("$out.GetAwaiter().GetResult()", probe);
        Assert.Contains("$err.GetAwaiter().GetResult()", probe);
        Assert.Contains(".TrimEnd([char]13, [char]10)", probe);
        Assert.Matches(@"\$hashes = .*\.Trim\(\)", probe);
        Assert.Matches(@"\$declared = .*\.Trim\(\)", probe);
        Assert.Matches(@"\$ids = .*\.Trim\(\)", probe);
        Assert.True(probe.IndexOf("StandardOutput.ReadToEndAsync()", StringComparison.Ordinal) <
            probe.IndexOf("WaitForExit()", StringComparison.Ordinal));
        Assert.True(probe.IndexOf("StandardError.ReadToEndAsync()", StringComparison.Ordinal) <
            probe.IndexOf("WaitForExit()", StringComparison.Ordinal));
        Assert.True(probe.IndexOf("$out.GetAwaiter().GetResult()", StringComparison.Ordinal) <
            probe.IndexOf("if ($process.ExitCode", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetainedDeclaredVolumeOnlyTriggersDownWhenVolumeRemovalIsRequested(bool removeVolumes)
    {
        var pipeline = PipelineBuilder.Build("Compose", graph =>
            graph.EnsureComposeStack(ComposeFile, ComposeStackState.Absent, removeVolumes: removeVolumes, name: Name));
        var before = Snapshot(volumes: removeVolumes ? [Resource("custom-data", "data")] : []);
        var fixture = Fixture(pipeline, before);

        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertStep("node", Name,
            removeVolumes ? PlanDisposition.Change : PlanDisposition.NoChange);
        Assert.Equal(removeVolumes, Probe(pipeline).Contains(Quote(TargetOs.Linux, "volume"), StringComparison.Ordinal));
    }

    [Fact]
    public async Task AbsentIgnoresExternalUndeclaredAndMismatchedResources()
    {
        var pipeline = PipelineBuilder.Build("Compose", graph =>
            graph.EnsureComposeStack(ComposeFile, ComposeStackState.Absent, removeVolumes: true, name: Name));
        var before = Snapshot(networks:
            [
                Resource("external-net", "external"),
                Resource("demo_default", "default", "other"),
                Resource("other_default", "default"),
                Resource("demo_default", "old")
            ],
            volumes:
            [
                Resource("external-data", "external"),
                Resource("custom-data", "data", "other"),
                Resource("demo_data", "data"),
                Resource("demo_obsolete", "obsolete")
            ]);
        var fixture = Fixture(pipeline, before);

        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertStep("node", Name, PlanDisposition.NoChange);
    }

    [Theory]
    [InlineData("optional", "False", false)]
    [InlineData("legacy", "False", false)]
    [InlineData("web", "True", true)]
    public async Task AbsentDoesNotRepeatedlyRemoveResourcesUsedByIgnoredContainers(
        string service, string oneOff, bool removeOrphans)
    {
        var pipeline = PipelineBuilder.Build("Compose", graph =>
            graph.EnsureComposeStack(ComposeFile, ComposeStackState.Absent, removeVolumes: true,
                removeOrphans: removeOrphans, name: Name));
        var before = Snapshot(declared: ["web", "optional"],
            networks: [Resource("demo_default", "default")],
            volumes: [Resource("custom-data", "data")],
            containers: [Container(service: service, oneOff: oneOff,
                networks: ["demo_default"], volumes: ["custom-data"])]);
        var fixture = Fixture(pipeline, before);

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertStep("node", Name, StepOutcome.Unchanged);
        Assert.All(fixture.Target("node").Commands, command => Assert.Equal(Probe(pipeline), command.Script));
    }

    [Fact]
    public async Task AbsentRemovesStandaloneResourcesEvenWhenUnrelatedIgnoredContainerRemains()
    {
        var pipeline = PipelineBuilder.Build("Compose", graph =>
            graph.EnsureComposeStack(ComposeFile, ComposeStackState.Absent, name: Name));
        var before = Snapshot(declared: ["web", "optional"],
            networks: [Resource("demo_default", "default")],
            containers: [Container(service: "optional", networks: ["other-net"])]);
        var fixture = Fixture(pipeline, before);

        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertChanged("node", Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrphansOnlyCauseRunningDriftWhenRemovalIsRequested(bool removeOrphans)
    {
        var pipeline = PipelineBuilder.Build("Compose", graph =>
            graph.EnsureComposeStack(ComposeFile, removeOrphans: removeOrphans, name: Name));
        var before = Snapshot(containers: [Container(), Container(service: "legacy", id: new string('2', 64))]);
        var fixture = Fixture(pipeline, before);
        var plan = await fixture.PlanAsync(pipeline);

        plan.AssertSucceeded().AssertStep("node", Name, removeOrphans ? PlanDisposition.Change : PlanDisposition.NoChange);
        if (removeOrphans)
            Assert.Contains("orphan containers", Assert.Single(plan.Steps).Summary);
        Assert.Equal(Probe(pipeline), Assert.Single(fixture.Target("node").Commands).Script);
    }

    [Theory]
    [InlineData(ComposeStackState.Running, false)]
    [InlineData(ComposeStackState.Running, true)]
    [InlineData(ComposeStackState.Absent, false)]
    [InlineData(ComposeStackState.Absent, true)]
    public async Task OrphanWithoutActiveContainersOnlyDriftsWhenRemovalIsRequested(
        ComposeStackState state, bool removeOrphans)
    {
        var pipeline = PipelineBuilder.Build("Compose", graph =>
            graph.EnsureComposeStack(ComposeFile, state, removeOrphans: removeOrphans, name: Name));
        var before = Snapshot(replicas: 0, containers: [Container(service: "legacy")]);
        var fixture = Fixture(pipeline, before);
        if (removeOrphans)
        {
            var mutation = Apply(pipeline, before);
            AssertArgument("--remove-orphans", mutation);
            Assert.False(HasArgument("--force-recreate", mutation));
            fixture.Target("node").WithCommandResponse(mutation,
                state == ComposeStackState.Absent ? Snapshot(replicas: 0) : Success);
        }

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertStep("node", Name,
            removeOrphans ? StepOutcome.Changed : StepOutcome.Unchanged);
    }

    [Fact]
    public async Task DisabledProfileContainersAreNotOrphans()
    {
        var pipeline = PipelineBuilder.Build("Compose", graph =>
            graph.EnsureComposeStack(ComposeFile, removeOrphans: true, name: Name));
        var before = Snapshot(declared: ["web", "optional"],
            containers: [Container(), Container(service: "optional", id: new string('2', 64))]);
        var fixture = Fixture(pipeline, before);

        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, "docker-compose", false);
    }

    [Fact]
    public async Task OneOffContainersDoNotSatisfyDesiredReplicaCount()
    {
        var pipeline = Build();
        var fixture = Fixture(pipeline, Snapshot(containers: [Container(oneOff: "True")]));

        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertChanged("node", Name);
    }

    [Theory]
    [InlineData(1, "", "Docker daemon unavailable")]
    [InlineData(0, "", "")]
    [InlineData(0, "gantry-compose-linux\ngantry-compose-config\nnot JSON\n", "")]
    [InlineData(0, "gantry-compose-linux\ngantry-compose-config\n{}\n", "")]
    public async Task InvalidProbeFailsWithoutMutating(int exitCode, string output, string error)
    {
        var pipeline = Build();
        var fixture = Fixture(pipeline, new CommandResult(exitCode, output, error));

        Assert.False((await fixture.PlanAsync(pipeline)).Succeeded);
        var apply = await fixture.ApplyAsync(pipeline);

        Assert.False(apply.Succeeded);
        Assert.DoesNotContain(apply.Diagnostics, diagnostic => diagnostic.Code == "UNHANDLED_COMMAND");
        var target = fixture.Target("node");
        Assert.Equal(2, target.Commands.Count);
        Assert.All(target.Commands, command => Assert.Equal(Probe(pipeline), command.Script));
    }

    [Theory]
    [InlineData("\"name\":\"demo\"", "\"name\":[]")]
    [InlineData("\"replicas\":1", "\"replicas\":\"1\"")]
    [InlineData("\"ExitCode\":0", "\"ExitCode\":\"0\"")]
    [InlineData("\"Networks\":[]", "\"Networks\":{}")]
    public void InvalidJsonKindsReportInvalidSnapshot(string valid, string invalid)
    {
        var snapshot = Snapshot(containers: [Container()]);
        Assert.Contains(valid, snapshot.StandardOutput);
        var output = snapshot.StandardOutput.Replace(valid, invalid, StringComparison.Ordinal);
        var error = Assert.Throws<InvalidOperationException>(() =>
            Node(Build()).Evaluate(new CommandResult(0, output, ""), new NoValues()));
        Assert.Contains("invalid snapshot", error.Message);
    }

    [Fact]
    public async Task ApplyFailureReportsFailedStep()
    {
        var pipeline = Build();
        var before = Snapshot();
        var mutation = Apply(pipeline, before);
        var fixture = Fixture(pipeline, before);
        var target = fixture.Target("node").WithCommandResponse(mutation, new CommandResult(1, "", "up failed"));

        var apply = await fixture.ApplyAsync(pipeline);

        Assert.False(apply.Succeeded);
        apply.AssertStep("node", Name, StepOutcome.Failed);
        Assert.Contains(apply.Diagnostics, diagnostic => diagnostic.Code == "RECONCILE_APPLY_FAILED");
        target.AssertCommandInvoked(mutation, 1);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("compose\0.yaml")]
    [InlineData("compose\n.yaml")]
    [InlineData("-")]
    [InlineData("--help")]
    [InlineData("https://example.com/compose.yaml")]
    public void RejectsInvalidComposeFiles(string path)
    {
        var builder = new PipelineBuilder("Compose");
        Assert.ThrowsAny<ArgumentException>(() => builder.EnsureComposeStack(path));
        Assert.Empty(builder.Build().Body);
    }

    [Fact]
    public void RejectsEmptyFilesAndIncompatibleOptions()
    {
        var builder = new PipelineBuilder("Compose");
        Assert.ThrowsAny<ArgumentException>(() => builder.EnsureComposeStack(Array.Empty<string>()));
        Assert.ThrowsAny<ArgumentException>(() => builder.EnsureComposeStack(ComposeFile, (ComposeStackState)999));
        Assert.ThrowsAny<ArgumentException>(() => builder.EnsureComposeStack(ComposeFile, pull: (ComposePullPolicy)999));
        Assert.ThrowsAny<ArgumentException>(() => builder.EnsureComposeStack(ComposeFile, removeVolumes: true));
        Assert.ThrowsAny<ArgumentException>(() => builder.EnsureComposeStack(ComposeFile, wait: true, waitTimeout: TimeSpan.Zero));
        Assert.ThrowsAny<ArgumentException>(() => builder.EnsureComposeStack(ComposeFile, wait: true,
            waitTimeout: TimeSpan.FromMilliseconds(1500)));
        Assert.ThrowsAny<ArgumentException>(() => builder.EnsureComposeStack(ComposeFile, ComposeStackState.Stopped, wait: true));
        Assert.Empty(builder.Build().Body);
    }

    [Theory]
    [InlineData("-env")]
    [InlineData("https://example.com/env")]
    public void RejectsOptionLikeAndUriPathsForDirectoryAndEnvFile(string path)
    {
        var builder = new PipelineBuilder("Compose");
        Assert.ThrowsAny<ArgumentException>(() => builder.EnsureComposeStack(ComposeFile, workingDirectory: path));
        Assert.ThrowsAny<ArgumentException>(() => builder.EnsureComposeStack(ComposeFile, envFile: path));
        Assert.Empty(builder.Build().Body);
    }

    [Theory]
    [InlineData("x")]
    [InlineData("9")]
    [InlineData("web.dev-sec_2")]
    [InlineData("*")]
    public void AcceptsValidProfiles(string profile)
    {
        var pipeline = PipelineBuilder.Build("Compose", graph =>
            graph.EnsureComposeStack(ComposeFile, profiles: [profile], name: Name));
        Assert.Contains($"'--profile' '{profile}'", Probe(pipeline));
        Assert.Contains($"'--profile' '{profile}'", Apply(pipeline, Snapshot()));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("-debug")]
    [InlineData(".debug")]
    [InlineData("debug;exit")]
    [InlineData("debug profile")]
    [InlineData("debug*")]
    public void RejectsInvalidProfiles(string profile)
    {
        var builder = new PipelineBuilder("Compose");
        Assert.ThrowsAny<ArgumentException>(() => builder.EnsureComposeStack(ComposeFile, profiles: [profile]));
        Assert.Empty(builder.Build().Body);
    }

    [Theory]
    [InlineData("app;exit")]
    [InlineData("--help")]
    [InlineData("App")]
    [InlineData("app name")]
    public void RejectsInvalidProjectNames(string projectName)
    {
        var builder = new PipelineBuilder("Compose");
        Assert.ThrowsAny<ArgumentException>(() => builder.EnsureComposeStack(ComposeFile, projectName: projectName));
        Assert.Empty(builder.Build().Body);
    }

    private static Pipeline Build(ComposeStackState state = ComposeStackState.Running) =>
        PipelineBuilder.Build("Compose", graph => graph.EnsureComposeStack(ComposeFile, state, name: Name));

    private static ReconcileNode Node(Pipeline pipeline) => Assert.Single(pipeline.Body.OfType<ReconcileNode>());

    private static string Probe(Pipeline pipeline, TargetOs os = TargetOs.Linux)
    {
        var node = Node(pipeline);
        Assert.True(node.Probe.HasLinux);
        Assert.True(node.Probe.HasWindows);
        return (os == TargetOs.Windows ? node.Probe.Windows : node.Probe.Linux).Script;
    }

    private static string Apply(Pipeline pipeline, CommandResult before)
    {
        var node = Node(pipeline);
        var values = new NoValues();
        var plan = node.Evaluate(before, values);
        Assert.True(plan.Changed);
        return node.BuildApply(plan.State, values).Script;
    }

    private static PipelineFixture Fixture(Pipeline pipeline, params CommandResult[] responses) =>
        Fixture(pipeline, TargetOs.Linux, responses);

    private static PipelineFixture Fixture(Pipeline pipeline, TargetOs os, params CommandResult[] responses) =>
        new PipelineFixture().WithTarget(new TargetHost("node", "node", os),
            target => target.WithCommandResponses(Probe(pipeline, os), responses));

    private static CommandResult Snapshot(TargetOs os = TargetOs.Linux, int replicas = 1,
        string[]? declared = null, string[]? networks = null, string[]? volumes = null,
        Dictionary<string, object>? services = null, Dictionary<string, string>? expectedHashes = null,
        params string[] containers)
    {
        services ??= new Dictionary<string, object>
        {
            ["web"] = new { image = "nginx:alpine", deploy = new { replicas } }
        };
        var configuration = new
        {
            name = "demo",
            services,
            networks = new Dictionary<string, object>
            {
                ["default"] = new { name = "demo_default" },
                ["external"] = new { name = "external-net", external = true }
            },
            volumes = new Dictionary<string, object>
            {
                ["data"] = new { name = "custom-data", external = false },
                ["external"] = new { name = "external-data", external = true }
            }
        };
        var lines = new List<string>
        {
            os == TargetOs.Windows ? "gantry-compose-windows" : "gantry-compose-linux",
            "gantry-compose-config",
            JsonSerializer.Serialize(configuration),
            "gantry-compose-hashes"
        };
        lines.AddRange(services.Keys.Select(service =>
            $"{service} {expectedHashes?.GetValueOrDefault(service, Hash) ?? Hash}"));
        lines.Add("gantry-compose-declared");
        lines.AddRange(declared ?? services.Keys.ToArray());
        lines.Add("gantry-compose-containers");
        lines.AddRange(containers);
        lines.Add("gantry-compose-networks");
        lines.AddRange(networks ?? []);
        lines.Add("gantry-compose-volumes");
        lines.AddRange(volumes ?? []);
        return new CommandResult(0, string.Join(os == TargetOs.Windows ? "\r\n" : "\n", lines) + "\n", "");
    }

    private static string Container(string state = "running", string health = "", string? hash = null,
        string service = "web", string oneOff = "False", string? id = null,
        string[]? networks = null, string[]? volumes = null, int exitCode = 0) =>
        JsonSerializer.Serialize(new
        {
            Id = id ?? new string('1', 64),
            Service = service,
            ConfigHash = hash ?? Hash,
            OneOff = oneOff,
            State = state,
            ExitCode = exitCode,
            Health = health,
            Networks = networks ?? [],
            Volumes = volumes ?? []
        });

    private static string Resource(string name, string key, string project = "demo") =>
        JsonSerializer.Serialize(new { Name = name, Project = project, Key = key });

    private static string Quote(TargetOs os, string value) =>
        os == TargetOs.Windows ? ShellProtocol.QuotePowerShell(value) : ShellProtocol.QuoteSh(value);

    private static bool HasArgument(string argument, string script) =>
        Regex.IsMatch(script, $@"(?<![\w-]){Regex.Escape(argument)}(?![\w-])");

    private static void AssertArgument(string argument, string script) =>
        Assert.True(HasArgument(argument, script), $"Expected command argument '{argument}' in:\n{script}");

    private sealed class NoValues : IValueReader
    {
        public T Read<T>(ValueRef<T> reference) => throw new InvalidOperationException("Unexpected value dependency.");
    }

    private sealed class ChangeValues(ValueRef<ChangeResult> dependency, bool changed) : IValueReader
    {
        public T Read<T>(ValueRef<T> reference) => ReferenceEquals(reference, dependency)
            ? (T)(object)new ChangeResult(changed)
            : throw new InvalidOperationException("Unexpected value dependency.");
    }
}
