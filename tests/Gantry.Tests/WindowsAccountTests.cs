using Gantry.Core.Dsl;
using Gantry.Modules.Windows;
using Xunit;

namespace Gantry.Tests;

public sealed class WindowsAccountTests
{
    [Theory]
    [InlineData(WindowsResourceState.Present)]
    [InlineData(WindowsResourceState.Absent)]
    public async Task LocalUserCommandsKeepPasswordsOutOfTheScript(WindowsResourceState state)
    {
        var user = new WindowsLocalUser("O'Brien", state);
        if (state == WindowsResourceState.Present)
            user = user with { FullName = "O’Brien", Enabled = false, PasswordNeverExpires = true };
        var pipeline = PipelineBuilder.Build("user", s => s.EnsureWindowsLocalUser(user));
        var (probe, apply) = WindowsResourceTestScripts.Read(pipeline);
        Assert.Contains("'O''Brien'", probe);
        if (state == WindowsResourceState.Present)
        {
            Assert.Contains("'O’’Brien'", apply);
            Assert.Contains("New-LocalUser -Name $name -NoPassword -Disabled @creation", apply);
            Assert.Contains("Set-LocalUser -SID $current.SID -PasswordNeverExpires", apply);
            Assert.Contains("UserFlags", probe);
        }
        else
        {
            Assert.Contains("Remove-LocalUser -SID", apply);
        }
        await WindowsResourceTestScripts.CheckSyntaxAsync(probe, apply);
    }

    [Fact]
    public async Task LocalUserRefusesEnablingNewlyCreatedPasswordlessAccount()
    {
        var user = new WindowsLocalUser("svc_app") { Enabled = true };
        var pipeline = PipelineBuilder.Build("user-enabled", s => s.EnsureWindowsLocalUser(user));
        var (probe, apply) = WindowsResourceTestScripts.Read(pipeline);
        Assert.Contains("Cannot enable a newly created local user without a password", apply);
        Assert.DoesNotContain("New-LocalUser -Name $name -NoPassword", apply);
        Assert.Contains("$null -eq $current.PasswordLastSet", apply);
        Assert.Contains("Enable-LocalUser -SID $current.SID", apply);
        await WindowsResourceTestScripts.CheckSyntaxAsync(probe, apply);
    }

    [Theory]
    [InlineData(WindowsResourceState.Present, "Add-LocalGroupMember")]
    [InlineData(WindowsResourceState.Absent, "Remove-LocalGroupMember")]
    public async Task GroupMembershipUsesResolvedSid(WindowsResourceState state, string command)
    {
        var pipeline = PipelineBuilder.Build("group", s =>
            s.EnsureWindowsLocalGroupMember("Performance Monitor Users", @"DOMAIN\O'Brien", state));
        var (probe, apply) = WindowsResourceTestScripts.Read(pipeline);
        Assert.Contains(@"'DOMAIN\O''Brien'", probe);
        Assert.Contains("WinNT://./$($group.Name),group", probe);
        Assert.Contains("ObjectSid", probe);
        Assert.DoesNotContain("Get-LocalGroupMember", probe);
        Assert.Contains(command + " -SID $group.SID -Member $sid", apply);
        await WindowsResourceTestScripts.CheckSyntaxAsync(probe, apply);
    }

    [Theory]
    [InlineData(WindowsResourceState.Present, "$entries += $assignment")]
    [InlineData(WindowsResourceState.Absent, "Where-Object { -not (Test-Assignment $_) }")]
    public async Task UserRightUpdatesOneAssignmentAndCleansUpTemporaryFiles(WindowsResourceState state, string update)
    {
        var pipeline = PipelineBuilder.Build("rights", s =>
            s.EnsureWindowsUserRight("SeServiceLogonRight", @".\Example", state));
        var (probe, apply) = WindowsResourceTestScripts.Read(pipeline);
        Assert.Contains("/export /cfg $export /areas USER_RIGHTS", probe);
        Assert.Contains("/configure /db $database /cfg $policy /overwrite /areas USER_RIGHTS", apply);
        Assert.Contains(update, apply);
        Assert.Contains("[IO.Directory]::Delete($temp, $true)", apply);
        await WindowsResourceTestScripts.CheckSyntaxAsync(probe, apply);
    }

    [Theory]
    [InlineData("SeServiceLogonRight=")]
    [InlineData("SeBatchLogonRight\n")]
    [InlineData("Se")]
    public void RejectsInvalidRightName(string right) =>
        Assert.Throws<ArgumentException>(() =>
            PipelineBuilder.Build("rights", s => s.EnsureWindowsUserRight(right, "Example")));
}
