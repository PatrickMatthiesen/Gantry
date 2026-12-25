using System.Buffers.Binary;
using System.Text;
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
    public void AuthorizedKeysRetainsOriginalSignature()
    {
        var method = typeof(LinuxConfigurationExtensions).GetMethod(nameof(LinuxConfigurationExtensions.EnsureAuthorizedKeys),
            [typeof(StepBuilder), typeof(string), typeof(string), typeof(string), typeof(IEnumerable<string>),
                typeof(LinuxResourceState), typeof(string)]);
        Assert.NotNull(method);
        Assert.Equal(typeof(ValueRef<ChangeResult>), method.ReturnType);
        Assert.All(method.GetParameters(), parameter => Assert.False(parameter.IsOptional));

        var builder = new PipelineBuilder("Original signature");
        builder.EnsureAuthorizedKeys("alice", "alice", Home, [Key], LinuxResourceState.Present, "Keys");
        Assert.IsType<WriteFileNode>(builder.Build().Body[1]);
    }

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

    [Fact]
    public async Task NonExclusiveAuthorizedKeysPreservesAndAppendsDistinctKeys()
    {
        var fixture = Fixture();
        var unrelated = WireKey("ssh-ed25519", "ssh-ed25519", Enumerable.Repeat((byte)2, 32).ToArray());
        var existing = "# existing keys\r\n\r\n" + unrelated + " unrelated\n" +
            "  \t" + Key.Replace(" alice", " original comment").Replace(" ", "\t") + "\r\n" +
            "unrecognized line without final newline";
        var target = fixture.Target("linux").WithFile(KeysPath, existing);
        var builder = new PipelineBuilder("Append keys");
        var output = builder.EnsureAuthorizedKeys("alice", "alice", Home,
            [Key, OtherKey, OtherKey, OtherKey.Replace("second", "different comment")],
            LinuxResourceState.Present, "Keys", false);
        var pipeline = builder.Build();
        Assert.Collection(pipeline.Body,
            node =>
            {
                var directory = Assert.IsType<EnsureDirectoryNode>(node);
                Assert.Equal(Ssh, directory.Path.Linux);
                Assert.False(directory.Path.HasWindows);
                AssertAccess(directory.Access, "alice", "alice", 0x1c0);
            },
            node =>
            {
                var file = Assert.IsType<TransformFileNode>(node);
                Assert.Equal(KeysPath, file.Path.Linux);
                Assert.False(file.Path.HasWindows);
                AssertAccess(file.Access, "alice", "alice", 0x180);
            },
            node => Assert.Same(output, Assert.IsType<ComputeNode<ChangeResult>>(node).Output));

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertChanged("linux", "Keys");
        target.AssertFile(KeysPath, existing + "\n" + OtherKey + "\n");
        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertStep("linux", "Keys", PlanDisposition.NoChange);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded()
            .AssertStep("linux", "Keys: .ssh directory", StepOutcome.Unchanged)
            .AssertStep("linux", "Keys", StepOutcome.Unchanged);
        target.AssertFile(KeysPath, existing + "\n" + OtherKey + "\n");
    }

    [Theory]
    [InlineData("restrict")]
    [InlineData("touch-required,no-verify-required")]
    [InlineData("from=\"192.0.2.1\",command=\"echo hello world\",no-pty")]
    [InlineData("command=\"echo \\\"quoted string\\\"\"")]
    [InlineData("RESTRICT,permitopen=\"localhost:22\",X11-forwarding")]
    [InlineData("environment=\"A=x,y\",expiry-time=\"20300101Z\",no-touch-required,verify-required")]
    public async Task NonExclusiveAuthorizedKeysDoesNotDuplicateRestrictedKeys(string options)
    {
        var fixture = Fixture();
        // Preserve invalid UTF-8 in a comment and the missing final newline byte for byte.
        byte[] existing = [.. "# "u8, 0xff, (byte)'\n',
            .. Encoding.UTF8.GetBytes("\t" + options + "\t" + Key.Replace("alice", "restricted"))];
        var target = fixture.Target("linux").WithFile(KeysPath, existing);
        var pipeline = PipelineBuilder.Build("Restricted keys", builder =>
            builder.EnsureAuthorizedKeys("alice", "alice", Home, [Key], name: "Keys", exclusive: false));
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertChanged("linux", "Keys");
        target.AssertFile(KeysPath, existing);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertStep("linux", "Keys", StepOutcome.Unchanged);
        target.AssertFile(KeysPath, existing);
    }

    [Fact]
    public async Task NonExclusiveAuthorizedKeysRepairsFileAccessWithoutChangingContent()
    {
        var fixture = Fixture();
        var existing = "# existing\r\nrestrict " + Key;
        var target = fixture.Target("linux").WithFile(KeysPath, existing);
        var pipeline = PipelineBuilder.Build("Restricted keys", builder =>
            builder.EnsureAuthorizedKeys("alice", "alice", Home, [Key], name: "Keys", exclusive: false));
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded();
        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertStep("linux", "Keys", PlanDisposition.NoChange);

        var drift = PipelineBuilder.Build("Access drift", builder =>
            builder.WriteFile(builder.Platform.Linux(KeysPath), Encoding.UTF8.GetBytes(existing),
                builder.Platform.Linux(new PosixFileAccess("root", "root", UnixFileMode.UserRead | UnixFileMode.OtherRead))));
        (await fixture.ApplyAsync(drift)).AssertSucceeded();
        var plan = (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertChanged("linux", "Keys");
        Assert.Equal("File permissions change.", Assert.Single(plan.Steps, step => step.Path.Last() == "Keys").Summary);
        target.AssertFile(KeysPath, existing);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertChanged("linux", "Keys");
        target.AssertFile(KeysPath, existing);
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertStep("linux", "Keys", StepOutcome.Unchanged);
    }

    [Fact]
    public async Task NonExclusiveAuthorizedKeysDoesNotTreatCommentTextAsKeys()
    {
        var fixture = Fixture();
        var existing = $"  # {Key}\n{OtherKey} {Key}\nrestrict {OtherKey} {Key}\n" +
            $"command=\"{Key}\" {OtherKey}\n";
        var target = fixture.Target("linux").WithFile(KeysPath, existing);
        var pipeline = PipelineBuilder.Build("Comments", builder =>
            builder.EnsureAuthorizedKeys("alice", "alice", Home, [Key], exclusive: false));
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded();
        target.AssertFile(KeysPath, existing + Key + "\n");
    }

    [Fact]
    public async Task NonExclusiveAuthorizedKeysFailsOnUnterminatedOptionQuote()
    {
        var fixture = Fixture();
        var existing = "# existing\ncommand=\"unterminated " + Key + "\n";
        var target = fixture.Target("linux").WithFile(KeysPath, existing);
        var pipeline = PipelineBuilder.Build("Malformed options", builder =>
            builder.EnsureAuthorizedKeys("alice", "alice", Home, [Key], name: "Keys", exclusive: false));

        var transform = Assert.IsType<TransformFileNode>(pipeline.Body[1]);
        var failure = Assert.Throws<InvalidOperationException>(() => transform.Transform(Encoding.UTF8.GetBytes(existing), null!));
        Assert.Contains("line 2 has an unterminated quote", failure.Message);
        Assert.False((await fixture.ApplyAsync(pipeline)).Succeeded);
        target.AssertFile(KeysPath, existing);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NonExclusiveAuthorizedKeysCreatesMissingFile(bool empty)
    {
        var fixture = Fixture();
        var pipeline = PipelineBuilder.Build("Create keys", builder =>
            builder.EnsureAuthorizedKeys("alice", "alice", Home, empty ? [] : [Key, Key],
                name: "Keys", exclusive: false));
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertChanged("linux", "Keys");
        fixture.Target("linux").AssertFile(KeysPath, empty ? "" : Key + "\n");
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertStep("linux", "Keys", StepOutcome.Unchanged);
    }

    [Fact]
    public async Task NonExclusiveAuthorizedKeysEmptyListPreservesExistingFile()
    {
        var fixture = Fixture();
        var target = fixture.Target("linux").WithFile(KeysPath, Key);
        var pipeline = PipelineBuilder.Build("Empty keys", builder =>
            builder.EnsureAuthorizedKeys("alice", "alice", Home, [], exclusive: false));
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded();
        target.AssertFile(KeysPath, Key);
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
    [InlineData("keys-non-exclusive", KeysPath)]
    public async Task AbsentAuthorizedKeysProbesAndRemovesOnlyManagedFile(string resource, string path)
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
    [InlineData("sudoers", SudoersPath)]
    [InlineData("cron", CronPath)]
    public async Task AbsentDropInUsesFileDeletion(string resource, string path)
    {
        var fixture = Fixture();
        var target = fixture.Target("linux").WithFile(path, "old").WithFile(path + ".unmanaged", "keep");
        var pipeline = Absent(resource);
        var delete = Assert.IsType<DeleteFileNode>(Assert.Single(pipeline.Body));
        Assert.Equal(path, delete.Path.Linux);
        Assert.False(delete.Path.HasWindows);

        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertChanged("linux", "Remove");
        target.AssertFile(path, "old");
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertChanged("linux", "Remove");
        target.AssertFileMissing(path);
        target.AssertFile(path + ".unmanaged", "keep");
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertStep("linux", "Remove", StepOutcome.Unchanged);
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
        var pipeline = Absent("keys");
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
    [InlineData("regular file", "0 755", "directory", 0)]
    [InlineData("regular empty file", "1000 700", "directory", 0)]
    [InlineData("missing", "0 755", "directory", 44)]
    [InlineData("error", "0 755", "directory", 45)]
    [InlineData("symbolic link", "0 755", "directory", 45)]
    [InlineData("directory", "0 755", "directory", 45)]
    [InlineData("regular file", "1001 755", "directory", 45)]
    [InlineData("regular file", "0 775", "directory", 45)]
    [InlineData("regular file", "0 1777", "directory", 45)]
    [InlineData("regular file", "0 755", "symbolic link", 45)]
    [InlineData("regular file", "0 755", "regular file", 45)]
    [InlineData("regular file", "0 755", "error", 45)]
    [InlineData("regular file", "0 755", "missing", 44)]
    public async Task ManagedFileProbeWalksTrustedAncestors(string leaf, string metadata, string ancestor, int expected)
    {
        if (!OperatingSystem.IsLinux())
            return;
        var pipeline = PipelineBuilder.Build("Home", builder =>
            builder.EnsureAuthorizedKeys("alice", "alice", "/home/alice's home", state: LinuxResourceState.Absent));
        var probe = Assert.IsAssignableFrom<ReconcileNode>(Assert.Single(pipeline.Body)).Probe.Linux.Script;

        // Run the generated script in a POSIX shell against deterministic stat/id stubs.
        // The stubs recognize exact arguments and do not touch the host filesystem.
        await using var shell = TransportFileRegressionTests.StartShell(ShellKind.Sh);
        var command = new ShellCommand($$"""
            id() { printf '1000\n'; }
            stat() {
                [ "$#" = 4 ] && [ "$1" = -c ] && [ "$3" = -- ] || return 1
                case "$4" in
                    /|/home) kind=directory; metadata='0 755' ;;
                    "/home/alice's home") kind='{{ancestor}}'; metadata='{{metadata}}' ;;
                    "/home/alice's home/.ssh") kind=directory; metadata='1000 700' ;;
                    "/home/alice's home/.ssh/authorized_keys") kind='{{leaf}}' ;;
                    *) return 1 ;;
                esac
                case "$kind" in
                    missing) printf 'stat: No such file or directory\n' >&2; return 1 ;;
                    error) printf 'stat: Permission denied\n' >&2; return 1 ;;
                esac
                case "$2" in
                    %F) printf '%s\n' "$kind" ;;
                    '%u %a') printf '%s\n' "$metadata" ;;
                    *) return 1 ;;
                esac
            }
            {{probe}}
            """);
        Assert.Equal(expected, (await shell.ExecuteAsync(command)).ExitCode);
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
    [InlineData("alice.root")]
    [InlineData("alice$")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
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
    [InlineData("ssh-ed25519 A")]
    [InlineData("ssh-ed25519 AAAA")]
    [InlineData("ssh-rsa AAAA")]
    [InlineData("restrict " + Key)]
    [InlineData("ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    public void RejectsInvalidKeys(string key)
    {
        var builder = new PipelineBuilder("Invalid");
        Assert.Throws<ArgumentException>(() => builder.EnsureAuthorizedKeys("alice", "alice", Home, [Key, key]));
        Assert.Throws<ArgumentException>(() => builder.EnsureAuthorizedKeys("alice", "alice", Home, [Key, key], exclusive: false));
        Assert.Empty(builder.Build().Body);
    }

    [Fact]
    public void SupportsSshPublicKeyWireFormats()
    {
        var keys = new[]
        {
            Key,
            WireKey("ssh-rsa", "ssh-rsa", new byte[] { 1, 0, 1 }, new byte[] { 0, 128 }),
            WireKey("ssh-dss", "ssh-dss", new byte[] { 1 }, new byte[] { 2 }, new byte[] { 3 }, new byte[] { 4 }),
            WireKey("ecdsa-sha2-nistp256", "ecdsa-sha2-nistp256", "nistp256"u8.ToArray(), EcPoint(65)),
            WireKey("ecdsa-sha2-nistp384", "ecdsa-sha2-nistp384", "nistp384"u8.ToArray(), EcPoint(97)),
            WireKey("ecdsa-sha2-nistp521", "ecdsa-sha2-nistp521", "nistp521"u8.ToArray(), EcPoint(133)),
            WireKey("sk-ssh-ed25519@openssh.com", "sk-ssh-ed25519@openssh.com", new byte[32], "ssh:"u8.ToArray()),
            WireKey("sk-ecdsa-sha2-nistp256@openssh.com", "sk-ecdsa-sha2-nistp256@openssh.com",
                "nistp256"u8.ToArray(), EcPoint(65), "ssh:"u8.ToArray())
        };
        var pipeline = PipelineBuilder.Build("Keys", builder =>
            builder.EnsureAuthorizedKeys("alice", "alice", Home, keys));
        Assert.Equal(3, pipeline.Body.Length);
    }

    [Fact]
    public void RejectsMalformedSshWireFormatsBeforeAddingNodes()
    {
        var keys = new[]
        {
            WireKey("rsa-sha2-256", "ssh-rsa", new byte[] { 1, 0, 1 }, new byte[] { 0, 128 }),
            WireKey("rsa-sha2-512", "ssh-rsa", new byte[] { 1, 0, 1 }, new byte[] { 0, 128 }),
            WireKey("ssh-ed25519", "ssh-rsa", new byte[32]),
            WireKey("ssh-ed25519", "ssh-ed25519\0\0", new byte[32]),
            WireKey("ssh-ed25519", "ssh-ed25519", new byte[31]),
            WireKey("ssh-ed25519", "ssh-ed25519", new byte[32], []),
            WireKey("ssh-rsa", "ssh-rsa", new byte[] { 128 }, new byte[] { 1 }),
            WireKey("ssh-rsa", "ssh-rsa", new byte[] { 0, 1 }, new byte[] { 1 }),
            WireKey("ssh-rsa", "ssh-rsa", new byte[] { 1 }),
            WireKey("ecdsa-sha2-nistp256", "ecdsa-sha2-nistp256", "nistp384"u8.ToArray(), EcPoint(65)),
            WireKey("ecdsa-sha2-nistp256", "ecdsa-sha2-nistp256", "nistp256\0\0"u8.ToArray(), EcPoint(65)),
            WireKey("ecdsa-sha2-nistp256", "ecdsa-sha2-nistp256", "nistp256"u8.ToArray(), EcPoint(64)),
            WireKey("sk-ssh-ed25519@openssh.com", "sk-ssh-ed25519@openssh.com", new byte[32]),
            WireKey("sk-ssh-ed25519@openssh.com", "sk-ssh-ed25519@openssh.com", new byte[32], [0]),
            WireKey("sk-ssh-ed25519@openssh.com", "sk-ssh-ed25519@openssh.com", new byte[32], "ssh:\0application"u8.ToArray()),
            WireKey("sk-ssh-ed25519@openssh.com", "sk-ssh-ed25519@openssh.com", new byte[32], "ssh:\0\0"u8.ToArray()),
            WireKey("ssh-unknown", "ssh-unknown", new byte[32]),
            "ssh-ed25519 " + Convert.ToBase64String([255, 255, 255, 255])
        };
        foreach (var key in keys)
        {
            var builder = new PipelineBuilder("Invalid key");
            Assert.Throws<ArgumentException>(() => builder.EnsureAuthorizedKeys("alice", "alice", Home, [Key, key]));
            Assert.Throws<ArgumentException>(() => builder.EnsureAuthorizedKeys("alice", "alice", Home, [Key, key], exclusive: false));
            Assert.Empty(builder.Build().Body);
        }
    }

    private static string WireKey(string type, string wireType, params byte[][] fields)
    {
        using var blob = new MemoryStream();
        Span<byte> length = stackalloc byte[4];
        foreach (var field in fields.Prepend(Encoding.ASCII.GetBytes(wireType)))
        {
            BinaryPrimitives.WriteUInt32BigEndian(length, (uint)field.Length);
            blob.Write(length);
            blob.Write(field);
        }
        return type + " " + Convert.ToBase64String(blob.ToArray());
    }

    private static byte[] EcPoint(int length)
    {
        var point = new byte[length];
        point[0] = 4;
        return point;
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void RejectsInvalidStepNameBeforeAddingNodes(string name)
    {
        var builder = new PipelineBuilder("Invalid name");
        Assert.Throws<ArgumentException>(() => builder.EnsureAuthorizedKeys("alice", "alice", Home, [Key], name: name));
        Assert.Throws<ArgumentException>(() => builder.EnsureSudoersRule("maintenance", Rule, name: name));
        Assert.Throws<ArgumentException>(() => builder.EnsureCronJob("maintenance", Schedule, "alice", Command, name: name));
        Assert.Empty(builder.Build().Body);
    }

    [Fact]
    public void RejectsPresentOnlyArgumentsWhenAbsent()
    {
        var builder = new PipelineBuilder("Invalid absent declaration");
        const LinuxResourceState absent = LinuxResourceState.Absent;
        Assert.Throws<ArgumentException>(() => builder.EnsureAuthorizedKeys("alice", "alice", Home, [], absent));
        Assert.Throws<ArgumentException>(() => builder.EnsureAuthorizedKeys("alice", "alice", Home, [], absent, exclusive: false));
        Assert.Throws<ArgumentException>(() => builder.EnsureSudoersRule("maintenance", Rule, absent));
        Assert.Throws<ArgumentException>(() => builder.EnsureCronJob("maintenance", schedule: Schedule, state: absent));
        Assert.Throws<ArgumentException>(() => builder.EnsureCronJob("maintenance", user: "alice", state: absent));
        Assert.Throws<ArgumentException>(() => builder.EnsureCronJob("maintenance", command: Command, state: absent));
        Assert.Empty(builder.Build().Body);
    }

    [Fact]
    public async Task CronPreservesPercentSyntaxVerbatim()
    {
        var fixture = Fixture();
        const string command = @"printf '\%s' hello%input";
        var pipeline = PipelineBuilder.Build("Cron", builder =>
            builder.EnsureCronJob("maintenance", Schedule, "alice", command));
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded();
        fixture.Target("linux").AssertFile(CronPath, $"{Schedule} alice {command}\n");
    }

    [Theory]
    [InlineData("Defaults env_reset")]
    [InlineData("User_Alias ADMINS = alice")]
    [InlineData("alice.root ALL=(root) /usr/bin/id")]
    [InlineData("%alice$ ALL=(root) /usr/bin/id")]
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
            case "keys-non-exclusive":
                builder.EnsureAuthorizedKeys("alice", "alice", Home, state: LinuxResourceState.Absent,
                    name: "Remove", exclusive: resource == "keys");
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
