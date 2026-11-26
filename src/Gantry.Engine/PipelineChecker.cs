using System.Diagnostics;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;

namespace Gantry.Engine;

public sealed class PipelineChecker
{
    public CheckResult Check(EngineRequest request, CancellationToken cancellationToken = default) =>
        CheckTimed(request, cancellationToken).Result;

    public (CheckResult Result, TimeSpan Duration) CheckTimed(
        EngineRequest request, CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        var validation = new Validation(request.Environment, cancellationToken);
        validation.Check(request.Pipeline);
        return (new CheckResult(validation.Diagnostics.ToArray()), Stopwatch.GetElapsedTime(started));
    }

    public static InputValidationResult ValidateInputs(EnvironmentConfig environment, InputSchema schema)
    {
        var validation = new Validation(environment, default);
        validation.CheckInputs(schema);
        validation.CheckInputSecrets();
        return new InputValidationResult(validation.Diagnostics);
    }

    public static Diagnostic InvalidInput(EnvironmentConfig environment, string input, string message)
    {
        var source = EnvironmentSources.Find(environment);
        int? line = source?.InputLines.GetValueOrDefault(input);
        return new Diagnostic("INPUT_VALUE", DiagnosticSeverity.Error, message, source?.File,
            line is > 0 ? line : source?.InputsLine);
    }

    internal static bool ValidSecretSyntax(SecretRef reference) =>
        char.IsAsciiLetterOrDigit(reference.Provider[0]) &&
        reference.Provider.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.') &&
        reference.Key.All(character => !char.IsWhiteSpace(character) && !char.IsControl(character)) &&
        reference.Version.All(character => !char.IsWhiteSpace(character) && !char.IsControl(character));

    private sealed class Validation(EnvironmentConfig environment, CancellationToken cancellationToken)
    {
        private readonly EnvironmentSource? _source = EnvironmentSources.Find(environment);
        private readonly HashSet<string> _providers = environment.SecretProviders.Select(provider => provider.Id)
            .ToHashSet(StringComparer.Ordinal);

        public List<Diagnostic> Diagnostics { get; } = [];

        public void Check(Pipeline pipeline)
        {
            cancellationToken.ThrowIfCancellationRequested();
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
            if (pipeline.Inputs is { } schema)
                CheckInputs(schema);

            CheckInputSecrets();
            Block(pipeline.Body, environment.Targets, [], pipeline.Name);
        }

        public void CheckInputSecrets()
        {
            foreach (var (key, value) in environment.Inputs)
            {
                if (value is SecretRef reference)
                {
                    var line = _source?.InputLines.GetValueOrDefault(key);
                    CheckSecret(reference, $"Input '{key}'", line is > 0 ? line : _source?.InputsLine);
                }
            }
        }

        public void CheckInputs(InputSchema schema)
        {
            Diagnostics.AddRange(schema.Validate(environment.Inputs, _source?.File, _source?.InputLines)
                .Diagnostics.Select(diagnostic => diagnostic with { Line = diagnostic.Line ?? _source?.InputsLine }));
            var known = schema.Fields.Select(field => field.Name).ToHashSet(StringComparer.Ordinal);
            var unknown = environment.Inputs.Keys.Where(key => !known.Contains(key)).Order(StringComparer.Ordinal);
            var index = Diagnostics.FindIndex(diagnostic => diagnostic.Code == "INPUT_UNKNOWN");
            foreach (var key in unknown)
            {
                var best = known.Select(name => (Name: name, Distance: Distance(key, name)))
                    .OrderBy(candidate => candidate.Distance).ThenBy(candidate => candidate.Name, StringComparer.Ordinal)
                    .FirstOrDefault();
                if (best.Name is not null && best.Distance <= Math.Clamp(key.Length / 3, 1, 3))
                    Diagnostics[index] = Diagnostics[index] with { Suggestion = $"Did you mean '{best.Name}'?" };
                index++;
            }
        }

        private void CheckProvider(SecretProviderConfig provider)
        {
            var source = _source?.Providers.GetValueOrDefault(provider.Id);
            switch (provider.Kind)
            {
                case "env":
                    if (provider.Settings.TryGetValue("prefix", out var prefix) && prefix is not string)
                        Invalid("prefix", "must be a string");
                    break;
                case "file":
                    if (provider.Settings.GetValueOrDefault("rootDirectory") is not string directory ||
                        !Path.IsPathFullyQualified(directory) || directory.Contains('\0'))
                        Invalid("rootDirectory", "must be an absolute directory path");
                    break;
                case "azureKeyVault":
                case "azure-key-vault":
                    if (provider.Settings.GetValueOrDefault("vaultUri") is not string address ||
                        !Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                        string.IsNullOrEmpty(uri.Host) || uri.UserInfo.Length != 0 ||
                        uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.AbsolutePath != "/")
                        Invalid("vaultUri", "must be an HTTPS vault endpoint");
                    break;
                default:
                    Error("SECRET_PROVIDER_CONFIG", $"Secret provider '{provider.Id}' has an unsupported kind.", source?.KindLine);
                    break;
            }

            void Invalid(string key, string requirement)
            {
                int? line = source?.SettingLines.GetValueOrDefault(key);
                Error("SECRET_PROVIDER_CONFIG", $"Secret provider '{provider.Id}' setting '{key}' {requirement}.",
                    line is > 0 ? line : source?.Line);
            }
        }

