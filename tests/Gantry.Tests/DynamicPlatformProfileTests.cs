using System.Security.Cryptography;
using System.Text;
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

public sealed class DynamicPlatformProfileTests
{
    private static readonly PosixFileAccess LinuxPrivate = new(null, null, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    private static readonly NtfsFileAccess WindowsPrivate = new([], [], ["SYSTEM"]);

    [Fact]
    public async Task MixedLinuxAndWindowsTargetsResolveDynamicProfilesAcrossOperations()
    {
        var transport = new InMemoryTargetTransport();
        var linuxTarget = new TargetHost("linux-1", "linux-1", TargetOs.Linux);
        var windowsTarget = new TargetHost("win-1", "win-1", TargetOs.Windows);
        var linuxHost = transport.AddHost(linuxTarget);
        var windowsHost = transport.AddHost(windowsTarget);

        linuxHost.Services["app-linux"] = ServiceState.Stopped;
        windowsHost.Services["app-win"] = ServiceState.Stopped;

        var linuxArtifactBytes = "linux-binary"u8.ToArray();
        var windowsArtifactBytes = "windows-binary"u8.ToArray();
        var linuxSource = new Uri("https://artifacts.example.test/linux.bin");
        var windowsSource = new Uri("https://artifacts.example.test/windows.bin");
        var linuxDigest = Convert.ToHexString(SHA256.HashData(linuxArtifactBytes));
        var windowsDigest = Convert.ToHexString(SHA256.HashData(windowsArtifactBytes));
        linuxHost.Artifacts[linuxSource] = linuxArtifactBytes;
        windowsHost.Artifacts[windowsSource] = windowsArtifactBytes;

        var secretProvider = new InMemorySecretProvider("vault", new Dictionary<string, string>
        {
            ["api-key"] = "super-secret-token"
        });
        var resolver = new CompositeSecretResolver([secretProvider]);
        var engine = new GantryEngine(transport, resolver);

        var pipeline = PipelineBuilder.Build("mixed-dynamic", graph => graph.Scope(new AllTargets(), scope =>
        {
            var serviceRef = scope.Compute(scope.Target(), target => (ServiceSpec)(target.Os == TargetOs.Linux
                ? new SystemdServiceSpec("app-linux")
                : new WindowsServiceSpec("app-win", null, WindowsServiceStartupType.Automatic)), "Select service");

            var secretPathRef = scope.Compute(scope.Target(), target => target.Os == TargetOs.Linux
                ? "/etc/app/secret.txt"
                : @"C:\app\secret.txt", "Select secret path");

            var secretAccessRef = scope.Compute(scope.Target(), target => (FileAccessSpec)(target.Os == TargetOs.Linux
                ? LinuxPrivate
                : WindowsPrivate), "Select secret access");

            var artifactRef = scope.Compute(scope.Target(), target => target.Os == TargetOs.Linux
                ? new ArtifactSpec(linuxSource, linuxDigest, "/opt/app/bin")
                : new ArtifactSpec(windowsSource, windowsDigest, @"C:\app\app.exe"), "Select artifact");

            var serviceProfile = PlatformProfile<ServiceSpec>.FromValue(serviceRef);
            var initialState = scope.ReadService(serviceProfile, "Read initial service");
            scope.Assert(scope.Compute(initialState, state => state == ServiceState.Stopped), name: "Assert initially stopped");

            scope.ServiceEnsure(serviceProfile, ServiceState.Running, name: "Ensure service running");
            scope.WaitUntil(serviceProfile, state => state == ServiceState.Running,
                TimeSpan.FromMilliseconds(5), TimeSpan.FromSeconds(1), "Wait for service running");
            scope.ServiceAction(serviceProfile, ServiceAction.Restart, "Restart service");

            scope.WriteSecretFile(
                PlatformProfile<string>.FromValue(secretPathRef),
                new SecretRef("vault", "api-key"),
                PlatformProfile<FileAccessSpec>.FromValue(secretAccessRef),
                "Write dynamic secret");

            scope.ArtifactInstall(PlatformProfile<ArtifactSpec>.FromValue(artifactRef), "Install dynamic artifact");
        }));

        var environment = new EnvironmentConfig("lab")
        {
            Targets = [linuxTarget, windowsTarget],
            SecretProviders = [new SecretProviderConfig("vault", "memory")]
        };

        var plan = await engine.PlanAsync(new EngineRequest(pipeline, environment));
        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));

