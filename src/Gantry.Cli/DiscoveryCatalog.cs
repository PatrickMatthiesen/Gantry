namespace Gantry.Cli;

// Package APIs are described here so discovery can run without loading optional assemblies.
internal static class DiscoveryCatalog
{
    private const string ReadProbe = "Plan reads the current state and defers the probe if a prior change makes its result provisional.";
    private const string ReconcileProbe = "Plan runs a read-only probe and reports drift. It defers when a prior change or dependency could affect the result.";
    private const string RenderPlan = "Plan evaluates the callback when its inputs are available and defers it when an input is pending.";
    private const string ReadOnly = "Read-only.";
    private const string Pure = "The callback must be pure.";
    private const string SessionIdempotency = "The operations inside the session determine repeat behavior.";
    private const string ScopedSessionLimits = "Keep nested scopes within the enclosing targets. Move reboots, service stops and restores, and systemd service reconciliation with a user or working directory outside the session.";
    private static readonly string[] Linux = ["linux"];
    private static readonly string[] Windows = ["windows"];
    private static readonly string[] Targets = ["linux", "windows"];
    private static readonly string[] Controller = ["controller"];

    public static IReadOnlyList<DiscoveryModule> Modules { get; } =
    [
        new("core", "Gantry.Core", "Gantry.Core.Dsl", Targets, "Built-in pipeline operations.",
        [
            new("Scope", "StepBuilder", "Limits a block to selected targets and sets dispatch and failure policies.",
                "Repeat behavior follows the enclosed steps.", "Plan evaluates the block on matching targets.",
                ["pipeline.Scope(new AllTargets(), host => host.Assert(true));"],
                [
                    "void Scope(TargetSelector targets, Action<ScopeBuilder> body, DispatchPolicy? dispatch = null, int? maxInFlight = null, FailurePolicy? onFailure = null, string? name = null, bool optional = false)"
                ]),
            new("Session", "StepBuilder", "Runs initialization and body steps in a shared shell session.",
                "Repeat behavior follows the enclosed steps.", "Plan opens a session and defers writes.",
                ["scope.Session(\"Inspect\", _ => { }, shell => shell.ReadExec(new ShellCommand(\"hostname\")));"],
                [
                    "void Session(string name, Action<SessionBuilder> init, Action<SessionBuilder> body, ShellKind? shell = null, FailurePolicy? onFailure = null)"
                ]),
            new("Rescue", "StepBuilder", "Creates a failure policy for a block.",
                "Repeat behavior follows the enclosed steps.", "Recovery runs during apply.",
                ["var policy = StepBuilder.Rescue(host => host.Assert(true));"],
                [
                    "FailurePolicy.Rescue Rescue(Action<ScopeBuilder> body, RescueReport report = RescueReport.FailRun)"
                ]),
            new("Assert", "StepBuilder", "Requires a condition to hold before continuing.",
                "Read-only.", "Plan defers checks that need pending values.",
                ["scope.Assert(true);"],
                [
                    "void Assert(Operand<bool> condition, AssertionGate gate = AssertionGate.Host, string? name = null)"
                ]),
            new("When", "StepBuilder", "Selects a branch from a condition.",
                "Repeat behavior follows the enclosed steps.", "Plan evaluates the condition when available.",
                ["scope.When(true, branch => branch.Assert(true));"],
                [
                    "void When(Operand<bool> condition, Action<ScopeBuilder> then, Action<ScopeBuilder>? otherwise = null, string? name = null)"
                ]),
            new("Target", "ScopeBuilder", "Returns a reference to the current inventory target.",
                "Read-only.", "Plan resolves the selected target.",
                ["var target = scope.Target();"],
                [
                    "ValueRef<TargetHost> Target()"
                ]),
            new("TargetVar", "ScopeBuilder", "Reads a typed target variable.",
                "Read-only.", "Plan reads the effective inventory value.",
                ["var port = scope.TargetVar<long>(\"port\");"],
                [
                    "ValueRef<T> TargetVar<T>(string name)"
                ]),
            new("DeleteFile", "StepBuilder", "Removes a file or symbolic link and refuses ordinary directories.",
                "An absent path needs no change.", "Plan checks the path without deleting it.",
                ["scope.DeleteFile(scope.Platform.Linux(\"/tmp/obsolete\"));"],
                [
                    "ValueRef<ChangeResult> DeleteFile(PlatformProfile<string> path, string? name = null)",
                    "ValueRef<ChangeResult> DeleteFile(ValueRef<string> path, string? name = null)"
                ]),
            new("ReadFile", "StepBuilder", "Reads a file as bytes, or returns null when it is absent.", ReadOnly, ReadProbe,
                ["var bytes = scope.ReadFile(scope.Platform.Linux(\"/etc/hostname\"));"],
                [
                    "ValueRef<ReadOnlyMemory<byte>?> ReadFile(PlatformProfile<string> path, string? name = null)",
                    "ValueRef<ReadOnlyMemory<byte>?> ReadFile(ValueRef<string> path, string? name = null)"
                ]),
            new("ReadService", "StepBuilder", "Reads the current state of a service.", ReadOnly, ReadProbe,
                ["var state = scope.ReadService(scope.Platform.Linux(new SystemdServiceSpec(\"nginx\")));"],
                ["ValueRef<ServiceState> ReadService(PlatformProfile<ServiceSpec> service, string? name = null)"]),
            new("ReadExec", "StepBuilder", "Runs a read-only shell probe and returns its command result.",
                "The pipeline author must supply a read-only command.", ReadProbe,
                ["var result = scope.ReadExec(scope.Platform.Linux(new ShellCommand(\"uname -r\")));"],
                [
                    "ValueRef<CommandResult> ReadExec(PlatformProfile<ShellCommand> command, string? name = null, bool redacted = false)",
                    "ValueRef<CommandResult> ReadExec(ShellCommand command, string? name = null, bool redacted = false)",
                    "ValueRef<CommandResult> ReadExec(ValueRef<ShellCommand> command, string? name = null, bool redacted = false)"
                ]),
            new("Reconcile", "StepBuilder", "Uses a shell probe and decision callback to reconcile custom resource state.",
                "Apply probes again and runs the mutation only when the decision reports drift. The decision defines convergence.", ReconcileProbe,
                ["var change = scope.Reconcile(\"example-file\", \"Ensure example\", scope.Platform.Linux(new ShellCommand(\"test -f /tmp/example\")), (result, _) => new ReconcilePlan<bool>(result.ExitCode != 0, true), (_, _) => new ShellCommand(\"touch /tmp/example\"));"],
                [
                    "ValueRef<ChangeResult> Reconcile<TState>(string kind, string name, PlatformProfile<ShellCommand> probe, Func<CommandResult, IValueReader, ReconcilePlan<TState>> decide, Func<TState, IValueReader, ShellCommand> apply, IEnumerable<ValueRef>? dependencies = null, bool redacted = false, Func<CommandResult, ChangeResult>? result = null, ReconcileProbeScope? probeScope = null, string? planDetails = null, IReadOnlyDictionary<string, string>? inspectionDetails = null)",
                    "ValueRef<ChangeResult> Reconcile<TState>(string kind, string name, ShellCommand probe, Func<CommandResult, IValueReader, ReconcilePlan<TState>> decide, Func<TState, IValueReader, ShellCommand> apply, IEnumerable<ValueRef>? dependencies = null, bool redacted = false, Func<CommandResult, ChangeResult>? result = null, ReconcileProbeScope? probeScope = null, string? planDetails = null, IReadOnlyDictionary<string, string>? inspectionDetails = null)",
                    "ValueRef<ChangeResult> Reconcile<TState>(string kind, string name, ValueRef<ShellCommand> probe, Func<CommandResult, IValueReader, ReconcilePlan<TState>> decide, Func<TState, IValueReader, ShellCommand> apply, IEnumerable<ValueRef>? dependencies = null, bool redacted = false, Func<CommandResult, ChangeResult>? result = null, ReconcileProbeScope? probeScope = null, string? planDetails = null, IReadOnlyDictionary<string, string>? inspectionDetails = null)"
                ]),
            new("ReconcileByTarget", "StepBuilder", "Selects one reconcile variant for each target from its effective inventory entry. Each variant must add one reconcile with a static probe and no dependencies.",
                "The selected reconcile determines when each target changes. The selector must be pure and return the exact key of a configured variant for each target in the scope.",
                "Offline validation resolves the variant for each target. Plan runs the selected variant's read-only probe and reports drift.",
                [
                    "var variants = new Dictionary<string, Action<StepBuilder>>",
                    "{",
                    "    [\"linux\"] = linux => linux.Reconcile(\"example-file\", \"Ensure example\", linux.Platform.Linux(new ShellCommand(\"test -f /tmp/example\")), (result, _) => new ReconcilePlan<bool>(result.ExitCode != 0, true), (_, _) => new ShellCommand(\"touch /tmp/example\"))",
                    "};",
                    "scope.WhenOs(linux: linux => linux.ReconcileByTarget(\"example-file\", \"Ensure example\", variants, target => target.Os == TargetOs.Linux ? \"linux\" : null));"
                ],
                ["ValueRef<ChangeResult> ReconcileByTarget(string kind, string name, IReadOnlyDictionary<string, Action<StepBuilder>> variants, Func<TargetHost, string?> select, string? selectionHint = null)"]),
            new("WhenOs", "StepBuilder", "Runs a Linux or Windows branch according to the operating system configured in inventory. Supply at least one branch.",
                "The operations inside each branch determine repeat behavior.", "Plan evaluates only the branch for each target's configured operating system.",
                ["scope.WhenOs(linux: linux => linux.ReadFile(linux.Platform.Linux(\"/etc/hostname\")));"],
                ["void WhenOs(Action<ScopeBuilder>? linux = null, Action<ScopeBuilder>? windows = null, string? name = null)"]),
            new("WaitUntil", "StepBuilder", "Polls a file, service, or read-only command until a predicate succeeds or the timeout expires.",
                "The probe and predicate must be read-only.", "Plan reports the wait as deferred and leaves polling to apply.",
                ["var ready = scope.WaitUntil(scope.Platform.Linux(\"/tmp/ready\"), bytes => bytes.HasValue, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30));"],
                [
                    "ValueRef<ReadOnlyMemory<byte>?> WaitUntil(PlatformProfile<string> probe, Func<ReadOnlyMemory<byte>?, bool> predicate, TimeSpan interval, TimeSpan timeout, string? name = null)",
                    "ValueRef<ReadOnlyMemory<byte>?> WaitUntil(ValueRef<string> probe, Func<ReadOnlyMemory<byte>?, bool> predicate, TimeSpan interval, TimeSpan timeout, string? name = null)",
                    "ValueRef<ServiceState> WaitUntil(PlatformProfile<ServiceSpec> probe, Func<ServiceState, bool> predicate, TimeSpan interval, TimeSpan timeout, string? name = null)",
                    "ValueRef<CommandResult> WaitUntil(PlatformProfile<ShellCommand> probe, Func<CommandResult, bool> predicate, TimeSpan interval, TimeSpan timeout, string? name = null, bool redacted = false)",
                    "ValueRef<CommandResult> WaitUntil(ShellCommand probe, Func<CommandResult, bool> predicate, TimeSpan interval, TimeSpan timeout, string? name = null, bool redacted = false)",
                    "ValueRef<CommandResult> WaitUntil(ValueRef<ShellCommand> probe, Func<CommandResult, bool> predicate, TimeSpan interval, TimeSpan timeout, string? name = null, bool redacted = false)"
                ]),
            new("WriteFile", "StepBuilder", "Reconciles file content and optional access settings. Supports staged validation and backup.",
                "Matching content and access produce no change.", "Plan compares current state and can show a diff for ordinary text files.",
                ["scope.WriteFile(scope.Platform.Linux(\"/tmp/example.conf\"), \"enabled=true\\n\"u8.ToArray());"],
                [
                    "ValueRef<ChangeResult> WriteFile(PlatformProfile<string> path, Operand<ReadOnlyMemory<byte>> content, PlatformProfile<FileAccessSpec>? access = null, string? name = null, string? validateCommand = null, bool backup = false)",
                    "ValueRef<ChangeResult> WriteFile(PlatformProfile<string> path, ReadOnlyMemory<byte> content, PlatformProfile<FileAccessSpec>? access = null, string? name = null, string? validateCommand = null, bool backup = false)",
                    "ValueRef<ChangeResult> WriteFile(ValueRef<string> path, Operand<ReadOnlyMemory<byte>> content, PlatformProfile<FileAccessSpec>? access = null, string? name = null, string? validateCommand = null, bool backup = false)",
                    "ValueRef<ChangeResult> WriteFile(ValueRef<string> path, ReadOnlyMemory<byte> content, PlatformProfile<FileAccessSpec>? access = null, string? name = null, string? validateCommand = null, bool backup = false)"
                ]),
            new("TransformFile", "StepBuilder", "Transforms existing file contents and reconciles the result.",
                "Gantry writes only when content or managed access differs. Repeated runs converge when the transform does.",
                "Plan evaluates the transform against current bytes when those bytes and its inputs are available.",
                ["scope.TransformFile(scope.Platform.Linux(\"/tmp/example.conf\"), current => current ?? \"enabled=true\\n\"u8.ToArray());"],
                [
                    "ValueRef<ChangeResult> TransformFile(PlatformProfile<string> path, Func<ReadOnlyMemory<byte>?, ReadOnlyMemory<byte>> transform, PlatformProfile<FileAccessSpec>? access = null, string? name = null, string? validateCommand = null, bool backup = false)",
                    "ValueRef<ChangeResult> TransformFile<T>(PlatformProfile<string> path, ValueRef<T> input, Func<ReadOnlyMemory<byte>?, T, ReadOnlyMemory<byte>> transform, PlatformProfile<FileAccessSpec>? access = null, string? name = null, string? validateCommand = null, bool backup = false)",
                    "ValueRef<ChangeResult> TransformFile<TFirst, TSecond>(PlatformProfile<string> path, ValueRef<TFirst> first, ValueRef<TSecond> second, Func<ReadOnlyMemory<byte>?, TFirst, TSecond, ReadOnlyMemory<byte>> transform, PlatformProfile<FileAccessSpec>? access = null, string? name = null, string? validateCommand = null, bool backup = false)",
                    "ValueRef<ChangeResult> TransformFile<TFirst, TSecond, TThird>(PlatformProfile<string> path, ValueRef<TFirst> first, ValueRef<TSecond> second, ValueRef<TThird> third, Func<ReadOnlyMemory<byte>?, TFirst, TSecond, TThird, ReadOnlyMemory<byte>> transform, PlatformProfile<FileAccessSpec>? access = null, string? name = null, string? validateCommand = null, bool backup = false)",
                    "ValueRef<ChangeResult> TransformFile<TFirst, TSecond, TThird, TFourth>(PlatformProfile<string> path, ValueRef<TFirst> first, ValueRef<TSecond> second, ValueRef<TThird> third, ValueRef<TFourth> fourth, Func<ReadOnlyMemory<byte>?, TFirst, TSecond, TThird, TFourth, ReadOnlyMemory<byte>> transform, PlatformProfile<FileAccessSpec>? access = null, string? name = null, string? validateCommand = null, bool backup = false)",
                    "ValueRef<ChangeResult> TransformFile(PlatformProfile<string> path, IEnumerable<ValueRef> dependencies, Func<ReadOnlyMemory<byte>?, IValueReader, ReadOnlyMemory<byte>> transform, PlatformProfile<FileAccessSpec>? access = null, string? name = null, string? validateCommand = null, bool backup = false)"
                ]),
            new("EnsureDirectory", "StepBuilder", "Ensures a directory exists with optional access settings.",
                "An existing directory with matching access produces no change.", "Plan checks the directory and its managed access.",
                ["scope.EnsureDirectory(scope.Platform.Linux(\"/opt/example\"));"],
                [
                    "ValueRef<ChangeResult> EnsureDirectory(PlatformProfile<string> path, PlatformProfile<FileAccessSpec>? access = null, string? name = null)",
                    "ValueRef<ChangeResult> EnsureDirectory(ValueRef<string> path, PlatformProfile<FileAccessSpec>? access = null, string? name = null)"
                ]),
            new("EnsureSymlink", "StepBuilder", "Ensures a symbolic link points to the desired target.",
                "An existing symbolic link with the same target produces no change.", "Plan checks the current link and its target.",
                ["scope.EnsureSymlink(scope.Platform.Linux(\"/opt/example/current\"), scope.Platform.Linux(\"releases/v1\"));"],
                [
                    "ValueRef<ChangeResult> EnsureSymlink(PlatformProfile<string> path, PlatformProfile<string> target, string? name = null)",
                    "ValueRef<ChangeResult> EnsureSymlink(ValueRef<string> path, PlatformProfile<string> target, string? name = null)",
                    "ValueRef<ChangeResult> EnsureSymlink(PlatformProfile<string> path, ValueRef<string> target, string? name = null)",
                    "ValueRef<ChangeResult> EnsureSymlink(ValueRef<string> path, ValueRef<string> target, string? name = null)"
                ]),
            new("EnsureFileAccess", "StepBuilder", "Reconciles POSIX or NTFS access settings on an existing file or directory without modifying its contents.",
                "Matching access settings produce no change. NTFS supports Exact replacement and additive Grant modes.",
                "Plan checks the target path and compares its current access settings.",
                ["scope.EnsureFileAccess(scope.Platform.Windows(@\"C:\\App\\health\"), scope.Platform.Windows(new NtfsFileAccess([\"IIS_IUSRS\"], [], [], NtfsAccessMode.Grant)));"],
                [
                    "ValueRef<ChangeResult> EnsureFileAccess(PlatformProfile<string> path, PlatformProfile<FileAccessSpec> access, string? name = null)",
                    "ValueRef<ChangeResult> EnsureFileAccess(ValueRef<string> path, PlatformProfile<FileAccessSpec> access, string? name = null)"
                ]),
            new("WriteSecretFile", "StepBuilder", "Writes secret content with explicit access settings.",
                "Gantry compares content and access without publishing the secret or its digest.",
                "Plan can compare secret files without showing content. Use --skip-secrets to defer secret resolution.",
                ["scope.WriteSecretFile(scope.Platform.Linux(\"/run/example/token\"), new SecretRef(\"env\", \"APP_TOKEN\"), scope.Platform.Linux(new PosixFileAccess(null, null, UnixFileMode.UserRead | UnixFileMode.UserWrite)));"],
                ["ValueRef<ChangeResult> WriteSecretFile(PlatformProfile<string> path, Operand<SecretRef> secret, PlatformProfile<FileAccessSpec> access, string? name = null)"]),
            new("ServiceEnsure", "StepBuilder", "Ensures a service is running or stopped, with optional restart and reload triggers.",
                "A matching state produces no change unless a trigger requires action. Reload requires a supported Linux service.",
                "Plan reads service state and accounts for known trigger changes. Pending triggers can defer the result.",
                ["scope.ServiceEnsure(scope.Platform.Linux(new SystemdServiceSpec(\"nginx\")), ServiceState.Running);"],
                [
                    "ValueRef<ChangeResult> ServiceEnsure(PlatformProfile<ServiceSpec> service, ServiceState desiredState = ServiceState.Running, IEnumerable<ValueRef<ChangeResult>>? restartOnChange = null, string? name = null, IEnumerable<ValueRef<ChangeResult>>? reloadOnChange = null)"
                ]),
            new("ServiceAction", "StepBuilder", "Requests a service action such as start, stop, restart, or reload.",
                "Start and stop check current state. Restart and reload can repeat on each apply.",
                "Plan inspects the service and reports the intended action. Reload requires a supported Linux service.",
                ["scope.ServiceAction(scope.Platform.Linux(new SystemdServiceSpec(\"nginx\")), ServiceAction.Stop);"],
                ["ValueRef<ChangeResult> ServiceAction(PlatformProfile<ServiceSpec> service, ServiceAction action, string? name = null)"]),
            new("Reboot", "StepBuilder", "Reboots a target and waits for it to come back.",
                "The default requests a reboot on every apply. Supply change triggers to reboot only when they change.",
                "Plan reports the reboot disposition based on available trigger results.",
                ["scope.Reboot(timeout: TimeSpan.FromMinutes(10));"],
                ["ValueRef<ChangeResult> Reboot(IEnumerable<ValueRef<ChangeResult>>? ifChanged = null, TimeSpan? timeout = null, string? name = null)"]),
            new("ArtifactInstall", "StepBuilder", "Installs an artifact with a pinned SHA-256 digest and optional extraction.",
                "A matching file digest or extraction receipt produces no change.",
                "Plan compares the digest or receipt. The download and extraction run during apply.",
                ["scope.ArtifactInstall(scope.Platform.Linux(new ArtifactSpec(new Uri(\"https://example.invalid/app.tar.gz\"), sha256, \"/opt/example\", Extract: true)));"],
                ["ValueRef<ChangeResult> ArtifactInstall(PlatformProfile<ArtifactSpec> artifact, string? name = null)"]),
            new("ExecWrite", "StepBuilder", "Runs an apply-only shell command and checks its exit code.",
                "Gantry runs the command whenever apply reaches the step. The script controls its own effects.",
                "Plan defers the command and its result.",
                ["scope.ExecWrite(scope.Platform.Linux(new ShellCommand(\"mkdir -p /opt/example\")));"],
                [
                    "ValueRef<CommandResult> ExecWrite(PlatformProfile<ShellCommand> command, string? name = null, bool redacted = false)",
                    "ValueRef<CommandResult> ExecWrite(ShellCommand command, string? name = null, bool redacted = false)",
                    "ValueRef<CommandResult> ExecWrite(ValueRef<ShellCommand> command, string? name = null, bool redacted = false)"
                ]),
            new("Exec", "SessionBuilder", "Runs an apply-only command in a named shell session.",
                "Gantry runs the command whenever apply reaches the step. The script controls its own effects.",
                "Plan defers the command and its result.",
                ["session.Exec(\"mkdir -p /opt/example\");"],
                [
                    "ValueRef<CommandResult> Exec(string script, IReadOnlyDictionary<string, string>? env = null, string? name = null, bool redacted = false)"
                ]),
            new("ElevatedSession", "StepBuilder",
                "Runs a block in a separate elevated session. On Linux with SSH, a non-root login needs non-interactive sudo to start a root shell. On Windows, verifies an already elevated Administrator session. " + ScopedSessionLimits,
                SessionIdempotency, "Plan opens the elevated session and verifies root or Administrator elevation before evaluating the block.",
                ["scope.ElevatedSession(\"Configure system files\", root => root.WriteFile(root.Platform.Linux(\"/etc/example.conf\"), \"enabled=true\\n\"u8.ToArray()));"],
                ["void ElevatedSession(string name, Action<SessionBuilder> body, ShellKind? shell = null, FailurePolicy? onFailure = null, Action<SessionBuilder>? init = null)"], Targets),
            new("RunAsSession", "StepBuilder",
                "Runs a block as an existing Linux account over SSH or a transport with named session support. SSH requires permission for non-interactive sudo as that account. Supply an account name. Sudo numeric IDs are unsupported. Only an explicit root request accepts user ID zero. " + ScopedSessionLimits,
                SessionIdempotency, "Plan opens a separate session and verifies the requested account before evaluating the block.",
                ["scope.RunAsSession(\"Configure application\", \"appuser\", app => app.WriteFile(app.Platform.Linux(\"/var/lib/myapp/settings.conf\"), \"enabled=true\\n\"u8.ToArray()));"],
                ["void RunAsSession(string name, string user, Action<SessionBuilder> body, ShellKind? shell = null, FailurePolicy? onFailure = null, Action<SessionBuilder>? init = null)"], Linux),
            new("Compute", "StepBuilder", "Computes a value with a pure callback and optional input references.", Pure, RenderPlan,
                ["var port = scope.Compute(() => 8080);"],
                [
                    "ValueRef<TResult> Compute<TFirst, TSecond, TThird, TResult>(ValueRef<TFirst> first, ValueRef<TSecond> second, ValueRef<TThird> third, Func<TFirst, TSecond, TThird, TResult> compute, string? name = null)",
                    "ValueRef<TResult> Compute<TFirst, TSecond, TThird, TFourth, TResult>(ValueRef<TFirst> first, ValueRef<TSecond> second, ValueRef<TThird> third, ValueRef<TFourth> fourth, Func<TFirst, TSecond, TThird, TFourth, TResult> compute, string? name = null)",
                    "ValueRef<TResult> Compute<TResult>(IEnumerable<ValueRef> dependencies, Func<IValueReader, TResult> compute, string? name = null)",
                    "ValueRef<T> Compute<T>(Func<T> compute, string? name = null)",
                    "ValueRef<TResult> Compute<T, TResult>(ValueRef<T> input, Func<T, TResult> compute, string? name = null)",
                    "ValueRef<TResult> Compute<TFirst, TSecond, TResult>(ValueRef<TFirst> first, ValueRef<TSecond> second, Func<TFirst, TSecond, TResult> compute, string? name = null)"
                ]),
            new("RenderText", "StepBuilder", "Renders a string as UTF-8 bytes for use with WriteFile.", Pure, RenderPlan,
                ["var content = scope.RenderText(() => \"enabled=true\\n\");"],
                [
                    "ValueRef<ReadOnlyMemory<byte>> RenderText(Func<string> render, string? name = null)",
                    "ValueRef<ReadOnlyMemory<byte>> RenderText<T>(ValueRef<T> input, Func<T, string> render, string? name = null)",
                    "ValueRef<ReadOnlyMemory<byte>> RenderText<TFirst, TSecond>(ValueRef<TFirst> first, ValueRef<TSecond> second, Func<TFirst, TSecond, string> render, string? name = null)"
                ]),
            new("RenderBytes", "StepBuilder", "Renders a snapshot of bytes for use with WriteFile.", Pure, RenderPlan,
                ["var content = scope.RenderBytes(() => new byte[] { 1, 2, 3 });"],
                [
                    "ValueRef<ReadOnlyMemory<byte>> RenderBytes(Func<ReadOnlyMemory<byte>> render, string? name = null)",
                    "ValueRef<ReadOnlyMemory<byte>> RenderBytes<T>(ValueRef<T> input, Func<T, ReadOnlyMemory<byte>> render, string? name = null)",
                    "ValueRef<ReadOnlyMemory<byte>> RenderBytes<TFirst, TSecond>(ValueRef<TFirst> first, ValueRef<TSecond> second, Func<TFirst, TSecond, ReadOnlyMemory<byte>> render, string? name = null)"
                ]),
            new("RenderLiquid", "StepBuilder", "Renders a Liquid template to bytes using explicit variables.", Pure, RenderPlan,
                ["var content = scope.RenderLiquid(LiquidTemplate.Parse(\"port={{ port }}\"), new Dictionary<string, object?> { [\"port\"] = 8080 });"],
                [
                    "ValueRef<ReadOnlyMemory<byte>> RenderLiquid(LiquidTemplate template, IReadOnlyDictionary<string, object?>? variables = null, string? name = null)",
                    "ValueRef<ReadOnlyMemory<byte>> RenderLiquid<T>(LiquidTemplate template, ValueRef<T> input, Func<T, IReadOnlyDictionary<string, object?>> variables, string? name = null)",
                    "ValueRef<ReadOnlyMemory<byte>> RenderLiquid<TFirst, TSecond>(LiquidTemplate template, ValueRef<TFirst> first, ValueRef<TSecond> second, Func<TFirst, TSecond, IReadOnlyDictionary<string, object?>> variables, string? name = null)"
                ]),
            new("LocalRead", "PipelineBuilder", "Reads a value on the controller using a read-only callback.", ReadOnly, RenderPlan,
                ["var text = pipeline.LocalRead(async token => await File.ReadAllTextAsync(\"config.txt\", token));"],
                [
                    "ValueRef<T> LocalRead<T>(Func<CancellationToken, ValueTask<T>> read, string? name = null, bool redacted = false)",
                    "ValueRef<T> LocalRead<TInput, T>(ValueRef<TInput> input, Func<TInput, CancellationToken, ValueTask<T>> read, string? name = null, bool redacted = false)"
                ], Controller),
            new("LocalAction", "PipelineBuilder", "Runs an apply-only callback on the controller.",
                "The pipeline author defines the callback's effects and repeat behavior.", "Plan defers the callback and its result.",
                ["pipeline.LocalAction(async token => { await File.WriteAllTextAsync(\"report.txt\", \"ready\", token); return true; });"],
                [
                    "ValueRef<T> LocalAction<T>(Func<CancellationToken, ValueTask<T>> action, string? name = null, bool redacted = false)",
                    "ValueRef<T> LocalAction<TInput, T>(ValueRef<TInput> input, Func<TInput, CancellationToken, ValueTask<T>> action, string? name = null, bool redacted = false)"
                ], Controller),
            new("ScopeOutput", "PipelineBuilder", "Exports a value from a scope that selects exactly one target.",
                "The operations inside the scope determine repeat behavior.", "Plan publishes the value when its producer is available.",
                ["var hostname = pipeline.ScopeOutput(new AllTargets(), scope => scope.ReadFile(scope.Platform.Linux(\"/etc/hostname\"))); // Use with one target."],
                ["ScopeOutput<T> ScopeOutput<T>(TargetSelector targets, Func<ScopeBuilder, ValueRef<T>> body, DispatchPolicy? dispatch = null, int? maxInFlight = null, FailurePolicy? onFailure = null, string? name = null, bool redacted = false)"]),
            new("ScopeOutputs", "PipelineBuilder", "Exports a map of values keyed by target ID.",
                "The operations inside the scope determine repeat behavior.", "Plan defers the map until the whole selected cohort has produced values.",
                ["var names = pipeline.ScopeOutputs(new AllTargets(), scope => scope.ReadFile(scope.Platform.Linux(\"/etc/hostname\")));"],
                ["ScopeOutput<IReadOnlyDictionary<string, T>> ScopeOutputs<T>(TargetSelector targets, Func<ScopeBuilder, ValueRef<T>> body, DispatchPolicy? dispatch = null, int? maxInFlight = null, FailurePolicy? onFailure = null, string? name = null, bool redacted = false)"]),
            new("Facts.Architecture", "HostFactsBuilder", "Reads the target operating system architecture.", ReadOnly, ReadProbe,
                ["var architecture = scope.Facts.Architecture();"],
                ["ValueRef<Architecture> Architecture()"]),
            new("Facts.TotalMemory", "HostFactsBuilder", "Reads the total memory visible to the target, in bytes.", ReadOnly, ReadProbe,
                ["var bytes = scope.Facts.TotalMemory();"],
                ["ValueRef<long> TotalMemory()"]),
            new("Facts.Distribution", "HostFactsBuilder", "Reads the Linux distribution ID. Returns null on Windows or when the value is unavailable.", ReadOnly, ReadProbe,
                ["var distro = scope.Facts.Distribution();"],
                ["ValueRef<string?> Distribution()"]),
            new("Facts.OsVersion", "HostFactsBuilder", "Reads the Linux distribution version ID or the Windows OS version.", ReadOnly, ReadProbe,
                ["var version = scope.Facts.OsVersion();"],
                ["ValueRef<string?> OsVersion()"])
        ]),
        new("apt", "Gantry.Modules.Apt", "Gantry.Modules.Apt", Linux, "APT packages, repositories, pins, and upgrades.",
        [
            new("EnsureAptPackage", "AptPackageExtensions", "Reconciles one APT package, optionally to an exact version.",
                "Converges against the installed package state and the current APT candidate for Latest.",
                "Plan reads installed packages and cached indexes. With updateCache enabled, apply refreshes indexes only for a package change. Set cacheValidTime to reuse fresh indexes.",
                ["scope.EnsureAptPackage(\"nginx\", AptPackageState.Latest);"],
                [
                    "ValueRef<ChangeResult> EnsureAptPackage(this StepBuilder builder, string package, AptPackageState state = AptPackageState.Present, string? version = null, bool updateCache = false, bool noInstallRecommends = false, bool purge = false, bool autoremove = false, string? name = null, TimeSpan? cacheValidTime = null)"
                ]),
            new("EnsureAptPackages", "AptPackageExtensions", "Reconciles a list of APT packages or a map of exact versions.",
                "Converges against installed package state and current cache candidates for Latest.",
                "Plan reads installed packages and cached indexes. With updateCache enabled, apply refreshes indexes only for a package change. Set cacheValidTime to reuse fresh indexes.",
                ["scope.EnsureAptPackages([\"curl\", \"ca-certificates\"], updateCache: true, cacheValidTime: TimeSpan.FromSeconds(3600));"],
                [
                    "ValueRef<ChangeResult> EnsureAptPackages(this StepBuilder builder, IEnumerable<string> packages, AptPackageState state = AptPackageState.Present, bool updateCache = false, bool noInstallRecommends = false, bool purge = false, bool autoremove = false, string? name = null, TimeSpan? cacheValidTime = null)",
                    "ValueRef<ChangeResult> EnsureAptPackages(this StepBuilder builder, IReadOnlyDictionary<string, string> versions, bool updateCache = false, bool noInstallRecommends = false, string? name = null, TimeSpan? cacheValidTime = null)"
                ]),
            new("EnsureAptRepository", "AptConfigurationExtensions", "Writes a signed APT repository entry in deb822 format.",
                "Matching repository content and access produce no change.", "Plan compares the repository file.",
                ["scope.EnsureAptRepository(\"example\", \"https://packages.example.invalid/debian\", [\"stable\"], [\"main\"], \"/usr/share/keyrings/example.gpg\");"],
                ["ValueRef<ChangeResult> EnsureAptRepository(this StepBuilder builder, string id, string uri, IEnumerable<string> suites, IEnumerable<string> components, string signedBy, string? name = null)"]),
            new("EnsureAptPin", "AptConfigurationExtensions", "Writes an APT preferences file with a package selector and pin priority.",
                "Matching pin content and access produce no change.", "Plan compares the preferences file.",
                ["scope.EnsureAptPin(\"example\", [\"example-agent\"], \"version 1.2.*\", 900);"],
                ["ValueRef<ChangeResult> EnsureAptPin(this StepBuilder builder, string id, IEnumerable<string> packages, string pin, int priority, string? name = null)"]),
            new("EnsureAptSystemUpgrade", "AptSystemUpgradeExtensions", "Reconciles pending APT upgrades in safe or full mode.",
                "Reports package changes only. Apply can refresh the cache even when no upgrade is needed.",
                "Plan simulates the upgrade against cached indexes. With updateCache enabled, apply refreshes indexes unless they are within cacheValidTime.",
                ["scope.EnsureAptSystemUpgrade(AptUpgradeMode.Safe);"],
                [
                    "ValueRef<ChangeResult> EnsureAptSystemUpgrade(this StepBuilder builder, AptUpgradeMode mode = AptUpgradeMode.Safe, bool updateCache = true, bool autoremove = false, bool autoclean = false, string? name = null, TimeSpan? cacheValidTime = null)"
                ]),
            new("ReadAptRebootRequired", "AptRebootExtensions", "Reads the APT reboot-required marker and returns a change trigger.", ReadOnly, ReadProbe,
                ["var pending = scope.ReadAptRebootRequired();", "scope.Reboot(ifChanged: [pending]);"],
                ["ValueRef<ChangeResult> ReadAptRebootRequired(this StepBuilder builder, string? name = null)"])
        ]),
        new("dnf", "Gantry.Modules.Dnf", "Gantry.Modules.Dnf", Linux, "DNF package reconciliation on RPM-based systems.",
        [
            new("EnsureDnfPackage", "DnfPackageExtensions", "Reconciles one RPM package, optionally at an exact [epoch:]version-release.",
                "Converges against RPM state and available upgrade candidates for Latest.",
                "Plan reads RPM inventory and uses cached DNF metadata for Latest. Apply can refresh repository metadata.",
                ["scope.EnsureDnfPackage(\"nginx\", DnfPackageState.Latest);"],
                ["ValueRef<ChangeResult> EnsureDnfPackage(this StepBuilder builder, string package, DnfPackageState state = DnfPackageState.Present, string? version = null, string? name = null)"]),
            new("EnsureDnfPackages", "DnfPackageExtensions", "Reconciles a list of RPM packages or a map of exact versions.",
                "Converges against RPM state and available upgrade candidates for Latest.",
                "Plan reads RPM inventory and uses cached DNF metadata for Latest. Apply can refresh repository metadata.",
                ["scope.EnsureDnfPackages([\"curl\", \"ca-certificates\"]);"],
                [
                    "ValueRef<ChangeResult> EnsureDnfPackages(this StepBuilder builder, IEnumerable<string> packages, DnfPackageState state = DnfPackageState.Present, string? name = null)",
                    "ValueRef<ChangeResult> EnsureDnfPackages(this StepBuilder builder, IReadOnlyDictionary<string, string> versions, string? name = null)"
                ]),
            new("ReadDnfRebootRequired", "DnfRebootExtensions", "Reports whether DNF 4 or DNF 5 recommends a reboot. Requires the needs-restarting plugin. DNF 5 needs cached metadata for enabled repositories, including advertised reboot advisories.",
                "Read-only. Both Changed and RebootRequired are true when DNF recommends a reboot.", ReadProbe,
                ["var pending = scope.ReadDnfRebootRequired();", "scope.Reboot(ifChanged: [pending]);"],
                ["ValueRef<ChangeResult> ReadDnfRebootRequired(this StepBuilder builder, string? name = null)"])
        ]),
        new("packages", "Gantry.Modules.Packages", "Gantry.Modules.Packages", Targets, "Portable package reconciliation with APT or DNF on Linux and WinGet on Windows.",
        [
            new("EnsurePackage", "PackageExtensions", "Reconciles one package by a common name or by manager-specific names in PackageSpec. PackageLag selects the first release at or after the requested version offset that meets the minimum age. Supply each manager's native versions in newest-first order and UTC publication dates when using a minimum age.",
                "Present installs a missing package, Absent removes an installed package, and Latest installs or upgrades without downgrading. APT and DNF exact pins may downgrade. WinGet exact pins require a fresh install or a supported upgrade.",
                "Offline validation selects the operation by packageManager and checks that it matches the target OS. Plan uses the selected manager's read-only probe and cached metadata where required. Release selection runs when the pipeline is built.",
                [
                    "scope.EnsurePackage(\"curl\", PackageState.Latest);",
                    "var git = new PackageSpec(Name: \"git\", WinGet: \"Git.Git\");",
                    "scope.EnsurePackage(git);",
                    "var lag = new PackageLag(VersionsBehind: 1, Apt: [new PackageRelease(\"1.3-1\"), new PackageRelease(\"1.2-1\")], Dnf: [new PackageRelease(\"1.3-1\"), new PackageRelease(\"1.2-1\")], WinGet: [new PackageRelease(\"1.3\"), new PackageRelease(\"1.2\")]);",
                    "scope.EnsurePackage(git, lag);"
                ],
                [
                    "ValueRef<ChangeResult> EnsurePackage(this StepBuilder builder, string package, PackageState state = PackageState.Present, string? name = null)",
                    "ValueRef<ChangeResult> EnsurePackage(this StepBuilder builder, PackageSpec package, PackageState state = PackageState.Present, string? name = null)",
                    "ValueRef<ChangeResult> EnsurePackage(this StepBuilder builder, PackageSpec package, PackageLag lag, string? name = null)"
                ], RequiresQualifiedName: true),
            new("EnsurePackages", "PackageExtensions", "Reconciles a list of common package names or PackageSpec mappings in one operation per target.",
                "Present installs missing packages, Absent removes installed packages, and Latest installs or upgrades without downgrading.",
                "Offline validation selects the operation by packageManager and checks that it matches the target OS. Every package must have a valid name for that manager. Plan uses the selected manager's read-only probe and cached metadata where required.",
                ["scope.EnsurePackages([\"curl\", \"ca-certificates\"]);"],
                [
                    "ValueRef<ChangeResult> EnsurePackages(this StepBuilder builder, IEnumerable<string> packages, PackageState state = PackageState.Present, string? name = null)",
                    "ValueRef<ChangeResult> EnsurePackages(this StepBuilder builder, IEnumerable<PackageSpec> packages, PackageState state = PackageState.Present, string? name = null)"
                ], RequiresQualifiedName: true)
        ]),
        new("docker", "Gantry.Modules.Docker", "Gantry.Modules.Docker", Targets, "Docker Compose stack reconciliation.",
        [
            new("EnsureComposeStack", "ComposeStackExtensions", "Reconciles a Docker Compose project from one or more files.",
                "Reconciles Compose state. Pull policy and changed recreation triggers affect repeated applies.",
                "Plan inspects Compose configuration and current engine state. Apply performs pulls and stack changes.",
                ["scope.EnsureComposeStack(\"/opt/app/compose.yaml\", projectName: \"app\");"],
                [
                    "ValueRef<ChangeResult> EnsureComposeStack(this StepBuilder s, string composeFile, ComposeStackState state = ComposeStackState.Running, string? workingDirectory = null, string? projectName = null, string? envFile = null, IEnumerable<string>? profiles = null, ComposePullPolicy pull = ComposePullPolicy.Missing, bool removeOrphans = false, bool wait = false, TimeSpan? waitTimeout = null, bool removeVolumes = false, IEnumerable<ValueRef<ChangeResult>>? recreateOnChange = null, string? name = null)",
                    "ValueRef<ChangeResult> EnsureComposeStack(this StepBuilder s, IEnumerable<string> composeFiles, ComposeStackState state = ComposeStackState.Running, string? workingDirectory = null, string? projectName = null, string? envFile = null, IEnumerable<string>? profiles = null, ComposePullPolicy pull = ComposePullPolicy.Missing, bool removeOrphans = false, bool wait = false, TimeSpan? waitTimeout = null, bool removeVolumes = false, IEnumerable<ValueRef<ChangeResult>>? recreateOnChange = null, string? name = null)"
                ])
        ]),
        new("linux", "Gantry.Modules.Linux", "Gantry.Modules.Linux", Linux, "Linux accounts, managed configuration, and systemd timers.",
        [
            new("EnsureLinuxGroup", "LinuxAccountExtensions", "Ensures a local group exists, optionally with an exact GID, or is absent.",
                "Only drift in presence and managed group attributes triggers a mutation.", ReconcileProbe,
                ["scope.EnsureLinuxGroup(\"reporting\");"],
                ["ValueRef<ChangeResult> EnsureLinuxGroup(this StepBuilder builder, string group, LinuxResourceState state = LinuxResourceState.Present, int? gid = null, bool system = false, string? name = null)"]),
            new("EnsureLinuxGroupMember", "LinuxGroupMembershipExtensions", "Adds or removes one local user in an existing local group. Changes require sufficient privileges and gpasswd from shadow-utils.",
                "Matching membership produces no change. A primary group satisfies Present and cannot be removed by this operation.", ReconcileProbe,
                ["scope.EnsureLinuxGroupMember(\"reporting\", \"reporter\");"],
                ["ValueRef<ChangeResult> EnsureLinuxGroupMember(this StepBuilder builder, string group, string member, LinuxResourceState state = LinuxResourceState.Present, string? name = null)"]),
            new("EnsureLinuxUser", "LinuxAccountExtensions", "Ensures a local user exists with managed attributes, or is absent.",
                "Only drift in presence and managed account attributes triggers a mutation. Home creation applies on account creation.", ReconcileProbe,
                ["scope.EnsureLinuxUser(\"reporter\", primaryGroup: \"reporting\", home: \"/home/reporter\", createHome: true);"],
                [
                    "ValueRef<ChangeResult> EnsureLinuxUser(this StepBuilder builder, string user, LinuxResourceState state, int? uid, string? primaryGroup, IEnumerable<string>? groups, string? home, string? shell, string? comment, bool system, string? name)",
                    "ValueRef<ChangeResult> EnsureLinuxUser(this StepBuilder builder, string user, LinuxResourceState state = LinuxResourceState.Present, int? uid = null, string? primaryGroup = null, IEnumerable<string>? groups = null, string? home = null, string? shell = null, string? comment = null, bool system = false, string? name = null, bool? createHome = null)"
                ]),
            new("EnsureAuthorizedKeys", "LinuxConfigurationExtensions", "Manages an SSH authorized_keys file in an explicit home directory.",
                "Exclusive mode reconciles the whole file. Additive mode preserves existing entries and adds missing keys.",
                "Plan checks the file and managed access. Additive mode reads the existing entries to merge keys.",
                ["scope.EnsureAuthorizedKeys(\"reporter\", \"reporting\", \"/home/reporter\", [publicKey], exclusive: false);"],
                [
                    "ValueRef<ChangeResult> EnsureAuthorizedKeys(this StepBuilder builder, string user, string group, string homePath, IEnumerable<string>? keys, LinuxResourceState state, string? name)",
                    "ValueRef<ChangeResult> EnsureAuthorizedKeys(this StepBuilder builder, string user, string group, string homePath, IEnumerable<string>? keys = null, LinuxResourceState state = LinuxResourceState.Present, string? name = null, bool exclusive = true)"
                ]),
            new("EnsureSudoersRule", "LinuxConfigurationExtensions", "Manages a dedicated sudoers drop-in and uses visudo to validate updates.",
                "Matching content and access produce no change.", "Plan compares the drop-in. Apply validates a changed file before publishing it.",
                ["scope.EnsureSudoersRule(\"old-reporting\", state: LinuxResourceState.Absent);"],
                ["ValueRef<ChangeResult> EnsureSudoersRule(this StepBuilder builder, string id, string? rule = null, LinuxResourceState state = LinuxResourceState.Present, string? name = null)"]),
            new("EnsureCronJob", "LinuxConfigurationExtensions", "Manages a system cron entry in a dedicated /etc/cron.d file.",
                "Matching file content and access produce no change.", "Plan compares the managed file or checks its presence for removal.",
                ["scope.EnsureCronJob(\"report_check\", \"15 3 * * *\", \"reporter\", \"/usr/bin/true\");"],
                ["ValueRef<ChangeResult> EnsureCronJob(this StepBuilder builder, string id, string? schedule = null, string? user = null, string? command = null, LinuxResourceState state = LinuxResourceState.Present, string? name = null)"]),
            new("EnsureSystemdTimer", "SystemdTimerExtensions", "Manages a paired systemd service and timer and the timer's installation links.",
                "Reconciles unit files and timer activation. Changed unit files can trigger a systemd reload.",
                "Plan checks current unit state and defers actions that depend on pending file changes.",
                ["scope.EnsureSystemdTimer(\"report_check\", \"/usr/bin/true\", \"daily\");"],
                [
                    "ValueRef<ChangeResult> EnsureSystemdTimer(this StepBuilder builder, string id, string? execStart = null, string? onCalendar = null, LinuxResourceState state = LinuxResourceState.Present, bool persistent = true, string? name = null)",
                    "ValueRef<ChangeResult> EnsureSystemdTimer(this StepBuilder builder, string id, (string ServiceContent, string TimerContent) units, string? name = null)"
                ])
        ]),
        new("windows", "Gantry.Modules.Windows", "Gantry.Modules.Windows", Windows, "Windows installers, WinGet packages, features, registry, scheduled tasks, accounts, firewall, certificates, and reboot detection.",
        [
            new("EnsurePackage", "WindowsInstallerExtensions", "Installs a machine-wide MSI or EXE using a registry detection key.",
                "An existing detection key satisfies the desired state. The key indicates presence.",
                "Plan queries both machine-wide registry views. Apply runs the installer when the detection key is missing.",
                ["scope.EnsurePackage(new WindowsInstaller(@\"C:\\Installers\\example.msi\") { ProductCode = productCode });"],
                ["ValueRef<ChangeResult> EnsurePackage(this StepBuilder s, WindowsInstaller installer, string? name = null)"]),
            new("EnsureWinGetPackage", "WinGetPackageExtensions", "Reconciles one Windows package by its exact WinGet ID. Present accepts an optional exact version.",
                "Present installs a missing package, Absent removes an installed package, and Latest installs or upgrades. An exact version requires a fresh install or a supported upgrade if the installed version differs.",
                "Plan probes with WinGet under the target session account. Requires a usable winget.exe and a prepared source.",
                ["scope.EnsureWinGetPackage(\"7zip.7zip\", WinGetPackageState.Latest);"],
                ["ValueRef<ChangeResult> EnsureWinGetPackage(this StepBuilder builder, string package, WinGetPackageState state = WinGetPackageState.Present, string? version = null, string? name = null)"]),
            new("EnsureWinGetPackages", "WinGetPackageExtensions", "Reconciles a list of Windows packages by exact WinGet IDs in one operation per target.",
                "Present installs missing packages, Absent removes installed packages, and Latest installs or upgrades.",
                "Plan probes with WinGet under the target session account. Requires a usable winget.exe and a prepared source.",
                ["scope.EnsureWinGetPackages([\"7zip.7zip\", \"Git.Git\"]);"],
                ["ValueRef<ChangeResult> EnsureWinGetPackages(this StepBuilder builder, IEnumerable<string> packages, WinGetPackageState state = WinGetPackageState.Present, string? name = null)"]),
            new("ReadWindowsRebootRequired", "WindowsRebootExtensions", "Reads Windows servicing and update reboot markers and returns a change trigger.", ReadOnly, ReadProbe,
                ["var pending = scope.ReadWindowsRebootRequired();", "scope.Reboot(ifChanged: [pending]);"],
                ["ValueRef<ChangeResult> ReadWindowsRebootRequired(this StepBuilder builder, string? name = null)"]),
            new("EnsureWindowsFeature", "WindowsFeatureExtensions", "Reconciles a Windows feature using Server Manager or DISM.",
                "An installed or removed feature in the requested state produces no change.",
                "Plan queries the selected Windows feature API. Apply changes the feature and reports whether a reboot is required.",
                ["scope.EnsureWindowsFeature(new WindowsFeature(\"Web-Server\"));"],
                ["ValueRef<ChangeResult> EnsureWindowsFeature(this StepBuilder s, WindowsFeature feature, string? name = null)"]),
            new("EnsureRegistryValue", "WindowsRegistryExtensions", "Reconciles a typed Windows registry value in an explicit 32-bit or 64-bit view.",
                "A matching value kind and data (or absence) produces no change.", ReconcileProbe,
                ["scope.EnsureRegistryValue(new WindowsRegistryValue(WindowsRegistryHive.LocalMachine, WindowsRegistryView.Registry64, @\"SOFTWARE\\Example\", \"Enabled\", WindowsRegistryValueKind.DWord, 1));"],
                ["ValueRef<ChangeResult> EnsureRegistryValue(this StepBuilder s, WindowsRegistryValue spec, string? name = null)"]),
            new("EnsureScheduledTask", "WindowsScheduledTaskExtensions", "Reconciles a Windows Task Scheduler task with structured triggers and actions.",
                "Matching principal, action, trigger, and settings produce no change.", ReconcileProbe,
                ["scope.EnsureScheduledTask(new WindowsScheduledTask(\"ExampleJob\") { Executable = @\"C:\\Tools\\job.exe\", Trigger = new WindowsScheduledTaskTrigger(WindowsScheduledTaskTriggerKind.AtStartup) });"],
                ["ValueRef<ChangeResult> EnsureScheduledTask(this StepBuilder s, WindowsScheduledTask task, string? name = null)"]),
            new("EnsureWindowsLocalUser", "WindowsAccountExtensions", "Reconciles a local Windows user account's presence and managed attributes.",
                "Only drift in presence and managed account attributes triggers a mutation. Password management is separate.", ReconcileProbe,
                ["scope.EnsureWindowsLocalUser(new WindowsLocalUser(\"svc_app\") { Description = \"Application account\" });"],
                ["ValueRef<ChangeResult> EnsureWindowsLocalUser(this StepBuilder s, WindowsLocalUser user, string? name = null)"]),
            new("EnsureWindowsLocalGroupMember", "WindowsAccountExtensions", "Ensures a local or domain principal is present in or absent from a local Windows group.",
                "Matching group membership produces no change.", ReconcileProbe,
                ["scope.EnsureWindowsLocalGroupMember(\"Performance Monitor Users\", @\"CONTOSO\\svc_app\");"],
                ["ValueRef<ChangeResult> EnsureWindowsLocalGroupMember(this StepBuilder s, string group, string member, WindowsResourceState state = WindowsResourceState.Present, string? name = null)"]),
            new("EnsureWindowsUserRight", "WindowsAccountExtensions", "Reconciles an LSA user right assignment using secedit.",
                "Matching user right assignment produces no change.", ReconcileProbe,
                ["scope.EnsureWindowsUserRight(\"SeServiceLogonRight\", @\"CONTOSO\\svc_app\");"],
                ["ValueRef<ChangeResult> EnsureWindowsUserRight(this StepBuilder s, string right, string principal, WindowsResourceState state = WindowsResourceState.Present, string? name = null)"]),
            new("EnsureWindowsFirewallRule", "WindowsFirewallExtensions", "Reconciles one explicitly named Windows Firewall rule with broad inbound-block lockout guards.",
                "Matching rule properties, ports, addresses, and profiles produce no change.", ReconcileProbe,
                ["scope.EnsureWindowsFirewallRule(new WindowsFirewallRule(\"Allow HTTPS\") { LocalPorts = [\"443\"] });"],
                ["ValueRef<ChangeResult> EnsureWindowsFirewallRule(this StepBuilder s, WindowsFirewallRule rule, string? name = null)"]),
            new("EnsureWindowsCertificate", "WindowsCertificateExtensions", "Reconciles a certificate in a Windows certificate store by SHA-1 thumbprint.",
                "An existing certificate with the expected thumbprint in the target store produces no change.", ReconcileProbe,
                ["scope.EnsureWindowsCertificate(new WindowsCertificate(\"0123456789ABCDEF0123456789ABCDEF01234567\") { SourcePath = @\"C:\\Certs\\app.cer\" });"],
                ["ValueRef<ChangeResult> EnsureWindowsCertificate(this StepBuilder s, WindowsCertificate certificate, string? name = null)"])
        ]),
        new("azureKeyVault", "Gantry.Secrets.AzureKeyVault", "Gantry.Secrets.AzureKeyVault", Controller, "Azure Key Vault secret provider integration.",
        [
            new("AddAzureKeyVaultSecretProvider", "AzureKeyVaultHostExtensions", "Registers the azureKeyVault secret provider kind on a custom Gantry host.",
                "Registration configures the host. The provider reads secrets from Azure Key Vault on demand.",
                "Plan contacts the provider only if it resolves a secret from that provider. --skip-secrets defers secret resolution.",
                ["builder.AddAzureKeyVaultSecretProvider();"],
                ["GantryHostBuilder AddAzureKeyVaultSecretProvider(this GantryHostBuilder builder)"])
        ]),
        new("cyberark", "Gantry.Secrets.CyberArk", "Gantry.Secrets.CyberArk", Controller, "CyberArk Central Credential Provider integration.",
        [
            new("AddCyberArkSecretProvider", "CyberArkHostExtensions", "Registers the cyberark secret provider kind on a custom Gantry host.",
                "Registration configures the host. The provider reads credentials from CyberArk on demand.",
                "Plan contacts the provider only if it resolves a secret from that provider. --skip-secrets defers secret resolution.",
                ["builder.AddCyberArkSecretProvider();"],
                ["GantryHostBuilder AddCyberArkSecretProvider(this GantryHostBuilder builder)"])
        ]),
        new("infisical", "Gantry.Secrets.Infisical", "Gantry.Secrets.Infisical", Controller, "Infisical secret provider integration.",
        [
            new("AddInfisicalSecretProvider", "InfisicalHostExtensions", "Registers the infisical secret provider kind on a custom Gantry host.",
                "Registration configures the host. The provider reads secrets from Infisical on demand.",
                "Plan contacts the provider only if it resolves a secret from that provider. --skip-secrets defers secret resolution.",
                ["builder.AddInfisicalSecretProvider();"],
                ["GantryHostBuilder AddInfisicalSecretProvider(this GantryHostBuilder builder)"])
        ]),
        new("openbao", "Gantry.Secrets.OpenBao", "Gantry.Secrets.OpenBao", Controller, "OpenBao secret provider integration.",
        [
            new("AddOpenBaoSecretProvider", "OpenBaoHostExtensions", "Registers the openbao secret provider kind on a custom Gantry host.",
                "Registration configures the host. The provider reads secrets from OpenBao on demand.",
                "Plan contacts the provider only if it resolves a secret from that provider. --skip-secrets defers secret resolution.",
                ["builder.AddOpenBaoSecretProvider();"],
                ["GantryHostBuilder AddOpenBaoSecretProvider(this GantryHostBuilder builder)"])
        ]),
        new("passbolt", "Gantry.Secrets.Passbolt", "Gantry.Secrets.Passbolt", Controller, "Passbolt secret provider integration.",
        [
            new("AddPassboltSecretProvider", "PassboltHostExtensions", "Registers the passbolt secret provider kind on a custom Gantry host.",
                "Registration configures the host. The provider reads secrets from Passbolt on demand.",
                "Plan contacts the provider only if it resolves a secret from that provider. --skip-secrets defers secret resolution.",
                ["builder.AddPassboltSecretProvider();"],
                ["GantryHostBuilder AddPassboltSecretProvider(this GantryHostBuilder builder)"])
        ])
    ];

