using System.Text;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Xunit;

namespace Gantry.Tests;

public sealed class PipelineBuilderTests
{
    [Fact]
    public void AdGuardRewritesUsesTypedProbesAndTransformsCurrentContent()
    {
        var pipeline = PipelineBuilder.Build("AdGuardRewrites", pipeline =>
        {
            pipeline.Scope(new GroupSelector("dns"), scope =>
            {
                var config = scope.Platform.Linux("/etc/adguard/AdGuardHome.yaml");
                var service = scope.Platform.Linux(new SystemdServiceSpec("adguard"));
                var original = scope.ReadFile(config);
                var running = scope.ReadService(service);
                var shouldUpdate = scope.Compute(original, running,
                    (content, state) => content is not null && state == ServiceState.Running);

                scope.Assert(shouldUpdate, AssertionGate.Cohort, "Validate DNS hosts");
                scope.When(shouldUpdate, branch =>
                {
                    branch.ServiceAction(service, ServiceAction.Stop);
                    branch.TransformFile(config, current =>
                        Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(current!.Value.Span) + "\nrewrites: []"));
                    branch.ServiceAction(service, ServiceAction.RestoreIfStoppedByRun);
                });
            }, dispatch: new DispatchPolicy.Batch(2), maxInFlight: 1);
        });

        var scope = Assert.IsType<ScopeNode>(Assert.Single(pipeline.Body));
        Assert.Equal("Scope group 'dns'", scope.Name);
        Assert.Equal(2, Assert.IsType<DispatchPolicy.Batch>(scope.Dispatch).Size);
        Assert.Equal(1, scope.MaxInFlight);
        Assert.IsType<FailurePolicy.Stop>(scope.OnFailure);

        var file = Assert.IsType<ReadFileNode>(scope.Body[0]);
        var service = Assert.IsType<ReadServiceNode>(scope.Body[1]);
        var compute = Assert.IsType<ComputeNode<bool>>(scope.Body[2]);
        Assert.Equal([file.Output, (ValueRef)service.Output], compute.Dependencies);
        var values = new SampleValues();
        values.Set(file.Output, Encoding.UTF8.GetBytes("before"));
        values.Set(service.Output, ServiceState.Running);
        Assert.True(compute.EvaluateTyped(values));
        values.Set(compute.TypedOutput, true);

