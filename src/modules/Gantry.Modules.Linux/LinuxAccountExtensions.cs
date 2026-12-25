using System.Globalization;
using System.Text.RegularExpressions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Platform;

namespace Gantry.Modules.Linux;

public static class LinuxAccountExtensions
{
    internal static ReconcileProbeScope AccountProbeScope { get; } =
        new(files: ["/etc/passwd", "/etc/group", "/etc/shadow", "/etc/gshadow"]);

    /// <summary>Ensures a Linux group exists, optionally with an exact GID, or is absent.</summary>
    /// <remarks>Requires the Linux getent and shadow account administration tools and sufficient privileges.
    /// The system flag is used only when creating a group. It does not classify or modify an existing group.
    /// Mutations manage local accounts only. GID changes do not reconcile ownership of files outside the account database.</remarks>
    public static ValueRef<ChangeResult> EnsureLinuxGroup(this StepBuilder builder, string group,
        LinuxResourceState state = LinuxResourceState.Present, int? gid = null, bool system = false,
        string? name = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ValidateName(group, nameof(group));
        ValidateState(state);
        ValidateId(gid, nameof(gid));
        if (state == LinuxResourceState.Absent && (gid is not null || system))
            throw new ArgumentException("Group attributes require Present state.", nameof(state));

        var probe = Snapshot("group", group);
        var details = new Dictionary<string, string> { ["group"] = group, ["state"] = state.ToString().ToLowerInvariant() };
        if (state == LinuxResourceState.Present)
            details["system"] = system ? "true" : "false";
        if (gid is { } groupId)
            details["gid"] = groupId.ToString(CultureInfo.InvariantCulture);

        return builder.Reconcile<string?>(
            kind: "linux-group",
            name: name ?? $"Ensure Linux group {group} {state}",
            inspectionDetails: details,
            probe: PlatformProfile<ShellCommand>.LinuxOnly(Script(probe)),
            decide: (result, _) => DecideGroup(group, state, gid, system, result),
            apply: (mutation, _) => Apply(mutation, probe),
            result: result => Verify(DecideGroup(group, state, gid, system, result with { StandardError = "" })),
            probeScope: AccountProbeScope);
    }

    /// <summary>Ensures a Linux user using the original account creation defaults.</summary>
    public static ValueRef<ChangeResult> EnsureLinuxUser(this StepBuilder builder, string user,
        LinuxResourceState state, int? uid, string? primaryGroup, IEnumerable<string>? groups,
        string? home, string? shell, string? comment, bool system, string? name) =>
        EnsureLinuxUser(builder, user, state, uid, primaryGroup, groups, home, shell, comment, system, name, createHome: null);