    public static IEnumerable<(DiscoveryModule Module, DiscoveryOperation Operation)> FindOperations(string name)
    {
        foreach (var module in Modules)
        {
            foreach (var operation in module.Operations)
            {
                var method = operation.Name[(operation.Name.LastIndexOf('.') + 1)..];
                if ((!operation.RequiresQualifiedName && (Matches(operation.Name) || Matches(method))) ||
                    Matches($"{module.Id}.{operation.Name}") ||
                    Matches($"{module.Namespace}.{operation.Name}") || Matches($"{operation.DeclaringType}.{method}") ||
                    Matches($"{module.Namespace}.{operation.DeclaringType}.{method}"))
                    yield return (module, operation);
            }
        }

        bool Matches(string candidate) => name.Equals(candidate, StringComparison.OrdinalIgnoreCase);
    }
}

internal sealed record DiscoveryModule(string Id, string Package, string Namespace, string[] Platforms,
    string Summary, DiscoveryOperation[] Operations)
{
    public string? InstallCommand => Id == "core" ? null : $"gantry add package {Package}";

    public string LookupName(DiscoveryOperation operation) =>
        operation.RequiresQualifiedName ? $"{Id}.{operation.Name}" : operation.Name;
}

internal sealed record DiscoveryOperation(string Name, string DeclaringType, string Summary, string Idempotency,
    string Plan, string[] Examples, string[] Signatures, string[]? Platforms = null, bool RequiresQualifiedName = false);
