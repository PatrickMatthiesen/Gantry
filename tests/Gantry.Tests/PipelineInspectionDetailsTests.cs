using System.Text.Json;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Engine;
using Gantry.Modules.Apt;
using Gantry.Modules.Dnf;
using Gantry.Modules.Packages;
using Xunit;

namespace Gantry.Tests;

public sealed class PipelineInspectionDetailsTests
{
    [Fact]
    public void DetailsAreOptInAndListDirectAndPortablePackageDeclarations()
    {
        var pipeline = PipelineBuilder.Build("Packages", steps =>
        {
            steps.EnsureAptPackages(new Dictionary<string, string> { ["fixture-tools"] = "1.2-3" });
            steps.EnsurePackages([new PackageSpec("fixture-web", Apt: "fixture-httpd", WinGet: "Fixture.Web")]);
        });
        var target = new TargetHost("linux", "linux.example.test", TargetOs.Linux) { PackageManager = "apt" };
        var request = new EngineRequest(pipeline, new EnvironmentConfig("test") { Targets = [target] });

        var standard = PipelineInspector.Inspect(request);
        var detailed = PipelineInspector.InspectDetailed(request);

        Assert.All(standard.Tree, node => Assert.Null(node.Details));
        Assert.Equal(standard.Tree, detailed.Tree.Select(node => node with { Details = null }));
        Assert.Equal(standard.Targets.Select(node => node.Id), detailed.Targets.Select(node => node.Id));
        Assert.Equal("fixture-tools", detailed.Tree[0].Details!["packages"]);
        Assert.Equal("fixture-tools=1.2-3", detailed.Tree[0].Details!["exactVersions"]);
        Assert.Equal("present", detailed.Tree[0].Details!["state"]);
        var variants = detailed.Tree[1].Details!;
        Assert.Equal("unresolved", variants["variantSelection"]);
        Assert.Equal("apt", variants["variant1Name"]);
        Assert.Equal("fixture-httpd", variants["variant1Packages"]);
        Assert.Equal("dnf", variants["variant2Name"]);
        Assert.Equal("fixture-web", variants["variant2Packages"]);
        Assert.Equal("winget", variants["variant3Name"]);
        Assert.Equal("Fixture.Web", variants["variant3Packages"]);
    }

    [Theory]
    [InlineData("linux-apt-*", false)]
    [InlineData("linux-*", true)]
    public void ValidatedDetailsReuseSelectionsAndShowOnlyVariantsForFilteredTargets(string filter, bool mixed)
    {
        var selected = new List<string>();
        var pipeline = PipelineBuilder.Build("Packages", steps => steps.ReconcileByTarget("packages", "Select packages",
            new Dictionary<string, Action<StepBuilder>>
            {
                ["apt"] = apt => apt.EnsureAptPackages(["fixture-deb"]),
                ["dnf"] = dnf => dnf.EnsureDnfPackages(["fixture-rpm"]),
                ["other"] = other => other.EnsureAptPackages(["fixture-excluded"])
            }, target =>
            {
                selected.Add(target.Id);
                return target.PackageManager;
            }));
        var request = new EngineRequest(pipeline, new EnvironmentConfig("test")
        {
            Targets = [Target("linux-apt-1", "apt"), Target("linux-dnf", "dnf"), Target("other", "other"), Target("linux-apt-2", "apt")]
        }) { TargetFilter = filter };

        var (check, inspection) = new PipelineChecker().CheckAndInspect(request, includeDetails: true);

        Assert.True(check.Succeeded);
        Assert.NotNull(inspection);
        Assert.Equal(inspection.Targets.Select(target => target.Id), selected);
        var details = Assert.Single(inspection.Tree).Details!;
        Assert.DoesNotContain("variantSelection", details.Keys);
        Assert.DoesNotContain("fixture-excluded", details.Values);
        if (mixed)
        {
            Assert.Equal("apt", details["variant1Name"]);
            Assert.Equal("fixture-deb", details["variant1Packages"]);
            Assert.Equal("linux-apt-1, linux-apt-2", details["variant1Targets"]);
            Assert.Equal("dnf", details["variant2Name"]);
            Assert.Equal("fixture-rpm", details["variant2Packages"]);
            Assert.Equal("linux-dnf", details["variant2Targets"]);
        }
        else
        {
            Assert.Equal("apt", details["variant"]);
            Assert.Equal("fixture-deb", details["packages"]);
            Assert.Equal("linux-apt-1, linux-apt-2", details["targets"]);
            Assert.DoesNotContain("fixture-rpm", details.Values);
        }
    }