    /// <summary>Ensures a Linux user exists with the specified account attributes, or is absent.</summary>
    /// <remarks>Requires the Linux getent, GNU id and shadow account administration tools and sufficient privileges.
    /// Null attributes leave the corresponding fields unmanaged. Groups is the exact supplementary group set
    /// apart from the primary group; an empty collection clears supplementary groups. The system flag is used
    /// only during creation. The createHome flag requests home directory creation when true, prevents creation
    /// when false, and uses the target's useradd default when null. It has no effect on existing users and requires
    /// Present state when specified. Home specifies the account's home path, not directory contents, and changes do not
    /// move files. Removing a user preserves the home directory. UID and group changes do not reconcile arbitrary
    /// file ownership. Mutations manage local accounts only. Account creation uses the target's useradd defaults
    /// for unspecified attributes.</remarks>
    public static ValueRef<ChangeResult> EnsureLinuxUser(this StepBuilder builder, string user,
        LinuxResourceState state = LinuxResourceState.Present, int? uid = null, string? primaryGroup = null,
        IEnumerable<string>? groups = null, string? home = null, string? shell = null, string? comment = null,
        bool system = false, string? name = null, bool? createHome = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ValidateName(user, nameof(user));
        ValidateState(state);
        ValidateId(uid, nameof(uid));
        if (primaryGroup is not null)
            ValidateName(primaryGroup, nameof(primaryGroup));
        var supplementary = groups?.Select(group =>
        {
            ValidateName(group, nameof(groups));
            return group;
        }).Distinct(StringComparer.Ordinal).ToArray();
        ValidatePath(home, nameof(home));
        ValidatePath(shell, nameof(shell));
        ValidateField(comment, nameof(comment));
        if (state == LinuxResourceState.Absent && (uid is not null || primaryGroup is not null ||
            supplementary is not null || home is not null || shell is not null || comment is not null || system ||
            createHome is not null))
            throw new ArgumentException("User attributes require Present state.", nameof(state));

        var probe = Snapshot("passwd", user, primaryGroup is not null || supplementary is not null,
            supplementary is not null);
        var request = new UserRequest(user, state, uid, primaryGroup, supplementary, home, shell, comment, system, createHome);
        var details = new Dictionary<string, string> { ["user"] = user, ["state"] = state.ToString().ToLowerInvariant() };
        if (state == LinuxResourceState.Present)
            details["system"] = system ? "true" : "false";
        if (uid is { } userId)
            details["uid"] = userId.ToString(CultureInfo.InvariantCulture);
        if (primaryGroup is not null)
            details["primaryGroup"] = primaryGroup;
        if (supplementary is not null)
            details["groups"] = string.Join(", ", supplementary);
        if (createHome is { } createsHome)
            details["createHome"] = createsHome ? "true" : "false";

        return builder.Reconcile<string?>(
            kind: "linux-user",
            name: name ?? $"Ensure Linux user {user} {state}",
            inspectionDetails: details,
            probe: PlatformProfile<ShellCommand>.LinuxOnly(Script(probe)),
            decide: (result, _) => DecideUser(request, result),
            apply: (mutation, _) => Apply(mutation, probe),
            result: result => Verify(DecideUser(request, result with { StandardError = "" })),
            probeScope: AccountProbeScope);
    }

    private const string Missing = "missing";
    private const string Present = "present";

    private static string Snapshot(string database, string account, bool primary = false, bool supplementary = false)
    {
        var script = $$"""
            export LC_ALL=C
            if entry=$(getent {{database}} -- {{Quote(account)}} 2>&1); then
                printf '%s\n%s\n' '{{Present}}' "$entry"
            else
                status=$?
                if [ "$status" -eq 2 ] && [ -z "$entry" ]; then
                    printf '%s\n' '{{Missing}}'
                    exit 0
                fi
                printf '%s\n' "$entry" >&2
                exit "$status"
            fi
            """ + "\n";
        if (primary)
            script += $"id -gn -- {Quote(account)} 2>&1 || exit 1\n";
        if (supplementary)
            script += $"id -Gn -z -- {Quote(account)} 2>&1 || exit 1\n";
        return script;
    }

    private static ReconcilePlan<string?> DecideGroup(string group, LinuxResourceState state, int? gid, bool system,
        CommandResult result)
    {
        var rows = ReadRows(result);
        if (IsMissing(rows))
            return state == LinuxResourceState.Absent
                ? Unchanged($"Group {group} is absent.")
                : Changed($"groupadd{IdOption("-g", gid)}{(system ? " -r" : "")} -- {Quote(group)}", $"Create group {group}.");
        if (rows.Length != 2 || rows[0] != Present)
            throw InvalidSnapshot();
        var fields = ReadRecord(rows[1], group, 4);
        var actualId = ReadId(fields[2]);
        if (state == LinuxResourceState.Absent)
            return Changed($"groupdel -- {Quote(group)}", $"Remove group {group}.");
        if (gid is not null && actualId != gid.Value)
            return Changed($"groupmod{IdOption("-g", gid)} -- {Quote(group)}", $"Update group {group}: GID.");
        return Unchanged($"Group {group} matches the desired state.");
    }

