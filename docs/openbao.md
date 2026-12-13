# OpenBao KV v2

Install the optional package from your Gantry solution directory.

```sh
gantry add package Gantry.Secrets.OpenBao
```

In `gantry.cs`, import the package namespace and register it on your existing host builder before calling `RunAsync`.

```csharp
using Gantry.Secrets.OpenBao;

builder.AddOpenBaoSecretProvider();
```

Configure the provider and a secret reference in your environment YAML. Set `mount` to the path where you enabled KV v2. The reference's `key` is the relative secret path, followed by `#` and the case-sensitive string field name.

```yaml
secretProviders:
  - id: deployment-bao
    kind: openbao
    settings:
      baseUrl: https://bao.example.com
      mount: team-kv
      tokenEnv: GANTRY_BAO_TOKEN
      timeoutSeconds: 30

inputs:
  appPassword:
    provider: deployment-bao
    key: "services/app#password"
    version: "3"
```

Use `latest` or omit `version` to read the current version. Use a quoted positive integer to pin the version. Enter the mount and path without leading or trailing slashes or percent encoding. Gantry encodes each path segment for the request. The provider returns the selected string as UTF-8 bytes. [OpenBao KV v2 read API](https://openbao.org/docs/api/secret/kv/kv-v2/#read-secret-version)

Set `baseUrl` to the HTTPS server URL. It can include a reverse proxy path prefix. Gantry validates the server certificate using the controller's trust store and rejects redirects. The timeout covers the request and response body. It defaults to 30 seconds and accepts whole seconds from 1 through 300. Responses are limited to 1 MiB.

## Controller authentication

Inject the OpenBao token into the configured environment variable on the Gantry controller. The default variable is `BAO_TOKEN`. Gantry reads it at lookup time and sends it in the `X-Vault-Token` header. Keep the token and secret values out of the inventory. [OpenBao HTTP API](https://openbao.org/api-docs/)

Grant the token `read` on each required KV v2 data path. This policy allows the example lookup, including pinned versions. A KV v2 read grants access to the whole entry, so store fields with different access requirements in separate entries. [OpenBao KV v2 ACL rules](https://openbao.org/docs/secrets/kv/kv-v2/#acl-rules)

```hcl
path "team-kv/data/services/app" {
  capabilities = ["read"]
}
```

## Write the secret to a target

Register a pipeline that uses the YAML input and writes it with owner-only permissions. This example expects a Linux target with ID `app` and an existing destination directory at `/etc/myapp`.

```csharp
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;

builder.AddPipeline("configure-app", inputs =>
    PipelineBuilder.Build("configure-app", pipeline =>
    {
        var password = (SecretRef)inputs["appPassword"]!;
        pipeline.Scope(new HostSelector("app"), scope =>
        {
            scope.WriteSecretFile(
                scope.Platform.Linux("/etc/myapp/password"),
                password,
                scope.Platform.Linux(new PosixFileAccess(
                    null, null, UnixFileMode.UserRead | UnixFileMode.UserWrite)));
        });
    }));
```

`gantry check configure-app` recognizes the registered provider kind without contacting OpenBao. `gantry plan configure-app --skip-secrets` defers the secret file comparison without contacting OpenBao. A regular plan resolves the secret and reports drift without showing the contents. If lookup fails during apply, Gantry fails the secret file step before staging the write.
