using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Platform;

namespace Gantry.Modules.Apt;

/// <summary>Whether APT may remove packages to resolve an upgrade.</summary>
public enum AptUpgradeMode
{
    Safe,
    Full
}

public static class AptSystemUpgradeExtensions
{
    /// <summary>Upgrades the installed system packages using APT.</summary>
    public static ValueRef<ChangeResult> EnsureAptSystemUpgrade(
        this StepBuilder builder, AptUpgradeMode mode, bool updateCache, bool autoremove, bool autoclean,
        string? name) =>
        EnsureAptSystemUpgrade(builder, mode, updateCache, autoremove, autoclean, name, cacheValidTime: null);

    /// <summary>Upgrades the installed system packages using APT.</summary>
    /// <remarks>
    /// Safe uses apt-get upgrade and refuses new packages and package removal. Full uses apt-get dist-upgrade,
    /// which may install dependencies and remove packages. Explicit autoremove runs separately
    /// after the upgrade. Plan simulates all requested operations against the current cache.
    /// Changed reports package transactions, not cache refreshes or obsolete archive deletion.
    /// <para>When <paramref name="updateCache"/> is enabled, stale indexes trigger apply even if the cached
    /// simulation found no upgrades. A positive <paramref name="cacheValidTime"/> skips the refresh when the
    /// target's cache timestamp is within that age, inclusive. Null or zero refreshes indexes on every apply.</para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="cacheValidTime"/> is negative.</exception>
    public static ValueRef<ChangeResult> EnsureAptSystemUpgrade(
        this StepBuilder builder, AptUpgradeMode mode = AptUpgradeMode.Safe,
        bool updateCache = true, bool autoremove = false, bool autoclean = false, string? name = null,
        TimeSpan? cacheValidTime = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (!Enum.IsDefined(mode))
            throw new ArgumentOutOfRangeException(nameof(mode));

        var cacheRefresh = new AptCacheRefresh(updateCache, cacheValidTime);
        var inspectionDetails = new Dictionary<string, string>
        {
            ["mode"] = mode.ToString().ToLowerInvariant(),
            ["autoremove"] = autoremove.ToString().ToLowerInvariant(),
            ["autoclean"] = autoclean.ToString().ToLowerInvariant()
        };
        cacheRefresh.AddInspectionDetails(inspectionDetails);

        return builder.Reconcile<bool>(
            kind: "apt-system-upgrade",
            name: name ?? $"Ensure APT system upgrade ({mode})",
            planDetails: null,
            inspectionDetails: inspectionDetails,
            probe: PlatformProfile<ShellCommand>.LinuxOnly(BuildCommand(mode, autoremove, autoclean, simulate: true, cacheRefresh: cacheRefresh)),
            decide: (result, _) => Decide(result, mode, cacheRefresh, autoremove, autoclean),
            apply: (refresh, _) => BuildCommand(mode, autoremove, autoclean, simulate: false, refresh: refresh, cacheRefresh: cacheRefresh),
            result: result =>
            {
                using var output = ReadOutput(result, simulate: false);
                var operations = ReadOperations(output, mode, autoremove, autoclean, simulate: false);
                return new ChangeResult(operations.PackagesChanged);
            });
    }

    private const string UpgradeMarker = "gantry-apt-upgrade";
    private const string AutoremoveMarker = "gantry-apt-autoremove";
    private const string AutocleanMarker = "gantry-apt-autoclean";
    private const string ReadOnlyCache = "-o Dir::Cache::pkgcache= -o Dir::Cache::srcpkgcache=";
    private const string ConffileOptions = "-o Dpkg::Options::=--force-confdef -o Dpkg::Options::=--force-confold";
    private const string OutputOptions = "-o quiet=1 -o APT::Color=0 -o APT::Output-Version=10";
    private const string ActionOptions = "-o APT::Get::Download-Only=false -o APT::Get::Print-URIs=false " +
        "-o APT::Get::Assume-No=false -o APT::Get::Trivial-Only=false -o APT::Get::Download=true " +
        "-o Debug::pkgDPkgPM=false -o APT::Get::Fix-Missing=false";
    private const string ProbeConfig = "GANTRY_APT_PROBE_CONFIG";

    // APT 3 runs install hooks even during simulation. Clear lists, rather than
    // assigning an empty value, which would leave their existing entries intact.
    private const string ProbeHookConfig = """
        #clear APT::Install::Pre-Invoke;
        #clear APT::Install::Post-Invoke-Success;
        #clear AptCli::Hooks;
        #clear DPkg::Pre-Invoke;
        #clear DPkg::Post-Invoke;
        #clear DPkg::Pre-Install-Pkgs;
        """;

