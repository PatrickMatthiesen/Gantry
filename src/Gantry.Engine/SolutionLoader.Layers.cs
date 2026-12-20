using Gantry.Core.Model;
using YamlDotNet.RepresentationModel;

namespace Gantry.Engine;

public sealed partial class SolutionLoader
{
    private static string[] FindProjectFolders(string directory, string realRoot)
    {
        var projects = Path.Combine(directory, "projects");
        EnsureInsideEnvironment(projects, realRoot);
        if (!Directory.Exists(projects))
            return [];

        var folders = Directory.GetDirectories(projects).Order(StringComparer.Ordinal).ToArray();
        foreach (var folder in folders)
            EnsureInsideEnvironment(folder, realRoot);
        return folders;
    }

    private static void LoadProjects(Dictionary<string, EnvironmentConfig> projects,
        IReadOnlyList<string> folders, string realRoot, EnvironmentConfig environment, EnvironmentSource source,
        ProxySettings environmentProxies, TargetDefaults defaults)
    {
        // Use the inventory filename as a safe path segment, even when YAML provides a display name.
        var inventory = Path.GetFileName(source.File) == "env.yaml"
            ? Path.GetFileName(Path.GetDirectoryName(source.File))!
            : Path.GetFileNameWithoutExtension(source.File);
        foreach (var folder in folders)
        {
            var config = Path.Combine(folder, "config.yaml");
            var overlay = Path.Combine(folder, "envs", inventory + ".yaml");
            EnsureInsideEnvironment(config, realRoot);
            EnsureInsideEnvironment(overlay, realRoot);
            var hasConfig = File.Exists(config);
            var hasOverlay = File.Exists(overlay);
            if (!hasConfig && !hasOverlay)
                continue;

            var project = new ProjectLayers(environment, source, environmentProxies, defaults);
            if (hasConfig)
                project.LoadConfig(config, ConfigLayer.Project);
            if (hasOverlay)
                project.LoadConfig(overlay, ConfigLayer.ProjectEnv);
            projects[Path.GetFileName(folder)] = project.Resolve();
        }
    }

    private static void LoadLegacyProjects(Dictionary<string, EnvironmentConfig> projects,
        string directory, string realRoot, EnvironmentConfig environment, EnvironmentSource source,
        ProxySettings environmentProxies, TargetDefaults defaults)
    {
        foreach (var folder in Directory.GetDirectories(directory).Order(StringComparer.Ordinal))
        {
            EnsureInsideEnvironment(folder, realRoot);
            if (File.Exists(Path.Combine(folder, "env.yaml")))
                continue;

            var config = Path.Combine(folder, "config.yaml");
            EnsureInsideEnvironment(config, realRoot);
            var hasConfig = File.Exists(config);
            var hosts = Path.Combine(folder, "hosts");
            EnsureInsideEnvironment(hosts, realRoot);
            var hasHosts = Directory.Exists(hosts);
            var directFiles = Directory.EnumerateFiles(folder)
                .Where(file => IsYaml(file) && Path.GetFileName(file) != "config.yaml")
                .Where(file => hasConfig || hasHosts ||
                    environment.Targets.Any(target => target.Id == Path.GetFileNameWithoutExtension(file)))
                .Order(StringComparer.Ordinal).ToArray();
            if (!hasConfig && !hasHosts && directFiles.Length == 0)
                continue;

            var project = new ProjectLayers(environment, source, environmentProxies, defaults);
            if (hasConfig)
                project.LoadConfig(config, ConfigLayer.Project);
            foreach (var file in directFiles)
                project.LoadHost(file, realRoot);
            if (hasHosts)
            {
                foreach (var file in Directory.EnumerateFiles(hosts).Where(IsYaml).Order(StringComparer.Ordinal))
                    project.LoadHost(file, realRoot);
            }
            projects.Add(Path.GetFileName(folder), project.Resolve());
        }
    }

    private readonly record struct TargetDefaults(string? User, bool Elevate);

    private sealed class ProjectLayers
    {
        private readonly EnvironmentConfig _environment;
        private readonly EnvironmentSource _source;
        private readonly TargetDefaults _defaults;
        private readonly ConfigValues _inputs = new();
        private readonly ProxySettings _proxies;
        private IReadOnlyList<TargetSchemaRule> _targetSchemas;
        private readonly Dictionary<string, TargetHost> _targets;
        private readonly Dictionary<string, ConfigOrigin> _targetOrigins;

