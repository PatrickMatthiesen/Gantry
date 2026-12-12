using System.Runtime.InteropServices;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Engine;
using Gantry.Engine.Testing;
using Gantry.Secrets;
using Xunit;

namespace Gantry.Tests;

public sealed class HostFactsTests
{
    [Fact]
    public async Task CheckAndInspectionStayOfflineAndUntakenBranchesDoNotProbe()
    {
        var fixture = new Fixture(TargetOs.Linux);
        var host = Assert.Single(fixture.Hosts);
        var request = fixture.Request(scope =>
        {
            _ = scope.Facts;
            scope.When(false, then =>
            {
                then.Facts.Architecture();
                then.Facts.TotalMemory();
            });
        });

        var check = await fixture.Engine.CheckAsync(request);
        Assert.True(check.Succeeded, Describe(check.Diagnostics));
        var condition = Assert.Single(Assert.Single(PipelineInspector.Inspect(request).Tree).Body!);
        var node = Assert.Single(condition.Then!);
        Assert.Equal("readHostFacts", node.Kind);
        Assert.Equal([HostFactKind.Architecture, HostFactKind.TotalMemory], node.Facts);
        Assert.Empty(host.Sessions);

        var plan = await fixture.Engine.PlanAsync(request);
        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        Assert.Empty(plan.Steps);
        Assert.Equal(0, host.UnhandledCommandCount);
    }

    [Fact]
    public async Task GroupsTypedFactsPerTargetAndRepeatsTheProbePerPhase()
    {
        var fixture = new Fixture(TargetOs.Linux, TargetOs.Windows);
        var linux = fixture.Hosts[0];
        var windows = fixture.Hosts[1];
        var linuxProbes = Respond(linux, "Architecture\taarch64\nTotalMemory\t2097152\nDistribution\t\"debian\"\nOsVersion\t'13'\n");
        var windowsProbes = Respond(windows, "Architecture\tAMD64\r\nTotalMemory\t4194304\r\nOsVersion\t10.0.20348\r\n");
        var request = fixture.Request(scope =>
        {
            var architecture = scope.Facts.Architecture();
            var memory = scope.Facts.TotalMemory();
            var distribution = scope.Facts.Distribution();
            var version = scope.Facts.OsVersion();
            var target = scope.Target();
            scope.Assert(scope.Compute(target, architecture,
                (host, value) => value == (host.Os == TargetOs.Linux ? Architecture.Arm64 : Architecture.X64)));
            scope.Assert(scope.Compute(target, memory,
                (host, value) => value == (host.Os == TargetOs.Linux ? 2L << 30 : 4L << 30)));
            scope.Assert(scope.Compute(target, distribution,
                (host, value) => value == (host.Os == TargetOs.Linux ? "debian" : null)));
            scope.Assert(scope.Compute(target, version,
                (host, value) => value == (host.Os == TargetOs.Linux ? "13" : "10.0.20348")));
        });

        var apply = await fixture.Engine.ApplyAsync(request);

        Assert.True(apply.Succeeded, Describe(apply.Diagnostics));
        Assert.DoesNotContain(apply.Steps, step => step.Outcome == StepOutcome.Changed);
        Assert.Equal(2, linuxProbes.Count);
        Assert.Equal(2, windowsProbes.Count);
        Assert.All(linuxProbes, probe =>
        {
            Assert.DoesNotContain('\r', probe.Script);
            Assert.Contains("uname -m", probe.Script);
            Assert.Contains("/proc/meminfo", probe.Script);
            Assert.Contains("/usr/lib/os-release", probe.Script);
        });
        Assert.All(windowsProbes, probe =>
        {
            Assert.Contains("PROCESSOR_ARCHITEW6432", probe.Script);
            Assert.Contains("-Property TotalVisibleMemorySize,Version", probe.Script);
            Assert.DoesNotContain("Distribution", probe.Script);
        });
    }

