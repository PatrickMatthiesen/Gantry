using System.Diagnostics;
using System.Security.Cryptography;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Transport.Ssh;

namespace Gantry.Engine;

internal sealed partial class PipelineRun
{
    private async Task Leaf(IrNode node, HostContext host, string[] path)
    {
        var started = Stopwatch.GetTimestamp();
        Report(ExecutionEventKind.StepStarted, path, host.Id);
        try
        {
            var result = await Operation(node, host).ConfigureAwait(false);
            if (Planning)
            {
                MarkMutation(node, host, result.Disposition != PlanDisposition.NoChange);
                RecordPlan(host, path, result.Disposition, result.Summary, Stopwatch.GetElapsedTime(started));
            }
            else
            {
                RecordApply(host.Id, path, result.Disposition == PlanDisposition.Change ? StepOutcome.Changed : StepOutcome.Unchanged,
                    Stopwatch.GetElapsedTime(started));
            }
        }
        catch (DeferredValueException) when (Planning)
        {
            if (OutputOf(node) is { } output)
                host.Defer(output);
            MarkMutation(node, host);
            RecordPlan(host, path, PlanDisposition.Deferred, "Pending a prior operation.", Stopwatch.GetElapsedTime(started));
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimedStepFailure(exception, Stopwatch.GetElapsedTime(started));
        }
    }

    private async Task<OperationResult> Operation(IrNode node, HostContext host)
    {
        switch (node)
        {
            case AssertNode assertion:
                if (!assertion.Condition.Resolve(host))
                    throw new StepException("ASSERTION_FAILED", "The assertion evaluated to false.");
                return OperationResult.NoChange;
            case ComputeNode compute:
                RequireValues(host, compute.Dependencies);
                host.Set(compute.Output, compute.Evaluate(host));
                return OperationResult.NoChange;
            case ReadFileNode read:
                var path = read.Path.Select(host.Os);
                var content = await host.Session.ReadFileAsync(path, cancellationToken).ConfigureAwait(false);
                if (Planning && (host.Plan.Files.Contains(path) || host.Plan.StoppedService || host.Plan.UnknownEffects))
                    throw new DeferredValueException();
                host.Set(read.Output, content);
                return OperationResult.NoChange;
            case ReadServiceNode read:
                var service = read.Service.Select(host.Os);
                var state = await ReadService(host, service).ConfigureAwait(false);
                if (Planning && (host.Plan.Services.Contains(service.Name) || host.Plan.UnknownEffects))
                    throw new DeferredValueException();
                host.Set(read.Output, state);
                return OperationResult.NoChange;
            case ReadExecNode read:
                if (Planning && host.Shell.DeferredCommand)
                    throw new DeferredValueException();
                var command = await host.Session.ExecuteAsync(read.Command.Select(host.Os), cancellationToken).ConfigureAwait(false);
                if (Planning && (host.Plan.UnknownEffects || host.Plan.StoppedService || host.Plan.Files.Count > 0 ||
                    host.Plan.Services.Count > 0))
                    throw new DeferredValueException();
                host.Set(read.Output, command);
                return OperationResult.NoChange;
            case WriteFileNode write:
                return await FileOperation(host, write.Output, write.Path.Select(host.Os), write.Access?.Select(host.Os),
                    _ => write.Content.Resolve(host), transform: false).ConfigureAwait(false);
            case TransformFileNode transform:
                RequireValues(host, transform.Dependencies);
                return await FileOperation(host, transform.Output, transform.Path.Select(host.Os), transform.Access?.Select(host.Os),
                    current => transform.Transform(current, host), transform: true).ConfigureAwait(false);
            case WriteSecretFileNode write:
                return await SecretFile(host, write).ConfigureAwait(false);
            case ServiceEnsureNode ensure:
                return await EnsureService(host, ensure).ConfigureAwait(false);
            case ServiceActionNode action:
                return await ChangeService(host, action.Service.Select(host.Os), action.Action, action.Output)
                    .ConfigureAwait(false);
            case ArtifactInstallNode install:
                return await InstallArtifact(host, install.Artifact.Select(host.Os), install.Output).ConfigureAwait(false);
            case ExecWriteNode exec:
                if (Planning)
                {
                    host.Defer(exec.Output);
                    return new OperationResult(PlanDisposition.Deferred, "Pending command execution. The engine makes one attempt and checks the exit code.");
                }
                var result = await RunCommand(host, exec.Command.Select(host.Os), "EXEC_WRITE_FAILED",
                    "The write command returned a nonzero exit code.", inActiveShell: true).ConfigureAwait(false);
                host.Set(exec.Output, result);
                return OperationResult.Change;
            default:
                throw new InvalidOperationException("An unsupported node reached execution.");
        }
    }

