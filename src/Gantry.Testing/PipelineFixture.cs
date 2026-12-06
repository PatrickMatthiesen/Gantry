using System.Collections.ObjectModel;
using System.Text;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Engine;
using Gantry.Engine.Testing;
using Gantry.Secrets;

namespace Gantry.Testing;

/// <summary>Runs pipelines sequentially against persistent in-memory targets without accessing external systems.</summary>
public sealed class PipelineFixture
{
    private readonly EnvironmentConfig _environment;
    private readonly InMemoryTargetTransport _transport = new();
    private readonly Dictionary<string, TargetFixture> _targets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, object?> _inputs;
    private readonly List<SecretProviderConfig> _providerConfigs;
    private readonly Dictionary<string, Dictionary<(string Key, string Version), ReadOnlyMemory<byte>>> _secrets =
        new(StringComparer.OrdinalIgnoreCase);
    private string? _targetFilter;
    private IProgress<ExecutionEvent>? _events;

    public PipelineFixture(EnvironmentConfig? environment = null)
    {
        _environment = environment ?? new EnvironmentConfig("test");
        _inputs = new Dictionary<string, object?>(_environment.Inputs, StringComparer.Ordinal);
        _providerConfigs = [.. _environment.SecretProviders];
        foreach (var target in _environment.Targets)
            WithTarget(target);
    }

    public PipelineFixture WithTarget(TargetHost target, Action<TargetFixture>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        var fixture = new TargetFixture(_transport.AddHost(target));
        _targets.Add(target.Id, fixture);
        configure?.Invoke(fixture);
        return this;
    }

    public PipelineFixture WithInput(string name, object? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _inputs[name] = value;
        return this;
    }

    /// <summary>Restricts subsequent runs by target ID or address glob. Pass null to clear the filter.</summary>
    public PipelineFixture WithTargetFilter(string? targetFilter)
    {
        _targetFilter = targetFilter;
        return this;
    }

    /// <summary>Receives events from subsequent plan and apply runs, including apply preflight.</summary>
    public PipelineFixture WithEvents(IProgress<ExecutionEvent>? events)
    {
        _events = events;
        return this;
    }

    public PipelineFixture WithSecret(SecretRef reference, string value)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(value);
        if (_providerConfigs.Any(provider =>
                string.Equals(provider.Id, reference.Provider, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(provider.Id, reference.Provider, StringComparison.Ordinal)))
        {
            throw new ArgumentException("Secret provider IDs must use consistent casing.", nameof(reference));
        }
        if (!_secrets.TryGetValue(reference.Provider, out var values))
            _secrets.Add(reference.Provider, values = new());
        values[(reference.Key, reference.Version)] = Encoding.UTF8.GetBytes(value);
        if (!_providerConfigs.Any(provider => provider.Id == reference.Provider))
            _providerConfigs.Add(new SecretProviderConfig(reference.Provider, "memory"));
        return this;
    }

    public TargetFixture Target(string id) =>
        _targets.TryGetValue(id, out var fixture)
            ? fixture
            : throw new KeyNotFoundException($"Target '{id}' does not exist in the fixture.");

    public Task<PlanResult> PlanAsync(Pipeline pipeline, CancellationToken cancellationToken = default) =>
        PlanAsync(_ => pipeline, cancellationToken);

    public async Task<PlanResult> PlanAsync(Func<IReadOnlyDictionary<string, object?>, Pipeline> factory,
        CancellationToken cancellationToken = default)
    {
        var (engine, request, secretValues) = CreateRun(factory, cancellationToken);
        var before = SnapshotCommandFailures();
        var result = await engine.PlanAsync(request, _events, cancellationToken).ConfigureAwait(false);
        return result with { Diagnostics = IncludeCommandFailures(result.Diagnostics, before, secretValues) };
    }

    public Task<ApplyResult> ApplyAsync(Pipeline pipeline, CancellationToken cancellationToken = default) =>
        ApplyAsync(_ => pipeline, cancellationToken);

    public async Task<ApplyResult> ApplyAsync(Func<IReadOnlyDictionary<string, object?>, Pipeline> factory,
        CancellationToken cancellationToken = default)
    {
        var (engine, request, secretValues) = CreateRun(factory, cancellationToken);
        var before = SnapshotCommandFailures();
        var result = await engine.ApplyAsync(request, _events, cancellationToken).ConfigureAwait(false);
        return result with { Diagnostics = IncludeCommandFailures(result.Diagnostics, before, secretValues) };
    }

