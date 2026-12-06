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
    /// decoded blob, regardless of comment or recognized existing key options. A matching key with ambiguous options
    /// fails without changing the file. An empty list preserves existing content.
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
            return RemoveFile(builder, path, stepName);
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
            return RemoveFile(builder, path, stepName);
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
            return RemoveFile(builder, path, stepName);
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

    private static ValueRef<ChangeResult> RemoveFile(StepBuilder builder, string path, string name)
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
        var requested = identities.ToHashSet();
        var pending = new HashSet<(string Type, string Blob)>(requested);
        var unread = existing.Span;
        var lineNumber = 0;
        while (!unread.IsEmpty && requested.Count > 0)
        {
            lineNumber++;
            var newline = unread.IndexOf((byte)'\n');
            var line = newline < 0 ? unread : unread[..newline];
            unread = newline < 0 ? [] : unread[(newline + 1)..];
            // SSH lines are LF-delimited, optionally terminated by CR before LF.
            if (!line.IsEmpty && line[^1] == (byte)'\r')
                line = line[..^1];
            var nul = line.IndexOf((byte)0);
            if (nul >= 0)
                line = line[..nul];
            line = TrimKeyWhitespace(line);
            if (line.IsEmpty || line[0] == (byte)'#')
                continue;

            // A valid key starts either at the first field or after a single options field.
            // Stop at an unrelated valid key before inspecting its comment.
            var first = ReadKeyField(ref line, quoted: true, out var inQuote);
            var second = ReadKeyField(ref line);
            if (ExistingKeyIdentity(first, second) is { } bare)
            {
                pending.Remove(bare);
                continue;
            }
            var third = ReadKeyField(ref line);
            if (ExistingKeyIdentity(second, third) is { } withOptions)
            {
                if (requested.Contains(withOptions) && !ValidKeyOptions(first))
                    throw AmbiguousKeyOptions(lineNumber);
                pending.Remove(withOptions);
                continue;
            }

            // Malformed options may contain whitespace between fields or an unclosed quote.
            // In either case, fail rather than append an unrestricted matching key.
            if (inQuote)
            {
                ReadKeyField(ref first);
                if (ContainsRequestedIdentity(first, requested))
                    throw AmbiguousKeyOptions(lineNumber);
            }
            else if (ContainsRequestedIdentity(line, requested, third))
                throw AmbiguousKeyOptions(lineNumber);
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

    private static bool ContainsRequestedIdentity(ReadOnlySpan<byte> line,
        HashSet<(string Type, string Blob)> requested, scoped ReadOnlySpan<byte> previous = default)
    {
        while (!line.IsEmpty)
        {
            var next = ReadKeyField(ref line);
            if (ExistingKeyIdentity(previous, next) is { } identity && requested.Contains(identity))
                return true;
            previous = next;
        }
        return false;
    }

    private static InvalidOperationException AmbiguousKeyOptions(int lineNumber) =>
        new($"A requested key has unrecognized or malformed authorized_keys options on line {lineNumber}.");

    private static bool NormalizeExistingCString(ref ReadOnlySpan<byte> value)
    {
        // OpenSSH accepts a single terminal NUL in wire C-strings, but no embedded NUL.
        if (!value.IsEmpty && value[^1] == 0)
            value = value[..^1];
        return !value.Contains((byte)0);
    }

    private static string? NormalizeExistingKeyType(ReadOnlySpan<byte> type)
    {
        if (!NormalizeExistingCString(ref type))
            return null;
        return Encoding.ASCII.GetString(type) switch
        {
            "rsa-sha2-256" or "rsa-sha2-512" => "ssh-rsa",
            "rsa-sha2-256-cert-v01@openssh.com" or "rsa-sha2-512-cert-v01@openssh.com" => "ssh-rsa-cert-v01@openssh.com",
            "webauthn-sk-ecdsa-sha2-nistp256@openssh.com" => "sk-ecdsa-sha2-nistp256@openssh.com",
            var other => other
        };
    }

    private static (string Type, string Blob)? ExistingKeyIdentity(ReadOnlySpan<byte> type, ReadOnlySpan<byte> blob)
    {
        var name = NormalizeExistingKeyType(type);
        if (name is null)
            return null;
        // OpenSSH's base64 decoder ignores ASCII whitespace, including vertical tab and form feed.
        var encoded = string.Concat(Encoding.ASCII.GetString(blob).Where(c => c is not (' ' or '\t' or '\r' or '\n' or '\v' or '\f')));
        var bytes = new byte[encoded.Length];
        if (!Convert.TryFromBase64String(encoded, bytes, out var written) ||
            Convert.ToBase64String(bytes, 0, written) != encoded)
            return null;
        var wire = bytes.AsSpan(0, written);
        var normalized = NormalizeExistingKeyBlob(name, wire);
        if (normalized is not null)
            return (name, Convert.ToBase64String(normalized));
        return ValidCertificateBlob(name, wire)
            ? (name, Convert.ToBase64String(wire)) : null;
    }

    private static byte[]? NormalizeExistingKeyBlob(string type, ReadOnlySpan<byte> blob)
    {
        var fields = blob;
        if (!ReadString(ref fields, out var wireType) || NormalizeExistingKeyType(wireType) != type)
            return null;
        using var output = new MemoryStream();
        WriteWireString(output, Encoding.ASCII.GetBytes(type));
        return ReadKeyFields(type, ref fields, existing: true, canonical: output) && fields.IsEmpty
            ? output.ToArray() : null;
    }

    private static void WriteWireString(Stream output, ReadOnlySpan<byte> value)
    {
        Span<byte> length = stackalloc byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)value.Length);
        output.Write(length);
        output.Write(value);
    }

    private static bool NormalizePositiveMpint(ref ReadOnlySpan<byte> value)
    {
        if (value.IsEmpty || (value[0] & 0x80) != 0)
            return false;
        while (value.Length > 1 && value[0] == 0 && (value[1] & 0x80) == 0)
            value = value[1..];
        return value[0] != 0 || value.Length > 1;
    }

    private static bool ValidKeyTextBlob(string type, string blob)
    {
        var bytes = new byte[blob.Length];
        return Convert.TryFromBase64String(blob, bytes, out var written) &&
            Convert.ToBase64String(bytes, 0, written) == blob &&
            ValidKeyBlob(type, bytes.AsSpan(0, written));
    }

    private static bool ValidKeyOptions(ReadOnlySpan<byte> field)
    {
        // Recognize OpenSSH option names and field syntax only, not option values or policy.
        while (!field.IsEmpty)
        {
            var separator = field.IndexOfAny((byte)'=', (byte)',');
            var name = Encoding.ASCII.GetString(separator < 0 ? field : field[..separator]).ToLowerInvariant();
            field = separator < 0 ? [] : field[separator..];
            switch (name)
            {
                case "restrict" or "cert-authority" or "agent-forwarding" or "no-agent-forwarding" or
                    "port-forwarding" or "no-port-forwarding" or "pty" or "no-pty" or "user-rc" or
                    "no-user-rc" or "x11-forwarding" or "no-x11-forwarding" or "touch-required" or "no-touch-required" or
                    "verify-required" or "no-verify-required":
                    break;
                case "command" or "environment" or "expiry-time" or "from" or "permitlisten" or
                    "permitopen" or "principals" or "tunnel":
                    if (!field.StartsWith("=\""u8))
                        return false;
                    var i = 2;
                    for (; i < field.Length; i++)
                    {
                        if (field[i] == (byte)'\\' && i + 1 < field.Length && field[i + 1] == (byte)'"')
                            i++;
                        else if (field[i] == (byte)'"')
                            break;
                    }
                    if (i == field.Length)
                        return false;
                    field = field[(i + 1)..];
                    break;
                default:
                    return false;
            }
            if (field.IsEmpty)
                return true;
            if (field[0] != (byte)',')
                return false;
            field = field[1..];
        }
        return false;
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
        return ReadKeyFields(type, ref blob) && blob.IsEmpty;
    }

    private static bool ReadKeyFields(string type, ref ReadOnlySpan<byte> blob, bool existing = false,
        Stream? canonical = null)
    {
        var valid = type switch
        {
            "ssh-rsa" => ReadPositiveMpint(ref blob, existing, canonical) && ReadPositiveMpint(ref blob, existing, canonical),
            "ssh-dss" => ReadPositiveMpint(ref blob, existing, canonical) && ReadPositiveMpint(ref blob, existing, canonical) &&
                ReadPositiveMpint(ref blob, existing, canonical) && ReadPositiveMpint(ref blob, existing, canonical),
            "ssh-ed25519" or "sk-ssh-ed25519@openssh.com" => ReadEd25519Key(ref blob, canonical),
            "ecdsa-sha2-nistp256" or "sk-ecdsa-sha2-nistp256@openssh.com" =>
                ReadEcPoint(ref blob, "nistp256"u8, 65, existing, canonical),
            "ecdsa-sha2-nistp384" => ReadEcPoint(ref blob, "nistp384"u8, 97, existing, canonical),
            "ecdsa-sha2-nistp521" => ReadEcPoint(ref blob, "nistp521"u8, 133, existing, canonical),
            _ => false
        };
        if (!valid || !type.StartsWith("sk-", StringComparison.Ordinal))
            return valid;
        if (!ReadString(ref blob, out var application) ||
            (existing && !NormalizeExistingCString(ref application)) || application.IsEmpty || application.Contains((byte)0))
            return false;
        if (canonical is not null)
            WriteWireString(canonical, application);
        return true;
    }

    // Recognize certificate wire envelopes only when scanning existing entries. A certificate
    // never matches a bare key declaration, even when it contains the same public key.
    private static bool ValidCertificateBlob(string type, ReadOnlySpan<byte> blob)
    {
        const string suffix = "-cert-v01@openssh.com";
        if (!type.EndsWith(suffix, StringComparison.Ordinal) ||
            !ReadString(ref blob, out var wireType) || NormalizeExistingKeyType(wireType) != type ||
            !ReadString(ref blob, out _)) // nonce
            return false;
        var keyType = type[..^suffix.Length];
        if (keyType.StartsWith("sk-", StringComparison.Ordinal))
            keyType += "@openssh.com";
        if (!ReadKeyFields(keyType, ref blob, existing: true) || blob.Length < 12 ||
            BinaryPrimitives.ReadUInt32BigEndian(blob[8..]) is not (1 or 2))
            return false;
        blob = blob[12..]; // serial and certificate type
        if (!ReadString(ref blob, out _) || !ReadString(ref blob, out var principals) ||
            !ValidWireStringList(principals, paired: false) || blob.Length < 16)
            return false;
        blob = blob[16..]; // validity timestamps
        if (!ReadString(ref blob, out var critical) || !ValidWireStringList(critical, paired: true) ||
            !ReadString(ref blob, out var extensions) || !ValidWireStringList(extensions, paired: true) ||
            !ReadString(ref blob, out _) || // reserved
            !ReadString(ref blob, out var signingKey) || !ReadString(ref blob, out var signature) || !blob.IsEmpty)
            return false;

        var signingFields = signingKey;
        if (!ReadString(ref signingFields, out var signingType))
            return false;
        var signingName = NormalizeExistingKeyType(signingType);
        // Signature formats vary by algorithm. Only the outer wire string matters for
        // recognizing the certificate's comment boundary, not signature verification.
        return signingName is not null && NormalizeExistingKeyBlob(signingName, signingKey) is not null &&
            !signature.IsEmpty;
    }

    private static bool ValidWireStringList(ReadOnlySpan<byte> blob, bool paired)
    {
        while (!blob.IsEmpty)
        {
            if (!ReadString(ref blob, out _) || (paired && !ReadString(ref blob, out _)))
                return false;
        }
        return true;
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

    private static bool ReadPositiveMpint(ref ReadOnlySpan<byte> blob, bool existing, Stream? canonical)
    {
        if (!ReadString(ref blob, out var value))
            return false;
        // Existing keys can contain redundant positive mpint sign bytes. Declarations cannot.
        var valid = existing ? NormalizePositiveMpint(ref value) : !value.IsEmpty &&
            (value[0] & 0x80) == 0 &&
            (value[0] != 0 || (value.Length > 1 && (value[1] & 0x80) != 0));
        if (valid && canonical is not null)
            WriteWireString(canonical, value);
        return valid;
    }

    private static bool ReadEd25519Key(ref ReadOnlySpan<byte> blob, Stream? canonical)
    {
        if (!ReadString(ref blob, out var key) || key.Length != 32)
            return false;
        if (canonical is not null)
            WriteWireString(canonical, key);
        return true;
    }

    // OpenSSH emits an uncompressed SEC1 point. Check the curve identifier and
    // encoded length, but leave point-on-curve checks to SSH implementations.
    private static bool ReadEcPoint(ref ReadOnlySpan<byte> blob, ReadOnlySpan<byte> curve, int length,
        bool existing, Stream? canonical)
    {
        if (!ReadString(ref blob, out var wireCurve) || (existing && !NormalizeExistingCString(ref wireCurve)) ||
            !wireCurve.SequenceEqual(curve) || !ReadString(ref blob, out var point) || point.Length != length || point[0] != 4)
            return false;
        if (canonical is not null)
        {
            WriteWireString(canonical, wireCurve);
            WriteWireString(canonical, point);
        }
        return true;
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
