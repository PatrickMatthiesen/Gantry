using System.Globalization;
using System.Runtime.CompilerServices;
using Gantry.Core.Model;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Gantry.Engine;

public sealed class SolutionLoader
{
    private static readonly ConditionalWeakTable<SolutionManifest, IReadOnlyList<ProjectEntry>> Projects = new();

    public const string DefaultFileName = "gantry.solution.yaml";

    public SolutionManifest Load(string path)
    {
        if (Directory.Exists(path))
            path = Path.Combine(path, DefaultFileName);

        return Read(path, (file, root) =>
        {
            Keys(root, file, "name", "environments", "pipelineProjects", "projects");
            var directory = Path.GetDirectoryName(file)!;
            var environments = Optional(root, "environments") is { } entries
                ? Strings(entries, file).Select(entry => Path.Combine(directory, entry))
                : FindEnvironments(directory);
            var projectNodes = Optional(root, "projects") ?? Optional(root, "pipelineProjects");
            if (Optional(root, "projects") is not null && Optional(root, "pipelineProjects") is not null)
                throw Invalid(file, Line(projectNodes!.Start), "Use one project list.");
            var projects = projectNodes is null ? [] : Sequence(projectNodes, file).Select(node =>
            {
                var declared = NonEmpty(node, file);
                try
                {
                    return new ProjectEntry(declared, Path.GetFullPath(declared, directory), file, Line(node.Start));
                }
                catch (ArgumentException)
                {
                    throw Invalid(file, Line(node.Start), "Invalid pipeline project path.");
                }
            }).ToArray();
            var loaded = environments.Select(LoadEnvironment).ToArray();
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var environment in loaded)
            {
                var source = EnvironmentSources.Find(environment)!;
                if (!names.Add(environment.Name))
                    throw Invalid(source.File, source.RootLine, "Duplicate environment name.");
            }
            var solution = new SolutionManifest(RequiredString(root, "name", file))
            {
                PipelineProjects = projects.Select(project => project.Declared).ToArray(),
                Environments = loaded
            };
            Projects.Add(solution, projects);
            return solution;
        });
    }

    public IReadOnlyList<ProjectEntry> ProjectEntries(SolutionManifest solution) =>
        Projects.TryGetValue(solution, out var entries) ? entries : [];

    public EnvironmentConfig LoadEnvironment(string path) => Read(path, (file, root) =>
    {
        Keys(root, file, "name", "inputs", "targets", "secretProviders");
        var inputs = Optional(root, "inputs") is { } values ? Map(values, file) : new YamlMappingNode();
        var targets = Entries(root, "targets", file).Select(node => Map(node, file)).ToArray();
        var providers = Entries(root, "secretProviders", file).Select(node => Map(node, file)).ToArray();
        UniqueIds(targets, file, "target");
        UniqueIds(providers, file, "secret provider");
        var environment = new EnvironmentConfig(OptionalString(root, "name", file) ?? Path.GetFileNameWithoutExtension(file))
        {
            Targets = targets.Select(node => Target(node, file)).ToArray(),
            SecretProviders = providers.Select(node => Provider(node, file)).ToArray(),
            Inputs = Dictionary(inputs, file, recognizeSecrets: true)
        };
        EnvironmentSources.Add(environment, new EnvironmentSource(file, Line(root.Start), Line(inputs.Start) ?? Line(root.Start),
            Lines(inputs, file), providers.ToDictionary(node => RequiredString(node, "id", file), node =>
            {
                var settings = Optional(node, "settings") is { } settingsNode ? Map(settingsNode, file) : new YamlMappingNode();
                return new ProviderSource(Line(node.Start), Line(Required(node, "kind", file).Start), Lines(settings, file));
            }, StringComparer.Ordinal)));
        return environment;
    });

    private static Dictionary<string, int> Lines(YamlMappingNode map, string file) =>
        map.Children.ToDictionary(pair => Scalar(pair.Key, file), pair => Line(pair.Key.Start)!.Value, StringComparer.Ordinal);

    private static void UniqueIds(IEnumerable<YamlMappingNode> entries, string file, string kind)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var id = Required(entry, "id", file);
            if (!ids.Add(NonEmpty(id, file)))
                throw Invalid(file, Line(id.Start), $"Duplicate {kind} ID.");
        }
    }

    private static void Keys(YamlMappingNode node, string file, params string[] known)
    {
        foreach (var key in node.Children.Keys)
        {
            var name = Scalar(key, file);
            if (!known.Contains(name, StringComparer.Ordinal))
                throw Invalid(file, Line(key.Start), $"Unknown YAML field '{name}'.");
        }
    }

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
        Keys(map, file, "id", "address", "os", "port", "user", "elevate", "groups", "variables");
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

    private static SecretProviderConfig Provider(YamlMappingNode map, string file)
    {
        Keys(map, file, "id", "kind", "settings");
        return new SecretProviderConfig(RequiredString(map, "id", file), RequiredString(map, "kind", file))
        {
            Settings = OptionalDictionary(map, "settings", file)
        };
    }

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
                Keys(map, file, "provider", "key", "version");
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

public sealed record ProjectEntry(string Declared, string FullPath, string Manifest, int? Line);

internal sealed record ProviderSource(int? Line, int? KindLine, IReadOnlyDictionary<string, int> SettingLines);

internal sealed record EnvironmentSource(string File, int? RootLine, int? InputsLine,
    IReadOnlyDictionary<string, int> InputLines, IReadOnlyDictionary<string, ProviderSource> Providers);

internal static class EnvironmentSources
{
    private static readonly ConditionalWeakTable<EnvironmentConfig, EnvironmentSource> Sources = new();

    public static void Add(EnvironmentConfig environment, EnvironmentSource source) => Sources.Add(environment, source);

    public static EnvironmentSource? Find(EnvironmentConfig environment) => Sources.TryGetValue(environment, out var source)
        ? source
        : null;
}
