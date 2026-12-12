# Scoped elevation on Linux

Use `ElevatedSession` for steps that need root access. Keep the target's `elevate` setting and its environment's `defaultElevate` setting false or omitted to run the surrounding pipeline as the SSH login user.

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

`show` lists the block as `elevatedSession`. `check` rejects Windows targets, `Reboot`, and nested scopes that select targets outside their enclosing cohort. It rejects `ServiceAction` with `Stop` or `RestoreIfStoppedByRun`, and `ServiceEnsure` that requests `Stopped` or configures the systemd user or working directory. These service operations can require a recovery connection beyond the block's lifetime.
