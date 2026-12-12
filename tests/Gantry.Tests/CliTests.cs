using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Gantry.Cli;
using Gantry.Cli.Pipelines;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Engine.Testing;
using Gantry.Host;
using Gantry.Secrets;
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
    public void ReconcileRejectsRebuildingAFlowSequenceWithAnAlias()
    {
        const string yaml = """
            defaults: &shared {domain: existing.home.arpa, answer: 192.0.2.1}
            filtering:
              rewrites: [*shared]
            """;

        Assert.Same(yaml, AdGuardReconciler.Reconcile(yaml, [], []));
        Assert.Throws<FormatException>(() =>
            AdGuardReconciler.Reconcile(yaml, [new("new.home.arpa", "192.0.2.2")], []));
    }

    [Fact]
    public void ReconcileRejectsRemovingAnAnchorReferencedOutsideTheRewrites()
    {
        const string yaml = """
            filtering:
              rewrites:
                - &retired {domain: retired.home.arpa, answer: old.home.arpa}
            unrelated: *retired
            """;

        Assert.Throws<FormatException>(() => AdGuardReconciler.Reconcile(yaml, [], [new("retired.home.arpa", "")]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReconcileKeepsSurvivingInlineCommentsWhenRemovingAndAddingEntries(bool flow)
    {
        const string blockYaml = """
            filtering:
              rewrites:
                - domain: retired.home.arpa
                  answer: old.home.arpa
                - domain: keep.home.arpa # Keep domain
                  answer: keep-answer.home.arpa # Keep answer
            """;
        const string flowYaml = """
            filtering:
              rewrites: [
                {domain: retired.home.arpa, answer: old.home.arpa},
                {domain: keep.home.arpa, answer: keep-answer.home.arpa} # Keep answer
              ]
            """;
        var yaml = flow ? flowYaml : blockYaml;

        var updated = AdGuardReconciler.Reconcile(yaml, [new("new.home.arpa", "new-answer.home.arpa")],
            [new("retired.home.arpa", "")]);

        Assert.DoesNotContain("retired.home.arpa", updated);
        Assert.Contains(flow ? "keep-answer.home.arpa}, # Keep answer" : "answer: keep-answer.home.arpa # Keep answer", updated);
        if (!flow)
            Assert.Contains("domain: keep.home.arpa # Keep domain", updated);
        Assert.Equal(2, Rewrites(Mapping(updated)).Count());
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
    public void CheckAllSpectreOutputEscapesDynamicTextAndKeepsWarningsSuccessful()
    {
        using var output = new StringWriter();
        var console = ConsoleFor(output);
        console.Profile.Width = 200;
        var renderer = new SpectreRenderer(console);
        renderer.RenderCheckAll([new CheckAllEntry("pipe[one]", "env[two]", new CheckResult([
            new Diagnostic("WARN", DiagnosticSeverity.Warning, "Unexpected [value]\u001b", Suggestion: "Use [other]."),
            new Diagnostic("INFO", DiagnosticSeverity.Info, "More details.")]))], TimeSpan.Zero, null);

        var result = output.ToString();
        Assert.Contains("pipe[one]", result);
        Assert.Contains("env[two]", result);
        Assert.Contains("warning WARN Unexpected [value]", result);
        Assert.Contains("Use [other].", result);
        Assert.Contains("info INFO More details.", result);
        Assert.False(result.Contains('\u001b'));
        Assert.Contains("1 passed, 0 failed", result);
    }

    [Fact]
    public void SpectreOutputIncludesDiagnosticsDiffsHostsAndStreamingDurations()
    {
        using var output = new StringWriter();
        var renderer = new SpectreRenderer(ConsoleFor(output));
        renderer.Render(new CheckResult([new Diagnostic("ENVIRONMENT_UNKNOWN", DiagnosticSeverity.Error,
            "Unknown environment [hoem]", "home.yaml", 3, "Did you mean 'home'?")]), TimeSpan.FromMilliseconds(12));
        renderer.Render(new PlanResult(
            [new PlannedStep("node01", ["Rollout", "batch 1", "Update"], PlanDisposition.Change, "File content changes.")
                { Diff = "- [old]\n+ [new]" },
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
        Assert.Contains("File content changes.", result);
        Assert.Contains("- [old]", result);
        Assert.Contains("+ [new]", result);
        Assert.Contains("✓ changed scope: Update Pelican Panel [panel01] 15 ms", result);
        Assert.Contains("Verify ✓ ok 7 ms", result);
    }

    [Fact]
    public async Task PlanCommandStreamsVersionedJsonAndPassesSkipSecretsWithoutSerializingInputs()
    {
        var directory = Directory.CreateTempSubdirectory("gantry-cli-");
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "Gantry.Cli.csproj"),
                "<Project><PropertyGroup><GantryPipelineRegistry>homelab</GantryPipelineRegistry></PropertyGroup></Project>");
            File.WriteAllText(Path.Combine(directory.FullName, "gantry.solution.yaml"), """
                name: test
                pipelineProjects: [Gantry.Cli.csproj]
                environments: [home.yaml]
                """);
            File.WriteAllText(Path.Combine(directory.FullName, "home.yaml"), """
                name: home
                inputs:
                  metricsSecret:
                    provider: test-vault
                    key: private-reference
                  sharePointThumbprint: '0123456789abcdef0123456789abcdef01234567'
                secretProviders:
                  - id: test-vault
                    kind: env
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
            Assert.IsType<SecretRef>(factory.Environment.Inputs["metricsSecret"]);
            Assert.Equal("0123456789abcdef0123456789abcdef01234567", factory.Environment.Inputs["sharePointThumbprint"]);
            Assert.Empty(terminal.ToString());

            var ndjson = output.ToString();
            Assert.DoesNotContain("private-reference", ndjson);
            Assert.DoesNotContain("0123456789abcdef0123456789abcdef01234567", ndjson);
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

    [Theory]
    [InlineData("plan", false)]
    [InlineData("plan", true)]
    [InlineData("apply", false)]
    [InlineData("apply", true)]
    public async Task ReadExecReportsScrubbedOutputAndOmitsRedactedProbes(string phase, bool json)
    {
        const string activeSecret = "active-probe-credential";
        const string targetSecret = "private-value-from-target";
        const string discoveredToken = "ghp_exampletargettoken1234567890";
        var directory = Directory.CreateTempSubdirectory("gantry-read-exec-");
        try
        {
            var manifest = Path.GetFullPath(Path.Combine(directory.FullName, "gantry.solution.yaml"));
            File.WriteAllText(manifest, "name: test\nenvironments: [home.yaml]");
            File.WriteAllText(Path.Combine(directory.FullName, "home.yaml"), """
                secretProviders: [{id: fixture, kind: env}]
                targets: [{id: node, address: node.example.com, os: linux}]
                """);

            var transport = new InMemoryTargetTransport();
            var host = transport.AddHost(new TargetHost("node", "node.example.com", TargetOs.Linux));
            host.ThrowOnUnhandledCommand = true;
            host.CommandHandler = (_, command, _) => ValueTask.FromResult<CommandResult?>(command.Script switch
            {
                "health" => new CommandResult(0, "  200 OK\r\n  PHP 8.4.3  ", ""),
                "echo credentials" => new CommandResult(0, $"Credentials {activeSecret} {discoveredToken}", ""),
                "private check" => new CommandResult(4, targetSecret, targetSecret),
                "failed check" => new CommandResult(7, "cached status", "  probe unavailable  "),
                "long check" => new CommandResult(0, new string('x', 236) + activeSecret, ""),
                _ => null
            });
            var provider = new InMemorySecretProvider("fixture", new Dictionary<string, string> { ["secret"] = activeSecret });
            var factory = new InMemoryServiceFactory(transport, new CompositeSecretResolver([provider]));
            using var terminal = new StringWriter();
            using var output = new StringWriter();
            string[] args = [phase, "verify", "--solution", manifest, "--env", "home"];
            if (phase == "apply")
                args = [.. args, "--yes"];

            var exit = await GantryHost.CreateBuilder(json ? [.. args, "--json"] : args)
                .AddPipeline("verify", () => PipelineBuilder.Build("verify", pipeline =>
                    pipeline.Scope(new AllTargets(), scope =>
                    {
                        scope.ReadExec(new ShellCommand("health"), "Health probe");
                        scope.WriteSecretFile(scope.Platform.Linux("/etc/fixture"), new SecretRef("fixture", "secret"),
                            scope.Platform.Linux<FileAccessSpec>(new PosixFileAccess("root", "root", UnixFileMode.UserRead)));
                        scope.ReadExec(new ShellCommand("echo credentials"), "Credential probe");
                        scope.ReadExec(new ShellCommand("private check"), "Private probe", redacted: true);
                        scope.ReadExec(new ShellCommand("failed check"), "Failed probe");
                        scope.ReadExec(new ShellCommand("long check"), "Long probe");
                    })))
                .RunAsync(ConsoleFor(terminal), output, serviceFactory: factory);

            var display = json ? output.ToString() : terminal.ToString();
            Assert.True(exit == 0, display);
            Assert.Contains("200 OK PHP 8.4.3", display);
            Assert.Contains("Exit code 7: probe unavailable stdout: cached status", display);
            Assert.DoesNotContain(activeSecret, display);
            Assert.DoesNotContain(targetSecret, display);
            Assert.DoesNotContain(discoveredToken, display);
            if (json)
            {
                using var document = JsonDocument.Parse(display.Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1]);
                var steps = document.RootElement.GetProperty("steps").EnumerateArray().ToDictionary(
                    step => step.GetProperty("path").EnumerateArray().Last().GetString()!);
                Assert.Equal("200 OK PHP 8.4.3", steps["Health probe"].GetProperty("summary").GetString());
                Assert.Contains("Credentials [REDACTED] [redacted]",
                    steps["Credential probe"].GetProperty("summary").GetString());
                var privateProbe = steps["Private probe"];
                if (phase == "plan")
                    Assert.Equal("Pending a prior operation.", privateProbe.GetProperty("summary").GetString());
                else
                    Assert.False(privateProbe.TryGetProperty("summary", out _));
                var longSummary = steps["Long probe"].GetProperty("summary").GetString()!;
                Assert.True(longSummary.Length <= 240);
                Assert.EndsWith("…", longSummary);
                Assert.DoesNotContain(activeSecret[..4], longSummary);
            }
            else
            {
                Assert.Contains("Credentials [REDACTED] [redacted]", display);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("plan", false)]
    [InlineData("plan", true)]
    [InlineData("apply", false)]
    [InlineData("apply", true)]
    public async Task ReconcileCliRendersComputedProbeAndScrubsSummary(string phase, bool json)
    {
        const string token = "ghp_exampletargettoken1234567890";
        var directory = Directory.CreateTempSubdirectory("gantry-reconcile-");
        try
        {
            var manifest = Path.GetFullPath(Path.Combine(directory.FullName, "gantry.solution.yaml"));
            File.WriteAllText(manifest, "name: test\nenvironments: [home.yaml]");
            File.WriteAllText(Path.Combine(directory.FullName, "home.yaml"),
                "targets: [{id: node, address: node.example.com, os: linux}]");
            var transport = new InMemoryTargetTransport();
            var host = transport.AddHost(new TargetHost("node", "node.example.com", TargetOs.Linux));
            host.WithCommandResponses("read setting", new CommandResult(0, token, ""))
                .WithCommandResponses("write setting", new CommandResult(0, "", ""));
            host.ThrowOnUnhandledCommand = true;
            using var terminal = new StringWriter();
            using var output = new StringWriter();
            string[] args = [phase, "verify", "--solution", manifest, "--env", "home"];
            if (phase == "apply")
                args = [.. args, "--yes"];

            var exit = await GantryHost.CreateBuilder(json ? [.. args, "--json"] : args)
                .AddPipeline("verify", () => PipelineBuilder.Build("verify", graph =>
                    graph.Reconcile("setting", "Update setting", graph.Compute(() => new ShellCommand("read setting")),
                        (current, _) => new ReconcilePlan<string>(true, current.StandardOutput,
                            $"Current token is {current.StandardOutput}"),
                        (_, _) => new ShellCommand("write setting"))))
                .RunAsync(ConsoleFor(terminal), output, serviceFactory: new InMemoryServiceFactory(transport));

            var display = json ? output.ToString() : terminal.ToString();
            Assert.True(exit == 0, display);
            Assert.DoesNotContain(token, display);
            if (json)
            {
                using var document = JsonDocument.Parse(display.Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1]);
                var step = Assert.Single(document.RootElement.GetProperty("steps").EnumerateArray(),
                    step => step.TryGetProperty("reconcileKind", out _));
                Assert.Equal("setting", step.GetProperty("reconcileKind").GetString());
                Assert.True(step.GetProperty("changed").GetBoolean());
                Assert.Equal("Current token is [redacted]", step.GetProperty("summary").GetString());
            }
            else
            {
                Assert.Contains("setting: Update setting", display);
                Assert.Contains("Current token is [redacted]", display);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("check", false)]
    [InlineData("check", true)]
    [InlineData("show", false)]
    [InlineData("show", true)]
    [InlineData("plan", false)]
    [InlineData("plan", true)]
    [InlineData("apply", false)]
    [InlineData("apply", true)]
    public async Task InvalidReconcileDeclarationRedactsDiagnosticPath(string phase, bool json)
    {
        const string token = "ghp_exampletargettoken1234567890";
        var directory = Directory.CreateTempSubdirectory("gantry-reconcile-invalid-");
        try
        {
            var manifest = Path.GetFullPath(Path.Combine(directory.FullName, "gantry.solution.yaml"));
            File.WriteAllText(manifest, "name: test\nenvironments: [home.yaml]");
            File.WriteAllText(Path.Combine(directory.FullName, "home.yaml"),
                "targets: [{id: node, address: node.example.com, os: linux}]");
            using var terminal = new StringWriter();
            using var output = new StringWriter();
            string[] args = [phase, "verify", "--solution", manifest, "--env", "home"];
            if (phase == "apply")
                args = [.. args, "--yes"];
            var console = ConsoleFor(terminal);
            console.Profile.Width = 96;
            var exit = await GantryHost.CreateBuilder(json ? [.. args, "--json"] : args)
                .AddPipeline("verify", () => PipelineBuilder.Build($"verify {token}", graph =>
                    graph.Reconcile("setting", $"Update {token}", new ShellCommand(" "),
                        (_, _) => new ReconcilePlan<bool>(false, false),
                        (_, _) => throw new InvalidOperationException())))
                .RunAsync(console, output,
                    serviceFactory: new InMemoryServiceFactory(new InMemoryTargetTransport()));

            var display = json ? output.ToString() : terminal.ToString();
            var normalized = string.Join(" ", display.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            Assert.NotEqual(0, exit);
            Assert.Contains("RECONCILE_PROBE", normalized);
            Assert.Contains("verify [redacted]", normalized);
            Assert.Contains("Update [redacted]", normalized);
            Assert.Contains("requires a valid Linux probe command", normalized);
            Assert.DoesNotContain(token, display);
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

    [Fact]
    public void ReconcileChangedAnswerKeepsCommentsInAndAroundRewrites()
    {
        const string yaml = """
            # top
            filtering:
              # Before rewrites
              rewrites: # Rewrites heading
                # Managed entry
                - domain: panel.home.arpa # Domain
                  answer: 192.168.1.10 # Managed address
              # After rewrites
              enabled: true
            # End
            """;
        var actual = AdGuardReconciler.Reconcile(yaml, [new("panel.home.arpa", "192.168.1.20")], []);
        Assert.Equal(yaml.Replace("192.168.1.10", "\"192.168.1.20\"", StringComparison.Ordinal), actual);
    }

    [Theory]
    [InlineData(200, 0)]
    [InlineData(302, 1)]
    public async Task PelicanPublicCheckAcceptsOnlyHttp200(int status, int expectedExitCode)
    {
        if (!OperatingSystem.IsLinux())
            return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var pipeline = PelicanUpdatePipeline.Build(publicHealthUrl: new Uri($"http://127.0.0.1:{port}/up"));
        var update = Assert.IsType<ScopeNode>(pipeline.Body[1]);
        var restore = Assert.IsType<ScopeNode>(update.Body[^1]);
        var health = Assert.IsType<ExecWriteNode>(restore.Body[^1]).Command.Linux;
        var response = Respond();
        await using var shell = TransportFileRegressionTests.StartShell(ShellKind.Sh);
        var result = await shell.ExecuteAsync(health, cancellationToken: timeout.Token);
        await response;
        Assert.Equal(expectedExitCode, result.ExitCode);

        async Task Respond()
        {
            using var connection = await listener.AcceptTcpClientAsync(timeout.Token);
            await using var stream = connection.GetStream();
            using var request = new StreamReader(stream, leaveOpen: true);
            while (await request.ReadLineAsync(timeout.Token) is { Length: > 0 })
            {
            }
            var bytes = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} Response\r\n" +
                "Location: /login\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(bytes, timeout.Token);
        }
    }

    [Fact]
    public async Task DeclaredProjectsResolveAtTheManifestAndReportMissingAndUnsupportedPaths()
    {
        var directory = Directory.CreateTempSubdirectory("gantry-project-test-");
        try
        {
            var solution = Path.Combine(directory.FullName, "gantry.solution.yaml");
            var project = Path.Combine(directory.CreateSubdirectory("projects").FullName, "Pipelines.csproj");
            File.WriteAllText(solution, "name: test\nprojects:\n  - projects/Pipelines.csproj");
            using var terminal = new StringWriter();

            var (missingExit, missing) = await RunList();
            Assert.Equal(1, missingExit);
            Assert.Contains("PROJECT_MISSING", missing);
            Assert.Contains("projects/Pipelines.csproj", missing);
            Assert.Contains("\"line\":3", missing);
            File.WriteAllText(project, "<Project />");
            var (unsupportedExit, unsupported) = await RunList();
            Assert.Equal(1, unsupportedExit);
            Assert.Contains("PROJECT_UNSUPPORTED", unsupported);
            File.WriteAllText(project, RegistryProject);
            var (validExit, valid) = await RunList();
            Assert.Equal(0, validExit);
            Assert.Contains(SharePointSessionPipeline.Name, valid);

            async Task<(int Exit, string Json)> RunList()
            {
                using var output = new StringWriter();
                var exit = await Program.RunAsync(["list", "--solution", solution, "--json"],
                    console: ConsoleFor(terminal), jsonOutput: output);
                return (exit, output.ToString());
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("os: wrong", "Target OS must be Linux or Windows", 4)]
    [InlineData("os: linux\n    os: windows", "duplicate mapping key", 5)]
    [InlineData("os: linux\n    mystery: value", "Unknown YAML field", 5)]
    [InlineData("os: linux\ninputs:\n  metricsSecret: {provider: missing, key: credentials}", "unconfigured secret provider", 6)]
    public async Task CliUsesSourceAwareYamlDiagnostics(string fragment, string expected, int line)
    {
        var directory = Directory.CreateTempSubdirectory("gantry-yaml-test-");
        try
        {
            var environment = Path.Combine(directory.FullName, "home.yaml");
            File.WriteAllText(Path.Combine(directory.FullName, "Pipelines.csproj"), RegistryProject);
            File.WriteAllText(Path.Combine(directory.FullName, "gantry.solution.yaml"),
                "name: test\nprojects: [Pipelines.csproj]\nenvironments: [home.yaml]");
            File.WriteAllText(environment, "targets:\n  - id: host\n    address: localhost\n    " + fragment);
            using var terminal = new StringWriter();
            using var output = new StringWriter();

            var exit = await Program.RunAsync(["check", "--solution", directory.FullName, "--env", "home",
                "--pipeline", MetricsServicePipeline.Name, "--json"], console: ConsoleFor(terminal), jsonOutput: output);

            Assert.Equal(1, exit);
            using var document = JsonDocument.Parse(output.ToString());
            var diagnostics = document.RootElement.GetProperty("diagnostics").EnumerateArray().ToArray();
            Assert.Contains(diagnostics, diagnostic =>
                diagnostic.GetProperty("filePath").GetString() == Path.GetFullPath(environment) &&
                diagnostic.GetProperty("message").GetString()!.Contains(expected, StringComparison.Ordinal) &&
                diagnostic.GetProperty("line").GetInt32() == line);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(AdGuardRewritesPipeline.Name, "adguard")]
    [InlineData(MetricsServicePipeline.Name, "metrics")]
    [InlineData(PelicanUpdatePipeline.Name, "pelican")]
    [InlineData(SharePointSessionPipeline.Name, "sharepoint")]
    public async Task ReferenceFactoriesUseValidatedEnvironmentInputs(string pipelineName, string kind)
    {
        var directory = Directory.CreateTempSubdirectory("gantry-input-test-");
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "Pipelines.csproj"), RegistryProject);
            File.WriteAllText(Path.Combine(directory.FullName, "gantry.solution.yaml"),
                "name: test\nprojects: [Pipelines.csproj]\nenvironments: [home.yaml]");
            File.WriteAllText(Path.Combine(directory.FullName, "home.yaml"), """
                secretProviders: [{id: vault, kind: env}]
                inputs:
                  adGuardRewrites: [{domain: test.example, answer: 10.1.2.3}]
                  metricsSecret: {provider: vault, key: changed-key}
                  metricsLinuxUrl: https://releases.example/metrics.tar.gz
                  pelicanHealthUrl: https://panel.example/ready
                  sharePointSites: [https://tenant.example/sites/new-site]
                """);
            using var output = new StringWriter();
            using var terminal = new StringWriter();
            var factory = new RecordingFactory();

            Assert.Equal(0, await Program.RunAsync(["plan", "--solution", directory.FullName, "--env", "home",
                "--pipeline", pipelineName], factory, ConsoleFor(terminal), output));
            var pipeline = Assert.IsType<Pipeline>(factory.Pipeline);
            var scope = Assert.IsType<ScopeNode>(pipeline.Body[0]);
            switch (kind)
            {
                case "adguard":
                    var branch = Assert.IsType<WhenNode>(scope.Body[^1]);
                    var transform = Assert.Single(branch.ThenBody.OfType<TransformFileNode>());
                    var rewritten = transform.Transform("filtering: {rewrites: []}"u8.ToArray(), null!);
                    Assert.Contains("test.example", Encoding.UTF8.GetString(rewritten.Span));
                    Assert.Contains("10.1.2.3", Encoding.UTF8.GetString(rewritten.Span));
                    break;
                case "metrics":
                    var artifact = Assert.IsType<ArtifactInstallNode>(scope.Body[0]);
                    Assert.Equal("https://releases.example/metrics.tar.gz", artifact.Artifact.Linux.Source.AbsoluteUri);
                    var secret = Assert.IsType<WriteSecretFileNode>(scope.Body[1]);
                    Assert.Equal("changed-key", Assert.IsType<Operand<SecretRef>.Literal>(secret.Secret).Value.Key);
                    break;
                case "pelican":
                    var update = Assert.IsType<ScopeNode>(pipeline.Body[1]);
                    var restore = Assert.IsType<ScopeNode>(update.Body[^1]);
                    var command = Assert.IsType<ExecWriteNode>(restore.Body[^1]);
                    Assert.Equal("https://panel.example/ready", command.Command.Linux.Environment!["GANTRY_PANEL_HEALTH_URL"]);
                    break;
                case "sharepoint":
                    var session = Assert.IsType<SessionNode>(Assert.Single(scope.Body));
                    var site = Assert.IsType<ExecWriteNode>(Assert.Single(session.Body));
                    Assert.Equal("https://tenant.example/sites/new-site", site.Command.Windows.Environment!["GANTRY_SPO_SITE"]);
                    break;
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private const string RegistryProject =
        "<Project><PropertyGroup><GantryPipelineRegistry>homelab</GantryPipelineRegistry></PropertyGroup></Project>";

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
            ColorSystem = ColorSystemSupport.NoColors,
            Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false },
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
        public Pipeline? Pipeline { get; private set; }

        public IGantryEngine Create(EnvironmentConfig environment, bool skipSecrets)
        {
            Environment = environment;
            SkipSecrets = skipSecrets;
            return new RecordingEngine(pipeline => Pipeline = pipeline);
        }
    }

    private sealed class RecordingEngine(Action<Pipeline> capture) : IGantryEngine
    {
        public Task<CheckResult> CheckAsync(EngineRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException();

        public Task<PlanResult> PlanAsync(
            EngineRequest request, IProgress<ExecutionEvent>? events = null, CancellationToken cancellationToken = default)
        {
            capture(request.Pipeline);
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
