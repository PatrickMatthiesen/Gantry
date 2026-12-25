using System.Text;
using System.Text.Json;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Engine;
using Gantry.Testing;
using Gantry.Secrets;
using Xunit;

namespace Gantry.Tests;

public sealed class CoreDslParityTests
{
    private static readonly SecretProviderConfig MemoryProvider = new("vault", "memory");

    private static TargetHost LinuxTarget(string id, string[]? groups = null, IReadOnlyDictionary<string, object?>? vars = null) =>
        new(id, id, TargetOs.Linux)
        {
            Groups = groups ?? [],
            Variables = vars ?? new Dictionary<string, object?>()
        };

    private static TargetHost WindowsTarget(string id, string[]? groups = null, IReadOnlyDictionary<string, object?>? vars = null) =>
        new(id, id, TargetOs.Windows)
        {
            Groups = groups ?? [],
            Variables = vars ?? new Dictionary<string, object?>()
        };

    private static (GantryEngine Engine, InMemoryTargetTransport Transport) CreateEngine(
        IReadOnlyDictionary<SecretRef, byte[]>? secrets = null,
        bool skipSecrets = false)
    {
        var transport = new InMemoryTargetTransport();
        var resolver = secrets is null
            ? new CompositeSecretResolver([])
            : new CompositeSecretResolver([new InMemorySecretProvider("vault", secrets)]);
        return (new GantryEngine(transport, resolver, skipSecrets), transport);
    }

    // -------------------------------------------------------------------------
    // 1. Optional Scopes, TargetVarSelector, and 2-input template rendering
    // -------------------------------------------------------------------------

    [Fact]
    public async Task OptionalScopeWithZeroTargetsSkipsCleanlyWhileStrictScopeFails()
    {
        var (engine, transport) = CreateEngine();
        var host = LinuxTarget("web-1", ["web"]);
        transport.AddHost(host);

        var strictPipeline = PipelineBuilder.Build("strict", graph =>
            graph.Scope(new GroupSelector("db"), scope => scope.Assert(true)));
        var strictCheck = await engine.CheckAsync(new EngineRequest(strictPipeline, new EnvironmentConfig("test")
        {
            Targets = [host]
        }));
        Assert.False(strictCheck.Succeeded);
        Assert.Contains(strictCheck.Diagnostics, diagnostic => diagnostic.Code == "SELECTOR_EMPTY");

        var ranOptional = false;
        var optionalPipeline = PipelineBuilder.Build("optional", graph =>
        {
            graph.Scope(new GroupSelector("db"), scope =>
            {
                scope.Compute(() => { ranOptional = true; return 1; });
            }, optional: true);
            graph.Scope(new GroupSelector("web"), scope => scope.Assert(true));
        });
        var request = new EngineRequest(optionalPipeline, new EnvironmentConfig("test") { Targets = [host] });

        var check = await engine.CheckAsync(request);
        Assert.True(check.Succeeded, string.Join("\n", check.Diagnostics));

        var apply = await engine.ApplyAsync(request);
        Assert.True(apply.Succeeded, string.Join("\n", apply.Diagnostics));
        Assert.False(ranOptional);
        Assert.Single(apply.Steps);
    }

    [Fact]
    public async Task ExportScopeCannotBeOptional()
    {
        var (engine, _) = CreateEngine();
        var host = LinuxTarget("web-1", ["web"]);
        var source = new ValueRef<string>("val");
        var output = new ScopeOutput<string>("exported");
        var scope = new ScopeNode("export-scope", new GroupSelector("db"), new DispatchPolicy.All(), null,
            [new ComputeNode<string>("val", [], _ => "x")], new FailurePolicy.Stop())
        {
            Export = new SingleScopeExport<string>(source, output, redacted: false),
            Optional = true
        };
        var pipeline = new Pipeline("bad-export", [scope]);
        var check = await engine.CheckAsync(new EngineRequest(pipeline, new EnvironmentConfig("test") { Targets = [host] }));

        Assert.False(check.Succeeded);
        Assert.Contains(check.Diagnostics, diagnostic => diagnostic.Code == "SCOPE_EXPORT_OPTIONAL");
        Assert.Contains(check.Diagnostics, diagnostic => diagnostic.Code == "SCOPE_EXPORT_CARDINALITY");
    }

