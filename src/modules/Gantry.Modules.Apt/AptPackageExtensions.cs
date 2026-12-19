using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Platform;

namespace Gantry.Modules.Apt;

/// <summary>The desired state of a binary APT package.</summary>
public enum AptPackageState
{
    Present,
    Latest,
    Absent
}

public static class AptPackageExtensions
{
    /// <summary>Ensures a binary package by name, optionally at an exact version.</summary>
    public static ValueRef<ChangeResult> EnsureAptPackage(
        this StepBuilder builder, string package, AptPackageState state, string? version, bool updateCache,
        bool noInstallRecommends, bool purge, bool autoremove, string? name) =>
        EnsureAptPackage(builder, package, state, version, updateCache, noInstallRecommends, purge, autoremove, name,
            cacheValidTime: null);

    /// <summary>Ensures a binary package by name, optionally at an exact version.</summary>
    /// <remarks>
    /// Latest compares the installed version with the target's cached APT candidate, allowing downgrades.
    /// purge and autoremove apply only to removal, and noInstallRecommends only to installation.
    /// Only native-architecture and architecture-independent binary packages are supported.
    /// Installs retain locally modified configuration files and refuse package removals.
    /// The change result tracks requested package status or version changes, not cache refreshes.
    /// Autoremove may remove other automatically installed packages that are no longer needed.
    /// <para>When <paramref name="updateCache"/> is enabled, refreshes occur only before a changed apply.
    /// A positive <paramref name="cacheValidTime"/> skips the refresh when the target's cache timestamp is
    /// within that age, inclusive. Null or zero refreshes indexes on every changed apply.</para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="cacheValidTime"/> is negative.</exception>
    public static ValueRef<ChangeResult> EnsureAptPackage(
        this StepBuilder builder, string package, AptPackageState state = AptPackageState.Present,
        string? version = null, bool updateCache = false, bool noInstallRecommends = false,
        bool purge = false, bool autoremove = false, string? name = null, TimeSpan? cacheValidTime = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ValidatePackage(package, nameof(package));
        if (version is not null)
        {
            if (state != AptPackageState.Present)
                throw new ArgumentException("An exact version requires Present state.", nameof(version));
            ValidateVersion(version, nameof(version));
        }

        return Ensure(builder, [new PackageRequest(package, version)], state,
            new AptCacheRefresh(updateCache, cacheValidTime), noInstallRecommends, purge, autoremove, name);
    }

    /// <summary>Ensures several binary packages in one reconciliation.</summary>
    public static ValueRef<ChangeResult> EnsureAptPackages(
        this StepBuilder builder, IEnumerable<string> packages, AptPackageState state,
        bool updateCache, bool noInstallRecommends, bool purge, bool autoremove, string? name) =>
        EnsureAptPackages(builder, packages, state, updateCache, noInstallRecommends, purge, autoremove, name,
            cacheValidTime: null);

    /// <summary>Ensures several binary packages in one reconciliation.</summary>
    /// <remarks>
    /// Latest uses cached candidates, allowing downgrades.
    /// purge and autoremove apply only to removal, and noInstallRecommends only to installation.
    /// Only native-architecture and architecture-independent binary packages are supported.
    /// Installs retain locally modified configuration files and refuse package removals.
    /// The change result tracks requested package status or version changes, not cache refreshes.
    /// Autoremove may remove other automatically installed packages that are no longer needed.
    /// <para>When <paramref name="updateCache"/> is enabled, refreshes occur only before a changed apply.
    /// A positive <paramref name="cacheValidTime"/> skips the refresh when the target's cache timestamp is
    /// within that age, inclusive. Null or zero refreshes indexes on every changed apply.</para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="cacheValidTime"/> is negative.</exception>
    public static ValueRef<ChangeResult> EnsureAptPackages(
        this StepBuilder builder, IEnumerable<string> packages, AptPackageState state = AptPackageState.Present,
        bool updateCache = false, bool noInstallRecommends = false, bool purge = false,
        bool autoremove = false, string? name = null, TimeSpan? cacheValidTime = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(packages);
        var requests = packages.Distinct(StringComparer.Ordinal).Select(package =>
        {
            ValidatePackage(package, nameof(packages));
            return new PackageRequest(package, null);
        }).ToArray();
        return Ensure(builder, requests, state, new AptCacheRefresh(updateCache, cacheValidTime),
            noInstallRecommends, purge, autoremove, name);
    }

