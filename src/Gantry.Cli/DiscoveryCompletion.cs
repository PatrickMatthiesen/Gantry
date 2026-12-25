using System.Reflection;
using Gantry.Host;
using Spectre.Console.Cli;

namespace Gantry.Cli;

internal static class DiscoveryCompletion
{
    public static IReadOnlyList<string> Shells { get; } = ["bash", "zsh", "fish", "powershell"];

    private static readonly CompletionCommand[] Commands =
    [
        new("add", null, () => ["module", "package", "project", "skills", "template"]),
        new("add module", typeof(AddModuleOptions)),
        new("add package", typeof(AddPackageOptions)),
        new("add project", typeof(AddProjectOptions)),
        new("add skills", typeof(AddSkillsOptions)),
        new("add template", typeof(AddTemplateOptions), () =>
            ScaffoldProjectTemplates.Catalog.Select(template => template.Info.Name).ToArray()),
        new("apply", typeof(ApplyOptions)),
        new("capabilities", typeof(DiscoveryOptions)),
        new("check", typeof(CheckOptions)),
        new("completion", typeof(DiscoveryCompletionOptions), () => [.. Shells, "pwsh"]),
        new("docs", typeof(DiscoveryDocsOptions), () => DiscoveryCatalog.Modules
            .SelectMany(module => module.Operations.Select(module.LookupName))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()),
        new("doctor", typeof(DoctorOptions)),
        new("init", typeof(InitOptions)),
        new("inventory", typeof(InventoryOptions)),
        new("list", typeof(SolutionOptions)),
        new("modules", typeof(DiscoveryOptions)),
        new("ping", typeof(DiagnosticsOptions)),
        new("plan", typeof(PlanOptions)),
        new("schema", typeof(DiscoverySchemaOptions), () => [.. DiscoverySchemas.Names]),
        new("show", typeof(ShowOptions)),
        new("templates", typeof(TemplatesOptions), () => ["update"]),
        new("templates update", typeof(TemplatesOptions)),
        new("update", null)
    ];

    public static string Script(string shell)
    {
        var root = string.Join(' ', Commands.Select(command => command.Path).Where(path => !path.Contains(' ')));
        var entries = Commands.Select(command => new CompletionEntry(command.Path, Options(command.Settings),
            command.Positional?.Invoke() ?? [])).ToArray();
        var script = shell switch
        {
            "bash" => Bash(root, entries),
            "zsh" => Zsh(root, entries),
            "fish" => Fish(entries),
            "powershell" => PowerShell(root, entries),
            _ => throw new ArgumentOutOfRangeException(nameof(shell))
        };
        return script.ReplaceLineEndings("\n") + "\n";
    }

    private static CompletionOption[] Options(Type? settings) =>
    [
        new("--help", null),
        new("-h", null),
        .. (settings?.GetProperties() ?? []).Select(property => property.GetCustomAttribute<CommandOptionAttribute>())
            .OfType<CommandOptionAttribute>().Where(option => !option.IsHidden)
            .SelectMany(option => option.LongNames.Select(name => new CompletionOption($"--{name}", option.ValueName))
                .Concat(option.ShortNames.Select(name => new CompletionOption($"-{name}", option.ValueName))))
            .OrderBy(option => option.Name, StringComparer.Ordinal)
    ];

    private static string Cases(CompletionEntry[] entries) => string.Join('\n', entries.Select(entry =>
        $"            '{entry.Path}') candidates='{entry.Flags}'; positional='{entry.Values}' ;;"));

    private static string ValueOptions(CompletionEntry[] entries, Func<CompletionOption, bool> predicate) =>
        string.Join('|', entries.SelectMany(entry => entry.Options.Where(predicate).Select(option => $"'{entry.Path}:{option.Name}'")));

    private static string Bash(string root, CompletionEntry[] entries) => $$"""
        _gantry_complete() {
            local current="${COMP_WORDS[COMP_CWORD]:-}" command="${COMP_WORDS[1]:-}"
            local candidates positional='' previous='' start=2 index candidate
            COMPREPLY=()
            if (( COMP_CWORD <= 1 )); then
                candidates='{{root}} --help --version -h -v'
            else
                if [[ ( $command == add || $command == templates ) && $COMP_CWORD -gt 2 && ${COMP_WORDS[2]} != -* ]]; then
                    command="$command ${COMP_WORDS[2]}"
                    start=3
                fi
                previous="${COMP_WORDS[COMP_CWORD-1]}"
                case "$command:$previous" in
                    {{ValueOptions(entries, option => option.Value == "PATH")}})
                        while IFS= read -r candidate; do COMPREPLY+=("$candidate"); done < <(compgen -f -- "$current")
                        return ;;
                    {{ValueOptions(entries, option => option.Value is not (null or "PATH"))}}) return ;;
                esac
                case "$command" in
        {{Cases(entries)}}
                    *) return ;;
                esac
                for (( index=start; index<COMP_CWORD; index++ )); do
                    if [[ ${COMP_WORDS[index]} != -* ]]; then positional=''; break; fi
                done
                candidates="$candidates $positional"
            fi
            while IFS= read -r candidate; do COMPREPLY+=("$candidate"); done < <(compgen -W "$candidates" -- "$current")
        }
        complete -o filenames -F _gantry_complete gantry
        """;

