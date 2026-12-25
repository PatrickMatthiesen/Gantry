using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Platform;

namespace Gantry.Modules.Dnf;

/// <summary>The desired state of a binary RPM package.</summary>
public enum DnfPackageState
{
    Present,
    Latest,
    Absent
}

public static class DnfPackageExtensions
{
    private const string BeforeMarker = "gantry-dnf-before";
    private const string AfterMarker = "gantry-dnf-after";
    private const string RpmFormat = "%{NAME}\t%{EPOCH}\t%{VERSION}\t%{RELEASE}\t%{ARCH}\\n";
    // DNF5 prints the format as supplied. DNF 4 adds a newline, so its blank lines are discarded.
    private const string DnfFormat = "%{name}\t%{epoch}\t%{version}\t%{release}\t%{arch}\\n";
    private const string NativeArchitecture = """
        architecture=$(rpm --eval '%{_arch}') || exit "$?"
        case "$architecture" in
            ''|*[!A-Za-z0-9_]*) printf '%s\n' 'RPM did not report a valid native architecture.' >&2; exit 1 ;;
        esac

        """;
    private const string RepositoryQuery = $$"""
        repository_rows() {
            cache_option=$1
            shift
            rows=$(dnf --quiet --assumeno --setopt='*.skip_if_unavailable=False' ${cache_option:+"$cache_option"} repoquery \
                --arch="$architecture,noarch" --whatprovides="$package_names" --queryformat='{{DnfFormat}}' "$@") || {
                status=$?
                printf 'DNF repository query failed (exit %s). %s\n' "$status" "$rows" >&2
                return "$status"
            }
            printf '%s\n' "$rows" | package_rows repository
        }

        """;
    private static readonly Regex PackageName = new(@"\A[A-Za-z0-9][A-Za-z0-9._+-]*\z");
    private static readonly Regex Version = new(@"\A(?:(?<epoch>[0-9]+):)?(?<build>[A-Za-z0-9._+~^]+-[A-Za-z0-9._+~^]+)\z");
    private static readonly Regex Architecture = new(@"\A[A-Za-z0-9_]+\z");

    /// <summary>Ensures a binary RPM by its literal name, optionally at an exact [epoch:]version-release.</summary>
    public static ValueRef<ChangeResult> EnsureDnfPackage(
        this StepBuilder builder, string package, DnfPackageState state = DnfPackageState.Present,
        string? version = null, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ValidatePackage(package, nameof(package));
        if (version is not null && state != DnfPackageState.Present)
            throw new ArgumentException("An exact version requires Present state.", nameof(version));

        return Ensure(builder, [new(package, version is null ? null : ValidateVersion(version, nameof(version)))], state, name);
    }

    /// <summary>Ensures several binary RPMs by their literal names in one reconciliation.</summary>
    public static ValueRef<ChangeResult> EnsureDnfPackages(
        this StepBuilder builder, IEnumerable<string> packages, DnfPackageState state = DnfPackageState.Present,
        string? name = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(packages);
        var requests = packages.Distinct(StringComparer.Ordinal).Select(package =>
        {
            ValidatePackage(package, nameof(packages));
            return new PackageRequest(package, null);
        }).ToArray();
        return Ensure(builder, requests, state, name);
    }

    /// <summary>Ensures that each named RPM is installed at its specified [epoch:]version-release.</summary>
    public static ValueRef<ChangeResult> EnsureDnfPackages(
        this StepBuilder builder, IReadOnlyDictionary<string, string> versions, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(versions);
        var requests = versions.Select(pair =>
        {
            ValidatePackage(pair.Key, nameof(versions));
            return new PackageRequest(pair.Key, ValidateVersion(pair.Value, nameof(versions)));
        }).ToArray();
        return Ensure(builder, requests, DnfPackageState.Present, name);
    }

