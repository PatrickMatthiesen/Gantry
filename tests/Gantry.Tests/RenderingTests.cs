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

public sealed class RenderingTests
{
    [Fact]
    public async Task NativeRenderersWriteUtf8AndBinaryFromTypedValues()
    {
        var fixture = new Fixture();
        var first = fixture.Host("first", "første", 10);
        var second = fixture.Host("second", "第二", 20);
        var pipeline = PipelineBuilder.Build("render", graph => graph.Scope(new AllTargets(), scope =>
        {
            var label = scope.TargetVar<string>("label");
            var port = scope.TargetVar<int>("port");
            var config = scope.Compute(label, port, (text, number) => new Config(text, number));
            var text = scope.RenderText(config, value => FormattableString.Invariant($"{value.Label}={value.Port}\r\n"));
            var binary = scope.RenderBytes(port, value => new byte[] { 0xFF, (byte)value });
            scope.WriteFile(scope.Platform.Linux("/config"), text, name: "Write text");
            scope.WriteFile(scope.Platform.Linux("/binary"), binary);
        }));
        var request = fixture.Request(pipeline, first, second);
        first.Files["/config"] = "første=10\r\n"u8.ToArray();

        var plan = await fixture.Engine.PlanAsync(request);
        Assert.True(plan.Succeeded);
        var textWrites = plan.Steps.Where(step => step.Path[^1] == "Write text")
            .ToDictionary(step => step.TargetId, step => step.Disposition);
        Assert.Equal(PlanDisposition.NoChange, textWrites["first"]);
        Assert.Equal(PlanDisposition.Change, textWrites["second"]);
        Assert.Empty(second.Files);

        Assert.True((await fixture.Engine.ApplyAsync(request)).Succeeded);
        Assert.Equal("første=10\r\n"u8.ToArray(), first.Files["/config"]);
        Assert.Equal("第二=20\r\n"u8.ToArray(), second.Files["/config"]);
        Assert.Equal(new byte[] { 0xFF, 10 }, first.Files["/binary"]);
        Assert.Equal(new byte[] { 0xFF, 20 }, second.Files["/binary"]);
    }