        var apply = await engine.ApplyAsync(new EngineRequest(pipeline, environment));
        Assert.True(apply.Succeeded, Describe(apply.Diagnostics));

        Assert.Equal(ServiceState.Running, linuxHost.Services["app-linux"]);
        Assert.Equal(ServiceState.Running, windowsHost.Services["app-win"]);
        Assert.Equal("super-secret-token", Encoding.UTF8.GetString(linuxHost.Files["/etc/app/secret.txt"]));
        Assert.Equal("super-secret-token", Encoding.UTF8.GetString(windowsHost.Files[@"C:\app\secret.txt"]));
        Assert.Equal(linuxArtifactBytes, linuxHost.Files["/opt/app/bin"]);
        Assert.Equal(windowsArtifactBytes, windowsHost.Files[@"C:\app\app.exe"]);
    }

    [Fact]
    public async Task DeferredDynamicProfilesRecordConservativeUnknownEffectsDuringPlanAndApplyCleanly()
    {
        var transport = new InMemoryTargetTransport();
        var target = new TargetHost("linux-1", "linux-1", TargetOs.Linux);
        var host = transport.AddHost(target);
        host.Services["dyn-svc"] = ServiceState.Stopped;
        host.Files["/etc/after-check"] = "v1"u8.ToArray();

        var artifactBytes = "deferred-artifact"u8.ToArray();
        var source = new Uri("https://artifacts.example.test/deferred.bin");
        var digest = Convert.ToHexString(SHA256.HashData(artifactBytes));
        host.Artifacts[source] = artifactBytes;

        host.CommandHandler = (_, command, _) => command.Script == "prepare"
            ? ValueTask.FromResult<CommandResult?>(new CommandResult(0, "dyn-svc", ""))
            : ValueTask.FromResult<CommandResult?>(null);

        var secretProvider = new InMemorySecretProvider("vault", new Dictionary<string, string>
        {
            ["token"] = "secret-value"
        });
        var engine = new GantryEngine(transport, new CompositeSecretResolver([secretProvider]));

        var pipeline = PipelineBuilder.Build("deferred-dynamic", graph =>
        {
            var prepared = graph.ExecWrite(new ShellCommand("prepare"), "Prepare");
            var serviceRef = graph.Compute(prepared, result => (ServiceSpec)new SystemdServiceSpec(result.StandardOutput.Trim()), "Compute service");
            var secretPathRef = graph.Compute(prepared, result => $"/etc/{result.StandardOutput.Trim()}.secret", "Compute secret path");
            var secretAccessRef = graph.Compute(prepared, _ => (FileAccessSpec)LinuxPrivate, "Compute secret access");
            var artifactRef = graph.Compute(prepared, result => new ArtifactSpec(source, digest, $"/opt/{result.StandardOutput.Trim()}"), "Compute artifact");

            var serviceProfile = PlatformProfile<ServiceSpec>.FromValue(serviceRef);
            graph.ReadService(serviceProfile, "Deferred read service");
            graph.ServiceEnsure(serviceProfile, ServiceState.Running, name: "Deferred service ensure");
            graph.ServiceAction(serviceProfile, ServiceAction.Restart, "Deferred service action");
            graph.WriteSecretFile(
                PlatformProfile<string>.FromValue(secretPathRef),
                new SecretRef("vault", "token"),
                PlatformProfile<FileAccessSpec>.FromValue(secretAccessRef),
                "Deferred secret file");
            graph.ArtifactInstall(PlatformProfile<ArtifactSpec>.FromValue(artifactRef), "Deferred artifact install");
            graph.ReadFile(graph.Platform.Linux("/etc/after-check"), "Probe after deferred mutations");
        });

        var environment = new EnvironmentConfig("lab")
        {
            Targets = [target],
            SecretProviders = [new SecretProviderConfig("vault", "memory")]
        };

        var plan = await engine.PlanAsync(new EngineRequest(pipeline, environment));
        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        Assert.Equal(PlanDisposition.Deferred, Assert.Single(plan.Steps, s => s.Path[^1] == "Deferred read service").Disposition);
        Assert.Equal(PlanDisposition.Deferred, Assert.Single(plan.Steps, s => s.Path[^1] == "Deferred service ensure").Disposition);
        Assert.Equal(PlanDisposition.Deferred, Assert.Single(plan.Steps, s => s.Path[^1] == "Deferred service action").Disposition);
        Assert.Equal(PlanDisposition.Deferred, Assert.Single(plan.Steps, s => s.Path[^1] == "Deferred secret file").Disposition);
        Assert.Equal(PlanDisposition.Deferred, Assert.Single(plan.Steps, s => s.Path[^1] == "Deferred artifact install").Disposition);
        Assert.Equal(PlanDisposition.Deferred, Assert.Single(plan.Steps, s => s.Path[^1] == "Probe after deferred mutations").Disposition);

        var apply = await engine.ApplyAsync(new EngineRequest(pipeline, environment));
        Assert.True(apply.Succeeded, Describe(apply.Diagnostics));
        Assert.Equal(ServiceState.Running, host.Services["dyn-svc"]);
        Assert.Equal("secret-value", Encoding.UTF8.GetString(host.Files["/etc/dyn-svc.secret"]));
        Assert.Equal(artifactBytes, host.Files["/opt/dyn-svc"]);
    }

    [Theory]
    [InlineData(TargetOs.Linux, "read")]
    [InlineData(TargetOs.Linux, "ensure")]
    [InlineData(TargetOs.Linux, "action")]
    [InlineData(TargetOs.Linux, "wait")]
    [InlineData(TargetOs.Windows, "read")]
    [InlineData(TargetOs.Windows, "ensure")]
    [InlineData(TargetOs.Windows, "action")]
    [InlineData(TargetOs.Windows, "wait")]
    public async Task DynamicServiceOsMismatchFailsCleanlyAtRuntime(TargetOs targetOs, string operation)
    {
        var transport = new InMemoryTargetTransport();
        var target = new TargetHost("host-1", "host-1", targetOs);
        var host = transport.AddHost(target);
        host.Services["demo"] = ServiceState.Running;

        var executedCommands = 0;
        host.CommandHandler = (_, _, _) =>
        {
            executedCommands++;
            return ValueTask.FromResult<CommandResult?>(null);
        };

        var engine = new GantryEngine(transport, new CompositeSecretResolver([]));
        var pipeline = PipelineBuilder.Build("os-mismatch", graph => graph.Scope(new AllTargets(), scope =>
        {
            var wrongSpec = scope.Compute(scope.Target(), t => (ServiceSpec)(t.Os == TargetOs.Linux
                ? new WindowsServiceSpec("demo", null, WindowsServiceStartupType.Automatic)
                : new SystemdServiceSpec("demo")), "Wrong OS service");
            var profile = PlatformProfile<ServiceSpec>.FromValue(wrongSpec);

            switch (operation)
            {
                case "read":
                    scope.ReadService(profile, "Op");
                    break;
                case "ensure":
                    scope.ServiceEnsure(profile, ServiceState.Running, name: "Op");
                    break;
                case "action":
                    scope.ServiceAction(profile, ServiceAction.Start, "Op");
                    break;
                case "wait":
                    scope.WaitUntil(profile, state => state == ServiceState.Running,
                        TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(100), "Op");
                    break;
            }
        }));

        var request = new EngineRequest(pipeline, new EnvironmentConfig("lab") { Targets = [target] });
        if (operation == "wait")
        {
            // WaitUntil is deferred during plan, so mismatch is caught during apply.
            var apply = await engine.ApplyAsync(request);
            Assert.False(apply.Succeeded);
            Assert.Contains(apply.Diagnostics, d => d.Code == "STEP_FAILED");
        }
        else
        {
            var plan = await engine.PlanAsync(request);
            Assert.False(plan.Succeeded);
            Assert.Contains(plan.Diagnostics, d => d.Code == "STEP_FAILED");
        }

        Assert.Equal(0, executedCommands);
    }

    [Theory]
    [InlineData(TargetOs.Linux)]
    [InlineData(TargetOs.Windows)]
    public async Task DynamicSecretAccessOsMismatchFailsCleanlyAtRuntime(TargetOs targetOs)
    {
        var transport = new InMemoryTargetTransport();
        var target = new TargetHost("host-1", "host-1", targetOs);
        var host = transport.AddHost(target);
        var secretProvider = new InMemorySecretProvider("vault", new Dictionary<string, string> { ["k"] = "v" });
        var engine = new GantryEngine(transport, new CompositeSecretResolver([secretProvider]));

        var pipeline = PipelineBuilder.Build("secret-access-mismatch", graph => graph.Scope(new AllTargets(), scope =>
        {
            var pathRef = scope.Compute(scope.Target(), t => t.Os == TargetOs.Linux ? "/etc/s" : @"C:\s");
            var wrongAccess = scope.Compute(scope.Target(), t => (FileAccessSpec)(t.Os == TargetOs.Linux
                ? WindowsPrivate
                : LinuxPrivate));
            scope.WriteSecretFile(
                PlatformProfile<string>.FromValue(pathRef),
                new SecretRef("vault", "k"),
                PlatformProfile<FileAccessSpec>.FromValue(wrongAccess),
                "Write secret");
        }));

        var environment = new EnvironmentConfig("lab")
        {
            Targets = [target],
            SecretProviders = [new SecretProviderConfig("vault", "memory")]
        };

        var plan = await engine.PlanAsync(new EngineRequest(pipeline, environment));
        Assert.False(plan.Succeeded);
        Assert.Contains(plan.Diagnostics, d => d.Code == "STEP_FAILED");
        Assert.Empty(host.Files);
    }

    [Fact]
    public async Task ScopedIdentityRecoveryRestrictionsEnforcedForDynamicServices()
    {
        var transport = new InMemoryTargetTransport();
        var target = new TargetHost("linux-1", "linux-1", TargetOs.Linux);
        var host = transport.AddHost(target);
        host.Services["demo"] = ServiceState.Running;

        var engine = new GantryEngine(transport, new CompositeSecretResolver([]));
        var environment = new EnvironmentConfig("lab") { Targets = [target] };

        // 1. Dynamic service with User set inside ElevatedSession fails at plan time with ELEVATED_SESSION_SERVICE.
        var withUser = PipelineBuilder.Build("elevated-user", graph => graph.Scope(new AllTargets(), scope =>
        {
            var targetRef = scope.Target();
            scope.ElevatedSession("protected", elevated =>
            {
                var spec = elevated.Compute(targetRef, _ => (ServiceSpec)new SystemdServiceSpec("demo", User: "app"));
                elevated.ServiceEnsure(PlatformProfile<ServiceSpec>.FromValue(spec), ServiceState.Running, name: "Ensure");
            });
        }));

        var withUserPlan = await engine.PlanAsync(new EngineRequest(withUser, environment));
        Assert.False(withUserPlan.Succeeded);
        Assert.Contains(withUserPlan.Diagnostics, d => d.Code == "ELEVATED_SESSION_SERVICE");

        // 2. Dynamic service with WorkingDirectory set (deferred during plan) fails at apply time with ELEVATED_SESSION_SERVICE.
        var withWorkDirDeferred = PipelineBuilder.Build("elevated-workdir-deferred", graph => graph.ElevatedSession("protected", elevated =>
        {
            var prepared = elevated.ExecWrite(new ShellCommand("echo demo"), "Prepare");
            var spec = elevated.Compute(prepared, _ => (ServiceSpec)new SystemdServiceSpec("demo", WorkingDirectory: "/srv/app"));
            elevated.ServiceEnsure(PlatformProfile<ServiceSpec>.FromValue(spec), ServiceState.Running, name: "Ensure");
        }));

        var deferredPlan = await engine.PlanAsync(new EngineRequest(withWorkDirDeferred, environment));
        Assert.True(deferredPlan.Succeeded, Describe(deferredPlan.Diagnostics));
        var deferredApply = await engine.ApplyAsync(new EngineRequest(withWorkDirDeferred, environment));
        Assert.False(deferredApply.Succeeded);
        Assert.Contains(deferredApply.Diagnostics, d => d.Code == "ELEVATED_SESSION_SERVICE");

        // 3. Dynamic service with no User/WorkingDirectory and DesiredState.Running succeeds inside ElevatedSession.
        var safeDynamic = PipelineBuilder.Build("elevated-safe", graph => graph.Scope(new AllTargets(), scope =>
        {
            var targetRef = scope.Target();
            scope.ElevatedSession("protected", elevated =>
            {
                var spec = elevated.Compute(targetRef, _ => (ServiceSpec)new SystemdServiceSpec("demo"));
                elevated.ServiceEnsure(PlatformProfile<ServiceSpec>.FromValue(spec), ServiceState.Running, name: "Ensure");
            });
        }));

        var safeApply = await engine.ApplyAsync(new EngineRequest(safeDynamic, environment));
        Assert.True(safeApply.Succeeded, Describe(safeApply.Diagnostics));

        // 4. Dynamic ServiceEnsure(Stopped) and ServiceAction(Stop) are rejected statically in ElevatedSession.
        var stoppedDynamic = PipelineBuilder.Build("elevated-stop", graph => graph.Scope(new AllTargets(), scope =>
        {
            var targetRef = scope.Target();
            scope.ElevatedSession("protected", elevated =>
            {
                var spec = elevated.Compute(targetRef, _ => (ServiceSpec)new SystemdServiceSpec("demo"));
                var profile = PlatformProfile<ServiceSpec>.FromValue(spec);
                elevated.ServiceEnsure(profile, ServiceState.Stopped, name: "Ensure stopped");
                elevated.ServiceAction(profile, ServiceAction.Stop, "Stop action");
            });
        }));

        var check = await engine.CheckAsync(new EngineRequest(stoppedDynamic, environment));
        Assert.False(check.Succeeded);
        Assert.Equal(2, check.Diagnostics.Count(d => d.Code == "ELEVATED_SESSION_SERVICE"));
    }

    [Theory]
    [InlineData("ftp://artifacts.example.test/app", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "/opt/app", TargetOs.Linux, "ARTIFACT_SPEC")]
    [InlineData("file:///tmp/app", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "/opt/app", TargetOs.Linux, "ARTIFACT_SPEC")]
    [InlineData("/relative/app", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "/opt/app", TargetOs.Linux, "ARTIFACT_SPEC")]
    [InlineData("https://artifacts.example.test/app", "not-a-sha256", "/opt/app", TargetOs.Linux, "ARTIFACT_SPEC")]
    [InlineData("https://artifacts.example.test/app", "zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz", "/opt/app", TargetOs.Linux, "ARTIFACT_SPEC")]
    [InlineData("https://artifacts.example.test/app", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "   ", TargetOs.Linux, "ARTIFACT_SPEC")]
    [InlineData("https://artifacts.example.test/app", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "/", TargetOs.Linux, "ARTIFACT_DESTINATION")]
    [InlineData("https://artifacts.example.test/app", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", @"C:\", TargetOs.Windows, "ARTIFACT_DESTINATION")]
    public async Task InvalidDynamicArtifactsAreRejectedAtRuntime(string uri, string sha256, string destination, TargetOs os, string expectedCode)
    {
        var transport = new InMemoryTargetTransport();
        var target = new TargetHost("host-1", "host-1", os);
        var host = transport.AddHost(target);
        var engine = new GantryEngine(transport, new CompositeSecretResolver([]));

        var pipeline = PipelineBuilder.Build("invalid-artifact", graph => graph.Scope(new AllTargets(), scope =>
        {
            var spec = scope.Compute(scope.Target(), _ => new ArtifactSpec(
                new Uri(uri, UriKind.RelativeOrAbsolute), sha256, destination));
            scope.ArtifactInstall(PlatformProfile<ArtifactSpec>.FromValue(spec), "Install");
        }));

        var plan = await engine.PlanAsync(new EngineRequest(pipeline, new EnvironmentConfig("lab") { Targets = [target] }));
        Assert.False(plan.Succeeded);
        Assert.Contains(plan.Diagnostics, d => d.Code == expectedCode);
        Assert.Empty(host.Files);
    }

    [Fact]
    public async Task SkipSecretsWorksWithDynamicSecretPathsAndAccess()
    {
        var transport = new InMemoryTargetTransport();
        var target = new TargetHost("linux-1", "linux-1", TargetOs.Linux);
        var host = transport.AddHost(target);
        host.Files["/etc/app/secret.txt"] = "old"u8.ToArray();
        host.Files["/etc/app/unrelated.txt"] = "keep"u8.ToArray();

        var secretResolved = false;
        var resolver = new CallbackSecretResolver(_ =>
        {
            secretResolved = true;
            return ValueTask.FromResult<SecretResolveResult>(new SecretResolveResult.Ok(new SecretLease("val"u8.ToArray())));
        });
        var engine = new GantryEngine(transport, resolver, skipSecrets: true);
        var environment = new EnvironmentConfig("lab")
        {
            Targets = [target],
            SecretProviders = [new SecretProviderConfig("vault", "memory")]
        };

        // Case 1: Dynamic path is known during plan -> marks exact file provisional, unrelated file stays readable.
        var knownPathPipeline = PipelineBuilder.Build("skip-secrets-known", graph => graph.Scope(new AllTargets(), scope =>
        {
            var pathRef = scope.Compute(scope.Target(), _ => "/etc/app/secret.txt");
            var accessRef = scope.Compute(scope.Target(), _ => (FileAccessSpec)LinuxPrivate);
            scope.WriteSecretFile(
                PlatformProfile<string>.FromValue(pathRef),
                new SecretRef("vault", "key"),
                PlatformProfile<FileAccessSpec>.FromValue(accessRef),
                "Write secret");
            scope.ReadFile(scope.Platform.Linux("/etc/app/secret.txt"), "Read secret path");
            scope.ReadFile(scope.Platform.Linux("/etc/app/unrelated.txt"), "Read unrelated path");
        }));

        var knownPlan = await engine.PlanAsync(new EngineRequest(knownPathPipeline, environment));
        Assert.True(knownPlan.Succeeded, Describe(knownPlan.Diagnostics));
        Assert.False(secretResolved);
        Assert.Equal(PlanDisposition.Deferred, Assert.Single(knownPlan.Steps, s => s.Path[^1] == "Write secret").Disposition);
        Assert.Equal(PlanDisposition.Deferred, Assert.Single(knownPlan.Steps, s => s.Path[^1] == "Read secret path").Disposition);
        Assert.Equal(PlanDisposition.NoChange, Assert.Single(knownPlan.Steps, s => s.Path[^1] == "Read unrelated path").Disposition);

        // Case 2: Dynamic path is deferred during plan -> marks unknown effects without throwing.
        var deferredPathPipeline = PipelineBuilder.Build("skip-secrets-deferred", graph =>
        {
            var exec = graph.ExecWrite(new ShellCommand("echo /etc/app/secret.txt"), "Generate path");
            var pathRef = graph.Compute(exec, r => r.StandardOutput.Trim());
            var accessRef = graph.Compute(exec, _ => (FileAccessSpec)LinuxPrivate);
            graph.WriteSecretFile(
                PlatformProfile<string>.FromValue(pathRef),
                new SecretRef("vault", "key"),
                PlatformProfile<FileAccessSpec>.FromValue(accessRef),
                "Write deferred secret");
            graph.ReadFile(graph.Platform.Linux("/etc/app/unrelated.txt"), "Read after deferred secret");
        });

        var deferredPlan = await engine.PlanAsync(new EngineRequest(deferredPathPipeline, environment));
        Assert.True(deferredPlan.Succeeded, Describe(deferredPlan.Diagnostics));
        Assert.False(secretResolved);
        Assert.Equal(PlanDisposition.Deferred, Assert.Single(deferredPlan.Steps, s => s.Path[^1] == "Write deferred secret").Disposition);
        Assert.Equal(PlanDisposition.Deferred, Assert.Single(deferredPlan.Steps, s => s.Path[^1] == "Read after deferred secret").Disposition);
    }

    [Fact]
    public async Task StaticPlatformProfilesRemainCompatibleAlongsidePublicFromValueApi()
    {
        Assert.Throws<ArgumentNullException>(() => PlatformProfile<string>.FromValue(null!));

        var valueRef = new ValueRef<ServiceSpec>("svc");
        var dynamicProfile = PlatformProfile<ServiceSpec>.FromValue(valueRef);
        Assert.Same(valueRef, dynamicProfile.Reference);
        Assert.True(dynamicProfile.HasLinux);
        Assert.True(dynamicProfile.HasWindows);
        Assert.False(dynamicProfile.TrySelect(TargetOs.Linux, out _));
        Assert.False(dynamicProfile.TrySelect(TargetOs.Windows, out _));
        Assert.Throws<InvalidOperationException>(() => dynamicProfile.Select(TargetOs.Linux));

        var transport = new InMemoryTargetTransport();
        var target = new TargetHost("linux-1", "linux-1", TargetOs.Linux);
        var host = transport.AddHost(target);
        host.Services["static-svc"] = ServiceState.Stopped;

        var bytes = "static-artifact"u8.ToArray();
        var source = new Uri("https://artifacts.example.test/static.bin");
        var digest = Convert.ToHexString(SHA256.HashData(bytes));
        host.Artifacts[source] = bytes;

        var secretProvider = new InMemorySecretProvider("vault", new Dictionary<string, string> { ["k"] = "secret" });
        var engine = new GantryEngine(transport, new CompositeSecretResolver([secretProvider]));

        var pipeline = PipelineBuilder.Build("static-compat", graph =>
        {
            var svc = graph.Platform.Linux(new SystemdServiceSpec("static-svc"));
            graph.ReadService(svc, "Static read service");
            graph.ServiceEnsure(svc, ServiceState.Running, name: "Static ensure");
            graph.ServiceAction(svc, ServiceAction.Restart, "Static action");
            graph.WriteSecretFile(graph.Platform.Linux("/etc/static-secret"), new SecretRef("vault", "k"),
                graph.Platform.Linux(LinuxPrivate), "Static secret");
            graph.ArtifactInstall(graph.Platform.Linux(new ArtifactSpec(source, digest, "/opt/static-bin")), "Static artifact");
        });

        var environment = new EnvironmentConfig("lab")
        {
            Targets = [target],
            SecretProviders = [new SecretProviderConfig("vault", "memory")]
        };

        var apply = await engine.ApplyAsync(new EngineRequest(pipeline, environment));
        Assert.True(apply.Succeeded, Describe(apply.Diagnostics));
        Assert.Equal(ServiceState.Running, host.Services["static-svc"]);
        Assert.Equal("secret", Encoding.UTF8.GetString(host.Files["/etc/static-secret"]));
        Assert.Equal(bytes, host.Files["/opt/static-bin"]);
    }

    private static string Describe(IReadOnlyList<Diagnostic> diagnostics) =>
        string.Join(Environment.NewLine, diagnostics.Select(d => $"{d.Code}: {d.Message}"));

    private sealed class CallbackSecretResolver(Func<SecretRef, ValueTask<SecretResolveResult>> resolve) : ISecretResolver
    {
        public ValueTask<SecretResolveResult> ResolveAsync(SecretRef reference, CancellationToken cancellationToken = default) =>
            resolve(reference);
    }
}
