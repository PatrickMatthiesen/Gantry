using System.Diagnostics;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Engine;
using Gantry.Testing;
using Xunit;
using Xunit.Abstractions;

namespace Gantry.Tests;

[CollectionDefinition(nameof(EngineScalingTests), DisableParallelization = true)]
public sealed class EngineScalingCollection;

[Collection(nameof(EngineScalingTests))]
public sealed class EngineScalingTests(ITestOutputHelper output)
{
    private const string ConnectionLimitVariable = "GANTRY_MAX_CONNECTIONS";

    [Theory]
    [InlineData(null, null, 100)]
    [InlineData("7", null, 7)]
    [InlineData(" UNLIMITED ", null, 120)]
    [InlineData("0", null, 120)]
    [InlineData("invalid", null, 100)]
    [InlineData("unlimited", 3, 3)]
    [InlineData("2", 0, 120)]
    public async Task StartupLimitsConnectionsAcrossScopesBeforeRunningProbes(
        string? setting, int? requestLimit, int expectedPeak)
    {
        const int count = 120;
        var fixture = new Fixture(CreateTargets(count, index => index < count / 2 ? "first" : "second"));
        var pipeline = PipelineBuilder.Build("preflight", graph =>
        {
            graph.Scope(new GroupSelector("first"), scope => scope.ReadExec(new ShellCommand("probe")),
                dispatch: new DispatchPolicy.Serial());
            graph.Scope(new GroupSelector("second"), scope => scope.ReadExec(new ShellCommand("probe")),
                dispatch: new DispatchPolicy.Batch(2));
        });
        var full = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new DelayedTransport(fixture.Transport, (_, attempt, token) =>
        {
            if (attempt == expectedPeak)
                full.SetResult();
            return release.Task.WaitAsync(token);
        });
        var earlyProbes = 0;
        foreach (var host in fixture.Hosts)
        {
            host.CommandHandler = (_, _, _) =>
            {
                if (transport.Completed != count)
                    Interlocked.Increment(ref earlyProbes);
                return ValueTask.FromResult<CommandResult?>(new CommandResult(0, "", ""));
            };
        }

        var previousSetting = Environment.GetEnvironmentVariable(ConnectionLimitVariable);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Environment.SetEnvironmentVariable(ConnectionLimitVariable, setting);
        try
        {
            var plan = new GantryEngine(transport, new NoSecrets()).PlanAsync(
                fixture.Request(pipeline) with { MaxConnections = requestLimit }, cancellationToken: cancellation.Token);

            try
            {
                await full.Task.WaitAsync(cancellation.Token);
                await Task.Delay(50, cancellation.Token);
            }
            finally
            {
                release.TrySetResult();
            }

            var result = await plan;
            Assert.True(result.Succeeded, string.Join(Environment.NewLine, result.Diagnostics));
            Assert.Equal(expectedPeak, transport.Peak);
            Assert.Equal(count, transport.Attempts);
            Assert.Equal(count, result.Steps.Count);
            Assert.Equal(0, earlyProbes);
            Assert.All(fixture.Hosts, host => Assert.True(Assert.Single(host.Sessions).IsDisposed));
        }
        finally
        {
            Environment.SetEnvironmentVariable(ConnectionLimitVariable, previousSetting);
        }
    }

