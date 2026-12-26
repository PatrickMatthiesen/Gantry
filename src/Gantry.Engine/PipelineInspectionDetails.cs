using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;

namespace Gantry.Engine;

internal static class PipelineInspectionDetails
{
    private const string Unresolved = "unresolved";

    public static IReadOnlyDictionary<string, string>? Describe(IrNode node, IReadOnlyList<TargetHost> hosts,
        bool? scopedElevation, ConfigurationRedaction redaction, ReconcileSelections? reconciles)
    {
        var details = new DetailFields(redaction);
        AddNode(node, details);
        return details.Snapshot();

        void AddNode(IrNode operation, DetailFields fields)
        {
            switch (operation)
            {
                case WhenNode { IsOsBranch: false } conditional:
                    fields.AddMetadata("condition", Condition(conditional.Condition));
                    break;
                case AssertNode assertion:
                    fields.AddMetadata("condition", Condition(assertion.Condition));
                    fields.AddMetadata("gate", EnumName(assertion.Gate));
                    break;
                case ComputeNode compute:
                    fields.AddMetadata("value", Unresolved);
                    fields.AddReferences("dependencies", compute.Dependencies);
                    break;
                case LocalStepNode { Redacted: false } local:
                    fields.AddMetadata("result", Unresolved);
                    fields.AddReferences("dependencies", local.Dependencies);
                    break;
                case ReconcileNode reconcile when CanDescribe(reconcile):
                    AddReconcile(fields, reconcile);
                    break;
                case ReconcileByTargetNode byTarget:
                    AddVariants(fields, byTarget, hosts, reconciles);
                    break;
                case WaitUntilNode wait:
                    fields.AddMetadata("predicate", Unresolved);
                    AddNode(wait.Probe, fields);
                    break;
                case ReadExecNode read:
                    AddShell(fields, read.Command, "read", read.Redacted);
                    break;
                case ExecWriteNode write:
                    AddShell(fields, write.Command, "write", write.Redacted);
                    break;
                case ReadFileNode read:
                    fields.AddPath(read.Path);
                    break;
                case WriteFileNode write:
                    AddFileWrite(fields, write.Path, write.Access, write.Backup, write.ValidateCommand);
                    if (write.Content is Operand<ReadOnlyMemory<byte>>.Reference reference)
                    {
                        fields.AddMetadata("contentSource", Unresolved);
                        fields.AddReferences("dependencies", [reference.Value]);
                    }
                    break;
                case TransformFileNode transform:
                    AddFileWrite(fields, transform.Path, transform.Access, transform.Backup, transform.ValidateCommand);
                    fields.AddMetadata("contentSource", Unresolved);
                    fields.AddReferences("dependencies", transform.Dependencies);
                    break;
                case DeleteFileNode delete:
                    fields.AddPath(delete.Path);
                    fields.AddMetadata("state", "absent");
                    break;
                case EnsureDirectoryNode directory:
                    fields.AddPath(directory.Path);
                    fields.AddAccess(directory.Access);
                    break;
                case EnsureSymlinkNode symlink:
                    fields.AddPath(symlink.Path);
                    fields.AddProfile("linkTarget", symlink.Target, (target, prefix) => fields.Add("linkTarget", target, prefix));
                    break;
                case EnsureFileAccessNode access:
                    fields.AddPath(access.Path);
                    fields.AddAccess(access.Access);
                    break;
                case WriteSecretFileNode secret:
                    fields.AddPath(secret.Path);
                    fields.AddAccess(secret.Access);
                    break;
                case ReadServiceNode read:
                    fields.AddService(read.Service);
                    break;
                case ServiceEnsureNode ensure:
                    fields.AddService(ensure.Service);
                    fields.AddMetadata("desiredState", EnumName(ensure.DesiredState));
                    fields.AddReferences("restartOnChange", ensure.RestartOnChange);
                    fields.AddReferences("reloadOnChange", ensure.ReloadOnChange);
                    break;
                case ServiceActionNode action:
                    fields.AddService(action.Service);
                    fields.AddMetadata("action", EnumName(action.Action));
                    break;
                case RebootNode reboot:
                    fields.AddMetadata("timeoutMs", Milliseconds(reboot.Timeout));
                    if (reboot.IfChanged is { } triggers)
                        fields.AddReferences("ifChanged", triggers);
                    break;
                case ArtifactInstallNode install:
                    fields.AddProfile("destination", install.Artifact, (artifact, prefix) =>
                    {
                        fields.Add("destination", artifact.Destination, prefix);
                        fields.AddMetadata("extract", Flag(artifact.Extract), prefix);
                    });
                    break;
            }
        }

        void AddShell(DetailFields fields, PlatformProfile<ShellCommand> command, string access, bool redacted)
        {
            fields.AddMetadata("access", access);
            fields.AddMetadata("elevated", scopedElevation is { } elevated ? Flag(elevated)
                : hosts.Count == 0 ? Unresolved
                : hosts.All(host => host.Elevate) ? "true"
                : hosts.Any(host => host.Elevate) ? "mixed" : "false");
            if (command.Reference is not null)
            {
                fields.AddMetadata("command", redacted || redaction.OmitCommands ? "omitted" : Unresolved);
                fields.AddMetadata("timeoutMs", Unresolved);
                fields.AddMetadata("preserveShellState", Unresolved);
                return;
            }
            fields.AddProfile("command", command, (shell, prefix) =>
            {
                fields.AddCommand("command", shell.Script, prefix, redacted || shell.SecretBindings is { Count: > 0 });
                fields.AddMetadata("timeoutMs", shell.Timeout is { } timeout ? Milliseconds(timeout) : "default", prefix);
                fields.AddMetadata("preserveShellState", shell.PreserveShellState is { } preserve ? Flag(preserve) : "default", prefix);
            });
        }
    }

