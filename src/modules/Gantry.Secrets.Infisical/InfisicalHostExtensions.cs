using Gantry.Host;

namespace Gantry.Secrets.Infisical;

public static class InfisicalHostExtensions
{
    public static GantryHostBuilder AddInfisicalSecretProvider(this GantryHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddSecretProvider("infisical", config => new InfisicalSecretProvider(config));
    }
}
