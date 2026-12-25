using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gantry.Core.Model;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Gantry.Host;

internal static class DiagnosticsCommands
{
    public static void ConfigureStatic(IConfigurator config, string[] args, IAnsiConsole console, TextWriter output)
    {
        var runtime = new DiagnosticsRuntime(console, output);
        config.AddCommand<InventoryCommand>("inventory")
            .WithDescription("Show the static target inventory and project overlays.").WithData(runtime);
        config.AddCommand<DoctorCommand>("doctor")
            .WithDescription("Check the solution and local .NET SDK and SSH prerequisites.").WithData(runtime);
        if (args is [("inventory" or "doctor") and var command, ..] &&
            CliArguments.RequestsJson(args))
        {
            config.SetExceptionHandler((_, _) => runtime.ArgumentError(command));
        }
    }

    public static void ConfigurePing(IConfigurator config, string[] args, IAnsiConsole console, TextWriter output,
        SelectingTargetTransport transport,
        Func<CancellationToken, Task<(int? ExitCode, Diagnostic? Diagnostic)>>? launchPing)
    {
        var runtime = new DiagnosticsRuntime(console, output, transport, launchPing);
        config.AddCommand<PingCommand>("ping")
            .WithDescription("Test deployment transports for explicitly selected targets.").WithData(runtime);
        if (args is ["ping", ..] && CliArguments.RequestsJson(args))
            config.SetExceptionHandler((_, _) => runtime.ArgumentError("ping"));
    }
}

internal class DiagnosticsOptions : SolutionOptions
{
    [CommandOption("--env <NAME>")]
    public string? Environment { get; init; }

    [CommandOption("--target <GLOB>")]
    public string? Target { get; init; }

    [CommandOption("--project <NAME>")]
    [Description("Select the effective inventory for this project overlay.")]
    public string? Project { get; init; }
}

internal sealed class InventoryOptions : DiagnosticsOptions
{
    [CommandOption("--graph")]
    [Description("Show group memberships and configured SSH routes per inventory view.")]
    public bool Graph { get; init; }
}

internal sealed class DoctorOptions : DiagnosticsOptions
{
    [CommandOption("--offline")]
    [Description("Skip default SSH identity and host key pin checks.")]
    public bool Offline { get; init; }
}

internal sealed class InventoryCommand : AsyncCommand<InventoryOptions>
{
    public override Task<int> ExecuteAsync(CommandContext context, InventoryOptions settings, CancellationToken cancellationToken) =>
        ((DiagnosticsRuntime)context.Data!).RunAsync("inventory", settings, cancellationToken);
}

internal sealed class DoctorCommand : AsyncCommand<DoctorOptions>
{
    public override Task<int> ExecuteAsync(CommandContext context, DoctorOptions settings, CancellationToken cancellationToken) =>
        ((DiagnosticsRuntime)context.Data!).RunAsync("doctor", settings, cancellationToken);
}

internal sealed class PingCommand : AsyncCommand<DiagnosticsOptions>
{
    public override Task<int> ExecuteAsync(CommandContext context, DiagnosticsOptions settings, CancellationToken cancellationToken) =>
        ((DiagnosticsRuntime)context.Data!).RunAsync("ping", settings, cancellationToken);
}

internal sealed partial class DiagnosticsRuntime
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private int Render(string command, bool json, int exitCode, string? solution, string? environment,
        object? result, IReadOnlyList<DiagnosticsCheck> checks, Action? writeResult = null)
    {
        var mode = command == "ping" ? "transport" : "static";
        if (json)
        {
            output.WriteLine(JsonSerializer.Serialize(new
            {
                command, mode, success = exitCode == 0, solution, environment, result, checks
            }, JsonOptions));
        }
        else
        {
            if (environment is not null)
                console.WriteLine($"{solution} / {environment} ({mode})");
            writeResult?.Invoke();
            foreach (var check in checks)
            {
                var scope = check.Project is null ? check.Target : $"{check.Project}/{check.Target}";
                var protocol = check.Protocol is null ? "" : $" [{check.Protocol}]";
                var location = check.Source is null ? "" : $" ({check.Source}{(check.Line is { } line ? $":{line}" : "")})";
                console.WriteLine($"  [{check.Status}] {check.Code}{(scope is null ? "" : $" {scope}")}{protocol}: {check.Message}{location}");
            }
        }
        return exitCode;
    }

    private void WriteInventory(IEnumerable<InventorySnapshot> views, bool graph)
    {
        foreach (var view in views)
        {
            console.WriteLine(view.Project is null ? "  Environment inventory" : $"  Project overlay {view.Project}");
            if (view.Targets.Length == 0)
                console.WriteLine("    (no targets)");
            foreach (var target in view.Targets)
            {
                var groups = target.Groups.Count == 0 || graph ? "" : $" [{string.Join(", ", target.Groups)}]";
                console.WriteLine($"    {target.Id}  {target.Address} port {target.Port}  {target.Os}{groups}");
                if (target.PackageManager is { } packageManager)
                    console.WriteLine($"      Package manager: {packageManager}");
                if (target.RequiredProtocols.Count != 0)
                    console.WriteLine($"      Required protocols: {string.Join(", ", target.RequiredProtocols)}");
                if (target.Proxy is { } proxy)
                    console.WriteLine($"      SSH via {proxy.Id} [{proxy.Kind}, {proxy.Host} port {proxy.Port}]");
                else if (target.UnresolvedProxy is { } unresolved)
                    console.WriteLine($"      SSH via unresolved proxy {unresolved}");
            }
            foreach (var group in view.Groups ?? [])
                console.WriteLine($"    Group {group.Name}: {string.Join(", ", group.Targets)}");
        }
    }

    internal int ArgumentError(string command) => Render(command, true, 1, null, null, null,
        [new("CLI_ARGUMENTS_INVALID", "error", $"Invalid command arguments. Run 'gantry {command} --help'.")]);
}

internal sealed record DiagnosticsCheck(string Code, string Status, string Message,
    string? Target = null, string? Project = null, string? Source = null, int? Line = null,
    string? Protocol = null, bool? Selected = null);

internal sealed record InventorySnapshot(string? Project, InventoryTarget[] Targets, InventoryGroup[]? Groups);
internal sealed record InventoryTarget(string Id, string Address, int Port, string Os, bool Elevate,
    IReadOnlyList<string> Groups, IReadOnlyList<string> RequiredProtocols, InventoryProxy? Proxy, string? UnresolvedProxy,
    string? PackageManager);
internal sealed record InventoryGroup(string Name, string[] Targets);
internal sealed record InventoryProxy(string Id, string Kind, string Host, int Port);
