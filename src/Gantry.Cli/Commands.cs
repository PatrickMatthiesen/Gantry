using System.Diagnostics;
using Gantry.Cli.Pipelines;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Gantry.Cli;

internal class SolutionOptions : CommandSettings
{
    [CommandOption("--solution <PATH>", isRequired: true)]
    public string Solution { get; init; } = "";

    [CommandOption("--json")]
    public bool Json { get; init; }

    [CommandOption("--demo")]
    public bool Demo { get; init; }
}

internal class PipelineOptions : SolutionOptions
{
    [CommandOption("--env <NAME>", isRequired: true)]
    public string Environment { get; init; } = "";

    [CommandOption("--pipeline <NAME>", isRequired: true)]
    public string Pipeline { get; init; } = "";
}

internal sealed class PlanOptions : PipelineOptions
{
    [CommandOption("--skip-secrets")]
    public bool SkipSecrets { get; init; }
}

internal sealed class CheckCommand : AsyncCommand<PipelineOptions>
{
    public override Task<int> ExecuteAsync(CommandContext context, PipelineOptions settings, CancellationToken cancellationToken) =>
        ((CommandRuntime)context.Data!).RunAsync(ExecutionPhase.Check, settings, cancellationToken);
}

internal sealed class PlanCommand : AsyncCommand<PlanOptions>
{
    public override Task<int> ExecuteAsync(CommandContext context, PlanOptions settings, CancellationToken cancellationToken) =>
        ((CommandRuntime)context.Data!).RunAsync(ExecutionPhase.Plan, settings, cancellationToken);
}

internal sealed class ApplyCommand : AsyncCommand<PipelineOptions>
{
    public override Task<int> ExecuteAsync(CommandContext context, PipelineOptions settings, CancellationToken cancellationToken) =>
        ((CommandRuntime)context.Data!).RunAsync(ExecutionPhase.Apply, settings, cancellationToken);
}

internal sealed class ListCommand : AsyncCommand<SolutionOptions>
{
    public override Task<int> ExecuteAsync(CommandContext context, SolutionOptions settings, CancellationToken cancellationToken) =>
        Task.FromResult(((CommandRuntime)context.Data!).List(settings));
}

internal sealed class CommandRuntime(
    IGantryServiceFactory factory, GantryServiceFactory demoFactory, IAnsiConsole console, TextWriter output)
{
    private static readonly IReadOnlyDictionary<string, Func<Pipeline>> BuiltIns = new Dictionary<string, Func<Pipeline>>(StringComparer.Ordinal)
    {
        [AdGuardRewritesPipeline.Name] = () => AdGuardRewritesPipeline.Build(),
        [MetricsServicePipeline.Name] = () => MetricsServicePipeline.Build(),
        [PelicanUpdatePipeline.Name] = () => PelicanUpdatePipeline.Build(),
        [SharePointSessionPipeline.Name] = () => SharePointSessionPipeline.Build()
    };

    public int List(SolutionOptions settings)
    {
        var stopwatch = Stopwatch.StartNew();
        var json = new JsonEventRenderer(output);
        var terminal = new SpectreRenderer(console);
        try
        {
            var solution = CliSolutionLoader.Load(settings.Solution);
            var pipelines = PipelineNames(solution);
            if (settings.Json)
                json.Render(solution, pipelines);
            else
                terminal.Render(solution, pipelines);
            return 0;
        }
        catch (CliDiagnosticException exception)
        {
            if (settings.Json)
                json.RenderFailure("list", exception.Diagnostic, stopwatch.Elapsed);
            else
                terminal.Render(new CheckResult([exception.Diagnostic]), stopwatch.Elapsed);
            return 1;
        }
    }

    public async Task<int> RunAsync(ExecutionPhase phase, PipelineOptions settings, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var json = new JsonEventRenderer(output);
        var terminal = new SpectreRenderer(console);
        var progress = new ExecutionProgress(settings.Json ? json : terminal);

        try
        {
            var solution = CliSolutionLoader.Load(settings.Solution);
            var environment = solution.Environments.FirstOrDefault(environment => environment.Name == settings.Environment)
                ?? throw Unknown("ENVIRONMENT_UNKNOWN", "environment", settings.Environment,
                    solution.Environments.Select(environment => environment.Name), settings.Solution);
            var pipelines = PipelineNames(solution);
            if (!pipelines.Contains(settings.Pipeline, StringComparer.Ordinal))
                throw Unknown("PIPELINE_UNKNOWN", "pipeline", settings.Pipeline, pipelines, settings.Solution);

            var pipeline = BuiltIns[settings.Pipeline]();
            var skipSecrets = settings is PlanOptions { SkipSecrets: true };
            IGantryEngine engine;
            if (settings.Demo && phase != ExecutionPhase.Check)
                (pipeline, engine) = demoFactory.CreateDemo(settings.Solution, environment, pipeline, skipSecrets);
            else
                engine = factory.Create(environment, skipSecrets);

            var request = new EngineRequest(pipeline, environment);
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
        catch (CliDiagnosticException exception)
        {
            return RenderFailure(exception.Diagnostic);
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

        int RenderFailure(Diagnostic diagnostic) => phase switch
        {
            ExecutionPhase.Check => Render(new CheckResult([diagnostic])),
            ExecutionPhase.Plan => RenderPlan(new PlanResult([], [diagnostic])),
            _ => RenderApply(new ApplyResult([], [diagnostic]))
        };

        int Render(CheckResult result)
        {
            if (settings.Json)
                json.Render(result, stopwatch.Elapsed);
            else
                terminal.Render(result, stopwatch.Elapsed);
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

    private static string[] PipelineNames(SolutionManifest solution) =>
        solution.PipelineProjects.Any(project => Path.GetFileName(project) == "Gantry.Cli.csproj") ? [.. BuiltIns.Keys] : [];

    private static CliDiagnosticException Unknown(
        string code, string kind, string name, IEnumerable<string> candidates, string path)
    {
        var closest = candidates.Select(candidate => (Name: candidate, Distance: EditDistance(name, candidate)))
            .Where(candidate => candidate.Distance <= 3)
            .OrderBy(candidate => candidate.Distance)
            .ThenBy(candidate => candidate.Name, StringComparer.Ordinal)
            .FirstOrDefault().Name;
        return new CliDiagnosticException(new Diagnostic(code, DiagnosticSeverity.Error,
            $"The solution does not contain the requested {kind}.", path,
            Suggestion: closest is null ? null : $"Did you mean '{closest}'?"));
    }

    private static int EditDistance(string requested, string candidate)
    {
        if (Math.Abs(requested.Length - candidate.Length) > 3)
            return 4;

        var distances = Enumerable.Range(0, candidate.Length + 1).ToArray();
        for (var i = 0; i < requested.Length; i++)
        {
            var diagonal = distances[0]++;
            for (var j = 0; j < candidate.Length; j++)
            {
                var previous = distances[j + 1];
                distances[j + 1] = Math.Min(Math.Min(distances[j], previous) + 1,
                    diagonal + (char.ToUpperInvariant(requested[i]) == char.ToUpperInvariant(candidate[j]) ? 0 : 1));
                diagonal = previous;
            }
        }
        return distances[^1];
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
