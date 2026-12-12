using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Gantry.Core.Model;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Gantry.Engine;

public sealed partial class SolutionLoader
{
    private static readonly ConditionalWeakTable<SolutionManifest, IReadOnlyList<ProjectEntry>> Projects = new();

    public const string DefaultFileName = SolutionManifest.DefaultFileName;

    public SolutionManifest Load(string path) => Load(path, null);

    /// <summary>Optionally records the path and SHA-256 of each YAML input as it is read.</summary>
    public SolutionManifest Load(string path, Action<string, string>? recordInputDigest)
    {
        if (Directory.Exists(path))
            path = Path.Combine(path, DefaultFileName);

        return Read(path, (file, root) =>
        {
            Keys(root, file, "name", "host", "environments", "pipelineProjects", "projects", "defaultEnvironment",
                "defaults", "environmentSchema", "targetSchemas", "sshProxies", "defaultProxy");
            var defaults = new ConfigValues();
            defaults.Merge(root, "defaults", file, ConfigLayer.SolutionDefaults);
            var proxies = new ProxySettings();
            proxies.Merge(root, file, ConfigLayer.SolutionDefaults);
            var environmentSchema = Optional(root, "environmentSchema") is { } schema
                ? Schema(Map(schema, file), file) : null;
            var targetSchemas = ReadTargetSchemas(root, file);
            var directory = Path.GetDirectoryName(file)!;
            var environments = Optional(root, "environments") is { } entries
                ? Strings(entries, file).Select(entry => Path.Combine(directory, entry))
                : FindEnvironments(directory);
            var projects = ReadProjects(file, root);
            var host = ReadHost(file, root);
            var realRoot = ResolveRealPath(directory);
            var projectFolders = FindProjectFolders(directory, realRoot);
            var loaded = environments.Select(path => LoadEnvironment(path, defaults, environmentSchema, targetSchemas,
                proxies, projectFolders, realRoot, recordInputDigest)).ToArray();
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var environment in loaded)
            {
                var source = EnvironmentSources.Find(environment)!;
                if (!names.Add(environment.Name))
                    throw Invalid(source.File, source.RootLine, "Duplicate environment name.");
            }
            var solution = new SolutionManifest(RequiredString(root, "name", file))
            {
                Host = host?.Declared,
                DefaultEnvironment = OptionalString(root, "defaultEnvironment", file),
                SshProxies = proxies.Definitions,
                DefaultProxy = proxies.DefaultProxy,
                Defaults = defaults.Values,
                EnvironmentSchema = environmentSchema,
                TargetSchemas = targetSchemas,
                PipelineProjects = projects.Select(project => project.Declared).ToArray(),
                Environments = loaded
            };
            Projects.Add(solution, projects);
            return solution;
        }, recordInputDigest);
    }

    public IReadOnlyList<ProjectEntry> ProjectEntries(SolutionManifest solution) =>
        Projects.TryGetValue(solution, out var entries) ? entries : [];

    public IReadOnlyList<ProjectEntry> LoadProjectEntries(string path) =>
        Read(Directory.Exists(path) ? Path.Combine(path, DefaultFileName) : path, ReadProjects);

    public (ProjectEntry? Host, IReadOnlyList<ProjectEntry> Projects) LoadLaunchEntries(string path) =>
        Read(Directory.Exists(path) ? Path.Combine(path, DefaultFileName) : path, (file, root) =>
        {
            var directory = Path.GetDirectoryName(file)!;
            FindProjectFolders(directory, ResolveRealPath(directory));
            return (ReadHost(file, root), ReadProjects(file, root));
        });

    private static ProjectEntry? ReadHost(string file, YamlMappingNode root) =>
        Optional(root, "host") is { } node ? ReadProjectPath(file, node) : null;

    private static IReadOnlyList<ProjectEntry> ReadProjects(string file, YamlMappingNode root)
    {
        var projects = Optional(root, "projects");
        var legacyProjects = Optional(root, "pipelineProjects");
        if (projects is not null && legacyProjects is not null)
            throw Invalid(file, Line(projects.Start), "Use one project list.");
        var nodes = projects ?? legacyProjects;
        return nodes is null ? [] : Sequence(nodes, file).Select(node => ReadProjectPath(file, node)).ToArray();
    }

    private static ProjectEntry ReadProjectPath(string file, YamlNode node)
    {
        var declared = NonEmpty(node, file);
        try
        {
            return new ProjectEntry(declared, Path.GetFullPath(declared, Path.GetDirectoryName(file)!),
                file, Line(node.Start));
        }
        catch (ArgumentException)
        {
            throw Invalid(file, Line(node.Start), "Invalid project or host path.");
        }
    }

    public EnvironmentConfig LoadEnvironment(string path) => LoadEnvironment(path, new ConfigValues(), null, [], new());

    private static EnvironmentConfig LoadEnvironment(string path, ConfigValues defaults,
        InputSchema? environmentSchema, IReadOnlyList<TargetSchemaRule> targetSchemas, ProxySettings solutionProxies,
        IReadOnlyList<string>? projectFolders = null, string? solutionRoot = null,
        Action<string, string>? recordInputDigest = null)
    {
        var folder = Directory.Exists(path);
        var environmentFile = Path.GetFullPath(folder ? Path.Combine(path, "env.yaml") : path);
        var directory = Path.GetDirectoryName(environmentFile)!;
        var realRoot = ResolveRealPath(directory);
        EnsureInsideEnvironment(environmentFile, realRoot);
        return Read(environmentFile, (file, root) =>
        {
            Keys(root, file, "name", "inputs", "targets", "secretProviders", "protected", "sshProxies", "defaultProxy",
                "defaultUser", "defaultElevate");
            var inputs = new ConfigValues();
            inputs.Merge(defaults);
            inputs.Merge(root, "inputs", file, ConfigLayer.Environment);
            var proxies = new ProxySettings(solutionProxies);
            proxies.Merge(root, file, ConfigLayer.Environment);

            var targetEntries = Entries(root, "targets", file).Select(node => Map(node, file)).ToArray();
            var providers = Entries(root, "secretProviders", file).Select(node => Map(node, file)).ToArray();
            UniqueIds(targetEntries, file, "target");
            UniqueIds(providers, file, "secret provider");
            var targetDefaults = new TargetDefaults(OptionalString(root, "defaultUser", file),
                Boolean(root, "defaultElevate", file, fallback: false));
            var targets = new Dictionary<string, TargetHost>(StringComparer.Ordinal);
            var targetOrigins = new Dictionary<string, ConfigOrigin>(StringComparer.Ordinal);
            foreach (var entry in targetEntries)
                MergeTarget(targets, targetOrigins, entry, file, ConfigLayer.Target, targetDefaults);

            var name = folder ? Path.GetFileName(directory) : Path.GetFileNameWithoutExtension(file);
            var environment = new EnvironmentConfig(OptionalString(root, "name", file) ?? name)
            {
                Protected = Boolean(root, "protected", file, fallback: false),
                SourceFile = file,
                EnvironmentSchema = environmentSchema,
                TargetSchemas = targetSchemas,
                Targets = proxies.Resolve(targets.Values),
                SshProxies = proxies.Definitions,
                DefaultProxy = proxies.DefaultProxy,
                SecretProviders = providers.Select(node => Provider(node, file)).ToArray(),
                Inputs = inputs.Values,
                InputOrigins = inputs.Origins
            };
            var source = new EnvironmentSource(file, Line(root.Start),
                Line(Optional(root, "inputs")?.Start ?? root.Start), providers.ToDictionary(
                    node => RequiredString(node, "id", file), node =>
                    {
                        var settings = Optional(node, "settings") is { } settingsNode
                            ? Map(settingsNode, file) : new YamlMappingNode();
                        return new ProviderSource(Line(node.Start), Line(Required(node, "kind", file).Start),
                            Lines(settings, file));
                    }, StringComparer.Ordinal), targetOrigins, proxies.Sources);
            var projects = new Dictionary<string, EnvironmentConfig>(StringComparer.Ordinal);
            if (folder || Path.GetFileName(file) == "env.yaml")
                LoadLegacyProjects(projects, directory, realRoot, environment, source, proxies, targetDefaults, recordInputDigest);
            if (projectFolders is { Count: > 0 })
                LoadProjects(projects, projectFolders, solutionRoot!, environment, source, proxies, targetDefaults, recordInputDigest);
            if (projects.Count > 0)
                environment = environment with { ProjectConfigs = projects };
            EnvironmentSources.Add(environment, source);
            return environment;
        }, recordInputDigest);
    }

    private static TargetSchemaRule[] ReadTargetSchemas(YamlMappingNode root, string file) =>
        Entries(root, "targetSchemas", file).Select(node =>
        {
            var map = Map(node, file);
            var group = Optional(map, "group");
            var name = group is null ? null : Value(group, file) switch
            {
                string text => text,
                null => null,
                _ => throw Invalid(file, Line(group.Start), "The target schema group must be a string.")
            };
            return new TargetSchemaRule(name, Schema(map, file, target: true));
        }).ToArray();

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
        if (Directory.Exists(path))
        {
            var entries = Directory.EnumerateFileSystemEntries(path).Where(entry =>
                (File.Exists(entry) && IsYaml(entry)) || File.Exists(Path.Combine(entry, "env.yaml")))
                .Order(StringComparer.Ordinal).ToArray();
            if (entries.Length > 0)
                return entries;
        }

        var rootEnvironment = Path.Combine(directory, "env.yaml");
        return File.Exists(rootEnvironment) ? [rootEnvironment] : [];
    }

    private static bool IsYaml(string file) => Path.GetExtension(file) is ".yaml" or ".yml";

    private static T Read<T>(string path, Func<string, YamlMappingNode, T> parse,
        Action<string, string>? recordInputDigest = null)
    {
        var fullPath = Path.GetFullPath(path);
        try
        {
            using var reader = File.OpenText(fullPath);
            var yaml = new YamlStream();
            if (recordInputDigest is null)
                yaml.Load(reader);
            else
            {
                var text = reader.ReadToEnd();
                recordInputDigest(fullPath, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))));
                yaml.Load(new StringReader(text));
            }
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

internal sealed record ProxySource(ConfigOrigin Origin, IReadOnlyDictionary<string, int> FieldLines);

internal sealed record EnvironmentSource(string File, int? RootLine, int? InputsLine,
    IReadOnlyDictionary<string, ProviderSource> Providers, IReadOnlyDictionary<string, ConfigOrigin> Targets,
    IReadOnlyDictionary<string, ProxySource> Proxies);

internal static class EnvironmentSources
{
    private static readonly ConditionalWeakTable<EnvironmentConfig, EnvironmentSource> Sources = new();

    public static void Add(EnvironmentConfig environment, EnvironmentSource source) => Sources.Add(environment, source);

    public static EnvironmentSource? Find(EnvironmentConfig environment) => Sources.TryGetValue(environment, out var source)
        ? source
        : null;
}
