using System.Diagnostics;
using System.Runtime.Versioning;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Modules.Dnf;
using Gantry.Testing;
using Xunit;

namespace Gantry.Tests;

public sealed class DnfPackageTests
{
    private const string Name = "Ensure packages";
    private const string Before = "gantry-dnf-before\n";
    private const string After = "gantry-dnf-after\n";

    [Fact]
    public async Task InstallReportsChangeAndSecondApplyIsUnchanged()
    {
        var pipeline = PipelineBuilder.Build("DNF", graph =>
        {
            var packages = graph.EnsureDnfPackages(["curl", "jq", "curl"], name: Name);
            graph.ServiceEnsure(graph.Platform.Linux(new SystemdServiceSpec("agent")),
                restartOnChange: [packages], name: "Restart agent");
        });
        var before = Output(Before + Installed("curl", "0:1-1"));
        var after = Output(Before + Installed("curl", "0:1-1") + Installed("jq", "0:2-1", "noarch"));
        var fixture = Fixture(pipeline, before, before, before, after);
        var apply = ApplyScript(pipeline, before);
        Assert.DoesNotContain('\r', apply);
        var target = fixture.Target("node")
            .WithCommandResponse(apply, Output(before.StandardOutput + After + after.StandardOutput[Before.Length..]))
            .WithService("agent", ServiceState.Running);

        var plan = await fixture.PlanAsync(pipeline);
        plan.AssertSucceeded().AssertReconcile("node", Name, "dnf", true);
        Assert.Equal("DNF packages requiring Present: jq.", plan.Steps.Single(step => step.Summary?.StartsWith("DNF") == true).Summary);
        Assert.Equal(Probe(pipeline), Assert.Single(target.Commands).Script);

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded()
            .AssertChanged("node", Name).AssertChanged("node", "Restart agent");
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded()
            .AssertStep("node", Name, StepOutcome.Unchanged)
            .AssertStep("node", "Restart agent", StepOutcome.Unchanged);
        target.AssertCommandInvoked(apply, 1);
    }

