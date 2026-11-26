using System.Text.Json;
using Gantry.Cli;
using Gantry.Cli.Pipelines;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Spectre.Console;
using Xunit;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Gantry.Tests;

public sealed class CliTests
{
    [Fact]
    public void ReconcileAddsFilteringAndRewritesWhenMissing()
    {
        var result = Mapping(AdGuardReconciler.Reconcile("http: {port: 3000}\n",
            [new DnsRewrite("panel.home.arpa", "192.168.1.20")], []));

        Assert.Equal("3000", ((YamlScalarNode)Child((YamlMappingNode)Child(result, "http"), "port")).Value);
        var rewrite = Assert.Single(Rewrites(result));
        Assert.Equal("panel.home.arpa", ((YamlScalarNode)Child(rewrite, "domain")).Value);
        Assert.Equal("192.168.1.20", ((YamlScalarNode)Child(rewrite, "answer")).Value);
    }

    [Fact]
    public void ReconcileUpdatesAndRemovesOnlyManagedRewrites()
    {
        const string source = """
            http:
              port: 3000
            filtering:
              enabled: true
              rewrites:
                - domain: panel.home.arpa
                  answer: 192.168.1.10
                  enabled: true
                - domain: retired.home.arpa
                  answer: 192.168.1.11
                - domain: keep.home.arpa
                  answer: unaffected.home.arpa
            """;
        DnsRewrite[] desired = [new("PANEL.HOME.ARPA.", "192.168.1.20")];
        DnsRewrite[] removed = [new("retired.home.arpa", "")];

        var result = AdGuardReconciler.Reconcile(source, desired, removed);
        var root = Mapping(result);
        Assert.Equal(Child(Mapping(source), "http"), Child(root, "http"));
        var filtering = (YamlMappingNode)Child(root, "filtering");
        Assert.Equal("true", ((YamlScalarNode)Child(filtering, "enabled")).Value);
        Assert.Collection(Rewrites(root),
            rewrite =>
            {
                Assert.Equal("panel.home.arpa", ((YamlScalarNode)Child(rewrite, "domain")).Value);
                Assert.Equal("192.168.1.20", ((YamlScalarNode)Child(rewrite, "answer")).Value);
                Assert.Equal("true", ((YamlScalarNode)Child(rewrite, "enabled")).Value);
            },
            rewrite =>
            {
                Assert.Equal("keep.home.arpa", ((YamlScalarNode)Child(rewrite, "domain")).Value);
                Assert.Equal("unaffected.home.arpa", ((YamlScalarNode)Child(rewrite, "answer")).Value);
            });
        Assert.Same(result, AdGuardReconciler.Reconcile(result, desired, removed));
    }

    [Fact]
    public void ReconcilePreservesUnmanagedYamlAliases()
    {
        const string source = """
            defaults: &original {domain: panel.home.arpa, answer: original.home.arpa}
            filtering:
              rewrites:
                - *original
            unrelated: *original
            """;
        var result = Mapping(AdGuardReconciler.Reconcile(source, [new("panel.home.arpa", "updated.home.arpa")], []));
        var unrelated = (YamlMappingNode)Child(result, "unrelated");
        Assert.Equal("original.home.arpa", ((YamlScalarNode)Child(unrelated, "answer")).Value);
        var rewrite = Assert.Single(Rewrites(result));
        Assert.Equal("updated.home.arpa", ((YamlScalarNode)Child(rewrite, "answer")).Value);
    }

    [Fact]
    public void ReconcileReturnsOriginalTextWhenConverged()
    {
        const string source = "# Keep this comment\r\nfiltering:\r\n  rewrites: [{domain: panel.home.arpa, answer: '192.168.1.20'}]";
        Assert.Same(source, AdGuardReconciler.Reconcile(source, [new("panel.home.arpa", "192.168.1.20")], []));
        Assert.Same(source, AdGuardReconciler.Reconcile(source, [], [new("absent.home.arpa", "")]));
    }