    [Fact]
    public async Task ReusesCachedFactsAcrossScopesAndSessionsAndOnlyProbesMissingFacts()
    {
        var fixture = new Fixture(TargetOs.Linux);
        var host = Assert.Single(fixture.Hosts);
        var probes = new List<string>();
        host.CommandHandler = (session, command, _) =>
        {
            Assert.Null(session.Name);
            probes.Add(command.Script);
            return Result(probes.Count == 1 ? "Architecture\tx86_64\n" : "TotalMemory\t1024\n");
        };
        var request = fixture.Request(scope =>
        {
            scope.Facts.Architecture();
            scope.Session("Child", _ => { }, child => child.When(true, then =>
            {
                var architecture = then.Facts.Architecture();
                var memory = then.Facts.TotalMemory();
                then.Assert(then.Compute(architecture, memory,
                    (arch, bytes) => arch == Architecture.X64 && bytes == 1048576));
            }));
            scope.Scope(new AllTargets(), nested =>
            {
                var memory = nested.Facts.TotalMemory();
                nested.Assert(nested.Compute(memory, bytes => bytes == 1048576));
            });
        });

        var plan = await fixture.Engine.PlanAsync(request);

        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        Assert.Equal(2, probes.Count);
        Assert.Contains("uname -m", probes[0]);
        Assert.DoesNotContain("/proc/meminfo", probes[0]);
        Assert.Contains("/proc/meminfo", probes[1]);
        Assert.DoesNotContain("uname -m", probes[1]);
        Assert.All(probes, probe => Assert.DoesNotContain("os-release", probe));
    }