    [Fact]
    public void TargetVarSelectorMatchesTypedScalarsAndRejectsSecrets()
    {
        var hosts = new[]
        {
            LinuxTarget("a", ["app"], new Dictionary<string, object?> { ["role"] = "primary", ["tier"] = 1L, ["active"] = true, ["tag"] = null }),
            LinuxTarget("b", ["app"], new Dictionary<string, object?> { ["role"] = "replica", ["tier"] = 2, ["active"] = false }),
            LinuxTarget("c", ["app"], new Dictionary<string, object?> { ["role"] = "Primary", ["tier"] = double.NaN })
        };

        Assert.Equal(["a"], TargetSelector.WhereVar("role", "primary").Resolve(hosts).Select(host => host.Id));
        Assert.Equal(["a"], new TargetVarSelector("tier", 1).Resolve(hosts).Select(host => host.Id));
        Assert.Equal(["b"], new TargetVarSelector("tier", 2L).Resolve(hosts).Select(host => host.Id));
        Assert.Equal(["a"], new TargetVarSelector("active", true).Resolve(hosts).Select(host => host.Id));
        Assert.Equal(["a"], new TargetVarSelector("tag", null).Resolve(hosts).Select(host => host.Id));
        Assert.Empty(new TargetVarSelector("tier", double.NaN).Resolve(hosts));

        var combined = new IntersectSelector(new GroupSelector("app"), TargetSelector.WhereVar("role", "replica"));
        Assert.Equal(["b"], combined.Resolve(hosts).Select(host => host.Id));

        Assert.Throws<ArgumentException>(() => new TargetVarSelector("", "x"));
        Assert.Throws<ArgumentException>(() => new TargetVarSelector("secret", new SecretRef("vault", "k")));
    }

    [Fact]
    public async Task TwoInputRenderingCombinesScopeOutputWithPerTargetValuesAndRejectsSecrets()
    {
        var (engine, transport) = CreateEngine();
        var primary = LinuxTarget("primary", ["primary"], new Dictionary<string, object?> { ["port"] = 5432 });
        var worker = LinuxTarget("worker", ["workers"], new Dictionary<string, object?> { ["worker_id"] = "w-01" });
        transport.AddHost(primary);
        var workerMem = transport.AddHost(worker);

        var liquid = LiquidTemplate.Parse("leader={{ leader }} worker={{ worker }}");
        var pipeline = PipelineBuilder.Build("two-input-render", graph =>
        {
            var leaderPort = graph.ScopeOutput(new GroupSelector("primary"), scope =>
                scope.Compute(scope.TargetVar<int>("port"), port => port));
            graph.Scope(new GroupSelector("workers"), scope =>
            {
                var workerId = scope.TargetVar<string>("worker_id");
                var text = scope.RenderText(leaderPort, workerId, (port, id) => $"text:{port}:{id}");
                var bytes = scope.RenderBytes(leaderPort, workerId, (port, id) => Encoding.UTF8.GetBytes($"bytes:{port}:{id}"));
                var renderedLiquid = scope.RenderLiquid(liquid, leaderPort, workerId, (port, id) =>
                    new Dictionary<string, object?> { ["leader"] = port, ["worker"] = id });

                scope.WriteFile(scope.Platform.Linux("/etc/text.conf"), text);
                scope.WriteFile(scope.Platform.Linux("/etc/bytes.conf"), bytes);
                scope.WriteFile(scope.Platform.Linux("/etc/liquid.conf"), renderedLiquid);
            });
        });

        var result = await engine.ApplyAsync(new EngineRequest(pipeline, new EnvironmentConfig("test")
        {
            Targets = [primary, worker]
        }));

        Assert.True(result.Succeeded, string.Join("\n", result.Diagnostics));
        Assert.Equal("text:5432:w-01", Encoding.UTF8.GetString(workerMem.Files["/etc/text.conf"]));
        Assert.Equal("bytes:5432:w-01", Encoding.UTF8.GetString(workerMem.Files["/etc/bytes.conf"]));
        Assert.Equal("leader=5432 worker=w-01", Encoding.UTF8.GetString(workerMem.Files["/etc/liquid.conf"]));

        // Verify secret rejection on 2-input RenderText
        var secretPipeline = PipelineBuilder.Build("secret-render", graph =>
        {
            var first = graph.Compute(() => "ok");
            var second = graph.Compute(() => new SecretRef("vault", "api-key"));
            graph.RenderText(first, second, (_, _) => "nope");
        });
        var secretFail = await engine.ApplyAsync(new EngineRequest(secretPipeline, new EnvironmentConfig("test")
        {
            Targets = [worker]
        }));
        Assert.False(secretFail.Succeeded);
    }

    // -------------------------------------------------------------------------
    // 2. Standalone EnsureFileAccess & Additive NTFS ACLs
    // -------------------------------------------------------------------------

