using System.Diagnostics;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;

namespace Gantry.Engine;

public sealed record SecretProviderValidationError(string Message, string? Setting = null);

// Created per request and populated before any target sessions are opened.
internal sealed class ReconcileSelections
{
    private readonly Dictionary<(ValueRef<ChangeResult> Output, string TargetId), (string? Key, ReconcileNode? Variant)> _variants = [];

    public ReconcileNode? Resolve(ReconcileByTargetNode node, TargetHost target, CancellationToken cancellationToken)
    {
        var entry = (node.Output, target.Id);
        if (_variants.TryGetValue(entry, out var selection))
            return selection.Variant;

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (node.Variants.Count > 0 && node.Select(target) is { } key && node.Variants.TryGetValue(key, out var variant))
                selection = (key, variant);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Inventory selectors can throw with arbitrary values in the exception message.
        }

        _variants.Add(entry, selection);
        return selection.Variant;
    }

    public ReconcileNode? Get(ReconcileByTargetNode node, string targetId) =>
        _variants.GetValueOrDefault((node.Output, targetId)).Variant;

    public string? GetKey(ReconcileByTargetNode node, string targetId) =>
        _variants.GetValueOrDefault((node.Output, targetId)).Key;
}

public sealed class PipelineChecker(Func<SecretProviderConfig, SecretProviderValidationError?>? providerValidator = null)
{
    public CheckResult Check(EngineRequest request, CancellationToken cancellationToken = default) =>
        CheckTimed(request, cancellationToken).Result;

    /// <summary>Checks and describes a pipeline offline, reusing the variant selections made during validation.</summary>
    public (CheckResult Check, PipelineInspection? Inspection) CheckAndInspect(
        EngineRequest request, bool includeDetails, CancellationToken cancellationToken = default)
    {
        var reconciles = new ReconcileSelections();
        var (check, _) = CheckTimed(request, reconciles, cancellationToken);
        if (!check.Succeeded)
            return (check, null);

        return (check, includeDetails
            ? PipelineInspector.InspectDetailed(request, reconciles, cancellationToken)
            : PipelineInspector.Inspect(request, cancellationToken));
    }

    public (CheckResult Result, TimeSpan Duration) CheckTimed(
        EngineRequest request, CancellationToken cancellationToken = default) =>
        CheckTimed(request, new ReconcileSelections(), cancellationToken);

    internal (CheckResult Result, TimeSpan Duration) CheckTimed(
        EngineRequest request, ReconcileSelections reconciles, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var selection = new TargetSelection(request);
        var validation = new Validation(request.Environment, cancellationToken, providerValidator, reconciles);
        validation.Check(request, selection);
        var source = EnvironmentSources.Find(request.Environment);
        using var redaction = new ConfigurationRedaction(request, selection.Targets);
        var provenance = Provenance(request.Environment.Inputs, request.Environment.InputOrigins, "input",
                ConfigLayer.Environment, redaction.MaskInput)
            .Concat(selection.Targets.SelectMany(target => TargetProvenance(target, request.Environment, source, redaction)))
            .Concat(ProxyProvenance(request.Environment, source));
        var diagnostics = validation.Diagnostics.Select(diagnostic => diagnostic with
        {
            Message = redaction.RedactText(diagnostic.Message),
            Suggestion = diagnostic.Suggestion is { } suggestion ? redaction.RedactText(suggestion) : null
        }).ToArray();
        return (new CheckResult(diagnostics) { Provenance = provenance.ToArray() },
            Stopwatch.GetElapsedTime(started));
    }

    public static InputValidationResult ValidateInputs(EnvironmentConfig environment, InputSchema schema)
    {
        var validation = new Validation(environment, default, null);
        validation.CheckInputs(schema);
        validation.CheckInputSecrets();
        return new InputValidationResult(validation.Diagnostics);
    }

    public static Diagnostic InvalidInput(EnvironmentConfig environment, string input, string message)
    {
        var source = EnvironmentSources.Find(environment);
        var origin = environment.InputOrigins.GetValueOrDefault(input);
        return new Diagnostic("INPUT_VALUE", DiagnosticSeverity.Error, message,
            origin?.FilePath ?? environment.SourceFile, origin?.Line ?? source?.InputsLine);
    }

    private static IEnumerable<ResolvedValueInfo> Provenance(IReadOnlyDictionary<string, object?> values,
        IReadOnlyDictionary<string, ConfigOrigin> origins, string scope, ConfigLayer fallback, Func<string, bool> mask) =>
        values.Select(entry => ConfigurationRedaction.DisplayValue(entry.Key, scope, entry.Value,
            origins.GetValueOrDefault(entry.Key) ?? new ConfigOrigin(fallback, null, null), mask(entry.Key)));

    private static IEnumerable<ResolvedValueInfo> TargetProvenance(TargetHost target,
        EnvironmentConfig environment, EnvironmentSource? source, ConfigurationRedaction redaction)
    {
        var scope = $"target:{target.Id}";
        foreach (var entry in Provenance(target.Variables, target.VariableOrigins, scope, ConfigLayer.Target,
                     key => redaction.MaskVariable(target, key)))
            yield return entry;

        if (target.PackageManager is { } packageManager)
        {
            // Legacy host files can also declare a variable named packageManager.
            yield return new ResolvedValueInfo("packageManager", $"targetPolicy:{target.Id}",
                redaction.RedactText(packageManager),
                target.PackageManagerOrigin ?? new ConfigOrigin(ConfigLayer.Target, null, null));
        }

        var proxyId = SolutionLoader.SelectedProxyId(target, environment.DefaultProxy);
        var origin = target.ProxyOrigin ?? source?.Targets.GetValueOrDefault(target.Id);
        // For an implicit direct connection, the inventory entry is the only file location.
        if (origin is not null || target.Proxy is not null || proxyId is not null || target.ResolvedProxy is not null)
        {
            yield return new ResolvedValueInfo("proxy", scope, proxyId ?? target.ResolvedProxy?.Id ?? "none",
                origin ?? new ConfigOrigin(ConfigLayer.Target, null, null));
        }
    }

