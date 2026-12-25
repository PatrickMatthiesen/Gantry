using System.Text.Json;
using System.Text.Json.Serialization;
using Gantry.Core.Abstractions;
using Gantry.Core.Model;
using Gantry.Host;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Gantry.Cli;

internal static class DiscoveryCommands
{
    public static void Configure(IConfigurator config, string[] args, IAnsiConsole console, TextWriter output)
    {
        var runtime = new DiscoveryRuntime(console, output);
        config.AddDelegate<DiscoveryOptions>("modules", (_, settings, _) => runtime.Modules(settings.Json))
            .WithDescription("List first-party Gantry modules and operations.");
        config.AddDelegate<DiscoveryDocsOptions>("docs", (_, settings, _) => runtime.Docs(settings.Operation, settings.Json))
            .WithDescription("Show the C# API and behavior of a Gantry operation.");
        config.AddDelegate<DiscoveryOptions>("capabilities", (_, settings, _) => runtime.Capabilities(settings.Json))
            .WithDescription("Show Gantry platforms, transports, and execution capabilities.");
        config.AddDelegate<DiscoverySchemaOptions>("schema", (_, settings, _) => runtime.Schema(settings.Name, settings.Json))
            .WithDescription("Print a JSON Schema for Gantry configuration.");
        config.AddDelegate<DiscoveryCompletionOptions>("completion", (_, settings, _) => runtime.Completion(settings.Shell, settings.Json))
            .WithDescription("Generate shell completions for Gantry.");

        if (args is [("modules" or "docs" or "capabilities" or "schema" or "completion") and var command, ..] &&
            CliArguments.RequestsJson(args))
        {
            config.SetExceptionHandler((_, _) => runtime.Error(command, true, "CLI_ARGUMENTS_INVALID",
                $"Invalid command arguments. Run 'gantry {command} --help'."));
        }
    }
}

internal class DiscoveryOptions : CommandSettings
{
    [CommandOption("--json")]
    public bool Json { get; init; }
}

internal sealed class DiscoveryDocsOptions : DiscoveryOptions
{
    [CommandArgument(0, "<OPERATION>")]
    public string Operation { get; init; } = "";
}

internal sealed class DiscoverySchemaOptions : DiscoveryOptions
{
    [CommandArgument(0, "[NAME]")]
    public string Name { get; init; } = "solution";
}

internal sealed class DiscoveryCompletionOptions : DiscoveryOptions
{
    [CommandArgument(0, "<SHELL>")]
    public string Shell { get; init; } = "";
}

internal sealed class DiscoveryRuntime(IAnsiConsole console, TextWriter output)
{
    private const int SchemaVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private static readonly JsonSerializerOptions SchemaOptions = new(JsonOptions) { WriteIndented = true };

    public int Modules(bool json)
    {
        if (json)
        {
            var modules = DiscoveryCatalog.Modules.Select(module => new
            {
                module.Id, module.Package, module.Namespace, module.Platforms, module.Summary,
                Operations = module.Operations.Select(module.LookupName)
            });
            return Write("modules", new { modules });
        }

        foreach (var module in DiscoveryCatalog.Modules)
        {
            console.WriteLine($"{module.Id} ({module.Package}) [{string.Join(", ", module.Platforms)}]");
            console.WriteLine($"  {module.Summary}");
            console.WriteLine($"  {string.Join(", ", module.Operations.Select(module.LookupName))}");
            if (module.InstallCommand is { } installCommand)
                console.WriteLine($"  {installCommand}");
        }
        return 0;
    }

    public int Docs(string name, bool json)
    {
        var matches = DiscoveryCatalog.FindOperations(name).ToArray();
        if (matches.Length != 1)
            return Error("docs", json, matches.Length == 0 ? "OPERATION_UNKNOWN" : "OPERATION_AMBIGUOUS",
                matches.Length == 0 ? "Unknown operation. Run 'gantry modules' for available operations." :
                "Several operations share this name. Choose " + string.Join(", ",
                    matches.Select(match => $"{match.Module.Id}.{match.Operation.Name}")) + ".");

        var (module, operation) = matches[0];
        var platforms = operation.Platforms ?? module.Platforms;
        if (json)
            return Write("docs", new
            {
                module = module.Id, module.Package, module.Namespace, platforms, operation.Name,
                operation.DeclaringType, operation.Summary, operation.Signatures, operation.Examples,
                operation.Idempotency, operation.Plan
            });

        var terminal = console.Profile.Out.Writer;
        terminal.WriteLine($"{operation.Name} ({module.Package}) [{string.Join(", ", platforms)}]");
        terminal.WriteLine($"{module.Namespace}.{operation.DeclaringType}");
        terminal.WriteLine(operation.Summary);
        foreach (var signature in operation.Signatures)
            terminal.WriteLine($"  {signature}");
        terminal.WriteLine("Idempotency");
        terminal.WriteLine($"  {operation.Idempotency}");
        terminal.WriteLine("Plan");
        terminal.WriteLine($"  {operation.Plan}");
        terminal.WriteLine("Examples");
        foreach (var example in operation.Examples)
            terminal.WriteLine($"  {example}");
        return 0;
    }