    /// <summary>Applies twice to the same target state and requires no changes, failures, or recoveries on the second apply.</summary>
    public Task<ApplyResult> AssertIdempotentAsync(Pipeline pipeline, CancellationToken cancellationToken = default) =>
        AssertIdempotentAsync(_ => pipeline, cancellationToken);

    public async Task<ApplyResult> AssertIdempotentAsync(Func<IReadOnlyDictionary<string, object?>, Pipeline> factory,
        CancellationToken cancellationToken = default)
    {
        (await ApplyAsync(factory, cancellationToken).ConfigureAwait(false)).AssertSucceeded();
        var second = (await ApplyAsync(factory, cancellationToken).ConfigureAwait(false)).AssertSucceeded();
        var unexpected = second.Steps.FirstOrDefault(step =>
            step.Outcome is StepOutcome.Changed or StepOutcome.Failed or StepOutcome.Recovered);
        if (unexpected is not null)
            throw new InvalidOperationException(
                $"The second apply was not idempotent. Target '{unexpected.TargetId}', step '{string.Join(" / ", unexpected.Path)}' had outcome {unexpected.Outcome}.");

        return second;
    }

    private Dictionary<string, (int Unhandled, int FailedPredicates)> SnapshotCommandFailures() =>
        _targets.ToDictionary(entry => entry.Key,
            entry => (entry.Value.UnhandledCommandCount, entry.Value.FailedPredicateCount), StringComparer.Ordinal);

    private IReadOnlyList<Diagnostic> IncludeCommandFailures(IReadOnlyList<Diagnostic> diagnostics,
        Dictionary<string, (int Unhandled, int FailedPredicates)> before, IReadOnlyList<ReadOnlyMemory<byte>> secretValues)
    {
        List<Diagnostic> failures = [];
        foreach (var (id, counts) in before)
        {
            var missing = _targets[id].UnhandledCommandCount - counts.Unhandled;
            if (missing > 0)
                failures.Add(new Diagnostic("UNHANDLED_COMMAND", DiagnosticSeverity.Error,
                    $"Target '{id}' received {missing} unhandled command(s). Configure responses with WithCommandResponse."));
            var failedPredicates = _targets[id].FailedPredicateCount - counts.FailedPredicates;
            if (failedPredicates > 0)
                failures.Add(new Diagnostic("COMMAND_PREDICATE_FAILED", DiagnosticSeverity.Error,
                    $"Target '{id}' had {failedPredicates} command response predicate exception(s). Check predicates registered with WithCommandResponse or WithCommandResponses."));
        }
        if (failures.Count == 0)
            return diagnostics;

        // The engine's run redactor has already been disposed. Register copies of the
        // run's secret snapshot while formatting the supplemental diagnostics.
        var redactor = new SecretRedactor();
        List<SecretLease> leases = [];
        List<IDisposable> registrations = [];
        try
        {
            foreach (var value in secretValues)
            {
                var lease = new SecretLease(value.ToArray());
                leases.Add(lease);
                registrations.Add(redactor.Register(lease));
            }
            return [.. diagnostics, .. failures.Select(failure => failure with { Message = redactor.Redact(failure.Message) })];
        }
        finally
        {
            foreach (var registration in registrations)
                registration.Dispose();
            foreach (var lease in leases)
                lease.Dispose();
        }
    }

    private (GantryEngine Engine, EngineRequest Request, IReadOnlyList<ReadOnlyMemory<byte>> SecretValues) CreateRun(
        Func<IReadOnlyDictionary<string, object?>, Pipeline> factory, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(factory);
        cancellationToken.ThrowIfCancellationRequested();
        var environment = _environment with
        {
            Targets = _targets.Values.Select(fixture => fixture.Target).ToArray(),
            Inputs = new ReadOnlyDictionary<string, object?>(new Dictionary<string, object?>(_inputs, StringComparer.Ordinal)),
            SecretProviders = _providerConfigs.ToArray()
        };
        var secretSnapshot = _secrets.Select(entry => (entry.Key,
            Values: new Dictionary<(string Key, string Version), ReadOnlyMemory<byte>>(entry.Value))).ToArray();
        var resolver = new CompositeSecretResolver(secretSnapshot.Select(entry =>
            new InMemorySecretProvider(entry.Key, entry.Values)));
        var secretValues = secretSnapshot.SelectMany(entry => entry.Values.Values).ToArray();
        var pipeline = factory(environment.Inputs);
        ArgumentNullException.ThrowIfNull(pipeline);
        return (new GantryEngine(_transport, resolver), new EngineRequest(pipeline, environment) { TargetFilter = _targetFilter }, secretValues);
    }
}
