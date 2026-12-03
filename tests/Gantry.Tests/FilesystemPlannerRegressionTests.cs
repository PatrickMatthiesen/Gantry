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

public sealed class FilesystemPlannerRegressionTests
{
    [Theory]
    [InlineData(TargetOs.Windows, @"verify %s C:\directory\", true)]
    [InlineData(TargetOs.Linux, @"verify %s C:\directory\", false)]
    [InlineData(TargetOs.Windows, @"verify C:\directory\ %s", true)]
    [InlineData(TargetOs.Linux, @"verify C:\directory\ %s", false)]
    [InlineData(TargetOs.Windows, "verify <# %s #>", false)]
    [InlineData(TargetOs.Windows, "verify <# ignored #> %s", true)]
    [InlineData(TargetOs.Windows, "verify ‘ %s ’", false)]
    [InlineData(TargetOs.Windows, "verify “ %s ”", false)]
    [InlineData(TargetOs.Linux, "verify ‘ %s ’", true)]
    [InlineData(TargetOs.Windows, "verify --% %s", false)]
    [InlineData(TargetOs.Linux, "verify ;# comment %s", false)]
    [InlineData(TargetOs.Linux, "verify %s # trailing ' comment", true)]
    public void ValidatorUsesTargetShell(TargetOs os, string template, bool expected) =>
        Assert.Equal(expected, FileValidationTemplate.IsValid(template, os));

    [Fact]
    public void CheckerValidatesEverySelectedTargetShell()
    {
        var pipeline = PipelineBuilder.Build("validator", graph =>
            graph.WriteFile(graph.Platform.Select("/file", @"C:\file"), new byte[] { 1 },
                validateCommand: @"verify %s C:\directory\"));
        var request = new EngineRequest(pipeline, new EnvironmentConfig("test")
        {
            Targets = [new TargetHost("linux", "linux", TargetOs.Linux),
                new TargetHost("windows", "windows", TargetOs.Windows)]
        });
        var checker = new PipelineChecker();
        var diagnostic = Assert.Single(checker.Check(request).Diagnostics, d => d.Code == "FILE_VALIDATION");
        Assert.Contains("Linux", diagnostic.Message);
        Assert.True(checker.Check(request with { TargetFilter = "windows" }).Succeeded);
    }

    [Theory]
    [InlineData(TargetOs.Linux, "/app/data", "/app/link", "/app/missing/link")]
    [InlineData(TargetOs.Windows, @"C:\App\Data", "c:/app/link", "c:/app/missing/link")]
    public async Task LinkPlanRequiresItsExactMissingParentToBePlanned(TargetOs os, string directory, string link, string unrelatedLink)
    {
        var (host, engine, environment) = Fixture(os);
        var standalone = PipelineBuilder.Build("link", graph => graph.EnsureSymlink(
            graph.Platform.Select(link, link), graph.Platform.Select("target", "target")));
        Assert.False((await engine.PlanAsync(new EngineRequest(standalone, environment))).Succeeded);

        var ordered = PipelineBuilder.Build("ordered", graph =>
        {
            graph.EnsureDirectory(graph.Platform.Select(directory, directory));
            graph.EnsureSymlink(graph.Platform.Select(link, link), graph.Platform.Select("target", "target"));
        });
        var request = new EngineRequest(ordered, environment);
        var plan = await engine.PlanAsync(request);
        Assert.True(plan.Succeeded);
        Assert.All(plan.Steps, step => Assert.Equal(PlanDisposition.Change, step.Disposition));
        Assert.Empty(host.Directories);
        Assert.Empty(host.Symlinks);
        Assert.True((await engine.ApplyAsync(request)).Succeeded);

        var unrelated = PipelineBuilder.Build("unrelated", graph =>
        {
            graph.EnsureDirectory(graph.Platform.Select(directory, directory));
            graph.EnsureSymlink(graph.Platform.Select(unrelatedLink, unrelatedLink), graph.Platform.Select("target", "target"));
        });
        Assert.False((await engine.PlanAsync(new EngineRequest(unrelated, environment))).Succeeded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackupConflictFailsPlanOnlyWhenPublicationNeedsBackup(bool transform)
    {
        var (host, engine, environment) = Fixture(TargetOs.Linux);
        host.Files["/file"] = [1];
        host.Directories["/file.bak"] = 0;

        Pipeline PipelineFor(byte value) => PipelineBuilder.Build("write", graph =>
        {
            if (transform)
                graph.TransformFile(graph.Platform.Linux("/file"), _ => new byte[] { value }, backup: true);
            else
                graph.WriteFile(graph.Platform.Linux("/file"), new byte[] { value }, backup: true);
        });

        var changed = await engine.PlanAsync(new EngineRequest(PipelineFor(2), environment));
        Assert.Contains(changed.Diagnostics, diagnostic => diagnostic.Code == "FILE_BACKUP");
        var same = await engine.PlanAsync(new EngineRequest(PipelineFor(1), environment));
        Assert.True(same.Succeeded);
        Assert.Equal(PlanDisposition.NoChange, Assert.Single(same.Steps).Disposition);

        host.Files.Clear();
        var create = await engine.PlanAsync(new EngineRequest(PipelineFor(2), environment));
        Assert.True(create.Succeeded);
        Assert.Equal(PlanDisposition.Change, Assert.Single(create.Steps).Disposition);
        Assert.Empty(host.Files);
    }

    [Fact]
    public async Task PriorBackupPathMutationDefersComparison()
    {
        var (host, engine, environment) = Fixture(TargetOs.Linux);
        host.Files["/file"] = [1];
        var pipeline = PipelineBuilder.Build("backup", graph =>
        {
            graph.EnsureDirectory(graph.Platform.Linux("/file.bak"));
            graph.WriteFile(graph.Platform.Linux("/file"), new byte[] { 2 }, backup: true);
        });
        var plan = await engine.PlanAsync(new EngineRequest(pipeline, environment));
        Assert.True(plan.Succeeded);
        Assert.Equal(PlanDisposition.Change, plan.Steps[0].Disposition);
        Assert.Equal(PlanDisposition.Deferred, plan.Steps[1].Disposition);
        Assert.Empty(host.Directories);
    }

    [Theory]
    [InlineData("/app", "/app")]
    [InlineData("/app/data", "/app/other")]
    public async Task DeferredDirectoryInBothConditionalBranchesDefersChildLink(string left, string right)
    {
        var (host, engine, environment) = Fixture(TargetOs.Linux);
        var pipeline = PipelineBuilder.Build("conditional parent", graph =>
        {
            var changed = graph.WriteFile(graph.Platform.Linux("/state"), new byte[] { 1 });
            var condition = graph.Compute(changed, result => result.Changed);
            graph.When(condition,
                then => then.EnsureDirectory(then.Platform.Linux(left)),
                otherwise: otherwise => otherwise.EnsureDirectory(otherwise.Platform.Linux(right)));
            graph.EnsureSymlink(graph.Platform.Linux("/app/link"), graph.Platform.Linux("target"), name: "Link");
        });
        var request = new EngineRequest(pipeline, environment);

        var plan = await engine.PlanAsync(request);
        Assert.True(plan.Succeeded, string.Join(Environment.NewLine, plan.Diagnostics));
        Assert.Equal(PlanDisposition.Deferred, Assert.Single(plan.Steps, step => step.Path[^1] == "Link").Disposition);
        Assert.Empty(host.Directories);
        Assert.Empty(host.Symlinks);
        Assert.True((await engine.ApplyAsync(request)).Succeeded);
        Assert.Equal("target", host.Symlinks["/app/link"]);
    }

    [Fact]
    public async Task PlannedFileAncestorDefersDescendantOperations()
    {
        var (host, engine, environment) = Fixture(TargetOs.Linux);
        var pipeline = PipelineBuilder.Build("file parent", graph =>
        {
            graph.WriteFile(graph.Platform.Linux("/app"), new byte[] { 1 });
            graph.EnsureSymlink(graph.Platform.Linux("/app/link"), graph.Platform.Linux("target"));
            graph.EnsureDirectory(graph.Platform.Linux("/app/dir"));
            graph.WriteFile(graph.Platform.Linux("/app/file"), new byte[] { 2 });
        });

        var plan = await engine.PlanAsync(new EngineRequest(pipeline, environment));
        Assert.True(plan.Succeeded, string.Join(Environment.NewLine, plan.Diagnostics));
        Assert.Equal(PlanDisposition.Change, plan.Steps[0].Disposition);
        Assert.All(plan.Steps.Skip(1), step => Assert.Equal(PlanDisposition.Deferred, step.Disposition));
        Assert.Empty(host.Files);
        Assert.Empty(host.Directories);
        Assert.Empty(host.Symlinks);
    }

    [Fact]
    public async Task LaterMutationInvalidatesKnownCreatedDirectory()
    {
        var (host, engine, environment) = Fixture(TargetOs.Linux);
        var pipeline = PipelineBuilder.Build("changed parent", graph =>
        {
            graph.EnsureDirectory(graph.Platform.Linux("/app"));
            graph.WriteFile(graph.Platform.Linux("/app"), new byte[] { 1 });
            graph.EnsureSymlink(graph.Platform.Linux("/app/link"), graph.Platform.Linux("target"));
        });

        var plan = await engine.PlanAsync(new EngineRequest(pipeline, environment));
        Assert.True(plan.Succeeded, string.Join(Environment.NewLine, plan.Diagnostics));
        Assert.Equal(PlanDisposition.Change, plan.Steps[0].Disposition);
        Assert.All(plan.Steps.Skip(1), step => Assert.Equal(PlanDisposition.Deferred, step.Disposition));
        Assert.Empty(host.Files);
        Assert.Empty(host.Directories);
    }

    [Fact]
    public async Task AccessOnNewDirectoryDefersDescendantOperations()
    {
        var (host, engine, environment) = Fixture(TargetOs.Linux);
        var pipeline = PipelineBuilder.Build("directory access", graph =>
        {
            graph.EnsureDirectory(graph.Platform.Linux("/app"),
                graph.Platform.Linux(new PosixFileAccess(null, null, UnixFileMode.UserRead)));
            graph.EnsureSymlink(graph.Platform.Linux("/app/link"), graph.Platform.Linux("target"));
            graph.WriteFile(graph.Platform.Linux("/app/file"), new byte[] { 1 });
        });

        var plan = await engine.PlanAsync(new EngineRequest(pipeline, environment));
        Assert.True(plan.Succeeded, string.Join(Environment.NewLine, plan.Diagnostics));
        Assert.Equal(PlanDisposition.Change, plan.Steps[0].Disposition);
        Assert.All(plan.Steps.Skip(1), step => Assert.Equal(PlanDisposition.Deferred, step.Disposition));
        Assert.Empty(host.Directories);
        Assert.Empty(host.Modes);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SuccessfulValidatorCannotModifyOrRemoveStagedContent(bool transform, bool remove)
    {
        var (host, engine, environment) = Fixture(TargetOs.Linux);
        const string path = "/file";
        host.Files[path] = [1];
        host.Files[path + ".bak"] = [2];
        host.Modes[path] = UnixFileMode.UserRead;
        var calls = 0;
        host.CommandHandler = (_, command, _) =>
        {
            if (command.Environment is null || !command.Environment.TryGetValue("GANTRY_VALIDATION_PATH", out var stage))
                return ValueTask.FromResult<CommandResult?>(null);
            calls++;
            Assert.Equal(new byte[] { 3 }, host.Files[stage]);
            if (remove)
                Assert.True(host.Files.TryRemove(stage, out _));
            else
                host.Files[stage] = [4];
            return ValueTask.FromResult<CommandResult?>(new CommandResult(0, "", ""));
        };
        var pipeline = PipelineBuilder.Build("read-only validator", graph =>
        {
            if (transform)
                graph.TransformFile(graph.Platform.Linux(path), _ => new byte[] { 3 }, validateCommand: "verify %s", backup: true);
            else
                graph.WriteFile(graph.Platform.Linux(path), new byte[] { 3 }, validateCommand: "verify %s", backup: true);
        });
        var request = new EngineRequest(pipeline, environment);

        Assert.True((await engine.PlanAsync(request)).Succeeded);
        Assert.Equal(0, calls);
        var result = await engine.ApplyAsync(request);
        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "FILE_VALIDATION");
        Assert.Equal(1, calls);
        Assert.Equal(new byte[] { 1 }, host.Files[path]);
        Assert.Equal(new byte[] { 2 }, host.Files[path + ".bak"]);
        Assert.Equal(2, host.Files.Count);
        Assert.Equal(UnixFileMode.UserRead, host.Modes[path]);
        Assert.Single(host.Modes);
    }

    private static (InMemoryTarget Host, GantryEngine Engine, EnvironmentConfig Environment) Fixture(TargetOs os)
    {
        var transport = new InMemoryTargetTransport();
        var host = transport.AddHost(new TargetHost("test", "test", os));
        return (host, new GantryEngine(transport, new CompositeSecretResolver([])),
            new EnvironmentConfig("test") { Targets = [host.Target] });
    }
}