    [Fact]
    public async Task EnsureFileAccessUpdatesLinuxPermissionsWithoutModifyingContentAndFailsWhenMissing()
    {
        var (engine, transport) = CreateEngine();
        var host = LinuxTarget("linux-1");
        var mem = transport.AddHost(host);
        mem.Files["/etc/app.conf"] = "original-content"u8.ToArray();
        mem.Modes["/etc/app.conf"] = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        mem.Ownership["/etc/app.conf"] = ("root", "root");
        mem.Directories["/var/lib/app"] = 0;
        mem.Modes["/var/lib/app"] = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

        var fileAccess = new PosixFileAccess("app", "appgrp", UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var dirAccess = new PosixFileAccess("app", "appgrp",
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute);

        var pipeline = PipelineBuilder.Build("ensure-access", graph =>
        {
            var dynamicDir = graph.Compute(() => "/var/lib/app");
            graph.EnsureFileAccess(graph.Platform.Linux("/etc/app.conf"), graph.Platform.Linux(fileAccess), "file access");
            graph.EnsureFileAccess(dynamicDir, graph.Platform.Linux(dirAccess), "dir access");
        });
        var request = new EngineRequest(pipeline, new EnvironmentConfig("test") { Targets = [host] });

        var first = await engine.ApplyAsync(request);
        Assert.True(first.Succeeded, string.Join("\n", first.Diagnostics));
        Assert.Equal(StepOutcome.Changed, first.Steps.Single(step => step.Path.Last() == "file access").Outcome);
        Assert.Equal(StepOutcome.Changed, first.Steps.Single(step => step.Path.Last() == "dir access").Outcome);
        Assert.Equal("original-content"u8.ToArray(), mem.Files["/etc/app.conf"]);
        Assert.Equal(("app", "appgrp"), mem.Ownership["/etc/app.conf"]);
        Assert.Equal(fileAccess.Mode, mem.Modes["/etc/app.conf"]);
        Assert.Equal(dirAccess.Mode, mem.Modes["/var/lib/app"]);

        var second = await engine.ApplyAsync(request);
        Assert.True(second.Succeeded, string.Join("\n", second.Diagnostics));
        Assert.All(second.Steps.Where(step => step.Path.Last() is "file access" or "dir access"),
            step => Assert.Equal(StepOutcome.Unchanged, step.Outcome));

        // Missing file fails cleanly with FILE_MISSING
        var missingPipeline = PipelineBuilder.Build("missing-access", graph =>
            graph.EnsureFileAccess(graph.Platform.Linux("/etc/does-not-exist"), graph.Platform.Linux(fileAccess)));
        var missingResult = await engine.ApplyAsync(new EngineRequest(missingPipeline, new EnvironmentConfig("test") { Targets = [host] }));
        Assert.False(missingResult.Succeeded);
        Assert.Contains(missingResult.Diagnostics, diagnostic => diagnostic.Code == "FILE_MISSING");
    }

    [Fact]
    public async Task NtfsGrantModePreservesExistingAndDenyAcesAndIsIdempotent()
    {
        var (engine, transport) = CreateEngine();
        var host = WindowsTarget("win-1");
        var mem = transport.AddHost(host);
        mem.Files["C:\\App\\data.txt"] = "keep-me"u8.ToArray();
        mem.AccessRules["C:\\App\\data.txt"] = JsonSerializer.Serialize(new object[]
        {
            new { Identity = "BUILTIN\\ADMINISTRATORS", Rights = "FullControl", Type = "Allow" },
            new { Identity = "CONTOSO\\DENIED", Rights = "Write", Type = "Deny" }
        });

        var grantSpec = new NtfsFileAccess(Read: ["CONTOSO\\READER"], Write: [], FullControl: [], Mode: NtfsAccessMode.Grant);

        var ntfsScripts = new List<(string Op, string Script)>();
        mem.CommandHandler = (_, command, _) =>
        {
            if (command.Environment?.TryGetValue("GANTRY_ENGINE_OPERATION", out var op) == true &&
                op is "ntfs-read" or "ntfs-set")
                ntfsScripts.Add((op, command.Script));
            return ValueTask.FromResult<CommandResult?>(null);
        };

        var pipeline = PipelineBuilder.Build("ntfs-grant", graph =>
            graph.EnsureFileAccess(graph.Platform.Windows("C:\\App\\data.txt"), graph.Platform.Windows(grantSpec), "grant read"));
        var request = new EngineRequest(pipeline, new EnvironmentConfig("test") { Targets = [host] });

        var first = await engine.ApplyAsync(request);
        Assert.True(first.Succeeded, string.Join("\n", first.Diagnostics));
        Assert.Equal(StepOutcome.Changed, Assert.Single(first.Steps).Outcome);
        Assert.Equal("keep-me"u8.ToArray(), mem.Files["C:\\App\\data.txt"]);

        // Verify generated PowerShell commands do NOT strip inheritance or remove existing ACEs in Grant mode
        var checkScript = Assert.Single(ntfsScripts.Where(entry => entry.Op == "ntfs-read").Distinct()).Script;
        var setScript = Assert.Single(ntfsScripts, entry => entry.Op == "ntfs-set").Script;
        Assert.DoesNotContain("SetAccessRuleProtection", setScript, StringComparison.Ordinal);
        Assert.DoesNotContain("RemoveAccessRuleSpecific", setScript, StringComparison.Ordinal);
        Assert.Contains("AddAccessRule", setScript, StringComparison.Ordinal);
        Assert.Contains("InheritOnly", checkScript, StringComparison.Ordinal);

        var updatedRules = JsonSerializer.Deserialize<JsonElement>(mem.AccessRules["C:\\App\\data.txt"])
            .EnumerateArray().ToArray();
        Assert.Contains(updatedRules, rule =>
            rule.GetProperty("Identity").GetString() == "BUILTIN\\ADMINISTRATORS" &&
            rule.GetProperty("Rights").GetString() == "FullControl");
        Assert.Contains(updatedRules, rule =>
            rule.GetProperty("Identity").GetString() == "CONTOSO\\DENIED" &&
            rule.GetProperty("Type").GetString() == "Deny");
        Assert.Contains(updatedRules, rule =>
            rule.GetProperty("Identity").GetString() == "CONTOSO\\READER" &&
            rule.GetProperty("Rights").GetString() == "Read");

        // Second run is idempotent
        var second = await engine.ApplyAsync(request);
        Assert.True(second.Succeeded, string.Join("\n", second.Diagnostics));
        Assert.Equal(StepOutcome.Unchanged, Assert.Single(second.Steps).Outcome);

        // Granting Read to BUILTIN\ADMINISTRATORS (who already has FullControl) is already satisfied
        var alreadySatisfied = PipelineBuilder.Build("ntfs-grant-admin", graph =>
            graph.EnsureFileAccess(graph.Platform.Windows("C:\\App\\data.txt"),
                graph.Platform.Windows(new NtfsFileAccess(["BUILTIN\\ADMINISTRATORS"], [], [], NtfsAccessMode.Grant))));
        var third = await engine.ApplyAsync(new EngineRequest(alreadySatisfied, new EnvironmentConfig("test") { Targets = [host] }));
        Assert.True(third.Succeeded, string.Join("\n", third.Diagnostics));
        Assert.Equal(StepOutcome.Unchanged, Assert.Single(third.Steps).Outcome);
    }

    [Fact]
    public async Task WriteSecretFileRejectsNtfsGrantModeInCheckAndRuntime()
    {
        var secretRef = new SecretRef("vault", "db-pass");
        var (engine, transport) = CreateEngine(new Dictionary<SecretRef, byte[]> { [secretRef] = "s3cr3t"u8.ToArray() });
        var host = WindowsTarget("win-1");
        transport.AddHost(host);

        var grantAccess = new NtfsFileAccess(["SYSTEM"], [], ["ADMINISTRATORS"], NtfsAccessMode.Grant);
        var staticPipeline = PipelineBuilder.Build("static-secret-grant", graph =>
            graph.WriteSecretFile(graph.Platform.Windows("C:\\Secrets\\db.txt"), secretRef, graph.Platform.Windows(grantAccess)));
        var check = await engine.CheckAsync(new EngineRequest(staticPipeline, new EnvironmentConfig("test")
        {
            Targets = [host],
            SecretProviders = [MemoryProvider]
        }));
        Assert.False(check.Succeeded);
        Assert.Contains(check.Diagnostics, diagnostic => diagnostic.Code == "SECRET_FILE_ACCESS");

        var dynamicPipeline = PipelineBuilder.Build("dynamic-secret-grant", graph =>
        {
            var accessRef = graph.Compute<FileAccessSpec>(() => grantAccess);
            graph.WriteSecretFile(graph.Platform.Windows("C:\\Secrets\\db.txt"), secretRef, PlatformProfile<FileAccessSpec>.FromValue(accessRef));
        });
        var apply = await engine.ApplyAsync(new EngineRequest(dynamicPipeline, new EnvironmentConfig("test")
        {
            Targets = [host],
            SecretProviders = [MemoryProvider]
        }));
        Assert.False(apply.Succeeded);
        Assert.Contains(apply.Diagnostics, diagnostic => diagnostic.Code == "SECRET_FILE_ACCESS");
    }

    // -------------------------------------------------------------------------
    // 3. Safe Ephemeral Secret Delivery to Commands
    // -------------------------------------------------------------------------

    [Fact]
    public async Task CommandSecretBindingsDeliverViaEphemeralFileCleanUpAndSuppressSummaries()
    {
        var secretRef = new SecretRef("vault", "api-token");
        const string secretText = "super-secret-token-98765";
        var (engine, transport) = CreateEngine(new Dictionary<SecretRef, byte[]>
        {
            [secretRef] = Encoding.UTF8.GetBytes(secretText)
        });
        var host = LinuxTarget("linux-1");
        var mem = transport.AddHost(host);

        string? observedPath = null;
        string? observedContent = null;
        UnixFileMode? observedMode = null;
        mem.CommandHandler = (session, command, _) =>
        {
            if (command.Script == "use-secret")
            {
                Assert.NotNull(command.Environment);
                observedPath = command.Environment!["API_TOKEN_FILE"];
                Assert.DoesNotContain(secretText, observedPath, StringComparison.Ordinal);
                observedContent = Encoding.UTF8.GetString(mem.Files[observedPath]);
                observedMode = mem.Modes[observedPath];
                return ValueTask.FromResult<CommandResult?>(new CommandResult(0, $"leaked:{secretText}", ""));
            }
            return ValueTask.FromResult<CommandResult?>(null);
        };

        var pipeline = PipelineBuilder.Build("secret-exec", graph =>
        {
            var boundCommand = new ShellCommand("use-secret")
            {
                SecretBindings = new Dictionary<string, SecretRef> { ["API_TOKEN_FILE"] = secretRef }
            };
            graph.ReadExec(boundCommand, name: "probe with secret");
            graph.ExecWrite(boundCommand, name: "apply with secret");
        });
        var request = new EngineRequest(pipeline, new EnvironmentConfig("test")
        {
            Targets = [host],
            SecretProviders = [MemoryProvider]
        });

        var plan = await engine.PlanAsync(request);
        Assert.True(plan.Succeeded, string.Join("\n", plan.Diagnostics));
        // Summary must be suppressed automatically for commands with secret bindings
        Assert.Null(plan.Steps.Single(step => step.Path.Last() == "probe with secret").Summary);

        var apply = await engine.ApplyAsync(request);
        Assert.True(apply.Succeeded, string.Join("\n", apply.Diagnostics));
        Assert.NotNull(observedPath);
        Assert.Equal(secretText, observedContent);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, observedMode);
        // Ephemeral secret file must be cleaned up after execution
        Assert.False(mem.Files.ContainsKey(observedPath!));
        Assert.DoesNotContain(apply.Steps, step => step.Summary?.Contains(secretText, StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task CommandSecretBindingsCleanUpEphemeralFileOnCommandFailureAndRespectSkipSecrets()
    {
        var secretRef = new SecretRef("vault", "api-token");
        const string secretText = "fail-secret-12345";
        var (engine, transport) = CreateEngine(new Dictionary<SecretRef, byte[]>
        {
            [secretRef] = Encoding.UTF8.GetBytes(secretText)
        });
        var host = LinuxTarget("linux-1");
        var mem = transport.AddHost(host);

        string? observedPath = null;
        mem.CommandHandler = (_, command, _) =>
        {
            if (command.Script == "failing-cmd")
            {
                observedPath = command.Environment!["SECRET_PATH"];
                return ValueTask.FromResult<CommandResult?>(new CommandResult(1, "", $"boom {secretText}"));
            }
            return ValueTask.FromResult<CommandResult?>(null);
        };

        var pipeline = PipelineBuilder.Build("secret-fail", graph =>
            graph.ExecWrite(new ShellCommand("failing-cmd")
            {
                SecretBindings = new Dictionary<string, SecretRef> { ["SECRET_PATH"] = secretRef }
            }));
        var request = new EngineRequest(pipeline, new EnvironmentConfig("test")
        {
            Targets = [host],
            SecretProviders = [MemoryProvider]
        });

        var apply = await engine.ApplyAsync(request);
        Assert.False(apply.Succeeded);
        Assert.NotNull(observedPath);
        Assert.False(mem.Files.ContainsKey(observedPath!));
        Assert.DoesNotContain(apply.Diagnostics, diagnostic => diagnostic.Message.Contains(secretText, StringComparison.Ordinal));

        // --skip-secrets defers during plan without resolving secrets
        var (skipEngine, skipTransport) = CreateEngine(skipSecrets: true);
        skipTransport.AddHost(host);
        var skippedPlan = await skipEngine.PlanAsync(request);
        Assert.True(skippedPlan.Succeeded, string.Join("\n", skippedPlan.Diagnostics));
        Assert.Equal(PlanDisposition.Deferred, Assert.Single(skippedPlan.Steps).Disposition);
    }

    [Fact]
    public async Task CheckerValidatesSecretBindingEnvironmentNamesAndCollisions()
    {
        var (engine, _) = CreateEngine();
        var host = LinuxTarget("linux-1");

        var pipeline = PipelineBuilder.Build("bad-bindings", graph =>
        {
            graph.ExecWrite(new ShellCommand("echo hi", new Dictionary<string, string> { ["TOKEN"] = "plain" })
            {
                SecretBindings = new Dictionary<string, SecretRef>
                {
                    ["TOKEN"] = new SecretRef("vault", "k"),
                    ["BAD-NAME"] = new SecretRef("missing-provider", "k")
                }
            });
        });

        var check = await engine.CheckAsync(new EngineRequest(pipeline, new EnvironmentConfig("test")
        {
            Targets = [host],
            SecretProviders = [MemoryProvider]
        }));
        Assert.False(check.Succeeded);
        Assert.Equal(2, check.Diagnostics.Count(diagnostic => diagnostic.Code == "SECRET_BINDING_ENV"));
        Assert.Contains(check.Diagnostics, diagnostic => diagnostic.Code == "SECRET_PROVIDER");
    }

    [Fact]
    public async Task ReconcileSecretBindingsStageCleanUpAndSuppressSummaries()
    {
        var secretRef = new SecretRef("vault", "reconcile-secret");
        const string secretText = "reconcile-top-secret-42";
        var (engine, transport) = CreateEngine(new Dictionary<SecretRef, byte[]>
        {
            [secretRef] = Encoding.UTF8.GetBytes(secretText)
        });
        var host = LinuxTarget("linux-1");
        var mem = transport.AddHost(host);

        var observedPaths = new List<string>();
        mem.CommandHandler = (_, command, _) =>
        {
            if (command.Script is "probe-secret" or "apply-secret")
            {
                var filePath = command.Environment!["SECRET_FILE"];
                observedPaths.Add(filePath);
                Assert.Equal(secretText, Encoding.UTF8.GetString(mem.Files[filePath]));
                return ValueTask.FromResult<CommandResult?>(new CommandResult(0, $"ok {secretText}", ""));
            }
            return ValueTask.FromResult<CommandResult?>(null);
        };

        var pipeline = PipelineBuilder.Build("reconcile-secret", graph =>
        {
            var binding = new Dictionary<string, SecretRef> { ["SECRET_FILE"] = secretRef };
            graph.Reconcile(
                "custom",
                "reconcile with secret",
                new ShellCommand("probe-secret") { SecretBindings = binding },
                (_, _) => new ReconcilePlan<bool>(true, true, $"would apply {secretText}"),
                (_, _) => new ShellCommand("apply-secret") { SecretBindings = binding });
        });

        var result = await engine.ApplyAsync(new EngineRequest(pipeline, new EnvironmentConfig("test")
        {
            Targets = [host],
            SecretProviders = [MemoryProvider]
        }));

        Assert.True(result.Succeeded, string.Join("\n", result.Diagnostics));
        Assert.Equal(3, observedPaths.Count); // plan probe + apply probe + apply command
        Assert.All(observedPaths, path => Assert.False(mem.Files.ContainsKey(path)));
        Assert.All(result.Steps, step => Assert.Null(step.Summary));
    }

    [Fact]
    public async Task DynamicSecretCommandInControllerPipelineSuppressesSummaries()
    {
        var secretRef = new SecretRef("vault", "dyn-secret");
        const string secretText = "dynamic-secret-99";
        var (engine, transport) = CreateEngine(new Dictionary<SecretRef, byte[]>
        {
            [secretRef] = Encoding.UTF8.GetBytes(secretText)
        });
        var host = LinuxTarget("linux-1");
        var mem = transport.AddHost(host);
        mem.CommandHandler = (_, command, _) => command.Script == "dyn-probe"
            ? ValueTask.FromResult<CommandResult?>(new CommandResult(0, "derived-output", ""))
            : ValueTask.FromResult<CommandResult?>(null);

        var pipeline = PipelineBuilder.Build("dyn-secret-controller", graph =>
        {
            var exported = graph.ScopeOutput(new AllTargets(), s =>
            {
                var cmd = s.Compute(() => new ShellCommand("dyn-probe")
                {
                    SecretBindings = new Dictionary<string, SecretRef> { ["SECRET_FILE"] = secretRef }
                });
                var res = s.ReadExec(cmd);
                return s.Compute(res, r => r.StandardOutput);
            });
            graph.Scope(new AllTargets(), s =>
            {
                var rendered = s.RenderText(exported, value => $"value={value}\n");
                s.WriteFile(s.Platform.Linux("/etc/derived.conf"), rendered);
            });
        });

        var result = await engine.PlanAsync(new EngineRequest(pipeline, new EnvironmentConfig("test")
        {
            Targets = [host],
            SecretProviders = [MemoryProvider]
        }));

        Assert.True(result.Succeeded, string.Join("\n", result.Diagnostics));
        Assert.All(result.Steps, step => Assert.Null(step.Diff));
    }

    [Fact]
    public async Task DynamicWaitUntilWithSecretBindingsRedactsExitCodeInSummary()
    {
        var secretRef = new SecretRef("vault", "wait-secret");
        var (engine, transport) = CreateEngine(new Dictionary<SecretRef, byte[]>
        {
            [secretRef] = Encoding.UTF8.GetBytes("wait-secret-val")
        });
        var host = LinuxTarget("linux-1");
        var mem = transport.AddHost(host);
        mem.CommandHandler = (_, command, _) => command.Script == "dyn-wait"
            ? ValueTask.FromResult<CommandResult?>(new CommandResult(7, "nope", ""))
            : ValueTask.FromResult<CommandResult?>(null);

        var pipeline = PipelineBuilder.Build("dyn-wait-secret", graph =>
        {
            var cmd = graph.Compute(() => new ShellCommand("dyn-wait")
            {
                SecretBindings = new Dictionary<string, SecretRef> { ["SECRET_FILE"] = secretRef }
            });
            graph.WaitUntil(cmd, r => r.ExitCode == 7, TimeSpan.FromMilliseconds(10), TimeSpan.FromSeconds(1), "wait dyn");
        });

        var result = await engine.ApplyAsync(new EngineRequest(pipeline, new EnvironmentConfig("test")
        {
            Targets = [host],
            SecretProviders = [MemoryProvider]
        }));

        Assert.True(result.Succeeded, string.Join("\n", result.Diagnostics));
        var step = Assert.Single(result.Steps, s => s.Path.Contains("wait dyn"));
        Assert.Contains("Command result redacted.", step.Summary);
        Assert.DoesNotContain("Exit code 7", step.Summary);
    }

    [Fact]
    public async Task WaitUntilTimeoutCancelsSlowSecretResolution()
    {
        var secretRef = new SecretRef("vault", "slow-secret");
        var transport = new InMemoryTargetTransport();
        var host = LinuxTarget("linux-1");
        transport.AddHost(host);
        var provider = new SlowSecretProvider("vault");
        var engine = new GantryEngine(transport, new CompositeSecretResolver([provider]));

        var pipeline = PipelineBuilder.Build("wait-slow-secret", graph =>
        {
            var cmd = new ShellCommand("probe")
            {
                SecretBindings = new Dictionary<string, SecretRef> { ["SECRET_FILE"] = secretRef }
            };
            graph.WaitUntil(cmd, r => r.ExitCode == 0, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(80), "wait slow");
        });

        var result = await engine.ApplyAsync(new EngineRequest(pipeline, new EnvironmentConfig("test")
        {
            Targets = [host],
            SecretProviders = [MemoryProvider]
        }));

        Assert.False(result.Succeeded);
        Assert.True(provider.ObservedCancellation);
        Assert.Contains(result.Diagnostics, d => d.Code == "WAIT_UNTIL_TIMEOUT");
    }

    [Fact]
    public async Task SecretCleanupFailureIsReportedEvenWhenCommandFails()
    {
        var secretRef = new SecretRef("vault", "cleanup-secret");
        var innerTransport = new InMemoryTargetTransport();
        var host = LinuxTarget("linux-1");
        var mem = innerTransport.AddHost(host);
        mem.CommandHandler = (_, command, _) => command.Script == "failing-cmd"
            ? ValueTask.FromResult<CommandResult?>(new CommandResult(1, "", "boom"))
            : ValueTask.FromResult<CommandResult?>(null);
        var transport = new FailingStageDeleteTransport(innerTransport);
        var engine = new GantryEngine(transport, new CompositeSecretResolver([
            new InMemorySecretProvider("vault", new Dictionary<SecretRef, byte[]>
            {
                [secretRef] = Encoding.UTF8.GetBytes("cleanup-secret-val")
            })
        ]));

        var pipeline = PipelineBuilder.Build("cleanup-on-fail", graph =>
        {
            graph.ExecWrite(new ShellCommand("failing-cmd")
            {
                SecretBindings = new Dictionary<string, SecretRef> { ["SECRET_FILE"] = secretRef }
            }, "run failing");
        });

        var result = await engine.ApplyAsync(new EngineRequest(pipeline, new EnvironmentConfig("test")
        {
            Targets = [host],
            SecretProviders = [MemoryProvider]
        }));

        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, d => d.Code == "EXEC_WRITE_FAILED");
        Assert.Contains(result.Diagnostics, d => d.Code == "STAGE_CLEANUP");
    }

    [Fact]
    public async Task WriteFileAndTransformFileRejectNtfsGrantModeStaticallyAndAtRuntime()
    {
        var (engine, transport) = CreateEngine();
        var host = WindowsTarget("win-1");
        transport.AddHost(host);
        var grant = new NtfsFileAccess(["CONTOSO\\READER"], [], [], NtfsAccessMode.Grant);

        var staticPipeline = PipelineBuilder.Build("static-grant-write", graph =>
        {
            graph.WriteFile(graph.Platform.Windows(@"C:\app\a.txt"), "hello"u8.ToArray(), graph.Platform.Windows(grant));
            graph.TransformFile(graph.Platform.Windows(@"C:\app\b.txt"), _ => "hello"u8.ToArray(), graph.Platform.Windows(grant));
        });

        var check = new PipelineChecker().Check(new EngineRequest(staticPipeline, new EnvironmentConfig("test") { Targets = [host] }));
        Assert.False(check.Succeeded);
        Assert.Equal(2, check.Diagnostics.Count(d => d.Code == "FILE_ACCESS"));

        var dynamicPipeline = PipelineBuilder.Build("dynamic-grant-write", graph =>
        {
            var dynamicAccess = graph.Compute<FileAccessSpec>(() => grant);
            graph.WriteFile(graph.Platform.Windows(@"C:\app\a.txt"), "hello"u8.ToArray(), PlatformProfile<FileAccessSpec>.FromValue(dynamicAccess));
        });

        var plan = await engine.PlanAsync(new EngineRequest(dynamicPipeline, new EnvironmentConfig("test") { Targets = [host] }));
        Assert.False(plan.Succeeded);
        Assert.Contains(plan.Diagnostics, d => d.Code == "FILE_ACCESS");
    }

    private sealed class SlowSecretProvider(string id) : ISecretProvider
    {
        public string Id { get; } = id;
        public bool ObservedCancellation { get; private set; }

        public async ValueTask<SecretResolveResult> ResolveAsync(string key, string version, CancellationToken cancellationToken = default)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
                return new SecretResolveResult.Ok(new SecretLease("late"u8.ToArray()));
            }
            catch (OperationCanceledException)
            {
                ObservedCancellation = true;
                throw;
            }
        }
    }

