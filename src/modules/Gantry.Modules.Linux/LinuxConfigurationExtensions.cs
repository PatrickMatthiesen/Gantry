using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Platform;

namespace Gantry.Modules.Linux;

public static class LinuxConfigurationExtensions
{
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateDirectory = PrivateFile | UnixFileMode.UserExecute;
    private const UnixFileMode SudoersMode = UnixFileMode.UserRead | UnixFileMode.GroupRead;
    private const UnixFileMode CronMode = PrivateFile | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    /// <summary>Manages the entire authorized_keys file in the explicit home directory, not individual keys.</summary>
    /// <remarks>Present ensures the .ssh directory and file and returns their combined change result. Absent removes only
    /// authorized_keys and leaves the directory and other files intact.</remarks>
    public static ValueRef<ChangeResult> EnsureAuthorizedKeys(this StepBuilder builder,
        string user, string group, string homePath, IEnumerable<string>? keys = null,
        LinuxResourceState state = LinuxResourceState.Present, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ValidateState(state);
        ValidateAccount(user, nameof(user));
        ValidateAccount(group, nameof(group));
        ValidateHomePath(homePath);

        var directory = homePath + "/.ssh";
        var path = directory + "/authorized_keys";
        var stepName = name ?? $"Ensure authorized keys for {user}";
        if (state == LinuxResourceState.Absent)
            return RemoveFile(builder, path, stepName);

        ArgumentNullException.ThrowIfNull(keys);
        var lines = keys.ToArray();
        foreach (var key in lines)
            ValidateKey(key);
        var content = lines.Length == 0 ? "" : string.Join('\n', lines) + "\n";
        var directoryChange = builder.EnsureDirectory(builder.Platform.Linux(directory),
            builder.Platform.Linux(new PosixFileAccess(user, group, PrivateDirectory)),
            $"{stepName}: .ssh directory");
        var fileChange = WriteConfiguration(builder, path, content, user, group, PrivateFile, stepName);
        return builder.Compute(directoryChange, fileChange, (directoryResult, fileResult) =>
            new ChangeResult(directoryResult.Changed || fileResult.Changed), $"{stepName}: combined changes");
    }

    /// <summary>Manages a dedicated sudoers drop-in containing one explicit user specification.</summary>
    /// <remarks>The rule must pass visudo validation before publication. Absent removes only the named drop-in.</remarks>
    public static ValueRef<ChangeResult> EnsureSudoersRule(this StepBuilder builder,
        string id, string? rule = null,
        LinuxResourceState state = LinuxResourceState.Present, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ValidateState(state);
        ValidateId(id);
        var path = $"/etc/sudoers.d/{id}";
        var stepName = name ?? $"Ensure sudoers rule {id}";
        if (state == LinuxResourceState.Absent)
            return RemoveFile(builder, path, stepName);

        ValidateLine(rule, nameof(rule));
        // Disallow directives, aliases, comments and continuation lines. visudo checks the
        // remaining sudoers grammar, including the command list.
        if (!Regex.IsMatch(rule!, @"\A%?[A-Za-z_][A-Za-z0-9_.-]* +[^=]+=") ||
            Regex.IsMatch(rule!, @"\A(?:Defaults|User_Alias|Runas_Alias|Host_Alias|Cmnd_Alias)\b") ||
            rule!.EndsWith('\\'))
            throw new ArgumentException("Use a single explicit sudoers user specification.", nameof(rule));

        return WriteConfiguration(builder, path, rule + "\n", "root", "root", SudoersMode, stepName,
            validateCommand: "visudo -cf %s");
    }

    /// <summary>Manages a single system crontab entry in a dedicated /etc/cron.d file.</summary>
    public static ValueRef<ChangeResult> EnsureCronJob(this StepBuilder builder,
        string id, string? schedule = null, string? user = null, string? command = null,
        LinuxResourceState state = LinuxResourceState.Present, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ValidateState(state);
        ValidateId(id);
        var path = $"/etc/cron.d/{id}";
        var stepName = name ?? $"Ensure cron job {id}";
        if (state == LinuxResourceState.Absent)
            return RemoveFile(builder, path, stepName);

        ValidateSchedule(schedule);
        ValidateAccount(user, nameof(user));
        ValidateLine(command, nameof(command));
        // cron treats % as a command/input separator even inside shell quotes.
        if (command!.EndsWith('\\'))
            throw new ArgumentException("The command cannot end with a continuation character.", nameof(command));
        return WriteConfiguration(builder, path, $"{schedule} {user} {command}\n", "root", "root", CronMode, stepName);
    }

    private static ValueRef<ChangeResult> WriteConfiguration(StepBuilder builder, string path,
        string content, string user, string group, UnixFileMode mode, string name, string? validateCommand = null) =>
        builder.WriteFile(builder.Platform.Linux(path), Encoding.UTF8.GetBytes(content),
            builder.Platform.Linux(new PosixFileAccess(user, group, mode)), name, validateCommand);