    [Fact]
    public void ValidatedDetailsKeepBothPackageVariantsWhenNumericInventoryValuesAreRedacted()
    {
        var pipeline = PipelineBuilder.Build("Packages", steps =>
        {
            steps.EnsurePackage(new PackageSpec("fixture-web", Apt: "fixture-deb", Dnf: "fixture-rpm"));
            steps.Reconcile<int>("fixture", "Custom details", steps.Platform.Linux(new ShellCommand("probe")),
                (_, _) => throw Callback(), (_, _) => throw Callback(),
                inspectionDetails: new Dictionary<string, string> { ["fixture-key-1"] = "fixture-value-2" });
        });
        var apt = Target("linux-apt", "apt") with { Variables = new Dictionary<string, object?> { ["rank"] = 1 } };
        var dnf = Target("linux-dnf", "dnf") with { Variables = new Dictionary<string, object?> { ["rank"] = 2 } };
        var request = new EngineRequest(pipeline, new EnvironmentConfig("test") { Targets = [apt, dnf] })
        {
            RedactConfigurationValues = true
        };

        var (check, inspection) = new PipelineChecker().CheckAndInspect(request, includeDetails: true);

        Assert.True(check.Succeeded);
        Assert.NotNull(inspection);
        var variants = inspection.Tree[0].Details!;
        Assert.Equal("apt", variants["variant1Name"]);
        Assert.Equal("fixture-deb", variants["variant1Packages"]);
        Assert.Equal("linux-apt", variants["variant1Targets"]);
        Assert.Equal("dnf", variants["variant2Name"]);
        Assert.Equal("fixture-rpm", variants["variant2Packages"]);
        Assert.Equal("linux-dnf", variants["variant2Targets"]);
        var custom = inspection.Tree[1].Details!;
        Assert.Equal("fixture-value-[REDACTED]", custom["fixture-key-[REDACTED]"]);
        Assert.DoesNotContain("fixture-key-1", custom.Keys);
    }

    [Fact]
    public void ValidatedDetailsShowNoVariantsForAFilteredOutScope()
    {
        var pipeline = PipelineBuilder.Build("Packages", steps =>
        {
            steps.Scope(new HostSelector("linux-apt"), scope =>
                scope.EnsurePackage(new PackageSpec("fixture-web", Apt: "fixture-deb", Dnf: "fixture-rpm")));
            steps.Scope(new HostSelector("linux-dnf"), scope => scope.Assert(true));
        });
        var request = new EngineRequest(pipeline, new EnvironmentConfig("test")
        {
            Targets = [Target("linux-apt", "apt"), Target("linux-dnf", "dnf")]
        }) { TargetFilter = "linux-dnf" };

        var (check, inspection) = new PipelineChecker().CheckAndInspect(request, includeDetails: true);

        Assert.True(check.Succeeded);
        Assert.NotNull(inspection);
        var scope = inspection.Tree[0];
        Assert.Empty(scope.TargetIds!);
        var details = Assert.Single(scope.Body!).Details!;
        Assert.Equal("none", details["variantSelection"]);
        Assert.Single(details);

        var declarations = PipelineInspector.InspectDetailed(request);
        var declared = Assert.Single(declarations.Tree[0].Body!).Details!;
        Assert.Equal("unresolved", declared["variantSelection"]);
        Assert.Equal("fixture-deb", declared["variant1Packages"]);
        Assert.Equal("fixture-rpm", declared["variant2Packages"]);
    }