        public ProjectLayers(EnvironmentConfig environment, EnvironmentSource source,
            ProxySettings proxies, TargetDefaults defaults)
        {
            _environment = environment;
            _source = source;
            _defaults = defaults;
            _inputs.Merge(environment.Inputs, environment.InputOrigins);
            _proxies = new ProxySettings(proxies);
            _targetSchemas = environment.TargetSchemas;
            _targets = environment.Targets.ToDictionary(target => target.Id, StringComparer.Ordinal);
            _targetOrigins = new Dictionary<string, ConfigOrigin>(source.Targets, StringComparer.Ordinal);
        }

        public void LoadConfig(string path, ConfigLayer layer) => Read(path, (file, root) =>
        {
            if (layer == ConfigLayer.Project)
            {
                Keys(root, file, "inputs", "targets", "sshProxies", "defaultProxy", "targetSchemas");
                if (Optional(root, "targetSchemas") is not null)
                    _targetSchemas = [.. _targetSchemas, .. ReadTargetSchemas(root, file)];
            }
            else
            {
                Keys(root, file, "inputs", "targets", "sshProxies", "defaultProxy");
            }
            _inputs.Merge(root, "inputs", file, layer);
            _proxies.Merge(root, file, layer);
            var entries = Entries(root, "targets", file).Select(node => Map(node, file)).ToArray();
            UniqueIds(entries, file, "target");
            foreach (var entry in entries)
                MergeTarget(_targets, _targetOrigins, entry, file, layer, _defaults);
            return true;
        });

        public void LoadHost(string path, string realRoot)
        {
            EnsureInsideEnvironment(path, realRoot);
            Read(path, (file, root) =>
            {
                MergeTarget(_targets, _targetOrigins, root, file, ConfigLayer.Target, _defaults,
                    Path.GetFileNameWithoutExtension(file));
                return true;
            });
        }

        public EnvironmentConfig Resolve()
        {
            var project = _environment with
            {
                Inputs = _inputs.Values,
                InputOrigins = _inputs.Origins,
                Targets = _proxies.Resolve(_targets.Values),
                TargetSchemas = _targetSchemas,
                SshProxies = _proxies.Definitions,
                DefaultProxy = _proxies.DefaultProxy
            };
            EnvironmentSources.Add(project, _source with { Targets = _targetOrigins, Proxies = _proxies.Sources });
            return project;
        }
    }