    private static void RequireValues(HostContext host, IEnumerable<ValueRef> references)
    {
        if (references.Any(host.IsDeferred))
            throw new DeferredValueException();
    }

    private async Task<OperationResult> FileOperation(HostContext host, ValueRef<ChangeResult> output, string path,
        FileAccessSpec? access, Func<ReadOnlyMemory<byte>?, ReadOnlyMemory<byte>> getDesired, bool transform)
    {
        var current = await host.Session.ReadFileAsync(path, cancellationToken).ConfigureAwait(false);
        var desired = getDesired(current);
        var sameContent = SameFile(current, desired);
        var sameAccess = access is null || await AccessMatches(host, path, access, current.HasValue).ConfigureAwait(false);
        var changed = !sameContent || !sameAccess;
        if (Planning)
        {
            host.Defer(output);
            if (IsProvisional(host, path))
                return new OperationResult(PlanDisposition.Deferred, changed
                    ? "Provisional file change. A prior operation can change the file."
                    : "Provisional file comparison. A prior operation can change the file.");

            return new OperationResult(changed ? PlanDisposition.Change : PlanDisposition.NoChange, !sameContent
                ? $"File content changes from {current?.Length ?? 0} to {desired.Length} bytes."
                : !sameAccess ? "File permissions change." : null);
        }

        if (changed)
            await ReplaceFile(host, path, desired, access, secret: false, verifyCurrent: transform, current).ConfigureAwait(false);
        return SetChange(host, output, changed);
    }

    private async Task<OperationResult> SecretFile(HostContext host, WriteSecretFileNode node)
    {
        if (Planning && skipSecrets)
        {
            host.Defer(node.Output);
            return new OperationResult(PlanDisposition.Deferred, "Unknown. Secret resolution was skipped.");
        }
        var secret = node.Secret.Resolve(host);
        if (secret is null || !PipelineChecker.ValidSecretSyntax(secret) ||
            !request.Environment.SecretProviders.Any(provider => provider.Id == secret.Provider))
        {
            throw new StepException("SECRET_REFERENCE", "The runtime value does not identify a configured secret.");
        }

        var path = node.Path.Select(host.Os);
        var access = node.Access.Select(host.Os);
        var current = await host.Session.ReadFileAsync(path, cancellationToken).ConfigureAwait(false);
        var accessMatches = await AccessMatches(host, path, access, current.HasValue).ConfigureAwait(false);
        var lease = await secrets.ResolveAsync(secret, cancellationToken).ConfigureAwait(false);
        _activeSecrets.Enqueue((lease, _redactor.Register(lease)));
        var changed = !current.HasValue || !_drift.Matches(lease, current.Value.Span) || !accessMatches;
        if (Planning)
        {
            host.Defer(node.Output);
            return IsProvisional(host, path)
                ? new OperationResult(PlanDisposition.Deferred, "Provisional secret file comparison.")
                : new OperationResult(changed ? PlanDisposition.Change : PlanDisposition.NoChange,
                    changed ? "Secret file or its permissions need updating." : null);
        }

        if (changed)
            await ReplaceFile(host, path, lease.Bytes, access, secret: true).ConfigureAwait(false);
        return SetChange(host, node.Output, changed);
    }

