using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Transport.Shared;

namespace Gantry.Engine;

internal sealed partial class PipelineRun
{
    private async Task Leaf(IrNode node, HostContext host, string[] path)
    {
        var started = Stopwatch.GetTimestamp();
        var reconcileKind = ReconcileKindOf(node);
        Report(ExecutionEventKind.StepStarted, path, host.Id,
            summary: !Planning && node is WaitUntilNode wait ? DescribeWait(wait) : null, reconcileKind: reconcileKind);
        try
        {
            var result = await Operation(node, host, path).ConfigureAwait(false);
            if (Planning)
            {
                RecordPlannedChange(node, host, result.Disposition);
                MarkMutation(node, host, result.Disposition != PlanDisposition.NoChange,
                    knownDirectory: node is EnsureDirectoryNode && result.Disposition == PlanDisposition.Change,
                    stopsService: result.StopsService);
                RecordPlan(host, path, result.Disposition, result.Summary, Stopwatch.GetElapsedTime(started), result.Diff,
                    reconcileKind: reconcileKind, reconcileDetails: PlanReconcileDetails(node, host));
            }
            else
            {
                RecordApply(host.Id, path, result.Disposition == PlanDisposition.Change ? StepOutcome.Changed : StepOutcome.Unchanged,
                    Stopwatch.GetElapsedTime(started), result.Summary, reconcileKind);
            }
        }
        catch (DeferredValueException) when (Planning)
        {
            if (OutputOf(node) is { } output)
                host.Defer(output);
            if (node is AssertNode)
                host.Plan.DeferredChecks++;
            RecordPlannedChange(node, host, PlanDisposition.Deferred);
            MarkMutation(node, host);
            RecordPlan(host, path, PlanDisposition.Deferred, "Pending a prior operation.",
                Stopwatch.GetElapsedTime(started),
                reconcileKind: reconcileKind, reconcileDetails: PlanReconcileDetails(node, host));
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimedStepFailure(exception, Stopwatch.GetElapsedTime(started), reconcileKind);
        }
    }

    private async Task<OperationResult> Operation(IrNode node, HostContext host, string[] stepPath, CancellationToken? probeToken = null)
    {
        switch (node)
        {
            case AssertNode assertion:
                if (!assertion.Condition.Resolve(host))
                    throw new StepException("ASSERTION_FAILED", "The assertion evaluated to false.");
                return OperationResult.NoChange;
            case ComputeNode compute:
                RequireValues(host, compute.Dependencies);
                host.Set(compute.Output, compute.Evaluate(new DependencyReader(host, compute.Dependencies)));
                return OperationResult.NoChange;
            case ReadHostFactsNode facts:
                return await ReadHostFacts(facts, host).ConfigureAwait(false);
            case ReadFileNode read:
                if (Planning && host.Plan.PendingReboot)
                    throw new DeferredValueException();
                var path = read.Path.Resolve(host.Os, host);
                if (Planning && IsProvisional(host, path))
                    throw new DeferredValueException();
                var content = await host.ControlSession.ReadFileAsync(path, probeToken ?? cancellationToken).ConfigureAwait(false);
                host.Set(read.Output, content);
                return OperationResult.NoChange;
            case ReadServiceNode read:
                if (Planning && host.Plan.PendingReboot)
                    throw new DeferredValueException();
                var service = read.Service.Resolve(host.Os, host);
                var state = await ReadService(host, service, probeToken).ConfigureAwait(false);
                if (Planning && (host.Plan.Services.Contains(PlanServiceKey(service)) || host.Plan.UnknownEffects))
                    throw new DeferredValueException();
                host.Set(read.Output, state);
                return OperationResult.NoChange;
            case ReadExecNode read:
                if (Planning && (host.Shell.DeferredCommand || host.Plan.PendingReboot))
                    throw new DeferredValueException();
                var readSpec = read.Command.Resolve(host.Os, host);
                var readHasSecrets = readSpec.SecretBindings is { Count: > 0 };
                if (Planning && readHasSecrets && skipSecrets)
                {
                    host.Defer(read.Output);
                    return new OperationResult(PlanDisposition.Deferred, "Unknown. Secret resolution was skipped.");
                }
                var command = await ExecuteCommandWithSecretsAsync(host, readSpec, inActiveShell: true, probeToken, stepPath)
                    .ConfigureAwait(false);
                var pending = Planning && (host.Plan.UnknownEffects || host.Plan.StoppedService ||
                    host.Plan.Files.Count > 0 || host.Plan.Services.Count > 0);
                var redacted = read.Redacted || readHasSecrets;
                var summary = redacted || _suppressSummaries ? null : SummarizeReadExec(command, pending);
                if (pending)
                {
                    host.Defer(read.Output);
                    return new OperationResult(PlanDisposition.Deferred, summary ?? "Pending a prior operation.", Redacted: redacted);
                }
                host.Set(read.Output, command);
                return new OperationResult(PlanDisposition.NoChange, summary, Redacted: redacted);
            case ReconcileNode reconcile:
                return await Reconcile(reconcile, reconcile.Output, host, stepPath).ConfigureAwait(false);
            case ReconcileByTargetNode byTarget:
                var variant = reconciles.Get(byTarget, host.Id) ?? throw new StepException("RECONCILE_VARIANT",
                    $"A reconcile variant was not selected for target '{host.Id}'.");
                return await Reconcile(variant, byTarget.Output, host, stepPath).ConfigureAwait(false);
            case WaitUntilNode wait:
                return await WaitUntil(wait, host, stepPath).ConfigureAwait(false);
            case WriteFileNode write:
                var desired = write.Content.Resolve(host);
                return await FileOperation(host, write.Output, write.Path.Resolve(host.Os, host), write.Access?.Resolve(host.Os, host),
                    transform: null, write.ValidateCommand, write.Backup, desired).ConfigureAwait(false);
            case TransformFileNode transform:
                RequireValues(host, transform.Dependencies);
                return await FileOperation(host, transform.Output, transform.Path.Resolve(host.Os, host), transform.Access?.Resolve(host.Os, host),
                    current => transform.Transform(current, new DependencyReader(host, transform.Dependencies)), transform.ValidateCommand, transform.Backup).ConfigureAwait(false);
            case DeleteFileNode delete:
                return await DeleteFile(host, delete).ConfigureAwait(false);
            case EnsureDirectoryNode directory:
                return await EnsureDirectory(host, directory).ConfigureAwait(false);
            case EnsureSymlinkNode symlink:
                return await EnsureSymlink(host, symlink).ConfigureAwait(false);
            case EnsureFileAccessNode access:
                return await EnsureFileAccess(host, access).ConfigureAwait(false);
            case WriteSecretFileNode write:
                return await SecretFile(host, write).ConfigureAwait(false);
            case ServiceEnsureNode ensure:
                return await EnsureService(host, ensure).ConfigureAwait(false);
            case ServiceActionNode action:
                if (action.Action == ServiceAction.Reload)
                    ValidateServiceReload(host);
                return await ChangeService(host, action.Service.Resolve(host.Os, host), action.Action, action.Output)
                    .ConfigureAwait(false);
            case RebootNode reboot:
                return await Reboot(host, reboot).ConfigureAwait(false);
            case ArtifactInstallNode install:
                return await InstallArtifact(host, install.Artifact.Resolve(host.Os, host), install.Output).ConfigureAwait(false);
            case ExecWriteNode exec:
                if (Planning)
                {
                    if (exec.Command.Reference is null || host.CanRead(exec.Command.Reference))
                    {
                        var execSpec = exec.Command.Resolve(host.Os, host);
                        if (execSpec.SecretBindings is { Count: > 0 })
                        {
                            if (skipSecrets)
                            {
                                host.Defer(exec.Output);
                                return new OperationResult(PlanDisposition.Deferred, "Unknown. Secret resolution was skipped.");
                            }
                            await ResolveSecretBindingsAsync(host, execSpec, cancellationToken).ConfigureAwait(false);
                        }
                    }
                    host.Defer(exec.Output);
                    return new OperationResult(PlanDisposition.Deferred, "Pending command execution. The engine makes one attempt and checks the exit code.");
                }
                var result = await RunCommand(host, exec.Command.Resolve(host.Os, host), "EXEC_WRITE_FAILED",
                    "The write command returned a nonzero exit code.", inActiveShell: true, path: stepPath).ConfigureAwait(false);
                host.Set(exec.Output, result);
                return OperationResult.Change;
            default:
                throw new InvalidOperationException("An unsupported node reached execution.");
        }
    }

