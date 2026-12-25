using Gantry.Core.Model;
using Gantry.Host;

namespace Gantry.Secrets.AzureKeyVault;

public static class AzureKeyVaultHostExtensions
{
    public static GantryHostBuilder AddAzureKeyVaultSecretProvider(this GantryHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddSecretProvider("azureKeyVault",
            config => new AzureKeyVaultSecretProvider(config.Id,
                ReadVaultUri(config) ?? throw new ArgumentException("Expected an HTTPS vault endpoint.")),
            config => ReadVaultUri(config) is null
                ? new($"Secret provider '{config.Id}' setting 'vaultUri' must be an HTTPS vault endpoint.", "vaultUri")
                : null);
    }

    private static Uri? ReadVaultUri(SecretProviderConfig config) =>
        config.Settings.GetValueOrDefault("vaultUri") is string address &&
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.Host.Length != 0 && uri.UserInfo.Length == 0 && uri.Query.Length == 0 &&
        uri.Fragment.Length == 0 && uri.AbsolutePath == "/"
            ? uri
            : null;
}
