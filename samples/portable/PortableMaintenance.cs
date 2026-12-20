using System;
using System.Collections.Generic;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Modules.Apt;
using Gantry.Modules.Dnf;
using Gantry.Modules.Linux;
using Gantry.Modules.Windows;

namespace Gantry.Samples.Portable;

internal static class PortableMaintenance
{
    public static ValueRef<ChangeResult> EnsureGroupMember(this StepBuilder builder,
        PlatformProfile<string> group, PlatformProfile<string> member, bool present = true,
        string name = "Ensure group membership")
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(member);
        if (group.Reference is not null || member.Reference is not null)
            throw new ArgumentException("Group membership requires static group and member names.");

        var variants = new Dictionary<string, Action<StepBuilder>>();
        if (group.TrySelect(TargetOs.Linux, out var linuxGroup) && member.TrySelect(TargetOs.Linux, out var linuxMember))
        {
            variants.Add("linux", step => step.EnsureLinuxGroupMember(linuxGroup, linuxMember,
                present ? LinuxResourceState.Present : LinuxResourceState.Absent));
        }
        if (group.TrySelect(TargetOs.Windows, out var windowsGroup) && member.TrySelect(TargetOs.Windows, out var windowsMember))
        {
            variants.Add("windows", step => step.EnsureWindowsLocalGroupMember(windowsGroup, windowsMember,
                present ? WindowsResourceState.Present : WindowsResourceState.Absent));
        }

        return builder.ReconcileByTarget("group-member", name, variants, target => target.Os switch
        {
            TargetOs.Linux => "linux",
            TargetOs.Windows => "windows",
            _ => null
        });
    }

    public static void RebootIfRequired(this ScopeBuilder scope)
    {
        var supported = scope.Compute(scope.Target(), target =>
            target.Os != TargetOs.Linux || target.PackageManager is "apt" or "dnf");
        scope.Assert(supported, AssertionGate.Cohort, name: "Linux targets require packageManager apt or dnf");

        scope.WhenOs(linux: linux =>
        {
            var usesApt = linux.Compute(linux.Target(), target => target.PackageManager == "apt");
            linux.When(usesApt,
                then: apt => apt.Reboot(ifChanged: [apt.ReadAptRebootRequired()]),
                otherwise: dnf => dnf.Reboot(ifChanged: [dnf.ReadDnfRebootRequired()]),
                name: "Select Linux reboot probe");
        }, windows: windows => windows.Reboot(ifChanged: [windows.ReadWindowsRebootRequired()]));
    }
}
