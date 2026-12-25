# Azure Key Vault

Install the optional package from your Gantry solution directory.

```sh
gantry add package Gantry.Secrets.AzureKeyVault
```

In `gantry.cs`, import the package namespace and register it on your host builder before calling `RunAsync`.

```csharp
using Gantry.Secrets.AzureKeyVault;

builder.AddAzureKeyVaultSecretProvider();
```

Configure the vault HTTPS endpoint and reference a secret by name in your environment YAML.

```yaml
secretProviders:
  - id: deployment-vault
    kind: azureKeyVault
    settings:
      vaultUri: https://my-vault.vault.azure.net/

inputs:
  appPassword:
    provider: deployment-vault
    key: app-password
    version: latest
```

Use `latest` or omit `version` to read the current version. Use a quoted Azure Key Vault version ID to pin the lookup. The provider returns the value as UTF-8 bytes and attaches the concrete version ID to the lease.

The provider uses Azure Identity's `DefaultAzureCredential` on the Gantry controller. Configure a credential for the controller and grant it permission to get the required secrets in the vault. Keep credentials and secret values out of the inventory. Applications that supply their own Azure credential can register a factory with `AddSecretProvider` and construct `AzureKeyVaultSecretProvider` with that credential.

`gantry check` validates the endpoint without contacting Azure. `gantry plan --skip-secrets` defers steps that need secret values. A regular plan resolves each needed value and reports drift without showing the contents.