    private async Task ReplaceFile(HostContext host, string path, ReadOnlyMemory<byte> desired, FileAccessSpec? access,
        bool secret, bool verifyCurrent = false, ReadOnlyMemory<byte>? current = null)
    {
        var stage = StagePath(path);
        var moved = false;
        try
        {
            if (secret)
            {
                await host.Session.WriteFileAsync(stage, ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false);
                if (host.Os == TargetOs.Linux)
                    await host.Session.ChmodAsync(stage, UnixFileMode.UserRead | UnixFileMode.UserWrite, cancellationToken)
                        .ConfigureAwait(false);
                else
                    await RunCommand(host, TargetCommands.RestrictNtfs(stage), "FILE_ACCESS", "Could not restrict the staged file.")
                        .ConfigureAwait(false);
            }
            await host.Session.WriteFileAsync(stage, desired, cancellationToken).ConfigureAwait(false);
            if (access is not null)
                await ApplyAccess(host, stage, access).ConfigureAwait(false);
            else if (host.Os == TargetOs.Linux &&
                await host.Session.StatAsync(path, cancellationToken).ConfigureAwait(false) is { Mode: { } mode })
                await host.Session.ChmodAsync(stage, mode, cancellationToken).ConfigureAwait(false);

            if (verifyCurrent)
            {
                var latest = await host.Session.ReadFileAsync(path, cancellationToken).ConfigureAwait(false);
                if (current.HasValue != latest.HasValue || current.HasValue && !SameFile(latest, current.Value))
                    throw new StepException("FILE_CHANGED", "The target file changed while the transform was staged.");
            }

            await host.ControlSession.AtomicReplaceAsync(stage, path, cancellationToken).ConfigureAwait(false);
            moved = true;
        }
        finally
        {
            if (!moved)
                await RemoveStage(host, stage).ConfigureAwait(false);
        }
    }

