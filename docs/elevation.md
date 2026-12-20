# Scoped elevation on Linux and Windows

Use `ElevatedSession` for steps that need Linux root access or a Windows Administrator session. On Linux, keep the target's `elevate` setting and its environment's `defaultElevate` setting false or omitted to run the surrounding pipeline as the SSH login user.

```csharp
using Gantry.Core.Dsl;
using Gantry.Core.Ir;

var pipeline = PipelineBuilder.Build("configure demo", graph =>
{
    graph.ReadExec(new ShellCommand("id -u"), name: "Login user");

    graph.ElevatedSession("Configure system files", root =>
    {
        root.WriteFile(root.Platform.Linux("/etc/demo.conf"), "enabled=true\n"u8.ToArray());
    });

    graph.ReadExec(new ShellCommand("id -u"), name: "Login user after configuration");
});
```

Gantry opens a separate elevated connection for the block. It verifies elevation before running steps in the block during `plan` and `apply`. Shell commands run in the named shell, and file and service operations use the elevated control session. The named shell inherits its parent's shell type unless you pass `shell`. An optional `init` runs before the body, and an `onFailure` rescue runs in the same elevated session. Gantry closes the connection when the block ends and resumes with the previous session.

The default SSH transport uses `sudo -n` for a non-root login. The login must be allowed to start the elevated shell without a password prompt. A missing permission fails the block. Gantry does not retry ordinary permission failures with elevation. The inventory settings `elevate: true` and `defaultElevate: true` still request elevation for the entire target session.

On Windows, Gantry opens an isolated session and verifies that the account already has Administrator elevation. The block fails if the session lacks elevation. Gantry does not prompt for UAC approval.

`show` lists the block as `elevatedSession`. `check` rejects `Reboot` and nested scopes that select targets outside their enclosing cohort. It rejects `ServiceAction` with `Stop` or `RestoreIfStoppedByRun`, and `ServiceEnsure` that requests `Stopped` or configures the systemd user or working directory. These service operations can require a recovery connection beyond the block's lifetime.

## Run a block as a named account

Use `RunAsSession` when the commands, files, or service operations in a block need a specific Linux account. For example, write application configuration to a directory owned by `appuser`.

```csharp
using Gantry.Core.Dsl;
using Gantry.Core.Ir;

var pipeline = PipelineBuilder.Build("configure app", graph =>
{
    graph.RunAsSession("Configure application", "appuser", app =>
    {
        app.WriteFile(app.Platform.Linux("/var/lib/myapp/settings.conf"), "enabled=true\n"u8.ToArray());
    }, init: app => app.ReadExec(new ShellCommand("id -un")));
});
```

Gantry signs in with the target's existing SSH credentials and uses `sudo -n -u appuser -- ...` to open the block's shells. The SSH login needs permission to start the session shell as `appuser` without a TTY. A custom `SshTargetTransport` can supply a sudo password through its existing `sudoPassword` callback. The account must already exist and have permission for each file and service operation. The shell is non-interactive.

Gantry checks the effective username and user ID before it runs operations in each new shell, including during `plan`. An unknown account, denied sudo request, or different effective identity fails the block. The username must start with an ASCII letter, digit, or underscore. The remaining characters can also include a period, hyphen, at sign, backslash, or dollar sign. Sudo's numeric ID syntax, such as `#1000`, is unsupported. Only an explicit request for `root` accepts user ID zero.

`RunAsSession` takes the same optional `shell`, `init`, and `onFailure` arguments as `ElevatedSession`. Child shells, file and service operations, and rescue steps run as the requested account. Gantry closes the scoped connection at the end of the block and resumes the surrounding session. The same cohort, reboot, and service restrictions apply. Windows and transports without named Linux session support reject the block. `show` lists it as `runAsSession` with the account name.
