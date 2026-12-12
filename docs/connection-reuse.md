# SSH connection reuse

When `gantry apply --yes` uses Gantry's default SSH transport, apply can open a fresh shell on the SSH connection authenticated during its internal preflight. This also applies when Gantry selects its default SSH transport after checking registered transport selectors. A standalone `plan`, a custom transport, WinRM, or an elevated SSH target opens connections as usual.

Preflight closes its root and child shells before apply starts. Commands and shell-based file operations use the new root shell. A Windows target that uses SFTP gets a new SFTP connection. A session that requests scoped elevation opens its own connection in each phase. Apply reruns the pipeline with fresh engine state, reads, and secret resolution.

An apply that pauses for approval or validates a saved plan closes its preflight connections before the approval callback. On cancellation or a failed preflight, Gantry closes the retained connections. Gantry also closes the old connection before reconnecting after a reboot.

Gantry checks the target login, route, host key pins, and configured identity keys again before reusing a connection. If the connection is stale or opening an apply shell fails because of a connection error, Gantry can open a fresh connection before it runs any apply steps. Apply operations never replay on reconnect. Each `apply` starts with its own connections.