    private static ValueRef<ChangeResult> RemoveFile(StepBuilder builder, string path, string name)
    {
        // GNU stat does not follow symlinks by default. Check each ancestor and distinguish
        // missing components from permission errors, non-directory paths and other failures.
        // A fresh check during apply also avoids removing a symlink or directory.
        var parts = path[1..].Split('/');
        var ancestors = Enumerable.Range(1, parts.Length - 1)
            .Select(count => Quote("/" + string.Join('/', parts.Take(count))));
        var check = $$"""
            check_file() {
                uid=$(id -u) || return 45
                for parent in {{string.Join(' ', ancestors)}}; do
                    if kind=$(LC_ALL=C stat -c '%F' -- "$parent" 2>&1); then
                        [ "$kind" = directory ] || return 45
                        metadata=$(stat -c '%u %a' -- "$parent") || return 45
                        owner=${metadata% *}
                        mode=${metadata#* }
                        { [ "$owner" = 0 ] || [ "$owner" = "$uid" ]; } || return 45
                        [ "$((0$mode & 022))" -eq 0 ] || return 45
                    else
                        case "$kind" in *': No such file or directory') return 44 ;; *) return 45 ;; esac
                    fi
                done
                if kind=$(LC_ALL=C stat -c '%F' -- {{Quote(path)}} 2>&1); then
                    case "$kind" in 'regular file'|'regular empty file') return 0 ;; *) return 45 ;; esac
                else
                    case "$kind" in *': No such file or directory') return 44 ;; *) return 45 ;; esac
                fi
            }
            """;
        var probe = new ShellCommand($"(\n{check}\ncheck_file\n)");
        var apply = new ShellCommand($$"""
            (
                {{check}}
                if check_file; then
                    rm -- {{Quote(path)}} || exit $?
                    printf '%s\n' removed
                else
                    status=$?
                    [ "$status" = 44 ] || exit "$status"
                    printf '%s\n' absent
                fi
            )
            """);
        return builder.Reconcile("linux-config-file", name, builder.Platform.Linux(probe),
            (result, _) => result.ExitCode switch
            {
                0 => new ReconcilePlan<bool>(true, true, "Managed file exists."),
                44 => new ReconcilePlan<bool>(false, false, "Managed file is absent."),
                _ => throw new IOException($"Could not inspect the managed file (exit code {result.ExitCode}).")
            },
            (_, _) => apply,
            result: result => result.StandardOutput.Trim() switch
            {
                "removed" => new ChangeResult(true),
                "absent" => new ChangeResult(false),
                _ => throw new IOException("Unexpected managed file removal result.")
            });
    }

    private static string Quote(string value) => "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";

    private static void ValidateState(LinuxResourceState state)
    {
        if (state is not (LinuxResourceState.Present or LinuxResourceState.Absent))
            throw new ArgumentOutOfRangeException(nameof(state));
    }

    private static void ValidateId(string id)
    {
        if (id is null || id.Length > 255 || !Regex.IsMatch(id, @"\A[A-Za-z0-9][A-Za-z0-9_-]*\z"))
            throw new ArgumentException("Use a drop-in name containing only letters, digits, underscores and hyphens.", nameof(id));
    }

    private static void ValidateAccount(string? account, string parameter)
    {
        if (account is null || !Regex.IsMatch(account, @"\A[A-Za-z_][A-Za-z0-9_.-]*\$?\z"))
            throw new ArgumentException("Use an explicit Linux account or group name.", parameter);
    }

    private static void ValidateHomePath(string path)
    {
        if (path is null || !path.StartsWith('/') || path.Any(char.IsControl) ||
            path[1..].Split('/').Any(part => part is "" or "." or ".."))
            throw new ArgumentException("Use an absolute home path without empty, dot or traversal components.", nameof(path));
    }

    private static void ValidateLine(string? value, string parameter)
    {
        if (string.IsNullOrWhiteSpace(value) || value != value.Trim() ||
            value.Any(c => char.IsControl(c) || (char.IsWhiteSpace(c) && c != ' ')))
            throw new ArgumentException("Use a nonempty single line without control characters.", parameter);
    }

    private static void ValidateKey(string key)
    {
        ValidateLine(key, "keys");
        // Accept bare public keys and optional comments. Do not accept per-key options.
        if (!Regex.IsMatch(key, @"\A(?:ssh-[A-Za-z0-9@._+-]+|ecdsa-[A-Za-z0-9@._+-]+|sk-[A-Za-z0-9@._+-]+) +[A-Za-z0-9+/]+={0,2}(?: +.+)?\z"))
            throw new ArgumentException("Use a bare SSH public key with an optional comment.", "keys");
    }

    private static void ValidateSchedule(string? schedule)
    {
        ValidateLine(schedule, nameof(schedule));
        if (schedule is "@yearly" or "@annually" or "@monthly" or "@weekly" or "@daily" or "@midnight" or "@hourly" or "@reboot")
            return;
        var fields = schedule!.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 5 ||
            !ValidCronField(fields[0], 0, 59) || !ValidCronField(fields[1], 0, 23) ||
            !ValidCronField(fields[2], 1, 31) || !ValidCronField(fields[3], 1, 12) ||
            !ValidCronField(fields[4], 0, 7))
            throw new ArgumentException("Use a five-field numeric cron schedule or a standard cron nickname.", nameof(schedule));
    }

    private static bool ValidCronField(string field, int min, int max) =>
        field.Split(',').All(item =>
        {
            var match = Regex.Match(item, @"\A(?:(?<start>[0-9]+)(?:-(?<end>[0-9]+))?|\*)(?:/(?<step>[0-9]+))?\z");
            if (!match.Success)
                return false;
            if (match.Groups["start"].Success)
            {
                if (!ValidNumber(match.Groups["start"].Value, min, max, out var start))
                    return false;
                if (match.Groups["end"].Success)
                {
                    if (!ValidNumber(match.Groups["end"].Value, start, max, out _))
                        return false;
                }
                else if (match.Groups["step"].Success)
                    return false;
            }
            return !match.Groups["step"].Success || ValidNumber(match.Groups["step"].Value, 1, max - min + 1, out _);
        });

    private static bool ValidNumber(string value, int min, int max, out int number) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number) &&
        number >= min && number <= max;
}