    [Theory]
    [InlineData(TargetOs.Linux)]
    [InlineData(TargetOs.Windows)]
    public async Task UnavailableDistributionIsCachedAsNull(TargetOs os)
    {
        var fixture = new Fixture(os);
        var probes = Respond(Assert.Single(fixture.Hosts), "Distribution\t\n");
        var request = fixture.Request(scope =>
        {
            var first = scope.Facts.Distribution();
            scope.Assert(scope.Compute(first, value => value == null));
            var second = scope.Facts.Distribution();
            scope.Assert(scope.Compute(second, value => value == null));
        });

        var plan = await fixture.Engine.PlanAsync(request);

        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        if (os == TargetOs.Linux)
            Assert.Single(probes);
        else
            Assert.Empty(probes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyAnActualRebootInvalidatesTheCache(bool reboot)
    {
        var fixture = new Fixture(TargetOs.Linux);
        var host = Assert.Single(fixture.Hosts);
        var originalBoot = host.BootIdentity;
        var observedBoots = new List<Guid>();
        host.CommandHandler = (session, _, _) =>
        {
            observedBoots.Add(session.BootIdentity);
            return Result(session.BootIdentity == originalBoot ? "OsVersion\t12\n" : "OsVersion\t13\n");
        };
        var request = fixture.Request(scope =>
        {
            var before = scope.Facts.OsVersion();
            scope.Assert(scope.Compute(before, version => version == "12"));
            scope.When(true, then => then.Reboot(ifChanged: reboot ? null : []));
            var after = scope.Facts.OsVersion();
            scope.Assert(scope.Compute(after, version => version == (reboot ? "13" : "12")), name: "Check version after reboot");
        });

        var plan = await fixture.Engine.PlanAsync(request);
        Assert.True(plan.Succeeded, Describe(plan.Diagnostics));
        Assert.Equal(reboot ? PlanDisposition.Deferred : PlanDisposition.NoChange,
            Assert.Single(plan.Steps, step => step.Path[^1] == "Check version after reboot").Disposition);
        Assert.Equal([originalBoot], observedBoots);
        Assert.Equal(originalBoot, host.BootIdentity);

        observedBoots.Clear();
        var apply = await fixture.Engine.ApplyAsync(request);
        Assert.True(apply.Succeeded, Describe(apply.Diagnostics));
        if (reboot)
        {
            Assert.NotEqual(originalBoot, host.BootIdentity);
            Assert.Equal([originalBoot, originalBoot, host.BootIdentity], observedBoots);
        }
        else
        {
            Assert.Equal([originalBoot, originalBoot], observedBoots);
        }
    }

    [Theory]
    [InlineData(1, "", "HOST_FACT_PROBE")]
    [InlineData(0, "", "HOST_FACT_OUTPUT")]
    [InlineData(0, "Architecture\tunsupported-architecture\nTotalMemory\t1\n", "HOST_FACT_OUTPUT")]
    [InlineData(0, "Architecture\tx86_64\nTotalMemory\t9007199254740992\n", "HOST_FACT_OUTPUT")]
    [InlineData(0, "Architecture\tx86_64\nArchitecture\tx86_64\nTotalMemory\t1\n", "HOST_FACT_OUTPUT")]
    public async Task InvalidProbesFailWithoutReportingRawOutput(int exitCode, string output, string code)
    {
        var fixture = new Fixture(TargetOs.Linux);
        Assert.Single(fixture.Hosts).CommandHandler = (_, _, _) =>
            Result(output, exitCode, "raw error details");
        var request = fixture.Request(scope =>
        {
            scope.Facts.Architecture();
            scope.Facts.TotalMemory();
        });

        var plan = await fixture.Engine.PlanAsync(request);

        Assert.False(plan.Succeeded);
        var diagnostic = Assert.Single(plan.Diagnostics, item => item.Code == code);
        Assert.DoesNotContain("raw error details", diagnostic.Message);
        Assert.DoesNotContain("unsupported-architecture", diagnostic.Message);
    }

    [Fact]
    public async Task CheckerRejectsMismatchedFactOutputType()
    {
        var fixture = new Fixture(TargetOs.Linux);
        var request = new EngineRequest(new Pipeline("bad fact",
            [new ReadHostFactsNode("Wrong output", [new(HostFactKind.Architecture, new ValueRef<string>("wrong"))])]),
            new EnvironmentConfig("test") { Targets = [Assert.Single(fixture.Hosts).Target] });

        var check = await fixture.Engine.CheckAsync(request);

        Assert.False(check.Succeeded);
        Assert.Contains(check.Diagnostics, diagnostic => diagnostic.Code == "HOST_FACT_OUTPUT");
    }

    private static List<ShellCommand> Respond(InMemoryTarget host, string output)
    {
        var probes = new List<ShellCommand>();
        host.CommandHandler = (_, command, _) =>
        {
            Assert.Equal("host-facts", command.Environment?.GetValueOrDefault("GANTRY_ENGINE_OPERATION"));
            probes.Add(command);
            return Result(output);
        };
        return probes;
    }

    private static ValueTask<CommandResult?> Result(string output, int exitCode = 0, string error = "") =>
        ValueTask.FromResult<CommandResult?>(new CommandResult(exitCode, output, error));

    private static string Describe(IEnumerable<Diagnostic> diagnostics) =>
        string.Join(Environment.NewLine, diagnostics.Select(diagnostic => diagnostic.Message));

    private sealed class Fixture
    {
        public Fixture(params TargetOs[] operatingSystems)
        {
            var transport = new InMemoryTargetTransport();
            Hosts = operatingSystems.Select((os, index) =>
                transport.AddHost(new TargetHost($"target-{index}", $"target-{index}", os) { Elevate = false })).ToArray();
            foreach (var host in Hosts)
                host.ThrowOnUnhandledCommand = true;
            Engine = new GantryEngine(transport, new CompositeSecretResolver([]));
        }

        public InMemoryTarget[] Hosts { get; }
        public GantryEngine Engine { get; }

        public EngineRequest Request(Action<ScopeBuilder> build) =>
            new(PipelineBuilder.Build("host-facts", pipeline => pipeline.Scope(new AllTargets(), build)),
                new EnvironmentConfig("test") { Targets = Hosts.Select(host => host.Target).ToArray() });
    }
}