    private static void EnsureInsideEnvironment(string path, string realRoot)
    {
        var relative = Path.GetRelativePath(realRoot, ResolveRealPath(path));
        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new SolutionLoadException(new Diagnostic("ENVIRONMENT_PATH_ESCAPE", DiagnosticSeverity.Error,
                "The symbolic link resolves outside the environment root.", path));
        }
    }

    private static string ResolveRealPath(string path)
    {
        var links = 0;
        try
        {
            var root = Path.GetPathRoot(path)!;
            return Resolve(root, path[root.Length..]);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new SolutionLoadException(new Diagnostic("YAML_UNREADABLE", DiagnosticSeverity.Error,
                "Could not resolve the environment path.", path));
        }

        // Resolve each directory component before moving on, including components in link targets.
        string Resolve(string current, string remainder)
        {
            foreach (var component in remainder.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries))
            {
                if (component == ".")
                    continue;
                if (component == "..")
                {
                    current = Path.GetDirectoryName(current) ?? current;
                    continue;
                }

                var candidate = Path.Combine(current, component);
                FileSystemInfo entry = Directory.Exists(candidate) ? new DirectoryInfo(candidate) : new FileInfo(candidate);
                if (entry.LinkTarget is { } target)
                {
                    if (++links > 64)
                        throw new IOException("Too many symbolic links.");
                    if (Path.IsPathRooted(target))
                    {
                        current = Path.GetPathRoot(target)!;
                        target = target[current.Length..];
                    }
                    current = Resolve(current, target);
                }
                else
                {
                    current = candidate;
                }
            }
            return current;
        }
    }

    private static void MergeTarget(Dictionary<string, TargetHost> targets, Dictionary<string, ConfigOrigin> targetOrigins,
        YamlMappingNode map, string file, ConfigLayer layer, TargetDefaults defaults, string? fileId = null)
    {
        // Legacy host files can use packageManager as a bare variable.
        string[] legacyTargetKeys = ["id", "address", "os", "port", "user", "elevate", "groups", "variables", "proxy",
            "requiredProtocols"];
        var bareVariables = fileId is not null && !legacyTargetKeys.Any(key => Optional(map, key) is not null);
        if (!bareVariables)
            Keys(map, file, [.. legacyTargetKeys, "packageManager"]);

        var id = OptionalString(map, "id", file) ?? fileId ?? RequiredString(map, "id", file);
        if (fileId is not null && id != fileId)
            throw Invalid(file, Line(Required(map, "id", file).Start), $"Target ID '{id}' must match the file name '{fileId}'.");

        targets.TryGetValue(id, out var previous);
        var address = OptionalString(map, "address", file) ?? previous?.Address ?? RequiredString(map, "address", file);
        var osNode = Optional(map, "os");
        var os = osNode is null && previous is not null ? previous.Os : ParseOs(osNode ?? Required(map, "os", file), file);
        if (previous is not null && layer != ConfigLayer.ProjectEnv)
        {
            if (previous.Address != address)
                throw Invalid(file, Line(Required(map, "address", file).Start), $"Target '{id}' has a conflicting address.");
            if (previous.Os != os)
                throw Invalid(file, Line(osNode!.Start), $"Target '{id}' has a conflicting OS.");
        }

        var port = Optional(map, "port") is { } portNode
            ? Value(portNode, file) is long number and >= 1 and <= 65535
                ? (int)number
                : throw Invalid(file, Line(portNode.Start), "Port must be an integer between 1 and 65535.")
            : previous?.Port ?? 22;
        var variables = new ConfigValues();
        if (previous is not null)
            variables.Merge(previous.Variables, previous.VariableOrigins);
        if (bareVariables)
            variables.Merge(map, file, layer);
        else
            variables.Merge(map, "variables", file, layer, recognizeSecrets: false);

        var groups = Optional(map, "groups") is { } groupNode ? Strings(groupNode, file) : [];
        var proxy = OptionalString(map, "proxy", file);
        var packageManager = bareVariables ? null : Optional(map, "packageManager");
        targets[id] = new TargetHost(id, address, os)
        {
            User = OptionalString(map, "user", file) ?? previous?.User ?? defaults.User,
            PackageManager = packageManager is null ? previous?.PackageManager : ReadPackageManager(packageManager, file),
            PackageManagerOrigin = packageManager is null ? previous?.PackageManagerOrigin
                : FieldOrigin(map, "packageManager", file, layer),
            Port = port,
            Elevate = Boolean(map, "elevate", file, previous?.Elevate ?? defaults.Elevate),
            Groups = previous is null ? groups : previous.Groups.Union(groups, StringComparer.Ordinal).ToArray(),
            RequiredProtocols = Optional(map, "requiredProtocols") is { } protocolsNode
                ? ReadRequiredProtocols(protocolsNode, file) : previous?.RequiredProtocols ?? [],
            Proxy = proxy ?? previous?.Proxy,
            ProxyOrigin = proxy is null ? previous?.ProxyOrigin : FieldOrigin(map, "proxy", file, layer),
            Variables = variables.Values,
            VariableOrigins = variables.Origins
        };
        targetOrigins.TryAdd(id, new ConfigOrigin(layer, file, Line(map.Start)));
    }

    private static string ReadPackageManager(YamlNode node, string file)
    {
        if (node is YamlScalarNode && Value(node, file) is string { Length: > 0 } name &&
            char.IsAsciiLetter(name[0]) &&
            name.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-'))
            return name;

        throw Invalid(file, Line(node.Start),
            "'packageManager' must start with an ASCII letter and contain only ASCII letters, digits, dots, underscores or hyphens.");
    }

    private static IReadOnlyList<string> ReadRequiredProtocols(YamlNode node, string file)
    {
        if (node is not YamlSequenceNode sequence)
            throw Invalid(file, Line(node.Start), "'requiredProtocols' must be a YAML sequence.");

        var protocols = new List<string>(sequence.Children.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var child in sequence.Children)
        {
            if (child is not YamlScalarNode || Value(child, file) is not string { Length: > 0 } protocol ||
                !char.IsAsciiLetter(protocol[0]) ||
                !protocol.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-'))
            {
                throw Invalid(file, Line(child.Start),
                    "Each 'requiredProtocols' entry must start with an ASCII letter and contain only ASCII letters, digits, dots, underscores or hyphens.");
            }

            var normalized = protocol.ToLowerInvariant();
            if (!seen.Add(normalized))
                throw Invalid(file, Line(child.Start), $"Duplicate protocol '{normalized}' in 'requiredProtocols'.");
            protocols.Add(normalized);
        }
        return protocols.ToArray();
    }

    internal static string? SelectedProxyId(TargetHost target, string? defaultProxy) =>
        string.Equals(target.Proxy, "none", StringComparison.OrdinalIgnoreCase) ? null : target.Proxy ?? defaultProxy;

    private static ConfigOrigin FieldOrigin(YamlMappingNode map, string key, string file, ConfigLayer layer) =>
        new(layer, file, Line(map.Children.Keys.OfType<YamlScalarNode>().First(node => node.Value == key).Start));

    private sealed class ProxySettings(ProxySettings? inherited = null)
    {
        public Dictionary<string, SshProxyConfig> Definitions { get; } =
            inherited is null ? new(StringComparer.Ordinal) : new(inherited.Definitions, StringComparer.Ordinal);
        public Dictionary<string, ProxySource> Sources { get; } =
            inherited is null ? new(StringComparer.Ordinal) : new(inherited.Sources, StringComparer.Ordinal);
        public string? DefaultProxy { get; private set; } = inherited?.DefaultProxy;
        private ConfigOrigin? DefaultOrigin { get; set; } = inherited?.DefaultOrigin;

        public void Merge(YamlMappingNode root, string file, ConfigLayer layer)
        {
            if (Optional(root, "sshProxies") is { } proxiesNode)
            {
                foreach (var (key, node) in Map(proxiesNode, file).Children)
                {
                    var id = NonEmpty(key, file);
                    var map = Map(node, file);
                    Definitions[id] = ParseProxy(id, map, file);
                    Sources[id] = new ProxySource(new ConfigOrigin(layer, file, Line(key.Start)), Lines(map, file));
                }
            }

            if (OptionalString(root, "defaultProxy", file) is { } proxy)
            {
                DefaultProxy = proxy;
                DefaultOrigin = FieldOrigin(root, "defaultProxy", file, layer);
            }
        }

        public TargetHost[] Resolve(IEnumerable<TargetHost> targets) => targets.Select(target => target with
        {
            ResolvedProxy = SelectedProxyId(target, DefaultProxy) is { } id ? Definitions.GetValueOrDefault(id) : null,
            ProxyOrigin = target.Proxy is null ? DefaultOrigin : target.ProxyOrigin
        }).ToArray();
    }

    private static SshProxyConfig ParseProxy(string id, YamlMappingNode map, string file)
    {
        Keys(map, file, "kind", "preset", "host", "port", "hostKeySha256", "vaultUser", "user", "domain",
            "service", "identityKey", "usernameTemplate", "fileTransfer", "connectTimeoutSeconds");
        return new SshProxyConfig(id, ParseEnum<SshProxyKind>(Required(map, "kind", file), file), Text("host") ?? "")
        {
            Port = Integer("port", 22),
            HostKeySha256 = OptionalString(map, "hostKeySha256", file),
            Preset = Optional(map, "preset") is { } preset
                ? ParseEnum<PamProxyPreset>(preset, file) : PamProxyPreset.Custom,
            VaultUser = OptionalString(map, "vaultUser", file),
            User = OptionalString(map, "user", file),
            Domain = OptionalString(map, "domain", file),
            Service = OptionalString(map, "service", file),
            IdentityKey = OptionalString(map, "identityKey", file),
            UsernameTemplate = Text("usernameTemplate"),
            FileTransfer = Optional(map, "fileTransfer") is { } transfer
                ? ParseEnum<FileTransferMode>(transfer, file) : FileTransferMode.Auto,
            ConnectTimeoutSeconds = Integer("connectTimeoutSeconds", 30)
        };

        string? Text(string key)
        {
            if (Optional(map, key) is not { } node)
                return null;
            return Value(node, file) switch
            {
                null => null,
                string value => value,
                _ => throw Invalid(file, Line(node.Start), $"'{key}' must be a string.")
            };
        }

        int Integer(string key, int fallback)
        {
            if (Optional(map, key) is not { } node)
                return fallback;
            return Value(node, file) is long value and >= int.MinValue and <= int.MaxValue
                ? (int)value
                : throw Invalid(file, Line(node.Start), $"'{key}' must be an integer.");
        }
    }

    private static TargetOs ParseOs(YamlNode node, string file) => Scalar(node, file).ToLowerInvariant() switch
    {
        "linux" => TargetOs.Linux,
        "windows" => TargetOs.Windows,
        _ => throw Invalid(file, Line(node.Start), "Target OS must be Linux or Windows.")
    };

    private static InputSchema Schema(YamlMappingNode map, string file, bool target = false)
    {
        if (target)
            Keys(map, file, "group", "allowUnknownKeys", "fields");
        else
            Keys(map, file, "allowUnknownKeys", "fields");

        var fields = Entries(map, "fields", file).Select(node =>
        {
            var field = Map(node, file);
            Keys(field, file, "name", "type", "required", "nonEmpty", "format", "pattern", "sensitive");
            var format = Optional(field, "format") is { } formatNode
                ? ParseEnum<InputFormat>(formatNode, file, alias: "ip", aliasValue: InputFormat.IpAddress)
                : InputFormat.None;
            return new InputField(RequiredString(field, "name", file),
                ParseEnum<InputFieldType>(Required(field, "type", file), file),
                Boolean(field, "required", file, fallback: false), Boolean(field, "nonEmpty", file, fallback: false),
                format, Optional(field, "pattern") is { } pattern ? Scalar(pattern, file) : null)
            {
                Sensitive = Boolean(field, "sensitive", file, fallback: false)
            };
        }).ToArray();

        try
        {
            return new InputSchema(fields, Boolean(map, "allowUnknownKeys", file, fallback: true));
        }
        catch (ArgumentException exception)
        {
            throw Invalid(file, Line(map.Start), exception.Message);
        }
    }

    private static T ParseEnum<T>(YamlNode node, string file, string? alias = null, T aliasValue = default)
        where T : struct, Enum
    {
        var text = NonEmpty(node, file);
        if (text.Equals(alias, StringComparison.OrdinalIgnoreCase))
            return aliasValue;
        foreach (var value in Enum.GetValues<T>())
        {
            if (text.Equals(value.ToString(), StringComparison.OrdinalIgnoreCase))
                return value;
        }
        throw Invalid(file, Line(node.Start), $"Unknown schema value '{text}'.");
    }

    private static bool Boolean(YamlMappingNode map, string key, string file, bool fallback)
    {
        if (Optional(map, key) is not { } node)
            return fallback;
        return Value(node, file) is bool value
            ? value
            : throw Invalid(file, Line(node.Start), $"'{key}' must be a boolean.");
    }

    private sealed class ConfigValues
    {
        public Dictionary<string, object?> Values { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, ConfigOrigin> Origins { get; } = new(StringComparer.Ordinal);

        public void Merge(ConfigValues previous) => Merge(previous.Values, previous.Origins);

        public void Merge(IReadOnlyDictionary<string, object?> values, IReadOnlyDictionary<string, ConfigOrigin> origins)
        {
            foreach (var (key, value) in values)
            {
                Values[key] = value;
                Origins[key] = origins[key];
            }
        }

        public void Merge(YamlMappingNode root, string key, string file, ConfigLayer layer, bool recognizeSecrets = true)
        {
            if (Optional(root, key) is { } node)
                Merge(Map(node, file), file, layer, recognizeSecrets);
        }

        public void Merge(YamlMappingNode map, string file, ConfigLayer layer, bool recognizeSecrets = false)
        {
            foreach (var (keyNode, value) in map.Children)
            {
                var key = Scalar(keyNode, file);
                Values[key] = Value(value, file, recognizeSecrets);
                Origins[key] = new ConfigOrigin(layer, file, Line(keyNode.Start));
            }
        }
    }
}