    private static ValueRef<ChangeResult> Ensure(
        StepBuilder builder, PackageRequest[] packages, DnfPackageState state, string? name)
    {
        if (!Enum.IsDefined(state))
            throw new ArgumentOutOfRangeException(nameof(state));
        if (packages.Length == 0)
            throw new ArgumentException("At least one package is required.", nameof(packages));

        var exactVersions = packages.Where(package => package.Version is not null)
            .Select(package => $"{package.Name}={package.Version}").ToArray();
        var exact = exactVersions.Length > 0;
        var packageNames = string.Join(", ", packages.Select(package => package.Name));
        var planDetails = exact
            ? $"DNF exact versions: {string.Join(", ", exactVersions)}. Applying exact versions may downgrade installed packages."
            : null;
        var inspectionDetails = new Dictionary<string, string>
        {
            ["packages"] = packageNames,
            ["state"] = state.ToString().ToLowerInvariant()
        };
        if (exact)
            inspectionDetails.Add("exactVersions", string.Join(", ", exactVersions));

        var script = SnapshotScript(packages, state, exact);
        return builder.Reconcile<string[]>(
            kind: "dnf",
            name: name ?? $"Ensure DNF packages {state}: {packageNames}",
            planDetails: planDetails,
            inspectionDetails: inspectionDetails,
            probe: PlatformProfile<ShellCommand>.LinuxOnly(Command(
                script + $"read_snapshot --cacheonly || exit \"$?\"\nprint_snapshot '{BeforeMarker}'\n")),
            decide: (result, _) => Decide(packages, state, result),
            apply: (_, _) => BuildApply(script, packages, state, exact),
            result: result => ApplyResult(packages, state, result),
            probeScope: new(directories: ["/etc/yum.repos.d", "/etc/dnf"]));
    }

    private static string SnapshotScript(PackageRequest[] packages, DnfPackageState state, bool exact)
    {
        var nativeOnly = state == DnfPackageState.Latest || exact;
        var names = string.Join(',', packages.Select(package => package.Name));
        var script = new StringBuilder($$"""
            export LC_ALL=C
            command -v dnf >/dev/null || { printf '%s\n' 'DNF command was not found.' >&2; exit 127; }
            package_names='{{names}}'
            {{(nativeOnly ? NativeArchitecture : "")}}
            package_rows() {
                awk -F '\t' -v names="$package_names" -v architecture="${architecture-}" -v scope="$1" '
                    BEGIN {
                        count=split(names, parts, ",")
                        for (i=1; i<=count; i++) wanted["name:" parts[i]]=1
                    }
                    NF == 0 { next }
                    NF != 5 { print "Invalid DNF/RPM package record." > "/dev/stderr"; exit 1 }
                    !(("name:" $1) in wanted) { next }
                    $2 == "(none)" { $2=0 }
                    $2 !~ /^[0-9]+$/ || $2 > 4294967295 ||
                    $3 !~ /^[A-Za-z0-9._+~^]+$/ || $4 !~ /^[A-Za-z0-9._+~^]+$/ || $5 !~ /^[A-Za-z0-9_]+$/ {
                        print "Invalid DNF/RPM package record for " $1 "." > "/dev/stderr"; exit 1
                    }
                    scope == "native" && $5 != architecture && $5 != "noarch" {
                        print "DNF requires a native or noarch package for " $1 " (installed " $5 ")." > "/dev/stderr"; exit 1
                    }
                    scope == "repository" && $5 != architecture && $5 != "noarch" { next }
                    { printf "%s\t%.0f:%s-%s\t%s\n", $1, $2, $3, $4, $5 }
                '
            }
            read_snapshot() {
                inventory=$(rpm -qa --queryformat '{{RpmFormat}}') || return "$?"
                installed=$(printf '%s\n' "$inventory" | package_rows {{(nativeOnly ? "native" : "all")}}) || return "$?"
                upgrades=
            """).Append('\n');

        if (state == DnfPackageState.Latest)
        {
            script.Append("""
                    upgrades=$(repository_rows "$1" --upgrades --latest-limit=1) || return "$?"
                """).Append('\n');
        }

        script.Append("""
            }
            print_snapshot() {
                printf '%s\n' "$1" || return "$?"
                printf '%s\n' "$installed" | awk 'NF { print "installed\t" $0 }' || return "$?"
                printf '%s\n' "$upgrades" | awk 'NF { print "upgrade\t" $0 }'
            }
            """).Append('\n');
        if (state == DnfPackageState.Latest)
            script.Append(RepositoryQuery);
        return script.ToString();
    }

