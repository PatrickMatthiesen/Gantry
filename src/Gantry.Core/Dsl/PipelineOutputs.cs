using System.Collections.Immutable;
using Gantry.Core.Ir;

namespace Gantry.Core.Dsl;

public sealed partial class PipelineBuilder
{
    /// <summary>Exports one value from a scope that selects exactly one target.</summary>
    public ScopeOutput<T> ScopeOutput<T>(
        TargetSelector targets,
        Func<ScopeBuilder, ValueRef<T>> body,
        DispatchPolicy? dispatch = null,
        int? maxInFlight = null,
        FailurePolicy? onFailure = null,
        string? name = null,
        bool redacted = false) =>
        AddExportScope<T, T>(targets, body, dispatch, maxInFlight, onFailure, name,
            (source, output) => new SingleScopeExport<T>(source, output, redacted));

    /// <summary>Exports a read-only map of values keyed by target ID.</summary>
    public ScopeOutput<IReadOnlyDictionary<string, T>> ScopeOutputs<T>(
        TargetSelector targets,
        Func<ScopeBuilder, ValueRef<T>> body,
        DispatchPolicy? dispatch = null,
        int? maxInFlight = null,
        FailurePolicy? onFailure = null,
        string? name = null,
        bool redacted = false) =>
        AddExportScope<T, IReadOnlyDictionary<string, T>>(targets, body, dispatch, maxInFlight, onFailure, name,
            (source, output) => new MultipleScopeExport<T>(source, output, redacted));

    /// <summary>Registers a controller-side read that can run during plan and apply.</summary>
    public ValueRef<T> LocalRead<T>(
        Func<CancellationToken, ValueTask<T>> read, string? name = null, bool redacted = false)
    {
        ArgumentNullException.ThrowIfNull(read);
        return AddLocalStep(StepName(name, $"Local read {typeof(T).Name}"), [], true, redacted,
            (_, token) => read(token));
    }

    /// <summary>Registers a controller-side read with an explicit input dependency.</summary>
    public ValueRef<T> LocalRead<TInput, T>(
        ValueRef<TInput> input, Func<TInput, CancellationToken, ValueTask<T>> read,
        string? name = null, bool redacted = false)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(read);
        return AddLocalStep(StepName(name, $"Local read from {input.Name}"), [input], true, redacted,
            (values, token) => read(values.Read(input), token));
    }

    /// <summary>Registers a controller-side action that runs only during apply.</summary>
    public ValueRef<T> LocalAction<T>(
        Func<CancellationToken, ValueTask<T>> action, string? name = null, bool redacted = false)
    {
        ArgumentNullException.ThrowIfNull(action);
        return AddLocalStep(StepName(name, $"Local action {typeof(T).Name}"), [], false, redacted,
            (_, token) => action(token));
    }

    /// <summary>Registers an apply-only controller-side action with an explicit input dependency.</summary>
    public ValueRef<T> LocalAction<TInput, T>(
        ValueRef<TInput> input, Func<TInput, CancellationToken, ValueTask<T>> action,
        string? name = null, bool redacted = false)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(action);
        return AddLocalStep(StepName(name, $"Local action from {input.Name}"), [input], false, redacted,
            (values, token) => action(values.Read(input), token));
    }

    private ScopeOutput<TOutput> AddExportScope<TSource, TOutput>(
        TargetSelector targets,
        Func<ScopeBuilder, ValueRef<TSource>> body,
        DispatchPolicy? dispatch,
        int? maxInFlight,
        FailurePolicy? onFailure,
        string? name,
        Func<ValueRef<TSource>, ScopeOutput<TOutput>, ScopeExport> export)
    {
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(body);
        if (maxInFlight is int limit)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit, nameof(maxInFlight));

        var stepName = StepName(name, $"Scope {targets}");
        var builder = new ScopeBuilder();
        var source = body(builder);
        ArgumentNullException.ThrowIfNull(source);
        var output = new ScopeOutput<TOutput>(stepName);
        AddStep(new ScopeNode(stepName, targets, dispatch ?? new DispatchPolicy.All(),
            maxInFlight, builder.Snapshot(), onFailure ?? new FailurePolicy.Stop())
        {
            Export = export(source, output)
        });
        return output;
    }

    private ValueRef<T> AddLocalStep<T>(
        string name, ImmutableArray<ValueRef> dependencies, bool isReadOnly, bool redacted,
        Func<IValueReader, CancellationToken, ValueTask<T>> invoke)
    {
        var node = new LocalStepNode<T>(name, dependencies, isReadOnly, invoke) { Redacted = redacted };
        AddStep(node);
        return node.TypedOutput;
    }
}
