using Gantry.Core.Model;
using YamlDotNet.RepresentationModel;

namespace Gantry.Engine;

public sealed partial class SolutionLoader
{
    private static void LoadProjects(string directory, ConfigValues inputs,
        Dictionary<string, TargetHost> targets, Dictionary<string, ConfigOrigin> targetOrigins)
    {
        var folders = Directory.GetDirectories(directory)
            .Where(folder => !File.Exists(Path.Combine(folder, "env.yaml")))
            .Order(StringComparer.Ordinal).ToArray();
        foreach (var folder in folders)
        {
            var config = Path.Combine(folder, "config.yaml");
            if (!File.Exists(config))
                continue;

            Read(config, (file, root) =>
            {
                Keys(root, file, "inputs", "targets");
                inputs.Merge(root, "inputs", file, ConfigLayer.Project);
                var entries = Entries(root, "targets", file).Select(node => Map(node, file)).ToArray();
                UniqueIds(entries, file, "target");
                foreach (var entry in entries)
                    MergeTarget(targets, targetOrigins, entry, file, ConfigLayer.Project);
                return true;
            });
        }

        foreach (var folder in folders)
        {
            var direct = Directory.EnumerateFiles(folder)
                .Where(file => IsYaml(file) && Path.GetFileName(file) != "config.yaml");
            var hosts = Path.Combine(folder, "hosts");
            if (!File.Exists(Path.Combine(folder, "config.yaml")) && !Directory.Exists(hosts))
                direct = direct.Where(file => targets.ContainsKey(Path.GetFileNameWithoutExtension(file)));

            foreach (var file in direct.Order(StringComparer.Ordinal))
                LoadHost(file);
            if (Directory.Exists(hosts))
            {
                foreach (var file in Directory.EnumerateFiles(hosts).Where(IsYaml).Order(StringComparer.Ordinal))
                    LoadHost(file);
            }
        }

        void LoadHost(string path) => Read(path, (file, root) =>
        {
            MergeTarget(targets, targetOrigins, root, file, ConfigLayer.Target,
                Path.GetFileNameWithoutExtension(file));
            return true;
        });
    }

    private static void MergeTarget(Dictionary<string, TargetHost> targets, Dictionary<string, ConfigOrigin> targetOrigins,
        YamlMappingNode map, string file, ConfigLayer layer, string? fileId = null)
    {
        string[] known = ["id", "address", "os", "port", "user", "elevate", "groups", "variables"];
        var bareVariables = fileId is not null && !known.Any(key => Optional(map, key) is not null);
        if (!bareVariables)
            Keys(map, file, known);

        var id = OptionalString(map, "id", file) ?? fileId ?? RequiredString(map, "id", file);
        if (fileId is not null && id != fileId)
            throw Invalid(file, Line(Required(map, "id", file).Start), $"Target ID '{id}' must match the file name '{fileId}'.");

        targets.TryGetValue(id, out var previous);
        var address = OptionalString(map, "address", file) ?? previous?.Address ?? RequiredString(map, "address", file);
        var osNode = Optional(map, "os");
        var os = osNode is null && previous is not null ? previous.Os : ParseOs(osNode ?? Required(map, "os", file), file);
        if (previous is not null)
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
        targets[id] = new TargetHost(id, address, os)
        {
            User = OptionalString(map, "user", file) ?? previous?.User,
            Port = port,
            Elevate = Boolean(map, "elevate", file, previous?.Elevate ?? false),
            Groups = previous is null ? groups : previous.Groups.Union(groups, StringComparer.Ordinal).ToArray(),
            Variables = variables.Values,
            VariableOrigins = variables.Origins
        };
        targetOrigins.TryAdd(id, new ConfigOrigin(layer, file, Line(map.Start)));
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
            Keys(field, file, "name", "type", "required", "nonEmpty", "format", "pattern");
            var format = Optional(field, "format") is { } formatNode
                ? ParseEnum<InputFormat>(formatNode, file, alias: "ip", aliasValue: InputFormat.IpAddress)
                : InputFormat.None;
            return new InputField(RequiredString(field, "name", file),
                ParseEnum<InputFieldType>(Required(field, "type", file), file),
                Boolean(field, "required", file, fallback: false), Boolean(field, "nonEmpty", file, fallback: false),
                format, Optional(field, "pattern") is { } pattern ? Scalar(pattern, file) : null);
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