    [Fact]
    public void DescribesFilePermissionsValidationAndServiceTriggersWithoutFileContent()
    {
        var pipeline = PipelineBuilder.Build("Configuration", steps =>
        {
            var path = steps.Platform.Linux("/etc/fixture.conf");
            var access = steps.Platform.Linux(new PosixFileAccess("fixture", "workers",
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead));
            var write = steps.WriteFile(path, "literal-file-payload"u8.ToArray(), access,
                name: "Publish config", validateCommand: "opaque-validator-payload %s", backup: true);
            var transform = steps.TransformFile(path, write, (_, _) => throw Callback(), access, name: "Transform config");
            steps.ServiceEnsure(steps.Platform.Linux(new SystemdServiceSpec("fixture", Enabled: true)),
                restartOnChange: [write], reloadOnChange: [transform]);
            steps.Reboot(ifChanged: [write]);
        });

        var result = PipelineInspector.InspectDetailed(Request(pipeline));
        var file = result.Tree[0].Details!;
        Assert.Equal("/etc/fixture.conf", file["path"]);
        Assert.Equal("fixture", file["owner"]);
        Assert.Equal("workers", file["group"]);
        Assert.Equal("0640", file["mode"]);
        Assert.Equal("true", file["hasValidation"]);
        Assert.Equal("true", file["backup"]);
        Assert.Equal("Publish config", result.Tree[1].Details!["dependencies"]);
        Assert.Equal("unresolved", result.Tree[1].Details!["contentSource"]);
        Assert.Equal("fixture", result.Tree[2].Details!["service"]);
        Assert.Equal("true", result.Tree[2].Details!["enabled"]);
        Assert.Equal("running", result.Tree[2].Details!["desiredState"]);
        Assert.Equal("Publish config", result.Tree[2].Details!["restartOnChange"]);
        Assert.Equal("Transform config", result.Tree[2].Details!["reloadOnChange"]);
        Assert.Equal("Publish config", result.Tree[3].Details!["ifChanged"]);
        var serialized = JsonSerializer.Serialize(result);
        Assert.DoesNotContain("literal-file-payload", serialized);
        Assert.Equal("opaque-validator-payload %s", file["validateCommand"]);
        var masked = PipelineInspector.InspectDetailed(Request(pipeline) with { RedactConfigurationValues = true });
        Assert.Equal("omitted", masked.Tree[0].Details!["validateCommand"]);
    }

    [Theory]
    [InlineData(true, "Render config")]
    [InlineData(false, "Compute config")]
    public void WriteFileDetailsShowRedactedContentProducerWithoutEvaluatingIt(bool renderBytes, string producer)
    {
        const string privateLiteral = "fixture-private-literal";
        const string payload = "fixture-generated-file-body";
        var invocations = 0;
        var pipeline = PipelineBuilder.Build("Configuration", steps =>
        {
            var name = $"{producer} {privateLiteral}";
            var content = renderBytes ? steps.RenderBytes(Produce, name) : steps.Compute(Produce, name);
            steps.WriteFile(steps.Platform.Linux("/etc/fixture.conf"), content, name: "Publish config");
        });
        var target = Target("linux", "apt") with
        {
            Variables = new Dictionary<string, object?> { ["fixturePrivate"] = privateLiteral }
        };
        var request = new EngineRequest(pipeline, new EnvironmentConfig("test") { Targets = [target] })
        {
            RedactConfigurationValues = true
        };

        var (check, inspection) = new PipelineChecker().CheckAndInspect(request, includeDetails: true);

        Assert.True(check.Succeeded);
        Assert.NotNull(inspection);
        Assert.Equal(0, invocations);
        var details = inspection.Tree[1].Details!;
        Assert.Equal("unresolved", details["contentSource"]);
        Assert.Equal($"{producer} [REDACTED]", details["dependencies"]);
        Assert.DoesNotContain("content", details.Keys);
        var serialized = JsonSerializer.Serialize(inspection);
        Assert.DoesNotContain(privateLiteral, serialized);
        Assert.DoesNotContain(payload, serialized);

        ReadOnlyMemory<byte> Produce()
        {
            invocations++;
            return System.Text.Encoding.UTF8.GetBytes(payload);
        }
    }

