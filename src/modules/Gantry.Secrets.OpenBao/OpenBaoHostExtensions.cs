using Gantry.Host;

namespace Gantry.Secrets.OpenBao;

public static class OpenBaoHostExtensions
{
    public static GantryHostBuilder AddOpenBaoSecretProvider(this GantryHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddSecretProvider("openbao", config => new OpenBaoSecretProvider(config));
    }
}
