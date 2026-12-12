using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Gantry.Core.Ir;
using Gantry.Core.Model;

namespace Gantry.Engine;

internal static class HostFactProbe
{
    public static Type? OutputType(HostFactKind kind) => kind switch
    {
        HostFactKind.Architecture => typeof(Architecture),
        HostFactKind.TotalMemory => typeof(long),
        HostFactKind.Distribution or HostFactKind.OsVersion => typeof(string),
        _ => null
    };

    public static ShellCommand Command(TargetOs os, IReadOnlyCollection<HostFactKind> facts) =>
        new(os == TargetOs.Linux ? Linux(facts) : Windows(facts),
            new Dictionary<string, string> { [TargetCommands.OperationKey] = "host-facts" })
        { PreserveShellState = false };

    private static string Linux(IReadOnlyCollection<HostFactKind> facts)
    {
        var script = new StringBuilder();
        if (facts.Contains(HostFactKind.Architecture))
            script.AppendLine("""
                architecture=$(command uname -m) || exit $?
                printf 'Architecture\t%s\n' "$architecture"
                """);
        if (facts.Contains(HostFactKind.TotalMemory))
            script.AppendLine("""
                command awk '$1 == "MemTotal:" && $3 == "kB" { printf "TotalMemory\t%s\n", $2; exit }' /proc/meminfo || exit $?
                """);
        var distribution = facts.Contains(HostFactKind.Distribution);
        var version = facts.Contains(HostFactKind.OsVersion);
        if (distribution || version)
        {
            script.AppendLine("""
                release=/dev/null
                if [ -r /etc/os-release ]; then
                    release=/etc/os-release
                elif [ -r /usr/lib/os-release ]; then
                    release=/usr/lib/os-release
                fi
                command awk -F= '
                """);
            if (distribution)
                script.AppendLine("""$1 == "ID" { id = substr($0, 4) }""");
            if (version)
                script.AppendLine("""$1 == "VERSION_ID" { version = substr($0, 12) }""");
            script.AppendLine("END {");
            if (distribution)
                script.AppendLine("""    printf "Distribution\t%s\n", id""");
            if (version)
                script.AppendLine("""    printf "OsVersion\t%s\n", version""");
            script.AppendLine("}");
            script.AppendLine("""' "$release" || exit $?""");
        }
        return script.ToString().ReplaceLineEndings("\n");
    }

    private static string Windows(IReadOnlyCollection<HostFactKind> facts)
    {
        var script = new StringBuilder("& {\n");
        if (facts.Contains(HostFactKind.Architecture))
            script.AppendLine("""
                $architecture = $env:PROCESSOR_ARCHITEW6432
                if (-not $architecture) { $architecture = $env:PROCESSOR_ARCHITECTURE }
                [Console]::WriteLine('Architecture{0}{1}', [char]9, $architecture)
                """);
        var properties = new List<string>();
        if (facts.Contains(HostFactKind.TotalMemory))
            properties.Add("TotalVisibleMemorySize");
        if (facts.Contains(HostFactKind.OsVersion))
            properties.Add("Version");
        if (properties.Count > 0)
        {
            script.Append("$os = Get-CimInstance -ClassName Win32_OperatingSystem -Property ")
                .AppendJoin(',', properties).AppendLine(" -ErrorAction Stop");
            if (facts.Contains(HostFactKind.TotalMemory))
                script.AppendLine("[Console]::WriteLine('TotalMemory{0}{1}', [char]9, $os.TotalVisibleMemorySize)");
            if (facts.Contains(HostFactKind.OsVersion))
                script.AppendLine("[Console]::WriteLine('OsVersion{0}{1}', [char]9, $os.Version)");
        }
        return script.AppendLine("}").ToString();
    }

    public static Dictionary<HostFactKind, object?> Parse(TargetOs os, IReadOnlyCollection<HostFactKind> requested,
        string output)
    {
        var values = new Dictionary<HostFactKind, object?>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = line.IndexOf('\t');
            if (tab < 0 || !Enum.TryParse<HostFactKind>(line.AsSpan(0, tab), out var kind) ||
                !requested.Contains(kind) || values.ContainsKey(kind))
                throw new FormatException();

            var raw = line[(tab + 1)..].Trim();
            values.Add(kind, kind switch
            {
                HostFactKind.Architecture => ParseArchitecture(raw),
                HostFactKind.TotalMemory => ParseMemory(raw),
                HostFactKind.OsVersion when os == TargetOs.Windows => Version.TryParse(raw, out _) ? raw : throw new FormatException(),
                HostFactKind.Distribution or HostFactKind.OsVersion => ParseReleaseField(raw),
                _ => throw new FormatException()
            });
        }
        return values.Count == requested.Count ? values : throw new FormatException();
    }

    private static Architecture ParseArchitecture(string raw) => raw.ToLowerInvariant() switch
    {
        "amd64" or "x86_64" => Architecture.X64,
        "x86" or "i386" or "i486" or "i586" or "i686" => Architecture.X86,
        "aarch64" or "arm64" => Architecture.Arm64,
        "armv6l" => Architecture.Armv6,
        "arm" or "armv7l" or "armv8l" => Architecture.Arm,
        "loongarch64" => Architecture.LoongArch64,
        "ppc64le" => Architecture.Ppc64le,
        "riscv64" => Architecture.RiscV64,
        "s390x" => Architecture.S390x,
        _ => throw new FormatException()
    };

    private static long ParseMemory(string raw)
    {
        if (!long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var kib) ||
            kib <= 0 || kib > long.MaxValue / 1024)
            throw new FormatException();
        return kib * 1024;
    }

    private static string? ParseReleaseField(string raw)
    {
        if (raw.Length >= 2 && raw[0] is '"' or '\'' && raw[^1] == raw[0])
            raw = raw[1..^1];
        if (raw.Length == 0)
            return null;
        if (raw.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-')))
            throw new FormatException();
        return raw;
    }
}
