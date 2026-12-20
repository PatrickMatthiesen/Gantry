using System.Collections.Immutable;

namespace Gantry.Core.Model;

public enum ConfigLayer
{
    SolutionDefaults,
    Environment,
    Project,
    Target,
    Cli,
    ProjectEnv
}

/// <summary>Identifies the source of a winning value. File line numbers are one-based.</summary>
public sealed record ConfigOrigin(ConfigLayer Layer, string? FilePath, int? Line);

/// <summary>A schema for all targets when Group is null or empty, or for members of the named group.</summary>
public sealed record TargetSchemaRule(string? Group, InputSchema Schema);

public enum TargetOs
{
    Linux,
    Windows
}

public sealed record TargetHost(string Id, string Address, TargetOs Os)
{
    public IReadOnlyList<string> Groups { get; init; } = [];
    /// <summary>Protocol identifiers to check during an explicit ping.</summary>
    public IReadOnlyList<string> RequiredProtocols { get; init; } = [];
    public string? User { get; init; }
    public string? PackageManager { get; init; }
    public ConfigOrigin? PackageManagerOrigin { get; init; }
    public int Port { get; init; } = 22;
    public bool Elevate { get; init; }
    public string? Proxy { get; init; }
    public SshProxyConfig? ResolvedProxy { get; init; }
    public ConfigOrigin? ProxyOrigin { get; init; }
    public IReadOnlyDictionary<string, object?> Variables { get; init; } =
        new Dictionary<string, object?>();
    public IReadOnlyDictionary<string, ConfigOrigin> VariableOrigins { get; init; } =
        ImmutableDictionary<string, ConfigOrigin>.Empty;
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
    public bool Protected { get; init; }
    public InputSchema? EnvironmentSchema { get; init; }
    public IReadOnlyList<TargetSchemaRule> TargetSchemas { get; init; } = [];

    /// <summary>Effective configurations for projects with overrides, keyed by project folder name.</summary>
    public IReadOnlyDictionary<string, EnvironmentConfig> ProjectConfigs { get; init; } =
        ImmutableDictionary<string, EnvironmentConfig>.Empty;
    public string? SourceFile { get; init; }
    public IReadOnlyList<TargetHost> Targets { get; init; } = [];
    public IReadOnlyList<SecretProviderConfig> SecretProviders { get; init; } = [];
    public IReadOnlyDictionary<string, SshProxyConfig> SshProxies { get; init; } =
        ImmutableDictionary<string, SshProxyConfig>.Empty;
    public string? DefaultProxy { get; init; }
    public IReadOnlyDictionary<string, object?> Inputs { get; init; } =
        new Dictionary<string, object?>();
    public IReadOnlyDictionary<string, ConfigOrigin> InputOrigins { get; init; } =
        ImmutableDictionary<string, ConfigOrigin>.Empty;
}

/// <summary>The model for a Gantry solution manifest.</summary>
public sealed record SolutionManifest(string Name)
{
    public const string DefaultFileName = "gantry.solution.yaml";

    public string? Host { get; init; }
    public string? DefaultEnvironment { get; init; }
    public IReadOnlyDictionary<string, SshProxyConfig> SshProxies { get; init; } =
        ImmutableDictionary<string, SshProxyConfig>.Empty;
    public string? DefaultProxy { get; init; }
    public IReadOnlyDictionary<string, object?> Defaults { get; init; } =
        ImmutableDictionary<string, object?>.Empty;
    public InputSchema? EnvironmentSchema { get; init; }
    public IReadOnlyList<TargetSchemaRule> TargetSchemas { get; init; } = [];
    public IReadOnlyList<EnvironmentConfig> Environments { get; init; } = [];
    public IReadOnlyList<string> PipelineProjects { get; init; } = [];
}