    private static IEnumerable<ResolvedValueInfo> ProxyProvenance(EnvironmentConfig environment, EnvironmentSource? source)
    {
        if (source is null)
            yield break;

        foreach (var (id, proxy) in source.Proxies)
            yield return new ResolvedValueInfo(id, "sshProxy", environment.SshProxies[id].Host, proxy.Origin);
    }

    internal static bool ValidSecretSyntax(SecretRef reference) =>
        char.IsAsciiLetterOrDigit(reference.Provider[0]) &&
        reference.Provider.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.') &&
        reference.Key.All(character => !char.IsWhiteSpace(character) && !char.IsControl(character)) &&
        reference.Version.All(character => !char.IsWhiteSpace(character) && !char.IsControl(character));

    internal static bool ValidReconcileCommand(ShellCommand? command) =>
        command is not null && !string.IsNullOrWhiteSpace(command.Script) && !command.Script.Contains('\0') &&
        command.Environment?.All(entry => ShellCommand.IsValidEnvironmentName(entry.Key) &&
            entry.Value is not null && !entry.Value.Contains('\0')) != false &&
        command.SecretBindings?.All(entry => ShellCommand.IsValidEnvironmentName(entry.Key) &&
            entry.Value is not null && ValidSecretSyntax(entry.Value)) != false &&
        (command.Timeout is null || command.Timeout > TimeSpan.Zero &&
            command.Timeout <= TimeSpan.FromMilliseconds(uint.MaxValue - 1));

    internal static bool ValidArtifactSpec(ArtifactSpec? spec) =>
        spec is not null &&
        spec.Source is { IsAbsoluteUri: true, Scheme: "http" or "https" } &&
        spec.Sha256 is { Length: 64 } && spec.Sha256.All(char.IsAsciiHexDigit) &&
        !string.IsNullOrWhiteSpace(spec.Destination);

    private sealed class Validation(EnvironmentConfig environment, CancellationToken cancellationToken,
        Func<SecretProviderConfig, SecretProviderValidationError?>? providerValidator,
        ReconcileSelections? reconciles = null)
    {
        private readonly EnvironmentSource? _source = EnvironmentSources.Find(environment);
        private readonly HashSet<string> _providers = environment.SecretProviders.Select(provider => provider.Id)
            .ToHashSet(StringComparer.Ordinal);
        // Controller outputs are sequential pipeline values, independent of host selection and lexical host frames.
        private readonly HashSet<ValueRef> _controllerValues = [];
        private readonly HashSet<ValueRef> _hostValues = [];

        private bool _hasPipelineTargets;

        public List<Diagnostic> Diagnostics { get; } = [];

        public void Check(EngineRequest request, TargetSelection selection)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pipeline = request.Pipeline;
            if (selection.Filtered && selection.Targets.Count == 0)
                Error("TARGET_FILTER_EMPTY", $"Target filter '{request.TargetFilter}' matches no targets in environment '{environment.Name}'.");
            foreach (var group in environment.Targets.GroupBy(target => target.Id, StringComparer.Ordinal))
            {
                if (group.Skip(1).Any())
                    Error("TARGET_DUPLICATE", $"Target ID '{group.Key}' appears more than once.");
                if (!Enum.IsDefined(group.First().Os))
                    Error("TARGET_OS", $"Target '{group.Key}' has an invalid operating system.");
            }
            foreach (var group in environment.SecretProviders.GroupBy(provider => provider.Id, StringComparer.Ordinal))
            {
                if (group.Skip(1).Any())
                    Error("SECRET_PROVIDER_DUPLICATE", $"Secret provider '{group.Key}' appears more than once.");
            }

            foreach (var provider in environment.SecretProviders)
                CheckProvider(provider);
            if (environment.EnvironmentSchema is { } environmentSchema)
                CheckSchema(environmentSchema, environment.Inputs, environment.InputOrigins, InputLocation);
            if (pipeline.Inputs is { } schema)
                CheckInputs(schema);

            CheckInputSecrets();
            var checkedProxies = new HashSet<SshProxyConfig>();
            foreach (var target in selection.Targets)
            {
                CheckProxy(target, checkedProxies);
                foreach (var targetSchema in ConfigurationRedaction.TargetSchemas(environment, target))
                {
                    CheckSchema(targetSchema, target.Variables, target.VariableOrigins,
                        _source?.Targets.GetValueOrDefault(target.Id) ?? InputLocation, target.Id);
                }
            }
            Block(pipeline.Body, selection.Targets, [], pipeline.Name, selection, pipelineLevel: true);
            if (selection.Filtered && selection.Targets.Count > 0 && !_hasPipelineTargets)
            {
                Error("TARGET_FILTER_NO_PIPELINE_MATCH",
                    $"Target filter '{request.TargetFilter}' matches no targets in pipeline '{pipeline.Name}'.");
            }
        }

        private ConfigOrigin InputLocation => new(ConfigLayer.Environment, environment.SourceFile, _source?.InputsLine);

