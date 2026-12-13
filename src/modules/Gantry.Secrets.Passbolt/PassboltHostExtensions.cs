using Gantry.Host;

namespace Gantry.Secrets.Passbolt;

public static class PassboltHostExtensions
{
    public static GantryHostBuilder AddPassboltSecretProvider(this GantryHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddSecretProvider("passbolt", config => new PassboltSecretProvider(config));
    }
}