    private static string Zsh(string root, CompletionEntry[] entries) => $$"""
        _gantry_complete() {
            local command="${words[2]}" candidates positional='' previous='' start=3 index
            if (( CURRENT <= 2 )); then
                candidates='{{root}} --help --version -h -v'
            else
                if [[ ( $command == add || $command == templates ) && $CURRENT -gt 3 && ${words[3]} != -* ]]; then
                    command="$command ${words[3]}"
                    start=4
                fi
                previous="${words[CURRENT-1]}"
                case "$command:$previous" in
                    {{ValueOptions(entries, option => option.Value == "PATH")}}) _files; return ;;
                    {{ValueOptions(entries, option => option.Value is not (null or "PATH"))}}) return ;;
                esac
                case "$command" in
        {{Cases(entries)}}
                    *) return ;;
                esac
                for (( index=start; index<CURRENT; index++ )); do
                    if [[ ${words[index]} != -* ]]; then positional=''; break; fi
                done
                candidates="$candidates $positional"
            fi
            compadd -- ${=candidates}
        }
        compdef _gantry_complete gantry
        """;

    private static string Fish(CompletionEntry[] entries)
    {
        var lines = new List<string>
        {
            "function __gantry_completion_context",
            "    set -l words (commandline -opc)",
            "    set -l path $words[2]",
            "    set -l start 3",
            "    if contains -- \"$path\" add templates; and set -q words[3]; and not string match -q -- '-*' $words[3]",
            "        set path \"$path $words[3]\"",
            "        set start 4",
            "    end",
            "    test \"$path\" = \"$argv[1]\"; or return 1",
            "    if test \"$argv[2]\" = positional",
            "        for word in $words[$start..-1]",
            "            string match -q -- '-*' $word; or return 1",
            "        end",
            "    end",
            "end",
            "complete -c gantry -f",
            "complete -c gantry -n \"__gantry_completion_context ''\" -l help -s h -l version -s v"
        };
        foreach (var entry in entries)
        {
            if (!entry.Path.Contains(' '))
                lines.Add($"complete -c gantry -n \"__gantry_completion_context ''\" -a '{entry.Path}'");
            foreach (var option in entry.Options)
            {
                var flag = option.Name.StartsWith("--", StringComparison.Ordinal) ? $"-l {option.Name[2..]}" : $"-s {option.Name[1..]}";
                var valueMode = option.Value switch { "PATH" => " -rF", null => "", _ => " -r" };
                lines.Add($"complete -c gantry -n \"__gantry_completion_context '{entry.Path}'\" {flag}{valueMode}");
            }
            if (entry.Positional.Length > 0)
                lines.Add($"complete -c gantry -n \"__gantry_completion_context '{entry.Path}' positional\" -a '{entry.Values}'");
        }
        return string.Join('\n', lines);
    }

    private static string PowerShell(string root, CompletionEntry[] entries)
    {
        var rows = string.Join('\n', entries.Select(entry =>
            $"            '{entry.Path}' = @('{entry.Flags}', '{entry.Values}')"));
        var optionsWithValues = string.Join('\n', entries.Where(entry => entry.Options.Any(option => option.Value is not null))
            .Select(entry => $"            '{entry.Path}' = '{string.Join(' ', entry.Options.Where(option => option.Value is not null).Select(option => option.Name))}'"));
        return $$"""
            Register-ArgumentCompleter -Native -CommandName gantry, gantry.exe -ScriptBlock {
                param($wordToComplete, $commandAst, $cursorPosition)
                $commands = @{
            {{rows}}
                }
                $valueOptions = @{
            {{optionsWithValues}}
                }
                $words = @($commandAst.CommandElements | Where-Object {
                    $_.Extent.EndOffset -le ($cursorPosition - $wordToComplete.Length)
                } | ForEach-Object { $_.Extent.Text })
                if ($words.Count -le 1) {
                    $candidates = '{{root}} --help --version -h -v' -split ' '
                } else {
                    $command = $words[1]
                    $start = 2
                    if ($command -in @('add', 'templates') -and $words.Count -gt 2 -and $words[2] -notlike '-*') {
                        $command = "$command $($words[2])"
                        $start = 3
                    }
                    if (!$commands.ContainsKey($command) -or
                        ($valueOptions[$command] -split ' ') -contains $words[-1]) { return }
                    $candidates = $commands[$command][0] -split ' '
                    if ($words.Count -eq $start -or !($words[$start..($words.Count - 1)] -notlike '-*')) {
                        $candidates += $commands[$command][1] -split ' '
                    }
                }
                foreach ($candidate in $candidates) {
                    if ($candidate -and $candidate.StartsWith($wordToComplete, [StringComparison]::OrdinalIgnoreCase)) {
                        [System.Management.Automation.CompletionResult]::new($candidate, $candidate, 'ParameterValue', $candidate)
                    }
                }
            }
            """;
    }

    private sealed record CompletionCommand(string Path, Type? Settings, Func<string[]>? Positional = null);
    private sealed record CompletionOption(string Name, string? Value);

    private sealed record CompletionEntry(string Path, CompletionOption[] Options, string[] Positional)
    {
        public string Flags => string.Join(' ', Options.Select(option => option.Name));
        public string Values => string.Join(' ', Positional);
    }
}
