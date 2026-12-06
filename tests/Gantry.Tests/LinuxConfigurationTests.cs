using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Modules.Linux;
using Gantry.Testing;
using Xunit;

namespace Gantry.Tests;

public sealed class LinuxConfigurationTests
{
    private const string Home = "/home/alice";
    private const string Ssh = Home + "/.ssh";
    private const string KeysPath = Ssh + "/authorized_keys";
    private const string SudoersPath = "/etc/sudoers.d/maintenance";
    private const string CronPath = "/etc/cron.d/maintenance";
    private const string Key = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA alice";
    private const string OtherKey = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB second";
    private const string Rule = "alice ALL=(root) /usr/bin/id";
    private const string Schedule = "15 3 * * 1-5";
    private const string Command = "/usr/bin/true";
    private const string Validator = "visudo -cf \"$GANTRY_VALIDATION_PATH\"";

    [Fact]
    public async Task AuthorizedKeysCreatesExactFileAndRepairsDrift()
    {
        var fixture = Fixture();
        var target = fixture.Target("linux");
        var builder = new PipelineBuilder("Keys");
        var output = builder.EnsureAuthorizedKeys("alice", "alice", Home, [Key, OtherKey], name: "Keys");
        var pipeline = builder.Build();

        Assert.Collection(pipeline.Body,
            node =>
            {
                var directory = Assert.IsType<EnsureDirectoryNode>(node);
                Assert.Equal(Ssh, directory.Path.Linux);
                Assert.False(directory.Path.HasWindows);
                AssertAccess(directory.Access, "alice", "alice", 0x1c0);
            },
            node => AssertWrite(node, KeysPath, Assert.IsType<WriteFileNode>(node).Output, "alice", "alice", 0x180),
            node => Assert.Same(output, Assert.IsType<ComputeNode<ChangeResult>>(node).Output));

        (await fixture.PlanAsync(pipeline)).AssertSucceeded()
            .AssertChanged("linux", "Keys: .ssh directory")
            .AssertStep("linux", "Keys", PlanDisposition.Deferred);
        target.AssertFileMissing(KeysPath);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertChanged("linux", "Keys");
        target.AssertFile(KeysPath, Key + "\n" + OtherKey + "\n");
        (await fixture.PlanAsync(pipeline)).AssertSucceeded()
            .AssertStep("linux", "Keys: .ssh directory", PlanDisposition.NoChange)
            .AssertStep("linux", "Keys", PlanDisposition.NoChange);

        target.WithFile(KeysPath, OtherKey + "\n");
        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertChanged("linux", "Keys");
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertChanged("linux", "Keys");
        target.AssertFile(KeysPath, Key + "\n" + OtherKey + "\n");
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded()
            .AssertStep("linux", "Keys: .ssh directory", StepOutcome.Unchanged)
            .AssertStep("linux", "Keys", StepOutcome.Unchanged);
    }

