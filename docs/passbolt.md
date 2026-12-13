# Passbolt secrets

The optional `Gantry.Secrets.Passbolt` package resolves the password of a Passbolt resource on the Gantry controller. Give the controller's Passbolt account read access to the resources the pipeline needs.

## Install and register

Run this in your Gantry solution:

```sh
gantry add package Gantry.Secrets.Passbolt
```

In the host application's startup code, register the provider:

```csharp
using Gantry.Secrets.Passbolt;

builder.AddPassboltSecretProvider();
```

Install the official Passbolt Go CLI on the controller. The Gantry manifest selects a local executable, so use a manifest, executable, and configuration file controlled by the controller administrator. Set up the controller account and verify the Passbolt server with `passbolt verify` using the same configuration file. Keep TLS certificate verification enabled. [Passbolt Go CLI setup](https://www.passbolt.com/docs/development/go-cli/)

Supply the private key and passphrase through the controller's protected CLI configuration or inject `USERPRIVATEKEY` and `USERPASSWORD` into the Gantry process environment through your secret store. For accounts that require MFA, configure `noninteractive-totp` and inject `MFATOTPTOKEN` the same way. Keep these values out of the Gantry manifest and command-line arguments. Protect the CLI configuration file with permissions limited to the controller account. Passbolt configuration commands can persist settings to that file. [Passbolt Go CLI automation and MFA](https://www.passbolt.com/docs/development/go-cli/#automation-without-a-configuration-file)

## Reference a resource

Configure the provider and a `SecretRef` input in your environment YAML:

```yaml
secretProviders:
  - id: controller-passbolt
    kind: passbolt
    settings:
      cliPath: /usr/bin/passbolt
      configPath: /etc/gantry/passbolt.toml
      timeoutSeconds: 30

inputs:
  databasePassword:
    provider: controller-passbolt
    key: '621cc263-8811-4347-b8f6-dda68770ef03'
    version: latest
```

Both paths must be absolute. On Windows, point `cliPath` to the CLI's `.exe` file. The timeout defaults to 30 seconds. Set `key` to the hyphenated resource UUID and use `latest` or omit `version`.

Pass the input to `WriteSecretFile` with private file permissions. For example, in a Linux target scope:

```csharp
using Gantry.Core.Model;
using Gantry.Core.Platform;

var password = (SecretRef)inputs["databasePassword"]!;
scope.WriteSecretFile(
    scope.Platform.Linux("/etc/myapp/database-password"),
    password,
    scope.Platform.Linux<FileAccessSpec>(
        new PosixFileAccess("root", "root", UnixFileMode.UserRead)));
```

Gantry reads the top-level `password` field from the CLI's JSON response and writes its UTF-8 bytes. The lookup fails if the field is empty or unreadable, standard output exceeds 1 MiB, standard error exceeds 64 KiB, or the CLI exits with an error. Gantry closes the CLI's standard input and uses fixed diagnostics for lookup failures. For a failed lookup, verify the resource UUID, permission, and the controller's ability to unlock its key and decrypt the resource. [Passbolt Go CLI JSON output](https://www.passbolt.com/docs/development/go-cli/#parse-output-as-json)

`gantry check` validates the provider registration without launching the CLI. Use `gantry plan --skip-secrets` to defer secret operations. A failed lookup during apply prevents Gantry from staging or replacing the destination secret file.
