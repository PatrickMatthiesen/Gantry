using Gantry.Core.Abstractions;
using Gantry.Core.Model;
using Spectre.Console;

namespace Gantry.Cli;

public sealed class SpectreRenderer(IAnsiConsole console) : IProgress<ExecutionEvent>
{
    private readonly object _sync = new();

    internal void RenderEnvironment(ResolvedEnvironment resolution)
    {
        var protection = resolution.Environment.Protected ? ", protected" : "";
        console.MarkupLine($"[bold]env:[/] {Escape(resolution.Environment.Name)} ({Escape(resolution.Reason)}{protection})");
    }

    public void Render(CheckResult result, TimeSpan elapsed) => Render(result, elapsed, explain: false);

    internal void Render(CheckResult result, TimeSpan elapsed, bool explain, string? solutionDirectory = null)
    {
        if (explain && result.Provenance.Count > 0)
        {
            var table = new Table().SimpleBorder().AddColumns("Scope", "Key", "Value", "Layer", "Source");
            foreach (var entry in result.Provenance)
            {
                var source = entry.Origin.FilePath ?? "";
                if (solutionDirectory is not null && Path.IsPathFullyQualified(source))
                    source = Path.GetRelativePath(solutionDirectory, source);
                if (source.Length != 0 && entry.Origin.Line is { } line)
                    source += $":{line}";
                table.AddRow(Escape(entry.Scope), Escape(entry.Key), Escape(entry.DisplayValue),
                    Escape(entry.Origin.Layer.ToString()), Escape(source));
            }
            console.Write(table);
        }

        Diagnostics(result.Diagnostics);
        Summary("Check", result.Succeeded, $"{result.Diagnostics.Count} diagnostic(s)", elapsed);
    }

    public void Render(PlanResult result, TimeSpan elapsed)
    {
        RenderTree("Plan", result.Steps, step => step.Path, step => step.TargetId, step =>
        {
            var label = step.Disposition switch
            {
                _ when IsProvisional(step) => "[yellow]provisional[/]",
                PlanDisposition.Deferred => "[yellow]pending[/]",
                PlanDisposition.Skipped => "[grey]skipped[/]",
                _ => "[grey]ok[/]"
            };
            return $"{Escape(StepName(step.Path))} {label}";
        }, (node, step) =>
        {
            if (step.Summary is null)
                return;

            foreach (var line in step.Summary.ReplaceLineEndings("\n").Split('\n'))
            {
                var color = line.StartsWith('+') ? "green" : line.StartsWith('-') ? "red" : "grey";
                node.AddNode(new Markup($"[{color}]{Escape(line)}[/]"));
            }
        });

        Diagnostics(result.Diagnostics);
        Summary("Plan", result.Succeeded,
            $"{result.Steps.Count(IsProvisional)} provisional, " +
            $"{result.Steps.Count(step => step.Disposition == PlanDisposition.Deferred && !IsProvisional(step))} pending", elapsed);
    }

    public void Render(ApplyResult result, TimeSpan elapsed, bool includeSteps = true)
    {
        if (includeSteps)
        {
            RenderTree("Apply", result.Steps, step => step.Path, step => step.TargetId,
                step => $"{Escape(StepName(step.Path))} {Outcome(step.Outcome)} {Milliseconds(step.Duration)}");
        }

        Diagnostics(result.Diagnostics);
        Summary("Apply", result.Succeeded,
            $"{result.Steps.Count(step => step.Outcome == StepOutcome.Changed)} changed, " +
            $"{result.Steps.Count(step => step.Outcome == StepOutcome.Unchanged)} ok, " +
            $"{result.Steps.Count(step => step.Outcome == StepOutcome.Failed)} failed, " +
            $"{result.Steps.Count(step => step.Outcome == StepOutcome.Skipped)} skipped", elapsed);
    }

    public void Render(SolutionManifest solution, IReadOnlyList<string> pipelines)
    {
        var tree = new Tree(Escape(solution.Name));
        var environments = tree.AddNode("Environments");
        foreach (var environment in solution.Environments)
            environments.AddNode(Escape(environment.Name));
        var names = tree.AddNode("Pipelines");
        foreach (var pipeline in pipelines)
            names.AddNode(Escape(pipeline));
        console.Write(tree);
    }

