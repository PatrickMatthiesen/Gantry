using Gantry.Core.Model;
using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Gantry.Cli;

internal static class CliSolutionLoader
{
    private static readonly IDeserializer Yaml = new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .WithDuplicateKeyChecking()
        .WithAttemptingUnquotedStringTypeDeserialization()
        .Build();

    public static SolutionManifest Load(string path)
    {
        if (Directory.Exists(path))
            path = Path.Combine(path, "gantry.solution.yaml");
        path = Path.GetFullPath(path);

        var manifest = Read<ManifestDocument>(path);
        var root = Path.GetDirectoryName(path)!;
        var environmentDirectory = Path.Combine(root, "environments");
        var environmentPaths = manifest.Environments?.Select(entry => Path.Combine(root, entry))
            ?? (Directory.Exists(environmentDirectory)
                ? Directory.EnumerateFiles(environmentDirectory)
                    .Where(file => Path.GetExtension(file) is ".yaml" or ".yml").Order(StringComparer.Ordinal)
                : []);
        var environments = environmentPaths.Select(ReadEnvironment).ToArray();
        RequireUnique(environments.Select(environment => environment.Name), "environment name", path);

        return new SolutionManifest(Required(manifest.Name, "name", path))
        {
            Environments = environments,
            PipelineProjects = manifest.PipelineProjects ?? []
        };
    }

    private static EnvironmentConfig ReadEnvironment(string path)
    {
        var document = Read<EnvironmentDocument>(path);
        var targets = document.Targets?.Select(target => Target(target, path)).ToArray() ?? [];
        var providers = document.SecretProviders?.Select(provider => new SecretProviderConfig(
            Required(provider.Id, "secret provider id", path), Required(provider.Kind, "secret provider kind", path))
        {
            Settings = provider.Settings ?? new()
        }).ToArray() ?? [];

        RequireUnique(targets.Select(target => target.Id), "target id", path);
        RequireUnique(providers.Select(provider => provider.Id), "secret provider id", path);
        return new EnvironmentConfig(document.Name is null ? Path.GetFileNameWithoutExtension(path) : Required(document.Name, "name", path))
        {
            Targets = targets,
            SecretProviders = providers,
            Inputs = document.Inputs?.ToDictionary(input => input.Key, input => Input(input.Value, path)) ?? new()
        };
    }

    private static object? Input(object? value, string path)
    {
        if (value is not Dictionary<object, object?> entries || entries.Count is not (2 or 3)
            || !entries.TryGetValue("provider", out var provider) || !entries.TryGetValue("key", out var key)
            || entries.Count == 3 && !entries.ContainsKey("version"))
        {
            return value;
        }

        return new SecretRef(Required(provider as string, "secret provider", path), Required(key as string, "secret key", path),
            entries.TryGetValue("version", out var version) ? Required(version as string, "secret version", path) : "latest");
    }

    private static TargetHost Target(TargetDocument target, string path)
    {
        var os = target.Os?.ToLowerInvariant() switch
        {
            "linux" => TargetOs.Linux,
            "windows" => TargetOs.Windows,
            _ => throw Invalid(path, "Target OS must be Linux or Windows.")
        };
        if (target.Port is < 1 or > 65535)
            throw Invalid(path, "Target port must be between 1 and 65535.");

        return new TargetHost(Required(target.Id, "target id", path), Required(target.Address, "target address", path), os)
        {
            User = target.User,
            Port = target.Port,
            Elevate = target.Elevate,
            Groups = target.Groups ?? [],
            Variables = target.Variables ?? new()
        };
    }

    private static T Read<T>(string path) where T : class
    {
        try
        {
            using var file = File.OpenText(path);
            return Yaml.Deserialize<T>(file) ?? throw Invalid(path, "Expected a YAML mapping.");
        }
        catch (YamlException exception)
        {
            throw Invalid(path, "Invalid YAML syntax, mapping key, or value.",
                exception.Start.Line > 0 ? checked((int)exception.Start.Line) : null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new CliDiagnosticException(new Diagnostic("YAML_UNREADABLE", DiagnosticSeverity.Error,
                "Could not read the YAML file.", path));
        }
    }

    private static string Required(string? value, string field, string path) =>
        !string.IsNullOrWhiteSpace(value) ? value : throw Invalid(path, $"A value is required for '{field}'.");

    private static void RequireUnique(IEnumerable<string> values, string field, string path)
    {
        var known = new HashSet<string>(StringComparer.Ordinal);
        if (!values.All(known.Add))
            throw Invalid(path, $"Duplicate {field}.");
    }

    private static CliDiagnosticException Invalid(string path, string message, int? line = null) =>
        new(new Diagnostic("YAML_INVALID", DiagnosticSeverity.Error, message, path, line));

    private sealed class ManifestDocument
    {
        public string? Name { get; set; }
        public string[]? PipelineProjects { get; set; }
        public string[]? Environments { get; set; }
    }

    private sealed class EnvironmentDocument
    {
        public string? Name { get; set; }
        public TargetDocument[]? Targets { get; set; }
        public ProviderDocument[]? SecretProviders { get; set; }
        public Dictionary<string, object?>? Inputs { get; set; }
    }

    private sealed class TargetDocument
    {
        public string? Id { get; set; }
        public string? Address { get; set; }
        public string? Os { get; set; }
        public string[]? Groups { get; set; }
        public string? User { get; set; }
        public int Port { get; set; } = 22;
        public bool Elevate { get; set; }
        public Dictionary<string, object?>? Variables { get; set; }
    }

    private sealed class ProviderDocument
    {
        public string? Id { get; set; }
        public string? Kind { get; set; }
        public Dictionary<string, object?>? Settings { get; set; }
    }
}
