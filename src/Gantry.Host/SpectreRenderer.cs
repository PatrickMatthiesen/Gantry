using Gantry.Core.Abstractions;
using Gantry.Core.Model;
using Gantry.Engine;
using Spectre.Console;

namespace Gantry.Host;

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

    internal void RenderCheckAll(IReadOnlyList<CheckAllEntry> entries, TimeSpan elapsed, string? solutionDirectory)
    {
        var table = new Table().SimpleBorder().AddColumns("Pipeline", "Environment", "Status", "Diagnostics");
        foreach (var entry in entries)
        {
            var diagnostics = entry.Result.Diagnostics.Select(item =>
            {
                var suggestion = item.Suggestion is null ? "" : $"\n[grey]{Escape(item.Suggestion)}[/]";
                return FormatDiagnostic(item, solutionDirectory) + suggestion;
            });
            table.AddRow(Escape(entry.Pipeline), Escape(entry.Environment),
                entry.Result.Succeeded ? "[green]ok[/]" : "[red]failed[/]",
                entry.Result.Diagnostics.Count == 0 ? "[grey]none[/]" : string.Join("\n", diagnostics));
        }
        console.Write(table);

        var passed = entries.Count(entry => entry.Result.Succeeded);
        Summary("Check all", passed == entries.Count, $"{passed} passed, {entries.Count - passed} failed", elapsed);
    }

    public void Render(PlanResult result, TimeSpan elapsed) => RenderPlan(result, elapsed, preflight: false);

    internal void RenderApplyPreflight(PlanResult result, TimeSpan elapsed)
    {
        var targets = result.TargetIds.Concat(result.Steps.Where(step => !step.IsController).Select(step => step.TargetId))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        console.MarkupLine($"[bold]Targets:[/] {(targets.Length == 0 ? "none" : Escape(string.Join(", ", targets)))}");
        RenderPlan(result, elapsed, preflight: true);
    }

    private void RenderPlan(PlanResult result, TimeSpan elapsed, bool preflight)
    {
        var title = preflight ? "Apply preflight" : "Plan";
        RenderTree(title, result.Steps, step => step.Path, step => step.TargetId, step => step.IsController, step =>
        {
            var label = step.Disposition switch
            {
                _ when IsProvisional(step) => "[yellow]provisional[/]",
                PlanDisposition.Deferred => "[yellow]pending[/]",
                PlanDisposition.Skipped => "[grey]skipped[/]",
                _ => "[grey]ok[/]"
            };
            if (step.ReconcileKind is not null && step.Disposition != PlanDisposition.Skipped)
                label = ReconcileStatus(step.Changed, provisional: true);
            return $"{StepLabel(step.Path, step.ReconcileKind)} {label}";
        }, (node, step) =>
        {
            RenderStepSummary(node, step.Summary);
            if (step.ReconcileDetails is { } details)
                node.AddNode(new Markup($"[grey]{Escape(details)}[/]"));
            RenderStepSummary(node, step.Diff);
        });

        Diagnostics(result.Diagnostics);
        var status = preflight
            ? $"{result.Steps.Count(step => step.Disposition == PlanDisposition.Change)} planned change(s), " +
              $"{result.Steps.Count(step => step.Disposition == PlanDisposition.Deferred)} deferred"
            : $"{result.Steps.Count(IsProvisional)} provisional, " +
              $"{result.Steps.Count(step => step.Disposition == PlanDisposition.Deferred && !IsProvisional(step))} pending";
        Summary(title, result.Succeeded, status, elapsed);
    }

    public void Render(ApplyResult result, TimeSpan elapsed, bool includeSteps = true)
    {
        if (includeSteps)
        {
            RenderTree("Apply", result.Steps, step => step.Path, step => step.TargetId, step => step.IsController,
                step => $"{StepLabel(step.Path, step.ReconcileKind)} {StepStatus(step.Outcome, step.ReconcileKind, step.Changed)} {Milliseconds(step.Duration)}",
                (node, step) => RenderStepSummary(node, step.Summary));
        }

        Diagnostics(result.Diagnostics);
        Summary("Apply", result.Succeeded,
            $"{result.Steps.Count(step => step.Outcome == StepOutcome.Changed)} changed, " +
            $"{result.Steps.Count(step => step.Outcome == StepOutcome.Unchanged)} ok, " +
            $"{result.Steps.Count(step => step.Outcome == StepOutcome.Failed)} failed, " +
            $"{result.Steps.Count(step => step.Outcome == StepOutcome.Skipped)} skipped", elapsed);
    }

    public void Render(SolutionManifest solution, IReadOnlyList<string> pipelines) =>
        Render(SolutionListing.Create(solution, pipelines.Select(name => (name, (string?)null))));

    internal void Render(SolutionListing listing)
    {
        var tree = new Tree(Escape(listing.Solution.Name));
        AddNames(tree.AddNode("Environments"), listing.Solution.Environments.Select(environment => environment.Name));

        var projects = tree.AddNode("Projects");
        if (listing.Projects.Count == 0)
            projects.AddNode("[grey]none[/]");
        foreach (var project in listing.Projects)
            AddNames(projects.AddNode(Escape(project.Name)), project.Pipelines, "no pipelines");

        if (listing.UnassignedPipelines.Count > 0)
            AddNames(tree.AddNode("Unassigned pipelines"), listing.UnassignedPipelines);

        console.Write(tree);

        static void AddNames(TreeNode parent, IEnumerable<string> names, string emptyLabel = "none")
        {
            var hasNames = false;
            foreach (var name in names)
            {
                parent.AddNode(Escape(name));
                hasNames = true;
            }
            if (!hasNames)
                parent.AddNode($"[grey]{emptyLabel}[/]");
        }
    }

    internal void Render(PipelineInspection inspection, IReadOnlyList<Diagnostic> diagnostics)
    {
        var targets = new Table().SimpleBorder().AddColumns("Target", "Address", "OS", "Groups", "Proxy", "Variables");
        var showPackageManager = inspection.Targets.Any(target => target.PackageManager is not null);
        if (showPackageManager)
            targets.AddColumn("Package manager");

        foreach (var target in inspection.Targets)
        {
            string[] cells = [Escape(target.Id), Escape(target.Address), target.Os.ToString(),
                Escape(string.Join(", ", target.Groups)), Escape(target.Proxy),
                Escape(string.Join(", ", target.Variables.Select(entry => $"{entry.Key}={entry.Value}")))];
            targets.AddRow(showPackageManager ? [.. cells, Escape(target.PackageManager ?? "")] : cells);
        }
        console.Write(targets);

        var tree = new Tree(Escape(inspection.Pipeline));
        AddNodes(tree, inspection.Tree);
        console.Write(tree);
        Diagnostics(diagnostics);

        static void AddNodes(IHasTreeNodes parent, IReadOnlyList<PipelineNode> nodes)
        {
            foreach (var node in nodes)
            {
                var label = node.ReconcileKind is { } reconcileKind
                    ? $"{node.Kind}: {reconcileKind} {node.Name}"
                    : $"{node.Kind}: {node.Name}";
                if (node.RunAsUser is { } user)
                    label += $" as {user}";
                if (node.Dispatch is { } dispatch)
                {
                    if (node.BatchSize is { } size)
                        dispatch += $"({size})";
                    var limit = node.MaxInFlight is { } max ? $", max in flight {max}" : "";
                    var optional = node.Optional == true ? ", optional" : "";
                    var ids = node.TargetIds is { Count: > 0 } ? string.Join(", ", node.TargetIds) : "none";
                    label += $" ({dispatch}{limit}{optional}) [{ids}]";
                }
                if (node.Shell is { } shell)
                {
                    label += $" ({shell})";
                    if (shell == "inherited" && node.ShellByTarget is { Count: > 0 } shells)
                        label += $" [{string.Join(", ", shells.Select(entry => $"{entry.Key}={entry.Value.ToString().ToLowerInvariant()}"))}]";
                }
                if (node.IntervalMs is { } interval && node.TimeoutMs is { } timeout)
                    label += FormattableString.Invariant($" (every {interval:0.###} ms, timeout {timeout:0.###} ms)");

                var branch = parent.AddNode(Escape(label));
                if (node.Details is { } details)
                    foreach (var (key, value) in details)
                        branch.AddNode(Escape($"{key}: {value}"));

                if (node.Init is { } init)
                    AddNodes(branch.AddNode("Init"), init);
                if (node.Body is { } body)
                {
                    if (node.TryRescue is not null)
                        AddNodes(branch.AddNode(node.Init is null ? "Try" : "Body"), body);
                    else
                        AddNodes(node.Init is null ? branch : branch.AddNode("Body"), body);
                }
                if (node.Then is { } then)
                    AddNodes(branch.AddNode(node.ThenOs?.ToString() ?? "Then"), then);
                if (node.Otherwise is { } otherwise)
                    AddNodes(branch.AddNode(node.OtherwiseOs?.ToString() ?? "Otherwise"), otherwise);
                if (node.TryRescue is { } rescue)
                    AddNodes(branch.AddNode($"Rescue ({rescue.Report})"), rescue.Rescue);
            }
        }
    }

    internal void RenderShowFailure(IReadOnlyList<Diagnostic> diagnostics, TimeSpan elapsed)
    {
        Diagnostics(diagnostics);
        Summary("Show", false, $"{diagnostics.Count} diagnostic(s)", elapsed);
    }

    public void Report(ExecutionEvent value)
    {
        // The plan tree renders with the final dispositions. Apply reports progress as scopes complete.
        if (value.Phase != ExecutionPhase.Apply)
            return;

        lock (_sync)
        {
            var indent = new string(' ', Math.Max(0, value.Path.Count - 1) * 2);
            var label = TargetLabel(value.TargetId, value.IsController);
            var target = label is null ? "" : $" {Escape($"[{label}]")}";
            var elapsed = value.Duration is { } duration ? $" {Milliseconds(duration)}" : "";
            switch (value.Kind)
            {
                case ExecutionEventKind.ScopeStarted:
                    console.MarkupLine($"{indent}[grey]scope:[/] {Escape(StepName(value.Path))}{target}");
                    break;
                case ExecutionEventKind.ScopeCompleted:
                    console.MarkupLine($"{indent}{Outcome(value.Outcome)} [grey]scope:[/] {Escape(StepName(value.Path))}{target}{elapsed}");
                    break;
                case ExecutionEventKind.StepStarted when value.Summary is not null || value.ReconcileKind is not null:
                    console.MarkupLine($"{indent}[grey]starting:[/] {StepLabel(value.Path, value.ReconcileKind)}{target}");
                    if (value.Summary is { } startedSummary)
                        console.MarkupLine($"{indent}  [grey]{Escape(startedSummary)}[/]");
                    break;
                case ExecutionEventKind.StepCompleted:
                    console.MarkupLine($"{indent}{StepStatus(value.Outcome, value.ReconcileKind, value.Changed)} {StepLabel(value.Path, value.ReconcileKind)}{target}{elapsed}");
                    if (value.Summary is { } summary)
                        console.MarkupLine($"{indent}  [grey]{Escape(summary)}[/]");
                    break;
            }
        }
    }

    private static void RenderStepSummary(TreeNode node, string? summary)
    {
        if (summary is null)
            return;

        foreach (var line in summary.ReplaceLineEndings("\n").Split('\n'))
        {
            var color = line.StartsWith('+') ? "green" : line.StartsWith('-') ? "red" : "grey";
            node.AddNode(new Markup($"[{color}]{Escape(line)}[/]"));
        }
    }

    private void RenderTree<T>(
        string title,
        IReadOnlyList<T> steps,
        Func<T, IReadOnlyList<string>> path,
        Func<T, string> target,
        Func<T, bool> isController,
        Func<T, string> stepLabel,
        Action<TreeNode, T>? addDetails = null)
    {
        if (steps.Count == 0)
            return;

        var tree = new Tree(title);
        var parents = new Dictionary<(IHasTreeNodes Parent, string Label, bool Target, bool Controller), TreeNode>();
        foreach (var step in steps)
        {
            IHasTreeNodes parent = tree;
            foreach (var scope in path(step).SkipLast(1))
                parent = Branch(parent, scope, false);

            var label = TargetLabel(target(step), isController(step));
            if (!string.IsNullOrEmpty(label))
                parent = Branch(parent, label, true, isController(step));

            var leaf = parent.AddNode(new Markup(stepLabel(step)));
            addDetails?.Invoke(leaf, step);
        }
        console.Write(tree);

        TreeNode Branch(IHasTreeNodes parent, string label, bool isTarget, bool controller = false)
        {
            var key = (parent, label, isTarget, controller);
            if (!parents.TryGetValue(key, out var branch))
            {
                branch = parent.AddNode(Escape(isTarget ? $"[{label}]" : label));
                parents.Add(key, branch);
            }
            return branch;
        }
    }

    private static string? TargetLabel(string? target, bool isController) => isController ? "controller (local)" : target;

    private void Diagnostics(IReadOnlyList<Diagnostic> diagnostics)
    {
        foreach (var item in diagnostics)
        {
            console.MarkupLine(FormatDiagnostic(item));
            if (item.Suggestion is { } suggestion)
                console.MarkupLine($"  [grey]{Escape(suggestion)}[/]");
        }
    }

    private static string FormatDiagnostic(Diagnostic item, string? solutionDirectory = null)
    {
        var (severity, color) = item.Severity switch
        {
            DiagnosticSeverity.Error => ("error", "red"),
            DiagnosticSeverity.Warning => ("warning", "yellow"),
            _ => ("info", "grey")
        };
        var path = item.FilePath;
        if (path is not null && solutionDirectory is not null && Path.IsPathFullyQualified(path))
            path = Path.GetRelativePath(solutionDirectory, path);
        var location = path is null ? "" : $"{Escape(path)}{(item.Line is { } line ? $":{line}" : "")} ";
        return $"{location}[{color}]{severity}[/] {Escape(item.Code)} {Escape(item.Message)}";
    }

    private void Summary(string title, bool succeeded, string status, TimeSpan elapsed) =>
        console.MarkupLine($"{title} [{(succeeded ? "green" : "red")}]{(succeeded ? "ok" : "failed")}[/] · {status} · {Milliseconds(elapsed)}");

    private static bool IsProvisional(PlannedStep step) => step.Disposition == PlanDisposition.Change ||
        step.Disposition == PlanDisposition.Deferred && step.Summary?.StartsWith("Provisional ", StringComparison.OrdinalIgnoreCase) == true;

    private static string StepName(IReadOnlyList<string> path) => path.Count == 0 ? "(run)" : path[^1];

    private static string StepLabel(IReadOnlyList<string> path, string? reconcileKind) =>
        Escape(reconcileKind is null ? StepName(path) : $"{reconcileKind}: {StepName(path)}");

    private static string ReconcileStatus(bool? changed, bool provisional = false) => changed switch
    {
        true when provisional => "[yellow]changed (provisional)[/]",
        true => "[green]✓ changed[/]",
        false => "[green]no change[/]",
        null => "[yellow]pending[/]"
    };

    private static string StepStatus(StepOutcome? outcome, string? reconcileKind, bool? changed) =>
        reconcileKind is not null && outcome is StepOutcome.Changed or StepOutcome.Unchanged
            ? ReconcileStatus(changed)
            : Outcome(outcome);

    private static string Escape(string value)
    {
        value = string.Concat(value.Where(character => !char.IsControl(character)));
        // Actions can interpret its legacy command prefix anywhere in an output line or
        // its current command prefix at the start of a wrapped continuation line.
        if (string.Equals(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"), "true", StringComparison.OrdinalIgnoreCase))
            value = value.Replace("##[", "##\\u005B", StringComparison.Ordinal)
                .Replace("::", ":\\u003A", StringComparison.Ordinal);
        return Markup.Escape(value);
    }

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