    public void Report(ExecutionEvent value)
    {
        // The plan tree renders with the final dispositions. Apply reports progress as scopes complete.
        if (value.Phase != ExecutionPhase.Apply)
            return;

        lock (_sync)
        {
            var indent = new string(' ', Math.Max(0, value.Path.Count - 1) * 2);
            var target = value.TargetId is null ? "" : $" {Escape($"[{value.TargetId}]")}";
            var elapsed = value.Duration is { } duration ? $" {Milliseconds(duration)}" : "";
            switch (value.Kind)
            {
                case ExecutionEventKind.ScopeStarted:
                    console.MarkupLine($"{indent}[grey]scope:[/] {Escape(StepName(value.Path))}{target}");
                    break;
                case ExecutionEventKind.ScopeCompleted:
                    console.MarkupLine($"{indent}{Outcome(value.Outcome)} [grey]scope:[/] {Escape(StepName(value.Path))}{target}{elapsed}");
                    break;
                case ExecutionEventKind.StepCompleted:
                    console.MarkupLine($"{indent}{Outcome(value.Outcome)} {Escape(StepName(value.Path))}{target}{elapsed}");
                    break;
            }
        }
    }

    private void RenderTree<T>(
        string title,
        IReadOnlyList<T> steps,
        Func<T, IReadOnlyList<string>> path,
        Func<T, string> target,
        Func<T, string> stepLabel,
        Action<TreeNode, T>? addDetails = null)
    {
        if (steps.Count == 0)
            return;

        var tree = new Tree(title);
        var parents = new Dictionary<(IHasTreeNodes Parent, string Label, bool Target), TreeNode>();
        foreach (var step in steps)
        {
            IHasTreeNodes parent = tree;
            foreach (var scope in path(step).SkipLast(1))
                parent = Branch(parent, scope, false);

            if (!string.IsNullOrEmpty(target(step)))
                parent = Branch(parent, target(step), true);

            var leaf = parent.AddNode(new Markup(stepLabel(step)));
            addDetails?.Invoke(leaf, step);
        }
        console.Write(tree);

        TreeNode Branch(IHasTreeNodes parent, string label, bool isTarget)
        {
            var key = (parent, label, isTarget);
            if (!parents.TryGetValue(key, out var branch))
            {
                branch = parent.AddNode(Escape(isTarget ? $"[{label}]" : label));
                parents.Add(key, branch);
            }
            return branch;
        }
    }

    private void Diagnostics(IReadOnlyList<Diagnostic> diagnostics)
    {
        foreach (var item in diagnostics)
        {
            var (severity, color) = item.Severity switch
            {
                DiagnosticSeverity.Error => ("error", "red"),
                DiagnosticSeverity.Warning => ("warning", "yellow"),
                _ => ("info", "grey")
            };
            var location = item.FilePath is null ? "" : $"{Escape(item.FilePath)}{(item.Line is { } line ? $":{line}" : "")} ";
            console.MarkupLine($"{location}[{color}]{severity}[/] {Escape(item.Code)} {Escape(item.Message)}");
            if (item.Suggestion is { } suggestion)
                console.MarkupLine($"  [grey]{Escape(suggestion)}[/]");
        }
    }

    private void Summary(string title, bool succeeded, string status, TimeSpan elapsed) =>
        console.MarkupLine($"{title} [{(succeeded ? "green" : "red")}]{(succeeded ? "ok" : "failed")}[/] · {status} · {Milliseconds(elapsed)}");

    private static bool IsProvisional(PlannedStep step) => step.Disposition == PlanDisposition.Change ||
        step.Disposition == PlanDisposition.Deferred && step.Summary?.StartsWith("Provisional ", StringComparison.OrdinalIgnoreCase) == true;

    private static string StepName(IReadOnlyList<string> path) => path.Count == 0 ? "(run)" : path[^1];

    private static string Escape(string value) => Markup.Escape(string.Concat(value.Where(character => !char.IsControl(character))));

    private static string Milliseconds(TimeSpan duration) => FormattableString.Invariant($"{duration.TotalMilliseconds:0} ms");

    private static string Outcome(StepOutcome? outcome) => outcome switch
    {
        StepOutcome.Changed => "[green]✓ changed[/]",
        StepOutcome.Unchanged => "[green]✓ ok[/]",
        StepOutcome.Failed => "[red]× failed[/]",
        StepOutcome.Recovered => "[yellow]✓ recovered[/]",
        StepOutcome.Skipped => "[grey]skipped[/]",
        _ => "[grey]completed[/]"
    };
}
