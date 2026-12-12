# SSH connections

The default SSH transport uses a private key and a SHA-256 host key pin. Set `GANTRY_SSH_PRIVATE_KEY` to an identity file on the controller. If it is unset, Gantry checks `~/.ssh/id_ed25519`, `~/.ssh/id_ecdsa` and `~/.ssh/id_rsa` in that order. The default transport needs a key it can open without a passphrase.

Set `sshHostKeySha256` under the target's `variables`, or set `GANTRY_SSH_HOST_KEY_SHA256` for targets without that variable. Obtain the fingerprint from a trusted source, such as a server console you already trust. Gantry accepts fingerprints with or without the `SHA256:` prefix.

## Proxies and custom transports

For `kind: proxyJump`, set the jump host's pin in the proxy's `hostKeySha256`. Set the target's pin separately. The proxy's optional `identityKey` applies to the jump host. The target uses the controller's configured identity or a custom transport's credentials.

For `kind: pamProxy`, set `hostKeySha256` and, if needed, `identityKey` in the proxy definition. Gantry connects to the PAM gateway using the configured username preset or template. If a proxy omits `identityKey`, Gantry uses the controller's configured identity or a default identity.

Register a custom `SshTargetTransport` with `AddTargetTransport` to supply connection information and a host key trust callback for direct and forwarded targets. The callback receives the original inventory target. A forwarded connection's connection factory receives the local forwarded address and port and must use that endpoint. Gantry uses the configured proxy pin and identity for the jump host or PAM gateway.

## Check a target connection

Run `ping` from a trusted solution. Gantry builds and runs its C# host on the controller and uses the same transport selectors as `plan` and `apply`. SSH is the default when no selector matches. Pass the environment and target explicitly.

```sh
gantry ping --env dev --target web-01
```

Gantry opens and closes a session for each selected target without running pipeline steps. To require more protocols for the live check, set `requiredProtocols: [ssh, winrm]` on a target in the inventory. The built-in SSH transport can satisfy the `ssh` check. For `winrm`, register a named selector with `AddTargetTransport("winrm", selector)` that matches the target. Named selectors still participate in deployment selection in registration order. The inventory field adds checks to `ping` only. See the [WinRM registration example](../README.md#windows-winrm-transport).

## Troubleshooting

| Diagnostic | Action |
| --- | --- |
| `SSH_IDENTITY_MISSING` | Check whether the identity file exists on the controller. Check `GANTRY_SSH_PRIVATE_KEY` or the proxy's `identityKey` for the hop named in the message. |
| `SSH_IDENTITY_UNREADABLE` | Check file permissions and key format. Use a custom transport with a credential provider if the key requires a passphrase. |
| `SSH_HOST_KEY_PIN_MISSING` | Set the pin for the hop named in the message. |
| `SSH_HOST_KEY_MISMATCH` | Verify the fingerprint through a trusted channel. Update the pin only after you confirm the server's identity and the reason for the change. |
| `SSH_HOST_KEY_REJECTED` | Review the custom trust callback and verify the host key independently. |
| `SSH_AUTHENTICATION_FAILED` | Check the account and its authorized credentials for the named hop. For a PAM gateway, also check the vault login and target username format. |
| `SSH_UNREACHABLE` | Check the SSH listener, port, DNS, route and firewall. For a forwarded target, check whether the jump host allows forwarding and can reach the target's SSH port. |
| `SSH_ELEVATION_FAILED` | Check sudo permissions for the session shell and verify that the deployment account can run it without a TTY. If the custom transport supplies a sudo password, check that credential. Set `elevate: false` when the target can run without elevation. |
| `SSH_RUN_AS_FAILED` | Verify that the requested Linux account exists and that the login can start the shell as that account through sudo. See [named sessions](elevation.md). |

When a custom transport supplies a sudo password, Gantry sends it once after the prompt. A second prompt fails startup. Cancelling a stalled shell startup can close the SSH connection and any other shells sharing it.

For a non-root Linux login, the default transport uses `sudo -n` when the target enables elevation. Use a non-interactive SSH session to check that `sudo -n -- sh -c 'id -u'` returns `0` for the deployment account.

The SSH diagnostics report the target ID and the connection hop when applicable. Their messages omit raw SSH and sudo output, credentials, key paths and fingerprint values.

## Linux file uploads

The persistent SSH shell transfers Linux files as base64. Gantry sends up to 128 complete encoded lines per stream write. Each line still encodes up to 57 bytes of input and ends with a newline.
