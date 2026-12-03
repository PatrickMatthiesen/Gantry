using System.Text;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Engine;
using Gantry.Engine.Testing;
using Gantry.Secrets;
using Xunit;

namespace Gantry.Tests;

public sealed class FilesystemOperationsTests
{
    private const string ValidatorPath = "GANTRY_VALIDATION_PATH";
    private const UnixFileMode DirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite |
        UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute;

    [Theory]
    [InlineData(TargetOs.Linux, "/etc/app/config", "/etc/app")]
    [InlineData(TargetOs.Linux, "/etc//./app/config/", "/etc/app")]
    [InlineData(TargetOs.Windows, @"C:\etc\app\config", @"C:\etc\app")]
    [InlineData(TargetOs.Windows, "/c:/ETC//./app/config/", @"C:\etc\app")]
    public async Task DirectoryPlanDoesNotCreateParentsAndApplyReconcilesAccess(TargetOs os, string path, string parent)
    {
        var f = new Fixture(os);
        var pipeline = PipelineBuilder.Build("directories", graph =>
            graph.EnsureDirectory(graph.Platform.Select(path, path),
                graph.Platform.Select(new PosixFileAccess("app", "operators", DirectoryMode),
                    new NtfsFileAccess(["SYSTEM"], [], ["Administrators"])), name: "directory"));

        Assert.Equal(PlanDisposition.Change, Assert.Single((await f.Engine.PlanAsync(f.Request(pipeline))).Steps).Disposition);
        Assert.Empty(f.Host.Directories);
        Assert.Empty(f.Host.Modes);
        Assert.Empty(f.Host.Ownership);
        Assert.Empty(f.Host.AccessRules);

        Assert.Equal(StepOutcome.Changed, Assert.Single((await f.Engine.ApplyAsync(f.Request(pipeline))).Steps).Outcome);
        Assert.True(f.Host.Directories.ContainsKey(parent));
        Assert.True(f.Host.Directories.ContainsKey(path));
        if (os == TargetOs.Linux)
        {
            Assert.Equal(DirectoryMode, f.Host.Modes[path]);
            Assert.Equal(("app", "operators"), f.Host.Ownership[path]);
            f.Host.Modes[path] = UnixFileMode.UserRead;
        }
        else
        {
            Assert.True(f.Host.AccessRules.ContainsKey(path));
            f.Host.AccessRules[path] = "different access";
        }
        Assert.Equal(PlanDisposition.Change, Assert.Single((await f.Engine.PlanAsync(f.Request(pipeline))).Steps).Disposition);
        Assert.Equal(StepOutcome.Changed, Assert.Single((await f.Engine.ApplyAsync(f.Request(pipeline))).Steps).Outcome);
        Assert.Equal(PlanDisposition.NoChange, Assert.Single((await f.Engine.PlanAsync(f.Request(pipeline))).Steps).Disposition);
        Assert.Equal(StepOutcome.Unchanged, Assert.Single((await f.Engine.ApplyAsync(f.Request(pipeline))).Steps).Outcome);
    }

    [Fact]
    public async Task WindowsDirectoryAclCommandsUseNativeDrivePathForSftpAlias()
    {
        var f = new Fixture(TargetOs.Windows);
        var calls = new List<string>();
        f.Host.CommandHandler = (_, command, _) =>
        {
            if (command.Environment?.GetValueOrDefault("GANTRY_ENGINE_OPERATION") is "ntfs-read" or "ntfs-set")
            {
                Assert.Equal(@"C:\app", command.Environment["GANTRY_ENGINE_PATH"]);
                calls.Add(command.Environment["GANTRY_ENGINE_OPERATION"]);
            }
            return ValueTask.FromResult<CommandResult?>(null);
        };
        var pipeline = PipelineBuilder.Build("directory ACL", graph =>
            graph.EnsureDirectory(graph.Platform.Windows("/C:/app"),
                graph.Platform.Windows(new NtfsFileAccess(["SYSTEM"], [], ["Administrators"]))));

        Assert.True((await f.Engine.ApplyAsync(f.Request(pipeline))).Succeeded);
        Assert.True((await f.Engine.PlanAsync(f.Request(pipeline))).Succeeded);
        Assert.Contains("ntfs-set", calls);
        Assert.Contains("ntfs-read", calls);
    }