        var assert = Assert.IsType<AssertNode>(scope.Body[3]);
        Assert.Equal("Validate DNS hosts", assert.Name);
        Assert.Equal(AssertionGate.Cohort, assert.Gate);
        var when = Assert.IsType<WhenNode>(scope.Body[4]);
        Assert.True(when.Condition.Resolve(values));
        Assert.Empty(when.OtherwiseBody);
        var transform = Assert.IsType<TransformFileNode>(when.ThenBody[1]);
        var afterStop = Encoding.UTF8.GetBytes("updated after stop");
        Assert.Equal("updated after stop\nrewrites: []", Encoding.UTF8.GetString(transform.Transform(afterStop, values).Span));
        Assert.Equal(ServiceAction.RestoreIfStoppedByRun, Assert.IsType<ServiceActionNode>(when.ThenBody[2]).Action);
    }

    [Fact]
    public void PelicanUpdateKeepsNestedCohortsAndRescueStepsInOrder()
    {
        var pipeline = PipelineBuilder.Build("PelicanUpdate", pipeline =>
        {
            var rescue = StepBuilder.Rescue(scope =>
                scope.ExecWrite(new ShellCommand("php artisan up"), "Exit maintenance mode"));
            pipeline.Scope(new ExactlyOneSelector(new GroupSelector("panel")), scope =>
            {
                scope.ExecWrite(new ShellCommand("php artisan down"), "Enter maintenance mode");
                scope.Scope(new GroupSelector("wings"), wings =>
                {
                    var release = new ArtifactSpec(new Uri("https://example.com/wings"), new string('a', 64), "/opt/wings");
                    wings.ArtifactInstall(wings.Platform.Linux(release));
                }, dispatch: new DispatchPolicy.Serial());
                scope.ExecWrite(new ShellCommand("php artisan up"), "Exit maintenance mode");
            }, onFailure: rescue);
        });

        var panel = Assert.IsType<ScopeNode>(Assert.Single(pipeline.Body));
        Assert.IsType<ExactlyOneSelector>(panel.Targets);
        var wings = Assert.IsType<ScopeNode>(panel.Body[1]);
        Assert.IsType<DispatchPolicy.Serial>(wings.Dispatch);
        Assert.Equal("Install artifact /opt/wings", Assert.Single(wings.Body).Name);
        var rescue = Assert.IsType<FailurePolicy.Rescue>(panel.OnFailure);
        Assert.Equal(RescueReport.FailRun, rescue.Report);
        Assert.Equal("Exit maintenance mode", Assert.Single(rescue.Body).Name);
    }

    [Fact]
    public void MetricsServiceUsesPlatformSpecificSpecsAndChangeDependency()
    {
        var pipeline = PipelineBuilder.Build("MetricsService", pipeline => pipeline.Scope(new AllTargets(), scope =>
        {
            var path = scope.Platform.Select("/etc/metrics/token", @"C:\ProgramData\Metrics\token");
            var access = scope.Platform.Select(
                new PosixFileAccess("metrics", "metrics", UnixFileMode.UserRead),
                new NtfsFileAccess(["Metrics"], [], []));
            var service = scope.Platform.Select(
                new SystemdServiceSpec("metrics", "metrics"),
                new WindowsServiceSpec("Metrics", "LocalService", WindowsServiceStartupType.Automatic));
            var token = scope.WriteSecretFile(path, new SecretRef("vault", "metrics-token"), access);
            scope.ServiceEnsure(service, restartOnChange: [token]);
        }));

        var scope = Assert.IsType<ScopeNode>(Assert.Single(pipeline.Body));
        var secret = Assert.IsType<WriteSecretFileNode>(scope.Body[0]);
        Assert.Equal("latest", Assert.IsType<Operand<SecretRef>.Literal>(secret.Secret).Value.Version);
        Assert.IsType<NtfsFileAccess>(secret.Access.Select(TargetOs.Windows));
        var ensure = Assert.IsType<ServiceEnsureNode>(scope.Body[1]);
        Assert.IsType<SystemdServiceSpec>(ensure.Service.Select(TargetOs.Linux));
        Assert.Same(secret.Output, Assert.Single(ensure.RestartOnChange));
        Assert.Empty(ensure.ReloadOnChange);
    }

    [Fact]
    public void ServiceEnsureCapturesReloadDependenciesWithoutChangingExistingCallers()
    {
        var pipeline = PipelineBuilder.Build("reload", builder =>
        {
            var service = builder.Platform.Linux(new SystemdServiceSpec("app"));
            var binary = builder.EnsureDirectory(builder.Platform.Linux("/opt/app"));
            var config = builder.WriteFile(builder.Platform.Linux("/etc/app.conf"), "config"u8.ToArray());
            List<ValueRef<ChangeResult>> reload = [config];
            builder.ServiceEnsure(service, ServiceState.Running, [binary], "Ensure app", reloadOnChange: reload);
            reload.Clear();
            builder.ServiceEnsure(service, ServiceState.Running, [binary], "Existing call");
            builder.ServiceAction(service, ServiceAction.Reload);
        });

        var binary = Assert.IsType<EnsureDirectoryNode>(pipeline.Body[0]);
        var config = Assert.IsType<WriteFileNode>(pipeline.Body[1]);
        var ensure = Assert.IsType<ServiceEnsureNode>(pipeline.Body[2]);
        Assert.Equal("Ensure app", ensure.Name);
        Assert.Same(binary.Output, Assert.Single(ensure.RestartOnChange));
        Assert.Same(config.Output, Assert.Single(ensure.ReloadOnChange));
        var existing = Assert.IsType<ServiceEnsureNode>(pipeline.Body[3]);
        Assert.Equal("Existing call", existing.Name);
        Assert.Empty(existing.ReloadOnChange);

        var (name, service, desiredState, restartOnChange, output) = ensure;
        var positional = new ServiceEnsureNode(name, service, desiredState, restartOnChange, output);
        Assert.Equal(ensure.Name, positional.Name);
        Assert.Empty(positional.ReloadOnChange);
        Assert.Equal(ServiceAction.Reload, Assert.IsType<ServiceActionNode>(pipeline.Body[4]).Action);
    }

    [Fact]
    public void ServiceActionPreservesExistingNumericValues()
    {
        Assert.Equal(0, (int)ServiceAction.Start);
        Assert.Equal(1, (int)ServiceAction.Stop);
        Assert.Equal(2, (int)ServiceAction.Restart);
        Assert.Equal(3, (int)ServiceAction.RestoreIfStoppedByRun);
        Assert.Equal(4, (int)ServiceAction.Reload);
    }

    [Fact]
    public void SharePointSessionKeepsInitAndBodyInOneNamedNode()
    {
        var pipeline = PipelineBuilder.Build("SharePointSession", pipeline =>
            pipeline.Scope(new HostSelector("management"), scope =>
                scope.Session("sharepoint",
                    init: session => session.Exec("Import-Module Microsoft.Online.SharePoint.PowerShell", name: "Import SharePoint module"),
                    body: session => session.ReadExec(new ShellCommand("Get-SPOSite")),
                    shell: ShellKind.Pwsh)));

        var scope = Assert.IsType<ScopeNode>(Assert.Single(pipeline.Body));
        var session = Assert.IsType<SessionNode>(Assert.Single(scope.Body));
        Assert.Equal("sharepoint", session.Name);
        Assert.Equal(ShellKind.Pwsh, session.Shell);
        Assert.Equal("Import SharePoint module", Assert.IsType<ExecWriteNode>(Assert.Single(session.Init)).Name);
        Assert.Equal("Probe shell command", Assert.IsType<ReadExecNode>(Assert.Single(session.Body)).Name);
    }

    [Fact]
    public void BuildCapturesStepsAndReferencesHaveIdentity()
    {
        var builder = new PipelineBuilder("identity");
        var first = builder.Compute(() => true, "value");
        var snapshot = builder.Build();
        var second = builder.Compute(() => false, "value");
        builder.When(first, scope => scope.Assert(true), otherwise: scope => scope.Assert(false));

        Assert.Single(snapshot.Body);
        Assert.Equal(typeof(bool), first.ValueType);
        Assert.NotSame(first, second);
        Assert.DoesNotContain(typeof(ValueRef<bool>).GetMethods(),
            method => method.Name == "op_Implicit" && method.ReturnType == typeof(bool));
        var when = Assert.IsType<WhenNode>(builder.Build().Body[2]);
        Assert.IsType<AssertNode>(Assert.Single(when.OtherwiseBody));
    }

    [Fact]
    public void WriteFileAcceptsBytesAndComputedContent()
    {
        var pipeline = PipelineBuilder.Build("files", builder =>
        {
            var path = builder.Platform.Linux("/etc/config");
            var content = Encoding.UTF8.GetBytes("literal");
            builder.WriteFile(path, content);
            content[0] = 0;

            var computed = builder.Compute<ReadOnlyMemory<byte>>(() => Encoding.UTF8.GetBytes("computed"));
            builder.WriteFile(path, computed);
        });

        var literal = Assert.IsType<WriteFileNode>(pipeline.Body[0]);
        var compute = Assert.IsType<ComputeNode<ReadOnlyMemory<byte>>>(pipeline.Body[1]);
        var resolved = Assert.IsType<WriteFileNode>(pipeline.Body[2]);
        var values = new SampleValues();
        values.Set(compute.TypedOutput, compute.EvaluateTyped(values));
        Assert.Equal("literal", Encoding.UTF8.GetString(literal.Content.Resolve(values).Span));
        Assert.Equal("computed", Encoding.UTF8.GetString(resolved.Content.Resolve(values).Span));
    }

    [Fact]
    public void InvalidDispatchLimitsAreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new DispatchPolicy.Batch(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PipelineBuilder("invalid")
            .Scope(new AllTargets(), _ => { }, maxInFlight: -1));
    }

    private sealed class SampleValues : IValueReader
    {
        private readonly Dictionary<ValueRef, object?> _values = [];

        public T Read<T>(ValueRef<T> reference) => (T)_values[reference]!;

        public void Set<T>(ValueRef<T> reference, T value) => _values[reference] = value;
    }
}