    private static ShellCommand BuildApply(string snapshot, PackageRequest[] packages, DnfPackageState state, bool exact)
    {
        var script = new StringBuilder(snapshot);
        if (state == DnfPackageState.Present)
        {
            if (!exact)
                script.Append(NativeArchitecture);
            script.Append(RepositoryQuery);
        }

        script.Append($"read_snapshot '' || exit \"$?\"\nprint_snapshot '{BeforeMarker}' || exit \"$?\"\n");
        if (state == DnfPackageState.Absent)
        {
            script.Append("""
                selectors=$(printf '%s\n' "$installed" | awk -F '\t' 'NF { printf "%s-%s.%s\n", $1, $2, $3 }') || exit "$?"
                """).Append('\n');
        }
        else
        {
            AppendInstallSelectors(script, packages, state, exact);
        }

        script.Append("""
            set --
            while IFS= read -r selector; do
                [ -z "$selector" ] || set -- "$@" "$selector"
            done <<EOF
            $selectors
            EOF
            if [ "$#" -gt 0 ]; then
            """).Append('\n');
        // DNF5 rejects "--" after the subcommand. Selectors start with a validated RPM name.
        script.Append(state switch
        {
            DnfPackageState.Absent =>
                "    dnf -y --setopt=clean_requirements_on_remove=False remove \"$@\" >&2 || exit \"$?\"\n",
            // DNF 4's multilib_policy=all skips upgrades through install when the architecture is installed.
            DnfPackageState.Latest =>
                "    dnf -y --best --setopt=obsoletes=False --setopt=multilib_policy=best install \"$@\" >&2 || exit \"$?\"\n",
            _ => "    dnf -y --best --setopt=obsoletes=False install \"$@\" >&2 || exit \"$?\"\n"
        });
        script.Append($"fi\nread_snapshot --cacheonly || exit \"$?\"\nprint_snapshot '{AfterMarker}'\n");
        return Command(script.ToString());
    }

    private static void AppendInstallSelectors(
        StringBuilder script, PackageRequest[] packages, DnfPackageState state, bool exact)
    {
        var latest = state == DnfPackageState.Latest;
        // Latest leaves EVR selection to the transaction. Singleton glob classes keep dashes literal in the name.
        var formatSelector = latest
            ? """spec=$1 "." $3; gsub(/-/, "[-]", spec)"""
            : """spec=$1 "-" $2 "." $3""";
        script.Append($$"""
            pick_package() {
                printf '%s\n' "$1" | awk -F '\t' -v name="$2" -v version="$3" -v preferred="$architecture" '
                    "name:" $1 == "name:" name && (version == "" || $2 == version) {
                        {{formatSelector}}
                        if (selected == "") selected=spec
                        if ($3 == preferred) { selected=spec; exit }
                    }
                    END { if (selected != "") print selected }
                '
            }
            consider_install() {
                package=$1
                version=$2
                current=$(pick_package "$installed" "$package" "$version") || return "$?"
                selected=
            """).Append('\n');
        if (latest)
            script.Append("    selected=$(pick_package \"$upgrades\" \"$package\" '') || return \"$?\"\n");

        script.Append($$"""
                if [ -z "$selected" ] && [ -z "$current" ]; then
                    if [ "$loaded_available" = no ]; then
                        available=$(repository_rows '' --available{{(exact ? "" : " --latest-limit=1")}}) || return "$?"
                        loaded_available=yes
                    fi
                    selected=$(pick_package "$available" "$package" "$version") || return "$?"
                    if [ -z "$selected" ]; then
                        printf 'DNF has no concrete native or noarch package for %s%s.\n' "$package" "${version:+ $version}" >&2
                        return 1
                    fi
                fi
                if [ -n "$selected" ]; then needs_install=yes; fi
                {{(exact ? """if [ -z "$selected" ]; then selected=$current; fi""" : "")}}
                if [ -n "$selected" ]; then
                    selectors="$selectors
            $selected"
                fi
            }
            selectors=
            needs_install=no
            loaded_available=no
            """).Append('\n');

        foreach (var package in packages)
            script.Append($"consider_install '{package.Name}' '{package.Version}' || exit \"$?\"\n");

        script.Append("if [ \"$needs_install\" = no ]; then selectors=; fi\n");
    }

    private static ReconcilePlan<string[]> Decide(PackageRequest[] packages, DnfPackageState state, CommandResult result)
    {
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"DNF package probe failed (exit {result.ExitCode}). {result.StandardError.Trim()}");

        var lines = OutputLines(result);
        if (lines[0] != BeforeMarker)
            throw new InvalidOperationException("DNF package probe returned an invalid snapshot.");

