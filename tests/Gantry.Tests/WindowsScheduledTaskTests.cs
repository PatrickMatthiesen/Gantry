using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Modules.Windows;
using Xunit;

namespace Gantry.Tests;

public sealed class WindowsScheduledTaskTests
{
    [Theory]
    [InlineData(WindowsScheduledTaskTriggerKind.Daily, 2)]
    [InlineData(WindowsScheduledTaskTriggerKind.Once, 1)]
    [InlineData(WindowsScheduledTaskTriggerKind.AtStartup, 8)]
    public async Task GeneratesVerifiedTaskDefinition(WindowsScheduledTaskTriggerKind kind, int comType)
    {
        var startup = kind == WindowsScheduledTaskTriggerKind.AtStartup;
        var task = new WindowsScheduledTask("O'Brien’s task")
        {
            TaskPath = @"\Gantry\",
            Executable = @"C:\Program Files\Example\run.exe",
            Arguments = "--message \"O'Brien’s task\"",
            Trigger = new WindowsScheduledTaskTrigger(kind, startup ? null : new DateTime(2030, 1, 2, 3, 4, 5),
                startup ? null : TimeSpan.FromMinutes(5))
        };
        var (probe, apply) = WindowsResourceTestScripts.Read(Build(task));
        Assert.Contains(@"GetFolder('\Gantry')", probe);
        Assert.Contains("O''Brien’’s task", probe);
        Assert.Contains("'S-1-5-18'", probe);
        Assert.Contains($"Triggers.Create({comType})", apply);
        Assert.Contains("RegisterTaskDefinition($name, $definition, 6, $account, $null, 5, $null)", apply);
        await WindowsResourceTestScripts.CheckSyntaxAsync(probe, apply);
    }

    [Theory]
    [InlineData("%TEMP%")]
    [InlineData("$(whoami)")]
    [InlineData("line\nbreak")]
    public void RejectsSubstitutionsAndControlCharacters(string value)
    {
        var task = new WindowsScheduledTask("Example")
        {
            Executable = @"C:\run.exe",
            Trigger = new WindowsScheduledTaskTrigger(WindowsScheduledTaskTriggerKind.AtStartup)
        };
        Assert.Throws<ArgumentException>(() => Build(task with { Arguments = value }));
        Assert.Throws<ArgumentException>(() => Build(task with { WorkingDirectory = value }));
        Assert.Throws<ArgumentException>(() => Build(task with { TaskName = value }));
    }

    [Fact]
    public async Task RemovesOnlyTheNamedTask()
    {
        var (probe, apply) = WindowsResourceTestScripts.Read(Build(new WindowsScheduledTask("Example")
            { State = WindowsResourceState.Absent }));
        Assert.Contains("DeleteTask($name, 0)", apply);
        Assert.DoesNotContain("RegisterTaskDefinition", apply);
        await WindowsResourceTestScripts.CheckSyntaxAsync(probe, apply);
    }

    private static Pipeline Build(WindowsScheduledTask task) =>
        PipelineBuilder.Build("task", s => s.EnsureScheduledTask(task));
}