    [Fact]
    public void ShellDetailsShowOnlyPublicCommandsAndNeverShowEnvironmentValues()
    {
        var pipeline = PipelineBuilder.Build("Shell", steps => steps.ElevatedSession("Root", shell =>
        {
            shell.ReadExec(new ShellCommand("hostname",
                new Dictionary<string, string> { ["PRIVATE_ENV_NAME"] = "opaque environment payload" }, TimeSpan.FromSeconds(4)));
            shell.ExecWrite(new ShellCommand("systemctl restart fixture") { PreserveShellState = false });
            shell.ReadExec(new ValueRef<ShellCommand>("opaque dynamic reference name"));
            shell.ReadExec(new ShellCommand("explicitly redacted payload", Timeout: TimeSpan.FromSeconds(7)), redacted: true);
            shell.ExecWrite(new ShellCommand("secret binding payload")
            {
                SecretBindings = new Dictionary<string, SecretRef> { ["PRIVATE_SECRET_FILE"] = new("env", "opaque-secret-reference") }
            });
        }));

        var result = PipelineInspector.InspectDetailed(Request(pipeline));
        var operations = Assert.Single(result.Tree).Body!;
        Assert.Equal("read", operations[0].Details!["access"]);
        Assert.Equal("hostname", operations[0].Details!["command"]);
        Assert.Equal("4000", operations[0].Details!["timeoutMs"]);
        Assert.Equal("true", operations[0].Details!["elevated"]);
        Assert.Equal("write", operations[1].Details!["access"]);
        Assert.Equal("false", operations[1].Details!["preserveShellState"]);
        Assert.Equal("unresolved", operations[2].Details!["command"]);
        Assert.Equal("systemctl restart fixture", operations[1].Details!["command"]);
        Assert.Equal("omitted", operations[3].Details!["command"]);
        Assert.Equal("7000", operations[3].Details!["timeoutMs"]);
        Assert.Equal("omitted", operations[4].Details!["command"]);
        Assert.Equal("write", operations[4].Details!["access"]);
        Assert.Equal("true", operations[4].Details!["elevated"]);
        var request = Request(pipeline);
        var masked = PipelineInspector.InspectDetailed(request with
        {
            RedactConfigurationValues = true,
            Environment = request.Environment with
            {
                Inputs = new Dictionary<string, object?>
                {
                    ["enabled"] = false, ["timeout"] = 4000, ["label"] = "omitted", ["mode"] = "write"
                }
            }
        });
        var maskedSteps = masked.Tree[0].Body!;
        Assert.All(maskedSteps, step => Assert.Equal("omitted", step.Details!["command"]));
        Assert.Equal("4000", maskedSteps[0].Details!["timeoutMs"]);
        Assert.Equal("write", maskedSteps[1].Details!["access"]);
        Assert.Equal("false", maskedSteps[1].Details!["preserveShellState"]);
        var serialized = JsonSerializer.Serialize(result);
        Assert.DoesNotContain("payload", serialized);
        Assert.DoesNotContain("PRIVATE_", serialized);
        Assert.DoesNotContain("opaque", serialized);
    }

    [Fact]
    public void PublicCommandsAreRedactedBeforeTruncationAndSanitizedForDisplay()
    {
        const string secret = "sample-do-not-display";
        var script = "echo\n\t" + new string('x', 221) + secret + new string('y', 80);
        var pipeline = PipelineBuilder.Build("Shell", steps =>
        {
            steps.ExecWrite(new ShellCommand(script));
            steps.ExecWrite(new ShellCommand("private"), redacted: true);
            steps.TransformFile(steps.Platform.Linux("/tmp/a"), _ => throw Callback(), validateCommand: $"verify {secret} %s");
        });
        var request = Request(pipeline);
        var result = PipelineInspector.InspectDetailed(request with
        {
            Environment = request.Environment with
            {
                Inputs = new Dictionary<string, object?> { ["hidden"] = secret },
                EnvironmentSchema = new InputSchema([new InputField("hidden", InputFieldType.String) { Sensitive = true }])
            }
        });
        var command = result.Tree[0].Details!["command"];
        Assert.Equal(240, command.Length);
        Assert.StartsWith("echo x", command);
        Assert.Contains("[REDACTED]", command);
        Assert.EndsWith("…", command);
        Assert.Equal("omitted", result.Tree[1].Details!["command"]);
        Assert.Equal("verify [REDACTED] %s", result.Tree[2].Details!["validateCommand"]);
    }