    [Fact]
    public async Task DirectoryNumericOwnershipUsesCanonicalIdsAndReconcilesThroughPathAliases()
    {
        var f = new Fixture();
        await using var session = await f.Transport.OpenSessionAsync(f.Host.Target);
        const string path = "/app/owned";
        const string alias = "/app//./owned/";
        await session.EnsureDirectoryAsync(path, true);
        await session.ChmodAsync(alias, DirectoryMode);
        var stat = await session.StatAsync(alias);
        Assert.Equal(DirectoryMode, stat!.Mode);

        Pipeline PipelineFor(string owner, string group) => PipelineBuilder.Build("numeric ownership", graph =>
            graph.EnsureDirectory(graph.Platform.Linux(alias),
                graph.Platform.Linux(new PosixFileAccess(owner, group, DirectoryMode))));

        // GNU stat reports names as well as IDs. Numeric zero matches the default root account.
        var root = PipelineFor("000", "000");
        Assert.Equal(PlanDisposition.NoChange, Assert.Single((await f.Engine.PlanAsync(f.Request(root))).Steps).Disposition);
        Assert.Equal(StepOutcome.Unchanged, Assert.Single((await f.Engine.ApplyAsync(f.Request(root))).Steps).Outcome);

        var numeric = PipelineFor("001234", "005678");
        Assert.Equal(PlanDisposition.Change, Assert.Single((await f.Engine.PlanAsync(f.Request(numeric))).Steps).Disposition);
        Assert.Equal(StepOutcome.Changed, Assert.Single((await f.Engine.ApplyAsync(f.Request(numeric))).Steps).Outcome);
        Assert.Equal(("1234", "5678"), f.Host.Ownership[path]);
        Assert.Equal(DirectoryMode, f.Host.Modes[path]);
        Assert.Equal(PlanDisposition.NoChange, Assert.Single((await f.Engine.PlanAsync(f.Request(numeric))).Steps).Disposition);
        Assert.Equal(StepOutcome.Unchanged, Assert.Single((await f.Engine.ApplyAsync(f.Request(numeric))).Steps).Outcome);
        Assert.Equal(PlanDisposition.NoChange, Assert.Single((await f.Engine.PlanAsync(f.Request(
            PipelineFor("1234", "5678")))).Steps).Disposition);
    }

    [Fact]
    public async Task SymlinkPlanAndApplyHandleDanglingAndWrongTargets()
    {
        var f = new Fixture();
        await using var session = await f.Transport.OpenSessionAsync(f.Host.Target);
        await session.EnsureDirectoryAsync("/app", true);
        var pipeline = PipelineBuilder.Build("symlink", graph =>
            graph.EnsureSymlink(graph.Platform.Linux("/app/current"), graph.Platform.Linux("missing"), name: "link"));

        Assert.Equal(PlanDisposition.Change, Assert.Single((await f.Engine.PlanAsync(f.Request(pipeline))).Steps).Disposition);
        Assert.Empty(f.Host.Symlinks);
        Assert.Equal(StepOutcome.Changed, Assert.Single((await f.Engine.ApplyAsync(f.Request(pipeline))).Steps).Outcome);
        Assert.Equal(RemoteFileKind.SymbolicLink, (await session.StatAsync("/app/current"))!.Kind);
        Assert.Equal("missing", f.Host.Symlinks["/app/current"]);
        Assert.Equal(StepOutcome.Unchanged, Assert.Single((await f.Engine.ApplyAsync(f.Request(pipeline))).Steps).Outcome);

        f.Host.Symlinks["/app/current"] = "wrong";
        Assert.Equal(PlanDisposition.Change, Assert.Single((await f.Engine.PlanAsync(f.Request(pipeline))).Steps).Disposition);
        Assert.Equal("wrong", f.Host.Symlinks["/app/current"]);
        Assert.Equal(StepOutcome.Changed, Assert.Single((await f.Engine.ApplyAsync(f.Request(pipeline))).Steps).Outcome);
        Assert.Equal("missing", f.Host.Symlinks["/app/current"]);
        Assert.Empty(f.Host.Files);
    }

