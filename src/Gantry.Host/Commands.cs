using System.Diagnostics;
using System.Xml;
using System.Xml.Linq;
using Gantry.Cli.Pipelines;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Engine;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Gantry.Cli;

internal class SolutionOptions : CommandSettings
{
    [CommandOption("--solution <PATH>")]
    public string? Solution { get; init; }

    [CommandOption("--json")]
    public bool Json { get; init; }

    [CommandOption("--demo")]
    public bool Demo { get; init; }
}

internal class PipelineOptions : SolutionOptions
{
    [CommandOption("--env <NAME>")]
    public string? Environment { get; init; }

    [CommandArgument(0, "[PIPELINE]")]
    public string? PipelineArgument { get; init; }

    [CommandOption("--pipeline <NAME>")]
    public string? Pipeline { get; init; }

    [CommandOption("--target <GLOB>")]
    public string? Target { get; init; }
}

internal sealed class ShowOptions : PipelineOptions;

internal sealed class CheckOptions : PipelineOptions
{
    [CommandOption("--explain")]
    public bool Explain { get; init; }
}

internal sealed class PlanOptions : PipelineOptions
{
    [CommandOption("--skip-secrets")]
    public bool SkipSecrets { get; init; }
}

internal sealed class ApplyOptions : PipelineOptions
{
    [CommandOption("--yes")]
    public bool Yes { get; init; }
}

internal sealed class CheckCommand : AsyncCommand<CheckOptions>
{
    public override Task<int> ExecuteAsync(CommandContext context, CheckOptions settings, CancellationToken cancellationToken) =>
        ((CommandRuntime)context.Data!).RunAsync(ExecutionPhase.Check, settings, cancellationToken);
}

internal sealed class ShowCommand : AsyncCommand<ShowOptions>
{
    public override Task<int> ExecuteAsync(CommandContext context, ShowOptions settings, CancellationToken cancellationToken) =>
        ((CommandRuntime)context.Data!).RunAsync(ExecutionPhase.Check, settings, cancellationToken);
}

internal sealed class PlanCommand : AsyncCommand<PlanOptions>
{
    public override Task<int> ExecuteAsync(CommandContext context, PlanOptions settings, CancellationToken cancellationToken) =>
        ((CommandRuntime)context.Data!).RunAsync(ExecutionPhase.Plan, settings, cancellationToken);
}

internal sealed class ApplyCommand : AsyncCommand<ApplyOptions>
{
    public override Task<int> ExecuteAsync(CommandContext context, ApplyOptions settings, CancellationToken cancellationToken) =>
        ((CommandRuntime)context.Data!).RunAsync(ExecutionPhase.Apply, settings, cancellationToken);
}

internal sealed class ListCommand : AsyncCommand<SolutionOptions>
{
    public override Task<int> ExecuteAsync(CommandContext context, SolutionOptions settings, CancellationToken cancellationToken) =>
        Task.FromResult(((CommandRuntime)context.Data!).List(settings));
}

internal sealed record PipelineRegistration(
    string? Project, Func<IReadOnlyDictionary<string, object?>, Pipeline> Build, InputSchema? Schema = null);

