using System.Text;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Engine;
using Gantry.Engine.Testing;
using Gantry.Secrets;
using Xunit;

namespace Gantry.Tests;

public sealed class JinjaRenderingTests
{
    private const string Destination = "/config";
    private const string AnsibleSource = """
        server_name {{ config.name | lower }};
        listen {{ config.port }};
        {% if config.enabled %}
        upstream {{ config.peers | join(',') }};
        {% for peer in config.peers %}
        peer {{ loop.index }}: {{ peer }};
        {% endfor %}
        {% else %}
        mode {{ config.mode | default('disabled') }};
        {% endif %}
        """ + "\n";

    [JinjaPythonFact]
    public async Task JinjaMatchesAnsibleTemplateModuleBytesAndWriteFileIsIdempotent()
    {
        // Reference outputs captured with ansible.builtin.template in ansible-core 2.20.12.
        var firstExpected = "server_name &første;\nlisten 8080;\nupstream a,b;\npeer 1: a;\npeer 2: b;\n"u8.ToArray();
        var secondExpected = "server_name 第二;\nlisten 8081;\nmode disabled;\n"u8.ToArray();
        var fixture = new Fixture();
        var first = fixture.Host("first", "&FØRSTE", 8080);
        var second = fixture.Host("second", "第二", 8081);
        first.Files[Destination] = firstExpected;

        using var directory = new TempDirectory();
        var source = Path.Combine(directory.Path, "config.j2");
        File.WriteAllText(source, AnsibleSource.ReplaceLineEndings("\r\n"));
        var template = JinjaTemplate.Load(source, JinjaPythonFactAttribute.Executable!);
        File.Delete(source);

        var pipeline = PipelineBuilder.Build("render", graph => graph.Scope(new AllTargets(), scope =>
        {
            var input = scope.Compute(scope.TargetVar<string>("label"), scope.TargetVar<int>("port"),
                (label, port) => new Config(label, port));
            var content = scope.RenderJinja(template, input, config => new Dictionary<string, object?>
            {
                ["config"] = new Dictionary<string, object?>
                {
                    ["name"] = config.Label,
                    ["port"] = config.Port,
                    ["enabled"] = config.Port == 8080,
                    ["peers"] = new[] { "a", "b" }
                }
            });
            scope.WriteFile(scope.Platform.Linux(Destination), content, name: "Write config");
        }));
        var request = fixture.Request(pipeline, first, second);

        Assert.True((await fixture.Engine.CheckAsync(request)).Succeeded);
        var plan = await fixture.Engine.PlanAsync(request);
        Assert.True(plan.Succeeded, string.Join("\n", plan.Diagnostics.Select(diagnostic => diagnostic.Message)));
        var writes = plan.Steps.Where(step => step.Path[^1] == "Write config")
            .ToDictionary(step => step.TargetId, step => step.Disposition);
        Assert.Equal(PlanDisposition.NoChange, writes["first"]);
        Assert.Equal(PlanDisposition.Change, writes["second"]);
        Assert.Empty(second.Files);

        Assert.True((await fixture.Engine.ApplyAsync(request)).Succeeded);
        Assert.Equal(firstExpected, first.Files[Destination]);
        Assert.Equal(secondExpected, second.Files[Destination]);
        var apply = await fixture.Engine.ApplyAsync(request);
        Assert.True(apply.Succeeded);
        var outcomes = apply.Steps.Where(step => step.Path[^1] == "Write config").Select(step => step.Outcome);
        Assert.Equal([StepOutcome.Unchanged, StepOutcome.Unchanged], outcomes);
    }

    [JinjaPythonFact]
    public async Task LiteralJinjaVariablesAreSnapshotted()
    {
        var fixture = new Fixture();
        var host = fixture.Host("test");
        var labels = new[] { "original" };
        var pipeline = BuildLiteral(JinjaTemplate.FromSource("{{ labels[0] }} {{ weight }}", JinjaPythonFactAttribute.Executable!),
            new Dictionary<string, object?> { ["labels"] = labels, ["weight"] = 1.0 });
        labels[0] = "changed";

        Assert.True((await fixture.Engine.ApplyAsync(fixture.Request(pipeline, host))).Succeeded);
        Assert.Equal("original 1.0"u8.ToArray(), host.Files[Destination]);
    }

