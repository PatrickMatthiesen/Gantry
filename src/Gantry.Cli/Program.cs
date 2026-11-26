using System.Collections.Concurrent;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Engine;
using Gantry.Secrets;
using Gantry.Transport.Ssh;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Gantry.Cli;

public interface IGantryServiceFactory
{
    IGantryEngine Create(EnvironmentConfig environment, bool skipSecrets);
}

public sealed class GantryServiceFactory : IGantryServiceFactory
{
    private readonly ConcurrentDictionary<(string Solution, string Environment), DemoEnvironment> _demos = new();

    public IGantryEngine Create(EnvironmentConfig environment, bool skipSecrets) =>
        new GantryEngine(new SshTargetTransport(), new ConfiguredSecrets(environment.SecretProviders), skipSecrets);

    internal (Pipeline Pipeline, IGantryEngine Engine) CreateDemo(
        string solution, EnvironmentConfig environment, Pipeline pipeline, bool skipSecrets)
    {
        var key = (Path.GetFullPath(solution), environment.Name);
        var demo = _demos.AddOrUpdate(key, _ => new DemoEnvironment(environment),
            (_, existing) => existing.MatchesInventory(environment) ? existing : new DemoEnvironment(environment));
        return (demo.PipelineFor(pipeline), demo.CreateEngine(environment, skipSecrets));
    }

    // Check never resolves secrets. Defer provider construction so it only needs the manifest.
    private sealed class ConfiguredSecrets(IReadOnlyList<SecretProviderConfig> configs) : ISecretResolver
    {
        private readonly Lazy<CompositeSecretResolver> _resolver = new(() => new(configs.Select(CreateProvider)));

        public ValueTask<SecretLease> ResolveAsync(SecretRef reference, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return _resolver.Value.ResolveAsync(reference, cancellationToken);
        }

        private static ISecretProvider CreateProvider(SecretProviderConfig config) => config.Kind switch
        {
            "env" => new EnvironmentSecretProvider(config.Id, Setting(config, "prefix", "")),
            "file" => new FileSecretProvider(config.Id, Setting(config, "rootDirectory")),
            "azureKeyVault" or "azure-key-vault" => new AzureKeyVaultSecretProvider(config.Id,
                new Uri(Setting(config, "vaultUri"), UriKind.Absolute)),
            _ => throw new ArgumentException("Unsupported secret provider kind.")
        };

        private static string Setting(SecretProviderConfig config, string key, string? fallback = null)
        {
            if (!config.Settings.TryGetValue(key, out var value) && fallback is not null)
                return fallback;
            return value as string ?? throw new ArgumentException($"Secret provider setting '{key}' must be a string.");
        }
    }
}

public static class Program
{
    private static readonly GantryServiceFactory DefaultFactory = new();

    public static async Task<int> Main(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += cancel;
        try
        {
            return await RunAsync(args, cancellationToken: cancellation.Token);
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }
    }

    public static Task<int> RunAsync(
        string[] args,
        IGantryServiceFactory? factory = null,
        IAnsiConsole? console = null,
        TextWriter? jsonOutput = null,
        CancellationToken cancellationToken = default)
    {
        var terminal = console ?? AnsiConsole.Console;
        var runtime = new CommandRuntime(factory ?? DefaultFactory, factory as GantryServiceFactory ?? DefaultFactory,
            terminal, jsonOutput ?? Console.Out);
        var app = new CommandApp();
        app.Configure(config =>
        {
            config.SetApplicationName("gantry");
            config.UseStrictParsing();
            config.Settings.Console = terminal;
            config.Settings.CancellationExitCode = 130;
            if (args is [("check" or "plan" or "apply" or "list") and var command, ..] &&
                args.Contains("--json", StringComparer.Ordinal))
            {
                config.SetExceptionHandler((_, _) =>
                {
                    new JsonEventRenderer(jsonOutput ?? Console.Out).RenderFailure(command,
                        new Diagnostic("CLI_ARGUMENTS_INVALID", DiagnosticSeverity.Error, "Invalid command arguments.",
                            Suggestion: $"Run 'gantry {command} --help' for its accepted options."), TimeSpan.Zero);
                    return 1;
                });
            }
            config.AddCommand<CheckCommand>("check").WithDescription("Validate a pipeline locally.").WithData(runtime);
            config.AddCommand<PlanCommand>("plan").WithDescription("Preview pipeline changes.").WithData(runtime);
            config.AddCommand<ApplyCommand>("apply").WithDescription("Run a pipeline.").WithData(runtime);
            config.AddCommand<ListCommand>("list").WithDescription("List solution environments and pipelines.").WithData(runtime);
        });
        return app.RunAsync(args, cancellationToken);
    }
}