internal sealed class CommandRuntime(
    IGantryServiceFactory factory, GantryServiceFactory demoFactory, IAnsiConsole console, TextWriter output,
    IReadOnlyDictionary<string, PipelineRegistration>? pipelines = null)
{
    private static readonly IReadOnlyDictionary<string, PipelineRegistration> BuiltIns =
        new Dictionary<string, PipelineRegistration>(StringComparer.Ordinal)
        {
            [AdGuardRewritesPipeline.Name] = new("adguard",
                inputs => AdGuardRewritesPipeline.BuildFromInputs(new PipelineInputs(inputs)), HomelabInputs.Schema),
            [MetricsServicePipeline.Name] = new("metrics",
                inputs => MetricsServicePipeline.BuildFromInputs(new PipelineInputs(inputs)), HomelabInputs.Schema),
            [PelicanUpdatePipeline.Name] = new("pelican",
                inputs => PelicanUpdatePipeline.BuildFromInputs(new PipelineInputs(inputs)), HomelabInputs.Schema),
            [SharePointSessionPipeline.Name] = new("sharepoint",
                inputs => SharePointSessionPipeline.BuildFromInputs(new PipelineInputs(inputs)), HomelabInputs.Schema)
        };

    private readonly SolutionLoader _loader = new();

    public int List(SolutionOptions settings)
    {
        var stopwatch = Stopwatch.StartNew();
        var json = new JsonEventRenderer(output);
        var terminal = new SpectreRenderer(console);
        try
        {
            var solution = _loader.Load(CliContextResolver.ResolveSolution(settings.Solution, Directory.GetCurrentDirectory()));
            var registry = PipelineFactories(solution);
            if (settings.Json)
                json.Render(solution, registry.Keys.ToArray());
            else
                terminal.Render(solution, registry.Keys.ToArray());
            return 0;
        }
        catch (Exception exception) when (exception is CliDiagnosticException or SolutionLoadException)
        {
            var diagnostic = exception is CliDiagnosticException cli ? cli.Diagnostic : ((SolutionLoadException)exception).Diagnostic;
            if (settings.Json)
                json.RenderFailure("list", diagnostic, stopwatch.Elapsed);
            else
                terminal.Render(new CheckResult([diagnostic]), stopwatch.Elapsed);
            return 1;
        }
    }

    public async Task<int> RunAsync(ExecutionPhase phase, PipelineOptions settings, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var json = new JsonEventRenderer(output);
        var terminal = new SpectreRenderer(console);
        var progress = new ExecutionProgress(settings.Json ? json : terminal);
        var show = settings is ShowOptions;
        string? solutionDirectory = null;

        try
        {
            var solutionPath = CliContextResolver.ResolveSolution(settings.Solution, Directory.GetCurrentDirectory());
            solutionDirectory = Directory.Exists(solutionPath) ? solutionPath : Path.GetDirectoryName(solutionPath);
            var solution = _loader.Load(solutionPath);
            var resolution = CliContextResolver.ResolveEnvironment(solution, solutionPath, settings.Environment,
                Environment.GetEnvironmentVariable("GANTRY_ENV"), settings.Target);
            var environment = resolution.Environment;
            if (settings.Json)
                json.EnvironmentResolution = resolution;
            else
                terminal.RenderEnvironment(resolution);

            CliContextResolver.RequireExplicitApplyEnvironment(phase, resolution, settings.Environment is not null);
            var pipelineName = show && settings.PipelineArgument is null && settings.Pipeline is null
                ? null
                : ResolvePipeline();
            var registry = PipelineFactories(solution);
            pipelineName ??= registry.Count == 1 ? registry.Keys.Single() : ResolvePipeline();

            string ResolvePipeline() => CliContextResolver.ResolvePipeline(settings.PipelineArgument, settings.Pipeline,
                useHomelabAliases: pipelines is null);

            if (!registry.TryGetValue(pipelineName, out var registration))
                throw CliContextResolver.Unknown("PIPELINE_UNKNOWN", "pipeline", pipelineName, registry.Keys, solutionPath);

            if (registration.Project is { } project)
                environment = environment.ProjectConfigs.GetValueOrDefault(project) ?? environment;
            if (registration.Schema is { } schema)
            {
                var validated = PipelineChecker.ValidateInputs(environment, schema);
                if (!validated.IsValid)
                    return RenderDiagnostics(validated.Diagnostics);
            }
            Pipeline pipeline;
            try
            {
                pipeline = registration.Build(environment.Inputs);
                if (registration.Schema is { } registeredSchema)
                    pipeline = pipeline with { Inputs = registeredSchema };
            }
            catch (PipelineInputException exception)
            {
                return RenderFailure(PipelineChecker.InvalidInput(environment, exception.Input, exception.Message));
            }
            var request = new EngineRequest(pipeline, environment) { TargetFilter = settings.Target };
            if (show)
            {
                var check = demoFactory.Check(request, cancellationToken);
                if (!check.Succeeded)
                    return RenderDiagnostics(check.Diagnostics);

                var inspection = PipelineInspector.Inspect(request, cancellationToken);
                if (settings.Json)
                    json.Render(inspection, check.Diagnostics, stopwatch.Elapsed);
                else
                    terminal.Render(inspection, check.Diagnostics);
                return 0;
            }

            var skipSecrets = settings is PlanOptions { SkipSecrets: true };
            IGantryEngine engine;
            if (settings.Demo && phase != ExecutionPhase.Check)
            {
                (pipeline, engine) = demoFactory.CreateDemo(solutionPath, environment, pipeline, skipSecrets);
                request = request with { Pipeline = pipeline };
            }
            else
            {
                engine = factory.Create(environment, skipSecrets);
            }

            switch (phase)
            {
                case ExecutionPhase.Check:
                    return Render(await engine.CheckAsync(request, cancellationToken));
                case ExecutionPhase.Plan:
                    return RenderPlan(await engine.PlanAsync(request, progress, cancellationToken));
                default:
                    return RenderApply(await engine.ApplyAsync(request, progress, cancellationToken));
            }
        }
        catch (Exception exception) when (exception is CliDiagnosticException or SolutionLoadException)
        {
            return RenderFailure(exception is CliDiagnosticException cli ? cli.Diagnostic : ((SolutionLoadException)exception).Diagnostic);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            RenderFailure(new Diagnostic("RUN_CANCELLED", DiagnosticSeverity.Error, "Gantry cancelled the operation."));
            return 130;
        }
        catch (Exception)
        {
            return RenderFailure(new Diagnostic("RUN_FAILED", DiagnosticSeverity.Error,
                "Gantry could not complete the operation."));
        }

        int RenderFailure(Diagnostic diagnostic) => RenderDiagnostics([diagnostic]);

        int RenderDiagnostics(IReadOnlyList<Diagnostic> diagnostics) => phase switch
        {
            ExecutionPhase.Check => Render(new CheckResult(diagnostics)),
            ExecutionPhase.Plan => RenderPlan(new PlanResult([], diagnostics)),
            _ => RenderApply(new ApplyResult([], diagnostics))
        };

        int Render(CheckResult result)
        {
            var explain = settings is CheckOptions { Explain: true };
            if (show && settings.Json)
                json.RenderShowFailure(result.Diagnostics, stopwatch.Elapsed);
            else if (show)
                terminal.RenderShowFailure(result.Diagnostics, stopwatch.Elapsed);
            else if (settings.Json)
                json.Render(result, stopwatch.Elapsed, explain);
            else
                terminal.Render(result, stopwatch.Elapsed, explain, solutionDirectory);
            return result.Succeeded ? 0 : 1;
        }

        int RenderPlan(PlanResult result)
        {
            if (settings.Demo && result.Succeeded)
                result = result with { Diagnostics = [DemoNotice, .. result.Diagnostics] };
            if (settings.Json)
                json.Render(result, stopwatch.Elapsed);
            else
                terminal.Render(result, stopwatch.Elapsed);
            return result.Succeeded ? 0 : 1;
        }

        int RenderApply(ApplyResult result)
        {
            if (settings.Demo && result.Succeeded)
                result = result with { Diagnostics = [DemoNotice, .. result.Diagnostics] };
            if (settings.Json)
                json.Render(result, stopwatch.Elapsed);
            else
                terminal.Render(result, stopwatch.Elapsed, includeSteps: !progress.RenderedStep);
            return result.Succeeded ? 0 : 1;
        }
    }

    private static readonly Diagnostic DemoNotice =
        new("DEMO", DiagnosticSeverity.Info, "Demo mode uses in-memory targets.");

    private IReadOnlyDictionary<string, PipelineRegistration> PipelineFactories(SolutionManifest solution)
    {
        if (pipelines is not null)
            return pipelines;

        var result = new Dictionary<string, PipelineRegistration>(StringComparer.Ordinal);
        foreach (var project in _loader.ProjectEntries(solution))
        {
            if (!File.Exists(project.FullPath))
                throw ProjectError("PROJECT_MISSING", $"Pipeline project '{project.Declared}' does not exist.");
            if (!Path.GetExtension(project.FullPath).Equals(".csproj", StringComparison.OrdinalIgnoreCase) ||
                !DeclaresHomelabRegistry(project.FullPath))
                throw ProjectError("PROJECT_UNSUPPORTED", $"Pipeline project '{project.Declared}' has no supported Gantry registry.");

            foreach (var (name, registration) in BuiltIns)
                result.TryAdd(name, registration);

            CliDiagnosticException ProjectError(string code, string message) =>
                new(new Diagnostic(code, DiagnosticSeverity.Error, message, project.Manifest, project.Line));
        }
        return result;
    }

    internal static bool DeclaresHomelabRegistry(string projectPath)
    {
        try
        {
            var project = XDocument.Load(projectPath).Root;
            return project?.Name == "Project" &&
                project.Elements("PropertyGroup").Elements("GantryPipelineRegistry").Any(entry => entry.Value == "homelab");
        }
        catch (Exception exception) when (exception is XmlException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private sealed class ExecutionProgress(IProgress<ExecutionEvent> renderer) : IProgress<ExecutionEvent>
    {
        private int _renderedStep;

        public bool RenderedStep => Volatile.Read(ref _renderedStep) != 0;

        public void Report(ExecutionEvent value)
        {
            if (value.Kind == ExecutionEventKind.StepCompleted)
                Interlocked.Exchange(ref _renderedStep, 1);
            renderer.Report(value);
        }
    }
}

internal sealed class CliDiagnosticException(Diagnostic diagnostic) : Exception(diagnostic.Message)
{
    public Diagnostic Diagnostic { get; } = diagnostic;
}