    [Fact]
    public async Task AuthorizedKeysSupportsAnExplicitEmptyList()
    {
        var fixture = Fixture();
        var pipeline = PipelineBuilder.Build("Empty keys", builder =>
            builder.EnsureAuthorizedKeys("alice", "alice", Home, []));
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded();
        fixture.Target("linux").AssertFile(KeysPath, "");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SudoersAndCronCreateRepairAndConverge(bool drift)
    {
        var fixture = Fixture();
        var target = fixture.Target("linux").WithCommandResponse(Validator, new CommandResult(0, "", ""));
        if (drift)
        {
            target.WithFile(SudoersPath, "# old\n");
            target.WithFile(CronPath, "# old\n");
        }
        var builder = new PipelineBuilder("Configuration");
        var sudoers = builder.EnsureSudoersRule("maintenance", Rule, name: "Sudoers");
        var cron = builder.EnsureCronJob("maintenance", Schedule, "alice", Command, name: "Cron");
        var pipeline = builder.Build();
        Assert.Collection(pipeline.Body,
            node => AssertWrite(node, SudoersPath, sudoers, "root", "root", 0x120, "visudo -cf %s"),
            node => AssertWrite(node, CronPath, cron, "root", "root", 0x1a4));

        (await fixture.PlanAsync(pipeline)).AssertSucceeded()
            .AssertChanged("linux", "Sudoers").AssertChanged("linux", "Cron");
        target.AssertCommandInvoked(Validator, 0);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded()
            .AssertChanged("linux", "Sudoers").AssertChanged("linux", "Cron");
        target.AssertFile(SudoersPath, Rule + "\n");
        target.AssertFile(CronPath, $"{Schedule} alice {Command}\n");
        var validation = Assert.Single(target.Commands, command => command.Script == Validator);
        Assert.NotNull(validation.Environment);
        Assert.StartsWith(SudoersPath + ".gantry-", validation.Environment["GANTRY_VALIDATION_PATH"]);
        (await fixture.PlanAsync(pipeline)).AssertSucceeded()
            .AssertStep("linux", "Sudoers", PlanDisposition.NoChange)
            .AssertStep("linux", "Cron", PlanDisposition.NoChange);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded()
            .AssertStep("linux", "Sudoers", StepOutcome.Unchanged)
            .AssertStep("linux", "Cron", StepOutcome.Unchanged);
        target.AssertCommandInvoked(Validator, 1);
    }

    [Fact]
    public async Task InvalidStagedSudoersRuleDoesNotReplaceLiveFile()
    {
        var fixture = Fixture();
        var target = fixture.Target("linux").WithFile(SudoersPath, "# prior\n")
            .WithCommandResponse(Validator, new CommandResult(1, "", "syntax error"));
        var pipeline = PipelineBuilder.Build("Sudoers", builder =>
            builder.EnsureSudoersRule("maintenance", Rule));
        Assert.False((await fixture.ApplyAsync(pipeline)).Succeeded);
        target.AssertFile(SudoersPath, "# prior\n");
        var validation = Assert.Single(target.Commands, command => command.Script == Validator);
        target.AssertFileMissing(validation.Environment!["GANTRY_VALIDATION_PATH"]);
    }

    [Theory]
    [InlineData("keys", KeysPath)]
    [InlineData("sudoers", SudoersPath)]
    [InlineData("cron", CronPath)]
    public async Task AbsentProbesAndRemovesOnlyManagedFile(string resource, string path)
    {
        var pipeline = Absent(resource);
        var node = Assert.IsAssignableFrom<ReconcileNode>(Assert.Single(pipeline.Body));
        Assert.False(node.Probe.HasWindows);
        var probe = node.Probe.Linux.Script;
        Assert.Contains("stat -c '%F'", probe);
        Assert.Contains("'" + path + "'", probe);
        Assert.DoesNotContain("rm ", probe);

        var fixture = Fixture();
        var target = fixture.Target("linux");
        var present = new CommandResult(0, "", "");
        var absent = new CommandResult(44, "", "");
        // Apply performs a fresh preflight and probe. These are scripted shell results, not
        // an emulation of rm's filesystem effects.
        target.WithCommandResponses(probe, present, present, present, absent)
            .WithFile(path + ".unmanaged", "keep");
        var apply = node.BuildApply(true, null!).Script;
        Assert.Contains("rm -- '" + path + "'", apply);
        Assert.DoesNotContain("rm -r", apply);
        target.WithCommandResponse(apply, new CommandResult(0, "removed\n", ""));

        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertChanged("linux", "Remove");
        target.AssertCommandInvoked(apply, 0);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertChanged("linux", "Remove");
        (await fixture.PlanAsync(pipeline)).AssertSucceeded()
            .AssertStep("linux", "Remove", PlanDisposition.NoChange);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded()
            .AssertStep("linux", "Remove", StepOutcome.Unchanged);
        target.AssertCommandInvoked(apply, 1);
        target.AssertFile(path + ".unmanaged", "keep");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(45)]
    [InlineData(127)]
    public async Task ProbeFailuresAreNotTreatedAsMissing(int exitCode)
    {
        var pipeline = Absent("keys");
        var node = Assert.IsAssignableFrom<ReconcileNode>(Assert.Single(pipeline.Body));
        var fixture = Fixture();
        var target = fixture.Target("linux")
            .WithCommandResponse(node.Probe.Linux.Script, new CommandResult(exitCode, "", "failure"));
        Assert.False((await fixture.PlanAsync(pipeline)).Succeeded);
        Assert.False((await fixture.ApplyAsync(pipeline)).Succeeded);
        target.AssertCommandInvoked(node.BuildApply(true, null!).Script, 0);
    }

    [Fact]
    public async Task AbsentWhenFileDisappearsBeforeRemovalReportsUnchanged()
    {
        var pipeline = Absent("cron");
        var node = Assert.IsAssignableFrom<ReconcileNode>(Assert.Single(pipeline.Body));
        var fixture = Fixture();
        fixture.Target("linux")
            .WithCommandResponse(node.Probe.Linux.Script, new CommandResult(0, "", ""))
            .WithCommandResponse(node.BuildApply(true, null!).Script, new CommandResult(0, "absent\n", ""));
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded()
            .AssertStep("linux", "Remove", StepOutcome.Unchanged);
    }

    [Fact]
    public void HomePathUsesPosixQuoting()
    {
        var pipeline = PipelineBuilder.Build("Home", builder =>
            builder.EnsureAuthorizedKeys("alice", "alice", "/home/alice's home", state: LinuxResourceState.Absent));
        var node = Assert.IsAssignableFrom<ReconcileNode>(Assert.Single(pipeline.Body));
        const string quoted = "'/home/alice'\"'\"'s home/.ssh/authorized_keys'";
        Assert.Contains(quoted, node.Probe.Linux.Script);
        Assert.Contains("rm -- " + quoted, node.BuildApply(true, null!).Script);
    }

    [Theory]
    [InlineData("../test")]
    [InlineData("/test")]
    [InlineData(".hidden")]
    [InlineData("a.b")]
    [InlineData("a~")]
    [InlineData("a\n")]
    [InlineData("")]
    public void RejectsUnsafeDropInNames(string id)
    {
        var builder = new PipelineBuilder("Invalid");
        Assert.Throws<ArgumentException>(() => builder.EnsureSudoersRule(id, Rule));
        Assert.Throws<ArgumentException>(() => builder.EnsureCronJob(id, Schedule, "alice", Command));
        Assert.Throws<ArgumentException>(() => builder.EnsureCronJob(id, state: LinuxResourceState.Absent));
        Assert.Empty(builder.Build().Body);
    }

    [Theory]
    [InlineData("relative")]
    [InlineData("/")]
    [InlineData("/home/../alice")]
    [InlineData("/home/./alice")]
    [InlineData("/home//alice")]
    [InlineData("/home/alice/")]
    [InlineData("/home/alice\0")]
    public void RejectsInvalidHomePaths(string path)
    {
        var builder = new PipelineBuilder("Invalid");
        Assert.Throws<ArgumentException>(() => builder.EnsureAuthorizedKeys("alice", "alice", path, [Key]));
        Assert.Throws<ArgumentException>(() => builder.EnsureAuthorizedKeys("alice", "alice", path, state: LinuxResourceState.Absent));
        Assert.Empty(builder.Build().Body);
    }

    [Theory]
    [InlineData("")]
    [InlineData("-alice")]
    [InlineData("alice root")]
    [InlineData("alice\nroot")]
    [InlineData("alice:root")]
    [InlineData("123")]
    public void RejectsInvalidAccounts(string account)
    {
        var builder = new PipelineBuilder("Invalid");
        Assert.Throws<ArgumentException>(() => builder.EnsureAuthorizedKeys(account, "alice", Home, [Key]));
        Assert.Throws<ArgumentException>(() => builder.EnsureAuthorizedKeys("alice", account, Home, [Key]));
        Assert.Throws<ArgumentException>(() => builder.EnsureCronJob("maintenance", Schedule, account, Command));
        Assert.Empty(builder.Build().Body);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a public key")]
    [InlineData("ssh-ed25519 AAAA\nssh-ed25519 BBBB")]
    [InlineData("ssh-ed25519 AAAA\0")]
    [InlineData("ssh-ed25519")]
    public void RejectsInvalidKeys(string key)
    {
        var builder = new PipelineBuilder("Invalid");
        Assert.Throws<ArgumentException>(() => builder.EnsureAuthorizedKeys("alice", "alice", Home, [Key, key]));
        Assert.Empty(builder.Build().Body);
    }

    [Theory]
    [InlineData("Defaults env_reset")]
    [InlineData("User_Alias ADMINS = alice")]
    [InlineData("@include /etc/other")]
    [InlineData("#include /etc/other")]
    [InlineData("alice ALL=(root) /usr/bin/id\n# another rule")]
    [InlineData("alice ALL=(root) /usr/bin/id\\")]
    [InlineData("")]
    public void RejectsInvalidSudoersInput(string rule)
    {
        var builder = new PipelineBuilder("Invalid");
        Assert.Throws<ArgumentException>(() => builder.EnsureSudoersRule("maintenance", rule));
        Assert.Empty(builder.Build().Body);
    }

    [Theory]
    [InlineData("0 0 * *")]
    [InlineData("60 0 * * *")]
    [InlineData("0 24 * * *")]
    [InlineData("0 0 0 * *")]
    [InlineData("0 0 * 13 *")]
    [InlineData("0 0 * * 8")]
    [InlineData("0 0 * * * alice")]
    [InlineData("*/0 * * * *")]
    [InlineData("2-1 * * * *")]
    [InlineData("0 0 * * *\n")]
    [InlineData("@unknown")]
    public void RejectsInvalidCronSchedule(string schedule)
    {
        var builder = new PipelineBuilder("Invalid");
        Assert.Throws<ArgumentException>(() => builder.EnsureCronJob("maintenance", schedule, "alice", Command));
        Assert.Empty(builder.Build().Body);
    }

    [Theory]
    [InlineData("")]
    [InlineData("true\ntrue")]
    [InlineData("true\r")]
    [InlineData("true\0")]
    [InlineData("true\\")]
    public void RejectsInvalidCronCommand(string command)
    {
        var builder = new PipelineBuilder("Invalid");
        Assert.Throws<ArgumentException>(() => builder.EnsureCronJob("maintenance", Schedule, "alice", command));
        Assert.Empty(builder.Build().Body);
    }

    private static PipelineFixture Fixture() => new PipelineFixture()
        .WithTarget(new TargetHost("linux", "example.invalid", TargetOs.Linux) { User = "alice" });

    private static Pipeline Absent(string resource) => PipelineBuilder.Build("Absent", builder =>
    {
        switch (resource)
        {
            case "keys":
                builder.EnsureAuthorizedKeys("alice", "alice", Home, state: LinuxResourceState.Absent, name: "Remove");
                break;
            case "sudoers":
                builder.EnsureSudoersRule("maintenance", state: LinuxResourceState.Absent, name: "Remove");
                break;
            case "cron":
                builder.EnsureCronJob("maintenance", state: LinuxResourceState.Absent, name: "Remove");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(resource));
        }
    });

    private static void AssertWrite(IrNode node, string path, ValueRef<ChangeResult> output,
        string owner, string group, int mode, string? validateCommand = null)
    {
        var write = Assert.IsType<WriteFileNode>(node);
        Assert.Same(output, write.Output);
        Assert.Equal(path, write.Path.Linux);
        Assert.False(write.Path.HasWindows);
        AssertAccess(write.Access, owner, group, mode);
        Assert.Equal(validateCommand, write.ValidateCommand);
        Assert.False(write.Backup);
    }

    private static void AssertAccess(PlatformProfile<FileAccessSpec>? profile, string owner, string group, int mode)
    {
        Assert.NotNull(profile);
        Assert.False(profile.HasWindows);
        var access = Assert.IsType<PosixFileAccess>(profile.Linux);
        Assert.Equal(owner, access.Owner);
        Assert.Equal(group, access.Group);
        Assert.Equal((UnixFileMode)mode, access.Mode);
    }
}