        private void Block(IReadOnlyList<IrNode> nodes, IReadOnlyList<TargetHost> targets,
            HashSet<ValueRef> defined, string scope)
        {
            foreach (var node in nodes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = $"{scope} / {node.Name}";
                switch (node)
                {
                    case ScopeNode nested:
                        IReadOnlyList<TargetHost> selected;
                        try
                        {
                            selected = nested.Targets.Resolve(environment.Targets);
                            if (selected.Count == 0)
                                Error("SELECTOR_EMPTY", $"{path} selects no targets.");
                        }
                        catch (InvalidOperationException)
                        {
                            Error("SELECTOR_CARDINALITY", $"{path} has a selector that does not match exactly one target.");
                            selected = [];
                        }
                        if (nested.MaxInFlight is <= 0)
                            Error("SCOPE_CONCURRENCY", $"{path} requires a positive MaxInFlight.");
                        var inherited = selected.All(target => targets.Any(parent => parent.Id == target.Id))
                            ? defined : [];
                        Block(nested.Body, selected, new HashSet<ValueRef>(inherited), path);
                        Rescue(nested.OnFailure, selected, inherited, path);
                        break;
                    case SessionNode session:
                        if (session.Shell is { } shell)
                        {
                            foreach (var target in targets)
                            {
                                if (!Enum.IsDefined(shell) || shell == ShellKind.Sh && target.Os == TargetOs.Windows)
                                    Error("SESSION_SHELL", $"{path} requests {shell}, which is incompatible with target '{target.Id}' ({target.Os}).");
                            }
                        }
                        var sessionValues = new HashSet<ValueRef>(defined);
                        Block(session.Init, targets, sessionValues, $"{path} / Init");
                        Block(session.Body, targets, sessionValues, path);
                        Rescue(session.OnFailure, targets, defined, path);
                        break;
                    case WhenNode conditional:
                        Operand(conditional.Condition);
                        Block(conditional.ThenBody, targets, new HashSet<ValueRef>(defined), $"{path} / Then");
                        Block(conditional.OtherwiseBody, targets, new HashSet<ValueRef>(defined), $"{path} / Otherwise");
                        break;
                    case AssertNode assertion:
                        Operand(assertion.Condition);
                        break;
                    case ComputeNode compute:
                        Dependencies(compute.Dependencies);
                        Define(compute.Output);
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
                        Profile(read.Command);
                        Define(read.Output);
                        break;
                    case WriteFileNode write:
                        Profile(write.Path);
                        Profile(write.Access);
                        Operand(write.Content);
                        Define(write.Output);
                        break;
                    case TransformFileNode transform:
                        Profile(transform.Path);
                        Profile(transform.Access);
                        Dependencies(transform.Dependencies);
                        Define(transform.Output);
                        break;
                    case WriteSecretFileNode secret:
                        Profile(secret.Path);
                        Profile(secret.Access);
                        Operand(secret.Secret);
                        if (secret.Secret is Operand<SecretRef>.Literal literal)
                            CheckSecret(literal.Value, path, null);
                        Define(secret.Output);
                        break;
                    case ServiceEnsureNode ensure:
                        Profile(ensure.Service);
                        Dependencies(ensure.RestartOnChange);
                        if (ensure.DesiredState is not (ServiceState.Running or ServiceState.Stopped))
                            Error("SERVICE_STATE", $"{path} requires Running or Stopped as its desired state.");
                        Define(ensure.Output);
                        break;
                    case ServiceActionNode action:
                        Profile(action.Service);
                        Define(action.Output);
                        break;
                    case ArtifactInstallNode install:
                        Profile(install.Artifact);
                        foreach (var os in OperatingSystems())
                        {
                            if (install.Artifact.TrySelect(os, out var spec) &&
                                (!spec.Source.IsAbsoluteUri || spec.Source.Scheme is not ("http" or "https") ||
                                    spec.Sha256.Length != 64 || !spec.Sha256.All(char.IsAsciiHexDigit) ||
                                    string.IsNullOrWhiteSpace(spec.Destination)))
                                Error("ARTIFACT_SPEC", $"{path} requires an HTTP(S) source, destination and a pinned SHA-256 digest.");
                        }
                        Define(install.Output);
                        break;
                    case ExecWriteNode exec:
                        Profile(exec.Command);
                        Define(exec.Output);
                        break;
                    default:
                        Error("NODE_UNSUPPORTED", $"{path} has an unsupported node type.");
                        break;
                }

                IEnumerable<TargetOs> OperatingSystems() =>
                    targets.Select(target => target.Os).Where(os => Enum.IsDefined(os)).Distinct();

                void Profile<T>(PlatformProfile<T>? profile)
                {
                    if (profile is null)
                        return;
                    foreach (var os in OperatingSystems())
                    {
                        if (!profile.TrySelect(os, out _))
                            Error("PLATFORM_MISSING", $"{path} has no {os} profile.");
                    }
                }

                void Define(ValueRef reference)
                {
                    if (!defined.Add(reference))
                        Error("VALUE_DUPLICATE", $"{path} defines output '{reference.Name}' more than once.");
                }

                void Dependencies(IEnumerable<ValueRef> references)
                {
                    foreach (var reference in references)
                    {
                        if (!defined.Contains(reference))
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

        private void Rescue(FailurePolicy failure, IReadOnlyList<TargetHost> targets, HashSet<ValueRef> defined, string scope)
        {
            if (failure is FailurePolicy.Rescue rescue)
                Block(rescue.Body, targets, new HashSet<ValueRef>(defined), $"{scope} / Rescue");
        }

        private void CheckSecret(SecretRef? reference, string context, int? line)
        {
            if (reference is null || !ValidSecretSyntax(reference))
                Error("SECRET_REFERENCE", $"{context} has an invalid secret reference.", line);
            else if (!_providers.Contains(reference.Provider))
                Error("SECRET_PROVIDER", $"{context} refers to an unconfigured secret provider.", line);
        }

        private void Error(string code, string message, int? line = null) =>
            Diagnostics.Add(new Diagnostic(code, DiagnosticSeverity.Error, message, _source?.File, line ?? _source?.RootLine));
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
