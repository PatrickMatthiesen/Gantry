using System.Buffers.Binary;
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

    /// <summary>Manages the entire authorized_keys file in the explicit home directory.</summary>
    public static ValueRef<ChangeResult> EnsureAuthorizedKeys(this StepBuilder builder,
        string user, string group, string homePath, IEnumerable<string>? keys,
        LinuxResourceState state, string? name) =>
        EnsureAuthorizedKeys(builder, user, group, homePath, keys, state, name, exclusive: true);

    /// <summary>Manages authorized_keys in the explicit home directory.</summary>
    /// <remarks>Present ensures the .ssh directory and file and returns their combined change result. Absent removes only
    /// authorized_keys and leaves the directory and other files intact. Present accepts bare RSA, DSA,
    /// Ed25519, ECDSA NIST curve and OpenSSH security-key public keys, with optional comments. Key
    /// validation checks wire format, not cryptographic strength, mathematical validity or sshd policy.
    /// ECDSA points must use uncompressed encoding. Certificates and per-key options are not accepted in
    /// declarations. By default, Present replaces the entire file, and an explicit empty list writes an empty file.
    /// With exclusive set to false, Present preserves existing bytes and appends missing keys by key type and
    /// decoded base64 blob, regardless of comment or leading key options (preserving existing restricted entries).
    /// An empty list preserves existing content.
    /// Absent removes the whole file regardless of exclusive. Removal refuses symlinks and requires every ancestor
    /// to be owned by root or the effective user without group or other write permissions.</remarks>
    public static ValueRef<ChangeResult> EnsureAuthorizedKeys(this StepBuilder builder,
        string user, string group, string homePath, IEnumerable<string>? keys = null,
        LinuxResourceState state = LinuxResourceState.Present, string? name = null, bool exclusive = true)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ValidateState(state);
        ValidateAccount(user, nameof(user));
        ValidateAccount(group, nameof(group));
        ValidateHomePath(homePath);
        ValidateStepName(name);

        var directory = homePath + "/.ssh";
        var path = directory + "/authorized_keys";
        var stepName = name ?? $"Ensure authorized keys for {user}";
        if (state == LinuxResourceState.Absent)
        {
            if (keys is not null)
                throw new ArgumentException("Keys must be omitted when absent.", nameof(keys));
            return RemoveAuthorizedKeys(builder, path, stepName);
        }

        ArgumentNullException.ThrowIfNull(keys);
        var lines = keys.ToArray();
        var identities = lines.Select(ValidateKey).ToArray();
        var directoryChange = builder.EnsureDirectory(builder.Platform.Linux(directory),
            builder.Platform.Linux(new PosixFileAccess(user, group, PrivateDirectory)),
            $"{stepName}: .ssh directory");
        var fileChange = exclusive
            ? WriteConfiguration(builder, path, lines.Length == 0 ? "" : string.Join('\n', lines) + "\n",
                user, group, PrivateFile, stepName)
            : builder.TransformFile(builder.Platform.Linux(path), current => AppendAuthorizedKeys(current, lines, identities),
                builder.Platform.Linux(new PosixFileAccess(user, group, PrivateFile)), stepName);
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
        ValidateStepName(name);
        var path = $"/etc/sudoers.d/{id}";
        var stepName = name ?? $"Ensure sudoers rule {id}";
        if (state == LinuxResourceState.Absent)
        {
            if (rule is not null)
                throw new ArgumentException("Rule must be omitted when absent.", nameof(rule));
            return builder.DeleteFile(builder.Platform.Linux(path), stepName);
        }

        ValidateLine(rule, nameof(rule));
        // Disallow directives, aliases, comments and continuation lines. visudo checks the
        // remaining sudoers grammar, including the command list.
        if (!Regex.IsMatch(rule!, @"\A%?[A-Za-z_][A-Za-z0-9_-]{0,31} +[^=]+=") ||
            Regex.IsMatch(rule!, @"\A(?:Defaults|User_Alias|Runas_Alias|Host_Alias|Cmnd_Alias)\b") ||
            rule!.EndsWith('\\'))
            throw new ArgumentException("Use a single explicit sudoers user specification.", nameof(rule));

        return WriteConfiguration(builder, path, rule + "\n", "root", "root", SudoersMode, stepName,
            validateCommand: "visudo -cf %s");
    }

    /// <summary>Manages a single system crontab entry in a dedicated /etc/cron.d file.</summary>
    /// <remarks>Cron treats unescaped percent signs in the command as separators between the command
    /// and its standard input, even within shell quotes. Supply a backslash before a literal percent
    /// sign. The command is written verbatim.</remarks>
    public static ValueRef<ChangeResult> EnsureCronJob(this StepBuilder builder,
        string id, string? schedule = null, string? user = null, string? command = null,
        LinuxResourceState state = LinuxResourceState.Present, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ValidateState(state);
        ValidateId(id);
        ValidateStepName(name);
        var path = $"/etc/cron.d/{id}";
        var stepName = name ?? $"Ensure cron job {id}";
        if (state == LinuxResourceState.Absent)
        {
            if (schedule is not null)
                throw new ArgumentException("Schedule must be omitted when absent.", nameof(schedule));
            if (user is not null)
                throw new ArgumentException("User must be omitted when absent.", nameof(user));
            if (command is not null)
                throw new ArgumentException("Command must be omitted when absent.", nameof(command));
            return builder.DeleteFile(builder.Platform.Linux(path), stepName);
        }

        ValidateSchedule(schedule);
        ValidateAccount(user, nameof(user));
        ValidateLine(command, nameof(command));
        if (command!.EndsWith('\\'))
            throw new ArgumentException("The command cannot end with a continuation character.", nameof(command));
        return WriteConfiguration(builder, path, $"{schedule} {user} {command}\n", "root", "root", CronMode, stepName);
    }

    private static ValueRef<ChangeResult> WriteConfiguration(StepBuilder builder, string path,
        string content, string user, string group, UnixFileMode mode, string name, string? validateCommand = null) =>
        builder.WriteFile(builder.Platform.Linux(path), Encoding.UTF8.GetBytes(content),
            builder.Platform.Linux(new PosixFileAccess(user, group, mode)), name, validateCommand);

    private static ValueRef<ChangeResult> RemoveAuthorizedKeys(StepBuilder builder, string path, string name)
    {
        // The apply command checks the path again before removing the file.
        var check = LinuxManagedFileChecks.CheckFunction;
        var probe = new ShellCommand($"(\n{check}\ncheck_file {Quote(path)}\n)");
        var apply = new ShellCommand($$"""
            (
                {{check}}
                if check_file {{Quote(path)}}; then
                    rm -- {{Quote(path)}} || exit $?
                    printf '%s\n' removed
                else
                    status=$?
                    [ "$status" = 44 ] || exit "$status"
                    printf '%s\n' absent
                fi
            )
            """);
        return builder.Reconcile("linux-config-file", name,
            inspectionDetails: new Dictionary<string, string> { ["path"] = path, ["state"] = "absent" },
            probe: builder.Platform.Linux(probe),
            decide: (result, _) => result.ExitCode switch
            {
                0 => new ReconcilePlan<bool>(true, true, "Managed file exists."),
                44 => new ReconcilePlan<bool>(false, false, "Managed file is absent."),
                _ => throw new IOException($"Could not inspect the managed file (exit code {result.ExitCode}).")
            },
            apply: (_, _) => apply,
            result: result => result.StandardOutput.Trim() switch
            {
                "removed" => new ChangeResult(true),
                "absent" => new ChangeResult(false),
                _ => throw new IOException("Unexpected managed file removal result.")
            },
            probeScope: new(files: [path]));
    }

    private static string Quote(string value) => "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";

    private static void ValidateState(LinuxResourceState state)
    {
        if (state is not (LinuxResourceState.Present or LinuxResourceState.Absent))
            throw new ArgumentOutOfRangeException(nameof(state));
    }

    private static void ValidateStepName(string? name)
    {
        if (name is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
    }

    private static void ValidateId(string id)
    {
        if (id is null || id.Length > 255 || !Regex.IsMatch(id, @"\A[A-Za-z0-9][A-Za-z0-9_-]*\z"))
            throw new ArgumentException("Use a drop-in name containing only letters, digits, underscores and hyphens.", nameof(id));
    }

    private static void ValidateAccount(string? account, string parameter)
    {
        if (account is null || !Regex.IsMatch(account, @"\A[A-Za-z_][A-Za-z0-9_-]{0,31}\z"))
            throw new ArgumentException("Use a Linux account name of 1 to 32 ASCII letters, digits, underscores or hyphens, starting with a letter or underscore.", parameter);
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

    private static (string Type, string Blob) ValidateKey(string key)
    {
        ValidateLine(key, "keys");
        // Accept bare public keys and optional comments. Do not accept per-key options.
        var match = Regex.Match(key, @"\A(?<type>[A-Za-z0-9@._+-]+) +(?<blob>[A-Za-z0-9+/]+={0,2})(?: +.+)?\z");
        if (match.Success)
        {
            var type = match.Groups["type"].Value;
            var blob = match.Groups["blob"].Value;
            if (ValidKeyTextBlob(type, blob))
                return (type, blob);
        }
        throw new ArgumentException("Use a supported bare SSH public key with a valid key blob and optional comment.", "keys");
    }

    private static ReadOnlyMemory<byte> AppendAuthorizedKeys(ReadOnlyMemory<byte>? current, string[] lines,
        (string Type, string Blob)[] identities)
    {
        var existing = current.GetValueOrDefault();
        var pending = new HashSet<(string Type, string Blob)>(identities);
        var unread = existing.Span;
        var lineNumber = 0;
        while (!unread.IsEmpty && pending.Count > 0)
        {
            lineNumber++;
            var newline = unread.IndexOf((byte)'\n');
            var line = newline < 0 ? unread : unread[..newline];
            unread = newline < 0 ? [] : unread[(newline + 1)..];
            if (!line.IsEmpty && line[^1] == (byte)'\r')
                line = line[..^1];
            line = TrimKeyWhitespace(line);
            if (line.IsEmpty || line[0] == (byte)'#')
                continue;

            var first = ReadKeyField(ref line, quoted: true, out var inQuote);
            var second = ReadKeyField(ref line);
            if (TryParseExistingKey(first, second, out var bare))
            {
                pending.Remove(bare);
                continue;
            }
            if (inQuote)
                throw new InvalidOperationException($"Existing authorized_keys line {lineNumber} has an unterminated quote.");
            var third = ReadKeyField(ref line);
            if (TryParseExistingKey(second, third, out var withOptions))
                pending.Remove(withOptions);
        }

        if (pending.Count == 0)
            return existing;

        using var output = new MemoryStream();
        output.Write(existing.Span);
        if (!existing.IsEmpty && existing.Span[^1] != (byte)'\n')
            output.WriteByte((byte)'\n');
        for (var i = 0; i < lines.Length && pending.Count > 0; i++)
        {
            if (pending.Remove(identities[i]))
            {
                output.Write(Encoding.UTF8.GetBytes(lines[i]));
                output.WriteByte((byte)'\n');
            }
        }
        return output.ToArray();
    }

    private static ReadOnlySpan<byte> TrimKeyWhitespace(ReadOnlySpan<byte> line)
    {
        while (!line.IsEmpty && line[0] is (byte)' ' or (byte)'\t')
            line = line[1..];
        return line;
    }

    private static bool TryParseExistingKey(ReadOnlySpan<byte> typeBytes, ReadOnlySpan<byte> blobBytes,
        out (string Type, string Blob) identity)
    {
        identity = default;
        if (typeBytes.IsEmpty || blobBytes.IsEmpty)
            return false;
        var type = Encoding.ASCII.GetString(typeBytes);
        var blobText = Encoding.ASCII.GetString(blobBytes);
        var decoded = new byte[blobText.Length];
        if (!Convert.TryFromBase64String(blobText, decoded, out var written) || written == 0)
            return false;
        identity = (type, Convert.ToBase64String(decoded, 0, written));
        return true;
    }

    private static bool ValidKeyTextBlob(string type, string blob)
    {
        var bytes = new byte[blob.Length];
        return Convert.TryFromBase64String(blob, bytes, out var written) &&
            Convert.ToBase64String(bytes, 0, written) == blob &&
            ValidKeyBlob(type, bytes.AsSpan(0, written));
    }

    private static ReadOnlySpan<byte> ReadKeyField(ref ReadOnlySpan<byte> line) =>
        ReadKeyField(ref line, quoted: false, out _);

    private static ReadOnlySpan<byte> ReadKeyField(ref ReadOnlySpan<byte> line, bool quoted, out bool inQuote)
    {
        line = TrimKeyWhitespace(line);
        inQuote = false;
        var i = 0;
        for (; i < line.Length; i++)
        {
            if (quoted && line[i] == (byte)'\\' && i + 1 < line.Length && line[i + 1] == (byte)'"')
                i++;
            else if (quoted && line[i] == (byte)'"')
                inQuote = !inQuote;
            else if (!inQuote && line[i] is (byte)' ' or (byte)'\t')
                break;
        }
        var field = line[..i];
        line = line[i..];
        return field;
    }

    private static bool ValidKeyBlob(string type, ReadOnlySpan<byte> blob)
    {
        if (!ReadString(ref blob, out var wireType) || !wireType.SequenceEqual(Encoding.ASCII.GetBytes(type)))
            return false;

        var valid = type switch
        {
            "ssh-rsa" => ReadPositiveMpint(ref blob) && ReadPositiveMpint(ref blob),
            "ssh-dss" => ReadPositiveMpint(ref blob) && ReadPositiveMpint(ref blob) &&
                ReadPositiveMpint(ref blob) && ReadPositiveMpint(ref blob),
            "ssh-ed25519" or "sk-ssh-ed25519@openssh.com" =>
                ReadString(ref blob, out var key) && key.Length == 32,
            "ecdsa-sha2-nistp256" or "sk-ecdsa-sha2-nistp256@openssh.com" =>
                ReadEcPoint(ref blob, "nistp256"u8, 65),
            "ecdsa-sha2-nistp384" => ReadEcPoint(ref blob, "nistp384"u8, 97),
            "ecdsa-sha2-nistp521" => ReadEcPoint(ref blob, "nistp521"u8, 133),
            _ => false
        };
        if (valid && type.StartsWith("sk-", StringComparison.Ordinal))
            valid = ReadString(ref blob, out var application) && !application.IsEmpty &&
                !application.Contains((byte)0);
        return valid && blob.IsEmpty;
    }

    // SSH wire strings use an unsigned, big-endian 32-bit length followed by the bytes.
    private static bool ReadString(ref ReadOnlySpan<byte> blob, out ReadOnlySpan<byte> value)
    {
        value = default;
        if (blob.Length < sizeof(uint))
            return false;
        var length = BinaryPrimitives.ReadUInt32BigEndian(blob);
        blob = blob[sizeof(uint)..];
        if (length > blob.Length)
            return false;
        value = blob[..(int)length];
        blob = blob[(int)length..];
        return true;
    }

    private static bool ReadPositiveMpint(ref ReadOnlySpan<byte> blob) =>
        ReadString(ref blob, out var value) &&
        !value.IsEmpty &&
        (value[0] & 0x80) == 0 &&
        (value[0] != 0 || (value.Length > 1 && (value[1] & 0x80) != 0));

    // OpenSSH emits an uncompressed SEC1 point. Check the curve identifier and
    // encoded length, but leave point-on-curve checks to SSH implementations.
    private static bool ReadEcPoint(ref ReadOnlySpan<byte> blob, ReadOnlySpan<byte> curve, int length) =>
        ReadString(ref blob, out var wireCurve) &&
        wireCurve.SequenceEqual(curve) &&
        ReadString(ref blob, out var point) &&
        point.Length == length &&
        point[0] == 4;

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
