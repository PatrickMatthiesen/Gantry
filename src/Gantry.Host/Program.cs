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
        CancellationToken cancellationToken = default,
        Func<CancellationToken, Task<(int? ExitCode, Diagnostic? Diagnostic)>>? launchPing = null)
    {
        var terminal = console ?? AnsiConsole.Console;
        var output = jsonOutput ?? Console.Out;
        var hostFactory = factory as GantryServiceFactory ?? DefaultFactory;
        var runtime = new CommandRuntime(factory ?? DefaultFactory, hostFactory, terminal, output);
        return RunCommandAsync(args, runtime, hostFactory, terminal, output, cancellationToken, configure, launchPing);
    }

    internal static Task<int> RunCommandAsync(string[] args, CommandRuntime runtime, GantryServiceFactory hostFactory,
        IAnsiConsole terminal, TextWriter output, CancellationToken cancellationToken, Action<IConfigurator>? configure = null,
        Func<CancellationToken, Task<(int? ExitCode, Diagnostic? Diagnostic)>>? launchPing = null)
    {
        var app = new CommandApp();
        app.Configure(config =>
        {
            config.SetApplicationName("gantry");
            config.UseStrictParsing();
            config.Settings.Console = terminal;
            config.Settings.CancellationExitCode = 130;
            if (args is [("check" or "plan" or "apply" or "list" or "show") and var command, ..] &&
                CliArguments.RequestsJson(args))
            {
                config.SetExceptionHandler((_, _) =>
                {
                    new JsonEventRenderer(output).RenderFailure(command,
                        new Diagnostic("CLI_ARGUMENTS_INVALID", DiagnosticSeverity.Error, "Invalid command arguments.",
                            Suggestion: $"Run 'gantry {command} --help' for its accepted options."), TimeSpan.Zero);
                    return 1;
                });
            }
            config.AddCommand<CheckCommand>("check").WithDescription("Run the trusted solution host locally and validate pipelines without connecting to targets. Use --all to check every pipeline and environment.").WithData(runtime);
            config.AddCommand<ShowCommand>("show").WithDescription("Show the resolved pipeline and its targets.").WithData(runtime);
            config.AddCommand<PlanCommand>("plan").WithDescription("Preview changes on live targets. Specify a pipeline by name or with --pipeline <NAME>.").WithData(runtime);
            config.AddCommand<ApplyCommand>("apply").WithDescription("Review and apply changes. Specify a pipeline by name or with --pipeline <NAME>.").WithData(runtime);
            config.AddCommand<ListCommand>("list").WithDescription("List the solution, its environments, and registered pipelines by project.").WithData(runtime);
            DiagnosticsCommands.ConfigurePing(config, args, terminal, output, hostFactory.CreateTargetTransport(), launchPing);
            configure?.Invoke(config);
        });
        return app.RunAsync(args, cancellationToken);
    }
}
