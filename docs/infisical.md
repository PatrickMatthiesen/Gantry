# Infisical secrets

Install the optional provider package in the Gantry host project.

```sh
gantry add package Gantry.Secrets.Infisical
```

Register the provider on the existing host builder in `Program.cs` before calling `RunAsync`.

```csharp
using Gantry.Secrets.Infisical;

builder.AddInfisicalSecretProvider();
```

## Controller credentials

Create an Infisical machine identity with Universal Auth. Assign it to the project and grant it permission to describe secrets and read their values in the environment and folders Gantry uses. Set the client ID and client secret in the Gantry controller process environment. The default variables are `INFISICAL_CLIENT_ID` and `INFISICAL_CLIENT_SECRET`. Keep their values out of the manifest. [Infisical Universal Auth](https://infisical.com/docs/documentation/platform/identities/universal-auth)

Set `baseUrl` to your Infisical instance's HTTPS URL. The provider verifies TLS with the controller trust store and rejects redirects. Use a trusted environment manifest since the provider sends the configured credentials to this URL.

## Environment and pipeline

```yaml
secretProviders:
  - id: vault
    kind: infisical
    settings:
      baseUrl: https://infisical.example.com
      clientIdEnv: INFISICAL_CLIENT_ID
      clientSecretEnv: INFISICAL_CLIENT_SECRET
      timeoutSeconds: 30

inputs:
  appCredential: !secret
    provider: vault
    key: example-project-id/prod/app/backend/APP_CREDENTIAL
    version: latest
```

`baseUrl` is required. `clientIdEnv`, `clientSecretEnv`, and `timeoutSeconds` are optional. The timeout defaults to 30 seconds for the entire lookup, including login and any token refresh. Each API response has a 1 MiB body limit.

Use the project ID, environment slug, folder segments, and secret name in the key. Use `example-project-id/prod/APP_CREDENTIAL` for a secret at the root. Percent-encode spaces within a folder or name as `%20` and literal percent signs as `%25`. Select `latest` or a positive integer version. The provider reads the shared secret at that location and disables imports and reference expansion. The Infisical instance must support the v4 secrets API. [Infisical v4 secret lookup](https://github.com/Infisical/infisical/blob/main/backend/src/server/routes/v4/secret-router.ts)

When you pin a version, Gantry requires the response to contain exactly one numeric `secret.version` that matches the requested integer before it returns the value. [Infisical secret response](https://infisical.com/docs/api-reference/endpoints/secrets/read)

Gantry denies access when Infisical marks a value as hidden or redacted. Infisical can return a redacted historical value as an empty string without a redaction flag, so Gantry rejects all empty pinned values, including deliberately empty ones. A `latest` lookup accepts an empty value unless Infisical marks it hidden or redacted.

Read the input as a `SecretRef` in your pipeline builder. Pass the reference to `WriteSecretFile` with the access the destination needs.

```csharp
using Gantry.Core.Dsl;
using Gantry.Core.Model;
using Gantry.Core.Platform;

var credential = (SecretRef)inputs["appCredential"]!;

scope.WriteSecretFile(
    scope.Platform.Linux("/etc/example/credential"),
    credential,
    scope.Platform.Linux<FileAccessSpec>(new PosixFileAccess("root", "root", UnixFileMode.UserRead)));
```

Gantry logs in on the first lookup and reuses the access token in memory until shortly before expiry. If a lookup returns HTTP 401, Gantry logs in again and retries once. `gantry check` and `gantry plan --skip-secrets` run without contacting Infisical. A failed lookup prevents the corresponding secret file from being written.
