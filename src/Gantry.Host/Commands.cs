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

internal sealed class ShowOptions : PipelineOptions
{
    [CommandOption("--redact")]
    [System.ComponentModel.Description("Mask all input and target variable values in the output.")]
    public bool Redact { get; init; }
}

internal sealed class CheckOptions : PipelineOptions
{
    [CommandOption("--all")]
    public bool All { get; init; }

    [CommandOption("--explain")]
    public bool Explain { get; init; }

    [CommandOption("--redact")]
    [System.ComponentModel.Description("Mask all input and target variable values in --explain output.")]
    public bool Redact { get; init; }
}

internal class ExecutionOptions : PipelineOptions
{
    [CommandOption("--history-dir <PATH>")]
    [System.ComponentModel.Description("Save a sanitized JSON record of the run in this directory.")]
    public string? HistoryDirectory { get; init; }

    [CommandOption("--history-jsonl <PATH>")]
    [System.ComponentModel.Description("Append a sanitized JSON record of the run to this file.")]
    public string? HistoryJsonl { get; init; }

    [CommandOption("--history-https <URL>")]
    [System.ComponentModel.Description("POST a sanitized JSON record of the run to this HTTPS endpoint.")]
    public string? HistoryHttps { get; init; }

    [CommandOption("--history-splunk <URL>")]
    [System.ComponentModel.Description("POST a sanitized record of the run to this HTTPS Splunk HEC event endpoint.")]
    public string? HistorySplunk { get; init; }

    internal bool HasHistoryDestination => HistoryDirectory is not null || HistoryJsonl is not null ||
        HistoryHttps is not null || HistorySplunk is not null;
}

internal sealed class PlanOptions : ExecutionOptions
{
    [CommandOption("--skip-secrets")]
    public bool SkipSecrets { get; init; }

    [CommandOption("--out <PATH>")]
    [System.ComponentModel.Description("Save a redacted plan artifact for later approval. Requires --env.")]
    public string? Out { get; init; }
}

internal sealed class ApplyOptions : ExecutionOptions
{
    [CommandOption("--yes")]
    [System.ComponentModel.Description("Approve apply without an interactive prompt.")]
    public bool Yes { get; init; }

