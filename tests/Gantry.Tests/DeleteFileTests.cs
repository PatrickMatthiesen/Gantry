using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Engine;
using Gantry.Secrets;
using Gantry.Testing;
using Xunit;

namespace Gantry.Tests;

public sealed class DeleteFileTests
{
    [Theory]
    [InlineData(TargetOs.Linux, "/app/file", "/app/link", "/app/keep")]
    [InlineData(TargetOs.Windows, @"C:\app\file", @"C:\app\link", @"C:\app\keep")]
    public async Task PlanAndPreflightLeaveFileAndLinkInPlaceUntilApply(
        TargetOs os, string file, string link, string referent)
    {
        var target = new TargetHost("test", "test", os);
        var transport = new InMemoryTargetTransport();
        var host = transport.AddHost(target);
        var engine = new GantryEngine(transport, new CompositeSecretResolver([]));
        host.Files[file] = "remove"u8.ToArray();
        host.Files[referent] = "keep"u8.ToArray();
        host.Symlinks[link] = referent;
        var pipeline = PipelineBuilder.Build("delete files", graph =>
        {
            graph.DeleteFile(graph.Platform.Select(file, file), "file");
            var dynamicPath = graph.Compute(() => link, "get link");
            graph.DeleteFile(dynamicPath, "link");
        });
        var request = new EngineRequest(pipeline, new EnvironmentConfig("test") { Targets = [target] });
        var inspection = PipelineInspector.InspectDetailed(request);
        var steps = inspection.Tree.Where(node => node.Kind == "deleteFile").ToArray();
        Assert.Equal(2, steps.Length);
        Assert.Equal(file, steps[0].Details!["path"]);
        Assert.Equal("unresolved", steps[1].Details!["path"]);
        Assert.All(steps, step => Assert.Equal("absent", step.Details!["state"]));

        (await engine.PlanAsync(request)).AssertSucceeded()
            .AssertChanged("test", "file").AssertChanged("test", "link");
        var approvals = 0;
        var apply = await engine.ApplyAsync(request with
        {
            ApproveApplyAsync = (plan, _) =>
            {
                approvals++;
                plan.AssertSucceeded().AssertChanged("test", "file").AssertChanged("test", "link");
                Assert.True(host.Files.ContainsKey(file));
                Assert.True(host.Symlinks.ContainsKey(link));
                return ValueTask.FromResult(true);
            }
        });
        Assert.Equal(1, approvals);
        apply.AssertSucceeded().AssertChanged("test", "file").AssertChanged("test", "link");
        Assert.False(host.Files.ContainsKey(file));
        Assert.False(host.Symlinks.ContainsKey(link));
        Assert.Equal("keep"u8.ToArray(), host.Files[referent]);
        (await engine.ApplyAsync(request)).AssertSucceeded()
            .AssertStep("test", "file", StepOutcome.Unchanged).AssertStep("test", "link", StepOutcome.Unchanged);
    }

    [Fact]
    public async Task PlanningDefersOnlyAffectedPathsAndApplyRechecksAfterApproval()
    {
        const string path = "/app/file";
        const string unrelated = "/app/other";
        var transport = new InMemoryTargetTransport();
        var target = new TargetHost("test", "test", TargetOs.Linux);
        var host = transport.AddHost(target);
        host.Files[path] = "old"u8.ToArray();
        var engine = new GantryEngine(transport, new CompositeSecretResolver([]));
        var environment = new EnvironmentConfig("test") { Targets = [target] };
        var pipeline = PipelineBuilder.Build("plan delete", graph =>
        {
            graph.DeleteFile(graph.Platform.Linux(path), "delete");
            graph.ReadFile(graph.Platform.Linux(path), "read deleted");
            graph.ReadFile(graph.Platform.Linux(unrelated), "read elsewhere");
        });
        var request = new EngineRequest(pipeline, environment);
        (await engine.PlanAsync(request)).AssertSucceeded().AssertChanged("test", "delete")
            .AssertStep("test", "read deleted", PlanDisposition.Deferred)
            .AssertStep("test", "read elsewhere", PlanDisposition.NoChange);

        var result = await engine.ApplyAsync(request with
        {
            ApproveApplyAsync = (_, _) =>
            {
                Assert.True(host.Files.TryRemove(path, out _));
                host.Directories[path] = 0;
                return ValueTask.FromResult(true);
            }
        });
        Assert.False(result.Succeeded);
        Assert.True(host.Directories.ContainsKey(path));
    }
}
