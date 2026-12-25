# Gantry.Secrets

Environment, file, and in-memory secret providers for Gantry.

Use `CompositeSecretResolver` to route references by provider ID. A successful `SecretResolveResult.Ok` transfers a disposable lease to the caller. Cloud providers ship separately.

[Gantry documentation](https://github.com/PatrickMatthiesen/Gantry/blob/main/README.md#optional-secret-provider-packages)
