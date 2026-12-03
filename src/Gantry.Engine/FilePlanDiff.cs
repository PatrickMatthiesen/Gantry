using System.Globalization;
using System.Text;
using Gantry.Secrets;

namespace Gantry.Engine;

internal static class FilePlanDiff
{
    private const int MaxInputBytes = 512 * 1024;
    private const int MaxComparisonCells = 1_000_000;
    private const int ContextLines = 3;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static (string Summary, string? Diff) Describe(string path, ReadOnlyMemory<byte>? current, ReadOnlyMemory<byte> desired,
        SecretRedactor redactor)
    {
        var oldBytes = current.GetValueOrDefault().Span;
        var newBytes = desired.Span;
        var size = $"{oldBytes.Length} to {newBytes.Length} bytes.";
        if (!IsText(oldBytes) || !IsText(newBytes))
            return ($"Binary file content changes from {size}", null);

        var summary = $"File content changes from {size}";
        const string RedactionOmitted = " Diff omitted because redaction could not complete within its limits.";
        var output = new DiffOutput();
        var redactedPath = redactor.RedactFileText(path);
        if (redactedPath is null)
            return (summary + RedactionOmitted, null);
        var displayPath = EscapeControls(redactedPath);
        if (!output.Append(current.HasValue ? $"--- {displayPath}" : "--- /dev/null") ||
            !output.Append($"+++ {displayPath}"))
            return (summary, output.Truncate());

        // Never redact a partial input: a secret or pattern may extend beyond the cutoff.
        if (oldBytes.Length > MaxInputBytes || newBytes.Length > MaxInputBytes)
            return (summary, output.Truncate());

        if (redactor.RedactFileText(StrictUtf8.GetString(oldBytes)) is not { } oldText ||
            redactor.RedactFileText(StrictUtf8.GetString(newBytes)) is not { } newText)
            return (summary + RedactionOmitted, null);
        if (current.HasValue && oldText == newText)
            return (summary + " Changes hidden by redaction.", null);

        // Redaction can expand text, for example when a short active value occurs repeatedly.
        if (oldText.Length > MaxInputBytes || newText.Length > MaxInputBytes)
            return (summary, output.Truncate());

        var edits = Compare(SplitLines(oldText), SplitLines(newText));
        return (summary, AppendHunks(output, edits));
    }

    private static bool IsText(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Contains((byte)0))
            return false;

