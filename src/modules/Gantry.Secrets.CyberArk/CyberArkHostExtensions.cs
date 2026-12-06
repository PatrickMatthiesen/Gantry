using Gantry.Host;

namespace Gantry.Secrets.CyberArk;

public static class CyberArkHostExtensions
{
    public static GantryHostBuilder AddCyberArkSecretProvider(this GantryHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddSecretProvider("cyberark", config => new CyberArkSecretProvider(config));
    }
}