    private static ReconcilePlan<string?> DecideUser(UserRequest request, CommandResult result)
    {
        var rows = ReadRows(result);
        if (IsMissing(rows))
        {
            if (request.State == LinuxResourceState.Absent)
                return Unchanged($"User {request.User} is absent.");
            var groups = request.Groups?.Where(group => group != request.PrimaryGroup).ToArray();
            var createOptions = (request.System ? " -r" : "") + IdOption("-u", request.Uid) +
                Option("-g", request.PrimaryGroup) + GroupsOption(groups) + Option("-d", request.Home) +
                Option("-s", request.Shell) + Option("-c", request.Comment) +
                (request.CreateHome switch { true => " -m", false => " -M", null => "" });
            return Changed($"useradd{createOptions} -- {Quote(request.User)}", $"Create user {request.User}.");
        }

        var expectedRows = request.Groups is not null ? 4 : request.PrimaryGroup is not null ? 3 : 2;
        if (rows.Length != expectedRows || rows[0] != Present)
            throw InvalidSnapshot();
        var fields = ReadRecord(rows[1], request.User, 7);
        var actualUid = ReadId(fields[2]);
        ReadId(fields[3]);
        if (request.State == LinuxResourceState.Absent)
            return Changed($"userdel -- {Quote(request.User)}", $"Remove user {request.User} and preserve the home directory.");

        var options = "";
        var drift = new List<string>();
        void Update(string description, string option)
        {
            drift.Add(description);
            options += option;
        }
        if (request.Uid is not null && request.Uid.Value != actualUid)
            Update("UID", IdOption("-u", request.Uid));
        if (expectedRows > 2)
        {
            var actualPrimary = rows[2];
            if (!IsObservedGroupName(actualPrimary))
                throw InvalidSnapshot();
            if (request.PrimaryGroup is not null && request.PrimaryGroup != actualPrimary)
                Update("primary group", Option("-g", request.PrimaryGroup));
            if (request.Groups is not null)
            {
                // GNU id -Gn -z emits each name, including the primary, followed by NUL.
                // Spaces belong to the name; a missing terminator or empty name is invalid.
                if (!result.StandardOutput.EndsWith('\0'))
                    throw InvalidSnapshot();
                var actualGroups = rows[3][..^1].Split('\0');
                if (!actualGroups.All(IsObservedGroupName) || !actualGroups.Contains(actualPrimary, StringComparer.Ordinal))
                    throw InvalidSnapshot();
                var desiredPrimary = request.PrimaryGroup ?? actualPrimary;
                var desiredGroups = request.Groups.Where(group => group != desiredPrimary).ToArray();
                var actualSupplementary = actualGroups.Where(group => group != actualPrimary && group != desiredPrimary)
                    .ToHashSet(StringComparer.Ordinal);
                if (!actualSupplementary.SetEquals(desiredGroups) || desiredPrimary != actualPrimary)
                    Update("supplementary groups", GroupsOption(desiredGroups));
            }
        }
        if (request.Home is not null && fields[5] != request.Home)
            Update("home", Option("-d", request.Home));
        if (request.Shell is not null && fields[6] != request.Shell)
            Update("shell", Option("-s", request.Shell));
        if (request.Comment is not null && fields[4] != request.Comment)
            Update("comment", Option("-c", request.Comment));
        return drift.Count == 0
            ? Unchanged($"User {request.User} matches the desired state.")
            : Changed($"usermod{options} -- {Quote(request.User)}", $"Update user {request.User}: {string.Join(", ", drift)}.");
    }

