using Gantry.Cli;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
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
    private readonly Dictionary<string, Func<SecretProviderConfig, ISecretProvider>> _secretProviders = new(StringComparer.Ordinal);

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
    public GantryHostBuilder AddSecretProvider(string kind, Func<SecretProviderConfig, ISecretProvider> factory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentNullException.ThrowIfNull(factory);
        _secretProviders.Add(kind, factory);
        return this;
    }

    public Task<int> RunAsync(CancellationToken cancellationToken = default) =>
        Program.WithConsoleCancellationAsync(token => RunAsync(AnsiConsole.Console, Console.Out, token), cancellationToken);

    internal Task<int> RunAsync(IAnsiConsole console, TextWriter output, CancellationToken cancellationToken = default,
        IGantryServiceFactory? serviceFactory = null)
    {
        var factory = new GantryServiceFactory(new Dictionary<string, Func<SecretProviderConfig, ISecretProvider>>(_secretProviders));
        var runtime = new CommandRuntime(serviceFactory ?? factory, factory, console, output,
            new Dictionary<string, PipelineRegistration>(_pipelines));
        return Program.RunCommandAsync(_args, runtime, console, output, cancellationToken);
    }
}
