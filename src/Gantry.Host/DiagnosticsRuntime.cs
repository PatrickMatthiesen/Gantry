using System.Text.Json;
using Gantry.Core.Abstractions;
using Gantry.Core.Model;
using Gantry.Engine;
using Gantry.Transport.Ssh;
using Renci.SshNet.Common;
using Spectre.Console;

namespace Gantry.Host;

internal sealed partial class DiagnosticsRuntime(IAnsiConsole console, TextWriter output,
    SelectingTargetTransport? transport = null,
    Func<CancellationToken, Task<(int? ExitCode, Diagnostic? Diagnostic)>>? launchPing = null)
{
    private const string StaticScope = "Static YAML inventory can show targets, project overlays and SSH routes. " +
        "Pipeline selectors, runtime transport registrations and secret providers require the solution host.";
    public async Task<int> RunAsync(string command, DiagnosticsOptions options, CancellationToken cancellationToken)
    {
        string? path = null;
        string? environmentName = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (command == "ping" && (string.IsNullOrWhiteSpace(options.Environment) || string.IsNullOrWhiteSpace(options.Target)))
                return Fail("PING_SELECTION_REQUIRED", "Ping requires explicit --env <name> and --target <glob>.");

            path = CliContextResolver.ResolveSolution(options.Solution, Directory.GetCurrentDirectory());
            var loader = new SolutionLoader();
            var solution = loader.Load(path);
            var resolution = CliContextResolver.ResolveEnvironment(solution, path, options.Environment,
                Environment.GetEnvironmentVariable("GANTRY_ENV"), options.Target, options.Project, redactTargetFilter: true);
            var environment = resolution.Environment;
            environmentName = environment.Name;

            var views = SelectViews(environment, options);
            if (views is null)
                return Fail("PROJECT_UNKNOWN", "The selected environment has no inventory overlay for the requested project.");
            if (options.Target is not null && views.All(view => view.Connections.Length == 0))
                return Fail("TARGET_NO_MATCH", "The target filter matches no targets in the selected inventory.");

            if (options is InventoryOptions inventory)
            {
                var snapshots = views.Select(view => view.Snapshot(inventory.Graph)).ToArray();
                return Render(command, options.Json, 0, solution.Name, environmentName,
                    new { environment.Protected, inventories = snapshots }, [new("STATIC_SCOPE", "info", StaticScope)],
                    () => WriteInventory(snapshots, inventory.Graph));
            }

            if (command == "ping")
                return await PingAsync(solution.Name, environment, options.Json, views, cancellationToken);

            var host = FindHost(path, solution, loader.ProjectEntries(solution));
            var checks = new List<DiagnosticsCheck>
            {
                new("STATIC_SCOPE", "info", StaticScope),
                new("YAML_LOADED", "ok", "Loaded the solution, environments and project overlays.", Source: path),
                host.Check,
                await CheckSdkAsync(host.Directory, cancellationToken)
            };
            var offline = options is DoctorOptions { Offline: true };
            if (offline)
                checks.Add(new("SSH_CREDENTIAL_CHECKS_SKIPPED", "skipped",
                    "--offline skips default SSH identity and host key pin checks."));
            var targets = views.SelectMany(view => view.Connections).ToArray();
            if (targets.Length == 0 && !offline)
                checks.Add(new("SSH_NO_TARGETS", "info", "No targets are available for local SSH checks."));
            var prerequisites = new SshPrerequisites();
            foreach (var target in targets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                checks.AddRange(prerequisites.Check(target, checkCredentials: !offline));
            }
            return Render(command, options.Json, ExitCode(checks), solution.Name, environmentName, null, checks);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Fail("RUN_CANCELLED", "Gantry cancelled the operation.", exitCode: 130);
        }
        catch (SolutionLoadException exception)
        {
            var diagnostic = exception.Diagnostic;
            var message = diagnostic.Code switch
            {
                "YAML_UNREADABLE" => "Could not read the YAML file.",
                "ENVIRONMENT_PATH_ESCAPE" => "An inventory path resolves outside its allowed root.",
                _ => "Invalid solution or inventory YAML. Inspect the indicated file and line."
            };
            return Fail(diagnostic.Code, message, diagnostic.FilePath, diagnostic.Line);
        }
        catch (CliDiagnosticException exception)
        {
            var diagnostic = exception.Diagnostic;
            var message = diagnostic.Code == "ENVIRONMENT_REQUIRED"
                ? "Pass --env <name> to select an environment."
                : diagnostic.Message;
            return Fail(diagnostic.Code, message, diagnostic.FilePath, diagnostic.Line);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or NotSupportedException)
        {
            return Fail("DIAGNOSTICS_FAILED", "Could not inspect the solution or its local prerequisites.", path);
        }

        int Fail(string code, string message, string? source = null, int? line = null, int exitCode = 1) =>
            Render(command, options.Json, exitCode, null, environmentName, null,
                [new(code, "error", message, Source: source, Line: line)]);
    }

    private async Task<int> PingAsync(string solution, EnvironmentConfig environment, bool json,
        InventoryView[] views, CancellationToken cancellationToken)
    {
        var checks = new List<DiagnosticsCheck>();
        var selection = new List<InventoryConnection>();
        foreach (var group in views.SelectMany(view => view.Connections).GroupBy(connection => connection.Target.Id))
        {
            var first = group.First();
            if (group.Any(connection => !first.SameDestination(connection)))
            {
                checks.Add(first.Check("PING_TARGET_AMBIGUOUS", "error",
                    "This target has different settings across inventory views. Use --project, or match one address if they differ."));
            }
            else
            {
                selection.Add(first);
            }
        }

        if (ExitCode(checks) != 0)
            return Render("ping", json, 1, solution, environment.Name, null, checks);

        if (launchPing is not null)
        {
            var (exitCode, diagnostic) = await launchPing(cancellationToken);
            if (diagnostic is not null)
                return Render("ping", json, exitCode ?? 1, solution, environment.Name, null,
                    [new(diagnostic.Code, "error", diagnostic.Message)]);
            if (exitCode is { } childExitCode)
                return childExitCode;
        }

        var prerequisites = new SshPrerequisites();
        foreach (var connection in selection)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var select = transport!.CreateProbeSelector(connection.Target, cancellationToken);
            var probes = new Dictionary<ITargetTransport, IReadOnlyList<DiagnosticsCheck>>(ReferenceEqualityComparer.Instance);
            var primary = await CheckProtocolAsync(null);
            foreach (var protocol in connection.Target.RequiredProtocols.Distinct(StringComparer.OrdinalIgnoreCase))
                if (!string.Equals(protocol, primary?.Protocol, StringComparison.OrdinalIgnoreCase))
                    await CheckProtocolAsync(protocol);

            async Task<SelectedTargetTransport?> CheckProtocolAsync(string? protocol)
            {
                SelectedTargetTransport? selected;
                try
                {
                    selected = select(protocol);
                }
                catch (Exception)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    checks.Add(connection.Check("PING_TRANSPORT_SELECTION_FAILED", "error",
                        "A target transport selector failed.") with { Protocol = protocol, Selected = protocol is null });
                    return null;
                }

                if (selected is null)
                {
                    var check = protocol is null
                        ? connection.Check("PING_TRANSPORT_UNAVAILABLE", "error",
                            "No matching target transport is registered. Register a matching selector with AddTargetTransport().")
                        : connection.Check("PING_REQUIRED_PROTOCOL_UNAVAILABLE", "error",
                            "No transport matches the required protocol. Register a matching named selector with AddTargetTransport().");
                    checks.Add(check with { Protocol = protocol, Selected = protocol is null });
                    return null;
                }

                if (!probes.TryGetValue(selected.Transport, out var results))
                {
                    results = await ProbeAsync(connection, selected, prerequisites, cancellationToken);
                    probes.Add(selected.Transport, results);
                }
                checks.AddRange(results.Select(check => check with
                {
                    Protocol = protocol ?? selected.Protocol,
                    Selected = protocol is null
                }));
                return selected;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return Render("ping", json, ExitCode(checks), solution, environment.Name, null, checks);
    }

    private static async Task<IReadOnlyList<DiagnosticsCheck>> ProbeAsync(InventoryConnection connection,
        SelectedTargetTransport selected, SshPrerequisites prerequisites, CancellationToken cancellationToken)
    {
        if (selected.IsFallback)
        {
            var localErrors = prerequisites.Check(connection).Where(check => check.Status == "error").ToArray();
            if (localErrors.Length != 0)
                return localErrors;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            await using (await selected.Transport.OpenSessionAsync(connection.Target, timeout.Token))
            {
                timeout.Token.ThrowIfCancellationRequested();
            }
            timeout.Token.ThrowIfCancellationRequested();
            return [selected.IsFallback
                ? connection.Check("SSH_SESSION_OK", "ok", "Opened and closed the built-in SSH session.")
                : connection.Check("PING_SESSION_OK", "ok", "Opened and closed the transport session.")];
        }
        catch (Exception exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var message = exception switch
            {
                SshTargetConnectionException failure when selected.IsFallback => failure.Message,
                OperationCanceledException or SshOperationTimeoutException or TimeoutException => "The session timed out.",
                SshAuthenticationException when selected.IsFallback => "SSH authentication failed. Check the login and private key.",
                _ => "Could not open or close the transport session."
            };
            return [connection.Check(selected.IsFallback ? "SSH_SESSION_FAILED" : "PING_SESSION_FAILED", "error", message)];
        }
    }

    private static int ExitCode(IReadOnlyList<DiagnosticsCheck> checks) => checks.Any(check => check.Status == "error") ? 1 : 0;

    private static InventoryView[]? SelectViews(EnvironmentConfig environment, DiagnosticsOptions options)
    {
        if (options.Project is { } project)
            return environment.ProjectConfigs.TryGetValue(project, out var config) ? [View(project, config)] : null;
        return [View(null, environment),
            .. environment.ProjectConfigs.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => View(pair.Key, pair.Value))];

        InventoryView View(string? project, EnvironmentConfig config) => new(project, config.Targets
            .Where(target => options.Target is null || TargetGlobMatcher.Matches(target, options.Target))
            .Select(target => new InventoryConnection(project, config, target)).ToArray());
    }
}