    [Fact]
    public void ReconcileRejectsDuplicateDesiredDomainsAndConflictingRemovals()
    {
        Assert.Throws<ArgumentException>(() => AdGuardReconciler.Reconcile("{}",
            [new("panel.home.arpa", "one"), new("Panel.Home.Arpa.", "two")], []));
        Assert.Throws<ArgumentException>(() => AdGuardReconciler.Reconcile("{}",
            [new("panel.home.arpa", "one")], [new("Panel.Home.Arpa.", "one")]));
    }

    [Fact]
    public void ReconcileRejectsDuplicateManagedDomainsInSource()
    {
        const string source = """
            filtering:
              rewrites:
                - {domain: panel.home.arpa, answer: one}
                - {domain: Panel.Home.Arpa., answer: two}
            """;
        Assert.Throws<FormatException>(() => AdGuardReconciler.Reconcile(source, [new("panel.home.arpa", "one")], []));
    }

    [Fact]
    public void ReconcileRejectsMalformedYamlAndWrongShapes()
    {
        Assert.ThrowsAny<YamlException>(() => AdGuardReconciler.Reconcile("filtering: [", [], []));
        Assert.Throws<FormatException>(() => AdGuardReconciler.Reconcile("filtering: {rewrites: {}}", [], []));
    }

    [Fact]
    public void AdGuardGraphHasRedactedProbeConditionalWriteAndScopedRescue()
    {
        var root = Assert.IsType<ScopeNode>(Assert.Single(AdGuardRewritesPipeline.Build().Body));
        Assert.IsType<DispatchPolicy.Serial>(root.Dispatch);
        Assert.Contains("redacted", Assert.IsType<ReadFileNode>(root.Body[0]).Name);
        Assert.IsType<ReadServiceNode>(root.Body[1]);
        var comparison = Assert.IsAssignableFrom<ComputeNode>(root.Body[2]);
        var changed = Assert.IsType<WhenNode>(root.Body[4]);
        Assert.Same(comparison.Output, Assert.IsType<Operand<bool>.Reference>(changed.Condition).Value);
        Assert.IsType<AssertNode>(changed.ThenBody[1]);
        Assert.Equal(ServiceAction.Stop, ActionOf(changed.ThenBody[2]));
        Assert.IsType<TransformFileNode>(changed.ThenBody[3]);
        Assert.Equal(ServiceAction.Start, ActionOf(changed.ThenBody[4]));
        var rescue = Assert.IsType<FailurePolicy.Rescue>(root.OnFailure);
        Assert.Equal(ServiceAction.RestoreIfStoppedByRun, Assert.IsType<ServiceActionNode>(Assert.Single(rescue.Body)).Action);

        static ServiceAction ActionOf(IrNode node) =>
            Assert.IsType<ServiceActionNode>(Assert.Single(Assert.IsType<WhenNode>(node).ThenBody)).Action;
    }