    private sealed class FailingStageDeleteTransport(InMemoryTargetTransport inner) : ITargetTransport
    {
        public async ValueTask<ITargetSession> OpenSessionAsync(TargetHost target, CancellationToken cancellationToken = default) =>
            new FailingStageDeleteSession(await inner.OpenSessionAsync(target, cancellationToken));

        private sealed class FailingStageDeleteSession(ITargetSession inner) : ITargetSession
        {
            public TargetHost Target => inner.Target;
            public ValueTask<bool> CheckElevationAsync(CancellationToken cancellationToken = default) => inner.CheckElevationAsync(cancellationToken);
            public ValueTask<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken = default) => inner.ExecuteAsync(command, cancellationToken);
            public ValueTask<ReadOnlyMemory<byte>?> ReadFileAsync(string path, CancellationToken cancellationToken = default) => inner.ReadFileAsync(path, cancellationToken);
            public ValueTask<ZeroingBuffer?> ReadSecretFileAsync(string path, CancellationToken cancellationToken = default) => inner.ReadSecretFileAsync(path, cancellationToken);
            public ValueTask<string> GetFileStagePathAsync(string destination, Guid token, CancellationToken cancellationToken = default) => inner.GetFileStagePathAsync(destination, token, cancellationToken);
            public ValueTask StageFileAsync(string stagedPath, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default) => inner.StageFileAsync(stagedPath, content, cancellationToken);
            public ValueTask<CommandResult> ValidateStagedFileAsync(string stagedPath, string validateCommand, CancellationToken cancellationToken = default) => inner.ValidateStagedFileAsync(stagedPath, validateCommand, cancellationToken);
            public ValueTask<bool> PublishStagedFileAsync(string stagedPath, string destinationPath, FileRevision? expected, bool preserveStagedAccess = false, CancellationToken cancellationToken = default, bool backup = false) => inner.PublishStagedFileAsync(stagedPath, destinationPath, expected, preserveStagedAccess, cancellationToken, backup);
            public ValueTask DeleteStagedFileAsync(string stagedPath, CancellationToken cancellationToken = default) => throw new IOException("simulated cleanup failure");
            public ValueTask WriteFileAsync(string path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default) => inner.WriteFileAsync(path, content, cancellationToken);
            public ValueTask AtomicReplaceAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default) => inner.AtomicReplaceAsync(sourcePath, destinationPath, cancellationToken);
            public ValueTask<bool> DeleteFileAsync(string path, bool apply, CancellationToken cancellationToken = default) => inner.DeleteFileAsync(path, apply, cancellationToken);
            public ValueTask<RemoteFileStat?> StatAsync(string path, CancellationToken cancellationToken = default) => inner.StatAsync(path, cancellationToken);
            public ValueTask ChmodAsync(string path, UnixFileMode mode, CancellationToken cancellationToken = default) => inner.ChmodAsync(path, mode, cancellationToken);
            public ValueTask<bool> EnsureDirectoryAsync(string path, bool apply, CancellationToken cancellationToken = default, FileAccessSpec? access = null) => inner.EnsureDirectoryAsync(path, apply, cancellationToken, access);
            public ValueTask<bool> EnsureSymlinkAsync(string path, string target, bool apply, CancellationToken cancellationToken = default, bool allowMissingParent = false) => inner.EnsureSymlinkAsync(path, target, apply, cancellationToken, allowMissingParent);
            public ValueTask<ITargetSession> RebootAsync(TimeSpan timeout, CancellationToken cancellationToken = default) => inner.RebootAsync(timeout, cancellationToken);
            public ValueTask<ITargetSession> OpenChildSessionAsync(string name, ShellKind? shell, CancellationToken cancellationToken = default) => inner.OpenChildSessionAsync(name, shell, cancellationToken);
            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }

    private sealed class InMemorySecretProvider(string id, IReadOnlyDictionary<SecretRef, byte[]> values) : ISecretProvider
    {
        public string Id { get; } = id;

        public ValueTask<SecretResolveResult> ResolveAsync(string key, string version, CancellationToken cancellationToken = default)
        {
            var reference = new SecretRef(Id, key, version);
            if (!values.TryGetValue(reference, out var bytes))
                return ValueTask.FromResult<SecretResolveResult>(new SecretResolveResult.Failure(
                    SecretFailureKind.NotFound, "SECRET_NOT_FOUND", "The test secret is missing."));
            return ValueTask.FromResult<SecretResolveResult>(new SecretResolveResult.Ok(new SecretLease(bytes.ToArray())));
        }
    }
}