    private static void AddVariants(DetailFields fields, ReconcileByTargetNode node, IReadOnlyList<TargetHost> hosts,
        ReconcileSelections? reconciles)
    {
        if (reconciles is not null && hosts.Count == 0)
        {
            fields.AddMetadata("variantSelection", "none");
            return;
        }

        var selected = hosts.ToLookup(host => reconciles?.GetKey(node, host.Id));
        var hasSelections = selected.Any(group => group.Key is not null);
        var singleSelection = hasSelections && selected.Count == 1;
        if (!hasSelections || selected.Contains(null))
            fields.AddMetadata("variantSelection", Unresolved);

        var index = 0;
        foreach (var (name, variant) in node.Variants.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if ((hasSelections && !selected.Contains(name)) || !CanDescribe(variant))
                continue;

            var prefix = singleSelection ? "" : "variant" + (++index).ToString(CultureInfo.InvariantCulture);
            fields.Add(singleSelection ? "variant" : "name", name, prefix);
            fields.AddList("targets", selected[name].Select(host => host.Id), prefix);
            AddReconcile(fields, variant, prefix);
        }
    }

    private static void AddReconcile(DetailFields fields, ReconcileNode reconcile, string prefix = "")
    {
        fields.AddMetadata("apply", Unresolved, prefix);
        fields.AddReferences("dependencies", reconcile.Dependencies, prefix);
        if (reconcile.Probe.Reference is not null)
            fields.AddMetadata("probe", Unresolved, prefix);
        else if (reconcile.InspectionDetails is { } declared)
            foreach (var (key, value) in declared.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                fields.Add(key, value, prefix, redactKey: true);
    }

    private static void AddFileWrite(DetailFields fields, PlatformProfile<string> path,
        PlatformProfile<FileAccessSpec>? access, bool backup, string? validateCommand)
    {
        fields.AddPath(path);
        fields.AddAccess(access);
        fields.AddMetadata("backup", Flag(backup));
        fields.AddMetadata("hasValidation", Flag(validateCommand is not null));
        if (validateCommand is not null)
            fields.AddCommand("validateCommand", validateCommand);
    }

    private static bool CanDescribe(ReconcileNode node) => !node.Redacted && !HasSecretBindings(node.Probe);

    private static bool HasSecretBindings(PlatformProfile<ShellCommand> profile) =>
        (profile.TrySelect(TargetOs.Linux, out var linux) && linux.SecretBindings is { Count: > 0 }) ||
        (profile.TrySelect(TargetOs.Windows, out var windows) && windows.SecretBindings is { Count: > 0 });

    private static string EnumName<T>(T value) where T : struct, Enum =>
        JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    private static string Flag(bool value) => value ? "true" : "false";

    private static string Condition(Operand<bool> condition) => condition is Operand<bool>.Literal literal
        ? Flag(literal.Value) : Unresolved;

    private static string Milliseconds(TimeSpan value) => value.TotalMilliseconds.ToString(CultureInfo.InvariantCulture);

    private sealed class DetailFields(ConfigurationRedaction redaction)
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

        public IReadOnlyDictionary<string, string>? Snapshot() => _values.Count == 0 ? null : new ReadOnlyDictionary<string, string>(_values);

        public void Add(string key, string? value, string prefix = "", bool redactKey = false)
        {
            if (string.IsNullOrWhiteSpace(key) || key.Any(char.IsControl) || value is null || value.Any(char.IsControl))
                return;

            var displayKey = JsonNamingPolicy.CamelCase.ConvertName(redactKey ? redaction.RedactText(key) : key);
            if (prefix.Length != 0)
                displayKey = char.ToUpperInvariant(displayKey[0]) + displayKey[1..];
            if (redactKey)
            {
                var redactedKey = redaction.RedactText(displayKey);
                // Mask metadata that completes a secret across the generated prefix boundary.
                displayKey = prefix.Length != 0 && redaction.RedactText(prefix + displayKey) != redaction.RedactText(prefix) + redactedKey
                    ? "[REDACTED]" : redactedKey;
            }
            _values.TryAdd(prefix + displayKey, redaction.RedactText(value));
        }

        // These are Gantry-generated flags and markers. Inventory literals like "false" can match them.
        public void AddMetadata(string key, string value, string prefix = "") =>
            _values.TryAdd(prefix.Length == 0 ? key : prefix + char.ToUpperInvariant(key[0]) + key[1..], value);

        public void AddCommand(string key, string script, string prefix = "", bool omit = false)
        {
            if (omit || redaction.OmitCommands)
                AddMetadata(key, "omitted", prefix);
            else
                Add(key, DisplayText.Summarize(redaction.RedactText(script), new()) ?? "", prefix);
        }

        public void AddReferences(string key, IEnumerable<ValueRef> references, string prefix = "") =>
            AddList(key, references.Select(reference => reference.Name), prefix);

        public void AddPath(PlatformProfile<string> path) => AddProfile("path", path, (value, prefix) => Add("path", value, prefix));

        public void AddAccess(PlatformProfile<FileAccessSpec>? profile)
        {
            if (profile is null)
                return;

            AddProfile("permissions", profile, (access, prefix) =>
            {
                switch (access)
                {
                    case PosixFileAccess posix:
                        Add("owner", posix.Owner, prefix);
                        Add("group", posix.Group, prefix);
                        AddMetadata("mode", Convert.ToString((int)posix.Mode, 8).PadLeft(4, '0'), prefix);
                        break;
                    case NtfsFileAccess ntfs:
                        AddMetadata("accessMode", EnumName(ntfs.Mode), prefix);
                        AddList("read", ntfs.Read, prefix);
                        AddList("write", ntfs.Write, prefix);
                        AddList("fullControl", ntfs.FullControl, prefix);
                        break;
                }
            });
        }

        public void AddService(PlatformProfile<ServiceSpec> profile) => AddProfile("service", profile, (service, prefix) =>
        {
            Add("service", service.Name, prefix);
            switch (service)
            {
                case SystemdServiceSpec systemd:
                    Add("user", systemd.User, prefix);
                    Add("workingDirectory", systemd.WorkingDirectory, prefix);
                    if (systemd.Enabled is { } enabled)
                        AddMetadata("enabled", Flag(enabled), prefix);
                    break;
                case WindowsServiceSpec windows:
                    Add("account", windows.Account, prefix);
                    AddMetadata("startupType", EnumName(windows.StartupType), prefix);
                    break;
            }
        });

        public void AddProfile<T>(string key, PlatformProfile<T> profile, Action<T, string> add)
        {
            if (profile.Reference is not null)
            {
                AddMetadata(key, Unresolved);
                return;
            }

            var hasLinux = profile.TrySelect(TargetOs.Linux, out var linux);
            var hasWindows = profile.TrySelect(TargetOs.Windows, out var windows);
            if (hasLinux && hasWindows && EqualityComparer<T>.Default.Equals(linux, windows))
            {
                add(linux!, "");
                return;
            }

            if (hasLinux)
                add(linux!, hasWindows ? "linux" : "");
            if (hasWindows)
                add(windows!, hasLinux ? "windows" : "");
        }

        public void AddList(string key, IEnumerable<string> values, string prefix)
        {
            var display = string.Join(", ", values);
            if (display.Length != 0)
                Add(key, display, prefix);
        }
    }
}