        public void CheckInputSecrets()
        {
            foreach (var (key, value) in environment.Inputs)
            {
                if (value is SecretRef reference)
                    CheckSecret(reference, $"Input '{key}'", environment.InputOrigins.GetValueOrDefault(key) ?? InputLocation);
            }
        }

        public void CheckInputs(InputSchema schema)
        {
            var fields = schema.Fields.Select(field => field.Name).ToHashSet(StringComparer.Ordinal);
            var shared = environment.EnvironmentSchema?.Fields.Select(field => field.Name)
                .ToHashSet(StringComparer.Ordinal);
            var inputs = shared is null || schema.AllowUnknownKeys
                ? environment.Inputs
                : environment.Inputs.Where(entry => fields.Contains(entry.Key) || !shared.Contains(entry.Key))
                    .ToDictionary(StringComparer.Ordinal);
            CheckSchema(schema, inputs, environment.InputOrigins, InputLocation, suggestNames: true);
        }

        private void CheckSchema(InputSchema schema, IReadOnlyDictionary<string, object?> values,
            IReadOnlyDictionary<string, ConfigOrigin> origins, ConfigOrigin fallback, string? targetId = null,
            bool suggestNames = false)
        {
            // InputSchema returns one line per field and accepts one file. Use field indices to map
            // each diagnostic back to the winning file and line, even across configuration layers.
            var keys = values.Keys.ToArray();
            var indices = keys.Select((key, index) => (key, index))
                .ToDictionary(entry => entry.key, entry => entry.index + 1, StringComparer.Ordinal);
            foreach (var diagnostic in schema.Validate(values, lines: indices).Diagnostics)
            {
                var key = diagnostic.Line is { } index ? keys[index - 1] : null;
                var origin = key is null ? fallback : origins.GetValueOrDefault(key) ?? fallback;
                var suggestion = diagnostic.Suggestion;
                if (suggestNames && diagnostic.Code == "INPUT_UNKNOWN" && key is not null)
                    suggestion = SpellingSuggestion(key, schema.Fields.Select(field => field.Name)) ?? suggestion;

                Diagnostics.Add(diagnostic with
                {
                    FilePath = origin.FilePath,
                    Line = origin.Line,
                    Message = targetId is null ? diagnostic.Message : $"Target '{targetId}': {diagnostic.Message}",
                    Suggestion = suggestion
                });
            }
        }

        private void CheckProxy(TargetHost target, HashSet<SshProxyConfig> checkedProxies)
        {
            var id = SolutionLoader.SelectedProxyId(target, environment.DefaultProxy);
            var proxy = id is null ? target.ResolvedProxy : environment.SshProxies.GetValueOrDefault(id);
            if (id is not null && proxy is null)
            {
                var origin = target.ProxyOrigin ?? _source?.Targets.GetValueOrDefault(target.Id);
                Diagnostics.Add(new Diagnostic("PROXY_UNKNOWN", DiagnosticSeverity.Error,
                    $"Target '{target.Id}' selects unknown SSH proxy '{id}'.",
                    origin?.FilePath ?? environment.SourceFile, origin?.Line ?? _source?.RootLine,
                    SpellingSuggestion(id, environment.SshProxies.Keys)));
            }

            if (proxy is null || !checkedProxies.Add(proxy))
                return;

            var source = _source?.Proxies.GetValueOrDefault(proxy.Id);
            if (string.IsNullOrWhiteSpace(proxy.Host))
                Invalid("host", "'host' must be non-empty.");
            if (proxy.Port is < 1 or > 65535)
                Invalid("port", "'port' must be between 1 and 65535.");
            if (proxy.ConnectTimeoutSeconds <= 0)
                Invalid("connectTimeoutSeconds", "'connectTimeoutSeconds' must be positive.");
            if (proxy.Kind == SshProxyKind.PamProxy && proxy.Preset == PamProxyPreset.Custom)
            {
                var errors = PamUsernameFormatter.ValidateTemplate(proxy.UsernameTemplate ?? "");
                if (errors.Count > 0)
                    Invalid("usernameTemplate", $"'usernameTemplate' is invalid. {string.Join(", ", errors)}");
            }

            void Invalid(string field, string message)
            {
                var origin = source?.Origin ?? target.ProxyOrigin;
                var line = source is not null && source.FieldLines.TryGetValue(field, out var fieldLine)
                    ? fieldLine : origin?.Line;
                Error("PROXY_CONFIG_INVALID", $"SSH proxy '{proxy.Id}': {message}", line, origin?.FilePath);
            }
        }

        private void CheckProvider(SecretProviderConfig provider)
        {
            var source = _source?.Providers.GetValueOrDefault(provider.Id);
            if (providerValidator?.Invoke(provider) is not { } error)
                return;

            int? line = error.Setting is { } key ? source?.SettingLines.GetValueOrDefault(key) : source?.KindLine;
            Error("SECRET_PROVIDER_CONFIG", error.Message, line is > 0 ? line : source?.Line);
        }

