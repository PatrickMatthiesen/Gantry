using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Platform;
using Gantry.IntegrationTests.Fixtures;
using Xunit;

namespace Gantry.IntegrationTests;

[Collection(SshCollection.Name)]
[Trait("Category", "LinuxSsh")]
public sealed class LinuxFilesystemIntegrationTests(SshFixture fixture)
{
    [Fact]
    public async Task EnsureDirectoryPlansWithoutMutationAndReconcilesRecursiveCreationAndAccess()
    {
        const string root = "/etc/gantry-test/directories";
        const string created = root + "/missing parent/child's directory";
        const string drifted = root + "/drifted";
        var server = fixture.Server;
        await server.ExecAsync($"""
            mkdir -p {Quote(drifted)}
            chown root:root {Quote(drifted)}
            chmod 2700 {Quote(drifted)}
            """);
        var request = SshFixture.Request(server.Target(elevate: true), "Ensure directories", graph =>
        {
            var access = graph.Platform.Linux(new PosixFileAccess("gantry", "gantry",
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute));
            graph.EnsureDirectory(graph.Platform.Linux(created), access, name: "Create directory");
            graph.EnsureDirectory(graph.Platform.Linux(drifted), access, name: "Fix access");
        });
        var engine = SshFixture.Engine(fixture.Transport());

        var plan = await engine.PlanAsync(request);
        AssertPlan(plan, PlanDisposition.Change, 2);
        await server.ExecAsync($"test ! -e {Quote(root + "/missing parent")}");
        Assert.Equal("root:root 2700", await server.ExecAsync($"stat -c '%U:%G %a' -- {Quote(drifted)}"));

        var first = await engine.ApplyAsync(request);
        AssertApply(first, StepOutcome.Changed, 2);
        await server.ExecAsync($"test -d {Quote(created)}");
        Assert.Equal("gantry:gantry 750", await server.ExecAsync($"stat -c '%U:%G %a' -- {Quote(created)}"));
        Assert.Equal("gantry:gantry 750", await server.ExecAsync($"stat -c '%U:%G %a' -- {Quote(drifted)}"));

        AssertPlan(await engine.PlanAsync(request), PlanDisposition.NoChange, 2);
        AssertApply(await engine.ApplyAsync(request), StepOutcome.Unchanged, 2);
    }

    [Fact]
    public async Task NumericDirectoryOwnershipAndAccessAreIdempotentThroughPathAliases()
    {
        const string root = "/etc/gantry-test/numeric-directory";
        const string path = root + "/parent/owned";
        const string alias = root + "//parent/./owned/";
        var server = fixture.Server;
        var uid = await server.ExecAsync("id -u gantry");
        var gid = await server.ExecAsync("id -g gantry");
        var target = server.Target(elevate: true);
        var engine = SshFixture.Engine(fixture.Transport());
        var request = SshFixture.Request(target, "Numeric directory ownership", graph =>
            graph.EnsureDirectory(graph.Platform.Linux(alias),
                graph.Platform.Linux(new PosixFileAccess("000" + uid, "000" + gid,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute))));

        AssertPlan(await engine.PlanAsync(request), PlanDisposition.Change, 1);
        await server.ExecAsync($"test ! -e {Quote(root)}");
        AssertApply(await engine.ApplyAsync(request), StepOutcome.Changed, 1);
        Assert.Equal($"{uid}:{gid} 750", await server.ExecAsync($"stat -c '%u:%g %a' -- {Quote(path)}"));
        AssertPlan(await engine.PlanAsync(request), PlanDisposition.NoChange, 1);
        AssertApply(await engine.ApplyAsync(request), StepOutcome.Unchanged, 1);
        await server.ExecAsync($"chown root:root -- {Quote(path)}; chmod 0700 -- {Quote(path)}");
        AssertPlan(await engine.PlanAsync(request), PlanDisposition.Change, 1);
        AssertApply(await engine.ApplyAsync(request), StepOutcome.Changed, 1);
        Assert.Equal($"{uid}:{gid} 750", await server.ExecAsync($"stat -c '%u:%g %a' -- {Quote(path)}"));
        AssertPlan(await engine.PlanAsync(request), PlanDisposition.NoChange, 1);
        AssertApply(await engine.ApplyAsync(request), StepOutcome.Unchanged, 1);
    }

