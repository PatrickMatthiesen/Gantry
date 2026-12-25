using System.Text;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Host;
using Gantry.Testing;
using Spectre.Console;
using Xunit;

namespace Gantry.Tests;

public sealed class PipelineCallbackTests
{
    private static PipelineFixture Fixture() => new PipelineFixture()
        .WithTarget(new TargetHost("linux", "example.test", TargetOs.Linux),
            target => target.WithCommandResponse("probe", new CommandResult(0, "", "")));

    [Fact]
    public async Task MultiInputCallbacksReadDeclaredReferencesAndConverge()
    {
        var fixture = Fixture();
        var pipeline = PipelineBuilder.Build("dependencies", steps =>
        {
            var a = steps.Compute(() => "a");
            var b = steps.Compute(() => 2);
            var c = steps.Compute(() => "c");
            var d = steps.Compute(() => 4);
            var three = steps.Compute(a, b, c, (w, x, y) => $"{w}{x}{y}");
            var four = steps.Compute(a, b, c, d, (w, x, y, z) => $"{w}{x}{y}{z}");
            var dependencies = new List<ValueRef> { three, four };
            var both = steps.Compute(dependencies, values => values.Read(three) + values.Read(four));
            dependencies.Clear();
            steps.TransformFile(steps.Platform.Linux("/two"), three, four, (_, x, y) => Bytes(x + y));
            steps.TransformFile(steps.Platform.Linux("/three"), a, b, c, (_, x, y, z) => Bytes($"{x}{y}{z}"));
            steps.TransformFile(steps.Platform.Linux("/four"), a, b, c, d, (_, w, x, y, z) => Bytes($"{w}{x}{y}{z}"));
            steps.TransformFile(steps.Platform.Linux("/many"), [both], (_, values) => Bytes(values.Read(both)));
        });

        await fixture.AssertIdempotentAsync(pipeline);
        var target = fixture.Target("linux");
        target.AssertFile("/two", "a2ca2c4");
        target.AssertFile("/three", "a2c");
        target.AssertFile("/four", "a2c4");
        target.AssertFile("/many", "a2ca2c4");

        static ReadOnlyMemory<byte> Bytes(string text) => Encoding.UTF8.GetBytes(text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadersCannotAccessUndeclaredValues(bool compute)
    {
        var pipeline = PipelineBuilder.Build("dependencies", steps =>
        {
            var hidden = steps.Compute(() => 10);
            if (compute)
                steps.Compute([], values => values.Read(hidden));
            else
                steps.TransformFile(steps.Platform.Linux("/many"), [], (_, values) => new byte[values.Read(hidden)]);
        });
        var result = await Fixture().PlanAsync(pipeline);
        Assert.Equal("UNDECLARED_DEPENDENCY", Assert.Single(result.Diagnostics).Code);
    }

    [Theory]
    [InlineData("controller")]
    [InlineData("compute")]
    [InlineData("transform")]
    [InlineData("reconcile")]
    public async Task OnlyExplicitPublicFailuresReachTheOperator(string callback)
    {
        foreach (var deliberate in new[] { true, false })
        {
            Exception Failure() => deliberate
                ? new PipelineFailureException("INPUT_RANGE", "Port out of range.", "Choose another port.")
                : new InvalidOperationException("private data");
            var pipeline = PipelineBuilder.Build("fail", steps =>
            {
                switch (callback)
                {
                    case "controller":
                        steps.LocalRead<int>(_ => throw Failure());
                        break;
                    case "compute":
                        steps.Compute<int>(() => throw Failure());
                        break;
                    case "transform":
                        steps.TransformFile(steps.Platform.Linux("/test"), _ => throw Failure());
                        break;
                    case "reconcile":
                        steps.Reconcile<int>("test", "check", new ShellCommand("probe"),
                            (_, _) => throw Failure(), (_, _) => throw Failure());
                        break;
                }
            });
            var failure = Assert.Single((await Fixture().PlanAsync(pipeline)).Diagnostics);
            Assert.DoesNotContain("private data", failure.Message);
            Assert.Equal(deliberate ? "INPUT_RANGE" : callback == "controller" ? "LOCAL_STEP_FAILED" : "STEP_FAILED",
                failure.Code);
            if (deliberate)
                Assert.Contains("Port out of range.", failure.Message);
            Assert.Equal(deliberate ? "Choose another port." : null, failure.Suggestion);
        }
    }

    [Theory]
    [InlineData("check", "render")]
    [InlineData("check", "--all")]
    [InlineData("show", "render")]
    [InlineData("plan", "render")]
    public async Task HostSetsTemplateRootAndReportsOnlySafeFactoryFailures(string command, string selection)
    {
        var directory = Directory.CreateTempSubdirectory("gantry-templates-");
        try
        {
            var manifest = Path.Combine(directory.FullName, "gantry.solution.yaml");
            File.WriteAllText(manifest, "name: test\nenvironments: [test.yaml]\n");
            File.WriteAllText(Path.Combine(directory.FullName, "test.yaml"),
                "targets: [{id: linux, address: example.test, os: linux}]");
            var file = Path.GetRandomFileName();
            File.WriteAllText(Path.Combine(directory.FullName, file), "hello");
            var transport = new InMemoryTargetTransport();
            transport.AddHost(new TargetHost("linux", "example.test", TargetOs.Linux));
            foreach (var kind in new[] { "safe", "unexpected", "success" })
            {
                using var output = new StringWriter();
                var result = await GantryHost.CreateBuilder([command, selection, "--solution", manifest, "--env", "test", "--json"])
                    .DisableDefaultSshTransport()
                    .AddTargetTransport(_ => transport)
                    .AddPipeline("render", () =>
                    {
                        var template = LiquidTemplate.Load(file);
                        return kind switch
                        {
                            "safe" => throw new PipelineFailureException("NO_PORT", "Port required.", "Supply a port."),
                            "unexpected" => throw new ArgumentException("private data"),
                            _ => PipelineBuilder.Build("render", graph => graph.RenderLiquid(template))
                        };
                    }).RunAsync(AnsiConsole.Console, output);

                Assert.Equal(kind == "success" ? 0 : 1, result);
                var json = output.ToString();
                Assert.DoesNotContain("private data", json);
                if (kind == "safe")
                {
                    Assert.Contains("NO_PORT", json);
                    Assert.Contains("Port required.", json);
                    Assert.Contains("Supply a port.", json);
                }
                if (kind == "unexpected")
                    Assert.Contains("RUN_FAILED", json);
                Assert.Throws<FileNotFoundException>(() => LiquidTemplate.Load(file));
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
