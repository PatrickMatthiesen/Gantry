using System.Text;
using Gantry.Core.Ir;

namespace Gantry.Transport.Ssh;

internal static class ShellProtocol
{
    internal const int PowerShellPayloadChunkSize = 12 * 1024;

    internal const string WindowsInitialization =
        "[Console]::InputEncoding = [Text.UTF8Encoding]::new($false); " +
        "[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false); " +
        "$OutputEncoding = [Console]::OutputEncoding; $ProgressPreference = 'SilentlyContinue'; ";

    internal static string Build(ShellKind shell, ShellCommand command, string? workingDirectory, string nonce, bool input = false)
    {
        ArgumentNullException.ThrowIfNull(command.Script);
        if (command.Script.Contains('\0'))
            throw new ArgumentException("A shell script cannot contain NUL.", nameof(command));
        if (workingDirectory?.Contains('\0') == true)
            throw new ArgumentException("A working directory cannot contain NUL.", nameof(workingDirectory));

        var environment = command.Environment?.ToArray() ?? [];
        foreach (var (name, value) in environment)
        {
            if (!IsEnvironmentName(name))
                throw new ArgumentException("The command contains an invalid environment variable name.", nameof(command));
            if (value is null || value.Contains('\0'))
                throw new ArgumentException("The command contains an invalid environment variable value.", nameof(command));
        }

        return shell == ShellKind.Sh
            ? BuildSh(command.Script, environment, workingDirectory, nonce, input, command.PreserveShellState == true)
            : BuildPowerShell(command.Script, environment, workingDirectory, nonce, input);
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

    private static bool IsEnvironmentName(string name) => name.Length > 0 &&
        (char.IsAsciiLetter(name[0]) || name[0] == '_') &&
        name.All(character => char.IsAsciiLetterOrDigit(character) || character == '_');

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
        return $$"""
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
    }

    private static string BuildPowerShell(string script, KeyValuePair<string, string>[] environment, string? directory,
        string nonce, bool input)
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
        return $"[Console]::Write(([char]30 + '{nonce}:out' + [char]31)); " +
            "$__gantryStatus = $null; $__gantryCwd = $null; $__gantryErr = $null; " +
            "$__gantryOldError = [Console]::Error; $__gantryDirectError = [IO.StringWriter]::new(); " +
            "try { [Console]::SetError($__gantryDirectError); $__gantryErr = (New-TemporaryFile -ErrorAction Stop).FullName; " +
            ". { try { " + setup + "$global:LASTEXITCODE = 0; " +
            $". ([scriptblock]::Create({expression})); " +
            "$__gantrySuccess = $?; " +
            "if ($LASTEXITCODE -ne 0) { $__gantryStatus = $LASTEXITCODE } " +
            "elseif ($__gantrySuccess) { $__gantryStatus = 0 } else { $__gantryStatus = 1 } " +
            "} catch { $__gantryStatus = 1; Write-Error -ErrorRecord $_ -ErrorAction Continue } } 2> $__gantryErr " +
            "| Out-Default } catch { $__gantryStatus = 125 } finally { [Console]::SetError($__gantryOldError); " + cleanup +
            $"[Console]::Write(([char]30 + '{nonce}:err' + [char]31)); " +
            "[Console]::Write($__gantryDirectError.ToString()); $__gantryDirectError.Dispose(); " +
            "if ($null -ne $__gantryErr) { try { $__gantryErrorText = Get-Content -LiteralPath $__gantryErr -Raw " +
            "-ErrorAction Stop; [Console]::Write($__gantryErrorText); " +
            "if ($__gantryStatus -eq 0 -and $__gantryErrorText) { $__gantryStatus = 1 } " +
            "} finally { Remove-Item -LiteralPath $__gantryErr -Force -ErrorAction SilentlyContinue } }; " +
            $"if ($null -ne $__gantryStatus) {{ [Console]::Write(([char]30 + '{nonce}:exit:' + " +
            "[string]$__gantryStatus + [char]31)) } }\n";
    }

    private static string PowerShellString(string value) => "(" + string.Join(" + [char]10 + ",
        value.Split('\n').Select(part => string.Join(" + [char]13 + ", part.Split('\r').Select(QuotePowerShell)))) + ")";
}