    [Fact]
    public async Task RecursiveDirectoryCreationRemovesSharedWriteBitsWithUmask0002()
    {
        const string root = "/etc/gantry-test/recursive-umask";
        const string parent = root + "/parent";
        const string child = parent + "/child";
        var server = fixture.Server;
        await using var session = await fixture.Transport().OpenSessionAsync(server.Target(elevate: true));
        var mask = await session.ExecuteAsync(new ShellCommand("umask 0002; umask") { PreserveShellState = true });
        Assert.Equal(0, mask.ExitCode);
        Assert.Equal("0002", mask.StandardOutput.Trim());
        Assert.True(await session.EnsureDirectoryAsync(child, apply: false));
        await server.ExecAsync($"test ! -e {Quote(root)}");

        Assert.True(await session.EnsureDirectoryAsync(child, apply: true));
        foreach (var path in new[] { root, parent, child })
            Assert.Equal("755", await server.ExecAsync($"stat -c '%a' -- {Quote(path)}"));
        Assert.False(await session.EnsureDirectoryAsync(child, apply: true));
        Assert.Equal("0002", (await SshFixture.RunAsync(session, "umask")).StandardOutput.Trim());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplicitOwnershipUnderSharedWritableStickyParentIsRefused(bool exists)
    {
        var root = "/etc/gantry-test/sticky-" + (exists ? "existing" : "missing");
        var path = root + "/directory";
        var server = fixture.Server;
        await server.ExecAsync($"mkdir -- {Quote(root)}; chmod 1777 -- {Quote(root)}");
        if (exists)
            await server.ExecAsync($"mkdir -m 700 -- {Quote(path)}");
        var request = SshFixture.Request(server.Target(elevate: true), "Refuse explicit ownership under shared parent", graph =>
            graph.EnsureDirectory(graph.Platform.Linux(path),
                graph.Platform.Linux(new PosixFileAccess("gantry", "gantry",
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute))));
        var engine = SshFixture.Engine(fixture.Transport());
        Assert.False((await engine.PlanAsync(request)).Succeeded);
        Assert.False((await engine.ApplyAsync(request)).Succeeded);
        if (exists)
            Assert.Equal("root:root 700", await server.ExecAsync($"stat -c '%U:%G %a' -- {Quote(path)}"));
        else
            await server.ExecAsync($"test ! -e {Quote(path)} && test ! -L {Quote(path)}");
        Assert.Equal("1777", await server.ExecAsync($"stat -c '%a' -- {Quote(root)}"));
    }

    [Fact]
    public async Task EnsureSymlinkCreatesDanglingLinkAndReplacesDriftWithoutTouchingReferent()
    {
        const string root = "/etc/gantry-test/symlinks";
        const string missing = root + "/new link's path";
        const string drifted = root + "/drifted link";
        const string referent = "original target";
        const string desired = "missing target's name";
        var server = fixture.Server;
        await server.ExecAsync($"""
            mkdir -p {Quote(root)}
            printf original > {Quote(root + "/" + referent)}
            ln -s -- {Quote(referent)} {Quote(drifted)}
            """);
        var request = SshFixture.Request(server.Target(elevate: true), "Ensure symlinks", graph =>
        {
            graph.EnsureSymlink(graph.Platform.Linux(missing), graph.Platform.Linux(desired), name: "Create link");
            graph.EnsureSymlink(graph.Platform.Linux(drifted), graph.Platform.Linux(desired), name: "Fix link");
        });
        var engine = SshFixture.Engine(fixture.Transport());

        AssertPlan(await engine.PlanAsync(request), PlanDisposition.Change, 2);
        await server.ExecAsync($"test ! -e {Quote(missing)} && test ! -L {Quote(missing)}");
        Assert.Equal(referent, await server.ExecAsync($"readlink -- {Quote(drifted)}"));

        AssertApply(await engine.ApplyAsync(request), StepOutcome.Changed, 2);
        foreach (var path in new[] { missing, drifted })
        {
            await server.ExecAsync($"test -L {Quote(path)} && test ! -e {Quote(path)}");
            Assert.Equal(desired, await server.ExecAsync($"readlink -- {Quote(path)}"));
        }
        Assert.Equal("original", await server.ExecAsync($"cat -- {Quote(root + "/" + referent)}"));

        AssertPlan(await engine.PlanAsync(request), PlanDisposition.NoChange, 2);
        AssertApply(await engine.ApplyAsync(request), StepOutcome.Unchanged, 2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnsureSymlinkRejectsNonSymlinkDestination(bool directory)
    {
        var path = "/etc/gantry-test/symlink-conflict-" + (directory ? "directory" : "file");
        var existing = directory ? path + "/child" : path;
        var server = fixture.Server;
        if (directory)
            await server.ExecAsync($"mkdir -- {Quote(path)}");
        await server.ExecAsync($"printf original > {Quote(existing)}");
        var request = SshFixture.Request(server.Target(elevate: true), "Reject symlink conflict", graph =>
            graph.EnsureSymlink(graph.Platform.Linux(path), graph.Platform.Linux("desired")));

        var result = await SshFixture.Engine(fixture.Transport()).ApplyAsync(request);

        Assert.False(result.Succeeded);
        await server.ExecAsync($"test ! -L {Quote(path)}");
        Assert.Equal("original", await server.ExecAsync($"cat -- {Quote(existing)}"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValidatedFilePublishesDesiredBytesAndBacksUpOriginalOnlyOnce(bool transform)
    {
        var root = "/etc/gantry-test/validated success " + (transform ? "transform's" : "write's");
        var path = root + "/config file";
        var backup = path + ".bak";
        var server = fixture.Server;
        await server.ExecAsync($"mkdir -- {Quote(root)}; printf original > {Quote(path)}; chmod 0600 -- {Quote(path)}");
        var request = SshFixture.Request(server.Target(elevate: true), "Validate and back up file", graph =>
        {
            if (transform)
                graph.TransformFile(graph.Platform.Linux(path), _ => "valid-next"u8.ToArray(),
                    validateCommand: "grep -qx valid-next %s", backup: true);
            else
                graph.WriteFile(graph.Platform.Linux(path), "valid-next"u8.ToArray(),
                    validateCommand: "grep -qx valid-next %s", backup: true);
        });
        var engine = SshFixture.Engine(fixture.Transport());

        AssertPlan(await engine.PlanAsync(request), PlanDisposition.Change, 1);
        Assert.Equal("original", await server.ExecAsync($"cat -- {Quote(path)}"));
        await server.ExecAsync($"test ! -e {Quote(backup)}");
        await AssertNoStagingDirectory(root);

        AssertApply(await engine.ApplyAsync(request), StepOutcome.Changed, 1);
        Assert.Equal("valid-next", await server.ExecAsync($"cat -- {Quote(path)}"));
        Assert.Equal("original", await server.ExecAsync($"cat -- {Quote(backup)}"));
        Assert.Equal("600", await server.ExecAsync($"stat -c '%a' -- {Quote(backup)}"));
        await AssertNoStagingDirectory(root);

        await server.ExecAsync($"touch -t 200001010000 -- {Quote(backup)}");
        var backupRevision = await server.ExecAsync($"stat -c '%i %Y' -- {Quote(backup)}");
        AssertPlan(await engine.PlanAsync(request), PlanDisposition.NoChange, 1);
        AssertApply(await engine.ApplyAsync(request), StepOutcome.Unchanged, 1);
        Assert.Equal("original", await server.ExecAsync($"cat -- {Quote(backup)}"));
        Assert.Equal(backupRevision, await server.ExecAsync($"stat -c '%i %Y' -- {Quote(backup)}"));
        await AssertNoStagingDirectory(root);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedValidationPreservesLiveFileAndDoesNotCreateBackupOrLeaveStage(bool transform)
    {
        var root = "/etc/gantry-test/validated failure " + (transform ? "transform's" : "write's");
        var path = root + "/config file";
        var server = fixture.Server;
        // The existing file passes validation, so validating the live file instead of the stage
        // would incorrectly permit the requested change.
        await server.ExecAsync($"mkdir -- {Quote(root)}; printf valid-current > {Quote(path)}");
        var request = SshFixture.Request(server.Target(elevate: true), "Reject invalid content", graph =>
        {
            if (transform)
                graph.TransformFile(graph.Platform.Linux(path), _ => "rejected"u8.ToArray(),
                    validateCommand: "grep -qx valid-current %s", backup: true);
            else
                graph.WriteFile(graph.Platform.Linux(path), "rejected"u8.ToArray(),
                    validateCommand: "grep -qx valid-current %s", backup: true);
        });
        var engine = SshFixture.Engine(fixture.Transport());

        AssertPlan(await engine.PlanAsync(request), PlanDisposition.Change, 1);

        var result = await engine.ApplyAsync(request);
        Assert.False(result.Succeeded);
        Assert.Equal(StepOutcome.Failed, Assert.Single(result.Steps).Outcome);
        Assert.Equal("valid-current", await server.ExecAsync($"cat -- {Quote(path)}"));
        await server.ExecAsync($"test ! -e {Quote(path + ".bak")} && test ! -L {Quote(path + ".bak")}");
        await AssertNoStagingDirectory(root);
    }

    [Fact]
    public async Task MutatingSuccessfulValidatorDoesNotPublishOrRotateExistingBackup()
    {
        const string root = "/etc/gantry-test/validated mutation";
        const string path = root + "/config file";
        const string backup = path + ".bak";
        var server = fixture.Server;
        await server.ExecAsync($"mkdir -- {Quote(root)}; printf original > {Quote(path)}; printf prior-backup > {Quote(backup)}");
        var originalRevision = await server.ExecAsync($"stat -c '%i %Y %a' -- {Quote(path)} {Quote(backup)}");
        var request = SshFixture.Request(server.Target(elevate: true), "Reject modified stage", graph =>
            graph.WriteFile(graph.Platform.Linux(path), "desired"u8.ToArray(),
                validateCommand: "printf mutated > %s", backup: true));
        var engine = SshFixture.Engine(fixture.Transport());

        AssertPlan(await engine.PlanAsync(request), PlanDisposition.Change, 1);
        var result = await engine.ApplyAsync(request);
        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "FILE_VALIDATION");
        Assert.Equal("original", await server.ExecAsync($"cat -- {Quote(path)}"));
        Assert.Equal("prior-backup", await server.ExecAsync($"cat -- {Quote(backup)}"));
        Assert.Equal(originalRevision, await server.ExecAsync($"stat -c '%i %Y %a' -- {Quote(path)} {Quote(backup)}"));
        await AssertNoStagingDirectory(root);
    }

    [Fact]
    public async Task DirectoryFileAndLinkCanBePlannedTogetherBeforeParentExists()
    {
        const string root = "/etc/gantry-test/composed-filesystem";
        const string file = root + "/config";
        const string link = root + "/current";
        var server = fixture.Server;
        var request = SshFixture.Request(server.Target(elevate: true), "Compose filesystem operations", graph =>
        {
            graph.EnsureDirectory(graph.Platform.Linux(root));
            graph.WriteFile(graph.Platform.Linux(file), "valid"u8.ToArray(),
                validateCommand: "grep -qx valid %s", backup: true);
            graph.EnsureSymlink(graph.Platform.Linux(link), graph.Platform.Linux("config"));
        });
        var engine = SshFixture.Engine(fixture.Transport());

        AssertPlan(await engine.PlanAsync(request), PlanDisposition.Change, 3);
        await server.ExecAsync($"test ! -e {Quote(root)}");
        AssertApply(await engine.ApplyAsync(request), StepOutcome.Changed, 3);
        Assert.Equal("valid", await server.ExecAsync($"cat -- {Quote(link)}"));
        await server.ExecAsync($"test ! -e {Quote(file + ".bak")}");
        AssertPlan(await engine.PlanAsync(request), PlanDisposition.NoChange, 3);
        AssertApply(await engine.ApplyAsync(request), StepOutcome.Unchanged, 3);
    }

    private Task AssertNoStagingDirectory(string root) =>
        fixture.Server.ExecAsync($"test -z \"$(find {Quote(root)} -maxdepth 1 -name '.gantry-*' -print)\"");

    private static void AssertPlan(PlanResult result, PlanDisposition disposition, int count)
    {
        Assert.True(result.Succeeded, string.Join(Environment.NewLine, result.Diagnostics));
        Assert.Equal(count, result.Steps.Count);
        Assert.All(result.Steps, step => Assert.Equal(disposition, step.Disposition));
    }

    private static void AssertApply(ApplyResult result, StepOutcome outcome, int count)
    {
        SshFixture.AssertSuccess(result);
        Assert.Equal(count, result.Steps.Count);
        Assert.All(result.Steps, step => Assert.Equal(outcome, step.Outcome));
    }

    private static string Quote(string text) => "'" + text.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}