    [Fact]
    public void PelicanGraphChecksCompatibilityBeforeMaintenanceAndBatchesWings()
    {
        var pipeline = PelicanUpdatePipeline.Build();
        Assert.Equal(2, pipeline.Body.Length);
        var preflight = Assert.IsType<ScopeNode>(pipeline.Body[0]);
        Assert.Equal(AssertionGate.Cohort, Assert.IsType<AssertNode>(preflight.Body[^1]).Gate);
        var deployment = Assert.IsType<ScopeNode>(pipeline.Body[1]);
        Assert.IsType<UnionSelector>(deployment.Targets);
        var panel = Assert.IsType<ScopeNode>(deployment.Body[0]);
        Assert.IsType<ExactlyOneSelector>(panel.Targets);
        Assert.EndsWith("php artisan down", Assert.IsType<ExecWriteNode>(panel.Body[0]).Command.Linux.Script);
        Assert.IsType<ArtifactInstallNode>(panel.Body[1]);
        Assert.Contains("migrate --seed --force", Assert.IsType<ExecWriteNode>(panel.Body[3]).Command.Linux.Script);
        var wings = Assert.IsType<ScopeNode>(deployment.Body[1]);
        Assert.Equal("wings", Assert.IsType<GroupSelector>(wings.Targets).Group);
        Assert.Equal(2, Assert.IsType<DispatchPolicy.Batch>(wings.Dispatch).Size);
        Assert.Equal(ServiceAction.Restart, Assert.Single(wings.Body.OfType<ServiceActionNode>()).Action);
        Assert.IsType<AssertNode>(wings.Body[^1]);
        var restore = Assert.IsType<ScopeNode>(deployment.Body[2]);
        Assert.EndsWith("php artisan up", Assert.IsType<ExecWriteNode>(restore.Body[0]).Command.Linux.Script);
        var rescue = Assert.IsType<FailurePolicy.Rescue>(deployment.OnFailure);
        var recoverPanel = Assert.IsType<ScopeNode>(Assert.Single(rescue.Body));
        Assert.Equal(panel.Targets, recoverPanel.Targets);
        Assert.EndsWith("php artisan down", Assert.IsType<ExecWriteNode>(Assert.Single(recoverPanel.Body)).Command.Linux.Script);
    }

    [Fact]
    public void MetricsGraphPinsBothPlatformsAndRestartsOnEitherChange()
    {
        var scope = Assert.IsType<ScopeNode>(Assert.Single(MetricsServicePipeline.Build().Body));
        Assert.Equal(2, Assert.IsType<DispatchPolicy.Batch>(scope.Dispatch).Size);
        var artifact = Assert.IsType<ArtifactInstallNode>(scope.Body[0]);
        Assert.Contains("/1.4.0/", artifact.Artifact.Linux.Source.AbsolutePath);
        Assert.Contains("/1.4.0/", artifact.Artifact.Windows.Source.AbsolutePath);
        var secret = Assert.IsType<WriteSecretFileNode>(scope.Body[1]);
        Assert.Equal("homelab-vault", Assert.IsType<Operand<SecretRef>.Literal>(secret.Secret).Value.Provider);
        Assert.IsType<PosixFileAccess>(secret.Access.Linux);
        Assert.IsType<NtfsFileAccess>(secret.Access.Windows);
        var service = Assert.IsType<ServiceEnsureNode>(scope.Body[2]);
        Assert.IsType<SystemdServiceSpec>(service.Service.Linux);
        Assert.IsType<WindowsServiceSpec>(service.Service.Windows);
        Assert.Equal(new[] { artifact.Output, secret.Output }, service.RestartOnChange);
    }

    [Fact]
    public void SharePointGraphConnectsOnceAndConfiguresTwoSitesInTheSameShell()
    {
        var scope = Assert.IsType<ScopeNode>(Assert.Single(SharePointSessionPipeline.Build().Body));
        var session = Assert.IsType<SessionNode>(Assert.Single(scope.Body));
        Assert.Equal("sharepoint", session.Name);
        Assert.Equal(ShellKind.Pwsh, session.Shell);
        Assert.Collection(session.Init,
            node => Assert.StartsWith("Import-Module", Assert.IsType<ExecWriteNode>(node).Command.Windows.Script),
            node => Assert.StartsWith("Connect-SPOService", Assert.IsType<ExecWriteNode>(node).Command.Windows.Script));
        var sites = session.Body.Select(node => Assert.IsType<ExecWriteNode>(node).Command.Windows).ToArray();
        Assert.Equal(2, sites.Length);
        Assert.All(sites, command => Assert.StartsWith("Set-SPOSite", command.Script));
        Assert.NotEqual(sites[0].Environment!["GANTRY_SPO_SITE"], sites[1].Environment!["GANTRY_SPO_SITE"]);
    }

