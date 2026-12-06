using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Modules.Linux;
using Gantry.Testing;
using Xunit;

namespace Gantry.Tests;

public sealed class LinuxAccountTests
{
    private const string Name = "Ensure account";
    private static readonly CommandResult Missing = Row("missing");

    [Fact]
    public void OriginalUserMethodSignatureRemainsAvailable()
    {
        var original = typeof(LinuxAccountExtensions).GetMethod(nameof(LinuxAccountExtensions.EnsureLinuxUser),
            [typeof(StepBuilder), typeof(string), typeof(LinuxResourceState), typeof(int?), typeof(string),
                typeof(IEnumerable<string>), typeof(string), typeof(string), typeof(string), typeof(bool), typeof(string)]);
        Assert.NotNull(original);

        var pipeline = PipelineBuilder.Build("User", graph =>
            graph.EnsureLinuxUser("app", LinuxResourceState.Present, null, null, null, null, null, null, false, Name));
        Assert.Contains("useradd -- 'app' >/dev/null", Apply(pipeline, Missing));
    }

    [Theory]
    [InlineData("missing", "groupadd -g '1200' -r -- 'app'", "Create group app.")]
    [InlineData("app:x:1000:", "groupmod -g '1200' -- 'app'", "Update group app: GID.")]
    [InlineData("app:x:1200:one,two", null, "Group app matches the desired state.")]
    public async Task GroupPresentCreatesUpdatesOrSkips(string snapshot, string? mutation, string summary)
    {
        var pipeline = PipelineBuilder.Build("Group", graph =>
            graph.EnsureLinuxGroup("app", gid: 1200, system: true, name: Name));
        var before = Row(snapshot);
        var after = Row("app:x:1200:");
        var fixture = Fixture(pipeline, before, before, before);
        var probe = Probe(pipeline, "linux-group");
        Assert.Contains("getent group -- 'app'", probe);
        Assert.DoesNotContain("groupadd", probe);
        if (mutation is not null)
        {
            var apply = Apply(pipeline, before);
            Assert.Contains(mutation + " >/dev/null", apply);
            Assert.Contains(probe, apply);
            fixture.Target("node").WithCommandResponse(apply, after);
        }

        var plan = await fixture.PlanAsync(pipeline);
        plan.AssertSucceeded().AssertReconcile("node", Name, "linux-group", mutation is not null);
        Assert.Equal(summary, Assert.Single(plan.Steps).Summary);
        Assert.Single(fixture.Target("node").Commands);

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded()
            .AssertReconcile("node", Name, "linux-group", mutation is not null);
        Assert.Equal(mutation is null ? 3 : 4, fixture.Target("node").Commands.Count);
    }