    [Fact]
    public async Task WindowsPathsIgnoreCaseAndSlashWhileLinkTargetTextIsPreserved()
    {
        var f = new Fixture(TargetOs.Windows);
        await using var session = await f.Transport.OpenSessionAsync(f.Host.Target);
        Assert.True(await session.EnsureDirectoryAsync(@"C:\App\Data", true));
        Assert.False(await session.EnsureDirectoryAsync("c:/app/data", false));
        Assert.True(await session.EnsureSymlinkAsync(@"C:\App\Link", "C:/Missing", true));
        Assert.False(await session.EnsureSymlinkAsync("c:/app/link", @"C:\Missing", true));
        Assert.Equal(@"C:\Missing", f.Host.Symlinks["c:/app/link"]);
        Assert.Equal(RemoteFileKind.SymbolicLink, (await session.StatAsync("c:/app/link"))!.Kind);
        foreach (var apply in new[] { false, true })
        {
            var error = await Assert.ThrowsAsync<IOException>(() =>
                session.EnsureSymlinkAsync("c:/app/link", @"C:\Other", apply).AsTask());
            Assert.Contains("Windows", error.Message);
            await Assert.ThrowsAsync<IOException>(() =>
                session.EnsureSymlinkAsync("c:/app/link", @"c:\missing", apply).AsTask());
        }
        Assert.Equal(@"C:\Missing", f.Host.Symlinks["c:/app/link"]);
        Assert.Single(f.Host.Symlinks);
    }

    [Fact]
    public async Task SymlinkRequiresExistingParentExceptExplicitPlanProbe()
    {
        var f = new Fixture();
        await using var session = await f.Transport.OpenSessionAsync(f.Host.Target);
        await Assert.ThrowsAsync<IOException>(async () => await session.EnsureSymlinkAsync("/app/link", "/missing", false));
        Assert.True(await session.EnsureSymlinkAsync("/app/link", "/missing", false, allowMissingParent: true));
        await Assert.ThrowsAsync<IOException>(async () => await session.EnsureSymlinkAsync("/app/link", "/missing", true));
        await Assert.ThrowsAsync<IOException>(async () =>
            await session.EnsureSymlinkAsync("/app/link", "/missing", true, allowMissingParent: true));
        Assert.Empty(f.Host.Directories);
        Assert.Empty(f.Host.Symlinks);
        await session.EnsureDirectoryAsync("/app", true);
        Assert.True(await session.EnsureSymlinkAsync("/app/link", "/missing", true));
    }

    [Fact]
    public async Task SymlinkPlanRequiresParentOrPrecedingDirectoryCreation()
    {
        var f = new Fixture();
        var standalone = PipelineBuilder.Build("link", graph =>
            graph.EnsureSymlink(graph.Platform.Linux("/app/nested/current"), graph.Platform.Linux("missing")));
        Assert.False((await f.Engine.PlanAsync(f.Request(standalone))).Succeeded);
        Assert.False((await f.Engine.ApplyAsync(f.Request(standalone))).Succeeded);
        Assert.Empty(f.Host.Directories);
        Assert.Empty(f.Host.Symlinks);

        var composed = PipelineBuilder.Build("directory and link", graph =>
        {
            graph.EnsureDirectory(graph.Platform.Linux("/app/nested"));
            graph.EnsureSymlink(graph.Platform.Linux("/app/nested/current"), graph.Platform.Linux("missing"));
        });
        var plan = await f.Engine.PlanAsync(f.Request(composed));
        Assert.True(plan.Succeeded, string.Join(Environment.NewLine, plan.Diagnostics));
        Assert.Equal(2, plan.Steps.Count);
        Assert.All(plan.Steps, step => Assert.Equal(PlanDisposition.Change, step.Disposition));
        Assert.Empty(f.Host.Directories);
        Assert.Empty(f.Host.Symlinks);
        var applied = await f.Engine.ApplyAsync(f.Request(composed));
        Assert.True(applied.Succeeded, string.Join(Environment.NewLine, applied.Diagnostics));
        Assert.Equal("missing", f.Host.Symlinks["/app/nested/current"]);
    }

