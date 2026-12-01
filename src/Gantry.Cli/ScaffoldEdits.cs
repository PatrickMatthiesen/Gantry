using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace Gantry.Cli;

internal static partial class ScaffoldEdits
{
    private static readonly CSharpParseOptions HostParseOptions = CSharpParseOptions.Default
        .WithLanguageVersion(LanguageVersion.Preview)
        .WithFeatures([new("FileBasedProgram", "true")]);

    public static string AddProject(string manifest, string name)
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(manifest));
        var root = (YamlMappingNode)yaml.Documents[0].RootNode;
        if (!root.Children.TryGetValue(new YamlScalarNode("projects"), out var node))
            return manifest;

        var projects = (YamlSequenceNode)node;
        if (projects.Children.OfType<YamlScalarNode>().Any(entry => entry.Value == name))
            return manifest;
        if (!projects.Anchor.IsEmpty)
            throw new InvalidOperationException("Add the project to the anchored 'projects' list manually.");

        // Use token positions so an aliased project entry is edited at its use, not its definition.
        var (last, end) = ProjectListMarks(manifest, projects.Start);
        var scalar = name is "true" or "false" or "null" ? $"'{name}'" : name;
        if (projects.Style == SequenceStyle.Flow)
        {
            return projects.Children.Count == 0
                ? manifest.Insert(checked((int)end.Index), scalar)
                : manifest.Insert(checked((int)last.Index), $", {scalar}");
        }

        var lastEnd = checked((int)last.Index);
        var lineEnd = last.Column == 1 ? lastEnd : LineEnd(manifest, lastEnd);
        var indent = new string(' ', checked((int)projects.Start.Column - 1));
        var newline = NewLine(manifest);
        var entry = indent + "- " + scalar + newline;
        return lineEnd == manifest.Length && !manifest.EndsWith('\n')
            ? manifest + newline + entry
            : manifest.Insert(lineEnd, entry);
    }

    private static (Mark Last, Mark End) ProjectListMarks(string manifest, Mark start)
    {
        var parser = new Parser(new StringReader(manifest));
        while (parser.MoveNext())
        {
            if (parser.Current is not SequenceStart sequence || sequence.Start.Index != start.Index)
                continue;

            var last = sequence.End;
            while (parser.MoveNext() && parser.Current is Scalar or AnchorAlias)
                last = parser.Current.End;
            if (parser.Current is SequenceEnd end)
                return (last, end.Start);
            break;
        }

        throw new InvalidOperationException("Could not locate the 'projects' list in the manifest.");
    }

    public static string? RegisterPipeline(string host, string name, string builder, string registration,
        string hostDisplayName = "gantry.cs")
    {
        var root = CSharpSyntaxTree.ParseText(host, HostParseOptions).GetCompilationUnitRoot();
        var matching = root.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(call =>
                call.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "AddPipeline" } &&
                TryGetStringArgument(call.ArgumentList, "name", 0, out var existingName) &&
                string.Equals(existingName, name, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (matching.Length > 0)
        {
            if (matching.Length == 1 && IsMatchingRegistration(matching[0].ArgumentList, name, builder))
                return host;

            throw new InvalidOperationException(
                $"Pipeline '{name}' is already registered in '{hostDisplayName}' for a different builder or project. Remove or rename the existing registration first.");
        }

        var entryPoints = root.Members.OfType<GlobalStatementSyntax>()
            .Select(global => global.Statement switch
            {
                ReturnStatementSyntax statement => statement.Expression,
                ExpressionStatementSyntax statement => statement.Expression,
                _ => null
            })
            .Select(expression => expression is AwaitExpressionSyntax awaitExpression
                ? awaitExpression.Expression : expression)
            .OfType<InvocationExpressionSyntax>()
            .Select(call => call.Expression)
            .OfType<MemberAccessExpressionSyntax>()
            .Where(access => access.Name.Identifier.ValueText == "RunAsync" && IsHostBuilder(access.Expression, root))
            .ToArray();
        if (entryPoints.Length != 1)
            return null;

        var position = entryPoints[0].OperatorToken.SpanStart;
        var lineStart = LineStart(host, position);
        var indent = host[lineStart..position];
        var insertion = indent.All(char.IsWhiteSpace) ? registration + NewLine(host) + indent : registration;
        return host.Insert(position, insertion);
    }

    private static bool IsMatchingRegistration(ArgumentListSyntax arguments, string name, string builder)
    {
        if (!TryGetStringArgument(arguments, "project", 2, out var existingProject) ||
            !string.Equals(existingProject, name, StringComparison.Ordinal))
            return false;

        var buildArg = FindArgument(arguments, "build", 1);
        if (buildArg is null)
            return false;

        var buildText = buildArg.Expression.WithoutTrivia().ToString();
        return string.Equals(buildText, builder, StringComparison.Ordinal) ||
            buildText.EndsWith("." + builder, StringComparison.Ordinal);
    }

    private static bool TryGetStringArgument(ArgumentListSyntax arguments, string parameterName, int position, out string value)
    {
        if (FindArgument(arguments, parameterName, position)?.Expression is LiteralExpressionSyntax literal &&
            literal.IsKind(SyntaxKind.StringLiteralExpression))
        {
            value = literal.Token.ValueText;
            return true;
        }

        value = "";
        return false;
    }

    private static ArgumentSyntax? FindArgument(ArgumentListSyntax arguments, string parameterName, int position)
    {
        foreach (var argument in arguments.Arguments)
        {
            if (argument.NameColon?.Name.Identifier.ValueText == parameterName)
                return argument;
        }

        return position < arguments.Arguments.Count && arguments.Arguments[position].NameColon is null
            ? arguments.Arguments[position]
            : null;
    }

    private static bool IsHostBuilder(ExpressionSyntax expression, CompilationUnitSyntax root)
    {
        if (expression is IdentifierNameSyntax identifier)
        {
            var declaration = root.Members.OfType<GlobalStatementSyntax>().Select(global => global.Statement)
                .OfType<LocalDeclarationStatementSyntax>()
                .SelectMany(statement => statement.Declaration.Variables)
                .FirstOrDefault(variable => variable.Identifier.ValueText == identifier.Identifier.ValueText);
            if (declaration?.Initializer is not { Value: var initializer })
                return false;

            expression = initializer;
        }

        while (expression is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access })
        {
            if (access.Name.Identifier.ValueText == "CreateBuilder" &&
                access.Expression.GetLastToken().ValueText == "GantryHost")
                return true;
            expression = access.Expression;
        }
        return false;
    }

    public static string SetPackage(string host, string package, string version)
    {
        var root = CSharpSyntaxTree.ParseText(host, HostParseOptions).GetCompilationUnitRoot();
        var insertAt = host.StartsWith("#!", StringComparison.Ordinal) ? LineEnd(host, 0) : 0;
        var existing = new List<Match>();
        foreach (var trivia in root.GetLeadingTrivia())
        {
            if (!trivia.HasStructure || !trivia.ToString().StartsWith("#:", StringComparison.Ordinal))
                continue;

            var lineStart = LineStart(host, trivia.SpanStart);
            insertAt = LineEnd(host, trivia.SpanStart);
            var match = PackageDirective().Match(host, lineStart, insertAt - lineStart);
            if (match.Success && match.Groups["id"].Value.Equals(package, StringComparison.OrdinalIgnoreCase))
                existing.Add(match);
        }

        if (existing.Count == 0)
        {
            var newline = NewLine(host);
            var prefix = insertAt > 0 && host[insertAt - 1] != '\n' ? newline : "";
            return host.Insert(insertAt, $"{prefix}#:package {package}@{version}{newline}");
        }

        // Keep the spelling and position of the first directive for this ID.
        foreach (var duplicate in existing.Skip(1).Reverse())
            host = host.Remove(duplicate.Index, LineEnd(host, duplicate.Index) - duplicate.Index);

        var target = existing[0];
        var oldVersion = target.Groups["version"];
        return oldVersion.Success
            ? host.Remove(oldVersion.Index, oldVersion.Length).Insert(oldVersion.Index, version)
            : host.Insert(target.Groups["id"].Index + target.Groups["id"].Length, $"@{version}");
    }

    public static string NewLine(string text) => text.IndexOf('\n') switch
    {
        > 0 and var index when text[index - 1] == '\r' => "\r\n",
        >= 0 => "\n",
        _ => Environment.NewLine
    };

    private static int LineStart(string text, int position) =>
        position == 0 ? 0 : text.LastIndexOf('\n', position - 1) + 1;

    private static int LineEnd(string text, int position)
    {
        var newline = text.IndexOf('\n', position);
        return newline < 0 ? text.Length : newline + 1;
    }

    [GeneratedRegex(@"\G[ \t]*#:package[ \t]+(?<id>[A-Za-z0-9_.-]+)(?:@(?<version>[^\s]+))?(?=\s|\z)")]
    private static partial Regex PackageDirective();
}