    private static ShellCommand BuildCommand(AptUpgradeMode mode, bool autoremove, bool autoclean, bool simulate,
        bool refresh = false, AptCacheRefresh cacheRefresh = default)
    {
        var script = new StringBuilder("export LC_ALL=C DEBIAN_FRONTEND=noninteractive\n");
        if (simulate)
            cacheRefresh.AppendProbe(script);
        else if (refresh)
            cacheRefresh.AppendUpdate(script, $" -o APT::Get::Simulate=false {ActionOptions} {OutputOptions}");

        var apt = simulate
            ? $"apt-get -s -c /dev/stdin {ReadOnlyCache} {ActionOptions} {OutputOptions}"
            : $"apt-get -y {ConffileOptions} -o APT::Get::Simulate=false {ActionOptions} {OutputOptions} -o Dpkg::Use-Pty=0 -o Dpkg::Progress-Fancy=0";

        // Do not let local APT configuration implicitly enable autoremove or turn safe
        // upgrade into upgrade --with-new-pkgs. --no-remove is the final removal guard.
        var upgrade = mode == AptUpgradeMode.Safe
            ? "--no-remove -o APT::Get::Upgrade-Allow-New=false upgrade"
            : "dist-upgrade";
        AppendSection(script, UpgradeMarker, $"{apt} -o APT::Get::AutomaticRemove=false {upgrade}", simulate);
        if (autoremove)
            AppendSection(script, AutoremoveMarker, $"{apt} autoremove", simulate);
        if (autoclean)
            AppendSection(script, AutocleanMarker, $"{apt} autoclean", simulate);

        return new ShellCommand(script.ToString().ReplaceLineEndings("\n"), Timeout: simulate ? null : TimeSpan.FromHours(1))
            { PreserveShellState = false };
    }

    private static void AppendSection(StringBuilder script, string marker, string command, bool simulate)
    {
        script.Append($"printf '%s\\n' '{marker}'\n");
        if (simulate)
            command += $" <<'{ProbeConfig}'";
        script.Append($"{command} || exit \"$?\"\n");
        if (simulate)
            script.Append(ProbeHookConfig).Append('\n').Append(ProbeConfig).Append('\n');
        // APT or a package script may not end its output with a newline.
        script.Append($"printf '\\n%s\\n' '{marker}-end'\n");
    }

    private static ReconcilePlan<bool> Decide(
        CommandResult result, AptUpgradeMode mode, AptCacheRefresh cacheRefresh, bool autoremove, bool autoclean)
    {
        using var output = ReadOutput(result, simulate: true);
        var refresh = cacheRefresh.NeedsRefresh(output);
        var operations = ReadOperations(output, mode, autoremove, autoclean, simulate: true);
        var changed = refresh || operations.PackagesChanged || operations.Archives > 0;
        string DescribePlan(bool compact)
        {
            var summary = new StringBuilder();
            if (refresh)
                summary.Append("Refresh APT indexes. ");
            summary.Append("Cached upgrade: ").Append(operations.Upgrade.Describe(compact: compact)).Append('.');
            if (autoremove)
                summary.Append(" Autoremove (current cache): ")
                    .Append(operations.Autoremove!.Describe(removalOnly: true, compact: compact)).Append('.');
            if (autoclean)
                summary.Append(CultureInfo.InvariantCulture, $" Autoclean: {operations.Archives} obsolete archives.");
            return summary.ToString();
        }

        // Keep all operation estimates visible when combined counts would exceed
        // the engine's 240-character display limit.
        var description = DescribePlan(compact: false);
        if (description.Length > 240)
            description = DescribePlan(compact: true);
        return new ReconcilePlan<bool>(changed, refresh, description);
    }

    private static readonly Regex CountLine = new(
        @"\A(?<upgraded>[0-9]+) upgraded, (?<installed>[0-9]+) newly installed, " +
        @"(?:(?<reinstalled>[0-9]+) reinstalled, )?(?:(?<downgraded>[0-9]+) downgraded, )?" +
        @"(?<removed>[0-9]+) to remove and (?<held>[0-9]+) not upgraded\.\z",
        RegexOptions.CultureInvariant);

    private static readonly Regex PendingLine = new(
        @"\A(?<pending>[0-9]+) not fully installed or removed\.\z", RegexOptions.CultureInvariant);

    private static readonly Regex ArchiveLine = new(
        @"\ADel [^\s]+ [^\s]+ \[[^\]\r\n]+\]\z", RegexOptions.CultureInvariant);

    private static StringReader ReadOutput(CommandResult result, bool simulate)
    {
        if (result.ExitCode != 0)
            throw new InvalidOperationException(
                $"APT {(simulate ? "simulation" : "apply")} failed (exit {result.ExitCode}). {Diagnostics(result)}");

        return new StringReader(result.StandardOutput);
    }

    private static Operations ReadOperations(
        StringReader output, AptUpgradeMode mode, bool autoremove, bool autoclean, bool simulate)
    {
        var upgrade = ReadTransaction(output, UpgradeMarker, simulate);
        if (mode == AptUpgradeMode.Safe && (upgrade.Removed > 0 || upgrade.Installed > 0))
            throw new InvalidOperationException("Safe APT upgrade reported new packages or package removals.");

        var removal = autoremove ? ReadTransaction(output, AutoremoveMarker, simulate) : null;
        var archives = autoclean ? ReadArchives(output) : 0;
        if (output.ReadLine() is not null)
            throw new InvalidOperationException("Unexpected output after the APT operation sections.");
        return new Operations(upgrade, removal, archives);
    }

