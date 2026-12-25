using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Engine;
using Spectre.Console;

namespace Gantry.Host;

/// <summary>Creates a host for pipelines registered by the application.</summary>
public static class GantryHost
{
    public static GantryHostBuilder CreateBuilder(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return new GantryHostBuilder([.. args]);
    }
}

public sealed class GantryHostBuilder
{
    private readonly string[] _args;
    private readonly Dictionary<string, PipelineRegistration> _pipelines = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SecretProviderRegistration> _secretProviders = new(StringComparer.Ordinal);
    private readonly List<TargetTransportRegistration> _targetTransports = [];
    private readonly List<Func<ExecutionHistoryRecord, Task>> _historyLoggers = [];
    private bool _useDefaultSshTransport = true;

    internal GantryHostBuilder(string[] args) => _args = args;

    /// <summary>Registers a pipeline built from the effective environment inputs.</summary>
    /// <param name="name">The pipeline name used on the command line.</param>
    /// <param name="build">The factory that builds the pipeline.</param>
    /// <param name="project">The optional project folder for environment overrides.</param>
    public GantryHostBuilder AddPipeline(string name, Func<IReadOnlyDictionary<string, object?>, Pipeline> build,
        string? project = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(build);
        _pipelines.Add(name, new PipelineRegistration(project, build));
        return this;
    }

    public GantryHostBuilder AddPipeline(string name, Func<Pipeline> build, string? project = null)
    {
        ArgumentNullException.ThrowIfNull(build);
        return AddPipeline(name, _ => build(), project);
    }

    /// <summary>Registers a factory for the named kind in an environment's secretProviders list.</summary>
    /// <remarks>The optional validator runs during check and must only inspect the configuration.</remarks>
    public GantryHostBuilder AddSecretProvider(string kind, Func<SecretProviderConfig, ISecretProvider> factory,
        Func<SecretProviderConfig, SecretProviderValidationError?>? validate = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentNullException.ThrowIfNull(factory);
        _secretProviders.Add(kind, new(factory, validate));
        return this;
    }

    /// <summary>Registers a selector evaluated when a target session is opened.</summary>
    /// <remarks>The first non-null transport in registration order is used. If all selectors return null,
    /// the default SSH transport is used unless disabled. Selector and connection failures do not trigger fallback.
    /// Selectors may be invoked concurrently.</remarks>
    public GantryHostBuilder AddTargetTransport(Func<TargetHost, ITargetTransport?> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        _targetTransports.Add(new(selector));
        return this;
    }

    /// <summary>Registers a selector for deployment and for named protocol checks in ping.</summary>
    /// <remarks>Protocol names are case-insensitive. Named and unnamed selectors share registration order.</remarks>
    public GantryHostBuilder AddTargetTransport(string protocol, Func<TargetHost, ITargetTransport?> selector)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(protocol);
        ArgumentNullException.ThrowIfNull(selector);
        if (!char.IsAsciiLetter(protocol[0]) ||
            !protocol.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-'))
        {
            throw new ArgumentException(
                "A protocol must start with an ASCII letter and contain only ASCII letters, digits, dots, underscores or hyphens.",
                nameof(protocol));
        }

        _targetTransports.Add(new(selector, protocol.ToLowerInvariant()));
        return this;
    }

    /// <summary>Requires a registered target transport selector to match every opened target session.</summary>
    /// <remarks>Without a match, session opening fails without falling back to SSH.</remarks>
    public GantryHostBuilder DisableDefaultSshTransport()
    {
        _useDefaultSshTransport = false;
        return this;
    }

    /// <summary>Registers a logger that receives a sanitized record after each plan or apply.</summary>
    /// <remarks>Gantry awaits the logger even when the execution is cancelled. Logger failures are
    /// reported to stderr and do not affect the exit code.</remarks>
    public GantryHostBuilder AddHistory(Func<ExecutionHistoryRecord, Task> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _historyLoggers.Add(logger);
        return this;
    }

    public Task<int> RunAsync(CancellationToken cancellationToken = default) =>
        Program.WithConsoleCancellationAsync(token => RunAsync(AnsiConsole.Console, Console.Out, token), cancellationToken);

    internal Task<int> RunAsync(IAnsiConsole console, TextWriter output, CancellationToken cancellationToken = default,
        IGantryServiceFactory? serviceFactory = null)
    {
        var factory = new GantryServiceFactory(
            new Dictionary<string, SecretProviderRegistration>(_secretProviders),
            [.. _targetTransports], _useDefaultSshTransport);
        var runtime = new CommandRuntime(serviceFactory ?? factory, factory, console, output,
            new Dictionary<string, PipelineRegistration>(_pipelines), historyLoggers: [.. _historyLoggers]);
        return Program.RunCommandAsync(_args, runtime, factory, console, output, cancellationToken);
    }
}