    /// <summary>Ensures several binary packages at their respective exact versions, allowing downgrades.</summary>
    public static ValueRef<ChangeResult> EnsureAptPackages(
        this StepBuilder builder, IReadOnlyDictionary<string, string> versions,
        bool updateCache, bool noInstallRecommends, string? name) =>
        EnsureAptPackages(builder, versions, updateCache, noInstallRecommends, name, cacheValidTime: null);

    /// <summary>Ensures several binary packages at their respective exact versions, allowing downgrades.</summary>
    /// <remarks>
    /// All exact versions are requested together when any package requires a change.
    /// Only native-architecture and architecture-independent binary packages are supported.
    /// Installs retain locally modified configuration files and refuse package removals.
    /// The change result tracks requested package status or version changes, not cache refreshes.
    /// <para>When <paramref name="updateCache"/> is enabled, refreshes occur only before a changed apply.
    /// A positive <paramref name="cacheValidTime"/> skips the refresh when the target's cache timestamp is
    /// within that age, inclusive. Null or zero refreshes indexes on every changed apply.</para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="cacheValidTime"/> is negative.</exception>
    public static ValueRef<ChangeResult> EnsureAptPackages(
        this StepBuilder builder, IReadOnlyDictionary<string, string> versions,
        bool updateCache = false, bool noInstallRecommends = false, string? name = null, TimeSpan? cacheValidTime = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(versions);
        var requests = versions.Select(pair =>
        {
            ValidatePackage(pair.Key, nameof(versions));
            ValidateVersion(pair.Value, nameof(versions));
            return new PackageRequest(pair.Key, pair.Value);
        }).ToArray();
        return Ensure(builder, requests, AptPackageState.Present, new AptCacheRefresh(updateCache, cacheValidTime),
            noInstallRecommends, purge: false, autoremove: false, name);
    }

    private static ValueRef<ChangeResult> Ensure(
        StepBuilder builder, PackageRequest[] packages, AptPackageState state, AptCacheRefresh cacheRefresh,
        bool noInstallRecommends, bool purge, bool autoremove, string? name)
    {
        if (!Enum.IsDefined(state))
            throw new ArgumentOutOfRangeException(nameof(state));
        if (packages.Length == 0)
            throw new ArgumentException("At least one package is required.", nameof(packages));

        return builder.Reconcile<PackagePlan>(
            kind: "apt",
            name: name ?? $"Ensure APT packages {state}: {string.Join(", ", packages.Select(package => package.Name))}",
            probe: PlatformProfile<ShellCommand>.LinuxOnly(BuildProbe(packages, state, cacheRefresh)),
            decide: (result, _) => Decide(packages, state, purge, cacheRefresh, result),
            apply: (plan, _) => BuildApply(packages, plan, state, cacheRefresh, noInstallRecommends, purge, autoremove),
            result: result => ApplyResult(packages, state, purge, result));
    }

    private const string ReadOnlyCache = "apt-cache -o Dir::Cache::pkgcache= -o Dir::Cache::srcpkgcache=";
    private const string BeforeMarker = "gantry-apt-before";
    private const string AfterMarker = "gantry-apt-after";

    private static ShellCommand BuildProbe(PackageRequest[] packages, AptPackageState state, AptCacheRefresh cacheRefresh)
    {
        var script = new StringBuilder("export LC_ALL=C\n");
        cacheRefresh.AppendProbe(script);
        AppendSnapshotFunction(script, packages, state);
        script.Append("snapshot\n");
        return new ShellCommand(script.ToString().ReplaceLineEndings("\n")) { PreserveShellState = false };
    }