    [Fact]
    public void RedactsDetailKeysAndValuesAcrossTheInventoryAndSuppressesSensitiveReconcileMetadata()
    {
        const string privateLiteral = "fixture-private-literal";
        var pipeline = PipelineBuilder.Build("Reconcile", steps =>
        {
            var details = new Dictionary<string, string> { [privateLiteral] = "visible", ["label"] = $"one {privateLiteral}" };
            AddReconcile("Public", new ShellCommand("probe"), details, redacted: false);
            AddReconcile("Redacted", new ShellCommand("probe"), new Dictionary<string, string> { ["label"] = "suppressed" }, redacted: true);
            AddReconcile("Secret binding", new ShellCommand("probe")
            {
                SecretBindings = new Dictionary<string, SecretRef> { ["SECRET_FILE"] = new("env", "fixture-secret-reference") }
            }, new Dictionary<string, string> { ["label"] = "suppressed" }, redacted: false);
            steps.Reconcile<int>("fixture", "Dynamic probe", new ValueRef<ShellCommand>("dynamic probe"),
                (_, _) => throw Callback(), (_, _) => throw Callback());

            void AddReconcile(string name, ShellCommand command, IReadOnlyDictionary<string, string> metadata, bool redacted) =>
                steps.Reconcile<int>("fixture", name, steps.Platform.Linux(command),
                    (_, _) => throw Callback(), (_, _) => throw Callback(), redacted: redacted, inspectionDetails: metadata);
        });
        var inactive = new TargetHost("inactive", "inactive.example.test", TargetOs.Linux)
        {
            Variables = new Dictionary<string, object?> { ["fixturePrivate"] = privateLiteral }
        };
        var request = Request(pipeline);
        request = request with
        {
            Environment = request.Environment with
            {
                Targets = [.. request.Environment.Targets, inactive],
                TargetSchemas = [new TargetSchemaRule(null, new InputSchema([new InputField("fixturePrivate", InputFieldType.String) { Sensitive = true }]))]
            },
            TargetFilter = "linux"
        };

        var result = PipelineInspector.InspectDetailed(request);
        Assert.Single(result.Targets);
        Assert.Equal("visible", result.Tree[0].Details!["[REDACTED]"]);
        Assert.Equal("one [REDACTED]", result.Tree[0].Details!["label"]);
        Assert.Null(result.Tree[1].Details);
        Assert.Null(result.Tree[2].Details);
        Assert.Equal("unresolved", result.Tree[3].Details!["probe"]);
        Assert.DoesNotContain(privateLiteral, JsonSerializer.Serialize(result));
    }

    [Fact]
    public void DetailedInspectionPreservesScopeSelectionWithoutResolvingVariantsOrReferences()
    {
        var pipeline = PipelineBuilder.Build("Selectors", steps =>
        {
            steps.Scope(new FixtureSelector(), scope => scope.ExecWrite(new ShellCommand("opaque")));
            steps.ReconcileByTarget("fixture", "Select variant", new Dictionary<string, Action<StepBuilder>>
            {
                ["fixture"] = variant => variant.Reconcile<int>("fixture", "Probe variant", new ShellCommand("probe"),
                    (_, _) => throw Callback(), (_, _) => throw Callback())
            }, _ => throw Callback());
            steps.When(false, branch => branch.ReadExec(new ShellCommand("probe")));
            steps.When(new ValueRef<bool>("dynamic condition"), branch => branch.ReadExec(new ShellCommand("probe")));
        });

        var request = Request(pipeline);
        var result = PipelineInspector.InspectDetailed(request);
        Assert.Equal(["linux"], result.Tree[0].TargetIds);
        Assert.Equal(PipelineInspector.Inspect(request).Tree[0].TargetIds, result.Tree[0].TargetIds);
        Assert.Equal("unresolved", result.Tree[1].Details!["variantSelection"]);
        Assert.Equal("false", result.Tree[2].Details!["condition"]);
        Assert.Equal("unresolved", result.Tree[3].Details!["condition"]);
        Assert.Throws<OperationCanceledException>(() => PipelineInspector.InspectDetailed(request, new CancellationToken(true)));
    }