    [Fact]
    public void SpectreOutputIncludesDiagnosticsDiffsHostsAndStreamingDurations()
    {
        using var output = new StringWriter();
        var renderer = new SpectreRenderer(ConsoleFor(output));
        renderer.Render(new CheckResult([new Diagnostic("ENVIRONMENT_UNKNOWN", DiagnosticSeverity.Error,
            "Unknown environment [hoem]", "home.yaml", 3, "Did you mean 'home'?")]), TimeSpan.FromMilliseconds(12));
        renderer.Render(new PlanResult(
            [new PlannedStep("node01", ["Rollout", "batch 1", "Update"], PlanDisposition.Change, "- old\n+ new"),
             new PlannedStep("node01", ["Rollout", "batch 1", "Credentials"], PlanDisposition.Deferred, "redacted")],
            []), TimeSpan.FromMilliseconds(2));
        renderer.Report(new ExecutionEvent(DateTimeOffset.UtcNow, ExecutionPhase.Apply, ExecutionEventKind.ScopeCompleted,
            ["Update Pelican Panel"], "panel01", StepOutcome.Changed, TimeSpan.FromMilliseconds(15)));
        renderer.Render(new ApplyResult(
            [new AppliedStep("panel01", ["Update Pelican Panel", "Verify"], StepOutcome.Unchanged, TimeSpan.FromMilliseconds(7))],
            []), TimeSpan.FromMilliseconds(20));

        var result = output.ToString();
        Assert.Contains("home.yaml:3 error ENVIRONMENT_UNKNOWN Unknown environment [hoem]", result);
        Assert.Contains("Did you mean 'home'?", result);
        Assert.Contains("12 ms", result);
        Assert.Contains("└── Rollout", result);
        Assert.Contains("└── batch 1", result);
        Assert.Contains("└── [node01]", result);
        Assert.Contains("Update provisional", result);
        Assert.Contains("Credentials pending", result);
        Assert.Contains("- old", result);
        Assert.Contains("+ new", result);
        Assert.Contains("✓ changed scope: Update Pelican Panel [panel01] 15 ms", result);
        Assert.Contains("Verify ✓ ok 7 ms", result);
    }