internal sealed record InventoryView(string? Project, InventoryConnection[] Connections)
{
    public InventorySnapshot Snapshot(bool graph)
    {
        var targets = Connections.Select(connection => connection.Snapshot()).ToArray();
        var groups = graph ? targets.SelectMany(target => target.Groups.Select(group => (group, target.Id)))
            .GroupBy(entry => entry.group, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new InventoryGroup(group.Key, group.Select(entry => entry.Id).Distinct().ToArray())).ToArray() : null;
        return new(Project, targets, groups);
    }
}

internal sealed record InventoryConnection(string? Project, EnvironmentConfig Environment, TargetHost Target)
{
    public string? ProxyId => string.Equals(Target.Proxy, "none", StringComparison.OrdinalIgnoreCase)
        ? null : Target.Proxy ?? Environment.DefaultProxy;

    public string? TargetPin => Target.Variables.TryGetValue("sshHostKeySha256", out var value)
        ? value as string : System.Environment.GetEnvironmentVariable("GANTRY_SSH_HOST_KEY_SHA256");

    public DiagnosticsCheck Check(string code, string status, string message) => new(code, status, message, Target.Id, Project);

    public InventoryTarget Snapshot()
    {
        var proxy = Target.ResolvedProxy is { } resolved
            ? new InventoryProxy(resolved.Id, resolved.Kind == SshProxyKind.ProxyJump ? "proxyJump" : "pamProxy",
                resolved.Host, resolved.Port) : null;
        return new(Target.Id, Target.Address, Target.Port, Target.Os.ToString().ToLowerInvariant(), Target.Elevate,
            Target.Groups, Target.RequiredProtocols, proxy, proxy is null ? ProxyId : null, Target.PackageManager);
    }

    public bool SameDestination(InventoryConnection other) =>
        Target.Address == other.Target.Address && Target.Port == other.Target.Port && Target.Os == other.Target.Os &&
        Target.User == other.Target.User && Target.Elevate == other.Target.Elevate &&
        Target.Proxy == other.Target.Proxy && ProxyId == other.ProxyId &&
        Target.ResolvedProxy == other.Target.ResolvedProxy && Target.ProxyOrigin == other.Target.ProxyOrigin &&
        Target.Groups.SequenceEqual(other.Target.Groups) &&
        Target.RequiredProtocols.SequenceEqual(other.Target.RequiredProtocols, StringComparer.OrdinalIgnoreCase) &&
        JsonElement.DeepEquals(JsonSerializer.SerializeToElement(Target.Variables),
            JsonSerializer.SerializeToElement(other.Target.Variables)) &&
        Target.VariableOrigins.Count == other.Target.VariableOrigins.Count &&
        Target.VariableOrigins.All(pair => other.Target.VariableOrigins.TryGetValue(pair.Key, out var origin) && origin == pair.Value);
}