        var pending = DriftingPackages(packages, state, ParseSnapshot(packages, state, lines[1..]));
        var summary = pending.Length == 0
            ? "DNF packages already match the desired state."
            : $"DNF packages requiring {state}: {string.Join(", ", pending)}.";
        return new ReconcilePlan<string[]>(pending.Length != 0, pending, summary);
    }

    private static ChangeResult ApplyResult(PackageRequest[] packages, DnfPackageState state, CommandResult result)
    {
        var lines = OutputLines(result);
        var afterIndex = Array.IndexOf(lines, AfterMarker);
        if (lines[0] != BeforeMarker || afterIndex < 1)
            throw new InvalidOperationException("DNF apply returned invalid package snapshots.");

        var before = ParseSnapshot(packages, state, lines[1..afterIndex]);
        var after = ParseSnapshot(packages, state, lines[(afterIndex + 1)..]);
        var pending = DriftingPackages(packages, state, after);
        if (pending.Length != 0)
            throw new InvalidOperationException($"DNF packages did not reach the desired state: {string.Join(", ", pending)}.");

        return new ChangeResult(!before.Installed.SetEquals(after.Installed));
    }

    private static string[] OutputLines(CommandResult result) =>
        result.StandardOutput.TrimEnd('\r', '\n').Split('\n').Select(line => line.TrimEnd('\r')).ToArray();

    private static Snapshot ParseSnapshot(PackageRequest[] packages, DnfPackageState state, string[] rows)
    {
        var requested = packages.Select(package => package.Name).ToHashSet(StringComparer.Ordinal);
        var snapshot = new Snapshot([], []);
        foreach (var row in rows)
        {
            var fields = row.Split('\t');
            if (fields.Length != 4 || !requested.Contains(fields[1]) ||
                !TryNormalizeVersion(fields[2], out var version) || !Architecture.IsMatch(fields[3]))
                throw new InvalidOperationException("DNF returned an invalid package record.");

            switch (fields[0])
            {
                case "installed":
                    snapshot.Installed.Add(new(fields[1], version, fields[3]));
                    break;
                case "upgrade" when state == DnfPackageState.Latest:
                    snapshot.Upgrades.Add(fields[1]);
                    break;
                default:
                    throw new InvalidOperationException("DNF returned an unexpected package record.");
            }
        }

        return snapshot;
    }

    private static string[] DriftingPackages(PackageRequest[] packages, DnfPackageState state, Snapshot snapshot)
    {
        var installed = snapshot.Installed.ToLookup(package => package.Name, StringComparer.Ordinal);
        return packages.Where(package => state switch
        {
            DnfPackageState.Present => !installed[package.Name].Any(record =>
                package.Version is null || record.Version == package.Version),
            DnfPackageState.Latest => !installed.Contains(package.Name) || snapshot.Upgrades.Contains(package.Name),
            DnfPackageState.Absent => installed.Contains(package.Name),
            _ => throw new ArgumentOutOfRangeException(nameof(state))
        }).Select(package => package.Name).ToArray();
    }

    private static ShellCommand Command(string script) => new(script.ReplaceLineEndings("\n")) { PreserveShellState = false };

    private static void ValidatePackage(string package, string parameter)
    {
        if (!IsValidPackageName(package))
            throw new ArgumentException("Use a literal binary RPM package name.", parameter);
    }

    internal static bool IsValidPackageName(string? package) =>
        package is not null && PackageName.IsMatch(package) && package != "gpg-pubkey";

    internal static string ValidateVersion(string version, string parameter)
    {
        if (!TryNormalizeVersion(version, out var normalized))
            throw new ArgumentException("Use an exact RPM version in [epoch:]version-release form.", parameter);
        return normalized;
    }

    private static bool TryNormalizeVersion(string version, out string normalized)
    {
        normalized = "";
        if (version is null)
            return false;

        var match = Version.Match(version);
        uint epoch = 0;
        if (!match.Success || (match.Groups["epoch"].Success &&
            !uint.TryParse(match.Groups["epoch"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out epoch)))
            return false;

        normalized = $"{epoch.ToString(CultureInfo.InvariantCulture)}:{match.Groups["build"].Value}";
        return true;
    }

    private sealed record PackageRequest(string Name, string? Version);
    private sealed record InstalledPackage(string Name, string Version, string Architecture);
    private sealed record Snapshot(HashSet<InstalledPackage> Installed, HashSet<string> Upgrades);
}