    [Theory]
    [InlineData(DnfPackageState.Present, "installed", false)]
    [InlineData(DnfPackageState.Present, "", true)]
    [InlineData(DnfPackageState.Absent, "installed", true)]
    [InlineData(DnfPackageState.Absent, "", false)]
    [InlineData(DnfPackageState.Latest, "installed", false)]
    [InlineData(DnfPackageState.Latest, "upgrade", true)]
    [InlineData(DnfPackageState.Latest, "", true)]
    public async Task PlanPredictsPackageStateFromTheProbe(DnfPackageState state, string record, bool changed)
    {
        var pipeline = PipelineBuilder.Build("DNF", graph => graph.EnsureDnfPackage("jq", state, name: Name));
        var rows = record == "" ? "" : Installed("jq", "0:2.1-1");
        if (record == "upgrade")
            rows += "upgrade\tjq\t1:1.9-2\tx86_64\n";
        var fixture = Fixture(pipeline, Output(Before + rows));
        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, "dnf", changed);
        Assert.Equal(Probe(pipeline), Assert.Single(fixture.Target("node").Commands).Script);
    }

    [Theory]
    [InlineData("001:2.0~rc1^git-3.fc42", "1:2.0~rc1^git-3.fc42", false)]
    [InlineData("2.0-3.fc42", "0:2.0-3.fc42", false)]
    [InlineData("2.0-3.fc42", "1:2.0-3.fc42", true)]
    public async Task ExactPinsCompareEpochVersionAndRelease(string request, string installed, bool changed)
    {
        var pipeline = PipelineBuilder.Build("DNF", graph =>
            graph.EnsureDnfPackage("jq", version: request, name: Name));
        var fixture = Fixture(pipeline, Output(Before + Installed("jq", installed)));

        (await fixture.PlanAsync(pipeline)).AssertSucceeded().AssertReconcile("node", Name, "dnf", changed);
    }

    [Fact]
    public async Task FailedProbeDoesNotRunATransaction()
    {
        var pipeline = PipelineBuilder.Build("DNF", graph =>
            graph.EnsureDnfPackage("jq", DnfPackageState.Latest, name: Name));
        var fixture = Fixture(pipeline, new CommandResult(1, Before, "Cached repository metadata is unavailable."));
        var apply = await fixture.ApplyAsync(pipeline);

        Assert.False(apply.Succeeded);
        var probe = Assert.Single(fixture.Target("node").Commands).Script;
        Assert.DoesNotContain('\r', probe);
        Assert.Equal(Probe(pipeline), probe);
    }

    [Theory]
    [InlineData("installed\tjq\tbroken\tx86_64\n")]
    [InlineData("installed\tsome-provider\t0:1-1\tx86_64\n")]
    [InlineData("unexpected output\n")]
    public async Task InvalidSnapshotFailsPlan(string result)
    {
        var pipeline = PipelineBuilder.Build("DNF", graph => graph.EnsureDnfPackage("jq", name: Name));
        var fixture = Fixture(pipeline, Output(Before + result));

        Assert.False((await fixture.PlanAsync(pipeline)).Succeeded);
    }

    [Theory]
    [InlineData(0, "")]
    [InlineData(1, "Error running transaction.")]
    public async Task FailedOrNonconvergingTransactionFailsApply(int exitCode, string error)
    {
        var pipeline = PipelineBuilder.Build("DNF", graph => graph.EnsureDnfPackage("jq", name: Name));
        var before = Output(Before);
        var fixture = Fixture(pipeline, before);
        fixture.Target("node").WithCommandResponse(ApplyScript(pipeline, before),
            new CommandResult(exitCode, Before + After, error));

        var result = await fixture.ApplyAsync(pipeline);

        Assert.False(result.Succeeded);
        Assert.Equal(StepOutcome.Failed, Assert.Single(result.Steps).Outcome);
        if (exitCode != 0)
            Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "RECONCILE_APPLY_FAILED");
    }

    [Fact]
    public async Task LatestApplyWithNoRpmChangesReportsUnchanged()
    {
        var pipeline = PipelineBuilder.Build("DNF", graph =>
            graph.EnsureDnfPackage("jq", DnfPackageState.Latest, name: Name));
        var installed = Installed("jq", "0:1-1");
        var before = Output(Before + installed + "upgrade\tjq\t0:2-1\tx86_64\n");
        var fixture = Fixture(pipeline, before);
        fixture.Target("node").WithCommandResponse(ApplyScript(pipeline, before),
            Output(Before + installed + After + installed));

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded().AssertStep("node", Name, StepOutcome.Unchanged);
    }

    [Fact]
    public async Task WindowsHasNoDnfProbe()
    {
        var pipeline = PipelineBuilder.Build("DNF", graph => graph.EnsureDnfPackage("jq"));
        var fixture = new PipelineFixture().WithTarget(new TargetHost("windows", "windows", TargetOs.Windows));

        var plan = await fixture.PlanAsync(pipeline);

        Assert.False(plan.Succeeded);
        Assert.Contains(plan.Diagnostics, diagnostic => diagnostic.Code == "PLATFORM_MISSING");
        Assert.Empty(fixture.Target("windows").Commands);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("-y")]
    [InlineData("curl*")]
    [InlineData("curl\njq")]
    [InlineData("https://example.net/pkg.rpm")]
    [InlineData("/tmp/pkg.rpm")]
    [InlineData("@Development Tools")]
    [InlineData("name;exit")]
    [InlineData("gpg-pubkey")]
    public void RejectsInputsOtherThanLiteralRpmNames(string? package)
    {
        var builder = new PipelineBuilder("DNF");
        Assert.Throws<ArgumentException>(() => builder.EnsureDnfPackage(package!));
        Assert.Throws<ArgumentException>(() => builder.EnsureDnfPackages(["jq", package!]));
        Assert.Empty(builder.Build().Body);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1.2")]
    [InlineData("1.2-")]
    [InlineData("1.2-3*")]
    [InlineData("2:1.2-3-4")]
    [InlineData("4294967296:1.2-3")]
    [InlineData("1.2-3'")]
    public void RejectsInvalidExactVersions(string version)
    {
        var builder = new PipelineBuilder("DNF");
        Assert.Throws<ArgumentException>(() => builder.EnsureDnfPackage("jq", version: version));
        Assert.Throws<ArgumentException>(() => builder.EnsureDnfPackages(new Dictionary<string, string> { ["jq"] = version }));
        Assert.Empty(builder.Build().Body);
    }

    [Fact]
    public void RejectsEmptyRequestsAndIncompatibleStates()
    {
        var builder = new PipelineBuilder("DNF");
        Assert.Throws<ArgumentException>(() => builder.EnsureDnfPackages(Array.Empty<string>()));
        Assert.Throws<ArgumentException>(() => builder.EnsureDnfPackages(new Dictionary<string, string>()));
        Assert.Throws<ArgumentException>(() => builder.EnsureDnfPackage("jq", DnfPackageState.Latest, version: "2-1"));
        Assert.Throws<ArgumentException>(() => builder.EnsureDnfPackage("jq", DnfPackageState.Absent, version: "2-1"));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.EnsureDnfPackage("jq", (DnfPackageState)99));
        Assert.Empty(builder.Build().Body);
    }

    [Fact]
    public async Task ShellLatestUsesCacheForPlanAndResolvesVersionsInOneTransaction()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var shell = new PackageShell(
            inventory: "jq\t(none)\t1\t1\tx86_64\nagent\t2\t3\t1\tx86_64\n",
            available: "libc++.tools\t0\t4\t1\tnoarch\nplugin-2-1\t0\t5\t1\tx86_64\n",
            upgrades: "jq\t1\t2\t3\tx86_64\nother-jq-provider\t0\t3\t1\tx86_64\n",
            after: "jq\t1\t3\t1\tx86_64\nagent\t2\t3\t1\tx86_64\nlibc++.tools\t0\t4\t1\tnoarch\nplugin-2-1\t0\t5\t1\tx86_64\n");
        var pipeline = PipelineBuilder.Build("DNF", graph =>
            graph.EnsureDnfPackages(["jq", "libc++.tools", "plugin-2-1", "agent"], DnfPackageState.Latest));

        var probe = await shell.RunAsync(Probe(pipeline));
        Assert.Equal(0, probe.ExitCode);
        Assert.Contains("upgrade\tjq\t1:2-3\tx86_64", probe.StandardOutput);
        Assert.DoesNotContain("other-jq-provider", probe.StandardOutput);
        Assert.Contains("--cacheonly repoquery", Assert.Single(shell.Commands));
        Assert.Contains("--whatprovides=jq,libc++.tools,plugin-2-1,agent", Assert.Single(shell.Commands));
        Assert.Contains("%{arch}\\n", Assert.Single(shell.Commands));
        Assert.True(Node(pipeline).Evaluate(probe, null!).Changed);

        var applied = await shell.RunAsync(ApplyScript(pipeline, probe));
        Assert.True(applied.ExitCode == 0, applied.StandardError);
        Assert.Equal(5, shell.Commands.Length);
        Assert.Equal("-y --best --setopt=obsoletes=False --setopt=multilib_policy=best install " +
            "jq.x86_64 libc++.tools.noarch plugin[-]2[-]1.x86_64", shell.Commands[3]);
        Assert.Contains("--cacheonly repoquery", shell.Commands[4]);
        Assert.True(Node(pipeline).Result!(applied).Changed);
        Assert.False(Node(pipeline).Evaluate(await shell.RunAsync(Probe(pipeline)), null!).Changed);
    }

    [Fact]
    public async Task ShellKeepsExactPinsTogetherAndPrefersNativeRpm()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var shell = new PackageShell(
            inventory: "jq\t0\t3\t1\tx86_64\nagent\t(none)\t1\t2\tnoarch\n",
            available: "jq\t0\t2\t3\tnoarch\njq\t0\t2\t3\tx86_64\njq\t1\t2\t3\tx86_64\n",
            after: "jq\t(none)\t2\t3\tx86_64\nagent\t(none)\t1\t2\tnoarch\n");
        var pipeline = PipelineBuilder.Build("DNF", graph =>
            graph.EnsureDnfPackages(new Dictionary<string, string> { ["jq"] = "2-3", ["agent"] = "0:1-2" }));

        var probe = await shell.RunAsync(Probe(pipeline));
        Assert.True(probe.ExitCode == 0, probe.StandardError);
        Assert.Empty(shell.Commands);

        var applied = await shell.RunAsync(ApplyScript(pipeline, probe));
        Assert.True(applied.ExitCode == 0, applied.StandardError);
        Assert.DoesNotContain("--latest-limit", shell.Commands[0]);
        Assert.Contains(" install jq-0:2-3.x86_64 agent-0:1-2.noarch", shell.Commands[1]);
        Assert.True(Node(pipeline).Result!(applied).Changed);
    }

    [Fact]
    public async Task ShellRemovesExactInstalledIdentitiesAcrossArchitectures()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var shell = new PackageShell(
            inventory: "libfoo\t(none)\t1\t2\tx86_64\nlibfoo\t1\t1\t2\ti686\nlibfoo-doc\t0\t1\t2\tnoarch\n",
            after: "libfoo-doc\t0\t1\t2\tnoarch\n");
        var pipeline = PipelineBuilder.Build("DNF", graph =>
            graph.EnsureDnfPackages(["libfoo", "missing"], DnfPackageState.Absent));

        var probe = await shell.RunAsync(Probe(pipeline));
        var applied = await shell.RunAsync(ApplyScript(pipeline, probe));

        Assert.True(applied.ExitCode == 0, applied.StandardError);
        Assert.Equal("-y --setopt=clean_requirements_on_remove=False remove libfoo-0:1-2.x86_64 libfoo-1:1-2.i686", Assert.Single(shell.Commands));
        Assert.True(Node(pipeline).Result!(applied).Changed);
    }

    [Theory]
    [InlineData(DnfPackageState.Present, "other-provider\t0\t2\t1\tx86_64\n")]
    [InlineData(DnfPackageState.Present, "jq\t0\t2\t1\ti686\n")]
    [InlineData(DnfPackageState.Present, "jq\t0\t2\t1\tx86_64\nother\n")]
    [InlineData(DnfPackageState.Latest, "jq-2-1.x86_64\t0\t3\t1\tx86_64\njq\t0\t2\t1\tx86_64\n")]
    public async Task ShellRejectsUnavailableOrMalformedConcretePackageBeforeInstallingAny(DnfPackageState state, string rows)
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var shell = new PackageShell(available: "curl\t0\t1\t1\tx86_64\n" + rows);
        var package = state == DnfPackageState.Latest ? "jq-2-1" : "jq";
        var pipeline = PipelineBuilder.Build("DNF", graph => graph.EnsureDnfPackages(["curl", package], state));

        var probe = await shell.RunAsync(Probe(pipeline));
        var applied = await shell.RunAsync(ApplyScript(pipeline, probe));

        Assert.NotEqual(0, applied.ExitCode);
        Assert.Equal(state == DnfPackageState.Latest ? 3 : 1, shell.Commands.Length);
        Assert.All(shell.Commands, command => Assert.Contains("repoquery", command));
        Assert.NotEmpty(applied.StandardError);
    }

    [Fact]
    public async Task ShellReportsMissingCacheDuringLatestPlan()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var shell = new PackageShell(repositoryFailure: true);
        var pipeline = PipelineBuilder.Build("DNF", graph =>
            graph.EnsureDnfPackage("jq", DnfPackageState.Latest));
        var probe = await shell.RunAsync(Probe(pipeline));

        Assert.Equal(1, probe.ExitCode);
        Assert.Contains("Cached repository metadata is unavailable.", probe.StandardError);
        Assert.Contains("--cacheonly repoquery", Assert.Single(shell.Commands));
        var error = Assert.Throws<InvalidOperationException>(() => Node(pipeline).Evaluate(probe, null!));
        Assert.Contains("Cached repository metadata is unavailable.", error.Message);
    }

    private static ReconcileNode Node(Pipeline pipeline) => Assert.Single(pipeline.Body.OfType<ReconcileNode>());

    private static string Probe(Pipeline pipeline)
    {
        var node = Node(pipeline);
        Assert.Equal("dnf", node.Kind);
        Assert.False(node.Probe.HasWindows);
        Assert.NotNull(node.Probe.Linux);
        Assert.False(node.Probe.Linux.PreserveShellState);
        return node.Probe.Linux.Script;
    }

    private static string ApplyScript(Pipeline pipeline, CommandResult probe)
    {
        var node = Node(pipeline);
        var apply = node.BuildApply(node.Evaluate(probe, null!).State, null!);
        Assert.False(apply.PreserveShellState);
        return apply.Script;
    }

    private static string Installed(string name, string version, string arch = "x86_64") =>
        $"installed\t{name}\t{version}\t{arch}\n";

    private static CommandResult Output(string text) => new(0, text, "");

    private static PipelineFixture Fixture(Pipeline pipeline, params CommandResult[] responses) =>
        new PipelineFixture().WithTarget(new TargetHost("node", "node", TargetOs.Linux),
            target => target.WithCommandResponses(Probe(pipeline), responses));

    [SupportedOSPlatform("linux")]
    private sealed class PackageShell : IDisposable
    {
        private readonly string _directory = Directory.CreateTempSubdirectory("gantry-dnf-tests-").FullName;

        public PackageShell(
            string inventory = "", string available = "", string upgrades = "", string after = "",
            bool repositoryFailure = false)
        {
            File.WriteAllText(Path.Combine(_directory, "installed"), inventory);
            File.WriteAllText(Path.Combine(_directory, "available"), available);
            File.WriteAllText(Path.Combine(_directory, "upgrades"), upgrades);
            File.WriteAllText(Path.Combine(_directory, "after"), after);
            File.WriteAllText(Path.Combine(_directory, "commands"), "");
            if (repositoryFailure)
                File.WriteAllText(Path.Combine(_directory, "repository-failure"), "");

            WriteCommand("rpm", """
                case "$1" in
                    --eval) printf 'x86_64\n' ;;
                    -qa) cat "$GANTRY_DNF_TEST_DIRECTORY/installed" ;;
                    *) exit 99 ;;
                esac
                """);
            WriteCommand("dnf", """
                printf '%s\n' "$*" >>"$GANTRY_DNF_TEST_DIRECTORY/commands"
                for argument do
                    case "$argument" in
                        repoquery)
                            if [ -f "$GANTRY_DNF_TEST_DIRECTORY/repository-failure" ]; then
                                printf '%s\n' 'Cached repository metadata is unavailable.' >&2
                                exit 1
                            fi
                            ;;
                        --upgrades) cat "$GANTRY_DNF_TEST_DIRECTORY/upgrades"; exit ;;
                        --available) cat "$GANTRY_DNF_TEST_DIRECTORY/available"; exit ;;
                        install|remove)
                            for selector do
                                if [ "$selector" = -- ]; then
                                    printf '%s\n' 'DNF5 rejects -- after the subcommand.' >&2
                                    exit 2
                                fi
                            done
                            cp "$GANTRY_DNF_TEST_DIRECTORY/after" "$GANTRY_DNF_TEST_DIRECTORY/installed" || exit "$?"
                            : >"$GANTRY_DNF_TEST_DIRECTORY/upgrades"
                            printf 'Done.\n'
                            exit
                            ;;
                    esac
                done
                exit 99
                """);
        }

        public string[] Commands => File.ReadAllLines(Path.Combine(_directory, "commands"));

        public async Task<CommandResult> RunAsync(string script)
        {
            var start = new ProcessStartInfo("/bin/sh")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(script);
            start.Environment["GANTRY_DNF_TEST_DIRECTORY"] = _directory;
            start.Environment["PATH"] = $"{_directory}:/usr/bin:/bin";
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            return new CommandResult(process.ExitCode, await stdout, await stderr);
        }

        private void WriteCommand(string name, string script)
        {
            var path = Path.Combine(_directory, name);
            File.WriteAllText(path, "#!/bin/sh\n" + script.ReplaceLineEndings("\n") + "\n");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        public void Dispose() => Directory.Delete(_directory, recursive: true);
    }
}
