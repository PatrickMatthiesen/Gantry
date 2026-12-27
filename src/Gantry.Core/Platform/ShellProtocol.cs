using System.Globalization;
using System.Text;
using Gantry.Core.Ir;

namespace Gantry.Core.Platform;

internal static class ShellProtocol
{
    internal const int PowerShellPayloadChunkSize = 12 * 1024;
    internal const int WinRmDiagnosticLimit = 1024 * 1024;

    // Compile only this fixed source once, before running any user commands. A
    // PowerShell class would need the busy runspace when a worker writes to Console.Error.
    // Override WriteLine(string) to avoid .NET Framework copying the entire line
    // into a temporary char[] before the writer can check its length.
    // Avoid Out-String's expansion of the calling script. Even reading
    // FullyQualifiedErrorId on 5.1 can copy the entire ID before we can bound it.
    // TextWriter's composite overloads call String.Format first. AppendFormat
    // writes to the capped builder instead. Small appends can exceed MaxCapacity,
    // so check the resulting length as well as handling capacity exceptions.
    // ICustomFormatter sees only referenced arguments. Returning null delegates
    // their rendering to .NET, while an empty string skips an oversized conversion.
    internal static readonly string WinRmWriterDefinition = $$"""
        try { Add-Type -ErrorAction Stop -TypeDefinition '
        using System.Text;
        public sealed class GantryDiagnosticWriter : System.IO.TextWriter, System.IFormatProvider, System.ICustomFormatter {
            private readonly StringBuilder buffer = new StringBuilder(16, {{WinRmDiagnosticLimit}});
            public bool Exceeded { get; private set; }
            public int Length { get { return buffer.Length; } }
            public override Encoding Encoding { get { return Encoding.Unicode; } }
            public override string ToString() { return buffer.ToString(); }
            private bool CanAppend(int count) {
                if (count > buffer.MaxCapacity - buffer.Length) Exceeded = true;
                return !Exceeded;
            }
            public void WriteErrorRecord(System.Management.Automation.ErrorRecord record) {
                if (Exceeded) return;
                WriteLine(record.ToString());
                if (Exceeded) return;
                var category = record.CategoryInfo.Category;
                if (category != System.Management.Automation.ErrorCategory.NotSpecified) {
                    Write("CategoryInfo: ");
                    WriteLine(category.ToString());
                }
                var details = record.ErrorDetails;
                if (details != null && !string.IsNullOrEmpty(details.RecommendedAction)) {
                    Write("Recommendation: ");
                    WriteLine(details.RecommendedAction);
                }
            }
            public override void Write(char value) {
                if (CanAppend(1)) buffer.Append(value);
            }
            public override void Write(string value) {
                if (value != null && CanAppend(value.Length)) buffer.Append(value);
            }
            public override void WriteLine(string value) {
                Write(value); Write(NewLine);
            }
            public override void Write(char[] value, int index, int count) {
                if (CanAppend(count)) buffer.Append(value, index, count);
            }
            private bool CanConvert(object value) {
                var text = value as StringBuilder;
                return text == null || CanAppend(text.Length);
            }
            public override void Write(object value) {
                if (!Exceeded && CanConvert(value)) base.Write(value);
            }
            public override void WriteLine(object value) {
                Write(value);
                Write(NewLine);
            }
            object System.IFormatProvider.GetFormat(System.Type type) {
                return type == typeof(System.ICustomFormatter) ? this : FormatProvider.GetFormat(type);
            }
            string System.ICustomFormatter.Format(string format, object value, System.IFormatProvider provider) {
                return !Exceeded && CanConvert(value) ? null : string.Empty;
            }
            private void WriteFormat(bool line, string format, params object[] args) {
                if (Exceeded) return;
                if (format != null && format.Length > buffer.MaxCapacity) {
                    Exceeded = true;
                    return;
                }
                int start = buffer.Length;
                try {
                    var provider = args != null && System.Array.Exists(args, a => a is StringBuilder)
                        ? (System.IFormatProvider)this : FormatProvider;
                    buffer.AppendFormat(provider, format, args);
                } catch (System.ArgumentOutOfRangeException) {
                    Exceeded = true;
                    return;
                } catch {
                    buffer.Length = start;
                    throw;
                }
                if (CanAppend(0) && line) Write(NewLine);
            }
            public override void Write(string f, object a) { WriteFormat(false, f, a); }
            public override void Write(string f, object a, object b) { WriteFormat(false, f, a, b); }
            public override void Write(string f, object a, object b, object c) { WriteFormat(false, f, a, b, c); }
            public override void Write(string f, params object[] args) { WriteFormat(false, f, args); }
            public override void WriteLine(string f, object a) { WriteFormat(true, f, a); }
            public override void WriteLine(string f, object a, object b) { WriteFormat(true, f, a, b); }
            public override void WriteLine(string f, object a, object b, object c) { WriteFormat(true, f, a, b, c); }
            public override void WriteLine(string f, params object[] args) { WriteFormat(true, f, args); }
        }
        ' } catch { exit 1 };
        """.ReplaceLineEndings(" ");