    [JinjaPythonTheory]
    [InlineData("{{ missing }}", "undefined variable or attribute")]
    [InlineData("{{ config.missing }}", "undefined variable or attribute")]
    [InlineData("{% if missing %}yes{% endif %}", "undefined variable or attribute")]
    [InlineData("{% for item in missing %}{{ item }}{% endfor %}", "undefined variable or attribute")]
    [InlineData("{% if config %}", "invalid syntax")]
    [InlineData("{% if false %}{{ config | dict2items }}{% endif %}", "unsupported filter or test")]
    [InlineData("{% if false and config is match('') %}yes{% endif %}", "unsupported filter or test")]
    [InlineData("{{ [1, 2] | random }}", "unsupported filter or test")]
    [InlineData("{% include 'other.j2' ignore missing %}", "are not supported")]
    [InlineData("{% extends 'other.j2' %}", "are not supported")]
    [InlineData("{% from 'other.j2' import field %}", "are not supported")]
    [InlineData("{% if false %}{{ lookup('env', 'PATH') }}{% endif %}", "are not supported")]
    [InlineData("{{ config.clear() }}", "blocked by the sandbox")]
    [InlineData("{{ 'x' * 1048577 }}", "exceeds the 1 MiB limit")]
    public async Task JinjaRenderFailurePreservesDestination(string source, string error)
    {
        var fixture = new Fixture();
        var host = fixture.Host("test");
        host.Files[Destination] = "old"u8.ToArray();
        var pipeline = BuildLiteral(JinjaTemplate.FromSource(source, JinjaPythonFactAttribute.Executable!),
            new Dictionary<string, object?> { ["config"] = new Dictionary<string, object?>() });
        var request = fixture.Request(pipeline, host);

        var plan = await fixture.Engine.PlanAsync(request);
        Assert.False(plan.Succeeded);
        Assert.Contains(plan.Diagnostics, diagnostic => diagnostic.Code == "JINJA_RENDER_FAILED" &&
            diagnostic.Message.Contains(error, StringComparison.Ordinal));
        Assert.False((await fixture.Engine.ApplyAsync(request)).Succeeded);
        Assert.Equal("old"u8.ToArray(), host.Files[Destination]);
        Assert.Single(host.Files);
    }

    [Fact]
    public async Task LoadingBuildingAndCheckingDoNotNeedPython()
    {
        using var directory = new TempDirectory();
        var source = Path.Combine(directory.Path, "config.j2");
        var missingExecutable = Path.Combine(directory.Path, "missing-python");
        File.WriteAllText(source, "{% if malformed %}");

        Assert.Throws<ArgumentException>(() => JinjaTemplate.Load(source, "python3"));
        Assert.Throws<FormatException>(() => JinjaTemplate.FromSource("#jinja2:trim_blocks:False\n", missingExecutable));
        var pipeline = BuildLiteral(JinjaTemplate.Load(source, missingExecutable));
        var fixture = new Fixture();
        var request = fixture.Request(pipeline, fixture.Host("test"));

        Assert.True((await fixture.Engine.CheckAsync(request)).Succeeded);
        var plan = await fixture.Engine.PlanAsync(request);
        Assert.False(plan.Succeeded);
        Assert.Contains(plan.Diagnostics, diagnostic => diagnostic.Message.Contains(
            "Could not start the configured Jinja Python executable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task JinjaRejectsSecretsBeforeLaunchingPython()
    {
        using var directory = new TempDirectory();
        var template = JinjaTemplate.FromSource("unused", Path.Combine(directory.Path, "missing-python"));
        var secret = new SecretRef("vault", "key");
        using var lease = new SecretLease(Encoding.UTF8.GetBytes("example"));
        var literal = new Dictionary<string, object?> { ["items"] = new[] { secret } };
        Assert.ThrowsAny<ArgumentException>(() => BuildLiteral(template, literal));
        Assert.ThrowsAny<ArgumentException>(() => BuildLiteral(template,
            new Dictionary<string, object?> { ["items"] = new[] { lease } }));

        var fixture = new Fixture();
        var host = fixture.Host("test");
        var projected = false;
        var pipeline = PipelineBuilder.Build("render", graph =>
        {
            var input = graph.Compute<object>(() => lease);
            var content = graph.RenderJinja(template, input, _ =>
            {
                projected = true;
                return new Dictionary<string, object?>();
            });
            graph.WriteFile(graph.Platform.Linux(Destination), content);
        });
        var apply = await fixture.Engine.ApplyAsync(fixture.Request(pipeline, host));
        Assert.False(apply.Succeeded);
        Assert.False(projected);
        Assert.Empty(host.Files);

        var nestedPipeline = PipelineBuilder.Build("render", graph =>
        {
            var input = graph.Compute(() => 1);
            var content = graph.RenderJinja(template, input, _ => literal);
            graph.WriteFile(graph.Platform.Linux(Destination), content);
        });
        var plan = await fixture.Engine.PlanAsync(fixture.Request(nestedPipeline, host));
        Assert.False(plan.Succeeded);
        Assert.Contains(plan.Diagnostics, diagnostic => diagnostic.Code == "JINJA_VARIABLES_INVALID");
    }

    private static Pipeline BuildLiteral(JinjaTemplate template, IReadOnlyDictionary<string, object?>? variables = null) =>
        PipelineBuilder.Build("render", graph =>
        {
            var content = graph.RenderJinja(template, variables);
            graph.WriteFile(graph.Platform.Linux(Destination), content, backup: true);
        });

    private sealed record Config(string Label, int Port);

    private sealed class TempDirectory : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("gantry-jinja-");
        public string Path => _directory.FullName;
        public void Dispose() => _directory.Delete(recursive: true);
    }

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

internal sealed class JinjaPythonFactAttribute : FactAttribute
{
    internal static string? Executable => Environment.GetEnvironmentVariable("GANTRY_TEST_JINJA_PYTHON");
    internal const string Configuration = "Set GANTRY_TEST_JINJA_PYTHON to the absolute path of a Python with Jinja2.";

    public JinjaPythonFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Executable))
            Skip = Configuration;
    }
}

internal sealed class JinjaPythonTheoryAttribute : TheoryAttribute
{
    public JinjaPythonTheoryAttribute()
    {
        if (string.IsNullOrWhiteSpace(JinjaPythonFactAttribute.Executable))
            Skip = JinjaPythonFactAttribute.Configuration;
    }
}