    private async Task<OperationResult> Reconcile(ReconcileNode node, ValueRef<ChangeResult> output, HostContext host, string[] path)
    {
        // A probe can read arbitrary state. Unlike ReadExec, do not execute it if its result
        // could be provisional or if it depends on the shell state of a pending command.
        if (node.Dependencies.Any(reference => !host.CanRead(reference)))
        {
            if (Planning)
                throw new DeferredValueException();
            throw new StepException("RECONCILE_DEPENDENCY", "A declared reconcile dependency is unavailable.");
        }

        if (Planning && (host.Shell.DeferredCommand || host.Plan.PendingReboot ||
            host.Plan.UnknownEffects || host.Plan.StoppedService || host.Plan.Services.Count > 0 ||
            ReconcileFilesProvisional(host, node.ProbeScope)))
            throw new DeferredValueException();

        var probe = node.Probe.Resolve(host.Os, host);
        if (!PipelineChecker.ValidReconcileCommand(probe))
            throw new StepException("RECONCILE_PROBE", "The reconcile probe command is invalid.");
        var probeHasSecrets = probe.SecretBindings is { Count: > 0 };
        if (Planning && probeHasSecrets && skipSecrets)
        {
            host.Defer(output);
            return new OperationResult(PlanDisposition.Deferred, "Unknown. Secret resolution was skipped.");
        }
        var probeResult = await ExecuteCommandWithSecretsAsync(host, probe, inActiveShell: true, path: path).ConfigureAwait(false);
        var values = new DependencyReader(host, node.Dependencies, "RECONCILE_DEPENDENCY");
        var plan = node.Evaluate(probeResult, values);
        var suppressSummary = node.Redacted || probeHasSecrets || _suppressSummaries;
        var summary = suppressSummary || plan.Summary is null
            ? null : SummarizeDisplayText(plan.Summary, new StringBuilder());
        var change = new ChangeResult(plan.Changed);
        if (!Planning && change.Changed)
        {
            var apply = node.BuildApply(plan.State, values);
            if (!PipelineChecker.ValidReconcileCommand(apply))
                throw new StepException("RECONCILE_APPLY", "The reconcile apply command is invalid.");
            var applyHasSecrets = apply.SecretBindings is { Count: > 0 };
            if (applyHasSecrets)
                summary = null;
            var result = await ExecuteCommandWithSecretsAsync(host, apply, inActiveShell: true, path: path).ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                var message = "The reconcile apply command returned a nonzero exit code.";
                if (!suppressSummary && !applyHasSecrets)
                {
                    message += $" Exit code: {result.ExitCode}.";
                    if (ReconcileFailureHint(apply, result.ExitCode) is { } hint)
                        message += $" {hint}";
                }
                throw new StepException("RECONCILE_APPLY_FAILED", message);
            }
            if (node.Result is { } map)
                change = map(result) ?? throw new StepException("RECONCILE_RESULT",
                    "The reconcile result callback returned no change result.");
        }