    internal const string WindowsInitialization =
        "[Console]::InputEncoding = [Text.UTF8Encoding]::new($false); " +
        "[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false); " +
        "$OutputEncoding = [Console]::OutputEncoding; $ProgressPreference = 'SilentlyContinue'; ";

    internal static string Build(ShellKind shell, ShellCommand command, string? workingDirectory, string nonce,
        bool input = false, bool inMemoryPowerShellErrors = false, bool rejectCaseInsensitiveEnvironmentDuplicates = false)
    {
        ArgumentNullException.ThrowIfNull(command.Script);
        if (command.Script.Contains('\0'))
            throw new ArgumentException("A shell script cannot contain NUL.", nameof(command));
        if (workingDirectory?.Contains('\0') == true)
            throw new ArgumentException("A working directory cannot contain NUL.", nameof(workingDirectory));

        var environment = command.Environment?.ToArray() ?? [];
        if (rejectCaseInsensitiveEnvironmentDuplicates &&
            environment.Select(pair => pair.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count() != environment.Length)
            throw new ArgumentException("The command contains duplicate Windows environment variable names.", nameof(command));

        foreach (var (name, value) in environment)
        {
            if (!ShellCommand.IsValidEnvironmentName(name))
                throw new ArgumentException("The command contains an invalid environment variable name.", nameof(command));
            if (value is null || value.Contains('\0'))
                throw new ArgumentException("The command contains an invalid environment variable value.", nameof(command));
        }

        return shell == ShellKind.Sh
            ? BuildSh(command.Script, environment, workingDirectory, nonce, input, command.PreserveShellState == true)
            : BuildPowerShell(command.Script, environment, workingDirectory, nonce, input, inMemoryPowerShellErrors);
    }

    internal static string PayloadDelimiter(string nonce) => "__gantry_payload_" + nonce;

    internal static string QuoteSh(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";
    internal static string QuotePowerShell(string value)
    {
        var literal = new StringBuilder(value.Length + 2).Append('\'');
        foreach (var character in value)
        {
            if (character is '\'' or '\u2018' or '\u2019' or '\u201a' or '\u201b')
                literal.Append(character);
            literal.Append(character);
        }
        return literal.Append('\'').ToString();
    }

    private static string BuildSh(string script, KeyValuePair<string, string>[] environment, string? directory,
        string nonce, bool input, bool preserveShellState)
    {
        var delimiter = input ? PayloadDelimiter(nonce) : "";
        var operation = new StringBuilder();
        var stateful = preserveShellState && environment.Length == 0 && directory is null && !input;
        operation.Append(stateful ? "if {\n" : "(\n");
        if (directory is not null)
            operation.Append("cd -- ").Append(QuoteSh(directory)).Append(" || exit $?\n");
        foreach (var (name, value) in environment)
            operation.Append("export ").Append(name).Append('=').Append(QuoteSh(value)).Append(" || exit $?\n");
        operation.Append("eval ").Append(QuoteSh(script));
        operation.Append(stateful ? "\n}" : "\n)")
            .Append(input ? " <<'" + delimiter + "'" : " </dev/null")
            .Append(" 2>&9 8<&- 9>&-");
        if (stateful)
            operation.Append("; then __gantry_status=0; else __gantry_status=$?; fi");

        // Read and write descriptors keep the stderr file accessible after unlinking it.
        // The command cannot consume the shell's input, including later frame commands.
        // An unguarded subshell honors errexit. Guard in-place commands to keep the interpreter alive.
        FormattableString frame = $$"""
            {
            printf '\036%s:out\037' '{{nonce}}'
            if __gantry_err=$(command mktemp /tmp/gantry.XXXXXXXXXX); then
              exec 8<"$__gantry_err" 9>"$__gantry_err"
              command rm -f -- "$__gantry_err"
            {{(stateful ? "" : "  set +e")}}
            {{operation}}
            {{delimiter}}
            {{(stateful ? "  set +e" : "  __gantry_status=$?")}}
              exec 9>&-
              printf '\036%s:err\037' '{{nonce}}'
              command cat <&8
              exec 8<&-
            else
              __gantry_status=125
              printf '\036%s:err\037%s' '{{nonce}}' 'Could not capture stderr.'
            fi
            printf '\036%s:exit:%s\037' '{{nonce}}' "$__gantry_status"
            unset __gantry_err __gantry_status
            }

            """;
        // Normalize the template before formatting so caller-supplied line endings survive.
        return string.Format(CultureInfo.InvariantCulture, frame.Format.ReplaceLineEndings("\n"), frame.GetArguments());
    }

    private static string BuildPowerShell(string script, KeyValuePair<string, string>[] environment, string? directory,
        string nonce, bool input, bool inMemoryErrors)
    {
        var setup = new StringBuilder();
        var cleanup = new StringBuilder();
        if (directory is not null)
        {
            setup.Append("$__gantryCwd = Get-Location; Set-Location -LiteralPath ")
                .Append(PowerShellString(directory)).Append(" -ErrorAction Stop; ");
            cleanup.Append("if ($null -ne $__gantryCwd) { Set-Location -LiteralPath $__gantryCwd.Path }; ");
        }

        if (environment.Length > 0)
        {
            setup.Append("$__gantryEnv = @{}; ");
            foreach (var (name, value) in environment)
            {
                var key = QuotePowerShell(name);
                setup.Append("$__gantryEnv[").Append(key).Append("] = [Environment]::GetEnvironmentVariable(")
                    .Append(key).Append("); [Environment]::SetEnvironmentVariable(")
                    .Append(key).Append(", ").Append(PowerShellString(value)).Append("); ");
            }
            cleanup.Append("foreach ($__gantryKey in $__gantryEnv.Keys) { " +
                "[Environment]::SetEnvironmentVariable($__gantryKey, $__gantryEnv[$__gantryKey]) }; ");
        }

        var expression = PowerShellString(script);
        if (input)
            setup.Append($"$__gantryPayloadReady = ([char]30 + '{nonce}:input' + [char]31); ");
        // WinRM may terminate the interpreter without running finally. Keep diagnostics
        // in memory on that transport, and pass success objects through the normal formatter.
        var directWriter = inMemoryErrors ? "[GantryDiagnosticWriter]" : "[IO.StringWriter]";
        var initializeErrors = inMemoryErrors
            ? "$__gantryErr = [GantryDiagnosticWriter]::new(); "
            : "$__gantryErr = (New-TemporaryFile -ErrorAction Stop).FullName; ";
        var captureErrors = inMemoryErrors
            ? "2>&1 | ForEach-Object { if ($_ -is [System.Management.Automation.ErrorRecord]) { " +
              "if (!$__gantryDirectError.Exceeded) { $__gantryErr.WriteErrorRecord($_) } " +
              "} else { ,$_ } } "
            : "2> $__gantryErr ";
        var emitErrors = inMemoryErrors
            ? "if ($__gantryDirectError.Exceeded -or $__gantryErr.Exceeded) { $__gantryStatus = 'diagnostic-limit' } " +
              "else { [Console]::Write($__gantryDirectError.ToString()); [Console]::Write($__gantryErr.ToString()); " +
              "if ($__gantryStatus -eq 0 -and $__gantryErr.Length -ne 0) { $__gantryStatus = 1 } }; " +
              "$__gantryDirectError = $null; $__gantryErr = $null; "
            : "[Console]::Write($__gantryDirectError.ToString()); $__gantryDirectError.Dispose(); " +
              "if ($null -ne $__gantryErr) { try { $__gantryErrorText = Get-Content -LiteralPath $__gantryErr -Raw " +
              "-ErrorAction Stop; [Console]::Write($__gantryErrorText); " +
              "if ($__gantryStatus -eq 0 -and $__gantryErrorText) { $__gantryStatus = 1 } " +
              "} finally { Remove-Item -LiteralPath $__gantryErr -Force -ErrorAction SilentlyContinue } }; ";
        return $"[Console]::Write(([char]30 + '{nonce}:out' + [char]31)); " +
            "$__gantryStatus = $null; $__gantryCwd = $null; $__gantryErr = $null; " +
            $"$__gantryOldError = [Console]::Error; $__gantryDirectError = {directWriter}::new(); " +
            "try { [Console]::SetError($__gantryDirectError); " + initializeErrors +
            ". { try { " + setup + "$global:LASTEXITCODE = 0; " +
            $". ([scriptblock]::Create({expression})); " +
            "$__gantrySuccess = $?; " +
            "if ($LASTEXITCODE -ne 0) { $__gantryStatus = $LASTEXITCODE } " +
            "elseif ($__gantrySuccess) { $__gantryStatus = 0 } else { $__gantryStatus = 1 } " +
            "} catch { $__gantryStatus = 1; Write-Error -ErrorRecord $_ -ErrorAction Continue } } " + captureErrors +
            "| Out-Default } catch { $__gantryStatus = 125 } finally { [Console]::SetError($__gantryOldError); " + cleanup +
            $"[Console]::Write(([char]30 + '{nonce}:err' + [char]31)); " +
            emitErrors +
            $"if ($null -ne $__gantryStatus) {{ [Console]::Write(([char]30 + '{nonce}:exit:' + " +
            "[string]$__gantryStatus + [char]31)) } }\n";
    }

    private static string PowerShellString(string value) => "(" + string.Join(" + [char]10 + ",
        value.Split('\n').Select(part => string.Join(" + [char]13 + ", part.Split('\r').Select(QuotePowerShell)))) + ")";
}