    [Fact]
    public async Task LiquidFileUsesOrdinaryWriteValidationBackupAndAccess()
    {
        const string path = "/config";
        const string templateSource = "{{ config.label }}:{% for port in config.ports %}{{ port }} {% endfor %}\r\n";
        var directory = Directory.CreateTempSubdirectory("gantry-liquid-");
        try
        {
            var sourcePath = Path.Combine(directory.FullName, "app.conf.liquid");
            File.WriteAllText(sourcePath, templateSource);
            var template = LiquidTemplate.Load(sourcePath);
            File.Delete(sourcePath);

            var fixture = new Fixture();
            var host = fixture.Host("test", "&héllo", 8080);
            host.Files[path] = "old"u8.ToArray();
            host.Modes[path] = UnixFileMode.UserRead;
            host.Ownership[path] = ("old", "group");
            var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            var validatorCalls = 0;
            var expected = "&héllo:8080 9090 \r\n"u8.ToArray();
            host.CommandHandler = (session, command, _) =>
            {
                if (command.Environment is null || !command.Environment.TryGetValue("GANTRY_VALIDATION_PATH", out var staged))
                    return ValueTask.FromResult<CommandResult?>(null);
                validatorCalls++;
                Assert.Equal(expected, session.Host.Files[staged]);
                Assert.Equal("old"u8.ToArray(), host.Files[path]);
                Assert.False(host.Files.ContainsKey(path + ".bak"));
                return ValueTask.FromResult<CommandResult?>(new CommandResult(0, "", ""));
            };

            var pipeline = PipelineBuilder.Build("render", graph => graph.Scope(new AllTargets(), scope =>
            {
                var input = scope.Compute(scope.TargetVar<string>("label"), scope.TargetVar<int>("port"),
                    (label, port) => new Config(label, port));
                var content = scope.RenderLiquid(template, input, config => new Dictionary<string, object?>
                {
                    ["config"] = new Dictionary<string, object?>
                    {
                        ["label"] = config.Label,
                        ["ports"] = new[] { config.Port, 9090 }
                    }
                });
                var access = scope.Platform.Linux(new PosixFileAccess("app", "group", mode));
                scope.WriteFile(scope.Platform.Linux(path), content, access, name: "Write config",
                    validateCommand: "verify %s", backup: true);
            }));
            var request = fixture.Request(pipeline, host);

            var plan = await fixture.Engine.PlanAsync(request);
            Assert.True(plan.Succeeded);
            Assert.Equal(PlanDisposition.Change, Assert.Single(plan.Steps, step => step.Path[^1] == "Write config").Disposition);
            Assert.Equal(0, validatorCalls);
            Assert.Single(host.Files);

            Assert.True((await fixture.Engine.ApplyAsync(request)).Succeeded);
            Assert.Equal(expected, host.Files[path]);
            Assert.Equal(("app", "group"), host.Ownership[path]);
            Assert.Equal(mode, host.Modes[path]);
            Assert.Equal("old"u8.ToArray(), host.Files[path + ".bak"]);
            Assert.Equal(("old", "group"), host.Ownership[path + ".bak"]);
            Assert.Equal(UnixFileMode.UserRead, host.Modes[path + ".bak"]);

            var apply = await fixture.Engine.ApplyAsync(request);
            Assert.True(apply.Succeeded);
            Assert.Equal(StepOutcome.Unchanged, Assert.Single(apply.Steps, step => step.Path[^1] == "Write config").Outcome);
            Assert.Equal(1, validatorCalls);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task LiteralLiquidVariablesAreSnapshottedAndEmptyStringsCanUseDefaults()
    {
        var fixture = new Fixture();
        var host = fixture.Host("test");
        var labels = new[] { "original" };
        var template = LiquidTemplate.Parse("{{ labels[0] }} {{ optional | default: 'fallback' }}");
        var pipeline = PipelineBuilder.Build("render", graph =>
        {
            var content = graph.RenderLiquid(template, new Dictionary<string, object?>
            {
                ["labels"] = labels,
                ["optional"] = ""
            });
            graph.WriteFile(graph.Platform.Linux("/config"), content);
        });
        labels[0] = "changed";

        Assert.True((await fixture.Engine.ApplyAsync(fixture.Request(pipeline, host))).Succeeded);
        Assert.Equal("original fallback"u8.ToArray(), host.Files["/config"]);
    }

    [Theory]
    [InlineData("{{ missing }}")]
    [InlineData("{{ config.missing }}")]
    [InlineData("{{ config.optional }}")]
    [InlineData("{{ 'value' | unknown_filter }}")]
    [InlineData("{% include 'other-config' %}")]
    [InlineData("{% render 'other-config' %}")]
    public async Task LiquidRenderFailureKeepsTheDestinationUnchanged(string source)
    {
        var fixture = new Fixture();
        var host = fixture.Host("test");
        host.Files["/config"] = "old"u8.ToArray();
        var template = LiquidTemplate.Parse(source);
        var pipeline = PipelineBuilder.Build("render", graph =>
        {
            var content = graph.RenderLiquid(template, new Dictionary<string, object?>
            {
                ["config"] = new Dictionary<string, object?> { ["name"] = "value", ["optional"] = null }
            });
            graph.WriteFile(graph.Platform.Linux("/config"), content, backup: true);
        });
        var request = fixture.Request(pipeline, host);

        Assert.False((await fixture.Engine.PlanAsync(request)).Succeeded);
        Assert.False((await fixture.Engine.ApplyAsync(request)).Succeeded);
        Assert.Equal("old"u8.ToArray(), host.Files["/config"]);
        Assert.Single(host.Files);
    }

    [Fact]
    public void LiquidRejectsMalformedTemplatesAndNestedNonDataObjects()
    {
        Assert.Throws<FormatException>(() => LiquidTemplate.Parse("{% if enabled %}"));
        var builder = new PipelineBuilder("render");
        var template = LiquidTemplate.Parse("unchanged");
        using var lease = new SecretLease(Encoding.UTF8.GetBytes("example"));
        foreach (var rejected in new object[] { new SecretRef("vault", "key"), lease, new Config("hidden", 22) })
        {
            var variables = new Dictionary<string, object?> { ["nested"] = new[] { rejected } };
            Assert.Throws<ArgumentException>(() => builder.RenderLiquid(template, variables));
        }
        Assert.Empty(builder.Build().Body);
    }

    [Fact]
    public async Task NativeRendererDoesNotReceiveADirectSecretInput()
    {
        var fixture = new Fixture();
        var host = fixture.Host("test");
        var invoked = false;
        var pipeline = PipelineBuilder.Build("render", graph =>
        {
            var secret = graph.Compute<object>(() => new SecretRef("vault", "key"));
            var content = graph.RenderText(secret, _ =>
            {
                invoked = true;
                return "unexpected";
            });
            graph.WriteFile(graph.Platform.Linux("/config"), content);
        });

        Assert.False((await fixture.Engine.ApplyAsync(fixture.Request(pipeline, host))).Succeeded);
        Assert.False(invoked);
        Assert.Empty(host.Files);
    }

    private sealed record Config(string Label, int Port);

    private sealed class Fixture
    {
        private readonly InMemoryTargetTransport _transport = new();

        public Fixture() => Engine = new GantryEngine(_transport, new CompositeSecretResolver([]));

        public GantryEngine Engine { get; }

        public InMemoryTarget Host(string id, string label = "test", int port = 8080) =>
            _transport.AddHost(new TargetHost(id, id, TargetOs.Linux)
            {
                Variables = new Dictionary<string, object?> { ["label"] = label, ["port"] = port }
            });

        public EngineRequest Request(Pipeline pipeline, params InMemoryTarget[] hosts) =>
            new(pipeline, new EnvironmentConfig("test") { Targets = hosts.Select(host => host.Target).ToArray() });
    }
}
