using YamlDotNet.RepresentationModel;

namespace Gantry.Cli.Pipelines;

public sealed record DnsRewrite(string Domain, string Answer);

public static class AdGuardReconciler
{
    public static string Reconcile(string sourceYaml, IReadOnlyList<DnsRewrite> desired, IReadOnlyList<DnsRewrite> removals)
    {
        var managed = new Dictionary<string, DnsRewrite>(StringComparer.OrdinalIgnoreCase);
        foreach (var rewrite in desired)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(rewrite.Answer);
            if (!managed.TryAdd(DomainKey(rewrite.Domain), rewrite))
                throw new ArgumentException("A managed DNS domain is listed more than once.", nameof(desired));
        }

        var removed = removals.Select(rewrite => DomainKey(rewrite.Domain)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (removed.Overlaps(managed.Keys))
            throw new ArgumentException("A DNS domain cannot be both managed and removed.", nameof(removals));

        var stream = new YamlStream();
        stream.Load(new StringReader(sourceYaml));
        if (stream.Documents.Count != 1 || stream.Documents[0].RootNode is not YamlMappingNode root)
            throw new FormatException("The AdGuard configuration must contain one YAML mapping.");

        var filters = Child<YamlMappingNode>(root, "filtering");
        var rewrites = filters is null ? null : Child<YamlSequenceNode>(filters, "rewrites");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reconciled = new List<YamlNode>();
        var changed = false;

        if (rewrites is not null)
        {
            foreach (var node in rewrites.Children)
            {
                if (node is not YamlMappingNode item
                    || Child<YamlScalarNode>(item, "domain")?.Value is not { } domain
                    || Child<YamlScalarNode>(item, "answer")?.Value is not { } answer)
                {
                    throw new FormatException("Each AdGuard rewrite must have a domain and an answer.");
                }

                var key = DomainKey(domain);
                if (removed.Contains(key))
                {
                    changed = true;
                    continue;
                }

                if (managed.TryGetValue(key, out var entry))
                {
                    if (!seen.Add(key))
                        throw new FormatException("The AdGuard configuration contains a duplicate managed domain.");

                    if (!string.Equals(answer, entry.Answer, StringComparison.Ordinal))
                    {
                        item = WithChild(item, "answer", Scalar(entry.Answer));
                        changed = true;
                    }
                }

                reconciled.Add(item);
            }
        }

        foreach (var (key, rewrite) in managed)
        {
            if (seen.Contains(key))
                continue;

            reconciled.Add(new YamlMappingNode
            {
                { "domain", Scalar(rewrite.Domain) },
                { "answer", Scalar(rewrite.Answer) }
            });
            changed = true;
        }

        if (!changed)
            return sourceYaml;

        var updated = new YamlSequenceNode(reconciled);
        if (rewrites is not null)
        {
            updated.Style = rewrites.Style;
            updated.Tag = rewrites.Tag;
        }

        // Copy the modified path so shared YAML aliases outside filtering.rewrites keep their original values.
        var updatedFilters = WithChild(filters ?? new YamlMappingNode(), "rewrites", updated);
        stream = new YamlStream(new YamlDocument(WithChild(root, "filtering", updatedFilters)));
        using var output = new StringWriter { NewLine = sourceYaml.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n" };
        stream.Save(output, assignAnchors: false);
        return output.ToString();
    }

    private static YamlMappingNode WithChild(YamlMappingNode map, string key, YamlNode value)
    {
        var updated = new YamlMappingNode(map.Children) { Style = map.Style, Tag = map.Tag };
        updated.Children[new YamlScalarNode(key)] = value;
        return updated;
    }

    private static YamlScalarNode Scalar(string value) => new(value) { Style = YamlDotNet.Core.ScalarStyle.SingleQuoted };

    private static T? Child<T>(YamlMappingNode parent, string name) where T : YamlNode
    {
        if (!parent.Children.TryGetValue(new YamlScalarNode(name), out var child))
            return null;

        return child as T ?? throw new FormatException($"AdGuard property '{name}' has the wrong YAML node type.");
    }

    private static string DomainKey(string domain)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(domain);
        return domain.Trim().TrimEnd('.');
    }
}