    [Theory]
    [InlineData(TargetOs.Linux, "/app/link/")]
    [InlineData(TargetOs.Linux, "/app/.")]
    [InlineData(TargetOs.Linux, "/app/..")]
    [InlineData(TargetOs.Windows, @"C:\app\link\")]
    [InlineData(TargetOs.Windows, @"C:\app\.")]
    [InlineData(TargetOs.Windows, @"C:\app\..")]
    public async Task SymlinkRejectsInvalidLeafNames(TargetOs os, string path)
    {
        var f = new Fixture(os);
        await using var session = await f.Transport.OpenSessionAsync(f.Host.Target);
        foreach (var apply in new[] { false, true })
            await Assert.ThrowsAsync<ArgumentException>(() =>
                session.EnsureSymlinkAsync(path, "missing", apply, allowMissingParent: true).AsTask());
        Assert.Empty(f.Host.Symlinks);
        Assert.Empty(f.Host.Directories);
    }

    [Theory]
    [InlineData(TargetOs.Linux, "/app/link/../new")]
    [InlineData(TargetOs.Windows, @"C:\app\link\..\new")]
    public async Task FilesystemOperationsRejectParentTraversal(TargetOs os, string path)
    {
        var f = new Fixture(os);
        await using var session = await f.Transport.OpenSessionAsync(f.Host.Target);
        foreach (var apply in new[] { false, true })
        {
            await Assert.ThrowsAsync<IOException>(() => session.EnsureDirectoryAsync(path, apply).AsTask());
            await Assert.ThrowsAsync<IOException>(() =>
                session.EnsureSymlinkAsync(path, "missing", apply, allowMissingParent: true).AsTask());
        }
        Assert.Empty(f.Host.Directories);
        Assert.Empty(f.Host.Symlinks);
    }

    [Fact]
    public async Task ExplicitDirectoryOwnershipUnderSharedWritableStickyParentFailsBeforeChanges()
    {
        var f = new Fixture();
        await using var session = await f.Transport.OpenSessionAsync(f.Host.Target);
        const string parent = "/shared";
        const string existing = parent + "/existing";
        const string missing = parent + "/missing";
        await session.EnsureDirectoryAsync(existing, true);
        f.Host.Modes[parent] = (UnixFileMode)0x3ff; // 01777
        var originalMode = f.Host.Modes[existing];
        f.Host.Ownership[existing] = ("root", "root");
        foreach (var path in new[] { missing, existing })
        {
            var pipeline = PipelineBuilder.Build("directory access", graph =>
                graph.EnsureDirectory(graph.Platform.Linux(path),
                    graph.Platform.Linux(new PosixFileAccess("app", "operators", DirectoryMode))));
            Assert.False((await f.Engine.PlanAsync(f.Request(pipeline))).Succeeded);
            Assert.False((await f.Engine.ApplyAsync(f.Request(pipeline))).Succeeded);
        }
        Assert.False(f.Host.Directories.ContainsKey(missing));
        Assert.False(f.Host.Modes.ContainsKey(missing));
        Assert.False(f.Host.Ownership.ContainsKey(missing));
        Assert.Equal(originalMode, f.Host.Modes[existing]);
        Assert.Equal(("root", "root"), f.Host.Ownership[existing]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FilesystemOperationsRejectConflictingKindsWithoutClobbering(bool apply)
    {
        var f = new Fixture();
        await using var session = await f.Transport.OpenSessionAsync(f.Host.Target);
        f.Host.Files["/file"] = Bytes("original");
        await session.EnsureDirectoryAsync("/dir", true);
        await session.EnsureSymlinkAsync("/link", "/missing", true);

        await Assert.ThrowsAsync<IOException>(async () => await session.EnsureDirectoryAsync("/file", apply));
        await Assert.ThrowsAsync<IOException>(async () => await session.EnsureDirectoryAsync("/link", apply));
        await Assert.ThrowsAsync<IOException>(async () => await session.EnsureDirectoryAsync("/file/sub/dir", apply));
        await Assert.ThrowsAsync<IOException>(async () => await session.EnsureSymlinkAsync("/file", "/other", apply));
        await Assert.ThrowsAsync<IOException>(async () => await session.EnsureSymlinkAsync("/dir", "/other", apply));

        foreach (var path in new[] { "/dir", "/link" })
        {
            await Assert.ThrowsAsync<IOException>(async () => await session.ReadFileAsync(path));
            await Assert.ThrowsAsync<IOException>(async () => await session.WriteFileAsync(path, Bytes("replacement")));
            var pipeline = PipelineBuilder.Build("conflict", graph =>
                graph.WriteFile(graph.Platform.Linux(path), Bytes("replacement")));
            Assert.False((await f.Engine.PlanAsync(f.Request(pipeline))).Succeeded);
            Assert.False((await f.Engine.ApplyAsync(f.Request(pipeline))).Succeeded);
        }
        Assert.Equal(Bytes("original"), f.Host.Files["/file"]);
        Assert.Single(f.Host.Files);
        Assert.Single(f.Host.Directories);
        Assert.Equal("/missing", f.Host.Symlinks["/link"]);
    }

    [Theory]
    [InlineData(TargetOs.Linux, "/app/config\tstage")]
    [InlineData(TargetOs.Windows, "C:/app/config\0stage")]
    public async Task ValidatorRejectsInvalidStagedPathsBeforeExecuting(TargetOs os, string stagedPath)
    {
        var f = new Fixture(os);
        f.Host.Files[stagedPath] = Bytes("contents");
        f.Host.ThrowOnUnhandledCommand = true;
        await using var session = await f.Transport.OpenSessionAsync(f.Host.Target);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            session.ValidateStagedFileAsync(stagedPath, "verify %s").AsTask());
    }

    [Theory]
    [InlineData(TargetOs.Linux, "/config's file")]
    [InlineData(TargetOs.Windows, @"C:\config's file")]
    public async Task ValidatorFailureKeepsLiveFileAndBackupAndCleansStage(TargetOs os, string path)
    {
        var f = new Fixture(os);
        f.Host.Files[path] = Bytes("live");
        f.Host.Files[path + ".bak"] = Bytes("previous backup");
        if (os == TargetOs.Linux)
            f.Host.Modes[path] = UnixFileMode.UserRead;
        else
            f.Host.AccessRules[path] = "existing ACL";
        var calls = 0;
        f.Host.CommandHandler = (session, command, _) =>
        {
            if (command.Environment is null || !command.Environment.TryGetValue(ValidatorPath, out var staged))
                return ValueTask.FromResult<CommandResult?>(null);
            calls++;
            Assert.NotEqual(path, staged);
            Assert.Equal(Bytes("invalid"), session.Host.Files[staged]);
            Assert.DoesNotContain(staged, command.Script, StringComparison.Ordinal);
            Assert.Contains(os == TargetOs.Linux ? "\"$" + ValidatorPath + "\"" : "$env:" + ValidatorPath, command.Script);
            Assert.Equal(Bytes("live"), session.Host.Files[path]);
            Assert.Equal(Bytes("previous backup"), session.Host.Files[path + ".bak"]);
            return ValueTask.FromResult<CommandResult?>(new CommandResult(1, "", "invalid"));
        };
        var pipeline = PipelineBuilder.Build("validated", graph =>
            graph.WriteFile(graph.Platform.Select(path, path), Bytes("invalid"), validateCommand: "verify %s", backup: true));

        Assert.True((await f.Engine.PlanAsync(f.Request(pipeline))).Succeeded);
        Assert.Equal(0, calls);
        var result = await f.Engine.ApplyAsync(f.Request(pipeline));
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "FILE_VALIDATION");
        Assert.Equal(1, calls);
        Assert.Equal(Bytes("live"), f.Host.Files[path]);
        Assert.Equal(Bytes("previous backup"), f.Host.Files[path + ".bak"]);
        Assert.Equal(2, f.Host.Files.Count);
        if (os == TargetOs.Linux)
        {
            Assert.Single(f.Host.Modes);
            Assert.Equal(UnixFileMode.UserRead, f.Host.Modes[path]);
        }
        else
        {
            Assert.Single(f.Host.AccessRules);
            Assert.Equal("existing ACL", f.Host.AccessRules[path]);
            Assert.Empty(f.Host.Modes);
        }
    }

    [Fact]
    public async Task SuccessfulValidatedWriteBacksUpPriorContentAndMetadataOnlyWhenChanged()
    {
        var f = new Fixture();
        const string path = "/config";
        f.Host.Files[path] = Bytes("live");
        f.Host.Modes[path] = UnixFileMode.UserRead | UnixFileMode.GroupRead;
        f.Host.Ownership[path] = ("old", "group");
        var originalMode = f.Host.Modes[path];
        var calls = 0;
        f.Host.CommandHandler = (session, command, _) =>
        {
            if (command.Environment is null || !command.Environment.TryGetValue(ValidatorPath, out var staged))
                return ValueTask.FromResult<CommandResult?>(null);
            calls++;
            Assert.Equal(Bytes("new"), session.Host.Files[staged]);
            Assert.False(session.Host.Files.ContainsKey(path + ".bak"));
            return ValueTask.FromResult<CommandResult?>(new CommandResult(0, "", ""));
        };
        var pipeline = PipelineBuilder.Build("validated", graph =>
            graph.WriteFile(graph.Platform.Linux(path), Bytes("new"),
                graph.Platform.Linux(new PosixFileAccess("new", "group", UnixFileMode.UserRead)),
                validateCommand: "verify %s", backup: true));

        Assert.Equal(PlanDisposition.Change, Assert.Single((await f.Engine.PlanAsync(f.Request(pipeline))).Steps).Disposition);
        Assert.False(f.Host.Files.ContainsKey(path + ".bak"));
        Assert.Equal(0, calls);
        Assert.Equal(StepOutcome.Changed, Assert.Single((await f.Engine.ApplyAsync(f.Request(pipeline))).Steps).Outcome);
        Assert.Equal(Bytes("live"), f.Host.Files[path + ".bak"]);
        Assert.Equal(originalMode, f.Host.Modes[path + ".bak"]);
        Assert.Equal(("old", "group"), f.Host.Ownership[path + ".bak"]);
        Assert.Equal(Bytes("new"), f.Host.Files[path]);

        Assert.Equal(PlanDisposition.NoChange, Assert.Single((await f.Engine.PlanAsync(f.Request(pipeline))).Steps).Disposition);
        Assert.Equal(StepOutcome.Unchanged, Assert.Single((await f.Engine.ApplyAsync(f.Request(pipeline))).Steps).Outcome);
        Assert.Equal(1, calls);
        Assert.Equal(Bytes("live"), f.Host.Files[path + ".bak"]);
        Assert.Equal(2, f.Host.Files.Count);
        Assert.Equal(2, f.Host.Modes.Count);
        Assert.Equal(2, f.Host.Ownership.Count);
    }

    [Fact]
    public async Task ValidatedTransformDoesNotBackupOrPublishAfterConcurrentChange()
    {
        var f = new Fixture();
        f.Host.Files["/file"] = Bytes("old");
        f.Host.Files["/file.bak"] = Bytes("last backup");
        var calls = 0;
        f.Host.CommandHandler = (session, command, _) =>
        {
            if (command.Environment is null || !command.Environment.TryGetValue(ValidatorPath, out var staged))
                return ValueTask.FromResult<CommandResult?>(null);
            calls++;
            Assert.Equal(Bytes("new"), session.Host.Files[staged]);
            return ValueTask.FromResult<CommandResult?>(new CommandResult(0, "", ""));
        };
        f.Host.BeforeFilePublication = (path, _) =>
        {
            f.Host.Files[path] = Bytes("concurrent");
            return ValueTask.CompletedTask;
        };
        var pipeline = PipelineBuilder.Build("transform", graph =>
            graph.TransformFile(graph.Platform.Linux("/file"), _ => Bytes("new"),
                validateCommand: "verify %s", backup: true));

        var result = await f.Engine.ApplyAsync(f.Request(pipeline));
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "FILE_CHANGED");
        Assert.Equal(1, calls);
        Assert.Equal(Bytes("concurrent"), f.Host.Files["/file"]);
        Assert.Equal(Bytes("last backup"), f.Host.Files["/file.bak"]);
        Assert.Equal(2, f.Host.Files.Count);
        Assert.Empty(f.Host.Modes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AbsentLiveFileIgnoresBackupAndChangedFileFailsOnBackupConflict(bool transform)
    {
        var f = new Fixture();
        await using var session = await f.Transport.OpenSessionAsync(f.Host.Target);
        await session.EnsureSymlinkAsync("/file.bak", "/missing", true);

        Pipeline PipelineFor(string content) => PipelineBuilder.Build("file", graph =>
        {
            if (transform)
                graph.TransformFile(graph.Platform.Linux("/file"), _ => Bytes(content), backup: true);
            else
                graph.WriteFile(graph.Platform.Linux("/file"), Bytes(content), backup: true);
        });
        var pipeline = PipelineFor("first");
        Assert.Equal(PlanDisposition.Change, Assert.Single((await f.Engine.PlanAsync(f.Request(pipeline))).Steps).Disposition);
        Assert.True((await f.Engine.ApplyAsync(f.Request(pipeline))).Succeeded);
        Assert.Single(f.Host.Files);
        Assert.Equal("/missing", f.Host.Symlinks["/file.bak"]);
        Assert.Equal(PlanDisposition.NoChange, Assert.Single((await f.Engine.PlanAsync(f.Request(pipeline))).Steps).Disposition);

        var update = PipelineFor("second");
        Assert.False((await f.Engine.PlanAsync(f.Request(update))).Succeeded);
        Assert.False((await f.Engine.ApplyAsync(f.Request(update))).Succeeded);
        Assert.Equal(Bytes("first"), f.Host.Files["/file"]);
        Assert.Equal("/missing", f.Host.Symlinks["/file.bak"]);
        Assert.Single(f.Host.Files);
    }

    [Fact]
    public async Task WindowsBackupPreservesPriorAclAndRotatesOnChangedWrite()
    {
        var f = new Fixture(TargetOs.Windows);
        const string path = @"C:\app\config";
        f.Host.Files[path] = Bytes("old");
        f.Host.AccessRules[path] = "original ACL";
        Pipeline PipelineFor(string contents, string identity) => PipelineBuilder.Build("backup", graph =>
            graph.WriteFile(graph.Platform.Windows(path), Bytes(contents),
                graph.Platform.Windows(new NtfsFileAccess([], [], [identity])), backup: true));

        Assert.True((await f.Engine.ApplyAsync(f.Request(PipelineFor("first", "SYSTEM")))).Succeeded);
        Assert.Equal(Bytes("old"), f.Host.Files[path + ".bak"]);
        Assert.Equal("original ACL", f.Host.AccessRules[path + ".bak"]);
        var firstAcl = f.Host.AccessRules[path];
        Assert.True((await f.Engine.ApplyAsync(f.Request(PipelineFor("second", "Administrators")))).Succeeded);
        Assert.Equal(Bytes("first"), f.Host.Files[path + ".bak"]);
        Assert.Equal(firstAcl, f.Host.AccessRules[path + ".bak"]);
        Assert.NotEqual(firstAcl, f.Host.AccessRules[path]);
        Assert.Equal(2, f.Host.Files.Count);
        Assert.Equal(2, f.Host.AccessRules.Count);
    }

    private static byte[] Bytes(string value) => Encoding.UTF8.GetBytes(value);

    private sealed class Fixture
    {
        public Fixture(TargetOs os = TargetOs.Linux)
        {
            Host = Transport.AddHost(new TargetHost("test", "test", os));
            Engine = new GantryEngine(Transport, new CompositeSecretResolver([]));
        }

        public InMemoryTargetTransport Transport { get; } = new();
        public InMemoryTarget Host { get; }
        public GantryEngine Engine { get; }

        public EngineRequest Request(Pipeline pipeline) =>
            new(pipeline, new EnvironmentConfig("test") { Targets = [Host.Target] });
    }
}
