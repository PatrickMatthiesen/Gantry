using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Modules.Windows;
using Gantry.Testing;
using Xunit;

namespace Gantry.Tests;

public sealed class WindowsRegistryTests
{
    [Theory]
    [InlineData(WindowsRegistryView.Registry32, WindowsResourceState.Present)]
    [InlineData(WindowsRegistryView.Registry64, WindowsResourceState.Absent)]
    public async Task ReconcilesTheExplicitView(WindowsRegistryView view, WindowsResourceState state)
    {
        var spec = new WindowsRegistryValue(WindowsRegistryHive.CurrentUser, view, @"Software\O’Brien", "",
            Value: state == WindowsResourceState.Present ? "%TEMP%" : null, State: state);
        var pipeline = PipelineBuilder.Build("registry", s => s.EnsureRegistryValue(spec, "registry"));
        var (probe, apply) = WindowsResourceTestScripts.Read(pipeline);

        Assert.Contains($"[Microsoft.Win32.RegistryView]::{view}", probe);
        Assert.Contains(@"'Software\O’’Brien'", probe);
        Assert.Contains("$name = ''", probe);
        Assert.Contains(state == WindowsResourceState.Present ? "DoNotExpandEnvironmentNames" : "DeleteValue", apply);
        await WindowsResourceTestScripts.CheckSyntaxAsync(probe, apply);

        var fixture = new PipelineFixture().WithTarget(new TargetHost("windows", "windows", TargetOs.Windows),
            target => target.WithCommandResponses(probe, WindowsResourceTestScripts.Drift, WindowsResourceTestScripts.Drift,
                    new CommandResult(0, "converged\n", ""))
                .WithCommandResponse(apply, new CommandResult(0, "changed\n", "")));
        await fixture.AssertIdempotentAsync(pipeline);
        fixture.Target("windows").AssertCommandInvoked(apply, 1);
    }

    [Fact]
    public void ValidatesNativeDataTypesAndPreservesUnsignedBits()
    {
        var spec = new WindowsRegistryValue(WindowsRegistryHive.LocalMachine, WindowsRegistryView.Registry64, "Software", "Example",
            WindowsRegistryValueKind.QWord, ulong.MaxValue);
        Pipeline Build(WindowsRegistryValue value) => PipelineBuilder.Build("registry", s => s.EnsureRegistryValue(value));

        Assert.Contains("[long]'-1'", WindowsResourceTestScripts.Read(Build(spec)).Probe);
        Assert.Throws<ArgumentException>(() => Build(spec with { Value = "1" }));
        Assert.Throws<ArgumentException>(() => Build(spec with { KeyPath = @"\Software" }));
        Assert.Throws<ArgumentException>(() => Build(spec with { State = WindowsResourceState.Absent }));
    }
}

internal static class WindowsResourceTestScripts
{
    internal static readonly CommandResult Drift = new(0, "drift\r\n", "");

    internal static (string Probe, string Apply) Read(Pipeline pipeline)
    {
        var node = Assert.IsAssignableFrom<ReconcileNode>(Assert.Single(pipeline.Body));
        Assert.False(node.Probe.HasLinux);
        var values = new NoValues();
        var decision = node.Evaluate(Drift, values);
        Assert.True(decision.Changed);
        Assert.False(node.Evaluate(new CommandResult(0, "converged\n", ""), values).Changed);
        Assert.Throws<InvalidOperationException>(() => node.Evaluate(new CommandResult(0, "drift\n", "access denied"), values));
        Assert.Throws<InvalidOperationException>(() => node.Result!(new CommandResult(1, "", "verification failed")));
        var apply = node.BuildApply(decision.State, values).Script;
        Assert.Contains("if (-not (Test-State)) { throw", apply);
        return (node.Probe.Windows.Script, apply);
    }

    internal static async Task CheckSyntaxAsync(params string[] scripts)
    {
        if (!(Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Any(directory => File.Exists(Path.Combine(directory, OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh"))))
            return;

        await using var shell = TransportFileRegressionTests.StartShell(ShellKind.Pwsh);
        foreach (var script in scripts)
        {
            var result = await shell.ExecuteAsync(new ShellCommand(
                $"[void][scriptblock]::Create({ShellProtocol.QuotePowerShell(script)})"));
            Assert.Equal(0, result.ExitCode);
            Assert.Empty(result.StandardError);
        }
    }

    private sealed class NoValues : IValueReader
    {
        public T Read<T>(ValueRef<T> reference) => throw new InvalidOperationException("Unexpected value dependency.");
    }
}
