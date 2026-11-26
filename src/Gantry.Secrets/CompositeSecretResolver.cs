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

    public ValueTask<SecretLease> ResolveAsync(SecretRef reference, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        cancellationToken.ThrowIfCancellationRequested();
        if (!_providers.TryGetValue(reference.Provider, out var provider))
            throw new KeyNotFoundException($"Secret provider '{reference.Provider}' is not registered.");

        return provider.ResolveAsync(reference.Key, reference.Version, cancellationToken);
    }
}
