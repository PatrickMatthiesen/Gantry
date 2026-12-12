using Gantry.Core.Model;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Gantry.Cli;

public static class Program
{
    private static readonly GantryServiceFactory DefaultFactory = new();

    public static Task<int> Main(string[] args) =>
        WithConsoleCancellationAsync(token => RunAsync(args, cancellationToken: token));

    internal static async Task<int> WithConsoleCancellationAsync(
        Func<CancellationToken, Task<int>> run, CancellationToken cancellationToken = default)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ConsoleCancelEventHandler cancel = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += cancel;
        try
        {
            return await run(cancellation.Token);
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
        CancellationToken cancellationToken = default) =>
        RunWithConfigurationAsync(args, null, factory, console, jsonOutput, cancellationToken);

    internal static Task<int> RunWithConfigurationAsync(
        string[] args,
        Action<IConfigurator>? configure,
        IGantryServiceFactory? factory = null,
        IAnsiConsole? console = null,
        TextWriter? jsonOutput = null,
        CancellationToken cancellationToken = default)
    {
        var terminal = console ?? AnsiConsole.Console;
        var output = jsonOutput ?? Console.Out;
        var runtime = new CommandRuntime(factory ?? DefaultFactory, factory as GantryServiceFactory ?? DefaultFactory,
            terminal, output);
        return RunCommandAsync(args, runtime, terminal, output, cancellationToken, configure);
    }

    internal static Task<int> RunCommandAsync(string[] args, CommandRuntime runtime, IAnsiConsole terminal,
        TextWriter output, CancellationToken cancellationToken, Action<IConfigurator>? configure = null)
    {
        var app = new CommandApp();
        app.Configure(config =>
        {
            config.SetApplicationName("gantry");
            config.UseStrictParsing();
            config.Settings.Console = terminal;
            config.Settings.CancellationExitCode = 130;
            if (args is [("check" or "plan" or "apply" or "list" or "show") and var command, ..] &&
                args.Contains("--json", StringComparer.Ordinal))
            {
                config.SetExceptionHandler((_, _) =>
                {
                    new JsonEventRenderer(output).RenderFailure(command,
                        new Diagnostic("CLI_ARGUMENTS_INVALID", DiagnosticSeverity.Error, "Invalid command arguments.",
                            Suggestion: $"Run 'gantry {command} --help' for its accepted options."), TimeSpan.Zero);
                    return 1;
                });
            }
            config.AddCommand<CheckCommand>("check").WithDescription("Validate a pipeline locally, or use --all to check every pipeline and environment.").WithData(runtime);
            config.AddCommand<ShowCommand>("show").WithDescription("Show the resolved pipeline and its targets.").WithData(runtime);
            config.AddCommand<PlanCommand>("plan").WithDescription("Preview changes on live targets. Specify a pipeline by name or with --pipeline <NAME>.").WithData(runtime);
            config.AddCommand<ApplyCommand>("apply").WithDescription("Review and apply changes. Specify a pipeline by name or with --pipeline <NAME>.").WithData(runtime);
            config.AddCommand<ListCommand>("list").WithDescription("List solution environments and pipelines.").WithData(runtime);
            configure?.Invoke(config);
        });
        return app.RunAsync(args, cancellationToken);
    }
}