    public int Capabilities(bool json)
    {
        var platforms = Enum.GetNames<TargetOs>().Select(name => name.ToLowerInvariant()).ToArray();
        var phases = Enum.GetNames<ExecutionPhase>().Select(name => name.ToLowerInvariant()).ToArray();
        var transports = new[]
        {
            new { Name = "ssh", Package = "Gantry.Transport.Ssh", Platforms = platforms, Default = true },
            new { Name = "winrm", Package = "Gantry.Transport.WinRm", Platforms = new[] { "windows" }, Default = false }
        };
        var optionalProviders = DiscoveryCatalog.Modules
            .Where(module => module.Package.StartsWith("Gantry.Secrets.", StringComparison.Ordinal))
            .ToDictionary(module => module.Id, module => module.Package);
        string[] secretProviders = ["env", "file", .. optionalProviders.Keys];
        if (json)
            return Write("capabilities", new
            {
                platforms, phases, transports, secretProviders, optionalProviders,
                configurationSchemas = DiscoverySchemas.Names,
                completionShells = DiscoveryCompletion.Shells,
                pipelineEventSchemaVersion = JsonEventRenderer.SchemaVersion,
                metadataSource = "built-in"
            });

        console.WriteLine($"Gantry targets {string.Join(" and ", platforms)}.");
        console.WriteLine($"Execution supports {string.Join(", ", phases)}.");
        foreach (var transport in transports)
            console.WriteLine($"  {transport.Name} ({transport.Package}, {string.Join(", ", transport.Platforms)}, " +
                (transport.Default ? "default)" : "custom host registration)"));
        console.WriteLine("Built-in secret providers are env and file.");
        foreach (var (kind, package) in optionalProviders)
            console.WriteLine($"  {kind} ({package}, custom host registration)");
        console.WriteLine($"Configuration schemas cover {string.Join(", ", DiscoverySchemas.Names)}.");
        console.WriteLine($"Shell completion supports {string.Join(", ", DiscoveryCompletion.Shells)}.");
        return 0;
    }

    public int Schema(string name, bool json)
    {
        var canonicalName = DiscoverySchemas.Names.FirstOrDefault(candidate =>
            candidate.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (canonicalName is null)
            return Error("schema", json, "SCHEMA_UNKNOWN",
                $"Unknown configuration schema. Choose {string.Join(", ", DiscoverySchemas.Names)}.");

        var schema = DiscoverySchemas.Create(canonicalName);
        if (json)
            return Write("schema", new { name = canonicalName, schema });
        output.WriteLine(JsonSerializer.Serialize(schema, SchemaOptions));
        return 0;
    }

    public int Completion(string shell, bool json)
    {
        var canonicalShell = shell.ToLowerInvariant() switch
        {
            "pwsh" => "powershell",
            var name => name
        };
        if (!DiscoveryCompletion.Shells.Contains(canonicalShell, StringComparer.Ordinal))
            return Error("completion", json, "SHELL_UNKNOWN",
                $"Unknown shell. Choose {string.Join(", ", DiscoveryCompletion.Shells)}.");

        var script = DiscoveryCompletion.Script(canonicalShell);
        if (json)
            return Write("completion", new { shell = canonicalShell, script });
        output.Write(script);
        return 0;
    }

    public int Error(string command, bool json, string code, string message)
    {
        if (json)
            output.WriteLine(JsonSerializer.Serialize(new { schemaVersion = SchemaVersion, command, success = false,
                error = new { code, message } }, JsonOptions));
        else
            console.WriteLine(message);
        return 1;
    }

    private int Write(string command, object result)
    {
        output.WriteLine(JsonSerializer.Serialize(new { schemaVersion = SchemaVersion, command, success = true, result },
            JsonOptions));
        return 0;
    }
}