        try
        {
            // Validate the entire input even when it is too large to render.
            StrictUtf8.GetCharCount(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static Line[] SplitLines(string text)
    {
        var lines = new List<Line>();
        var start = 0;
        while (start < text.Length)
        {
            var end = text.IndexOf('\n', start);
            if (end < 0)
            {
                lines.Add(new Line(text[start..], false));
                break;
            }

            lines.Add(new Line(text[start..end], true));
            start = end + 1;
        }
        return lines.ToArray();
    }

    private static List<Edit> Compare(Line[] before, Line[] after)
    {
        var edits = new List<Edit>();
        var prefix = 0;
        while (prefix < before.Length && prefix < after.Length && before[prefix] == after[prefix])
            edits.Add(new Edit(' ', before[prefix++]));

        var oldEnd = before.Length;
        var newEnd = after.Length;
        while (oldEnd > prefix && newEnd > prefix && before[oldEnd - 1] == after[newEnd - 1])
        {
            oldEnd--;
            newEnd--;
        }

        var oldCount = oldEnd - prefix;
        var newCount = newEnd - prefix;
        // Find a longest common subsequence within a fixed work limit. If the changed
        // region is too large, report it as one replacement instead of searching it.
        if (oldCount > 0 && newCount > 0 && (long)(oldCount + 1) * (newCount + 1) <= MaxComparisonCells)
        {
            // Intern lines so the inner loop only compares integers, even for long lines.
            var ids = new Dictionary<Line, int>();
            var oldIds = Enumerable.Range(prefix, oldCount).Select(i => Id(before[i])).ToArray();
            var newIds = Enumerable.Range(prefix, newCount).Select(i => Id(after[i])).ToArray();
            var lengths = new int[oldCount + 1, newCount + 1];
            for (var i = oldCount - 1; i >= 0; i--)
                for (var j = newCount - 1; j >= 0; j--)
                    lengths[i, j] = oldIds[i] == newIds[j]
                        ? lengths[i + 1, j + 1] + 1
                        : Math.Max(lengths[i + 1, j], lengths[i, j + 1]);

            var oldIndex = 0;
            var newIndex = 0;
            while (oldIndex < oldCount || newIndex < newCount)
            {
                if (oldIndex < oldCount && newIndex < newCount && oldIds[oldIndex] == newIds[newIndex])
                {
                    edits.Add(new Edit(' ', before[prefix + oldIndex++]));
                    newIndex++;
                }
                else if (oldIndex < oldCount &&
                    (newIndex == newCount || lengths[oldIndex + 1, newIndex] >= lengths[oldIndex, newIndex + 1]))
                    edits.Add(new Edit('-', before[prefix + oldIndex++]));
                else
                    edits.Add(new Edit('+', after[prefix + newIndex++]));
            }

            int Id(Line line)
            {
                if (!ids.TryGetValue(line, out var id))
                    ids.Add(line, id = ids.Count);
                return id;
            }
        }
        else
        {
            for (var i = prefix; i < oldEnd; i++)
                edits.Add(new Edit('-', before[i]));
            for (var i = prefix; i < newEnd; i++)
                edits.Add(new Edit('+', after[i]));
        }

        for (var i = oldEnd; i < before.Length; i++)
            edits.Add(new Edit(' ', before[i]));
        return edits;
    }

    private static string AppendHunks(DiffOutput output, List<Edit> edits)
    {
        var index = 0;
        var oldPosition = 0;
        var newPosition = 0;
        while (index < edits.Count)
        {
            var firstChange = index;
            while (firstChange < edits.Count && edits[firstChange].Prefix == ' ')
                firstChange++;
            if (firstChange == edits.Count)
                break;

            var start = Math.Max(index, firstChange - ContextLines);
            oldPosition += start - index;
            newPosition += start - index;

            var lastChange = firstChange;
            for (var i = firstChange + 1; i < edits.Count && i - lastChange <= 2 * ContextLines + 1; i++)
                if (edits[i].Prefix != ' ')
                    lastChange = i;

            var end = Math.Min(edits.Count, lastChange + ContextLines + 1);
            var oldCount = 0;
            var newCount = 0;
            for (var i = start; i < end; i++)
            {
                if (edits[i].Prefix != '+')
                    oldCount++;
                if (edits[i].Prefix != '-')
                    newCount++;
            }

            if (!output.Append($"@@ -{Range(oldPosition, oldCount)} +{Range(newPosition, newCount)} @@"))
                return output.Truncate();

            for (var i = start; i < end; i++)
            {
                var edit = edits[i];
                if (!output.Append(edit.Prefix + EscapeControls(edit.Line.Text)) ||
                    (!edit.Line.HasNewline && !output.Append("\\ No newline at end of file")))
                    return output.Truncate();
            }

            oldPosition += oldCount;
            newPosition += newCount;
            index = end;
        }
        return output.ToString();
    }

    private static string Range(int preceding, int count) =>
        count == 1 ? FormattableString.Invariant($"{preceding + 1}") :
            FormattableString.Invariant($"{preceding + (count == 0 ? 0 : 1)},{count}");

    private static string EscapeControls(string text)
    {
        var result = new StringBuilder(text.Length);
        var offset = 0;
        foreach (var character in text.EnumerateRunes())
        {
            if (character.Value == '\\')
                result.Append("\\\\");
            else if (character.Value == '\r')
                result.Append("\\r");
            else if (character.Value == '\t')
                result.Append("\\t");
            else if (Rune.IsControl(character) ||
                Rune.GetUnicodeCategory(character) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                result.Append(character.IsBmp ? "\\u" : "\\U")
                    .Append(character.Value.ToString(character.IsBmp ? "X4" : "X8", CultureInfo.InvariantCulture));
            else
                result.Append(text.AsSpan(offset, character.Utf16SequenceLength));
            offset += character.Utf16SequenceLength;
        }
        return result.ToString();
    }

    private readonly record struct Line(string Text, bool HasNewline);
    private readonly record struct Edit(char Prefix, Line Line);

    private sealed class DiffOutput
    {
        private const int MaxLines = 200;
        private const int MaxBytes = 16 * 1024;
        private const string Marker = "... (diff truncated)";
        private readonly StringBuilder _text = new();
        private int _lines;
        private int _bytes;

        // Reserve room for a separator and marker. Append only complete, sanitized lines.
        public bool Append(string line)
        {
            var bytes = Encoding.UTF8.GetByteCount(line) + (_lines == 0 ? 0 : 1);
            if (_lines + 1 >= MaxLines || _bytes + bytes + Marker.Length + 1 > MaxBytes)
                return false;

            if (_lines > 0)
                _text.Append('\n');
            _text.Append(line);
            _lines++;
            _bytes += bytes;
            return true;
        }

        public string Truncate() => (_lines == 0 ? _text : _text.Append('\n')).Append(Marker).ToString();

        public override string ToString() => _text.ToString();
    }
}
