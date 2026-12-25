using System.Text.Json;
using System.Text.Json.Serialization;
using Gantry.Engine;
using Gantry.Host;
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
        config.AddBranch("add", branch =>
        {
            branch.SetDescription("Add a project, module, package, template or bundled skills.");
            branch.AddAsyncDelegate<AddProjectOptions>("project", (_, settings, token) =>
                runtime.Run("add project", settings.Json, () => Task.FromResult(runtime.AddProject(settings, token)), token))
                .WithDescription("Create and register a project.");
            branch.AddAsyncDelegate<AddModuleOptions>("module", (_, settings, token) =>
                runtime.Run("add module", settings.Json, () => Task.FromResult(runtime.AddModule(settings, token)), token))
                .WithDescription("Create a reusable module.");
            branch.AddAsyncDelegate<AddPackageOptions>("package", (_, settings, token) =>
                runtime.Run("add package", settings.Json, () => runtime.AddPackageAsync(settings, token), token))
                .WithDescription("Add or update a NuGet package reference in the solution host.");
            branch.AddAsyncDelegate<AddTemplateOptions>("template", (_, settings, token) =>
                runtime.Run("add template", settings.Json, () => runtime.AddTemplatesAsync(settings, token), token))
                .WithDescription("Add one or more project templates.");
            branch.AddAsyncDelegate<AddSkillsOptions>("skills", (_, settings, token) =>
                runtime.Run("add skills", settings.Json, () => Task.FromResult(runtime.AddSkills(settings, token)), token))
                .WithDescription("Install the bundled agent skills in .agents/skills.");
        });
        config.AddCommand<TemplatesCommand>("templates")
            .WithDescription("List available project templates or refresh the local cache.")
            .WithData(runtime);

        if (args is ["init" or "add" or "templates", ..] && CliArguments.RequestsJson(args))
        {
            var command = args switch
            {
                ["add", "project" or "module" or "package" or "template" or "skills", ..] => $"add {args[1]}",
                ["templates", "update", ..] => "templates update",
                _ => args[0]
            };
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

internal class AddProjectOptions : SolutionOptions
{
    [CommandArgument(0, "<NAME>")]
    public string Name { get; init; } = "";

    [CommandOption("--force")]
    public bool Force { get; init; }
}

internal sealed class AddModuleOptions : AddProjectOptions
{
    [CommandOption("--folder")]
    public bool Folder { get; init; }
}

internal sealed class AddPackageOptions : SolutionOptions
{
    [CommandArgument(0, "<NAME>")]
    [System.ComponentModel.Description("NuGet package ID.")]
    public string Name { get; init; } = "";

    [CommandOption("--version <VERSION>")]
    [System.ComponentModel.Description("NuGet package version. Without this option, prefer the latest stable version.")]
    public string? Version { get; init; }
}

internal sealed class AddTemplateOptions : SolutionOptions
{
    [CommandArgument(0, "<TEMPLATES>")]
    [System.ComponentModel.Description("Project template names separated by commas. Run 'gantry templates' to see available names.")]
    public string Templates { get; init; } = "";
}

internal sealed class AddSkillsOptions : SolutionOptions;

internal sealed class TemplatesOptions : CommandSettings
{
    [CommandArgument(0, "[ACTION]")]
    [System.ComponentModel.Description("Use 'update' to download and verify templates for this Gantry version.")]
    public string? Action { get; init; }

    [CommandOption("--json")]
    public bool Json { get; init; }

    public override ValidationResult Validate() => Action is null or "update"
        ? ValidationResult.Success()
        : ValidationResult.Error("The supported action is 'update'.");
}

internal sealed class InitCommand : AsyncCommand<InitOptions>
{
    public override Task<int> ExecuteAsync(CommandContext context, InitOptions settings, CancellationToken cancellationToken)
    {
        var runtime = (ScaffoldRuntime)context.Data!;
        return runtime.Run("init", settings.Json, () => runtime.InitAsync(settings, cancellationToken), cancellationToken);
    }
}

internal sealed class TemplatesCommand : AsyncCommand<TemplatesOptions>
{
    public override Task<int> ExecuteAsync(CommandContext context, TemplatesOptions settings, CancellationToken cancellationToken)
    {
        var runtime = (ScaffoldRuntime)context.Data!;
        if (settings.Action == "update")
            return runtime.Run("templates update", settings.Json, () => runtime.UpdateTemplatesAsync(cancellationToken), cancellationToken);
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
            HttpRequestException or JsonException or TaskCanceledException or InvalidDataException)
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
