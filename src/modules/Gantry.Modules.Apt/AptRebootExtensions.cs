using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Platform;

namespace Gantry.Modules.Apt;

public static class AptRebootExtensions
{
    /// <summary>Reads whether a Linux target has the APT reboot-required marker.</summary>
    /// <remarks>
    /// This is a read-only trigger, not a mutation. Both Changed and RebootRequired
    /// are true when /var/run/reboot-required exists, even when the file is empty.
    /// Pass the result to Reboot(ifChanged: ...) to reboot only when required.
    /// </remarks>
    public static ValueRef<ChangeResult> ReadAptRebootRequired(this StepBuilder builder, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        name ??= "Read APT reboot required";
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var marker = builder.ReadFile(PlatformProfile<string>.LinuxOnly("/var/run/reboot-required"),
            name: $"{name} marker");
        return builder.Compute(marker, content => new ChangeResult(content.HasValue)
        {
            RebootRequired = content.HasValue
        }, name: name);
    }
}
