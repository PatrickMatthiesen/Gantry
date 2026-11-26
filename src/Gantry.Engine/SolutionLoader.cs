using System.Globalization;
using System.Runtime.CompilerServices;
using Gantry.Core.Model;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Gantry.Engine;

public sealed class SolutionLoader
{
    public const string DefaultFileName = "gantry.solution.yaml";

    public SolutionManifest Load(string path)
    {
        if (Directory.Exists(path))
            path = Path.Combine(path, DefaultFileName);

        return Read(path, (file, root) =>
        {
            var directory = Path.GetDirectoryName(file)!;
            var environments = Optional(root, "environments") is { } entries
                ? Strings(entries, file).Select(entry => Path.Combine(directory, entry))
                : FindEnvironments(directory);
            return new SolutionManifest(RequiredString(root, "name", file))
            {
                PipelineProjects = Optional(root, "pipelineProjects") is { } projects ? Strings(projects, file) : [],
                Environments = environments.Select(LoadEnvironment).ToArray()
            };
        });
    }

    public EnvironmentConfig LoadEnvironment(string path) => Read(path, (file, root) =>
    {
        var inputs = Optional(root, "inputs") is { } values ? Map(values, file) : new YamlMappingNode();
        var environment = new EnvironmentConfig(OptionalString(root, "name", file) ?? Path.GetFileNameWithoutExtension(file))
        {
            Targets = Entries(root, "targets", file).Select(node => Target(Map(node, file), file)).ToArray(),
            SecretProviders = Entries(root, "secretProviders", file)
                .Select(node => Provider(Map(node, file), file)).ToArray(),
            Inputs = Dictionary(inputs, file, recognizeSecrets: true)
        };
        EnvironmentSources.Add(environment, new EnvironmentSource(file, Line(inputs.Start) ?? Line(root.Start),
            inputs.Children.ToDictionary(pair => Scalar(pair.Key, file), pair => Line(pair.Key.Start)!.Value,
                StringComparer.Ordinal)));
        return environment;
    });

    private static IEnumerable<string> FindEnvironments(string directory)
    {
        var path = Path.Combine(directory, "environments");
        return Directory.Exists(path)
            ? Directory.EnumerateFiles(path).Where(file => Path.GetExtension(file) is ".yaml" or ".yml")
                .Order(StringComparer.Ordinal)
            : [];
    }