    [Fact]
    public async Task StartupFailuresStillPreflightLaterTargetsAndCloseOpenedSessions()
    {
        var targets = CreateTargets(4);
        targets[1] = targets[1] with { Elevate = true };
        var fixture = new Fixture(targets);
        fixture.Hosts[1].Elevated = false;
        var transport = new DelayedTransport(fixture.Transport, (target, _, _) =>
            target.Id == targets[0].Id ? Task.FromException(new IOException("Connection failed.")) : Task.CompletedTask);
        var pipeline = PipelineBuilder.Build("apply preflight", graph =>
            graph.Scope(new AllTargets(), scope => scope.WriteFile(scope.Platform.Linux("/blocked"), new byte[] { 1 })));

        var result = await new GantryEngine(transport, new NoSecrets()).ApplyAsync(
            fixture.Request(pipeline) with { MaxConnections = 1 });

        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "TARGET_CONNECTION");
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "ELEVATION_REQUIRED");
        Assert.Empty(result.Steps);
        Assert.Equal(targets.Length, transport.Attempts);
        Assert.All(fixture.Hosts, host => Assert.Empty(host.Files));
        Assert.All(fixture.Hosts.Skip(1), host => Assert.True(Assert.Single(host.Sessions).IsDisposed));
    }

    [Fact]
    public async Task CancellingStartupSkipsQueuedTargetsAndClosesOpenedSessions()
    {
        var fixture = new Fixture(CreateTargets(4));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new DelayedTransport(fixture.Transport, (_, attempt, token) =>
        {
            if (attempt == 1)
                return Task.CompletedTask;
            waiting.SetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        });

        var plan = new GantryEngine(transport, new NoSecrets()).PlanAsync(
            fixture.Request(SerialPipeline()) with { MaxConnections = 1 }, cancellationToken: cancellation.Token);
        await waiting.Task.WaitAsync(cancellation.Token);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => plan);
        Assert.Equal(2, transport.Attempts);
        Assert.True(Assert.Single(fixture.Hosts.SelectMany(host => host.Sessions)).IsDisposed);
    }

    [Fact]
    public async Task NestedBatchScopesExcludeSiblingCohortsAndBranchesButAdmitOutsideTargets()
    {
        var fixture = new Fixture(CreateTargets(4, index => index < 3 ? "rollout" : "outside"));
        var pipeline = PipelineBuilder.Build("nested dispatch", graph =>
            graph.Scope(new GroupSelector("rollout"), outer =>
            {
                var condition = outer.Compute(outer.Target(), target => target.Id != "host-1");
                outer.When(condition, then => VisitOutside(then, "then"), otherwise => VisitOutside(otherwise, "otherwise"));
            }, dispatch: new DispatchPolicy.Batch(2)));

        var result = await new GantryEngine(fixture.Transport, new NoSecrets()).PlanAsync(fixture.Request(pipeline));

        Assert.True(result.Succeeded, string.Join(Environment.NewLine, result.Diagnostics));
        Assert.Equal(["host-0", "host-2", "host-3", "host-3"],
            result.Steps.Where(step => step.Path[^1] == "then").Select(step => step.TargetId).Order());
        Assert.Equal(["host-1", "host-3"],
            result.Steps.Where(step => step.Path[^1] == "otherwise").Select(step => step.TargetId).Order());

        static void VisitOutside(StepBuilder branch, string name) =>
            branch.Scope(new GroupSelector("outside"), outside =>
                outside.Scope(new AllTargets(), inner => inner.Assert(true, name: name)));
    }

    [Fact]
    public async Task SerialDispatchAllocationsScaleWithTargetCount()
    {
        await MeasureSerialPlan(128);
        await MeasureSerialPlan(128);
        var small = await MeasureSerialPlan(1_000);
        var large = await MeasureSerialPlan(4_000);

        Assert.True(large < 6 * small, $"4,000 targets allocated {large:N0} bytes and 1,000 targets allocated {small:N0} bytes.");
    }

    private async Task<long> MeasureSerialPlan(int count)
    {
        var fixture = new Fixture(CreateTargets(count));
        var request = fixture.Request(SerialPipeline());
        var engine = new GantryEngine(fixture.Transport, new NoSecrets());
        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        var started = Stopwatch.GetTimestamp();
        var result = await engine.PlanAsync(request);
        var elapsed = Stopwatch.GetElapsedTime(started);
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;

        Assert.True(result.Succeeded, string.Join(Environment.NewLine, result.Diagnostics));
        Assert.Equal(count, result.Steps.Count);
        output.WriteLine($"{count:N0} targets, {elapsed.TotalMilliseconds:N1} ms, {allocated:N0} bytes.");
        return allocated;
    }

    private static Pipeline SerialPipeline() => PipelineBuilder.Build("serial plan", graph =>
        graph.Scope(new AllTargets(), scope => scope.Assert(true), dispatch: new DispatchPolicy.Serial()));

    private static TargetHost[] CreateTargets(int count, Func<int, string>? group = null) =>
        Enumerable.Range(0, count).Select(index =>
        {
            var id = $"host-{index}";
            return new TargetHost(id, id, TargetOs.Linux) { Groups = group is null ? [] : [group(index)] };
        }).ToArray();

    private sealed class Fixture
    {
        private readonly EnvironmentConfig _environment;

        public Fixture(TargetHost[] targets)
        {
            Hosts = targets.Select(Transport.AddHost).ToArray();
            _environment = new EnvironmentConfig("lab") { Targets = targets };
        }

        public InMemoryTargetTransport Transport { get; } = new();
        public InMemoryTarget[] Hosts { get; }
        public EngineRequest Request(Pipeline pipeline) => new(pipeline, _environment);
    }

    private sealed class DelayedTransport(
        InMemoryTargetTransport inner, Func<TargetHost, int, CancellationToken, Task> delay) : ITargetTransport
    {
        private readonly object _gate = new();
        private int _active;
        private int _completed;

        public int Attempts { get; private set; }
        public int Peak { get; private set; }
        public int Completed => Volatile.Read(ref _completed);

        public async ValueTask<ITargetSession> OpenSessionAsync(TargetHost target, CancellationToken cancellationToken = default)
        {
            int attempt;
            lock (_gate)
            {
                attempt = ++Attempts;
                Peak = Math.Max(Peak, ++_active);
            }
            try
            {
                await delay(target, attempt, cancellationToken);
                return await inner.OpenSessionAsync(target, cancellationToken);
            }
            finally
            {
                lock (_gate)
                    _active--;
                Interlocked.Increment(ref _completed);
            }
        }
    }

    private sealed class NoSecrets : ISecretResolver
    {
        public ValueTask<SecretResolveResult> ResolveAsync(SecretRef reference, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The scaling tests do not use secrets.");
    }
}
