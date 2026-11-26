using System.Runtime.CompilerServices;
using System.Text;
using Azure;
using Azure.Core;
using Azure.Identity;
using Azure.Security.KeyVault.Secrets;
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

    public ValueTask<SecretLease> ResolveAsync(string key, string version, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (version != "latest")
            throw new NotSupportedException("Environment secrets do not have versions.");

        var value = Environment.GetEnvironmentVariable(_prefix + key);
        return value is null
            ? throw new KeyNotFoundException("The environment secret is missing.")
            : ValueTask.FromResult(new SecretLease(Encoding.UTF8.GetBytes(value)));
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

    public ValueTask<SecretLease> ResolveAsync(string key, string version, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_values.TryGetValue((key, version), out var value))
            throw new KeyNotFoundException("The in-memory secret or version is missing.");

        var lease = new SecretLease(value.ToArray());
        if (version != "latest")
            SecretLeaseVersion.Pin(lease, version);
        return ValueTask.FromResult(lease);
    }
}

public sealed class AzureKeyVaultSecretProvider : ISecretProvider
{
    public string Id { get; }
    private readonly SecretClient _client;

    public AzureKeyVaultSecretProvider(string id, Uri vaultUri, TokenCredential? credential = null)
        : this(id, new SecretClient(vaultUri, credential ?? new DefaultAzureCredential())) { }

    public AzureKeyVaultSecretProvider(string id, SecretClient client)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(client);
        Id = id;
        _client = client;
    }

    public async ValueTask<SecretLease> ResolveAsync(string key, string version, CancellationToken cancellationToken = default)
    {
        KeyVaultSecret secret;
        try
        {
            secret = (await _client.GetSecretAsync(key, version == "latest" ? null : version, cancellationToken)
                .ConfigureAwait(false)).Value;
        }
        catch (RequestFailedException exception) when (exception.Status == 404)
        {
            throw new KeyNotFoundException("The Key Vault secret or version is missing.");
        }
        catch (RequestFailedException exception)
        {
            throw new InvalidOperationException($"Key Vault could not resolve the secret. HTTP status {exception.Status}.");
        }
        catch (AuthenticationFailedException)
        {
            throw new InvalidOperationException("Key Vault authentication failed.");
        }

        var versionId = secret.Properties.Version;
        if (string.IsNullOrEmpty(versionId))
            throw new InvalidOperationException("Key Vault returned a secret without a version.");

        var lease = new SecretLease(Encoding.UTF8.GetBytes(secret.Value));
        SecretLeaseVersion.Pin(lease, versionId);
        return lease;
    }
}

/// <summary>Accesses the concrete version attached by providers that return version metadata.</summary>
public static class SecretLeaseVersion
{
    private static readonly ConditionalWeakTable<SecretLease, string> Versions = new();

    extension(SecretLease lease)
    {
        public string? VersionId => Versions.TryGetValue(lease, out var version) ? version : null;
    }

    internal static void Pin(SecretLease lease, string version) => Versions.Add(lease, version);
}
