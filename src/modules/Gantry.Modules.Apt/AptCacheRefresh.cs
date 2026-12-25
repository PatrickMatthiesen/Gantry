using System.Globalization;
using System.Text;
using Gantry.Core.Ir;

namespace Gantry.Modules.Apt;

internal readonly struct AptCacheRefresh(bool enabled, TimeSpan? cacheValidTime)
{
    internal static ReconcileProbeScope ProbeScope { get; } = new(directories: ["/etc/apt"]);

    private const string Marker = "gantry-apt-cache";
    private const string SuccessStamp = "/var/lib/apt/gantry-update-success-stamp";
    private readonly TimeSpan? _validTime = Validate(cacheValidTime);

    public bool ProbesAge => enabled && _validTime > TimeSpan.Zero;

    private static TimeSpan? Validate(TimeSpan? cacheValidTime)
    {
        if (cacheValidTime < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(cacheValidTime), "APT cache lifetime cannot be negative.");
        return cacheValidTime;
    }

    public void AddInspectionDetails(Dictionary<string, string> details)
    {
        details.Add("updateCache", enabled.ToString().ToLowerInvariant());
        if (_validTime is { } validTime)
            details.Add("cacheValidTime", validTime.ToString("c", CultureInfo.InvariantCulture));
    }

    public void AppendProbe(StringBuilder script)
    {
        if (!ProbesAge)
            return;

        // The success stamp can outlive the package lists, for example in a cleaned image.
        // Only trust either timestamp when a binary package index still exists.
        script.Append($$"""
            apt_cache_mtime=
            for apt_index in /var/lib/apt/lists/*_Packages /var/lib/apt/lists/*_Packages.*; do
                [ -f "$apt_index" ] || continue
                for apt_stamp in {{SuccessStamp}} /var/lib/apt/periodic/update-success-stamp; do
                    apt_stamp_mtime=$(stat -Lc %Y -- "$apt_stamp" 2>/dev/null) || continue
                    if [ -z "$apt_cache_mtime" ] || [ "$apt_stamp_mtime" -gt "$apt_cache_mtime" ]; then
                        apt_cache_mtime=$apt_stamp_mtime
                    fi
                done
                if [ -z "$apt_cache_mtime" ]; then
                    apt_cache_mtime=$(stat -Lc %Y -- /var/lib/apt/lists 2>/dev/null) || apt_cache_mtime=
                fi
                break
            done
            apt_cache_now=$(date +%s) || exit "$?"
            printf '%s\t%s\t%s\n' '{{Marker}}' "$apt_cache_now" "$apt_cache_mtime"
            """).Append('\n');
    }

    public void AppendUpdate(StringBuilder script, string options = "")
    {
        script.Append($"apt-get update -o APT::Update::Error-Mode=any{options} >&2 || exit \"$?\"\n");
        if (ProbesAge)
            script.Append($"touch -- {SuccessStamp} || exit \"$?\"\n");
    }

    public bool NeedsRefresh(StringReader output)
    {
        if (!ProbesAge)
            return enabled;

        var fields = output.ReadLine()?.Split('\t');
        if (fields is not [Marker, var clock, var timestamp] || !TryReadSeconds(clock, out var now))
            throw new InvalidOperationException("APT cache probe returned an invalid target time record.");
        if (timestamp.Length == 0)
            return true;
        if (!TryReadSeconds(timestamp, out var updated))
            throw new InvalidOperationException("APT cache probe returned an invalid cache timestamp.");

        return updated > now || now - updated > _validTime.GetValueOrDefault().Ticks / TimeSpan.TicksPerSecond;
    }

    private static bool TryReadSeconds(string value, out long seconds) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out seconds);
}
