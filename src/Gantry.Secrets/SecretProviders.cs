using System.Text;
using Gantry.Core.Abstractions;

namespace Gantry.Secrets;

public sealed class EnvironmentSecretProvider : ISecretProvider
{
    public string Id { get; }
    private readonly string _prefix;

    public EnvironmentSecretProvider(string id, string prefix = "")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(prefix);
        Id = id;
        _prefix = prefix;
    }

    public ValueTask<SecretResolveResult> ResolveAsync(string key, string version, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (version != "latest")
            return ValueTask.FromResult<SecretResolveResult>(new SecretResolveResult.Failure(
                SecretFailureKind.InvalidConfiguration, "SECRET_PROVIDER_CONFIG", "Environment secrets do not have versions."));

        if (string.IsNullOrWhiteSpace(key) || key.Contains('\0') || _prefix.Contains('\0'))
            return ValueTask.FromResult<SecretResolveResult>(new SecretResolveResult.Failure(
                SecretFailureKind.InvalidConfiguration, "SECRET_PROVIDER_CONFIG", "The environment secret name is invalid."));

        var value = Environment.GetEnvironmentVariable(_prefix + key);
        return ValueTask.FromResult<SecretResolveResult>(value is null
            ? new SecretResolveResult.Failure(SecretFailureKind.NotFound, "SECRET_NOT_FOUND", "The environment secret is missing.")
            : new SecretResolveResult.Ok(new SecretLease(Encoding.UTF8.GetBytes(value))));
    }
}

public sealed class InMemorySecretProvider : ISecretProvider
{
    public string Id { get; }
    private readonly IReadOnlyDictionary<(string Key, string Version), ReadOnlyMemory<byte>> _values;

    public InMemorySecretProvider(string id, IReadOnlyDictionary<(string Key, string Version), ReadOnlyMemory<byte>> values)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(values);
        Id = id;
        _values = values;
    }

    public InMemorySecretProvider(string id, IReadOnlyDictionary<string, string> values)
        : this(id, values.ToDictionary(entry => (entry.Key, "latest"),
            entry => (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(entry.Value))) { }

    public ValueTask<SecretResolveResult> ResolveAsync(string key, string version, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_values.TryGetValue((key, version), out var value))
            return ValueTask.FromResult<SecretResolveResult>(new SecretResolveResult.Failure(
                SecretFailureKind.NotFound, "SECRET_NOT_FOUND", "The in-memory secret or version is missing."));

        return ValueTask.FromResult<SecretResolveResult>(new SecretResolveResult.Ok(
            new SecretLease(value.ToArray(), version == "latest" ? null : version)));
    }
}