    [Theory]
    [InlineData("missing", false)]
    [InlineData("app:x:1200:", true)]
    public async Task GroupAbsentOnlyRemovesExistingGroup(string snapshot, bool changed)
    {
        var pipeline = PipelineBuilder.Build("Group", graph =>
            graph.EnsureLinuxGroup("app", LinuxResourceState.Absent, name: Name));
        var before = Row(snapshot);
        var fixture = Fixture(pipeline, before);
        if (changed)
        {
            var apply = Apply(pipeline, before);
            Assert.Contains("groupdel -- 'app'", apply);
            fixture.Target("node").WithCommandResponse(apply, Missing);
        }
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, "linux-group", changed);
        Assert.Equal(changed ? 3 : 2, fixture.Target("node").Commands.Count);
    }

    [Fact]
    public async Task UserCreationQuotesEveryValueAndUsesSystemFlagOnlyOnCreation()
    {
        var pipeline = PipelineBuilder.Build("User", graph =>
            graph.EnsureLinuxUser("app", uid: 2300, primaryGroup: "app",
                groups: ["staff", "logs", "staff"], home: "/srv/O'Brien", shell: "/opt/shell with space",
                comment: "O'Brien; $HOME", system: true, name: Name));
        var fixture = Fixture(pipeline, Missing);
        var probe = Probe(pipeline, "linux-user");
        Assert.Contains("getent passwd -- 'app'", probe);
        Assert.Contains("id -gn -- 'app'", probe);
        Assert.Contains("id -Gn -z -- 'app'", probe);
        Assert.DoesNotContain("useradd", probe);
        var apply = Apply(pipeline, Missing);
        Assert.Contains("useradd -r -u '2300' -g 'app' -G 'staff,logs' -d '/srv/O'\"'\"'Brien' " +
            "-s '/opt/shell with space' -c 'O'\"'\"'Brien; $HOME' -- 'app'", apply);
        var after = Row("app:x:2300:1000:O'Brien; $HOME:/srv/O'Brien:/opt/shell with space\napp\nlogs\0app\0staff\0");
        fixture.Target("node").WithCommandResponse(apply, after);

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, "linux-user", true);
        fixture.Target("node").AssertCommandInvoked(apply, 1);
    }

    [Theory]
    [InlineData(true, " -m")]
    [InlineData(false, " -M")]
    [InlineData(null, "")]
    public async Task UserCreationControlsHomeDirectoryCreation(bool? createHome, string expectedOption)
    {
        var pipeline = PipelineBuilder.Build("User", graph =>
            graph.EnsureLinuxUser("app", home: "/srv/app", system: true, name: Name, createHome: createHome));
        var fixture = Fixture(pipeline, Missing);
        var apply = Apply(pipeline, Missing);
        Assert.Contains($"useradd -r -d '/srv/app'{expectedOption} -- 'app' >/dev/null", apply);
        fixture.Target("node").WithCommandResponse(apply, Row("app:x:2300:1200::/srv/app:/bin/sh"));

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, "linux-user", true);
        fixture.Target("node").AssertCommandInvoked(apply, 1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task UserUpdatesOnlyDriftingFieldsAndIsIdempotent(bool? createHome)
    {
        var pipeline = PipelineBuilder.Build("User", graph =>
            graph.EnsureLinuxUser("app", uid: 2300, primaryGroup: "app", groups: ["logs", "staff"],
                home: "/srv/app", shell: "/bin/sh", comment: "", system: true, name: Name, createHome: createHome));
        var before = Row("app:x:2200:1200:Old comment:/srv/app:/bin/bash\nold\nold\0logs\0extra\0");
        var after = Row("app:x:2300:1201::/srv/app:/bin/sh\napp\nstaff\0logs\0app\0");
        var apply = Apply(pipeline, before);
        Assert.Contains("usermod -u '2300' -g 'app' -G 'logs,staff' -s '/bin/sh' -c '' -- 'app'", apply);
        Assert.DoesNotContain(" -d ", apply);
        Assert.DoesNotContain(" -m ", apply);
        Assert.DoesNotContain(" -M ", apply);
        Assert.DoesNotContain(" -r ", apply);
        var fixture = Fixture(pipeline, before, before, after);
        fixture.Target("node").WithCommandResponse(apply, after);

        (await fixture.AssertIdempotentAsync(pipeline)).AssertReconcile("node", Name, "linux-user", false);
        fixture.Target("node").AssertCommandInvoked(apply, 1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task UserWithNoManagedAttributesIsUnchanged(bool? createHome)
    {
        var pipeline = PipelineBuilder.Build("User", graph =>
            graph.EnsureLinuxUser("app", name: Name, createHome: createHome));
        var before = Row("app:x:2300:1200:Existing:/srv/app:/bin/bash");
        var fixture = Fixture(pipeline, before);
        Assert.DoesNotContain("id -", Probe(pipeline, "linux-user"));

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, "linux-user", false);
        Assert.Equal(2, fixture.Target("node").Commands.Count);
    }

    [Theory]
    [InlineData("app\0staff\0logs\0", true)]
    [InlineData("app\0", false)]
    public async Task EmptyGroupListRemovesSupplementaryGroupsButKeepsPrimary(string current, bool changed)
    {
        var pipeline = PipelineBuilder.Build("User", graph =>
            graph.EnsureLinuxUser("app", groups: [], name: Name));
        var before = Row($"app:x:2300:1200::/srv/app:/bin/sh\napp\n{current}");
        var fixture = Fixture(pipeline, before);
        if (changed)
        {
            var apply = Apply(pipeline, before);
            Assert.Contains("usermod -G '' -- 'app'", apply);
            Assert.DoesNotContain(" -g ", apply);
            fixture.Target("node").WithCommandResponse(apply, Row("app:x:2300:1200::/srv/app:/bin/sh\napp\napp\0"));
        }
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, "linux-user", changed);
        Assert.Equal(changed ? 3 : 2, fixture.Target("node").Commands.Count);
    }

    [Theory]
    [InlineData("domain.app")]
    [InlineData("build team")]
    [InlineData("long_existing_primary_group_name_123456789")]
    public async Task ObservedPrimaryGroupCanDifferFromDeclaredNameConvention(string current)
    {
        var pipeline = PipelineBuilder.Build("User", graph =>
            graph.EnsureLinuxUser("app", primaryGroup: "app", name: Name));
        var before = Row($"app:x:2300:1200::/srv/app:/bin/sh\n{current}");
        var after = Row("app:x:2300:1201::/srv/app:/bin/sh\napp");
        var fixture = Fixture(pipeline, before, before, before);
        var apply = Apply(pipeline, before);
        Assert.Contains("usermod -g 'app' -- 'app'", apply);
        fixture.Target("node").WithCommandResponse(apply, after);

        var plan = await fixture.PlanAsync(pipeline);
        plan.AssertSucceeded().AssertReconcile("node", Name, "linux-user", true);
        Assert.Equal("Update user app: primary group.", Assert.Single(plan.Steps).Summary);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, "linux-user", true);
        fixture.Target("node").AssertCommandInvoked(apply, 1);
    }

    [Fact]
    public async Task ObservedGroupNamesOutsideDeclaredConventionCanBeCleared()
    {
        var pipeline = PipelineBuilder.Build("User", graph =>
            graph.EnsureLinuxUser("app", groups: [], name: Name));
        var before = Row("app:x:2300:1200::/srv/app:/bin/sh\ndomain.app\ndomain.app\0extra.group\0long_existing_supplementary_group_name_123456789\0");
        var after = Row("app:x:2300:1200::/srv/app:/bin/sh\ndomain.app\ndomain.app\0");
        var fixture = Fixture(pipeline, before, before, before, after, after);
        var apply = Apply(pipeline, before);
        Assert.Contains("usermod -G '' -- 'app'", apply);
        fixture.Target("node").WithCommandResponse(apply, after);

        var plan = await fixture.PlanAsync(pipeline);
        plan.AssertSucceeded().AssertReconcile("node", Name, "linux-user", true);
        Assert.Equal("Update user app: supplementary groups.", Assert.Single(plan.Steps).Summary);
        (await fixture.AssertIdempotentAsync(pipeline)).AssertReconcile("node", Name, "linux-user", false);
        fixture.Target("node").AssertCommandInvoked(apply, 1);
    }

    [Fact]
    public async Task RemainingObservedGroupDriftFailsApplyVerification()
    {
        var pipeline = PipelineBuilder.Build("User", graph =>
            graph.EnsureLinuxUser("app", groups: [], name: Name));
        var before = Row("app:x:2300:1200::/srv/app:/bin/sh\napp\napp\0extra.group\0");
        var fixture = Fixture(pipeline, before);
        var apply = Apply(pipeline, before);
        fixture.Target("node").WithCommandResponse(apply, before);

        var result = await fixture.ApplyAsync(pipeline);
        Assert.False(result.Succeeded);
        Assert.Equal(StepOutcome.Failed, Assert.Single(result.Steps).Outcome);
        fixture.Target("node").AssertCommandInvoked(apply, 1);
    }

    [Fact]
    public async Task RequestedGroupListIgnoresPrimaryAndOrdering()
    {
        var pipeline = PipelineBuilder.Build("User", graph =>
            graph.EnsureLinuxUser("app", primaryGroup: "app", groups: ["logs", "app", "staff", "logs"], name: Name));
        var fixture = Fixture(pipeline, Row("app:x:2300:1200::/srv/app:/bin/sh\napp\nstaff\0logs\0app\0"));

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, "linux-user", false);
        Assert.Equal(2, fixture.Target("node").Commands.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AGroupNameContainingSpacesDoesNotMatchSeparateRequestedGroups(bool converges)
    {
        var pipeline = PipelineBuilder.Build("User", graph =>
            graph.EnsureLinuxUser("app", groups: ["build", "team"], name: Name));
        var before = Row("app:x:2300:1200::/srv/app:/bin/sh\napp\napp\0build team\0");
        var after = Row("app:x:2300:1200::/srv/app:/bin/sh\napp\napp\0build\0team\0");
        var fixture = Fixture(pipeline, before, before, before, after, after);
        var apply = Apply(pipeline, before);
        Assert.Contains("usermod -G 'build,team' -- 'app'", apply);
        fixture.Target("node").WithCommandResponse(apply, converges ? after : before);

        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, "linux-user", true);
        var result = await fixture.ApplyAsync(pipeline);
        if (converges)
        {
            result.AssertSucceeded().AssertReconcile("node", Name, "linux-user", true);
            (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, "linux-user", false);
        }
        else
        {
            Assert.False(result.Succeeded);
            Assert.Equal(StepOutcome.Failed, Assert.Single(result.Steps).Outcome);
        }
        fixture.Target("node").AssertCommandInvoked(apply, 1);
    }

    [Fact]
    public async Task APrimaryGroupNameContainingSpacesIsExcludedAsOneName()
    {
        var pipeline = PipelineBuilder.Build("User", graph =>
            graph.EnsureLinuxUser("app", groups: ["staff"], name: Name));
        var fixture = Fixture(pipeline, Row("app:x:2300:1200::/srv/app:/bin/sh\nbuild team\nbuild team\0staff\0"));

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, "linux-user", false);
        Assert.Equal(2, fixture.Target("node").Commands.Count);
    }

    [Theory]
    [InlineData("missing", false)]
    [InlineData("app:x:2300:1200::/srv/app:/bin/sh", true)]
    public async Task UserAbsentPreservesHome(string snapshot, bool changed)
    {
        var pipeline = PipelineBuilder.Build("User", graph =>
            graph.EnsureLinuxUser("app", LinuxResourceState.Absent, name: Name, createHome: null));
        var before = Row(snapshot);
        var fixture = Fixture(pipeline, before);
        if (changed)
        {
            var apply = Apply(pipeline, before);
            Assert.Contains("userdel -- 'app'", apply);
            Assert.DoesNotContain("userdel -r", apply);
            Assert.DoesNotContain("rm ", apply);
            fixture.Target("node").WithCommandResponse(apply, Missing);
        }
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, "linux-user", changed);
        Assert.Equal(changed ? 3 : 2, fixture.Target("node").Commands.Count);
    }

    [Theory]
    [InlineData(1, "", "getent failed")]
    [InlineData(2, "", "NSS connection error")]
    [InlineData(127, "", "getent: not found")]
    [InlineData(0, "missing", "lookup error")]
    [InlineData(0, "present\nother:x:1200:", "")]
    [InlineData(0, "present\napp:x:not-a-gid:", "")]
    [InlineData(0, "present\napp:x:1200:\napp:x:1300:", "")]
    public async Task GroupProbeFailureIsNotAbsence(int exitCode, string output, string error)
    {
        var pipeline = PipelineBuilder.Build("Group", graph =>
            graph.EnsureLinuxGroup("app", name: Name));
        var fixture = Fixture(pipeline, new CommandResult(exitCode, output, error));

        Assert.False((await fixture.PlanAsync(pipeline)).Succeeded);
        Assert.False((await fixture.ApplyAsync(pipeline)).Succeeded);
        Assert.All(fixture.Target("node").Commands, command => Assert.Equal(Probe(pipeline, "linux-group"), command.Script));
    }

    [Theory]
    [InlineData(1, "present\napp:x:2300:1200::/srv/app:/bin/sh\napp", "id failed")]
    [InlineData(0, "present\napp:x:2300:1200::/srv/app:/bin/sh\napp", "")]
    [InlineData(0, "present\napp:x:2300:1200::/srv/app:/bin/sh\napp\nlogs\0", "")]
    [InlineData(0, "present\napp:x:2300:1200::/srv/app:/bin/sh\nbad group\nbad group logs", "")]
    [InlineData(0, "present\napp:x:2300:1200::/srv/app:/bin/sh\napp\napp logs", "")]
    [InlineData(0, "present\napp:x:2300:1200::/srv/app:/bin/sh\napp\napp\0logs", "")]
    [InlineData(0, "present\napp:x:2300:1200::/srv/app:/bin/sh\napp\napp\0logs\0\n", "")]
    [InlineData(0, "present\napp:x:2300:1200::/srv/app:/bin/sh\napp\r\napp\0logs\0", "")]
    [InlineData(0, "present\napp:x:2300:1200::/srv/app:/bin/sh\napp\n\0app\0logs\0", "")]
    [InlineData(0, "present\napp:x:2300:1200::/srv/app:/bin/sh\napp\napp\0\0logs\0", "")]
    [InlineData(0, "present\napp:x:2300:1200::/srv/app:/bin/sh\napp\napp\0logs\0\0", "")]
    [InlineData(0, "present\napp:x:2300:1200::/srv/app:/bin/sh\napp\napp\0bad\ngroup\0", "")]
    [InlineData(0, "present\napp:x:2300:1200::/srv/app:/bin/sh\napp\napp\0bad\tgroup\0", "")]
    [InlineData(0, "present\napp:x:2300:1200::/srv/app:/bin/sh\napp\napp\0bad:group\0", "")]
    [InlineData(0, "present\napp:x:not-a-uid:1200::/srv/app:/bin/sh\napp\napp\0", "")]
    public async Task UserProbeFailureIsNotAbsence(int exitCode, string output, string error)
    {
        var pipeline = PipelineBuilder.Build("User", graph =>
            graph.EnsureLinuxUser("app", groups: ["logs"], name: Name));
        var fixture = Fixture(pipeline, new CommandResult(exitCode, output, error));

        Assert.False((await fixture.PlanAsync(pipeline)).Succeeded);
        Assert.False((await fixture.ApplyAsync(pipeline)).Succeeded);
        Assert.All(fixture.Target("node").Commands, command => Assert.Equal(Probe(pipeline, "linux-user"), command.Script));
    }

    [Theory]
    [InlineData(1, "", "groupadd failed")]
    [InlineData(0, "missing", "")]
    [InlineData(0, "present\napp:x:1000:", "")]
    public async Task FailedOrNonconvergentMutationFailsApply(int exitCode, string output, string error)
    {
        var pipeline = PipelineBuilder.Build("Group", graph =>
            graph.EnsureLinuxGroup("app", gid: 1200, name: Name));
        var fixture = Fixture(pipeline, Missing);
        var apply = Apply(pipeline, Missing);
        fixture.Target("node").WithCommandResponse(apply, new CommandResult(exitCode, output, error));

        var result = await fixture.ApplyAsync(pipeline);

        Assert.False(result.Succeeded);
        Assert.Equal(StepOutcome.Failed, Assert.Single(result.Steps).Outcome);
        fixture.Target("node").AssertCommandInvoked(apply, 1);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("-option")]
    [InlineData("123")]
    [InlineData("bad,name")]
    [InlineData("bad:name")]
    [InlineData("bad group")]
    [InlineData("domain.app")]
    [InlineData("build team")]
    [InlineData("app\n")]
    [InlineData("app;id")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void RejectsInvalidAccountNames(string? account)
    {
        var builder = new PipelineBuilder("Invalid");
        Assert.Throws<ArgumentException>(() => builder.EnsureLinuxGroup(account!));
        Assert.Throws<ArgumentException>(() => builder.EnsureLinuxUser(account!));
        Assert.Throws<ArgumentException>(() => builder.EnsureLinuxUser("app", groups: [account!]));
        if (account is not null)
            Assert.Throws<ArgumentException>(() => builder.EnsureLinuxUser("app", primaryGroup: account));
        Assert.Empty(builder.Build().Body);
    }

    [Theory]
    [InlineData("//srv/app")]
    [InlineData("/srv//app")]
    [InlineData("/srv/app/")]
    [InlineData("//")]
    public void RejectsNoncanonicalAbsolutePaths(string path)
    {
        var builder = new PipelineBuilder("Invalid");
        Assert.Throws<ArgumentException>(() => builder.EnsureLinuxUser("app", home: path));
        Assert.Throws<ArgumentException>(() => builder.EnsureLinuxUser("app", shell: path));
        Assert.Empty(builder.Build().Body);
    }

    [Fact]
    public async Task RootPathsAreAcceptedWithoutNormalization()
    {
        var pipeline = PipelineBuilder.Build("User", graph =>
            graph.EnsureLinuxUser("app", home: "/", shell: "/", name: Name));
        var fixture = Fixture(pipeline, Row("app:x:2300:1200::/:/"));

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, "linux-user", false);
    }

    [Fact]
    public void RejectsInvalidFieldValuesAndAbsentAttributes()
    {
        var builder = new PipelineBuilder("Invalid");
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.EnsureLinuxGroup("app", gid: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.EnsureLinuxUser("app", uid: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.EnsureLinuxGroup("app", (LinuxResourceState)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.EnsureLinuxUser("app", (LinuxResourceState)99));
        Assert.Throws<ArgumentException>(() => builder.EnsureLinuxUser("app", primaryGroup: "-g"));
        Assert.Throws<ArgumentException>(() => builder.EnsureLinuxUser("app", home: "relative"));
        Assert.Throws<ArgumentException>(() => builder.EnsureLinuxUser("app", home: "/home/../app"));
        Assert.Throws<ArgumentException>(() => builder.EnsureLinuxUser("app", shell: "/bin/./sh"));
        Assert.Throws<ArgumentException>(() => builder.EnsureLinuxUser("app", shell: "/bin/sh\0"));
        Assert.Throws<ArgumentException>(() => builder.EnsureLinuxUser("app", comment: "bad:field"));
        Assert.Throws<ArgumentException>(() => builder.EnsureLinuxUser("app", comment: "bad\nfield"));
        Assert.Throws<ArgumentException>(() => builder.EnsureLinuxGroup("app", LinuxResourceState.Absent, system: true));
        Assert.Throws<ArgumentException>(() => builder.EnsureLinuxGroup("app", LinuxResourceState.Absent, gid: 1200));
        Assert.Throws<ArgumentException>(() => builder.EnsureLinuxUser("app", LinuxResourceState.Absent, home: "/home/app"));
        Assert.Throws<ArgumentException>(() => builder.EnsureLinuxUser("app", LinuxResourceState.Absent, groups: []));
        Assert.Throws<ArgumentException>(() => builder.EnsureLinuxUser("app", LinuxResourceState.Absent, createHome: true));
        Assert.Throws<ArgumentException>(() => builder.EnsureLinuxUser("app", LinuxResourceState.Absent, createHome: false));
        Assert.Empty(builder.Build().Body);
    }

    [Fact]
    public async Task AccountOperationsAreLinuxOnly()
    {
        var pipeline = PipelineBuilder.Build("User", graph =>
            graph.EnsureLinuxUser("app", name: Name));
        var fixture = new PipelineFixture().WithTarget(new TargetHost("windows", "windows", TargetOs.Windows));
        var plan = await fixture.PlanAsync(pipeline);
        Assert.False(plan.Succeeded);
        Assert.Contains(plan.Diagnostics, diagnostic => diagnostic.Code == "PLATFORM_MISSING");
        Assert.Empty(fixture.Target("windows").Commands);
    }

    private static CommandResult Row(string output) => new(0, (output == "missing" ? "" : "present\n") + output + (output.EndsWith('\0') ? "" : "\n"), "");

    private static string Probe(Pipeline pipeline, string kind)
    {
        var node = Assert.Single(pipeline.Body.OfType<ReconcileNode>());
        Assert.Equal(kind, node.Kind);
        Assert.False(node.Probe.HasWindows);
        Assert.NotNull(node.Probe.Linux);
        Assert.False(node.Probe.Linux.PreserveShellState);
        return node.Probe.Linux.Script;
    }

    private static string Apply(Pipeline pipeline, CommandResult before)
    {
        var node = Assert.Single(pipeline.Body.OfType<ReconcileNode>());
        var plan = node.Evaluate(before, null!);
        Assert.True(plan.Changed);
        return node.BuildApply(plan.State, null!).Script;
    }

    private static PipelineFixture Fixture(Pipeline pipeline, params CommandResult[] responses) =>
        new PipelineFixture().WithTarget(new TargetHost("node", "node", TargetOs.Linux),
            target => target.WithCommandResponses(Assert.Single(pipeline.Body.OfType<ReconcileNode>()).Probe.Linux!.Script, responses));
}