    private static T Read<T>(string path, Func<string, YamlMappingNode, T> parse)
    {
        var fullPath = Path.GetFullPath(path);
        try
        {
            using var reader = File.OpenText(fullPath);
            var yaml = new YamlStream();
            yaml.Load(reader);
            if (yaml.Documents.Count != 1)
                throw Invalid(fullPath, null, "Expected one YAML document.");
            return parse(fullPath, Map(yaml.Documents[0].RootNode, fullPath));
        }
        catch (YamlException exception)
        {
            throw Invalid(fullPath, Line(exception.Start), "Invalid YAML syntax or duplicate mapping key.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new SolutionLoadException(new Diagnostic("YAML_UNREADABLE", DiagnosticSeverity.Error,
                "Could not read the YAML file.", fullPath));
        }
    }

    private static TargetHost Target(YamlMappingNode map, string file)
    {
        var osNode = Required(map, "os", file);
        var os = Scalar(osNode, file).ToLowerInvariant() switch
        {
            "linux" => TargetOs.Linux,
            "windows" => TargetOs.Windows,
            _ => throw Invalid(file, Line(osNode.Start), "Target OS must be Linux or Windows.")
        };
        var port = Optional(map, "port") is { } portNode
            ? Value(portNode, file) is long number and >= 1 and <= 65535
                ? (int)number
                : throw Invalid(file, Line(portNode.Start), "Port must be an integer between 1 and 65535.")
            : 22;
        var elevate = Optional(map, "elevate") is { } elevateNode
            ? Value(elevateNode, file) is bool enabled
                ? enabled
                : throw Invalid(file, Line(elevateNode.Start), "Elevate must be a boolean.")
            : false;
        return new TargetHost(RequiredString(map, "id", file), RequiredString(map, "address", file), os)
        {
            User = OptionalString(map, "user", file),
            Port = port,
            Elevate = elevate,
            Groups = Optional(map, "groups") is { } groups ? Strings(groups, file) : [],
            Variables = OptionalDictionary(map, "variables", file)
        };
    }

    private static SecretProviderConfig Provider(YamlMappingNode map, string file) =>
        new(RequiredString(map, "id", file), RequiredString(map, "kind", file))
        {
            Settings = OptionalDictionary(map, "settings", file)
        };

    private static IReadOnlyDictionary<string, object?> OptionalDictionary(YamlMappingNode map, string key, string file) =>
        Optional(map, key) is { } node ? Dictionary(Map(node, file), file) : new Dictionary<string, object?>();

    private static Dictionary<string, object?> Dictionary(YamlMappingNode map, string file, bool recognizeSecrets = false) =>
        map.Children.ToDictionary(pair => Scalar(pair.Key, file),
            pair => Value(pair.Value, file, recognizeSecrets), StringComparer.Ordinal);

    private static object? Value(YamlNode node, string file, bool recognizeSecrets = false)
    {
        if (node is YamlMappingNode map)
        {
            var tagged = !map.Tag.IsEmpty && map.Tag.Value == "!secret";
            if (tagged || recognizeSecrets && map.Children.Count is 2 or 3 &&
                Optional(map, "provider") is not null && Optional(map, "key") is not null &&
                (map.Children.Count == 2 || Optional(map, "version") is not null))
            {
                return new SecretRef(RequiredString(map, "provider", file), RequiredString(map, "key", file),
                    OptionalString(map, "version", file) ?? "latest");
            }
            return Dictionary(map, file);
        }
        if (node is YamlSequenceNode sequence)
            return sequence.Children.Select(child => Value(child, file)).ToArray();

        var scalar = (YamlScalarNode)node;
        var value = scalar.Value ?? "";
        if ((!scalar.Tag.IsEmpty && scalar.Tag.Value == "tag:yaml.org,2002:str") ||
            scalar.Style is not (ScalarStyle.Plain or ScalarStyle.Any))
            return value;
        if (value is "" or "~" || value.Equals("null", StringComparison.OrdinalIgnoreCase))
            return null;
        if (bool.TryParse(value, out var boolean))
            return boolean;
        if (long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer))
            return integer;
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
            double.IsFinite(number))
            return number;
        return value;
    }

    private static string[] Strings(YamlNode node, string file) =>
        Sequence(node, file).Select(child => NonEmpty(child, file)).ToArray();

    private static IEnumerable<YamlNode> Entries(YamlMappingNode map, string key, string file) =>
        Optional(map, key) is { } node ? Sequence(node, file) : [];

    private static IEnumerable<YamlNode> Sequence(YamlNode node, string file) =>
        node is YamlSequenceNode sequence ? sequence.Children
            : throw Invalid(file, Line(node.Start), "Expected a YAML sequence.");

    private static YamlMappingNode Map(YamlNode node, string file) =>
        node as YamlMappingNode ?? throw Invalid(file, Line(node.Start), "Expected a YAML mapping.");

    private static YamlNode? Optional(YamlMappingNode map, string key) => map.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;

    private static YamlNode Required(YamlMappingNode map, string key, string file) =>
        Optional(map, key) ?? throw Invalid(file, Line(map.Start), $"Missing required YAML field '{key}'.");

    private static string RequiredString(YamlMappingNode map, string key, string file) => NonEmpty(Required(map, key, file), file);

    private static string? OptionalString(YamlMappingNode map, string key, string file) =>
        Optional(map, key) is { } node ? NonEmpty(node, file) : null;

    private static string NonEmpty(YamlNode node, string file) =>
        node is YamlScalarNode && Value(node, file) is string value && !string.IsNullOrWhiteSpace(value) ? value
            : throw Invalid(file, Line(node.Start), "Expected a non-empty YAML scalar.");

    private static string Scalar(YamlNode node, string file) =>
        node is YamlScalarNode { Value: { } value } ? value
            : throw Invalid(file, Line(node.Start), "Expected a YAML scalar.");

    private static int? Line(Mark mark) => mark.Line > 0 ? checked((int)mark.Line) : null;

    private static SolutionLoadException Invalid(string file, int? line, string message) =>
        new(new Diagnostic("YAML_INVALID", DiagnosticSeverity.Error, message, file, line));
}

public sealed class SolutionLoadException(Diagnostic diagnostic) : Exception(diagnostic.Message)
{
    public Diagnostic Diagnostic { get; } = diagnostic;
}

internal sealed record EnvironmentSource(string File, int? InputsLine, IReadOnlyDictionary<string, int> InputLines);

internal static class EnvironmentSources
{
    private static readonly ConditionalWeakTable<EnvironmentConfig, EnvironmentSource> Sources = new();

    public static void Add(EnvironmentConfig environment, EnvironmentSource source) => Sources.Add(environment, source);

    public static EnvironmentSource? Find(EnvironmentConfig environment) => Sources.TryGetValue(environment, out var source)
        ? source
        : null;
}