    [Fact]
    public void RunAsRootSessionReportsElevatedCommandsAndNonRootRunAsDropsElevation()
    {
        var pipeline = PipelineBuilder.Build("ScopedElevation", steps =>
        {
            steps.RunAsSession("Root account", "root", root =>
            {
                root.ReadExec(new ShellCommand("id -u"), "Root probe");
                root.Session("Nested shell", _ => { }, nested => nested.ExecWrite(new ShellCommand("true"), "Nested write"));
                root.RunAsSession("App account", "appuser", app => app.ReadExec(new ShellCommand("id -un"), "App probe"));
            }, onFailure: StepBuilder.Rescue(rescue => rescue.ReadExec(new ShellCommand("id -u"), "Rescue probe")),
                init: root => root.ReadExec(new ShellCommand("id -u"), "Root init"));

            steps.RunAsSession("Drop elevation", "appuser", app =>
            {
                app.ReadExec(new ShellCommand("id -un"), "Dropped probe");
                app.RunAsSession("Re-enter root", "root", root => root.ReadExec(new ShellCommand("id -u"), "Re-entered probe"));
            });
        });

        var elevatedTarget = new TargetHost("linux", "linux.example.test", TargetOs.Linux) { Elevate = true };
        var unprivileged = PipelineInspector.InspectDetailed(Request(pipeline));
        var privileged = PipelineInspector.InspectDetailed(new EngineRequest(pipeline,
            new EnvironmentConfig("test") { Targets = [elevatedTarget] }));

        foreach (var result in new[] { unprivileged, privileged })
        {
            var rootSession = result.Tree[0];
            Assert.Equal("runAsSession", rootSession.Kind);
            Assert.Equal("root", rootSession.RunAsUser);
            Assert.Equal("true", rootSession.Init![0].Details!["elevated"]);
            Assert.Equal("true", rootSession.Body![0].Details!["elevated"]);
            Assert.Equal("true", rootSession.Body[1].Body![0].Details!["elevated"]);
            Assert.Equal("false", rootSession.Body[2].Body![0].Details!["elevated"]);
            Assert.Equal("true", rootSession.TryRescue!.Rescue[0].Details!["elevated"]);

            var droppedSession = result.Tree[1];
            Assert.Equal("false", droppedSession.Body![0].Details!["elevated"]);
            Assert.Equal("true", droppedSession.Body[1].Body![0].Details!["elevated"]);
        }
    }

    [Fact]
    public void RedactionPreservesEngineGeneratedMarkersAndFlagsWhileRedactingUserDetails()
    {
        var pipeline = PipelineBuilder.Build("RedactionMarkers", steps =>
        {
            var cond = steps.Compute(() => true, "Compute condition");
            var cmd = steps.Compute(() => new ShellCommand("probe"), "Compute command");
            var dynPath = steps.Compute(() => "/etc/dynamic.conf", "Compute path");
            steps.LocalRead(_ => ValueTask.FromResult("local"), "Local read");
            steps.When(false, branch => branch.ReadExec(new ShellCommand("true")));
            steps.When(cond, branch => branch.ReadExec(new ShellCommand("true")));
            steps.Assert(true, AssertionGate.Host);
            steps.WaitUntil(new ShellCommand("true"), _ => true, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5));
            var content = steps.RenderBytes(() => "body"u8.ToArray(), "Render body");
            var path = steps.Platform.Linux("/etc/fixture.conf");
            var access = steps.Platform.Linux(new PosixFileAccess("fixture", "workers",
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead));
            steps.WriteFile(path, content, access, backup: true, validateCommand: "verify %s");
            steps.TransformFile(path, _ => throw Callback());
            steps.DeleteFile(path);
            steps.ServiceEnsure(steps.Platform.Linux(new SystemdServiceSpec("fixture", Enabled: true)), ServiceState.Running);
            steps.ServiceAction(steps.Platform.Linux(new SystemdServiceSpec("fixture")), ServiceAction.Restart);
            steps.Reboot(timeout: TimeSpan.FromSeconds(5));
            steps.ArtifactInstall(steps.Platform.Linux(new ArtifactSpec(new Uri("https://example.test/fixture.tgz"),
                "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", "/opt/fixture", Extract: true)));
            steps.EnsureAptPackages(["fixture-deb"]);
            steps.Reconcile<int>("fixture", "Dynamic probe", cmd,
                (_, _) => throw Callback(), (_, _) => throw Callback());
            steps.Reconcile<int>("fixture", "User detail", steps.Platform.Linux(new ShellCommand("probe")),
                (_, _) => throw Callback(), (_, _) => throw Callback(),
                inspectionDetails: new Dictionary<string, string> { ["note"] = "unresolved" });
            steps.ReadFile(PlatformProfile<string>.FromValue(dynPath));
            steps.WhenOs(_ => { }, windows =>
            {
                windows.EnsureFileAccess(windows.Platform.Windows(@"C:\fixture.conf"),
                    windows.Platform.Windows(new NtfsFileAccess(["Users"], [], [], NtfsAccessMode.Exact)));
                windows.ReadService(windows.Platform.Windows(new WindowsServiceSpec("FixtureSvc", null, WindowsServiceStartupType.Automatic)));
            });
            steps.Scope(new HostSelector("other"), scope =>
                scope.EnsurePackage(new PackageSpec("fixture-web", Apt: "fixture-deb", Dnf: "fixture-rpm")));
        });

