using System.Text.RegularExpressions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Platform;

namespace Gantry.Modules.Linux;

public static class LinuxGroupMembershipExtensions
{
    /// <summary>Ensures a local Linux user is a member of a local group or is absent from it.</summary>
    /// <remarks>Both accounts must exist in the local account files. A primary group satisfies Present
    /// and cannot be removed by this operation. Split group records are refused. Changes require shadow-utils
    /// gpasswd and sufficient privileges.</remarks>
    public static ValueRef<ChangeResult> EnsureLinuxGroupMember(this StepBuilder builder, string group, string member,
        LinuxResourceState state = LinuxResourceState.Present, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ValidateName(group, nameof(group));
        ValidateName(member, nameof(member));
        if (!Enum.IsDefined(state))
            throw new ArgumentOutOfRangeException(nameof(state));

        var present = state == LinuxResourceState.Present;
        var setup = $$"""
            export LC_ALL=C
            membership() {
                awk -F: -v member='{{member}}' -v group='{{group}}' '
                    FILENAME == "/etc/passwd" && $1 == member {
                        users++
                        if (NF != 7 || $4 !~ /^[0-9]+$/ || $4 > 4294967294) invalid=1
                        primary_gid=$4 + 0
                    }
                    FILENAME == "/etc/group" && $1 == group {
                        groups++
                        if (NF != 4 || $3 !~ /^[0-9]+$/ || $3 > 4294967294) invalid=1
                        group_gid=$3 + 0
                        count=split($4, members, ",")
                        for (i=1; i<=count; i++)
                            if (members[i] == member) found=1
                    }
                    END {
                        if (invalid || users != 1 || groups != 1) exit 1
                        if (primary_gid == group_gid) print "primary"
                        else if (found) print "present"
                        else print "absent"
                    }
                ' /etc/passwd /etc/group || {
                    printf '%s\n' 'Expected one valid local user and one valid local group record.' >&2
                    return 1
                }
            }
            """ + "\n";
        var desired = present ? "present" : "absent";
        var option = present ? "-a" : "-d";

        return builder.Reconcile<object?>(
            kind: "linux-group-member",
            name: name ?? $"Ensure Linux group {group} member {member} {state}",
            inspectionDetails: new Dictionary<string, string>
            {
                ["group"] = group,
                ["member"] = member,
                ["state"] = desired
            },
            probe: PlatformProfile<ShellCommand>.LinuxOnly(Command(setup + "membership\n")),
            decide: (result, _) =>
            {
                var current = ReadStatus(result);
                var changed = current switch
                {
                    "present" => !present,
                    "absent" => present,
                    "primary" when present => false,
                    "primary" => throw new InvalidOperationException($"Cannot remove the primary group {group} from {member}."),
                    _ => throw new InvalidOperationException("The Linux group membership probe returned an invalid status.")
                };
                return new ReconcilePlan<object?>(changed, null, changed
                    ? $"Set membership of {member} in {group} to {state}."
                    : $"Membership of {member} in {group} matches the desired state.");
            },
            apply: (_, _) => Command(setup + $$"""
                current=$(membership) || exit "$?"
                case "$current" in
                    {{desired}}) printf '%s\n' 'unchanged'; exit 0 ;;
                    primary)
                        {{(present ? "printf '%s\\n' 'unchanged'; exit 0" :
                            "printf '%s\\n' 'Cannot remove a primary group.' >&2; exit 1")}}
                        ;;
                esac
                gpasswd {{option}} '{{member}}' -- '{{group}}' >/dev/null || exit "$?"
                verified=$(membership) || exit "$?"
                if [ "$verified" != '{{desired}}' ]; then
                    printf '%s\n' 'Linux group membership did not reach the desired state.' >&2
                    exit 1
                fi
                printf '%s\n' 'changed'
                """),
            result: result => ReadStatus(result) switch
            {
                "changed" => new ChangeResult(true),
                "unchanged" => new ChangeResult(false),
                _ => throw new InvalidOperationException("Linux group membership verification returned an invalid status.")
            },
            probeScope: LinuxAccountExtensions.AccountProbeScope);
    }

    private static ShellCommand Command(string script) =>
        new(script.ReplaceLineEndings("\n")) { PreserveShellState = false };

    private static string ReadStatus(CommandResult result)
    {
        if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.StandardError))
            throw new InvalidOperationException(
                $"Linux group membership command failed (exit {result.ExitCode}). {result.StandardError.Trim()}");

        return result.StandardOutput.TrimEnd('\r', '\n');
    }

    private static void ValidateName(string value, string parameter)
    {
        if (value is null || !Regex.IsMatch(value, @"\A[a-zA-Z_][a-zA-Z0-9_-]{0,31}\z"))
            throw new ArgumentException("Use a Linux account name of 1 to 32 ASCII letters, digits, underscores or hyphens, starting with a letter or underscore.", parameter);
    }
}
