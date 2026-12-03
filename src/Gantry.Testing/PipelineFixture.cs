using System.Collections.ObjectModel;
using System.Text;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Engine;
using Gantry.Engine.Testing;
using Gantry.Secrets;

namespace Gantry.Testing;

/// <summary>Runs pipelines against persistent in-memory targets without accessing external systems.</summary>
public sealed class PipelineFixture
{
    private readonly EnvironmentConfig _environment;
    private readonly InMemoryTargetTransport _transport = new();
    private readonly Dictionary<string, TargetFixture> _targets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, object?> _inputs;
    private readonly List<SecretProviderConfig> _providerConfigs;
    private readonly Dictionary<string, Dictionary<(string Key, string Version), ReadOnlyMemory<byte>>> _secrets =
        new(StringComparer.OrdinalIgnoreCase);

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

    public PipelineFixture WithSecret(SecretRef reference, string value)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(value);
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

    public Task<PlanResult> PlanAsync(Func<IReadOnlyDictionary<string, object?>, Pipeline> factory,
        CancellationToken cancellationToken = default)
    {
        var (engine, request) = CreateRun(factory, cancellationToken);
        return engine.PlanAsync(request, cancellationToken: cancellationToken);
    }

    public Task<ApplyResult> ApplyAsync(Pipeline pipeline, CancellationToken cancellationToken = default) =>
        ApplyAsync(_ => pipeline, cancellationToken);

    public Task<ApplyResult> ApplyAsync(Func<IReadOnlyDictionary<string, object?>, Pipeline> factory,
        CancellationToken cancellationToken = default)
    {
        var (engine, request) = CreateRun(factory, cancellationToken);
        return engine.ApplyAsync(request, cancellationToken: cancellationToken);
    }

    /// <summary>Applies twice to the same target state and requires no changes, failures, or recoveries on the second apply.</summary>
    public Task<ApplyResult> AssertIdempotentAsync(Pipeline pipeline, CancellationToken cancellationToken = default) =>
        AssertIdempotentAsync(_ => pipeline, cancellationToken);

    public async Task<ApplyResult> AssertIdempotentAsync(Func<IReadOnlyDictionary<string, object?>, Pipeline> factory,
        CancellationToken cancellationToken = default)
    {
        var (engine, request) = CreateRun(factory, cancellationToken);
        (await engine.ApplyAsync(request, cancellationToken: cancellationToken).ConfigureAwait(false)).AssertSucceeded();
        var second = (await engine.ApplyAsync(request, cancellationToken: cancellationToken).ConfigureAwait(false)).AssertSucceeded();
        var unexpected = second.Steps.FirstOrDefault(step =>
            step.Outcome is StepOutcome.Changed or StepOutcome.Failed or StepOutcome.Recovered);
        if (unexpected is not null)
            throw new InvalidOperationException(
                $"The second apply was not idempotent. Target '{unexpected.TargetId}', step '{string.Join(" / ", unexpected.Path)}' had outcome {unexpected.Outcome}.");

        return second;
    }

    private (GantryEngine Engine, EngineRequest Request) CreateRun(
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
        var resolver = new CompositeSecretResolver(_secrets.Select(entry =>
            new InMemorySecretProvider(entry.Key,
                new Dictionary<(string Key, string Version), ReadOnlyMemory<byte>>(entry.Value))));
        var pipeline = factory(environment.Inputs);
        ArgumentNullException.ThrowIfNull(pipeline);
        return (new GantryEngine(_transport, resolver), new EngineRequest(pipeline, environment));
    }
}
