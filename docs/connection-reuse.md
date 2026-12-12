# Connection reuse

## SSH

When `gantry apply --yes` uses Gantry's default SSH transport, apply can open a fresh shell on the SSH connection authenticated during its internal preflight. This also applies when Gantry selects its default SSH transport after checking registered transport selectors. Elevated SSH targets open a new connection for each phase.

Preflight closes its root and child shells before apply starts. Commands and shell-based file operations use the new root shell. A Windows target that uses SFTP gets a new SFTP connection. A session that requests scoped elevation opens its own connection in each phase. Apply reruns the pipeline with fresh engine state, reads, and secret resolution.

An apply that pauses for approval or validates a saved plan closes its preflight connections before the approval callback. On cancellation or a failed preflight, Gantry closes the retained connections. Gantry also closes the old connection before reconnecting after a reboot.

Gantry checks the target login, route, host key pins, and configured identity keys again before reusing a connection. If the connection is stale or opening an apply shell fails because of a connection error, Gantry can open a fresh connection before it runs any apply steps. Apply operations never replay on reconnect. Each `apply` starts with its own connections.

## WinRM

When `gantry apply --yes` selects a registered `WinRmTargetTransport`, WinRM can keep the root session's HTTP connection pool between internal preflight and apply for that target. The selector must return the same transport instance in both phases. WinRM resolves the HTTPS endpoint, credentials, and certificate pin again before apply. It checks those values and the configured authentication scheme against preflight. A difference opens a new connection pool. The HTTP server and client determine whether a pooled connection stays open and can be reused.

WinRM closes the preflight shell before apply starts. Apply creates a new WSMan shell and PowerShell interpreter. Child sessions and file channels open their own connections. A standalone `plan` closes its connections when it finishes. An apply that pauses for approval or validates a saved plan closes its preflight connections before the approval callback. Failed or cancelled preflight releases the pool. Reboot closes the current pool and verifies the machine identity, the new boot identity, and any required elevation on a fresh connection. Gantry reports apply transport failures without replaying writes.