    private static string[] ReadRows(CommandResult result)
    {
        if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.StandardError))
            throw new InvalidOperationException($"Linux account probe failed (exit {result.ExitCode}). {result.StandardError.Trim()}");
        // A NUL-terminated snapshot uses raw LF record separators, with no trailing newline.
        if (result.StandardOutput.EndsWith('\0'))
            return result.StandardOutput.Split('\n');
        return result.StandardOutput.TrimEnd('\r', '\n').Split('\n').Select(row => row.TrimEnd('\r')).ToArray();
    }

    private static bool IsMissing(string[] rows) => rows.Length == 1 && rows[0] == Missing;

    private static string[] ReadRecord(string row, string account, int count)
    {
        var fields = row.Split(':');
        if (fields.Length != count || fields[0] != account || row.Any(char.IsControl))
            throw InvalidSnapshot();
        return fields;
    }

    private static uint ReadId(string value) => uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture,
        out var id) ? id : throw InvalidSnapshot();

    private static InvalidOperationException InvalidSnapshot() => new("Linux account probe returned an invalid record.");

    private static ReconcilePlan<string?> Changed(string mutation, string summary) => new(true, mutation, summary);
    private static ReconcilePlan<string?> Unchanged(string summary) => new(false, null, summary);

    // The mutation's stderr can contain warnings. Snapshot directs getent/id output and
    // diagnostics to the record stream, or exits unsuccessfully on a failed lookup.
    private static ShellCommand Apply(string? mutation, string probe) =>
        Script($"export LC_ALL=C\n{mutation ?? throw new InvalidOperationException("No account mutation is scheduled.")} >/dev/null || exit \"$?\"\n{probe}");

    private static ChangeResult Verify(ReconcilePlan<string?> plan) => !plan.Changed
        ? new ChangeResult(true)
        : throw new InvalidOperationException($"Linux account did not reach the desired state. {plan.Summary}");

    private static ShellCommand Script(string script) => new(script) { PreserveShellState = false };

    private static string Quote(string value) => "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
    private static string Option(string flag, string? value) => value is null ? "" : $" {flag} {Quote(value)}";
    private static string IdOption(string flag, int? value) => Option(flag, value?.ToString(CultureInfo.InvariantCulture));
    private static string GroupsOption(string[]? groups) => Option("-G", groups is null ? null : string.Join(',', groups));

    private static bool IsAccountName(string name) => Regex.IsMatch(name, @"\A[a-zA-Z_][a-zA-Z0-9_-]{0,31}\z");

    // Observed NSS names need not follow the convention for declared names.
    private static bool IsObservedGroupName(string name) =>
        name.Length > 0 && !name.Any(c => char.IsControl(c) || c == ':');

    private static void ValidateName(string name, string parameter)
    {
        if (name is null || !IsAccountName(name))
            throw new ArgumentException("Use a Linux account name of 1 to 32 ASCII letters, digits, underscores or hyphens, starting with a letter or underscore.", parameter);
    }

    private static void ValidateState(LinuxResourceState state)
    {
        if (!Enum.IsDefined(state))
            throw new ArgumentOutOfRangeException(nameof(state));
    }

    private static void ValidateId(int? id, string parameter)
    {
        if (id < 0)
            throw new ArgumentOutOfRangeException(parameter);
    }

    private static void ValidatePath(string? path, string parameter)
    {
        ValidateField(path, parameter);
        if (path is not null && (!path.StartsWith('/') || path.Contains("//", StringComparison.Ordinal) ||
            (path.Length > 1 && path.EndsWith('/')) || path.Split('/').Any(part => part is "." or "..")))
            throw new ArgumentException("Use an absolute Linux path without duplicate separators, a trailing slash (except root), or traversal components.", parameter);
    }

    private static void ValidateField(string? value, string parameter)
    {
        if (value is not null && (value.Contains(':') || value.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029')))
            throw new ArgumentException("Account fields cannot contain colons or control characters.", parameter);
    }

    private sealed record UserRequest(string User, LinuxResourceState State, int? Uid, string? PrimaryGroup,
        string[]? Groups, string? Home, string? Shell, string? Comment, bool System, bool? CreateHome);
}