        private void Block(IReadOnlyList<IrNode> nodes, IReadOnlyList<TargetHost> targets,
            HashSet<ValueRef> defined, string scope, TargetSelection selection, bool inSession = false,
            bool pipelineLevel = false, bool inScopedIdentitySession = false)
        {
            foreach (var node in nodes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = $"{scope} / {node.Name}";
                if (node is not (ScopeNode or WhenNode or LocalStepNode))
                    _hasPipelineTargets |= targets.Count > 0;
                switch (node)
                {
                    case ScopeNode nested:
                        CheckExclusionReferences(nested.Targets, path);
                        IReadOnlyList<TargetHost> selected;
                        try
                        {
                            if (nested.Export is { } export)
                            {
                                if (nested.Optional)
                                    Error("SCOPE_EXPORT_OPTIONAL", $"{path} cannot be optional because it exports '{export.Output.Name}'.");
                                var (producers, filteredProducers) = selection.ResolveExport(nested);
                                selected = filteredProducers;
                                if (selection.IsActive && export.IsSingle && producers.Count != 1)
                                    Error("SCOPE_EXPORT_CARDINALITY", $"{path} exports a scalar value and must select exactly one target in the full inventory; found {producers.Count}.");
                                else if (selection.IsActive && producers.Count == 0)
                                    Error("SELECTOR_EMPTY", $"{path} selects no targets.");
                                else if (selected.Count != producers.Count)
                                {
                                    var selectedIds = selected.Select(target => target.Id).ToHashSet(StringComparer.Ordinal);
                                    var missing = producers.Where(target => !selectedIds.Contains(target.Id)).Select(target => target.Id);
                                    Error("SCOPE_EXPORT_TARGET_FILTER", $"{path} exports '{export.Output.Name}', but the target filter excludes producer target(s): {string.Join(", ", missing)}. Include all producer targets or remove the target filter.");
                                }
                            }
                            else
                            {
                                selected = selection.Resolve(nested);
                                if (selection.IsActive && selected.Count == 0 && !nested.Optional &&
                                    (!selection.Filtered || selection.ResolveUnfiltered(nested.Targets).Count == 0))
                                    Error("SELECTOR_EMPTY", $"{path} selects no targets.");
                            }
                        }
                        catch (InvalidOperationException exception)
                        {
                            Error("SELECTOR_CARDINALITY", $"{path} has an invalid target selector. {exception.Message}");
                            selected = [];
                        }
                        _hasPipelineTargets |= selected.Count > 0;
                        if (nested.MaxInFlight is <= 0)
                            Error("SCOPE_CONCURRENCY", $"{path} requires a positive MaxInFlight.");
                        var staysInScope = selected.All(target => targets.Any(parent => parent.Id == target.Id));
                        if (inScopedIdentitySession && !staysInScope)
                            Error("ELEVATED_SESSION_SCOPE", $"{path} selects a target outside the enclosing elevated or run-as session.");
                        var inherited = staysInScope ? defined : [];
                        var scopeValues = new HashSet<ValueRef>(inherited);
                        var scopeSelection = selected.Count == 0 ? selection.WithoutTargets() : selection;
                        Block(nested.Body, selected, scopeValues, path, scopeSelection, inSession,
                            inScopedIdentitySession: inScopedIdentitySession);
                        Rescue(nested.OnFailure, selected, inherited, path, scopeSelection, inSession, inScopedIdentitySession);
                        if (nested.Export is { } scopeExport)
                        {
                            if (!pipelineLevel)
                                Error("SCOPE_EXPORT_NESTED", $"{path} cannot export a value from a nested scope. Move the producer to the pipeline's top level.");
                            if (scopeExport.Source.IsTargetValue || inherited.Contains(scopeExport.Source) ||
                                _controllerValues.Contains(scopeExport.Source) || !scopeValues.Contains(scopeExport.Source))
                                Error("SCOPE_EXPORT_SOURCE", $"{path} must export a value defined directly in its own scope body; '{scopeExport.Source.Name}' is not such a value.");
                            if (pipelineLevel)
                                DefineController(scopeExport.Output);
                        }
                        break;
                    case LocalStepNode local:
                        if (!pipelineLevel)
                            Error("LOCAL_STEP_NESTED", $"{path} cannot run a controller step inside a scope, session, condition or rescue. Move it to the pipeline's top level.");
                        foreach (var reference in local.Dependencies)
                        {
                            if (reference.IsTargetValue || _hostValues.Contains(reference))
                                Error("LOCAL_STEP_DEPENDENCY", $"{path} requires controller values, but '{reference.Name}' is a host value. Export it from a scope first.");
                            else if (!_controllerValues.Contains(reference))
                                Error("VALUE_UNDEFINED", $"{path} uses '{reference.Name}' before it is defined as a controller value.");
                        }
                        if (pipelineLevel)
                            DefineController(local.Output);
                        break;
                    case SessionNode session:
                        if (session.RunAsUser is { } user && (!RunAsAccount.IsValid(user) || session.Elevate))
                            Error("RUN_AS_ACCOUNT", $"{path} must specify a valid Linux account name and cannot also request root elevation.");
                        if (session.RunAsUser is not null)
                            foreach (var target in targets.Where(target => target.Os != TargetOs.Linux))
                                Error("RUN_AS_PLATFORM",
                                    $"{path} requires Linux, but target '{target.Id}' is {target.Os}.");
                        if (session.Shell is { } shell)
                        {
                            foreach (var target in targets)
                            {
                                if (!Enum.IsDefined(shell) || shell == ShellKind.Sh && target.Os == TargetOs.Windows)
                                    Error("SESSION_SHELL", $"{path} requests {shell}, which is incompatible with target '{target.Id}' ({target.Os}).");
                            }
                        }
                        var sessionValues = new HashSet<ValueRef>(defined);
                        var scopedIdentity = inScopedIdentitySession || session.HasScopedIdentity;
                        Block(session.Init, targets, sessionValues, $"{path} / Init", selection,
                            inSession: true, inScopedIdentitySession: scopedIdentity);
                        Block(session.Body, targets, sessionValues, path, selection,
                            inSession: true, inScopedIdentitySession: scopedIdentity);
                        Rescue(session.OnFailure, targets, defined, path, selection,
                            inSession: true, inScopedIdentitySession: scopedIdentity);
                        break;
                    case WhenNode { IsOsBranch: true } conditional:
                        CheckOsBranch(conditional.ThenBody, TargetOs.Linux, conditional.ThenLabel);
                        CheckOsBranch(conditional.OtherwiseBody, TargetOs.Windows, conditional.OtherwiseLabel);
                        break;
                    case WhenNode conditional:
                        Operand(conditional.Condition);
                        Block(conditional.ThenBody, targets, new HashSet<ValueRef>(defined), $"{path} / Then", selection,
                            inSession, inScopedIdentitySession: inScopedIdentitySession);
                        Block(conditional.OtherwiseBody, targets, new HashSet<ValueRef>(defined), $"{path} / Otherwise", selection,
                            inSession, inScopedIdentitySession: inScopedIdentitySession);
                        break;
                    case AssertNode assertion:
                        Operand(assertion.Condition);
                        break;
                    case ComputeNode compute:
                        Dependencies(compute.Dependencies);
                        Define(compute.Output);
                        break;
                    case ReadHostFactsNode facts:
                        if (facts.Outputs.IsDefaultOrEmpty)
                        {
                            Error("HOST_FACT_OUTPUT", $"{path} requires at least one fact output.");
                            break;
                        }
                        foreach (var fact in facts.Outputs)
                        {
                            if (fact is null || fact.Output is null || fact.Output.IsTargetValue ||
                                fact.Output.ValueType != HostFactProbe.OutputType(fact.Kind))
                                Error("HOST_FACT_OUTPUT", $"{path} requires a typed output for each host fact.");
                            else
                                Define(fact.Output);
                        }
                        break;
                    case ReadFileNode read:
                        Profile(read.Path);
                        Define(read.Output);
                        break;
                    case ReadServiceNode read:
                        Profile(read.Service);
                        Define(read.Output);
                        break;
                    case ReadExecNode read:
                        CommandProfile(read.Command);
                        Define(read.Output);
                        break;
                    case ReconcileNode reconcile:
                        CheckReconcileMetadata(reconcile.Kind, reconcile.Name);
                        if (reconcile.Probe is null)
                            Error("RECONCILE_PROBE", $"{path} requires a read-only probe profile.");
                        else
                        {
                            CommandProfile(reconcile.Probe);
                            foreach (var os in OperatingSystems())
                            {
                                if (reconcile.Probe.TrySelect(os, out var probe) && !ValidReconcileCommand(probe))
                                    Error("RECONCILE_PROBE", $"{path} requires a valid {os} probe command.");
                            }
                        }
                        if (!reconcile.HasDecide || !reconcile.HasApply)
                            Error("RECONCILE_CALLBACK", $"{path} requires decision and apply callbacks.");
                        if (reconcile.Dependencies is null || reconcile.Dependencies.Any(reference => reference is null))
                            Error("RECONCILE_DEPENDENCIES", $"{path} requires non-null dependency references.");
                        else
                            Dependencies(reconcile.Dependencies);
                        DefineReconcileOutput(reconcile.Output);
                        break;
                    case ReconcileByTargetNode byTarget:
                        CheckReconcileMetadata(byTarget.Kind, byTarget.Name);
                        foreach (var target in targets.Where(target => Enum.IsDefined(target.Os)))
                            CheckReconcileVariant(byTarget, target);
                        DefineReconcileOutput(byTarget.Output);
                        break;
                    case WaitUntilNode wait:
                        if (!wait.HasPredicate)
                            Error("WAIT_UNTIL_PREDICATE", $"{path} requires a predicate.");
                        if (wait.Timeout <= TimeSpan.Zero || wait.Timeout > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
                            Error("WAIT_UNTIL_TIMEOUT", $"{path} requires a positive timer-compatible timeout.");
                        if (wait.Interval <= TimeSpan.Zero || (wait.Timeout > TimeSpan.Zero && wait.Interval > wait.Timeout) ||
                            wait.Interval > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
                            Error("WAIT_UNTIL_INTERVAL", $"{path} requires a positive timer-compatible interval no greater than the timeout.");
                        switch (wait.Probe)
                        {
                            case ReadFileNode read:
                                WaitProbe(read.Path, read.Output, wait.Output);
                                break;
                            case ReadServiceNode read:
                                WaitProbe(read.Service, read.Output, wait.Output);
                                break;
                            case ReadExecNode read:
                                WaitProbe(read.Command, read.Output, wait.Output);
                                CheckCommandSecrets(read.Command);
                                break;
                            default:
                                Error("WAIT_UNTIL_PROBE", $"{path} requires a read file, read service or read exec probe.");
                                break;
                        }
                        if (wait.Output is not null)
                            Define(wait.Output);
                        break;
                    case WriteFileNode write:
                        Profile(write.Path);
                        Profile(write.Access);
                        if (write.Access is not null &&
                            write.Access.TrySelect(TargetOs.Windows, out var writeAccess) &&
                            writeAccess is NtfsFileAccess { Mode: NtfsAccessMode.Grant })
                            Error("FILE_ACCESS", $"{path} requires NtfsAccessMode.Exact for file replacement. Use EnsureFileAccess for additive NTFS grants.");
                        Operand(write.Content);
                        Validator(write.ValidateCommand);
                        Define(write.Output);
                        break;
                    case TransformFileNode transform:
                        Profile(transform.Path);
                        Profile(transform.Access);
                        if (transform.Access is not null &&
                            transform.Access.TrySelect(TargetOs.Windows, out var transformAccess) &&
                            transformAccess is NtfsFileAccess { Mode: NtfsAccessMode.Grant })
                            Error("FILE_ACCESS", $"{path} requires NtfsAccessMode.Exact for file replacement. Use EnsureFileAccess for additive NTFS grants.");
                        Dependencies(transform.Dependencies);
                        Validator(transform.ValidateCommand);
                        Define(transform.Output);
                        break;
                    case DeleteFileNode delete:
                        PathProfile(delete.Path);
                        Define(delete.Output);
                        break;
                    case EnsureDirectoryNode directory:
                        PathProfile(directory.Path);
                        Profile(directory.Access);
                        Define(directory.Output);
                        break;
                    case EnsureSymlinkNode symlink:
                        PathProfile(symlink.Path);
                        PathProfile(symlink.Target);
                        Define(symlink.Output);
                        break;
                    case EnsureFileAccessNode access:
                        PathProfile(access.Path);
                        if (access.Access is null)
                            Error("FILE_ACCESS", $"{path} requires a file access specification.");
                        else
                            Profile(access.Access);
                        Define(access.Output);
                        break;
                    case WriteSecretFileNode secret:
                        Profile(secret.Path);
                        Profile(secret.Access);
                        if (secret.Access is not null &&
                            secret.Access.TrySelect(TargetOs.Windows, out var windowsAccess) &&
                            windowsAccess is NtfsFileAccess { Mode: NtfsAccessMode.Grant })
                            Error("SECRET_FILE_ACCESS", $"{path} requires NtfsAccessMode.Exact for secret files.");
                        Operand(secret.Secret);
                        if (secret.Secret is Operand<SecretRef>.Literal literal)
                            CheckSecret(literal.Value, path, null);
                        Define(secret.Output);
                        break;
                    case ServiceEnsureNode ensure:
                        Profile(ensure.Service);
                        if (inScopedIdentitySession && (ensure.DesiredState == ServiceState.Stopped ||
                            ensure.Service is { } service && service.TrySelect(TargetOs.Linux, out var linux) &&
                            linux is SystemdServiceSpec { User: not null } or SystemdServiceSpec { WorkingDirectory: not null }))
                            Error("ELEVATED_SESSION_SERVICE", $"{path} can stop a service that requires recovery beyond the elevated or run-as session.");
                        Dependencies(ensure.RestartOnChange);
                        Dependencies(ensure.ReloadOnChange);
                        if (ensure.ReloadOnChange.Count > 0)
                            ServiceReload(ensure.Service);
                        if (ensure.DesiredState is not (ServiceState.Running or ServiceState.Stopped))
                            Error("SERVICE_STATE", $"{path} requires Running or Stopped as its desired state.");
                        Define(ensure.Output);
                        break;
                    case ServiceActionNode action:
                        Profile(action.Service);
                        if (inScopedIdentitySession && action.Action is ServiceAction.Stop or ServiceAction.RestoreIfStoppedByRun)
                            Error("ELEVATED_SESSION_SERVICE", $"{path} requires stop tracking beyond the elevated or run-as session.");
                        if (action.Action == ServiceAction.Reload)
                            ServiceReload(action.Service);
                        Define(action.Output);
                        break;
                    case RebootNode reboot:
                        if (inSession)
                            Error("REBOOT_IN_SESSION", $"{path} cannot reboot inside a named session. Move the reboot outside the session.");
                        if (reboot.IfChanged is not null)
                            Dependencies(reboot.IfChanged);
                        if (reboot.Timeout <= TimeSpan.Zero || reboot.Timeout > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
                            Error("REBOOT_TIMEOUT", $"{path} requires a positive timer-compatible timeout.");
                        Define(reboot.Output);
                        break;
                    case ArtifactInstallNode install:
                        Profile(install.Artifact);
                        foreach (var os in OperatingSystems())
                        {
                            if (install.Artifact.TrySelect(os, out var spec) && !ValidArtifactSpec(spec))
                                Error("ARTIFACT_SPEC", $"{path} requires an HTTP(S) source, destination and a pinned SHA-256 digest.");
                        }
                        Define(install.Output);
                        break;
                    case ExecWriteNode exec:
                        CommandProfile(exec.Command);
                        Define(exec.Output);
                        break;
                    default:
                        Error("NODE_UNSUPPORTED", $"{path} has an unsupported node type.");
                        break;
                }

                IEnumerable<TargetOs> OperatingSystems() =>
                    targets.Select(target => target.Os).Where(os => Enum.IsDefined(os)).Distinct();

                void CheckReconcileMetadata(string kind, string name)
                {
                    if (string.IsNullOrWhiteSpace(kind) || kind.Any(char.IsControl))
                        Error("RECONCILE_KIND", $"{path} requires a nonblank reconcile kind without control characters.");
                    if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl))
                        Error("RECONCILE_NAME", $"{path} requires a nonblank reconcile name without control characters.");
                }

                void DefineReconcileOutput(ValueRef<ChangeResult>? output)
                {
                    if (output is null || output.IsTargetValue)
                        Error("RECONCILE_OUTPUT", $"{path} requires a non-inventory change output reference.");
                    else
                        Define(output);
                }

                void CheckReconcileVariant(ReconcileByTargetNode node, TargetHost target)
                {
                    var variant = reconciles!.Resolve(node, target, cancellationToken);
                    var hint = string.IsNullOrWhiteSpace(node.SelectionHint) ? "" : $" {node.SelectionHint}";
                    if (variant is null)
                    {
                        var message = node.Variants.Count == 0 ? "has no configured reconcile variants"
                            : "could not select a configured reconcile variant";
                        Error("RECONCILE_VARIANT", $"{path} {message} for target '{target.Id}'.{hint}");
                    }
                    else if (!variant.Probe.TrySelect(target.Os, out var probe))
                    {
                        Error("PLATFORM_MISSING", $"{path} has no {target.Os} profile in the selected reconcile variant for target '{target.Id}'.");
                    }
                    else
                    {
                        if (!ValidReconcileCommand(probe))
                            Error("RECONCILE_PROBE", $"{path} requires a valid {target.Os} probe command for target '{target.Id}'.");
                        CheckCommandSecretBindings(probe, target.Os);
                    }
                }

                void CheckOsBranch(IReadOnlyList<IrNode> body, TargetOs os, string label)
                {
                    if (body.Count == 0)
                        return;

                    var cohort = targets.Where(target => target.Os == os).ToArray();
                    Block(body, cohort, new HashSet<ValueRef>(defined), $"{path} / {label}",
                        selection.ForOs(os, cohort.Length > 0), inSession, inScopedIdentitySession: inScopedIdentitySession);
                }

                void ServiceReload(PlatformProfile<ServiceSpec>? profile)
                {
                    if (profile is null || !profile.HasLinux || targets.Count > 0 && targets.All(target => target.Os == TargetOs.Windows))
                        Error("SERVICE_RELOAD_UNSUPPORTED", $"{path} can only reload Linux systemd services.");
                }

                void Profile<T>(PlatformProfile<T>? profile)
                {
                    if (profile is null)
                        return;
                    if (profile.Reference is { } reference)
                    {
                        Dependencies([reference]);
                        return;
                    }
                    foreach (var os in OperatingSystems())
                    {
                        if (!profile.TrySelect(os, out _))
                            Error("PLATFORM_MISSING", $"{path} has no {os} profile.");
                    }
                }

                void CommandProfile(PlatformProfile<ShellCommand>? profile)
                {
                    Profile(profile);
                    CheckCommandSecrets(profile);
                }

                void CheckCommandSecrets(PlatformProfile<ShellCommand>? profile)
                {
                    if (profile is null || profile.Reference is not null)
                        return;
                    foreach (var os in OperatingSystems())
                    {
                        if (profile.TrySelect(os, out var command))
                            CheckCommandSecretBindings(command, os);
                    }
                }

                void CheckCommandSecretBindings(ShellCommand command, TargetOs os)
                {
                    if (command.SecretBindings is not { Count: > 0 } bindings)
                        return;

                    var comparer = os == TargetOs.Windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                    var seen = new HashSet<string>(comparer);
                    var envKeys = command.Environment?.Keys.ToHashSet(comparer);
                    foreach (var (envName, secretRef) in bindings)
                    {
                        if (!ShellCommand.IsValidEnvironmentName(envName))
                            Error("SECRET_BINDING_ENV", $"{path} has an invalid secret binding environment variable name '{envName}'.");
                        else if (!seen.Add(envName))
                            Error("SECRET_BINDING_ENV", $"{path} has duplicate secret binding environment variable name '{envName}' on {os}.");
                        else if (envKeys?.Contains(envName) == true)
                            Error("SECRET_BINDING_ENV", $"{path} secret binding '{envName}' collides with a plain environment variable.");

                        CheckSecret(secretRef, $"{path} secret binding '{envName}'", null);
                    }
                }

                void Define(ValueRef reference)
                {
                    _hostValues.Add(reference);
                    if (_controllerValues.Contains(reference) || !defined.Add(reference))
                        Error("VALUE_DUPLICATE", $"{path} defines output '{reference.Name}' more than once.");
                }

                void DefineController(ValueRef reference)
                {
                    if (reference.IsTargetValue || _hostValues.Contains(reference) || !_controllerValues.Add(reference))
                        Error("VALUE_DUPLICATE", $"{path} defines output '{reference.Name}' more than once.");
                }

                void WaitProbe<T>(PlatformProfile<T>? profile, ValueRef? probeOutput, ValueRef? waitOutput)
                {
                    if (profile is null)
                        Error("WAIT_UNTIL_PROBE", $"{path} requires a probe with a profile.");
                    else
                        Profile(profile);
                    if (waitOutput is null || waitOutput.IsTargetValue || !ReferenceEquals(waitOutput, probeOutput))
                        Error("WAIT_UNTIL_OUTPUT", $"{path} requires the probe and wait to share the same non-inventory output reference.");
                }

                void Validator(string? template)
                {
                    if (template is not null)
                        foreach (var os in OperatingSystems())
                            if (!FileValidationTemplate.IsValid(template, os))
                                Error("FILE_VALIDATION", $"{path} requires a {os} validation command with exactly one unquoted, whitespace-delimited %s argument.");
                }

                void PathProfile(PlatformProfile<string> profile)
                {
                    Profile(profile);
                    foreach (var os in OperatingSystems())
                    {
                        if (profile.TrySelect(os, out var value) && string.IsNullOrWhiteSpace(value))
                            Error("FILE_PATH", $"{path} requires a nonblank {os} path.");
                    }
                }

                void Dependencies(IEnumerable<ValueRef> references)
                {
                    foreach (var reference in references)
                    {
                        if (reference.TargetVariableName is { } variable)
                        {
                            foreach (var target in targets)
                                CheckTargetVariable(reference, variable, target, path);
                        }
                        else if (!reference.IsTargetValue && !defined.Contains(reference) && !_controllerValues.Contains(reference))
                            Error("VALUE_UNDEFINED", $"{path} uses '{reference.Name}' before it is defined in this scope.");
                    }
                }

                void Operand<T>(Operand<T> operand)
                {
                    if (operand is Operand<T>.Reference reference)
                        Dependencies([reference.Value]);
                }
            }
        }

        private void CheckExclusionReferences(TargetSelector selector, string path)
        {
            // A filter can omit a known exclusion. Validate names against the full inventory.
            foreach (var reference in ExclusionReferences(selector, excluded: false).Distinct())
            {
                switch (reference)
                {
                    case HostSelector host:
                        CheckName("host", host.Host, environment.Targets.Select(target => target.Id));
                        break;
                    case GroupSelector group:
                        CheckName("group", group.Group, environment.Targets.SelectMany(target => target.Groups));
                        break;
                }
            }

            void CheckName(string kind, string name, IEnumerable<string> knownNames)
            {
                var names = knownNames.ToHashSet(StringComparer.Ordinal);
                if (names.Contains(name))
                    return;

                Diagnostics.Add(new Diagnostic("SELECTOR_EXCLUSION_UNKNOWN", DiagnosticSeverity.Error,
                    $"{path} excludes by {kind} '{name}', which is unknown in environment '{environment.Name}'.",
                    environment.SourceFile, _source?.RootLine,
                    string.IsNullOrEmpty(name) ? null : SpellingSuggestion(name, names)));
            }
        }

        private static IEnumerable<TargetSelector> ExclusionReferences(TargetSelector selector, bool excluded) =>
            selector switch
            {
                ExceptSelector except => ExclusionReferences(except.Include, excluded)
                    .Concat(ExclusionReferences(except.Exclude, excluded: true)),
                IntersectSelector intersect => intersect.Selectors.SelectMany(child => ExclusionReferences(child, excluded)),
                UnionSelector union => union.Selectors.SelectMany(child => ExclusionReferences(child, excluded)),
                ExactlyOneSelector one => ExclusionReferences(one.Inner, excluded),
                HostSelector or GroupSelector when excluded => [selector],
                _ => []
            };

        private void CheckTargetVariable(ValueRef reference, string variable, TargetHost target, string path)
        {
            var targetOrigin = _source?.Targets.GetValueOrDefault(target.Id);
            if (!target.Variables.TryGetValue(variable, out var value))
            {
                Error("TARGET_VAR_REQUIRED", $"{path} requires variable '{variable}' on target '{target.Id}'.",
                    targetOrigin?.Line, targetOrigin?.FilePath);
            }
            else if (!reference.ValueType.IsInstanceOfType(value))
            {
                var origin = target.VariableOrigins.GetValueOrDefault(variable) ?? targetOrigin;
                Error("TARGET_VAR_TYPE",
                    $"{path} requires variable '{variable}' on target '{target.Id}' to be {reference.ValueType.Name}, but it is {value?.GetType().Name ?? "null"}.",
                    origin?.Line, origin?.FilePath);
            }
        }

        private void Rescue(FailurePolicy failure, IReadOnlyList<TargetHost> targets, HashSet<ValueRef> defined,
            string scope, TargetSelection selection, bool inSession, bool inScopedIdentitySession)
        {
            if (failure is FailurePolicy.Rescue rescue)
                Block(rescue.Body, targets, new HashSet<ValueRef>(defined), $"{scope} / Rescue", selection,
                    inSession, inScopedIdentitySession: inScopedIdentitySession);
        }

        private void CheckSecret(SecretRef? reference, string context, ConfigOrigin? origin)
        {
            if (reference is null || !ValidSecretSyntax(reference))
                Error("SECRET_REFERENCE", $"{context} has an invalid secret reference.", origin?.Line, origin?.FilePath);
            else if (!_providers.Contains(reference.Provider))
                Error("SECRET_PROVIDER", $"{context} refers to an unconfigured secret provider.", origin?.Line, origin?.FilePath);
        }

        private void Error(string code, string message, int? line = null, string? file = null) =>
            Diagnostics.Add(new Diagnostic(code, DiagnosticSeverity.Error, message,
                file ?? environment.SourceFile, line ?? _source?.RootLine));
    }

    private static string? SpellingSuggestion(string value, IEnumerable<string> names)
    {
        var best = names.Select(name => (Name: name, Distance: Distance(value, name)))
            .OrderBy(candidate => candidate.Distance).ThenBy(candidate => candidate.Name, StringComparer.Ordinal)
            .FirstOrDefault();
        return best.Name is not null && best.Distance <= Math.Clamp(value.Length / 3, 1, 3)
            ? $"Did you mean '{best.Name}'?" : null;
    }

    private static int Distance(string left, string right)
    {
        var previous = Enumerable.Range(0, right.Length + 1).ToArray();
        var current = new int[right.Length + 1];
        for (var i = 0; i < left.Length; i++)
        {
            current[0] = i + 1;
            for (var j = 0; j < right.Length; j++)
            {
                var substitution = previous[j] + (char.ToUpperInvariant(left[i]) == char.ToUpperInvariant(right[j]) ? 0 : 1);
                current[j + 1] = Math.Min(substitution, Math.Min(current[j] + 1, previous[j + 1] + 1));
            }
            (previous, current) = (current, previous);
        }
        return previous[right.Length];
    }
}