    [CommandOption("--approved-plan <PATH>")]
    [System.ComponentModel.Description("Require fresh preflight to match a saved plan. Requires --env and separate confirmation.")]
    public string? ApprovedPlan { get; init; }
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

internal sealed record CheckAllEntry(string Pipeline, string Environment, CheckResult Result);

internal sealed class CommandRuntime(
    IGantryServiceFactory factory, GantryServiceFactory offlineFactory, IAnsiConsole console, TextWriter output,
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
        var history = settings is ExecutionOptions { HasHistoryDestination: true } execution
            ? new ExecutionHistory(execution, phase)
            : null;
        var json = new JsonEventRenderer(output);
        var terminal = new SpectreRenderer(console);
        var progress = new ExecutionProgress(settings.Json ? json : terminal, history);
        var show = settings is ShowOptions;
        string? solutionDirectory = null;

        try
        {
            if (settings is CheckOptions { All: true } all)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (all.PipelineArgument is not null || all.Pipeline is not null || all.Target is not null || all.Explain)
                    return RenderFailure(new Diagnostic("CHECK_ALL_CONFLICT", DiagnosticSeverity.Error,
                        "--all cannot be combined with a pipeline argument, --pipeline, --target, or --explain.",
                        Suggestion: "Remove those arguments to check all pipelines, or omit --all to check one pipeline."));
            }

            if (settings is CheckOptions { Redact: true, Explain: false })
                return RenderFailure(new Diagnostic("CHECK_REDACT_REQUIRES_EXPLAIN", DiagnosticSeverity.Error,
                    "--redact requires --explain when checking a pipeline."));

            var planOutput = (settings as PlanOptions)?.Out;
            var approvedPlanPath = (settings as ApplyOptions)?.ApprovedPlan;
            var usesSavedPlan = planOutput is not null || approvedPlanPath is not null;
            if (usesSavedPlan && string.IsNullOrWhiteSpace(settings.Environment))
                throw SavedPlan.Error("PLAN_ARTIFACT_ENV_REQUIRED", "Saved plan commands require an explicit --env <name>.");
            if (planOutput is not null && settings is PlanOptions { SkipSecrets: true })
                throw SavedPlan.Error("PLAN_ARTIFACT_SKIP_SECRETS", "--out requires secret resolution. Omit --skip-secrets.");

            var approvedPlan = approvedPlanPath is null ? null : SavedPlan.Read(approvedPlanPath);
            var solutionPath = CliContextResolver.ResolveSolution(settings.Solution, Directory.GetCurrentDirectory());
            solutionDirectory = Directory.Exists(solutionPath) ? solutionPath : Path.GetDirectoryName(solutionPath);
            var planInputs = usesSavedPlan ? new SavedPlanInputs(solutionPath) : null;
            var solution = _loader.Load(solutionPath, planInputs is null ? null : planInputs.RecordYaml);
            if (settings is CheckOptions { All: true })
            {
                var entries = await CheckAllAsync(solution, solutionPath, settings.Environment, cancellationToken);
                if (settings.Json)
                    json.RenderCheckAll(entries, stopwatch.Elapsed);
                else
                    terminal.RenderCheckAll(entries, stopwatch.Elapsed, solutionDirectory);
                return entries.All(entry => entry.Result.Succeeded) ? 0 : 1;
            }

            var resolution = CliContextResolver.ResolveEnvironment(solution, solutionPath, settings.Environment,
                Environment.GetEnvironmentVariable("GANTRY_ENV"), settings.Target);
            var environment = resolution.Environment;
            if (history is not null)
                history.EnvironmentName = environment.Name;
            if (settings.Json)
                json.EnvironmentResolution = resolution;
            else
                terminal.RenderEnvironment(resolution);

            CliContextResolver.RequireExplicitApplyEnvironment(phase, resolution, settings.Environment is not null);
            if (settings is ApplyOptions { Yes: false } && (settings.Json || !console.Profile.Capabilities.Interactive))
                return RenderFailure(new Diagnostic("APPLY_CONFIRMATION_REQUIRED", DiagnosticSeverity.Error,
                    "Apply requires --yes with --json or without an interactive terminal."));

            var pipelineName = show && settings.PipelineArgument is null && settings.Pipeline is null
                ? null
                : ResolvePipeline();
            var registry = PipelineFactories(solution);
            pipelineName ??= registry.Count == 1 ? registry.Keys.Single() : ResolvePipeline();

            string ResolvePipeline() => CliContextResolver.ResolvePipeline(settings.PipelineArgument, settings.Pipeline,
                useHomelabAliases: pipelines is null);

            if (!registry.TryGetValue(pipelineName, out var registration))
                throw CliContextResolver.Unknown("PIPELINE_UNKNOWN", "pipeline", pipelineName, registry.Keys, solutionPath);
            if (history is not null)
                history.PipelineName = pipelineName;

            var request = PrepareRequest(registration, environment, settings.Target, out var diagnostics);
            if (request is null)
                return RenderDiagnostics(diagnostics);
            if (settings is ShowOptions { Redact: true } or CheckOptions { Redact: true })
                request = request with { RedactConfigurationValues = true };
            if (show)
            {
                var check = offlineFactory.Check(request, cancellationToken);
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
            var engine = factory.Create(request.Environment, skipSecrets);
            if (approvedPlan is not null && !engine.SupportsApplyApproval)
                throw SavedPlan.Error("PLAN_ARTIFACT_APPROVAL_UNSUPPORTED",
                    "This engine cannot validate an approved plan before apply.");

            var planContext = planInputs?.Bind(pipelineName, registration, request, engine, _loader.ProjectEntries(solution),
                solution.Host, cancellationToken);
            if (approvedPlan is not null)
                approvedPlan.ValidateContext(planContext!);

            switch (phase)
            {
                case ExecutionPhase.Check:
                    return Render(await engine.CheckAsync(request, cancellationToken));
                case ExecutionPhase.Plan:
                    var plan = await engine.PlanAsync(request, progress, cancellationToken);
                    if (planOutput is not null && plan.Succeeded)
                    {
                        try
                        {
                            SavedPlan.Capture(planContext!, plan).Write(planOutput, cancellationToken);
                        }
                        catch (CliDiagnosticException exception)
                        {
                            plan = plan with { Diagnostics = [.. plan.Diagnostics, exception.Diagnostic] };
                        }
                    }
                    return RenderPlan(plan);
                case ExecutionPhase.Apply when settings is ApplyOptions apply && (!apply.Yes || approvedPlan is not null):
                    if (!engine.SupportsApplyApproval)
                        return RenderFailure(new Diagnostic("APPLY_CONFIRMATION_UNSUPPORTED", DiagnosticSeverity.Error,
                            "This engine requires --yes because it does not support interactive apply approval."));

                    var approved = false;
                    var result = await engine.ApplyAsync(request with
                    {
                        ApproveApplyAsync = async (plan, token) =>
                        {
                            if (!plan.Succeeded)
                                return false;
                            approvedPlan?.ValidatePreflight(plan);
                            if (apply.Yes)
                                return approved = true;
                            terminal.RenderApplyPreflight(plan, stopwatch.Elapsed);
                            approved = await console.ConfirmAsync("Apply this plan?", defaultValue: false, token);
                            return approved;
                        }
                    }, progress, cancellationToken);

                    return result.Succeeded && !approved
                        ? RenderFailure(new Diagnostic("APPLY_CONFIRMATION_MISSING", DiagnosticSeverity.Error,
                            "The engine reported a successful apply without approval."))
                        : RenderApply(result);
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
            history?.MarkCancelled();
            return 130;
        }
        catch (Exception)
        {
            return RenderFailure(new Diagnostic("RUN_FAILED", DiagnosticSeverity.Error,
                "Gantry could not complete the operation."));
        }
        finally
        {
            if (history is not null)
                await history.WriteAsync(stopwatch.Elapsed);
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
            var explain = settings is CheckOptions { Explain: true, All: false };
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
            history?.Complete(result);
            if (settings.Json)
                json.Render(result, stopwatch.Elapsed);
            else
                terminal.Render(result, stopwatch.Elapsed);
            return result.Succeeded ? 0 : 1;
        }

        int RenderApply(ApplyResult result)
        {
            history?.Complete(result);
            if (settings.Json)
                json.Render(result, stopwatch.Elapsed);
            else
                terminal.Render(result, stopwatch.Elapsed, includeSteps: !progress.RenderedStep);
            return result.Succeeded ? 0 : 1;
        }
    }

    private async Task<IReadOnlyList<CheckAllEntry>> CheckAllAsync(SolutionManifest solution, string solutionPath,
        string? explicitEnvironment, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<EnvironmentConfig> environments = explicitEnvironment is null
            ? solution.Environments
            : [CliContextResolver.ResolveEnvironment(solution, solutionPath, explicitEnvironment, null, null).Environment];
        if (environments.Count == 0)
            throw new CliDiagnosticException(new Diagnostic("CHECK_ALL_NO_ENVIRONMENTS", DiagnosticSeverity.Error,
                "The solution does not contain any environments.", solutionPath,
                Suggestion: "Add an environment to the solution."));

        var registry = PipelineFactories(solution);
        if (registry.Count == 0)
            throw new CliDiagnosticException(new Diagnostic("CHECK_ALL_NO_PIPELINES", DiagnosticSeverity.Error,
                "The solution does not contain any registered pipelines.", solutionPath,
                Suggestion: "Add a pipeline project or register a pipeline."));

        var entries = new List<CheckAllEntry>();
        foreach (var (name, registration) in registry.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        foreach (var environment in environments.OrderBy(environment => environment.Name, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckResult result;
            try
            {
                var request = PrepareRequest(registration, environment, null, out var diagnostics);
                result = request is null
                    ? new CheckResult(diagnostics)
                    : await factory.Create(request.Environment, false).CheckAsync(request, cancellationToken);
            }
            catch (Exception exception) when (exception is CliDiagnosticException or SolutionLoadException)
            {
                result = new CheckResult([exception is CliDiagnosticException cli
                    ? cli.Diagnostic : ((SolutionLoadException)exception).Diagnostic]);
            }
            catch (Exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                result = new CheckResult([new Diagnostic("RUN_FAILED", DiagnosticSeverity.Error,
                    "Gantry could not complete the operation.")]);
            }

            cancellationToken.ThrowIfCancellationRequested();
            entries.Add(new CheckAllEntry(name, environment.Name, result));
        }

        return entries;
    }

    private static EngineRequest? PrepareRequest(PipelineRegistration registration, EnvironmentConfig environment,
        string? targetFilter, out IReadOnlyList<Diagnostic> diagnostics)
    {
        if (registration.Project is { } project)
            environment = environment.ProjectConfigs.GetValueOrDefault(project) ?? environment;
        if (registration.Schema is { } schema)
        {
            var validated = PipelineChecker.ValidateInputs(environment, schema);
            if (!validated.IsValid)
            {
                diagnostics = validated.Diagnostics;
                return null;
            }
        }

        try
        {
            var pipeline = registration.Build(environment.Inputs);
            if (registration.Schema is { } registeredSchema)
                pipeline = pipeline with { Inputs = registeredSchema };
            diagnostics = [];
            return new EngineRequest(pipeline, environment) { TargetFilter = targetFilter };
        }
        catch (PipelineInputException exception)
        {
            diagnostics = [PipelineChecker.InvalidInput(environment, exception.Input, exception.Message)];
            return null;
        }
    }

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

    private sealed class ExecutionProgress(IProgress<ExecutionEvent> renderer, ExecutionHistory? history) : IProgress<ExecutionEvent>
    {
        private int _renderedStep;

        public bool RenderedStep => Volatile.Read(ref _renderedStep) != 0;

        public void Report(ExecutionEvent value)
        {
            history?.Observe(value);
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
