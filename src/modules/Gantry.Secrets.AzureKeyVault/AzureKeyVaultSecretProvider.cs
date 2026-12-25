using System.Text;
using Azure;
using Azure.Core;
using Azure.Identity;
using Azure.Security.KeyVault.Secrets;
using Gantry.Core.Abstractions;

namespace Gantry.Secrets.AzureKeyVault;

public sealed class AzureKeyVaultSecretProvider : ISecretProvider
{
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

    public string Id { get; }

    public async ValueTask<SecretResolveResult> ResolveAsync(string key, string version, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(version))
            return InvalidReference();

        KeyVaultSecret secret;
        try
        {
            secret = (await _client.GetSecretAsync(key, version == "latest" ? null : version, cancellationToken)
                .ConfigureAwait(false)).Value;
        }
        catch (RequestFailedException error)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return error.Status switch
            {
                400 => InvalidReference(),
                401 or 403 => AccessDenied(),
                404 => new SecretResolveResult.Failure(SecretFailureKind.NotFound, "SECRET_NOT_FOUND",
                    "The Azure Key Vault secret or version is missing."),
                408 or 504 => LookupTimeout(),
                0 or 429 or >= 500 => new SecretResolveResult.Failure(SecretFailureKind.Unavailable, "SECRET_PROVIDER_UNAVAILABLE",
                    "Azure Key Vault is unavailable."),
                _ => new SecretResolveResult.Failure(SecretFailureKind.ProviderError, "SECRET_PROVIDER_ERROR",
                    "Azure Key Vault could not resolve the secret.")
            };
        }
        catch (CredentialUnavailableException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new SecretResolveResult.Failure(SecretFailureKind.InvalidConfiguration, "SECRET_PROVIDER_CONFIG",
                "Azure credentials are unavailable on the controller.", "Configure a credential for Azure Key Vault on the controller.");
        }
        catch (AuthenticationFailedException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return AccessDenied();
        }
        catch (ArgumentException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return InvalidReference();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return LookupTimeout();
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(secret.Properties.Version) || secret.Value is null)
            return new SecretResolveResult.Failure(SecretFailureKind.ProviderError, "SECRET_PROVIDER_ERROR",
                "Azure Key Vault returned incomplete secret data.");

        return new SecretResolveResult.Ok(new SecretLease(Encoding.UTF8.GetBytes(secret.Value), secret.Properties.Version));
    }

    private static SecretResolveResult.Failure InvalidReference() =>
        new(SecretFailureKind.InvalidConfiguration, "SECRET_PROVIDER_CONFIG", "The Azure Key Vault secret name or version is invalid.");

    private static SecretResolveResult.Failure AccessDenied() =>
        new(SecretFailureKind.AccessDenied, "SECRET_ACCESS_DENIED", "Azure Key Vault denied access to the secret.");

    private static SecretResolveResult.Failure LookupTimeout() =>
        new(SecretFailureKind.Timeout, "SECRET_LOOKUP_TIMEOUT", "The Azure Key Vault request timed out.");
}