    private static void AppendSnapshotFunction(StringBuilder script, PackageRequest[] packages, AptPackageState state)
    {
        script.Append("""
            architecture=$(dpkg --print-architecture) || exit "$?"
            [ -n "$architecture" ] || exit 1
            snapshot() {
            """).Append('\n');
        foreach (var package in packages)
        {
            script.Append($$"""
                package={{Quote(package.Name)}}
                selector="$package:$architecture"
                while :; do
                    if installed=$(dpkg-query -W -f='${db:Status-Status}\t${Version}\n' -- "$selector" 2>&1); then
                        break
                    else
                        status=$?
                        if [ "$status" -ne 1 ] || [ "$installed" != "dpkg-query: no packages found matching $selector" ]; then
                            printf '%s\n' "$installed" >&2
                            exit "$status"
                        fi
                    fi
                    if [ "$selector" = "$package:all" ]; then
                        installed=$(printf 'missing\t')
                        break
                    fi
                    selector="$package:all"
                done
                candidate=
                """).Append('\n');
            if (state == AptPackageState.Latest)
            {
                script.Append($$"""
                    policy=$({{ReadOnlyCache}} policy -- {{Quote(AptSelector(package.Name))}}:"$architecture") || exit "$?"
                    if [ -n "$policy" ]; then
                        candidate=$(printf '%s\n' "$policy" | awk '/^  Candidate: / { if (NF != 2) exit 1; print $2; count++ } END { if (count != 1) exit 1 }') || exit "$?"
                        if [ "$candidate" = '(none)' ]; then candidate=; fi
                    fi
                    """).Append('\n');
            }
            script.Append("printf '%s\\t%s\\t%s\\n' \"$package\" \"$installed\" \"$candidate\"\n");
        }

        script.Append("}\n");
    }

