using System.Text.Json;
using System.Text.Json.Serialization;
using Gantry.Engine;
using Spectre.Console;
using Spectre.Console.Cli;
using YamlDotNet.Core;

namespace Gantry.Cli;

internal static class ScaffoldCommands
{
    public static void Configure(IConfigurator config, string[] args, IAnsiConsole console, TextWriter output,
        HttpClient? http)
    {
        var runtime = new ScaffoldRuntime(console, output, http);
        config.AddCommand<InitCommand>("init").WithDescription("Create a Gantry solution.").WithData(runtime);
        config.AddBranch("new", branch =>
        {
            branch.SetDescription("Create a project or module.");
            branch.AddCommand<NewProjectCommand>("project").WithDescription("Create and register a project.").WithData(runtime);
            branch.AddCommand<NewModuleCommand>("module").WithDescription("Create a reusable module.").WithData(runtime);
        });
        config.AddCommand<AddCommand>("add").WithDescription("Add project templates, agent skills or a NuGet package to the solution.")
            .WithData(runtime);
        config.AddCommand<TemplatesCommand>("templates").WithDescription("List available project templates.")
            .WithData(runtime);

        if (args is ["init" or "new" or "add" or "templates", ..] && args.Contains("--json", StringComparer.Ordinal))
        {
            var command = args is ["new", "project" or "module", ..] ? $"new {args[1]}" : args[0];
            config.SetExceptionHandler((_, _) => runtime.Fail(command, true,
                $"Invalid command arguments. Run 'gantry {command} --help' for its accepted options."));
        }
    }
}

internal sealed class InitOptions : CommandSettings
{
    [CommandArgument(0, "[DIRECTORY]")]
    public string? Directory { get; init; }

    [CommandOption("--name <NAME>")]
    public string? Name { get; init; }

    [CommandOption("--force")]
    [System.ComponentModel.Description("Reset starter scaffold files if no additional project entries or directories exist.")]
    public bool Force { get; init; }

    [CommandOption("--template <TEMPLATES>")]
    [System.ComponentModel.Description("Project template names, separated by commas or supplied with repeated options.")]
    public string[] Templates { get; init; } = [];

    [CommandOption("--skills")]
    [System.ComponentModel.Description("Install the bundled agent skills in .agents/skills.")]
    public bool Skills { get; init; }

    [CommandOption("--json")]
    public bool Json { get; init; }
}

internal class NewProjectOptions : SolutionOptions
{
    [CommandArgument(0, "<NAME>")]
    public string Name { get; init; } = "";

    [CommandOption("--force")]
    public bool Force { get; init; }
}

internal sealed class NewModuleOptions : NewProjectOptions
{
    [CommandOption("--folder")]
    public bool Folder { get; init; }
}

internal sealed class AddOptions : SolutionOptions
{
    [CommandArgument(0, "[PACKAGE]")]
    public string? Package { get; init; }

    [CommandOption("--version <VERSION>")]
    public string? Version { get; init; }

    [CommandOption("--template <TEMPLATES>")]
    [System.ComponentModel.Description("Project template names, separated by commas or supplied with repeated options.")]
    public string[] Templates { get; init; } = [];

    [CommandOption("--skills")]
    [System.ComponentModel.Description("Install the bundled agent skills in .agents/skills.")]
    public bool Skills { get; init; }
}

internal sealed class TemplatesOptions : CommandSettings
{
    [CommandOption("--json")]
    public bool Json { get; init; }
}

internal sealed class InitCommand : AsyncCommand<InitOptions>
{
    public override Task<int> ExecuteAsync(CommandContext context, InitOptions settings, CancellationToken cancellationToken)
    {
        var runtime = (ScaffoldRuntime)context.Data!;
        return runtime.Run("init", settings.Json, () => Task.FromResult(runtime.Init(settings, cancellationToken)), cancellationToken);
    }
}

internal sealed class NewProjectCommand : AsyncCommand<NewProjectOptions>
{
    public override Task<int> ExecuteAsync(CommandContext context, NewProjectOptions settings, CancellationToken cancellationToken)
    {
        var runtime = (ScaffoldRuntime)context.Data!;
        return runtime.Run("new project", settings.Json, () => Task.FromResult(runtime.NewProject(settings, cancellationToken)), cancellationToken);
    }
}

internal sealed class NewModuleCommand : AsyncCommand<NewModuleOptions>
{
    public override Task<int> ExecuteAsync(CommandContext context, NewModuleOptions settings, CancellationToken cancellationToken)
    {
        var runtime = (ScaffoldRuntime)context.Data!;
        return runtime.Run("new module", settings.Json, () => Task.FromResult(runtime.NewModule(settings, cancellationToken)), cancellationToken);
    }
}

internal sealed class AddCommand : AsyncCommand<AddOptions>
{
    public override Task<int> ExecuteAsync(CommandContext context, AddOptions settings, CancellationToken cancellationToken)
    {
        var runtime = (ScaffoldRuntime)context.Data!;
        return runtime.Run("add", settings.Json, () => runtime.AddAsync(settings, cancellationToken), cancellationToken);
    }
}

internal sealed class TemplatesCommand : AsyncCommand<TemplatesOptions>
{
    public override Task<int> ExecuteAsync(CommandContext context, TemplatesOptions settings, CancellationToken cancellationToken)
    {
        var runtime = (ScaffoldRuntime)context.Data!;
        return runtime.Run("templates", settings.Json, () => Task.FromResult(ScaffoldRuntime.ListTemplates()), cancellationToken);
    }
}

internal sealed partial class ScaffoldRuntime(IAnsiConsole console, TextWriter output, HttpClient? http)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public async Task<int> Run(string command, bool json, Func<Task<ScaffoldResult>> execute,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await execute();
            if (json)
                output.WriteLine(JsonSerializer.Serialize(new { command, success = true, result }, JsonOptions));
            else
            {
                console.MarkupLine($"[green]{Markup.Escape(result.Message)}[/]");
                foreach (var file in result.Files)
                    console.WriteLine($"  {file}");
                foreach (var template in result.Templates ?? [])
                    console.WriteLine($"  {template.Name} ({template.Language})  {template.Description}");
                foreach (var step in result.NextSteps ?? [])
                    console.WriteLine($"  {step}");
            }
            return 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 130;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or SolutionLoadException or CliDiagnosticException or YamlException or
            HttpRequestException or JsonException or TaskCanceledException)
        {
            return Fail(command, json, exception.Message);
        }
    }

    public int Fail(string command, bool json, string message)
    {
        if (json)
            output.WriteLine(JsonSerializer.Serialize(new { command, success = false, error = message }, JsonOptions));
        else
            console.MarkupLine($"[red]Gantry {command}: {Markup.Escape(message)}[/]");
        return 1;
    }
}

internal sealed record ScaffoldResult(string Message, string? Directory, string[] Files, string[]? NextSteps = null,
    string? Package = null, string? Version = null, ProjectTemplateInfo[]? Templates = null);