        var target = Target("linux", "apt") with
        {
            Variables = new Dictionary<string, object?>
            {
                ["marker"] = "unresolved",
                ["flagTrue"] = true,
                ["flagFalse"] = false,
                ["state"] = "absent",
                ["gate"] = "host",
                ["desired"] = "running",
                ["action"] = "restart",
                ["none"] = "none",
                ["timeout"] = 5000,
                ["mode"] = "0640",
                ["accessMode"] = "exact",
                ["startupType"] = "automatic"
            }
        };
        var request = new EngineRequest(pipeline, new EnvironmentConfig("test")
        {
            Targets = [target, Target("other", "dnf")]
        })
        {
            TargetFilter = "linux",
            RedactConfigurationValues = true
        };

        var (check, inspection) = new PipelineChecker().CheckAndInspect(request, includeDetails: true);
        Assert.True(check.Succeeded, string.Join("; ", check.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.NotNull(inspection);
        var tree = inspection.Tree;
        Assert.Equal("unresolved", tree[0].Details!["value"]);
        Assert.Equal("unresolved", tree[3].Details!["result"]);
        Assert.Equal("false", tree[4].Details!["condition"]);
        Assert.Equal("unresolved", tree[5].Details!["condition"]);
        Assert.Equal("true", tree[6].Details!["condition"]);
        Assert.Equal("host", tree[6].Details!["gate"]);
        Assert.Equal("unresolved", tree[7].Details!["predicate"]);
        Assert.Equal("unresolved", tree[9].Details!["contentSource"]);
        Assert.Equal("true", tree[9].Details!["backup"]);
        Assert.Equal("true", tree[9].Details!["hasValidation"]);
        Assert.Equal("0640", tree[9].Details!["mode"]);
        Assert.Equal("omitted", tree[9].Details!["validateCommand"]);
        Assert.Equal("unresolved", tree[10].Details!["contentSource"]);
        Assert.Equal("false", tree[10].Details!["backup"]);
        Assert.Equal("false", tree[10].Details!["hasValidation"]);
        Assert.Equal("absent", tree[11].Details!["state"]);
        Assert.Equal("true", tree[12].Details!["enabled"]);
        Assert.Equal("running", tree[12].Details!["desiredState"]);
        Assert.Equal("restart", tree[13].Details!["action"]);
        Assert.Equal("5000", tree[14].Details!["timeoutMs"]);
        Assert.Equal("true", tree[15].Details!["extract"]);
        Assert.Equal("unresolved", tree[16].Details!["apply"]);
        Assert.Equal("unresolved", tree[17].Details!["apply"]);
        Assert.Equal("unresolved", tree[17].Details!["probe"]);
        Assert.Equal("unresolved", tree[18].Details!["apply"]);
        Assert.Equal("[REDACTED]", tree[18].Details!["note"]);
        Assert.Equal("unresolved", tree[19].Details!["path"]);
        Assert.Equal("exact", tree[20].Otherwise![0].Details!["accessMode"]);
        Assert.Equal("automatic", tree[20].Otherwise![1].Details!["startupType"]);
        Assert.Equal("none", tree[21].Body![0].Details!["variantSelection"]);

        var declared = PipelineInspector.InspectDetailed(request);
        Assert.Equal("unresolved", declared.Tree[21].Body![0].Details!["variantSelection"]);
    }

    private static EngineRequest Request(Pipeline pipeline) => new(pipeline, new EnvironmentConfig("test")
    {
        Targets = [new TargetHost("linux", "linux.example.test", TargetOs.Linux)]
    });

    private static TargetHost Target(string id, string manager) => new(id, $"{id}.example.test", TargetOs.Linux)
    {
        PackageManager = manager
    };

    private static InvalidOperationException Callback() => new("Inspection invoked a callback.");

    private sealed record FixtureSelector : TargetSelector
    {
        public override IReadOnlyList<TargetHost> Resolve(IReadOnlyList<TargetHost> inventory) =>
            inventory.Where(host => host.Id == "linux").ToArray();
    }
}
