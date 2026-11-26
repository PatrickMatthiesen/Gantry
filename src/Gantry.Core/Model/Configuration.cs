namespace Gantry.Core.Model;

public enum TargetOs
{
    Linux,
    Windows
}

public sealed record TargetHost(string Id, string Address, TargetOs Os)
{
    public IReadOnlyList<string> Groups { get; init; } = [];
    public string? User { get; init; }
    public int Port { get; init; } = 22;
    public bool Elevate { get; init; }
    public IReadOnlyDictionary<string, object?> Variables { get; init; } =
        new Dictionary<string, object?>();
}

public sealed record SecretRef
{
    public SecretRef(string provider, string key, string version = "latest")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        Provider = provider;
        Key = key;
        Version = version;
    }

    public string Provider { get; }
    public string Key { get; }
    public string Version { get; }
}

public sealed record SecretProviderConfig(string Id, string Kind)
{
    public IReadOnlyDictionary<string, object?> Settings { get; init; } =
        new Dictionary<string, object?>();
}

public sealed record EnvironmentConfig(string Name)
{
    public IReadOnlyList<TargetHost> Targets { get; init; } = [];
    public IReadOnlyList<SecretProviderConfig> SecretProviders { get; init; } = [];
    public IReadOnlyDictionary<string, object?> Inputs { get; init; } =
        new Dictionary<string, object?>();
}

/// <summary>The format-independent model for gantry.solution.toml or a YAML manifest.</summary>
public sealed record SolutionManifest(string Name)
{
    public const string DefaultFileName = "gantry.solution.toml";

    public IReadOnlyList<EnvironmentConfig> Environments { get; init; } = [];
    public IReadOnlyList<string> PipelineProjects { get; init; } = [];
}
