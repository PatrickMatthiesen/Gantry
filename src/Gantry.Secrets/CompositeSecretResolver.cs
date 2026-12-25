using Gantry.Core.Abstractions;
using Gantry.Core.Model;

namespace Gantry.Secrets;

public sealed class CompositeSecretResolver : ISecretResolver
{
    private readonly Dictionary<string, ISecretProvider> _providers;

    public CompositeSecretResolver(IEnumerable<ISecretProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        _providers = providers.ToDictionary(provider => provider.Id, StringComparer.OrdinalIgnoreCase);
    }

    public async ValueTask<SecretResolveResult> ResolveAsync(SecretRef reference, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        cancellationToken.ThrowIfCancellationRequested();
        if (!_providers.TryGetValue(reference.Provider, out var provider))
            return new SecretResolveResult.Failure(SecretFailureKind.NotFound, "SECRET_NOT_FOUND",
                "The referenced secret provider is not registered.");

        SecretResolveResult result;
        try
        {
            result = await provider.ResolveAsync(reference.Key, reference.Version, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new SecretResolveResult.Failure(SecretFailureKind.ProviderError, "STEP_FAILED", "The step failed.");
        }

        if (cancellationToken.IsCancellationRequested)
        {
            if (result is SecretResolveResult.Ok ok)
                ok.Lease.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
        }
        return result ?? new SecretResolveResult.Failure(SecretFailureKind.ProviderError, "STEP_FAILED", "The step failed.");
    }
}