    private static Counts ReadTransaction(StringReader output, string marker, bool simulate)
    {
        Counts? counts = null;
        var immediatelyAfterCount = false;

        ReadSection(output, marker, line =>
        {
            // APT's pending line, if present, immediately follows its count line.
            // After those lines, real transactions can print arbitrary hook or dpkg output.
            if (!simulate && counts is not null && !immediatelyAfterCount)
                return;

            if (line.Contains("not fully installed or removed", StringComparison.Ordinal))
            {
                var match = PendingLine.Match(line);
                if (!match.Success || counts is null || !immediatelyAfterCount)
                    throw InvalidOutput(marker, "invalid pending package count");
                counts = counts with { Pending = ParseCount(match, "pending", marker) };
                immediatelyAfterCount = false;
                return;
            }

            immediatelyAfterCount = false;
            if (!simulate && counts is not null)
                return;

            if (line.Contains("upgraded,", StringComparison.Ordinal) ||
                line.Contains("newly installed,", StringComparison.Ordinal) ||
                line.Contains("to remove and", StringComparison.Ordinal) ||
                line.Contains("not upgraded.", StringComparison.Ordinal))
            {
                var match = CountLine.Match(line);
                if (!match.Success || counts is not null)
                    throw InvalidOutput(marker, "expected exactly one valid APT transaction count line");
                counts = new Counts(ParseCount(match, "upgraded", marker), ParseCount(match, "installed", marker),
                    ParseCount(match, "removed", marker), ParseCount(match, "reinstalled", marker),
                    ParseCount(match, "downgraded", marker), ParseCount(match, "held", marker), Pending: 0);
                immediatelyAfterCount = true;
            }
        });

        if (counts is null)
            throw InvalidOutput(marker, "missing APT transaction count line");
        return counts;
    }

    private static int ReadArchives(StringReader output)
    {
        var archives = 0;
        ReadSection(output, AutocleanMarker, line =>
        {
            if (!line.StartsWith("Del ", StringComparison.Ordinal) && line != "Del")
                return;
            if (!ArchiveLine.IsMatch(line))
                throw InvalidOutput(AutocleanMarker, "invalid obsolete archive record");
            archives++;
        });
        return archives;
    }

    private static void ReadSection(StringReader output, string marker, Action<string> readLine)
    {
        if (output.ReadLine() != marker)
            throw InvalidOutput(marker, "missing section start");
        while (output.ReadLine() is { } line)
        {
            if (line == marker + "-end")
                return;
            if (line is UpgradeMarker or AutoremoveMarker or AutocleanMarker or
                UpgradeMarker + "-end" or AutoremoveMarker + "-end" or AutocleanMarker + "-end")
                throw InvalidOutput(marker, "unexpected section marker");
            readLine(line);
        }
        throw InvalidOutput(marker, "missing section end");
    }

    private static int ParseCount(Match match, string field, string marker)
    {
        var group = match.Groups[field];
        if (!group.Success)
            return 0;
        if (!int.TryParse(group.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var count))
            throw InvalidOutput(marker, "package count is out of range");
        return count;
    }

    private static InvalidOperationException InvalidOutput(string marker, string reason) =>
        new($"Invalid APT output in {marker}: {reason}.");

    private static string Diagnostics(CommandResult result)
    {
        // Keep failure messages bounded even when a system upgrade prints many package records.
        var diagnostic = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError;
        const int limit = 2000;
        return diagnostic.Length > limit ? diagnostic[^limit..].Trim() : diagnostic.Trim();
    }

    private sealed record Counts(int Upgraded, int Installed, int Removed, int Reinstalled, int Downgraded, int Held, int Pending)
    {
        public bool Changed => Upgraded > 0 || Installed > 0 || Removed > 0 || Reinstalled > 0 || Downgraded > 0 || Pending > 0;

        public string Describe(bool removalOnly = false, bool compact = false)
        {
            var parts = new List<string>();
            void Add(int count, string label, string shortLabel, bool includeZero = false)
            {
                if (count > 0 || includeZero)
                    parts.Add(compact
                        ? string.Create(CultureInfo.InvariantCulture, $"{shortLabel}={count}")
                        : string.Create(CultureInfo.InvariantCulture, $"{count} {label}"));
            }

            Add(Upgraded, "upgraded", "upg", !removalOnly);
            Add(Installed, "newly installed", "new", !removalOnly);
            Add(Removed, "removed", "rm", includeZero: true);
            if (!removalOnly)
                Add(Held, "not upgraded", "not-upgraded");
            Add(Reinstalled, "reinstalled", "reinst");
            Add(Downgraded, "downgraded", "down");
            Add(Pending, "pending", "pending");
            return string.Join(compact ? " " : ", ", parts);
        }
    }

    private sealed record Operations(Counts Upgrade, Counts? Autoremove, int Archives)
    {
        public bool PackagesChanged => Upgrade.Changed || Autoremove?.Changed == true;
    }
}