    private static ReconcilePlan<PackagePlan> Decide(
        PackageRequest[] packages, AptPackageState state, bool purge, AptCacheRefresh cacheRefresh, CommandResult result)
    {
        if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.StandardError))
            throw new InvalidOperationException($"APT package probe failed (exit {result.ExitCode}). {result.StandardError.Trim()}");

        using var output = new StringReader(result.StandardOutput);
        var refresh = cacheRefresh.NeedsRefresh(output);
        var records = ReadSnapshot(packages, state, output.ReadToEnd().TrimEnd('\r', '\n').Split('\n'));
        var changed = DriftingPackages(packages, records, state, purge);
        if (changed.Length == 0)
            return new ReconcilePlan<PackagePlan>(false, new PackagePlan(changed, RefreshCache: false),
                "APT packages already match the desired state.");

        var summary = $"APT packages requiring {state}: {string.Join(", ", changed.Select(package => package.Name))}.";
        if (refresh && cacheRefresh.ProbesAge)
            summary = "Refresh APT indexes. " + summary;
        return new ReconcilePlan<PackagePlan>(true, new PackagePlan(changed, refresh), summary);
    }

    private static PackageRecord[] ReadSnapshot(PackageRequest[] packages, AptPackageState state, string[] rows)
    {
        if (rows.Length != packages.Length)
            throw new InvalidOperationException("APT package snapshot returned an unexpected number of package records.");

        var records = new PackageRecord[packages.Length];
        for (var i = 0; i < rows.Length; i++)
        {
            var package = packages[i];
            var fields = rows[i].TrimEnd('\r').Split('\t');
            if (fields.Length != 4 || fields[0] != package.Name ||
                fields[1] is not ("missing" or "not-installed" or "config-files" or "half-installed" or
                    "unpacked" or "half-configured" or "triggers-awaited" or "triggers-pending" or "installed") ||
                (fields[1] == "missing" && fields[2].Length > 0) ||
                (fields[1] == "installed" && fields[2].Length == 0) ||
                (fields[2].Length > 0 && !IsVersion(fields[2])) ||
                (fields[3].Length > 0 && !IsVersion(fields[3])) ||
                (state != AptPackageState.Latest && fields[3].Length > 0))
                throw new InvalidOperationException($"APT package snapshot returned invalid status for {package.Name}.");

            records[i] = new PackageRecord(fields[1], fields[2], fields[3]);
        }

        return records;
    }

    private static PackageRequest[] DriftingPackages(
        PackageRequest[] packages, PackageRecord[] records, AptPackageState state, bool purge)
    {
        var changed = new List<PackageRequest>();
        for (var i = 0; i < packages.Length; i++)
        {
            var package = packages[i];
            var (status, version, candidate) = records[i];
            var installed = status == "installed";
            if (state == AptPackageState.Latest && installed && candidate.Length == 0)
                throw new InvalidOperationException($"APT has no cached candidate for installed package {package.Name}.");
            var needsChange = state switch
            {
                AptPackageState.Present => !installed || (package.Version is not null && version != package.Version),
                AptPackageState.Latest => !installed || candidate != version,
                AptPackageState.Absent => status is not ("missing" or "not-installed") &&
                                          (purge || status != "config-files"),
                _ => throw new ArgumentOutOfRangeException(nameof(state))
            };
            if (needsChange)
                changed.Add(package);
        }

        return changed.ToArray();
    }

    private static ChangeResult ApplyResult(
        PackageRequest[] packages, AptPackageState state, bool purge, CommandResult result)
    {
        // APT output is directed to stderr. Only snapshots are written to stdout.
        var rows = result.StandardOutput.TrimEnd('\r', '\n').Split('\n');
        var afterIndex = packages.Length + 1;
        if (rows.Length != 2 * afterIndex || rows[0].TrimEnd('\r') != BeforeMarker ||
            rows[afterIndex].TrimEnd('\r') != AfterMarker)
            throw new InvalidOperationException("APT apply returned invalid package snapshots.");

        var before = ReadSnapshot(packages, state, rows[1..afterIndex]);
        var after = ReadSnapshot(packages, state, rows[(afterIndex + 1)..]);
        var remaining = DriftingPackages(packages, after, state, purge);
        if (remaining.Length > 0)
            throw new InvalidOperationException($"APT packages did not reach the desired state: {string.Join(", ", remaining.Select(package => package.Name))}.");

        return new ChangeResult(before.Zip(after).Any(pair =>
            pair.First.Status != pair.Second.Status || pair.First.Version != pair.Second.Version));
    }

    private static ShellCommand BuildApply(
        PackageRequest[] packages, PackagePlan plan, AptPackageState state, AptCacheRefresh cacheRefresh,
        bool noInstallRecommends, bool purge, bool autoremove)
    {
        var script = new StringBuilder("export LC_ALL=C DEBIAN_FRONTEND=noninteractive\n");
        AppendSnapshotFunction(script, packages, state);
        script.Append($"printf '%s\\n' '{BeforeMarker}'\nsnapshot\n");
        if (plan.RefreshCache)
            cacheRefresh.AppendUpdate(script);

        // Keep all exact constraints in one transaction. Latest also requests all packages,
        // because refreshing the cache can change a previously satisfied candidate.
        var transaction = state == AptPackageState.Latest || packages.Any(package => package.Version is not null)
            ? packages : plan.ChangedPackages;
        if (state != AptPackageState.Absent)
        {
            foreach (var package in transaction)
            {
                var selector = QualifiedSelector(package);
                // APT can accept a virtual package by installing a provider. Require a
                // concrete package record for the requested native/all package and version.
                script.Append($$"""
                    metadata=$({{ReadOnlyCache}} show --no-all-versions -- {{selector}}) || exit "$?"
                    if ! printf '%s\n' "$metadata" | awk -v name={{Quote(package.Name)}} -v arch="$architecture" -v version={{Quote(package.Version ?? "")}} '
                        /^Package: / { p=$2 }
                        /^Architecture: / { a=$2 }
                        /^Version: / { v=$2 }
                        /^$/ { if (p == name && (a == arch || a == "all") && v != "" && (version == "" || ("v:" v) == ("v:" version))) found=1; p=a=v="" }
                        END { if (p == name && (a == arch || a == "all") && v != "" && (version == "" || ("v:" v) == ("v:" version))) found=1; exit !found }
                    '; then
                        printf '%s\n' {{Quote($"APT has no concrete package metadata for {package.Name}{(package.Version is null ? "" : $"={package.Version}")}.")}} >&2
                        exit 1
                    fi
                    """).Append('\n');
            }
        }

        script.Append("apt-get -y");
        if (state == AptPackageState.Absent)
        {
            if (purge)
                script.Append(" --purge");
            if (autoremove)
                script.Append(" --autoremove");
            script.Append(" remove --");
        }
        else
        {
            // Install requests must not remove an already satisfied package.
            script.Append(" --no-remove");
            if (noInstallRecommends)
                script.Append(" --no-install-recommends");
            if (state == AptPackageState.Latest || packages.Any(package => package.Version is not null))
                script.Append(" --allow-downgrades");
            script.Append(" -o Dpkg::Options::=--force-confdef -o Dpkg::Options::=--force-confold install --");
        }

        foreach (var package in transaction)
            script.Append(' ').Append(QualifiedSelector(package));

        script.Append(" >&2 || exit \"$?\"\n");
        script.Append($"printf '%s\\n' '{AfterMarker}'\nsnapshot\n");
        return new ShellCommand(script.ToString().ReplaceLineEndings("\n")) { PreserveShellState = false };
    }

    private static string QualifiedSelector(PackageRequest package) =>
        Quote(AptSelector(package.Name)) + ":\"$architecture\"" +
        (package.Version is null ? "" : "=" + Quote(package.Version));

    // apt-get treats trailing +/- as actions and falls back to regex matching if a literal
    // package is unknown. Use an anchored, literal regex for names with ambiguous syntax.
    private static string AptSelector(string package) =>
        package.Contains('.') || package.Contains('+') || package.EndsWith('-')
            ? $"^{package.Replace(".", "[.]", StringComparison.Ordinal).Replace("+", "[+]", StringComparison.Ordinal)}$"
            : package;

    private static void ValidatePackage(string package, string parameter)
    {
        if (package is null || !Regex.IsMatch(package, @"\A[a-z0-9][a-z0-9.+-]+\z"))
            throw new ArgumentException("Use an unqualified Debian binary package name, not an APT selector.", parameter);
    }

    private static void ValidateVersion(string version, string parameter)
    {
        if (version is null || !IsVersion(version))
            throw new ArgumentException("Use an exact Debian package version, not a pattern.", parameter);
    }

    private static bool IsVersion(string version)
    {
        var epoch = version.IndexOf(':');
        if (epoch >= 0)
        {
            if (epoch == 0 || !version[..epoch].All(char.IsAsciiDigit) ||
                !int.TryParse(version.AsSpan(0, epoch), NumberStyles.None, CultureInfo.InvariantCulture, out _))
                return false;
            version = version[(epoch + 1)..];
        }
        var revision = version.LastIndexOf('-');
        if (revision >= 0)
        {
            if (!Regex.IsMatch(version[(revision + 1)..], @"\A[A-Za-z0-9.+~]+\z"))
                return false;
            version = version[..revision];
        }
        return Regex.IsMatch(version, @"\A[0-9][A-Za-z0-9.+~:-]*\z");
    }

    private static string Quote(string value) => "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";

    private sealed record PackageRequest(string Name, string? Version);
    private sealed record PackagePlan(PackageRequest[] ChangedPackages, bool RefreshCache);
    private sealed record PackageRecord(string Status, string Version, string Candidate);
}