    private async Task RemoveStage(HostContext host, string stage)
    {
        try
        {
            await host.Session.DeleteFileAsync(stage, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            throw new StepException("STAGE_CLEANUP", "Could not clean up the staged file after a failed operation.");
        }
    }

    private async Task<bool> AccessMatches(HostContext host, string path, FileAccessSpec access, bool exists)
    {
        if (!exists)
            return false;
        switch (access)
        {
            case PosixFileAccess posix:
                var stat = await host.Session.StatAsync(path, cancellationToken).ConfigureAwait(false);
                if (stat?.Mode != posix.Mode)
                    return false;
                if (posix.Owner is null && posix.Group is null)
                    return true;
                var identity = await RunCommand(host, TargetCommands.PosixIdentity(path), "FILE_ACCESS",
                    "Could not read file ownership.").ConfigureAwait(false);
                var lines = TableLines(identity.StandardOutput);
                return lines.Length == 2 && (posix.Owner is null || posix.Owner == lines[0]) &&
                    (posix.Group is null || posix.Group == lines[1]);
            case NtfsFileAccess ntfs:
                var result = await RunCommand(host, TargetCommands.CheckNtfs(path, ntfs), "FILE_ACCESS",
                    "Could not read file permissions.").ConfigureAwait(false);
                return result.StandardOutput.Trim() == "1";
            default:
                throw new InvalidOperationException("Unknown file access specification.");
        }
    }

    private async Task ApplyAccess(HostContext host, string path, FileAccessSpec access)
    {
        switch (access)
        {
            case PosixFileAccess posix:
                if (posix.Owner is not null || posix.Group is not null)
                    await RunCommand(host, TargetCommands.SetPosixIdentity(path, posix), "FILE_ACCESS",
                        "Could not set file ownership.").ConfigureAwait(false);
                await host.Session.ChmodAsync(path, posix.Mode, cancellationToken).ConfigureAwait(false);
                break;
            case NtfsFileAccess ntfs:
                await RunCommand(host, TargetCommands.SetNtfs(path, ntfs), "FILE_ACCESS",
                    "Could not set file permissions.").ConfigureAwait(false);
                break;
        }
    }

    private async Task<ServiceState> ReadService(HostContext host, ServiceSpec service)
    {
        var result = await RunCommand(host, TargetCommands.ReadService(service), "SERVICE_QUERY",
            "Could not read the service state.").ConfigureAwait(false);
        return service is SystemdServiceSpec
            ? LinuxOsCommands.ParseServiceState(result.StandardOutput)
            : WindowsOsCommands.ParseServiceState(result.StandardOutput);
    }

    private async Task<OperationResult> EnsureService(HostContext host, ServiceEnsureNode node)
    {
        var service = node.Service.Select(host.Os);
        var state = await ReadService(host, service).ConfigureAwait(false);
        RequireValues(host, node.RestartOnChange);
        if (Planning && (host.Plan.Services.Contains(service.Name) || host.Plan.UnknownEffects))
            throw new DeferredValueException();
        ValidateServiceState(state);
        var action = node.DesiredState switch
        {
            ServiceState.Stopped when state != ServiceState.Stopped => ServiceAction.Stop,
            ServiceState.Running when state != ServiceState.Running => ServiceAction.Start,
            ServiceState.Running when node.RestartOnChange.Any(value => host.Read(value).Changed) => ServiceAction.Restart,
            _ => (ServiceAction?)null
        };
        return await PerformServiceAction(host, service, action, node.Output).ConfigureAwait(false);
    }

    private async Task<OperationResult> ChangeService(HostContext host, ServiceSpec service, ServiceAction action,
        ValueRef<ChangeResult> output)
    {
        if (!Planning && action == ServiceAction.RestoreIfStoppedByRun && !host.Stopped.Contains(service.Name))
            return SetChange(host, output, false);

        var state = await ReadService(host, service).ConfigureAwait(false);
        if (Planning && (host.Plan.Services.Contains(service.Name) || host.Plan.UnknownEffects))
            throw new DeferredValueException();
        if (action == ServiceAction.RestoreIfStoppedByRun)
        {
            if (Planning)
                return SetChange(host, output, false);
            action = ServiceAction.Start;
        }
        ValidateServiceState(state);
        var work = action == ServiceAction.Start && state == ServiceState.Running ||
            action == ServiceAction.Stop && state == ServiceState.Stopped ? (ServiceAction?)null : action;
        if (!Planning && work is null && action == ServiceAction.Start)
            host.Stopped.Remove(service.Name);

        return await PerformServiceAction(host, service, work, output).ConfigureAwait(false);
    }

    private async Task<OperationResult> PerformServiceAction(HostContext host, ServiceSpec service,
        ServiceAction? action, ValueRef<ChangeResult> output)
    {
        if (!Planning && action.HasValue)
        {
            var stopping = action.Value == ServiceAction.Stop;
            try
            {
                await RunCommand(host, TargetCommands.ChangeService(service, action.Value), "SERVICE_ACTION",
                    "The service action failed.").ConfigureAwait(false);
            }
            catch (Exception) when (stopping && !cancellationToken.IsCancellationRequested)
            {
                await CheckFailedStop(host, service).ConfigureAwait(false);
                throw;
            }
            if (stopping)
                host.Stopped.Add(service.Name);
            var state = await ReadService(host, service).ConfigureAwait(false);
            if (state != (stopping ? ServiceState.Stopped : ServiceState.Running))
                throw new StepException("SERVICE_VERIFY", "The service did not reach its expected state.");
            if (!stopping)
                host.Stopped.Remove(service.Name);
        }
        return SetChange(host, output, action.HasValue);
    }

    private async Task CheckFailedStop(HostContext host, ServiceSpec service)
    {
        try
        {
            // A service may stop before its command reports a shutdown error.
            if (await ReadService(host, service).ConfigureAwait(false) == ServiceState.Stopped)
                host.Stopped.Add(service.Name);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Keep the original action error when the target cannot report its state.
        }
    }

    private static void ValidateServiceState(ServiceState state)
    {
        if (state is ServiceState.Missing or ServiceState.Unknown)
            throw new StepException("SERVICE_STATE", "The service is missing or its state could not be determined.");
    }

    private async Task<CommandResult> RunCommand(HostContext host, ShellCommand command, string code, string message,
        CancellationToken? token = null, bool inActiveShell = false)
    {
        var session = inActiveShell ? host.Session : host.ControlSession;
        var result = await session.ExecuteAsync(command, token ?? cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new StepException(code, message);
        return result;
    }

    private OperationResult SetChange(HostContext host, ValueRef<ChangeResult> output, bool changed)
    {
        if (Planning)
            host.Defer(output);
        else
            host.Set(output, new ChangeResult(changed));
        return changed ? OperationResult.Change : OperationResult.NoChange;
    }

    private static void MarkMutation(IrNode node, HostContext host, bool potentiallyChanged = true)
    {
        switch (node)
        {
            case WriteFileNode write:
                MarkFile(write.Path.Select(host.Os));
                break;
            case TransformFileNode transform:
                MarkFile(transform.Path.Select(host.Os));
                break;
            case WriteSecretFileNode secret:
                MarkFile(secret.Path.Select(host.Os));
                break;
            case ArtifactInstallNode artifact:
                var spec = artifact.Artifact.Select(host.Os);
                MarkFile(spec.Destination);
                host.Plan.UnknownEffects |= spec.Extract && potentiallyChanged;
                break;
            case ServiceActionNode action:
                MarkService(action.Service.Select(host.Os), action.Action is ServiceAction.Stop or ServiceAction.Restart);
                break;
            case ServiceEnsureNode ensure:
                MarkService(ensure.Service.Select(host.Os), ensure.DesiredState == ServiceState.Stopped ||
                    ensure.RestartOnChange.Count > 0);
                break;
            case ExecWriteNode:
                host.Plan.Mutations++;
                host.Plan.UnknownEffects = true;
                host.Shell.DeferredCommand = true;
                break;
        }

        void MarkFile(string path)
        {
            host.Plan.Mutations++;
            if (potentiallyChanged)
                host.Plan.Files.Add(path);
        }

        void MarkService(ServiceSpec service, bool stops)
        {
            host.Plan.Mutations++;
            if (potentiallyChanged)
            {
                host.Plan.Services.Add(service.Name);
                host.Plan.StoppedService |= stops;
            }
        }
    }

    private static bool IsProvisional(HostContext host, string path) =>
        host.Plan.StoppedService || host.Plan.UnknownEffects || host.Plan.Files.Contains(path);

    private static string[] TableLines(string text) =>
        text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static bool SameFile(ReadOnlyMemory<byte>? current, ReadOnlyMemory<byte> desired) =>
        current is { } value && value.Length == desired.Length &&
        SHA256.HashData(value.Span).AsSpan().SequenceEqual(SHA256.HashData(desired.Span));

    private static string StagePath(string path) => $"{path}.gantry-{Guid.NewGuid():N}";

    private static ValueRef? OutputOf(IrNode node) => node switch
    {
        ComputeNode compute => compute.Output,
        ReadFileNode read => read.Output,
        ReadServiceNode read => read.Output,
        ReadExecNode read => read.Output,
        WriteFileNode write => write.Output,
        TransformFileNode transform => transform.Output,
        WriteSecretFileNode secret => secret.Output,
        ServiceEnsureNode ensure => ensure.Output,
        ServiceActionNode action => action.Output,
        ArtifactInstallNode artifact => artifact.Output,
        ExecWriteNode exec => exec.Output,
        _ => null
    };

    private void RecordApply(string target, string[] path, StepOutcome outcome, TimeSpan duration)
    {
        AppliedSteps.Enqueue(new AppliedStep(_redactor.Redact(target), RedactPath(path), outcome, duration));
        Report(ExecutionEventKind.StepCompleted, path, target, outcome, duration);
    }

    private readonly record struct OperationResult(PlanDisposition Disposition, string? Summary = null)
    {
        public static OperationResult Change => new(PlanDisposition.Change);
        public static OperationResult NoChange => new(PlanDisposition.NoChange);
    }
}
