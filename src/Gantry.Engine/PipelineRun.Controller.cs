using System.Diagnostics;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;

namespace Gantry.Engine;

internal sealed partial class PipelineRun
{
    private const string ControllerId = "controller";
    private static readonly object DeferredValue = new();

    private sealed class ControllerValues : IValueReader
    {
        // The root block writes between steps; host workers only read during a step.
        private readonly Dictionary<ValueRef, object?> _values = [];

        public void Set(ValueRef reference, object? value) => _values[reference] = value;

        public void Defer(ValueRef reference) => Set(reference, DeferredValue);

        public bool TryGetValue(ValueRef reference, out object? value) => _values.TryGetValue(reference, out value);

        public bool CanRead(ValueRef reference) =>
            TryGetValue(reference, out var value) && !ReferenceEquals(value, DeferredValue);

        public T Read<T>(ValueRef<T> reference)
        {
            var value = _values[reference];
            if (ReferenceEquals(value, DeferredValue))
                throw new DeferredValueException();
            return (T)value!;
        }
    }

    private BlockResult PublishExport(ScopeExport export, IReadOnlyDictionary<string, object?> values,
        IReadOnlyList<TargetHost> selected, string[] path)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Publish the complete selected cohort or defer the entire value. A recovered failure
        // can leave a producer without an output even though the body reported success.
        if (values.Count != selected.Count)
        {
            _controller.Defer(export.Output);
            if (Planning)
                return new BlockResult();

            var missing = selected.First(target => !values.ContainsKey(target.Id));
            return new BlockResult([new Failure(ControllerId, path, "SCOPE_EXPORT_MISSING",
                $"The scope export has no producer value for target '{missing.Id}'.", IsController: true)]);
        }

        _controller.Set(export.Output, export.Collect(values));
        return new BlockResult();
    }

    private async Task<BlockResult> LocalStep(LocalStepNode node, string[] path)
    {
        var started = Stopwatch.GetTimestamp();
        Report(ExecutionEventKind.StepStarted, path, ControllerId, isController: true);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pending = !node.Dependencies.All(_controller.CanRead);
            if (Planning && (!node.IsReadOnly || pending))
            {
                _controller.Defer(node.Output);
                RecordPlan(ControllerId, path, PlanDisposition.Deferred,
                    node.IsReadOnly ? "Pending a prior operation." : "Pending controller action.",
                    Stopwatch.GetElapsedTime(started), isController: true);
                return new BlockResult();
            }

            if (pending)
                throw new StepException("LOCAL_STEP_DEPENDENCY", "A controller dependency is unavailable.");

            var value = await node.InvokeAsync(_controller, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            _controller.Set(node.Output, value);
            if (Planning)
                RecordPlan(ControllerId, path, PlanDisposition.NoChange, duration: Stopwatch.GetElapsedTime(started),
                    isController: true);
            else
                RecordApply(ControllerId, path, node.IsReadOnly ? StepOutcome.Unchanged : StepOutcome.Changed,
                    Stopwatch.GetElapsedTime(started), isController: true);
            return new BlockResult();
        }
        catch (Exception exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Planning)
                Report(ExecutionEventKind.StepCompleted, path, ControllerId, StepOutcome.Failed,
                    Stopwatch.GetElapsedTime(started), isController: true);
            else
                RecordApply(ControllerId, path, StepOutcome.Failed, Stopwatch.GetElapsedTime(started), isController: true);
            if (exception is PipelineFailureException failure)
                return new BlockResult([new Failure(ControllerId, path, failure.Code, failure.Message,
                    IsController: true, Suggestion: failure.Suggestion)]);
            // Arbitrary delegate exceptions can include input values.
            return new BlockResult([new Failure(ControllerId, path,
                exception is StepException step ? step.Code : "LOCAL_STEP_FAILED",
                exception is StepException error ? error.Message : "The controller step failed.", IsController: true)]);
        }
    }

    // Redact all runtime summaries and diffs for this run if a controller value is marked
    // sensitive. A later export can designate an earlier host result as sensitive, and
    // arbitrary delegates can derive new values that cannot be reliably scrubbed as strings.
    private static bool HasRedactedControllerValue(IReadOnlyList<IrNode> nodes) =>
        nodes.Any(node => node is LocalStepNode or ScopeNode { Export: not null }) && HasRedactedValue(nodes);

    private static bool HasRedactedValue(IReadOnlyList<IrNode> nodes)
    {
        foreach (var node in nodes)
        {
            var redacted = node switch
            {
                LocalStepNode local => local.Redacted,
                ScopeNode scope => scope.Export?.Redacted == true ||
                    HasRedactedValue(scope.Body) ||
                    (scope.OnFailure is FailurePolicy.Rescue rescue &&
                        HasRedactedValue(rescue.Body)),
                SessionNode session => HasRedactedValue(session.Init) ||
                    HasRedactedValue(session.Body) ||
                    (session.OnFailure is FailurePolicy.Rescue rescue &&
                        HasRedactedValue(rescue.Body)),
                WhenNode conditional => HasRedactedValue(conditional.ThenBody) ||
                    HasRedactedValue(conditional.OtherwiseBody),
                ReadExecNode read => read.Redacted || HasSecretBindings(read.Command),
                ReconcileNode reconcile => reconcile.Redacted || HasSecretBindings(reconcile.Probe),
                ReconcileByTargetNode reconcile => reconcile.Variants.Values.Any(variant =>
                    variant.Redacted || HasSecretBindings(variant.Probe)),
                ExecWriteNode exec => exec.Redacted || HasSecretBindings(exec.Command),
                WaitUntilNode { Probe: ReadExecNode read } => read.Redacted || HasSecretBindings(read.Command),
                _ => false
            };
            if (redacted)
                return true;
        }
        return false;
    }

    private static bool HasSecretBindings(PlatformProfile<ShellCommand>? profile)
    {
        if (profile is null)
            return false;
        if (profile.Reference is not null)
            return true;
        return (profile.TrySelect(TargetOs.Linux, out var linux) && linux.SecretBindings is { Count: > 0 }) ||
            (profile.TrySelect(TargetOs.Windows, out var windows) && windows.SecretBindings is { Count: > 0 });
    }
}
