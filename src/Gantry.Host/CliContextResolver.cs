using Gantry.Cli.Pipelines;
using Gantry.Core.Abstractions;
using Gantry.Core.Model;
using Gantry.Engine;

namespace Gantry.Cli;

internal sealed record ResolvedEnvironment(EnvironmentConfig Environment, string Reason);

internal static class CliContextResolver
{
    public static string ResolveSolution(string? solution, string workingDirectory) =>
        FindSolution(solution, workingDirectory) ?? throw Error("SOLUTION_NOT_FOUND",
            "No gantry.solution.yaml or gantry.solution.yml was found in the current directory or its parents.",
            suggestion: "Pass --solution <path>.");

    public static string? FindSolution(string? solution, string workingDirectory)
    {
        if (solution is not null)
            return Path.GetFullPath(solution, workingDirectory);

        for (DirectoryInfo? directory = new(workingDirectory); directory is not null; directory = directory.Parent)
        {
            var yaml = Path.Combine(directory.FullName, SolutionLoader.DefaultFileName);
            if (File.Exists(yaml))
                return yaml;

            var yml = Path.ChangeExtension(yaml, ".yml");
            if (File.Exists(yml))
                return yml;
        }

        return null;
    }

    public static string ResolvePipeline(string? positional, string? option, bool useHomelabAliases = true)
    {
        var argument = useHomelabAliases ? CanonicalName(positional) : positional;
        var named = useHomelabAliases ? CanonicalName(option) : option;
        if (argument is not null && named is not null && argument != named)
            throw Error("PIPELINE_CONFLICT", "The pipeline argument and --pipeline select different pipelines.");

        return named ?? argument ?? throw Error("PIPELINE_REQUIRED", "Specify a pipeline argument or pass --pipeline <name>.");

        static string? CanonicalName(string? name) => name switch
        {
            "adguardRewrites" => AdGuardRewritesPipeline.Name,
            "metricsService" => MetricsServicePipeline.Name,
            "pelicanUpdate" => PelicanUpdatePipeline.Name,
            "sharePointSession" => SharePointSessionPipeline.Name,
            _ => name
        };
    }

    public static ResolvedEnvironment ResolveEnvironment(SolutionManifest solution, string solutionPath,
        string? explicitEnvironment, string? environmentVariable, string? targetFilter, string? project = null,
        bool redactTargetFilter = false)
    {
        if (targetFilter is not null && string.IsNullOrWhiteSpace(targetFilter))
            throw Error("TARGET_FILTER_EMPTY", "Pass a non-empty glob to --target.");

        var environments = solution.Environments;
        if (explicitEnvironment is not null)
            return Named(explicitEnvironment, "explicit");
        if (!string.IsNullOrWhiteSpace(environmentVariable))
            return Named(environmentVariable, "GANTRY_ENV");

        if (targetFilter is not null)
        {
            var matches = environments.Where(MatchesEnvironment).ToArray();
            if (matches.Length == 1)
                return new ResolvedEnvironment(matches[0], $"inferred from '{targetFilter}'");

            var filter = redactTargetFilter ? "The target filter" : $"Target filter '{targetFilter}'";
            if (matches.Length > 1)
                throw Error("TARGET_AMBIGUOUS",
                    $"{filter} matches multiple environments: {Names(matches)}. Pass --env <name>.",
                    solutionPath);

            var inventory = project is null ? "any environment" : "the selected project in any environment";
            throw Error("TARGET_NO_MATCH", $"{filter} matches no targets in {inventory}.", solutionPath);

            bool MatchesEnvironment(EnvironmentConfig environment) => project is null
                ? Matches(environment) || environment.ProjectConfigs.Values.Any(Matches)
                : environment.ProjectConfigs.TryGetValue(project, out var config) && Matches(config);

            bool Matches(EnvironmentConfig config) =>
                config.Targets.Any(target => TargetGlobMatcher.Matches(target, targetFilter));
        }

        if (solution.DefaultEnvironment is { } defaultEnvironment)
            return Named(defaultEnvironment, "default");
        if (environments.Count == 1)
            return new ResolvedEnvironment(environments[0], "only environment");

        throw Error("ENVIRONMENT_REQUIRED", $"Pass --env <name>. Available environments: {Names(environments)}.", solutionPath);

        ResolvedEnvironment Named(string name, string reason)
        {
            var environment = environments.FirstOrDefault(candidate => candidate.Name == name)
                ?? throw Unknown("ENVIRONMENT_UNKNOWN", "environment", name,
                    environments.Select(candidate => candidate.Name), solutionPath);
            return new ResolvedEnvironment(environment, reason);
        }

        static string Names(IReadOnlyList<EnvironmentConfig> candidates) => candidates.Count == 0
            ? "(none)"
            : string.Join(", ", candidates.Select(candidate => candidate.Name).Order(StringComparer.Ordinal));
    }

    public static void RequireExplicitApplyEnvironment(ExecutionPhase phase, ResolvedEnvironment resolution,
        bool hasExplicitEnvironment)
    {
        if (phase == ExecutionPhase.Apply && resolution.Environment.Protected && !hasExplicitEnvironment)
        {
            var environment = resolution.Environment;
            throw Error("ENVIRONMENT_PROTECTED",
                $"Environment '{environment.Name}' is protected.", environment.SourceFile,
                $"Pass --env {environment.Name} to apply.");
        }
    }

    public static CliDiagnosticException Unknown(
        string code, string kind, string name, IEnumerable<string> candidates, string path)
    {
        var closest = candidates.Select(candidate => (Name: candidate, Distance: EditDistance(name, candidate)))
            .Where(candidate => candidate.Distance <= 3)
            .OrderBy(candidate => candidate.Distance)
            .ThenBy(candidate => candidate.Name, StringComparer.Ordinal)
            .FirstOrDefault().Name;
        return Error(code, $"The solution does not contain the requested {kind}.", path,
            closest is null ? null : $"Did you mean '{closest}'?");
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

    private static CliDiagnosticException Error(string code, string message, string? path = null, string? suggestion = null) =>
        new(new Diagnostic(code, DiagnosticSeverity.Error, message, path, Suggestion: suggestion));
}
