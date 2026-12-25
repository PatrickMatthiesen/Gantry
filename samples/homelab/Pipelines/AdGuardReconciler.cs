using System.Text;
using System.Text.Json;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;
using Tokens = YamlDotNet.Core.Tokens;

namespace Gantry.Samples.Homelab;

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
        var reconciled = new List<(int? Original, YamlNode Node, bool Reformat)>();
        var changed = false;
        var replaceSequence = false;
        var edits = new List<(int Start, int End, string Text)>();

        if (rewrites is not null)
        {
            for (var index = 0; index < rewrites.Children.Count; index++)
            {
                var node = rewrites.Children[index];
                var reformat = false;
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
                            replaceSequence = reformat = true;
                        item = WithChild(item, "answer", Scalar(entry.Answer));
                        changed = true;
                    }
                }

                reconciled.Add((index, item, reformat));
            }
        }

        foreach (var (key, rewrite) in managed)
        {
            if (seen.Contains(key))
                continue;

            reconciled.Add((null, new YamlMappingNode
            {
                { "domain", Scalar(rewrite.Domain) },
                { "answer", Scalar(rewrite.Answer) }
            }, true));
            replaceSequence = changed = true;
        }

        if (!changed)
            return sourceYaml;

        if (filters is not null && filters.Start.Index < Key(root, "filtering").End.Index ||
            rewrites is not null && rewrites.Start.Index < Key(filters!, "rewrites").End.Index)
            throw new FormatException("Declare filtering and its rewrites directly to update them.");
        var newline = sourceYaml.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        if (rewrites is null)
        {
            var sequence = "[" + string.Join(", ", reconciled.Select(entry => Serialize(entry.Node))) + "]";
            return Validate(InsertField(sourceYaml, filters ?? root, filters is null
                ? "filtering: {rewrites: " + sequence + "}" : "rewrites: " + sequence, newline));
        }

        var startIndex = Index(rewrites.Start);
        var block = rewrites.Style == SequenceStyle.Block;
        var start = block ? LineStart(sourceYaml, startIndex) : startIndex;
        var end = block ? TrimBlockEnd(sourceYaml, rewriteEnd, start) : rewriteEnd + 1;
        if (sourceYaml[startIndex] != (block ? '-' : '['))
            throw new FormatException("The AdGuard rewrites must be declared under filtering.");

        var scanner = new Scanner(new StringReader(sourceYaml), skipComments: false);
        var tokens = new List<Tokens.Token>();
        while (scanner.MoveNext())
        {
            if (scanner.Current is { } token && token.Start.Index >= startIndex && token.Start.Index < end)
                tokens.Add(token);
        }
        if (tokens.Any(token => token is Tokens.Anchor))
            throw new FormatException("Declare anchors outside filtering.rewrites to update the sequence.");
        if (!block && replaceSequence && tokens.Any(token => token is Tokens.AnchorAlias))
            throw new FormatException("Declare flow rewrites directly before replacing the sequence.");
        if (!replaceSequence)
            return Validate(ApplyEdits(sourceYaml, 0, sourceYaml.Length, edits));

        var originals = block
            ? tokens.OfType<Tokens.BlockEntry>().Where(token => token.Start.Column == rewrites.Start.Column)
                .Select(token => LineStart(sourceYaml, Index(token.Start))).ToArray()
            : FlowEntryStarts(sourceYaml, startIndex);
        if (originals.Length != rewrites.Children.Count)
            throw new FormatException("Could not locate each AdGuard rewrite.");

        var comments = tokens.OfType<Tokens.Comment>().ToArray();
        var indent = new string(' ', block ? startIndex - start : IndexColumn(Key(filters!, "rewrites").Start) + 2);
        var replacement = new StringBuilder();
        if (!block)
        {
            replacement.Append('[').Append(newline);
            foreach (var comment in comments.Where(comment => originals.Length == 0 || Index(comment.Start) < originals[0]))
                replacement.Append(indent).Append(CommentText(comment)).Append(newline);
        }
        var survivors = reconciled.Where(entry => entry.Original.HasValue).ToDictionary(entry => entry.Original!.Value);
        for (var index = 0; index < originals.Length; index++)
        {
            var entryStart = originals[index];
            var entryEnd = index + 1 < originals.Length ? originals[index + 1] : end;
            if (survivors.TryGetValue(index, out var entry))
            {
                if (block && !entry.Reformat)
                {
                    replacement.Append(ApplyEdits(sourceYaml, entryStart, entryEnd, edits));
                    if (replacement[^1] != '\n')
                        replacement.Append(newline);
                    continue;
                }
                var entryComments = comments.Where(comment => Index(comment.Start) >= entryStart && Index(comment.Start) < entryEnd);
                AppendEntry(entry.Node, entryComments);
            }
            else
            {
                foreach (var comment in comments.Where(comment => !comment.IsInline &&
                    Index(comment.Start) >= entryStart && Index(comment.Start) < entryEnd))
                    replacement.Append(indent).Append(CommentText(comment)).Append(newline);
            }
        }
        foreach (var entry in reconciled.Where(entry => entry.Original is null))
            AppendEntry(entry.Node, []);

        if (!block)
            replacement.Append(indent).Append(']');
        else if (reconciled.Count == 0)
            replacement.Append(' ', Math.Max(indent.Length, IndexColumn(Key(filters!, "rewrites").Start) + 1)).Append("[]").Append(newline);
        return Validate(sourceYaml[..start] + replacement + sourceYaml[end..]);

        void AppendEntry(YamlNode node, IEnumerable<Tokens.Comment> entryComments)
        {
            replacement.Append(indent).Append(block ? "- " : "").Append(Serialize(node));
            if (!block)
                replacement.Append(',');
            var firstComment = true;
            foreach (var comment in entryComments)
            {
                replacement.Append(firstComment ? " " : indent).Append(CommentText(comment)).Append(newline);
                firstComment = false;
            }
            if (firstComment)
                replacement.Append(newline);
        }

        ReadOnlySpan<char> CommentText(Tokens.Comment comment) =>
            sourceYaml.AsSpan(Index(comment.Start), Index(comment.End) - Index(comment.Start));
    }

    private static int[] FlowEntryStarts(string source, int start)
    {
        var parser = new Parser(new StringReader(source));
        var depth = 0;
        var starts = new List<int>();
        while (parser.MoveNext())
        {
            var current = parser.Current!;
            if (depth == 0)
            {
                if (current is SequenceStart && Index(current.Start) == start)
                    depth = 1;
                continue;
            }
            if (depth == 1 && current is NodeEvent or AnchorAlias)
                starts.Add(Index(current.Start));
            depth += current.NestingIncrease;
            if (depth == 0)
                return starts.ToArray();
        }
        throw new FormatException("The AdGuard rewrites have no closing boundary.");
    }

    private static string ApplyEdits(string source, int start, int end, List<(int Start, int End, string Text)> edits)
    {
        var result = source[start..end];
        foreach (var edit in edits.Where(edit => edit.Start >= start && edit.End <= end).OrderByDescending(edit => edit.Start))
            result = result[..(edit.Start - start)] + edit.Text + result[(edit.End - start)..];
        return result;
    }

    private static string Validate(string yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        if (stream.Documents.Count != 1)
            throw new FormatException("The updated AdGuard configuration must contain one YAML document.");
        return yaml;
    }

    private static string Serialize(YamlNode node)
    {
        using var output = new StringWriter();
        new YamlStream(new YamlDocument(Flow(node, new(ReferenceEqualityComparer.Instance)))).Save(output, assignAnchors: false);
        var yaml = output.ToString().Trim();
        if (yaml.EndsWith("...", StringComparison.Ordinal))
            yaml = yaml[..^3].TrimEnd();
        return string.Join(' ', yaml.Split('\n', StringSplitOptions.TrimEntries));
    }

    private static string InsertField(string source, YamlMappingNode map, string field, string newline)
    {
        var end = CollectionEnd(source, map.Start);
        if (map.Style == MappingStyle.Flow)
        {
            if (end >= source.Length || source[end] != '}')
                throw new FormatException("The AdGuard mapping is missing its closing brace.");
            return source[..end] + (map.Children.Count == 0 ? "" : ", ") + field + source[end..];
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

    private static int IndexColumn(Mark mark) => checked((int)mark.Column - 1);

    private static YamlNode Flow(YamlNode node, HashSet<YamlNode> ancestors)
    {
        if (!ancestors.Add(node))
            throw new FormatException("An AdGuard rewrite contains a recursive YAML alias.");

        var result = node switch
        {
            YamlSequenceNode sequence => (YamlNode)new YamlSequenceNode(sequence.Children.Select(child => Flow(child, ancestors)))
                { Style = SequenceStyle.Flow, Tag = sequence.Tag },
            YamlMappingNode map => new YamlMappingNode(map.Children.Select(pair =>
                new KeyValuePair<YamlNode, YamlNode>(Flow(pair.Key, ancestors), Flow(pair.Value, ancestors))))
                { Style = MappingStyle.Flow, Tag = map.Tag },
            YamlScalarNode scalar => new YamlScalarNode(scalar.Value)
            {
                Style = scalar.Style is ScalarStyle.Any or ScalarStyle.Plain ? ScalarStyle.Plain : ScalarStyle.DoubleQuoted,
                Tag = scalar.Tag
            },
            _ => throw new FormatException("Invalid AdGuard rewrite.")
        };
        ancestors.Remove(node);
        return result;
    }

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
