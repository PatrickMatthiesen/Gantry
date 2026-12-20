using Gantry.Core.Abstractions;
using Gantry.Core.Model;
using Gantry.Engine;
using Gantry.Secrets;
using Gantry.Transport.Ssh;

namespace Gantry.Cli;

public interface IGantryServiceFactory
{
    IGantryEngine Create(EnvironmentConfig environment, bool skipSecrets);
}

public sealed class GantryServiceFactory : IGantryServiceFactory
{
    private readonly IReadOnlyDictionary<string, Func<SecretProviderConfig, ISecretProvider>> _providers;
    private readonly IReadOnlyList<TargetTransportRegistration> _targetTransports;
    private readonly bool _useDefaultSshTransport;

    public GantryServiceFactory() : this(new Dictionary<string, Func<SecretProviderConfig, ISecretProvider>>()) { }

    internal GantryServiceFactory(IReadOnlyDictionary<string, Func<SecretProviderConfig, ISecretProvider>> providers)
        : this(providers, []) { }

    internal GantryServiceFactory(IReadOnlyDictionary<string, Func<SecretProviderConfig, ISecretProvider>> providers,
        IReadOnlyList<TargetTransportRegistration> targetTransports, bool useDefaultSshTransport = true)
    {
        _providers = providers;
        _targetTransports = targetTransports;
        _useDefaultSshTransport = useDefaultSshTransport;
    }

    public IGantryEngine Create(EnvironmentConfig environment, bool skipSecrets) =>
        new GantryEngine(CreateTargetTransport(), new ConfiguredSecrets(environment.SecretProviders, _providers),
            skipSecrets, ValidateSecretProvider);

    internal SelectingTargetTransport CreateTargetTransport() =>
        new(_targetTransports, _useDefaultSshTransport ? new SshTargetTransport() : null);

    internal (CheckResult Check, PipelineInspection? Inspection) CheckAndInspect(
        EngineRequest request, bool includeDetails, CancellationToken cancellationToken) =>
        new PipelineChecker(ValidateSecretProvider).CheckAndInspect(request, includeDetails, cancellationToken);

    private SecretProviderValidationError? ValidateSecretProvider(SecretProviderConfig provider)
    {
        if (_providers.ContainsKey(provider.Kind))
            return null;

        switch (provider.Kind)
        {
            case "env":
                return provider.Settings.TryGetValue("prefix", out var prefix) && prefix is not string
                    ? Invalid("prefix", "must be a string") : null;
            case "file":
                return provider.Settings.GetValueOrDefault("rootDirectory") is not string directory ||
                    !Path.IsPathFullyQualified(directory) || directory.Contains('\0')
                    ? Invalid("rootDirectory", "must be an absolute directory path") : null;
            case "azureKeyVault":
            case "azure-key-vault":
                return provider.Settings.GetValueOrDefault("vaultUri") is not string address ||
                    !Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                    string.IsNullOrEmpty(uri.Host) || uri.UserInfo.Length != 0 ||
                    uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.AbsolutePath != "/"
                    ? Invalid("vaultUri", "must be an HTTPS vault endpoint") : null;
            default:
                return new($"Secret provider '{provider.Id}' has an unsupported kind.");
        }

        SecretProviderValidationError Invalid(string key, string requirement) =>
            new($"Secret provider '{provider.Id}' setting '{key}' {requirement}.", key);
    }

    // Check never resolves secrets. Defer provider construction so it only needs the manifest.
    private sealed class ConfiguredSecrets(
        IReadOnlyList<SecretProviderConfig> configs,
        IReadOnlyDictionary<string, Func<SecretProviderConfig, ISecretProvider>> providers) : ISecretResolver
    {
        private readonly Lazy<CompositeSecretResolver> _resolver =
            new(() => new(configs.Select(config => CreateProvider(config, providers))));

        public ValueTask<SecretLease> ResolveAsync(SecretRef reference, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return _resolver.Value.ResolveAsync(reference, cancellationToken);
        }

        private static ISecretProvider CreateProvider(SecretProviderConfig config,
            IReadOnlyDictionary<string, Func<SecretProviderConfig, ISecretProvider>> providers)
        {
            if (providers.TryGetValue(config.Kind, out var factory))
            {
                var provider = factory(config);
                if (provider.Id != config.Id)
                    throw new InvalidOperationException("The custom secret provider ID must match its configuration.");
                return provider;
            }

            return config.Kind switch
            {
                "env" => new EnvironmentSecretProvider(config.Id, Setting(config, "prefix", "")),
                "file" => new FileSecretProvider(config.Id, Setting(config, "rootDirectory")),
                "azureKeyVault" or "azure-key-vault" => new AzureKeyVaultSecretProvider(config.Id,
                    new Uri(Setting(config, "vaultUri"), UriKind.Absolute)),
                _ => throw new ArgumentException("Unsupported secret provider kind.")
            };
        }

        private static string Setting(SecretProviderConfig config, string key, string? fallback = null)
        {
            if (!config.Settings.TryGetValue(key, out var value) && fallback is not null)
                return fallback;
            return value as string ?? throw new ArgumentException($"Secret provider setting '{key}' must be a string.");
        }
    }
}
