using Gantry.Cli;
using Gantry.Core.Abstractions;
using Gantry.Core.Model;
using Gantry.Engine;
using Gantry.Engine.Testing;
using Gantry.Secrets;

namespace Gantry.Tests;

internal sealed class InMemoryServiceFactory(InMemoryTargetTransport transport, ISecretResolver? secrets = null,
    Func<SecretProviderConfig, SecretProviderValidationError?>? validateProvider = null) : IGantryServiceFactory
{
    public IGantryEngine Create(EnvironmentConfig environment, bool skipSecrets) =>
        new GantryEngine(transport, secrets ?? new CompositeSecretResolver([]), skipSecrets, validateProvider);
}