        return SetChange(host, output, change) with { Summary = summary };
    }

    private static bool ReconcileFilesProvisional(HostContext host, ReconcileProbeScope? scope)
    {
        var plan = host.Plan;
        if (plan.Files.Count == 0 && plan.FileTrees.Count == 0 && plan.CreatedDirectories.Count == 0)
            return false;
        if (scope is null)
            return true;

        var windows = host.Os == TargetOs.Windows;
        var comparison = windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var comparer = windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        return scope.Files.Any(file => Affected(file, directory: false)) ||
            scope.Directories.Any(directory => Affected(directory, directory: true));

        bool Affected(string watched, bool directory)
        {
            watched = PlanPath(host, watched);
            return plan.Files.Any(path => Overlaps(path, watched, directory, changedTree: false)) ||
                plan.FileTrees.Any(path => Overlaps(path, watched, directory, changedTree: true)) ||
                plan.CreatedDirectories.Any(path => Overlaps(path, watched, directory, changedTree: true));
        }

        bool Overlaps(string changed, string watched, bool directory, bool changedTree)
        {
            // Parent traversal through a symlink can resolve outside the lexical path.
            if (Ambiguous(changed) || Ambiguous(watched))
                return true;
            if (Rooted(changed) == Rooted(watched))
            {
                // A drive-rooted Windows path can use the current drive without naming it.
                if (windows && changed.StartsWith('/') != watched.StartsWith('/'))
                {
                    if (changed.StartsWith('/'))
                        watched = watched[2..];
                    else
                        changed = changed[2..];
                }
                return changed.Equals(watched, comparison) || Below(watched, changed) ||
                    directory && Below(changed, watched);
            }

            // With an unknown current directory, an absolute tree can contain any relative path.
            // For an individual absolute entry, a path component must match to affect a relative path.
            if (Rooted(changed) ? changedTree || directory && watched == "." : directory)
                return true;
            return changed.Split('/').Intersect(watched.Split('/'), comparer).Any();
        }

        bool Rooted(string path) => path.StartsWith('/') || (windows && path.Length >= 3 && path[1..3] == ":/");
        bool Ambiguous(string path) => path.Split('/').Contains("..") ||
            (windows && path.Length >= 2 && path[1] == ':' && !Rooted(path));
        bool Below(string path, string ancestor) => ancestor == "." ||
            path.StartsWith(ancestor.TrimEnd('/') + "/", comparison);
    }

    private static string? ReconcileFailureHint(ShellCommand command, int exitCode)
    {
        const int maxLength = 240;
        if (command.ReconcileFailureHints is not { } hints || !hints.TryGetValue(exitCode, out var hint) ||
            hint is null || hint.Length > maxLength || string.IsNullOrWhiteSpace(hint))
            return null;

        foreach (var character in hint.EnumerateRunes())
        {
            if (character == Rune.ReplacementChar || Rune.GetUnicodeCategory(character) is
                UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                return null;
        }

        return hint;
    }

    private sealed class DependencyReader(HostContext host, IReadOnlyList<ValueRef> dependencies, string code = "UNDECLARED_DEPENDENCY") : IValueReader
    {
        public T Read<T>(ValueRef<T> reference)
        {
            if (!dependencies.Contains(reference))
                throw new StepException(code, "The callback read an undeclared dependency.");
            return host.Read(reference);
        }
    }

    private static string DescribeWait(WaitUntilNode node)
    {
        var probe = node.Probe switch
        {
            ReadFileNode => "the file predicate succeeds",
            ReadServiceNode => "the service predicate succeeds",
            ReadExecNode => "the command predicate succeeds",
            _ => "the predicate succeeds"
        };
        return $"Will wait until {probe} with interval {node.Interval:c} and timeout {node.Timeout:c}.";
    }

    private async Task<OperationResult> WaitUntil(WaitUntilNode node, HostContext host, string[] path)
    {
        if (Planning)
        {
            host.Defer(node.Output);
            host.Plan.DeferredChecks++;
            return new OperationResult(PlanDisposition.Deferred, DescribeWait(node));
        }

        var started = Stopwatch.GetTimestamp();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(RoundUpTimer(node.Timeout));
        var token = deadline.Token;
        var probeHost = host.Fork();
        long attempts = 0;
        string? lastSummary = null;

        bool Expired() => Stopwatch.GetElapsedTime(started) >= node.Timeout || token.IsCancellationRequested;
        string AttemptSummary() => $"{attempts} attempt{(attempts == 1 ? "" : "s")} (elapsed {Stopwatch.GetElapsedTime(started):c})";

        while (!Expired())
        {
            attempts++;
            OperationResult result;
            try
            {
                // The transport must cooperate with cancellation. Abandoning this await could race session cleanup.
                result = await Operation(node.Probe, probeHost, path, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            object? value = node.Probe switch
            {
                ReadFileNode read => probeHost.Read(read.Output),
                ReadServiceNode read => probeHost.Read(read.Output),
                ReadExecNode read => probeHost.Read(read.Output),
                _ => throw new InvalidOperationException("An unsupported wait probe reached execution.")
            };
            lastSummary = _suppressSummaries ? null : node.Probe switch
            {
                ReadFileNode => value is null ? "File missing." : "File exists.",
                ReadServiceNode => $"Service state: {(ServiceState)value!}.",
                ReadExecNode read when read.Redacted || result.Redacted
                    => "Command result redacted.",
                ReadExecNode => result.Summary ?? $"Exit code {((CommandResult)value!).ExitCode}.",
                _ => null
            };

            cancellationToken.ThrowIfCancellationRequested();
            if (Expired())
                break;
            var satisfied = node.Evaluate(probeHost);
            cancellationToken.ThrowIfCancellationRequested();
            if (Expired())
                break;
            if (satisfied)
            {
                host.Set(node.Output, value);
                return new OperationResult(PlanDisposition.NoChange,
                    $"Predicate satisfied after {AttemptSummary()}. Last result: {lastSummary}");
            }

            var remaining = node.Timeout - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
                break;
            try
            {
                await Task.Delay(RoundUpTimer(node.Interval < remaining ? node.Interval : remaining), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw new StepException("WAIT_UNTIL_TIMEOUT", _suppressSummaries
            ? $"Wait timed out after {AttemptSummary()}."
            : $"Wait timed out after {AttemptSummary()}. Last completed result: {lastSummary ?? "No probe completed."}");
    }

    // .NET timers truncate fractional milliseconds. Round up to avoid a zero-delay polling loop.
    private static TimeSpan RoundUpTimer(TimeSpan duration) => TimeSpan.FromMilliseconds(Math.Ceiling(duration.TotalMilliseconds));

    private string? SummarizeReadExec(CommandResult result, bool pending)
    {
        var output = result.StandardOutput;
        if (result.ExitCode != 0 && !string.IsNullOrWhiteSpace(result.StandardError))
        {
            output = string.IsNullOrWhiteSpace(output)
                ? result.StandardError : $"{result.StandardError}\nstdout: {output}";
        }

        var summary = new StringBuilder(pending ? "Current output" : "");
        if (result.ExitCode != 0)
        {
            if (pending)
                summary.Append(": ");
            summary.Append($"Exit code {result.ExitCode}");
        }
        return SummarizeDisplayText(output, summary, showPrefixWhenBlank: result.ExitCode != 0);
    }

    private string? PlanReconcileDetails(IrNode node, HostContext host)
    {
        if (!Planning || _suppressSummaries)
            return null;

        var reconcile = node switch
        {
            ReconcileNode direct => direct,
            ReconcileByTargetNode byTarget => reconciles.Get(byTarget, host.Id),
            _ => null
        };
        return reconcile is { Redacted: false, PlanDetails: { } details } && !HasSecretBindings(reconcile.Probe)
            ? details : null;
    }

    private string? SummarizeDisplayText(string output, StringBuilder summary, bool showPrefixWhenBlank = false) =>
        DisplayText.Summarize(_redactor.Redact(output), summary, showPrefixWhenBlank);

    private static void RequireValues(HostContext host, IEnumerable<ValueRef> references)
    {
        if (references.Any(host.IsDeferred))
            throw new DeferredValueException();
    }

    private static void RecordPlannedChange(IrNode node, HostContext host, PlanDisposition disposition)
    {
        if (node is not ComputeNode && OutputOf(node) is ValueRef<ChangeResult> output)
            host.PlannedChanges[output] = disposition;
    }

    private static PlanDisposition RebootDisposition(HostContext host, RebootNode node) =>
        node.IfChanged is null ? PlanDisposition.Change : ChangeTriggerDisposition(host, node.IfChanged);

    private static PlanDisposition ChangeTriggerDisposition(HostContext host, IEnumerable<ValueRef<ChangeResult>> triggers)
    {
        var pending = false;
        foreach (var trigger in triggers)
        {
            if (host.CanRead(trigger))
            {
                if (host.Read(trigger).Changed)
                    return PlanDisposition.Change;
            }
            else
            {
                var disposition = host.PlannedChanges.GetValueOrDefault(trigger, PlanDisposition.Deferred);
                if (disposition == PlanDisposition.Change)
                    return PlanDisposition.Change;
                pending |= disposition != PlanDisposition.NoChange;
            }
        }
        return pending ? PlanDisposition.Deferred : PlanDisposition.NoChange;
    }

    private async Task<OperationResult> Reboot(HostContext host, RebootNode node)
    {
        if (Planning)
        {
            var disposition = RebootDisposition(host, node);
            if (disposition == PlanDisposition.Deferred)
            {
                host.Defer(node.Output);
                return new OperationResult(disposition, "Pending reboot triggers.");
            }

            var changed = disposition == PlanDisposition.Change;
            // A plan disposition is not the runtime result. Keep downstream value consumers deferred.
            host.Defer(node.Output);
            return new OperationResult(disposition, changed ? "Will reboot." : "No reboot trigger changed.");
        }

        if (node.IfChanged is not null && !node.IfChanged.Any(trigger => host.Read(trigger).Changed))
            return SetChange(host, node.Output, false);

        host.RootSession.Facts = null;
        ITargetSession replacement;
        try
        {
            replacement = await host.ControlSession.RebootAsync(node.Timeout, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TimeoutException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new StepException("REBOOT_TIMEOUT", "The reboot did not complete and verify a new boot identity before the deadline.");
        }
        catch (UnauthorizedAccessException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new StepException("ELEVATION_REQUIRED", "The target session could not verify elevation after reboot.");
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new StepException("REBOOT_FAILED", "Could not reboot the target and verify a new boot identity.");
        }

        host.RootSession.Session = replacement;
        return SetChange(host, node.Output, true);
    }

    private async Task<OperationResult> FileOperation(HostContext host, ValueRef<ChangeResult> output, string path,
        FileAccessSpec? access, Func<ReadOnlyMemory<byte>?, ReadOnlyMemory<byte>>? transform,
        string? validateCommand, bool backup, ReadOnlyMemory<byte> writeContent = default)
    {
        if (access is NtfsFileAccess { Mode: NtfsAccessMode.Grant })
            throw new StepException("FILE_ACCESS", "File replacement requires NtfsAccessMode.Exact. Use EnsureFileAccess for additive NTFS grants.");

        if (Planning && IsProvisional(host, path))
        {
            host.Defer(output);
            return new OperationResult(PlanDisposition.Deferred, "Provisional file comparison. A prior operation can change the file.");
        }

        var comparison = transform is null
            ? await TryCompareWriteFile(host.ControlSession, path, writeContent).ConfigureAwait(false)
            : null;
        var current = comparison is null
            ? await host.ControlSession.ReadFileAsync(path, cancellationToken).ConfigureAwait(false)
            : null;
        var desired = transform?.Invoke(current) ?? writeContent;
        var sameContent = comparison?.SameContent ?? SameFile(current, desired);
        var exists = comparison?.Exists ?? current.HasValue;
        var sameAccess = access is null || await AccessMatches(host, path, access, exists).ConfigureAwait(false);
        var changed = !sameContent || !sameAccess;
        if (Planning)
        {
            if (changed && exists && backup)
            {
                var backupPath = path + ".bak";
                if (IsProvisional(host, backupPath))
                    throw new DeferredValueException();
                if (await host.ControlSession.StatAsync(backupPath, cancellationToken).ConfigureAwait(false) is
                    { Kind: not RemoteFileKind.File })
                    throw new StepException("FILE_BACKUP", "The backup path must name a regular file or be missing.");
            }
            host.Defer(output);
            if (!sameContent)
            {
                if (_suppressSummaries)
                    return OperationResult.Change;
                var (summary, diff) = FilePlanDiff.Describe(path, current, desired, _redactor);
                return new OperationResult(PlanDisposition.Change, summary, diff);
            }

            return new OperationResult(changed ? PlanDisposition.Change : PlanDisposition.NoChange,
                !sameAccess ? "File permissions change." : null);
        }

        if (changed)
            await ReplaceFile(host, path, desired, access, verifyCurrent: transform is not null, current, validateCommand, backup)
                .ConfigureAwait(false);
        return SetChange(host, output, changed);
    }

    private async Task<OperationResult> DeleteFile(HostContext host, DeleteFileNode node)
    {
        var path = RequirePath(node.Path.Resolve(host.Os, host));
        if (Planning && IsProvisional(host, path))
            throw new DeferredValueException();

        var changed = await host.ControlSession.DeleteFileAsync(path, apply: !Planning, cancellationToken)
            .ConfigureAwait(false);
        return SetChange(host, node.Output, changed);
    }

    private async Task<OperationResult> EnsureDirectory(HostContext host, EnsureDirectoryNode node)
    {
        var path = RequirePath(node.Path.Resolve(host.Os, host));
        var access = node.Access?.Resolve(host.Os, host);
        if (Planning && IsProvisional(host, path))
            throw new DeferredValueException();

        var created = await host.ControlSession.EnsureDirectoryAsync(path, apply: !Planning, cancellationToken, access)
            .ConfigureAwait(false);
        var accessChanged = access is not null && (created ||
            !await AccessMatches(host, path, access, exists: true).ConfigureAwait(false));
        if (!Planning && accessChanged)
            await ApplyAccess(host, path, access!, ownershipFirst: true).ConfigureAwait(false);
        if (Planning)
        {
            // Recursive creation can also create the ancestors. Explicit access changes
            // can affect descendants even when the directory did not previously exist.
            if (created)
                await MarkCreatedDirectories(host, path).ConfigureAwait(false);
            if (accessChanged)
                host.Plan.FileTrees.Add(PlanPath(host, path));
        }
        return SetChange(host, node.Output, created || accessChanged);
    }

    private async Task<OperationResult> EnsureSymlink(HostContext host, EnsureSymlinkNode node)
    {
        var path = RequirePath(node.Path.Resolve(host.Os, host));
        var target = RequirePath(node.Target.Resolve(host.Os, host));
        if (Planning && IsProvisional(host, path))
            throw new DeferredValueException();

        var parent = PlanParent(host, PlanPath(host, path));
        var allowMissingParent = Planning && parent is not null && host.Plan.CreatedDirectories.Contains(parent);
        return SetChange(host, node.Output, await host.ControlSession.EnsureSymlinkAsync(path, target, apply: !Planning,
            cancellationToken, allowMissingParent)
            .ConfigureAwait(false));
    }

    private async Task<OperationResult> EnsureFileAccess(HostContext host, EnsureFileAccessNode node)
    {
        var path = RequirePath(node.Path.Resolve(host.Os, host));
        var access = node.Access.Resolve(host.Os, host);
        if (Planning && IsProvisional(host, path))
            throw new DeferredValueException();

        var stat = await host.ControlSession.StatAsync(path, cancellationToken).ConfigureAwait(false);
        if (stat is null)
            throw new StepException("FILE_MISSING", "The target path does not exist.");
        if (stat.Kind is not (RemoteFileKind.File or RemoteFileKind.Directory))
            throw new StepException("FILE_ACCESS", "The target path must name an existing file or directory.");

        var matches = await AccessMatches(host, path, access, exists: true).ConfigureAwait(false);
        if (Planning)
        {
            if (!matches && stat.Kind == RemoteFileKind.Directory)
                host.Plan.FileTrees.Add(PlanPath(host, path));
            return SetChange(host, node.Output, !matches) with
            {
                Summary = !matches ? "File permissions change." : null
            };
        }

        if (!matches)
            await ApplyAccess(host, path, access, ownershipFirst: true).ConfigureAwait(false);
        return SetChange(host, node.Output, !matches);
    }

    private static string RequirePath(string path) =>
        string.IsNullOrWhiteSpace(path) ? throw new StepException("FILE_PATH", "Expected a nonblank path.") : path;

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

        var path = node.Path.Resolve(host.Os, host);
        var access = node.Access.Resolve(host.Os, host);
        if (access is NtfsFileAccess { Mode: NtfsAccessMode.Grant })
            throw new StepException("SECRET_FILE_ACCESS", "Secret files require NtfsAccessMode.Exact.");
        if (Planning && IsProvisional(host, path))
        {
            // Resolve the secret even when the file comparison must wait, so plan still
            // checks the provider and registers the value for redaction.
            var deferredLease = await ResolveSecret(secret).ConfigureAwait(false);
            _activeSecrets.Enqueue((deferredLease, _redactor.Register(deferredLease)));
            host.Defer(node.Output);
            return new OperationResult(PlanDisposition.Deferred, "Provisional secret file comparison.");
        }
        using var current = await host.ControlSession.ReadSecretFileAsync(path, cancellationToken).ConfigureAwait(false);
        var accessMatches = await AccessMatches(host, path, access, current is not null).ConfigureAwait(false);
        var lease = await ResolveSecret(secret).ConfigureAwait(false);
        _activeSecrets.Enqueue((lease, _redactor.Register(lease)));
        var changed = current is null || !_drift.Matches(lease, current.Bytes.Span) || !accessMatches;
        if (Planning)
        {
            host.Defer(node.Output);
            return new OperationResult(changed ? PlanDisposition.Change : PlanDisposition.NoChange,
                changed ? "Secret file or its permissions need updating." : null);
        }

        if (changed)
            await ReplaceFile(host, path, lease.Bytes, access).ConfigureAwait(false);
        return SetChange(host, node.Output, changed);
    }

    private async ValueTask<SecretLease> ResolveSecret(SecretRef secret, CancellationToken? token = null)
    {
        var effectiveToken = token ?? cancellationToken;
        effectiveToken.ThrowIfCancellationRequested();
        SecretResolveResult result;
        try
        {
            result = await secrets.ResolveAsync(secret, effectiveToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            effectiveToken.ThrowIfCancellationRequested();
            result = new SecretResolveResult.Failure(SecretFailureKind.ProviderError, "STEP_FAILED", "The step failed.");
        }

        if (effectiveToken.IsCancellationRequested)
        {
            if (result is SecretResolveResult.Ok ok)
                ok.Lease.Dispose();
            effectiveToken.ThrowIfCancellationRequested();
        }

        return result switch
        {
            SecretResolveResult.Ok ok => ok.Lease,
            SecretResolveResult.Failure failure => throw new Gantry.Core.Dsl.PipelineFailureException(
                failure.Code, failure.SafeMessage, failure.Suggestion),
            _ => throw new StepException("STEP_FAILED", "The step failed.")
        };
    }

    private async Task ReplaceFile(HostContext host, string path, ReadOnlyMemory<byte> desired, FileAccessSpec? access,
        bool verifyCurrent = false, ReadOnlyMemory<byte>? current = null, string? validateCommand = null, bool backup = false)
    {
        var session = host.ControlSession;
        if (access is PosixFileAccess posix && (posix.Owner is not null || posix.Group is not null) &&
            (posix.Mode & (UnixFileMode.SetUser | UnixFileMode.SetGroup)) != 0)
            throw new StepException("FILE_ACCESS", "An ownership change cannot preserve set-user-ID or set-group-ID modes.");

        var stage = await session.GetFileStagePathAsync(path, Guid.NewGuid(), cancellationToken).ConfigureAwait(false);
        var published = false;
        try
        {
            await session.StageFileAsync(stage, desired, cancellationToken).ConfigureAwait(false);
            if (validateCommand is not null)
            {
                var validation = await session.ValidateStagedFileAsync(stage, validateCommand, cancellationToken).ConfigureAwait(false);
                if (validation.ExitCode != 0)
                    throw new StepException("FILE_VALIDATION", "The staged file validator returned a nonzero exit code.");
                var validatedContent = await session.ReadFileAsync(stage, cancellationToken).ConfigureAwait(false);
                if (validatedContent is not { } bytes || !bytes.Span.SequenceEqual(desired.Span))
                    throw new StepException("FILE_VALIDATION", "The staged file validator removed or modified the requested content.");
            }
            if (access is not null)
                await ApplyAccess(host, stage, access).ConfigureAwait(false);
            else if (host.Os == TargetOs.Linux &&
                await session.StatAsync(path, cancellationToken).ConfigureAwait(false) is { Kind: RemoteFileKind.File, Mode: { } mode })
            {
                // The staged file may have a different owner or group than the destination.
                await session.ChmodAsync(stage, mode & ~(UnixFileMode.SetUser | UnixFileMode.SetGroup), cancellationToken)
                    .ConfigureAwait(false);
            }

            var expected = verifyCurrent
                ? new FileRevision(current.HasValue ? Convert.ToHexString(SHA256.HashData(current.Value.Span)) : null)
                : null;
            published = await session.PublishStagedFileAsync(stage, path, expected, preserveStagedAccess: access is NtfsFileAccess,
                cancellationToken, backup).ConfigureAwait(false);
            if (!published)
                throw new StepException("FILE_CHANGED", "The target file changed while the transform was staged.");
        }
        finally
        {
            if (!await CleanFileStage(host, stage).ConfigureAwait(false) && published)
                throw new StepException("STAGE_CLEANUP", "Could not remove the staging directory after publication.");
        }
    }

    private async Task<bool> CleanFileStage(HostContext host, string stage)
    {
        var session = host.ControlSession;
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await session.DeleteStagedFileAsync(stage, cleanup.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            try
            {
                var target = session.Target;
                await using var replacement = host.RootSession.RunAsUser is { } user
                    ? await OpenRunAsSession(host.Target, user, cleanup.Token).ConfigureAwait(false)
                    : await transport.OpenSessionAsync(target, cleanup.Token).ConfigureAwait(false);
                await VerifyScopedIdentity(replacement, host.RootSession, cleanup.Token).ConfigureAwait(false);
                if (!host.RootSession.HasScopedIdentity && target.Elevate &&
                    !await replacement.CheckElevationAsync(cleanup.Token).ConfigureAwait(false))
                    return false;
                await replacement.DeleteStagedFileAsync(stage, cleanup.Token).ConfigureAwait(false);
                return true;
            }
            catch (TargetTransportUnavailableException)
            {
                _unavailableCleanupTargets.Enqueue(session.Target.Id);
                return false;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    private async Task<bool> AccessMatches(HostContext host, string path, FileAccessSpec access, bool exists)
    {
        if (!exists)
            return false;
        switch (access)
        {
            case PosixFileAccess posix:
                var stat = await host.ControlSession.StatAsync(path, cancellationToken).ConfigureAwait(false);
                if (stat?.Mode != posix.Mode)
                    return false;
                if (posix.Owner is null && posix.Group is null)
                    return true;
                var identity = await RunCommand(host, TargetCommands.PosixIdentity(path), "FILE_ACCESS",
                    "Could not read file ownership.").ConfigureAwait(false);
                var lines = TableLines(identity.StandardOutput);
                return TargetCommands.PosixIdentityMatches(lines, posix);
            case NtfsFileAccess ntfs:
                var result = await RunCommand(host, TargetCommands.CheckNtfs(path, ntfs), "FILE_ACCESS",
                    "Could not read file permissions.").ConfigureAwait(false);
                return result.StandardOutput.Trim() == "1";
            default:
                throw new InvalidOperationException("Unknown file access specification.");
        }
    }

    private async Task ApplyAccess(HostContext host, string path, FileAccessSpec access, bool ownershipFirst = false)
    {
        switch (access)
        {
            case PosixFileAccess posix:
                if (!ownershipFirst)
                    await host.ControlSession.ChmodAsync(path, posix.Mode, cancellationToken).ConfigureAwait(false);
                if (posix.Owner is not null || posix.Group is not null)
                    await RunCommand(host, TargetCommands.SetPosixIdentity(path, posix), "FILE_ACCESS",
                        "Could not set file ownership.").ConfigureAwait(false);
                if (ownershipFirst)
                    await host.ControlSession.ChmodAsync(path, posix.Mode, cancellationToken).ConfigureAwait(false);
                break;
            case NtfsFileAccess ntfs:
                await RunCommand(host, TargetCommands.SetNtfs(path, ntfs), "FILE_ACCESS",
                    "Could not set file permissions.").ConfigureAwait(false);
                break;
        }
    }

    private async Task<ServiceState> ReadService(HostContext host, ServiceSpec service, CancellationToken? token = null)
    {
        var result = await RunCommand(host, TargetCommands.ReadService(service), "SERVICE_QUERY",
            "Could not read the service state.", token).ConfigureAwait(false);
        return service is SystemdServiceSpec
            ? LinuxOsCommands.ParseServiceState(result.StandardOutput)
            : WindowsOsCommands.ParseServiceState(result.StandardOutput);
    }

    private async Task<OperationResult> EnsureService(HostContext host, ServiceEnsureNode node)
    {
        var hasReloadTriggers = node.ReloadOnChange.Count > 0;
        if (hasReloadTriggers)
            ValidateServiceReload(host);

        var service = node.Service.Resolve(host.Os, host);
        if (host.RootSession.HasScopedIdentity && (node.DesiredState == ServiceState.Stopped ||
            service is SystemdServiceSpec { User: not null } or SystemdServiceSpec { WorkingDirectory: not null }))
            throw new StepException("ELEVATED_SESSION_SERVICE",
                "The service operation can stop a service that requires recovery beyond the elevated or run-as session.");

        var usePlannedTriggers = Planning && hasReloadTriggers;
        var plannedRestart = PlanDisposition.NoChange;
        var plannedReload = PlanDisposition.NoChange;
        if (usePlannedTriggers)
        {
            plannedRestart = ChangeTriggerDisposition(host, node.RestartOnChange);
            plannedReload = ChangeTriggerDisposition(host, node.ReloadOnChange);
            // An unresolved dependency without a host-local plan may establish the service.
            // A known restart supersedes a pending host-local reload, but not the need to defer
            // probes until those unresolved dependencies are available.
            if (node.RestartOnChange.Concat(node.ReloadOnChange)
                    .Any(trigger => !host.CanRead(trigger) && !host.PlannedChanges.ContainsKey(trigger)) ||
                plannedRestart == PlanDisposition.Deferred ||
                plannedReload == PlanDisposition.Deferred && plannedRestart != PlanDisposition.Change)
                throw new DeferredValueException();
        }
        else
        {
            RequireValues(host, node.RestartOnChange);
            RequireValues(host, node.ReloadOnChange);
        }
        if (Planning && (host.Plan.Services.Contains(PlanServiceKey(service)) || host.Plan.UnknownEffects))
            throw new DeferredValueException();
        var state = await ReadService(host, service).ConfigureAwait(false);
        if (usePlannedTriggers && state == ServiceState.Missing && node.RestartOnChange.Concat(node.ReloadOnChange)
                .Any(trigger => !host.CanRead(trigger) &&
                    host.PlannedChanges.GetValueOrDefault(trigger, PlanDisposition.Deferred) == PlanDisposition.Change))
            throw new DeferredValueException();
        ValidateServiceState(state);
        var settingsChanged = false;
        var settingsRequireRestart = false;
        if (service is not SystemdServiceSpec { User: null, WorkingDirectory: null, Enabled: null })
        {
            var settings = await RunCommand(host, TargetCommands.CheckServiceSettings(service), "SERVICE_SETTINGS",
                "Could not read the service settings.").ConfigureAwait(false);
            var settingsStatus = settings.StandardOutput.Trim();
            if (settingsStatus is not ("0" or "1" or "2"))
                throw new StepException("SERVICE_SETTINGS", "The service settings could not be determined.");
            settingsChanged = settingsStatus != "1";
            settingsRequireRestart = settingsStatus == "0";
        }

        // Build the write before any stop so invalid declarations fail before changing service state.
        ShellCommand? settingsWrite = settingsChanged ? TargetCommands.SetServiceSettings(service) : null;
        if (!Planning && settingsRequireRestart && state == ServiceState.Running && node.DesiredState == ServiceState.Running)
        {
            await ExecuteServiceAction(host, service, ServiceAction.Stop, state, keepRecoveryPending: true)
                .ConfigureAwait(false);
            state = ServiceState.Stopped;
        }

        var action = node.DesiredState switch
        {
            ServiceState.Stopped when state != ServiceState.Stopped => ServiceAction.Stop,
            ServiceState.Running when state != ServiceState.Running => ServiceAction.Start,
            ServiceState.Running when settingsRequireRestart || (usePlannedTriggers
                ? plannedRestart == PlanDisposition.Change : node.RestartOnChange.Any(value => host.Read(value).Changed)) => ServiceAction.Restart,
            ServiceState.Running when (usePlannedTriggers
                ? plannedReload == PlanDisposition.Change : node.ReloadOnChange.Any(value => host.Read(value).Changed)) => ServiceAction.Reload,
            _ => (ServiceAction?)null
        };
        bool? plannedStopsService = usePlannedTriggers
            ? action is ServiceAction.Stop or ServiceAction.Restart : null;
        if (settingsWrite is not null && Planning)
        {
            host.Defer(node.Output);
            return new OperationResult(PlanDisposition.Change,
                action == ServiceAction.Reload ? "Service settings need updating. Will reload." : "Service settings need updating.",
                StopsService: plannedStopsService);
        }
        if (settingsWrite is not null && action != ServiceAction.Stop)
            await ReconcileServiceSettings(host, service, settingsWrite).ConfigureAwait(false);
        var result = await PerformServiceAction(host, service, action, state, node.Output,
            keepRecoveryPending: settingsWrite is not null).ConfigureAwait(false);
        if (settingsWrite is not null && action == ServiceAction.Stop)
            await ReconcileServiceSettings(host, service, settingsWrite).ConfigureAwait(false);

        if (!Planning)
        {
            if (node.DesiredState == ServiceState.Running)
                host.ForgetStop(service.Name);
            else
                host.UncertainStops.Remove(service.Name);
        }
        return (settingsChanged ? SetChange(host, node.Output, true) : result) with { StopsService = plannedStopsService };
    }

    private async Task ReconcileServiceSettings(HostContext host, ServiceSpec service, ShellCommand settingsWrite)
    {
        await RunCommand(host, settingsWrite, "SERVICE_SETTINGS",
            "Could not apply the service settings.").ConfigureAwait(false);
        var verified = await RunCommand(host, TargetCommands.CheckServiceSettings(service), "SERVICE_SETTINGS",
            "Could not verify the service settings.").ConfigureAwait(false);
        if (verified.StandardOutput.Trim() != "1")
            throw new StepException("SERVICE_SETTINGS", "The service settings did not reach their expected values.");
    }

    private async Task<OperationResult> ChangeService(HostContext host, ServiceSpec service, ServiceAction action,
        ValueRef<ChangeResult> output)
    {
        if (host.RootSession.HasScopedIdentity && action is ServiceAction.Stop or ServiceAction.RestoreIfStoppedByRun)
            throw new StepException("ELEVATED_SESSION_SERVICE",
                "The service action requires stop tracking beyond the elevated or run-as session.");

        if (!Planning && action == ServiceAction.RestoreIfStoppedByRun &&
            !host.Stopped.ContainsKey(service.Name) && !host.UncertainStops.ContainsKey(service.Name))
            return SetChange(host, output, false);

        if (Planning && (host.Plan.Services.Contains(PlanServiceKey(service)) || host.Plan.UnknownEffects))
            throw new DeferredValueException();
        ServiceState state;
        try
        {
            state = await ReadService(host, service).ConfigureAwait(false);
        }
        catch (Exception exception) when (!Planning && action == ServiceAction.RestoreIfStoppedByRun &&
            exception is IOException or ObjectDisposedException)
        {
            await using var replacement = await OpenRecoverySession(host, cancellationToken).ConfigureAwait(false);
            if (!await RestoreService(replacement, service, cancellationToken).ConfigureAwait(false))
                throw;
            host.ForgetStop(service.Name);
            return SetChange(host, output, true);
        }
        if (action == ServiceAction.RestoreIfStoppedByRun)
        {
            if (Planning)
                return SetChange(host, output, false);
            action = ServiceAction.Start;
        }
        ValidateServiceState(state);
        if (action == ServiceAction.Reload && state != ServiceState.Running)
            throw new StepException("SERVICE_STATE", "The service must be running to reload.");
        var work = action == ServiceAction.Start && state == ServiceState.Running ||
            action == ServiceAction.Stop && state == ServiceState.Stopped ? (ServiceAction?)null : action;
        if (!Planning && work is null && action == ServiceAction.Start)
            host.ForgetStop(service.Name);

        return await PerformServiceAction(host, service, work, state, output).ConfigureAwait(false);
    }

    private async Task<OperationResult> PerformServiceAction(HostContext host, ServiceSpec service,
        ServiceAction? action, ServiceState prior, ValueRef<ChangeResult> output, bool keepRecoveryPending = false)
    {
        if (!Planning && action.HasValue)
            await ExecuteServiceAction(host, service, action.Value, prior, keepRecoveryPending).ConfigureAwait(false);
        var result = SetChange(host, output, action.HasValue);
        return Planning && action == ServiceAction.Reload
            ? result with { Summary = "Will reload." }
            : result;
    }

    private async Task ExecuteServiceAction(HostContext host, ServiceSpec service, ServiceAction action, ServiceState prior,
        bool keepRecoveryPending)
    {
        var stopping = action == ServiceAction.Stop;
        if (stopping && prior == ServiceState.Running)
            host.UncertainStops[service.Name] = service;

        await RunCommand(host, TargetCommands.ChangeService(service, action), "SERVICE_ACTION",
            "The service action failed.").ConfigureAwait(false);
        var state = await ReadService(host, service).ConfigureAwait(false);
        if (state != (stopping ? ServiceState.Stopped : ServiceState.Running))
            throw new StepException("SERVICE_VERIFY", "The service did not reach its expected state.");

        if (stopping)
        {
            if (host.UncertainStops.ContainsKey(service.Name))
                host.Stopped[service.Name] = service;
            if (!keepRecoveryPending)
                host.UncertainStops.Remove(service.Name);
        }
        else
            host.ForgetStop(service.Name);
    }

    private async Task RecoverStops(IEnumerable<HostContext> hosts, string[] path)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var failures = await Task.WhenAll(hosts.Select(async host =>
            await RecoverHostStops(host, cleanup.Token).ConfigureAwait(false) ? null : host.Id)).ConfigureAwait(false);
        foreach (var target in failures.OfType<string>())
            Record(new Failure(target, path, "SERVICE_RECOVERY", "Could not restore a service stopped by the run."),
                DiagnosticSeverity.Error);
    }

    private async Task<bool> RecoverHostStops(HostContext host, CancellationToken token)
    {
        if (host.UncertainStops.Count == 0)
            return true;

        try
        {
            await using var session = await OpenRecoverySession(host, token).ConfigureAwait(false);
            foreach (var service in host.UncertainStops.Values.ToArray())
            {
                try
                {
                    if (await RestoreService(session, service, token).ConfigureAwait(false))
                        host.ForgetStop(service.Name);
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    // Continue with the remaining services while the cleanup token is usable.
                }
            }
            return host.UncertainStops.Count == 0;
        }
        catch (TargetTransportUnavailableException)
        {
            _unavailableCleanupTargets.Enqueue(host.Id);
            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task<ITargetSession> OpenRecoverySession(HostContext host, CancellationToken token)
    {
        var session = await transport.OpenSessionAsync(host.Target, token).ConfigureAwait(false);
        try
        {
            if (session.Target.Elevate && !await session.CheckElevationAsync(token).ConfigureAwait(false))
                throw new StepException("ELEVATION_REQUIRED", "The recovery session could not verify elevation.");
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<bool> RestoreService(ITargetSession session, ServiceSpec service, CancellationToken token)
    {
        // Starting a running service is safe and reconciles any queued stop job.
        var start = await session.ExecuteAsync(TargetCommands.ChangeService(service, ServiceAction.Start), token)
            .ConfigureAwait(false);
        if (start.ExitCode != 0)
            return false;
        var status = await session.ExecuteAsync(TargetCommands.ReadService(service), token).ConfigureAwait(false);
        return status.ExitCode == 0 && LinuxOsCommands.ParseServiceState(status.StandardOutput) == ServiceState.Running;
    }

    private static void ValidateServiceState(ServiceState state)
    {
        if (state is ServiceState.Missing or ServiceState.Unknown)
            throw new StepException("SERVICE_STATE", "The service is missing or its state could not be determined.");
    }

    private static void ValidateServiceReload(HostContext host)
    {
        if (host.Os != TargetOs.Linux)
            throw new StepException("SERVICE_RELOAD_UNSUPPORTED", "Service reload is only supported for Linux systemd services.");
    }

    private async Task<CommandResult> RunCommand(HostContext host, ShellCommand command, string code, string message,
        CancellationToken? token = null, bool inActiveShell = false, string[]? path = null)
    {
        var result = await ExecuteCommandWithSecretsAsync(host, command, inActiveShell, token, path).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new StepException(code, message);
        return result;
    }

    private async Task<List<(string EnvName, SecretLease Lease)>> ResolveSecretBindingsAsync(HostContext host, ShellCommand command,
        CancellationToken token)
    {
        var bindings = command.SecretBindings;
        if (bindings is not { Count: > 0 })
            return [];

        var comparer = host.Os == TargetOs.Windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparer);
        var envKeys = command.Environment?.Keys.ToHashSet(comparer);
        var resolved = new List<(string EnvName, SecretLease Lease)>(bindings.Count);
        foreach (var (envName, secretRef) in bindings)
        {
            if (!ShellCommand.IsValidEnvironmentName(envName))
                throw new StepException("SECRET_BINDING_ENV", $"The secret binding environment variable name '{envName}' is invalid.");
            if (!seen.Add(envName))
                throw new StepException("SECRET_BINDING_ENV", $"The secret binding environment variable name '{envName}' is duplicated.");
            if (envKeys?.Contains(envName) == true)
                throw new StepException("SECRET_BINDING_ENV", $"The secret binding '{envName}' collides with a plain environment variable.");
            if (secretRef is null || !PipelineChecker.ValidSecretSyntax(secretRef) ||
                !request.Environment.SecretProviders.Any(provider => provider.Id == secretRef.Provider))
                throw new StepException("SECRET_REFERENCE", "The secret binding does not identify a configured secret.");

            var lease = await ResolveSecret(secretRef, token).ConfigureAwait(false);
            _activeSecrets.Enqueue((lease, _redactor.Register(lease)));
            resolved.Add((envName, lease));
        }

        return resolved;
    }

    private async Task<CommandResult> ExecuteCommandWithSecretsAsync(HostContext host, ShellCommand command,
        bool inActiveShell, CancellationToken? token = null, string[]? path = null)
    {
        var effectiveToken = token ?? cancellationToken;
        if (command.SecretBindings is not { Count: > 0 })
        {
            var directSession = inActiveShell ? host.Session : host.ControlSession;
            return await directSession.ExecuteAsync(command, effectiveToken).ConfigureAwait(false);
        }

        var resolved = await ResolveSecretBindingsAsync(host, command, effectiveToken).ConfigureAwait(false);
        var control = host.ControlSession;
        string basePath;
        if (host.Os == TargetOs.Linux)
        {
            basePath = "/tmp/gantry-secret";
        }
        else
        {
            var tempResult = await control.ExecuteAsync(TargetCommands.WindowsSecretTempDirectory(), effectiveToken)
                .ConfigureAwait(false);
            if (tempResult.ExitCode != 0)
                throw new StepException("STAGE_PATH", "Could not resolve a trusted Windows temporary directory for secret staging.");
            var tempDir = tempResult.StandardOutput.TrimEnd('\r', '\n');
            if (!IsValidWindowsDirectoryPath(tempDir))
                throw new StepException("STAGE_PATH", "The Windows temporary directory probe returned an invalid path.");
            basePath = tempDir.TrimEnd('\\') + @"\gantry-secret";
        }
        var stagedPaths = new List<string>(resolved.Count);
        var environment = command.Environment is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(command.Environment, StringComparer.Ordinal);
        CommandResult? result = null;
        try
        {
            foreach (var (envName, lease) in resolved)
            {
                var stagePath = await control.GetFileStagePathAsync(basePath, Guid.NewGuid(), effectiveToken)
                    .ConfigureAwait(false);
                stagedPaths.Add(stagePath);
                await control.StageFileAsync(stagePath, lease.Bytes, effectiveToken).ConfigureAwait(false);
                environment[envName] = stagePath;
            }

            var boundCommand = command with { Environment = environment, SecretBindings = null };
            var session = inActiveShell ? host.Session : host.ControlSession;
            result = await session.ExecuteAsync(boundCommand, effectiveToken).ConfigureAwait(false);
            return result;
        }
        finally
        {
            var cleanupFailed = false;
            foreach (var stagePath in stagedPaths)
            {
                if (!await CleanFileStage(host, stagePath).ConfigureAwait(false))
                    cleanupFailed = true;
            }
            if (cleanupFailed)
            {
                if (result is { ExitCode: 0 })
                    throw new StepException("STAGE_CLEANUP", "Could not remove an ephemeral secret file after command execution.");
                Record(new Failure(host.Id, path ?? [], "STAGE_CLEANUP",
                    "Could not remove an ephemeral secret file after command execution."), DiagnosticSeverity.Error);
            }
        }
    }

    private static bool IsValidWindowsDirectoryPath(string path)
    {
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            path.Contains('\r') || path.Contains('\n') || path.Contains('/'))
            return false;

        var remainder = path[3..].TrimEnd('\\');
        if (remainder.Length == 0)
            return true;

        foreach (var segment in remainder.Split('\\'))
        {
            if (segment.Length == 0 || segment.EndsWith('.') || segment.EndsWith(' ') ||
                segment.Any(character => char.IsControl(character) || "<>:\"|?*".Contains(character)) ||
                IsReservedWindowsDeviceName(segment))
                return false;
        }
        return true;
    }

    private static bool IsReservedWindowsDeviceName(string segment)
    {
        var dot = segment.IndexOf('.');
        var stem = dot >= 0 ? segment[..dot] : segment;
        return stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            (stem.Length == 4 &&
                (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                 stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
                stem[3] is >= '1' and <= '9');
    }

    private OperationResult SetChange(HostContext host, ValueRef<ChangeResult> output, bool changed) =>
        SetChange(host, output, new ChangeResult(changed));

    private OperationResult SetChange(HostContext host, ValueRef<ChangeResult> output, ChangeResult change)
    {
        if (Planning)
            host.Defer(output);
        else
            host.Set(output, change);
        return change.Changed ? OperationResult.Change : OperationResult.NoChange;
    }

    private static void MarkMutation(IrNode node, HostContext host, bool potentiallyChanged = true, bool knownDirectory = false,
        bool? stopsService = null)
    {
        switch (node)
        {
            case WriteFileNode write:
                MarkFileProfile(write.Path, backup: write.Backup);
                break;
            case TransformFileNode transform:
                MarkFileProfile(transform.Path, backup: transform.Backup);
                break;
            case DeleteFileNode delete:
                MarkFileProfile(delete.Path, changesTree: true);
                break;
            case EnsureDirectoryNode directory:
                MarkFileProfile(directory.Path, preserveCreatedDirectory: knownDirectory, possibleParents: !knownDirectory);
                break;
            case EnsureSymlinkNode symlink:
                MarkFileProfile(symlink.Path, changesTree: true);
                break;
            case EnsureFileAccessNode access:
                MarkFileProfile(access.Path, changesTree: true);
                break;
            case WriteSecretFileNode secret:
                MarkFileProfile(secret.Path);
                break;
            case ArtifactInstallNode artifact:
                if (!potentiallyChanged || !TryResolveProfile(artifact.Artifact, out var spec))
                {
                    host.Plan.Mutations++;
                    host.Plan.UnknownEffects |= potentiallyChanged;
                    break;
                }
                MarkFile(spec.Destination);
                host.Plan.UnknownEffects |= spec.Extract;
                break;
            case ServiceActionNode action:
                var actionStops = action.Action is ServiceAction.Stop or ServiceAction.Restart;
                if (!potentiallyChanged || !TryResolveProfile(action.Service, out var actionService))
                {
                    host.Plan.Mutations++;
                    host.Plan.UnknownEffects |= potentiallyChanged;
                    host.Plan.StoppedService |= potentiallyChanged && actionStops;
                    break;
                }
                MarkService(actionService, actionStops);
                break;
            case ServiceEnsureNode ensure:
                if (!potentiallyChanged || !TryResolveProfile(ensure.Service, out var service))
                {
                    host.Plan.Mutations++;
                    host.Plan.UnknownEffects |= potentiallyChanged;
                    host.Plan.StoppedService |= potentiallyChanged && (stopsService ?? (
                        ensure.DesiredState == ServiceState.Stopped ||
                        ensure.RestartOnChange.Count > 0 ||
                        ensure.ReloadOnChange.Count > 0));
                    break;
                }
                MarkService(service, stopsService ?? (ensure.DesiredState == ServiceState.Stopped ||
                    ensure.RestartOnChange.Count > 0 || ensure.ReloadOnChange.Count > 0 &&
                    service is (SystemdServiceSpec { User: not null } or SystemdServiceSpec { WorkingDirectory: not null })));
                break;
            case RebootNode reboot when potentiallyChanged && RebootDisposition(host, reboot) != PlanDisposition.NoChange:
                host.Plan.Mutations++;
                host.Plan.UnknownEffects = true;
                host.Plan.PendingReboot = true;
                break;
            case ReconcileNode or ReconcileByTargetNode when potentiallyChanged:
            case ExecWriteNode:
                host.Plan.Mutations++;
                host.Plan.UnknownEffects = true;
                host.Shell.DeferredCommand = true;
                break;
        }

        bool TryResolveProfile<T>(PlatformProfile<T> profile, [MaybeNullWhen(false)] out T value)
        {
            if (profile.Reference is { } reference && !host.CanRead(reference))
            {
                value = default;
                return false;
            }

            value = profile.Resolve(host.Os, host);
            return true;
        }

        void MarkFileProfile(PlatformProfile<string> path, bool backup = false, bool changesTree = false,
            bool preserveCreatedDirectory = false, bool possibleParents = false)
        {
            if (!potentiallyChanged || !TryResolveProfile(path, out var resolved))
            {
                host.Plan.Mutations++;
                host.Plan.UnknownEffects |= potentiallyChanged;
                return;
            }

            MarkFile(resolved, preserveCreatedDirectory);
            if (possibleParents)
            {
                // A deferred recursive directory operation may create any missing ancestor.
                // Do not inspect the target while recording a deferred block.
                for (var parent = PlanParent(host, PlanPath(host, resolved)); parent is not null;
                     parent = PlanParent(host, parent))
                {
                    if (host.Plan.CreatedDirectories.Contains(parent))
                        break;
                    host.Plan.Files.Add(parent);
                }
            }
            if (backup)
            {
                var backupPath = PlanPath(host, resolved + ".bak");
                host.Plan.Files.Add(backupPath);
                host.Plan.CreatedDirectories.Remove(backupPath);
            }
            if (changesTree)
                host.Plan.FileTrees.Add(PlanPath(host, resolved));
        }

        void MarkFile(string path, bool preserveCreatedDirectory = false)
        {
            host.Plan.Mutations++;
            if (potentiallyChanged)
            {
                var plannedPath = PlanPath(host, path);
                host.Plan.Files.Add(plannedPath);
                if (!preserveCreatedDirectory)
                    host.Plan.CreatedDirectories.Remove(plannedPath);
            }
        }

        void MarkService(ServiceSpec service, bool stops)
        {
            host.Plan.Mutations++;
            if (potentiallyChanged)
            {
                host.Plan.Services.Add(PlanServiceKey(service));
                host.Plan.StoppedService |= stops;
            }
        }
    }

    private static string PlanServiceKey(ServiceSpec service)
    {
        if (service is not SystemdServiceSpec)
            return service.Name;

        var dot = service.Name.LastIndexOf('.');
        // systemctl appends .service only when the name has no recognized unit suffix.
        return dot >= 0 && service.Name[dot..] is (".service" or ".socket" or ".device" or ".mount" or
            ".automount" or ".swap" or ".target" or ".path" or ".timer" or ".slice" or ".scope")
            ? service.Name : service.Name + ".service";
    }

    private static bool IsProvisional(HostContext host, string path) =>
        host.Plan.StoppedService || host.Plan.UnknownEffects || IsPathProvisional(host, path);

    private static bool IsPathProvisional(HostContext host, string path)
    {
        path = PlanPath(host, path);
        var comparison = host.Os == TargetOs.Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return host.Plan.Files.Contains(path) ||
            host.Plan.FileTrees.Any(IsAncestor) ||
            host.Plan.Files.Any(file => !host.Plan.CreatedDirectories.Contains(file) && IsAncestor(file));

        bool IsAncestor(string candidate) => path.StartsWith(candidate.TrimEnd('/') + "/", comparison);
    }

    private static string PlanPath(HostContext host, string path)
    {
        if (host.Os == TargetOs.Windows)
        {
            path = path.Replace('\\', '/');
            // Windows transport accepts both drive-qualified and SFTP drive paths.
            if (path.Length >= 4 && path[0] == '/' && char.IsAsciiLetter(path[1]) && path[2..4] == ":/")
                path = path[1..];
        }
        var absolute = path.StartsWith('/');
        var normalized = string.Join('/', path.Split('/').Where(component => component is not ("" or ".")));
        if (host.Os == TargetOs.Windows && normalized.Length == 2 && normalized[1] == ':' &&
            path.Length >= 3 && path[2] == '/')
            return normalized + "/";
        return absolute ? "/" + normalized : normalized.Length == 0 ? "." : normalized;
    }

    private static string? PlanParent(HostContext host, string path)
    {
        var separator = path.LastIndexOf('/');
        if (separator <= 0 || host.Os == TargetOs.Windows && separator == 2 && path[1] == ':')
            return null; // The current directory or a filesystem root is not a planned creation.
        return path[..separator];
    }

    private async Task MarkCreatedDirectories(HostContext host, string path)
    {
        path = PlanPath(host, path);
        var missing = new List<string> { path };
        for (var parent = PlanParent(host, path); parent is not null; parent = PlanParent(host, parent))
        {
            if (host.Plan.CreatedDirectories.Contains(parent) ||
                await host.ControlSession.StatAsync(parent, cancellationToken).ConfigureAwait(false) is not null)
                break;
            missing.Add(parent);
        }
        host.Plan.CreatedDirectories.UnionWith(missing);
        host.Plan.Files.UnionWith(missing);
    }

    private static string[] TableLines(string text) =>
        text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static bool SameFile(ReadOnlyMemory<byte>? current, ReadOnlyMemory<byte> desired) =>
        current is { } value && value.Length == desired.Length &&
        SHA256.HashData(value.Span).AsSpan().SequenceEqual(SHA256.HashData(desired.Span));

    private static ValueRef? OutputOf(IrNode node) => node switch
    {
        ComputeNode compute => compute.Output,
        ReadFileNode read => read.Output,
        ReadServiceNode read => read.Output,
        ReadExecNode read => read.Output,
        WaitUntilNode wait => wait.Output,
        ReconcileNode reconcile => reconcile.Output,
        ReconcileByTargetNode reconcile => reconcile.Output,
        WriteFileNode write => write.Output,
        TransformFileNode transform => transform.Output,
        DeleteFileNode delete => delete.Output,
        EnsureDirectoryNode directory => directory.Output,
        EnsureSymlinkNode symlink => symlink.Output,
        EnsureFileAccessNode access => access.Output,
        WriteSecretFileNode secret => secret.Output,
        ServiceEnsureNode ensure => ensure.Output,
        ServiceActionNode action => action.Output,
        RebootNode reboot => reboot.Output,
        ArtifactInstallNode artifact => artifact.Output,
        ExecWriteNode exec => exec.Output,
        _ => null
    };

    private static string? ReconcileKindOf(IrNode node) => node switch
    {
        ReconcileNode reconcile => reconcile.Kind,
        ReconcileByTargetNode reconcile => reconcile.Kind,
        _ => null
    };

    private void RecordApply(string target, string[] path, StepOutcome outcome, TimeSpan duration, string? summary = null,
        string? reconcileKind = null, bool isController = false)
    {
        AppliedSteps.Enqueue(new AppliedStep(_redactor.Redact(target), RedactPath(path), outcome, duration)
        {
            Summary = ReportSummary(summary),
            IsController = isController,
            ReconcileKind = RedactText(reconcileKind)
        });
        Report(ExecutionEventKind.StepCompleted, path, target, outcome, duration, summary: summary,
            isController: isController, reconcileKind: reconcileKind);
    }

    private readonly record struct OperationResult(PlanDisposition Disposition, string? Summary = null, string? Diff = null,
        bool? StopsService = null, bool Redacted = false)
    {
        public static OperationResult Change => new(PlanDisposition.Change);
        public static OperationResult NoChange => new(PlanDisposition.NoChange);
    }
}