    [Fact]
    public async Task PlanCommandStreamsVersionedJsonAndPassesSkipSecretsWithoutSerializingInputs()
    {
        var directory = Directory.CreateTempSubdirectory("gantry-cli-");
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "gantry.solution.yaml"), """
                name: test
                pipelineProjects: [Gantry.Cli.csproj]
                environments: [home.yaml]
                """);
            File.WriteAllText(Path.Combine(directory.FullName, "home.yaml"), """
                name: home
                inputs:
                  credentials:
                    provider: test-vault
                    key: private-reference
                  fixture: do-not-display-this-value
                """);
            using var output = new StringWriter();
            using var terminal = new StringWriter();
            var factory = new RecordingFactory();
            string[] args = ["plan", "--solution", directory.FullName, "--env", "home", "--pipeline", MetricsServicePipeline.Name,
                "--skip-secrets"];
            var exitCode = await Program.RunAsync([.. args, "--json"], factory, ConsoleFor(terminal), output);

            Assert.Equal(0, exitCode);
            Assert.True(factory.SkipSecrets);
            Assert.NotNull(factory.Environment);
            Assert.IsType<SecretRef>(factory.Environment.Inputs["credentials"]);
            Assert.Equal("do-not-display-this-value", factory.Environment.Inputs["fixture"]);
            Assert.Empty(terminal.ToString());

            var ndjson = output.ToString();
            Assert.DoesNotContain("private-reference", ndjson);
            Assert.DoesNotContain("do-not-display-this-value", ndjson);
            var lines = ndjson.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(2, lines.Length);
            using var first = JsonDocument.Parse(lines[0]);
            using var second = JsonDocument.Parse(lines[1]);
            Assert.Equal(1, first.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("event", first.RootElement.GetProperty("type").GetString());
            Assert.Equal("stepCompleted", first.RootElement.GetProperty("kind").GetString());
            Assert.Equal("deferred", first.RootElement.GetProperty("disposition").GetString());
            Assert.Equal(1, second.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("summary", second.RootElement.GetProperty("type").GetString());
            Assert.True(second.RootElement.GetProperty("succeeded").GetBoolean());
            Assert.Equal("SECRET_PENDING", second.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString());

            Assert.Equal(0, await Program.RunAsync(args, factory, ConsoleFor(terminal), output));
            Assert.Contains("Credentials pending", terminal.ToString());
            Assert.DoesNotContain("private-reference", terminal.ToString());
            Assert.DoesNotContain("do-not-display-this-value", terminal.ToString());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void JsonApplySummaryHasStableOutcomeAndDurationFields()
    {
        using var output = new StringWriter();
        var renderer = new JsonEventRenderer(output);
        renderer.Render(new ApplyResult(
            [new AppliedStep("node01", ["scope", "restart"], StepOutcome.Changed, TimeSpan.FromMilliseconds(12))],
            []), TimeSpan.FromMilliseconds(18));
        using var document = JsonDocument.Parse(output.ToString());
        var summary = document.RootElement;
        Assert.Equal("apply", summary.GetProperty("phase").GetString());
        Assert.Equal(18, summary.GetProperty("durationMs").GetDouble());
        var step = summary.GetProperty("steps")[0];
        Assert.Equal("changed", step.GetProperty("outcome").GetString());
        Assert.Equal(12, step.GetProperty("durationMs").GetDouble());
    }

    private static YamlMappingNode Mapping(string yaml)
    {
        var document = new YamlStream();
        document.Load(new StringReader(yaml));
        return (YamlMappingNode)Assert.Single(document.Documents).RootNode;
    }

    private static YamlNode Child(YamlMappingNode mapping, string name) => mapping.Children[new YamlScalarNode(name)];

    private static IEnumerable<YamlMappingNode> Rewrites(YamlMappingNode root) =>
        ((YamlSequenceNode)Child((YamlMappingNode)Child(root, "filtering"), "rewrites")).Children.Cast<YamlMappingNode>();

    private static IAnsiConsole ConsoleFor(TextWriter writer)
    {
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            Out = new AnsiConsoleOutput(writer),
            Interactive = InteractionSupport.No
        });
        console.Profile.Capabilities.Unicode = true;
        console.Profile.Width = 120;
        return console;
    }

    private sealed class RecordingFactory : IGantryServiceFactory
    {
        public EnvironmentConfig? Environment { get; private set; }
        public bool SkipSecrets { get; private set; }

        public IGantryEngine Create(EnvironmentConfig environment, bool skipSecrets)
        {
            Environment = environment;
            SkipSecrets = skipSecrets;
            return new RecordingEngine();
        }
    }

    private sealed class RecordingEngine : IGantryEngine
    {
        public Task<CheckResult> CheckAsync(EngineRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException();

        public Task<PlanResult> PlanAsync(
            EngineRequest request, IProgress<ExecutionEvent>? events = null, CancellationToken cancellationToken = default)
        {
            string[] path = ["Rollout", "Credentials"];
            events?.Report(new ExecutionEvent(DateTimeOffset.UtcNow, ExecutionPhase.Plan, ExecutionEventKind.StepCompleted,
                path, "node01", Disposition: PlanDisposition.Deferred));
            return Task.FromResult(new PlanResult(
                [new PlannedStep("node01", path, PlanDisposition.Deferred, "redacted")],
                [new Diagnostic("SECRET_PENDING", DiagnosticSeverity.Info, "Credentials are pending.")]));
        }

        public Task<ApplyResult> ApplyAsync(
            EngineRequest request, IProgress<ExecutionEvent>? events = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException();
    }
}
