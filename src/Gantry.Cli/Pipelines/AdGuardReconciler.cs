using System.Text.Json;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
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
        var rewriteEnd = rewrites is null ? 0 : CollectionEnd(sourceYaml, rewrites.Start);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reconciled = new List<YamlNode>();
        var changed = false;
        var replaceSequence = false;
        var edits = new List<(int Start, int End, string Text)>();

        if (rewrites is not null)
        {
            foreach (var node in rewrites.Children)
            {
                if (node is not YamlMappingNode item
                    || Child<YamlScalarNode>(item, "domain")?.Value is not { } domain
                    || Child<YamlScalarNode>(item, "answer") is not { Value: { } answer } answerNode)
                {
                    throw new FormatException("Each AdGuard rewrite must have a domain and an answer.");
                }

                var key = DomainKey(domain);
                if (removed.Contains(key))
                {
                    replaceSequence = changed = true;
                    continue;
                }

                if (managed.TryGetValue(key, out var entry))
                {
                    if (!seen.Add(key))
                        throw new FormatException("The AdGuard configuration contains a duplicate managed domain.");

                    if (!string.Equals(answer, entry.Answer, StringComparison.Ordinal))
                    {
                        if (answerNode.Anchor.IsEmpty && answerNode.Start.Line == answerNode.End.Line &&
                            answerNode.Start.Index >= rewrites.Start.Index &&
                            answerNode.End.Index <= rewriteEnd)
                        {
                            edits.Add((Index(answerNode.Start), Index(answerNode.End), JsonSerializer.Serialize(entry.Answer)));
                        }
                        else
                            replaceSequence = true;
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
            replaceSequence = changed = true;
        }

        if (!changed)
            return sourceYaml;

        if (filters is not null && filters.Start.Index < Key(root, "filtering").End.Index ||
            rewrites is not null && rewrites.Start.Index < Key(filters!, "rewrites").End.Index)
            throw new FormatException("Declare filtering and its rewrites directly to update them.");
        if (!replaceSequence)
        {
            foreach (var (start, end, text) in edits.OrderByDescending(edit => edit.Start))
                sourceYaml = sourceYaml[..start] + text + sourceYaml[end..];
            return sourceYaml;
        }

        var updated = Flow(new YamlSequenceNode(reconciled));
        using var output = new StringWriter();
        new YamlStream(new YamlDocument(updated)).Save(output, assignAnchors: false);
        var sequence = output.ToString().Trim();
        if (sequence.EndsWith("...", StringComparison.Ordinal))
            sequence = sequence[..^3].TrimEnd();
        sequence = string.Join(' ', sequence.Split('\n', StringSplitOptions.TrimEntries));
        var newline = sourceYaml.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

        if (rewrites is null)
            return InsertField(sourceYaml, filters ?? root, filters is null ? "filtering: {rewrites: " + sequence + "}" :
                "rewrites: " + sequence, newline);

        var startIndex = Index(rewrites.Start);
        var endIndex = rewriteEnd;
        if (rewrites.Style == SequenceStyle.Flow)
        {
            if (sourceYaml[startIndex] != '[')
                throw new FormatException("The AdGuard rewrites must be declared under filtering.");
            return sourceYaml[..startIndex] + sequence + sourceYaml[endIndex..];
        }

        if (sourceYaml[startIndex] != '-')
            throw new FormatException("The AdGuard rewrites must be declared under filtering.");
        var startOfLine = LineStart(sourceYaml, startIndex);
        var endOfBlock = TrimBlockEnd(sourceYaml, endIndex, startOfLine);
        var rewritesKey = Key(filters!, "rewrites");
        var indent = new string(' ', Math.Max(startIndex - startOfLine, checked((int)rewritesKey.Start.Column + 1)));
        var comments = sourceYaml[startOfLine..endOfBlock].Split('\n')
            .Where(line => line.TrimStart().StartsWith('#'));
        var replacement = string.Concat(comments.Select(line => line.TrimEnd('\r') + newline)) +
            indent + sequence + newline;
        return sourceYaml[..startOfLine] + replacement + sourceYaml[endOfBlock..];
    }

    private static string InsertField(string source, YamlMappingNode map, string field, string newline)
    {
        var end = CollectionEnd(source, map.Start);
        if (map.Style == MappingStyle.Flow)
        {
            if (end == 0 || source[end - 1] != '}')
                throw new FormatException("The AdGuard mapping is missing its closing brace.");
            return source[..(end - 1)] + (map.Children.Count == 0 ? "" : ", ") + field + source[(end - 1)..];
        }

        var start = Index(map.Start);
        var indent = new string(' ', checked((int)map.Start.Column - 1));
        var insertion = TrimBlockEnd(source, end, LineStart(source, start));
        var prefix = insertion > 0 && source[insertion - 1] != '\n' ? newline : "";
        return source[..insertion] + prefix + indent + field + newline + source[insertion..];
    }

    private static int TrimBlockEnd(string source, int end, int minimum)
    {
        if (end < source.Length)
            end = LineStart(source, end);
        while (end > minimum)
        {
            var start = LineStart(source, end - 1);
            var text = source.AsSpan(start, end - start).TrimStart();
            if (!text.IsEmpty && text[0] != '#')
                break;
            end = start;
        }
        return end;
    }

    private static int CollectionEnd(string source, Mark start)
    {
        var parser = new Parser(new StringReader(source));
        var depth = 0;
        while (parser.MoveNext())
        {
            switch (parser.Current)
            {
                case MappingStart or SequenceStart when depth > 0 || parser.Current.Start.Index == start.Index:
                    depth++;
                    break;
                case MappingEnd or SequenceEnd when depth > 0:
                    if (--depth == 0)
                        return Index(parser.Current.End);
                    break;
            }
        }
        throw new FormatException("The AdGuard collection has no closing boundary.");
    }

    private static int LineStart(string source, int index) => index <= 0 ? 0 : source.LastIndexOf('\n', index - 1) + 1;
    private static int Index(Mark mark) => checked((int)mark.Index);

    private static YamlNode Flow(YamlNode node) => node switch
    {
        YamlSequenceNode sequence => new YamlSequenceNode(sequence.Children.Select(Flow)) { Style = SequenceStyle.Flow },
        YamlMappingNode map => new YamlMappingNode(map.Children.Select(pair =>
            new KeyValuePair<YamlNode, YamlNode>(Flow(pair.Key), Flow(pair.Value)))) { Style = MappingStyle.Flow },
        YamlScalarNode scalar => new YamlScalarNode(scalar.Value)
        {
            Style = scalar.Style is ScalarStyle.Any or ScalarStyle.Plain ? ScalarStyle.Plain : ScalarStyle.DoubleQuoted,
            Tag = scalar.Tag
        },
        _ => throw new FormatException("Invalid AdGuard rewrite.")
    };

    private static YamlMappingNode WithChild(YamlMappingNode map, string key, YamlNode value)
    {
        var updated = new YamlMappingNode(map.Children) { Style = map.Style, Tag = map.Tag };
        updated.Children[new YamlScalarNode(key)] = value;
        return updated;
    }

    private static YamlScalarNode Scalar(string value) => new(value) { Style = YamlDotNet.Core.ScalarStyle.SingleQuoted };

    private static YamlScalarNode Key(YamlMappingNode map, string name) =>
        map.Children.Keys.OfType<YamlScalarNode>().Single(key => key.Value == name);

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
