using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;

namespace Gantry.Modules.Docker;

/// <summary>The desired state of the containers in a Compose project.</summary>
public enum ComposeStackState
{
    Running,
    Stopped,
    Absent
}

/// <summary>The image pull policy for a changed Docker Compose up operation.</summary>
public enum ComposePullPolicy
{
    Missing,
    Always,
    Never
}

public static class ComposeStackExtensions
{
    /// <summary>Reconciles a project defined by one Docker Compose file.</summary>
    public static ValueRef<ChangeResult> EnsureComposeStack(this StepBuilder s, string composeFile,
        ComposeStackState state = ComposeStackState.Running, string? workingDirectory = null,
        string? projectName = null, string? envFile = null, IEnumerable<string>? profiles = null,
        ComposePullPolicy pull = ComposePullPolicy.Missing, bool removeOrphans = false,
        bool wait = false, TimeSpan? waitTimeout = null, bool removeVolumes = false,
        IEnumerable<ValueRef<ChangeResult>>? recreateOnChange = null, string? name = null) =>
        EnsureComposeStack(s, [composeFile], state, workingDirectory, projectName, envFile, profiles,
            pull, removeOrphans, wait, waitTimeout, removeVolumes, recreateOnChange, name);

    /// <summary>Reconciles a project defined by one or more ordered Docker Compose files.</summary>
    /// <remarks>
    /// Requires Docker Compose v2 on the target. Files are interpreted relative to the optional working
    /// directory on that target. Pull and wait options apply only when an up operation is needed.
    /// Stopped does not create containers. Absent also detects declared, project-managed networks
    /// and, when requested, volumes left over after containers have been removed. Resources attached
    /// to remaining project containers do not independently drive removal. One-off containers do not
    /// drive reconciliation. A change in a declared trigger forces recreation on a Running apply
    /// when the selected services have desired replicas. Running orphan removal requires at least
    /// one selected service because Compose up does not support orphan-only cleanup without services.
    /// </remarks>
    public static ValueRef<ChangeResult> EnsureComposeStack(this StepBuilder s, IEnumerable<string> composeFiles,
        ComposeStackState state = ComposeStackState.Running, string? workingDirectory = null,
        string? projectName = null, string? envFile = null, IEnumerable<string>? profiles = null,
        ComposePullPolicy pull = ComposePullPolicy.Missing, bool removeOrphans = false,
        bool wait = false, TimeSpan? waitTimeout = null, bool removeVolumes = false,
        IEnumerable<ValueRef<ChangeResult>>? recreateOnChange = null, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(composeFiles);
        var files = composeFiles.ToArray();
        var enabledProfiles = profiles?.ToArray() ?? [];
        var triggers = recreateOnChange?.Distinct().ToArray() ?? [];
        if (files.Length == 0)
            throw new ArgumentException("At least one Compose file is required.", nameof(composeFiles));
        foreach (var file in files)
            ValidatePath(file, nameof(composeFiles));
        if (workingDirectory is not null)
            ValidatePath(workingDirectory, nameof(workingDirectory));
        if (envFile is not null)
            ValidatePath(envFile, nameof(envFile));
        if (projectName is not null && !IsProjectName(projectName))
            throw new ArgumentException("Expected a valid Compose project name.", nameof(projectName));
        foreach (var profile in enabledProfiles)
            if (profile is null || (profile != "*" && !Regex.IsMatch(profile, @"\A[A-Za-z0-9][A-Za-z0-9_.-]*\z")))
                throw new ArgumentException("Expected a valid Compose profile name.", nameof(profiles));
        if (!Enum.IsDefined(state))
            throw new ArgumentOutOfRangeException(nameof(state));
        if (!Enum.IsDefined(pull))
            throw new ArgumentOutOfRangeException(nameof(pull));
        if (triggers.Any(trigger => trigger is null))
            throw new ArgumentException("Change triggers must be nonnull references.", nameof(recreateOnChange));
        if (state != ComposeStackState.Running && (pull != ComposePullPolicy.Missing || wait || waitTimeout.HasValue || triggers.Length > 0))
            throw new ArgumentException("Pull, wait and recreation options require Running state.", nameof(state));
        if (state == ComposeStackState.Stopped && removeOrphans)
            throw new ArgumentException("Orphan removal requires Running or Absent state.", nameof(removeOrphans));
        if (state != ComposeStackState.Absent && removeVolumes)
            throw new ArgumentException("Volume removal requires Absent state.", nameof(removeVolumes));
        if (waitTimeout is { } duration &&
            (!wait || duration <= TimeSpan.Zero || duration > TimeSpan.FromDays(1) ||
                duration.Ticks % TimeSpan.TicksPerSecond != 0))
            throw new ArgumentOutOfRangeException(nameof(waitTimeout), "Wait timeout requires wait and a positive whole number of seconds up to one day.");

        var options = new StackOptions(files, workingDirectory, projectName, envFile, enabledProfiles,
            state, pull, removeOrphans, wait, waitTimeout, removeVolumes);
        var inspectionDetails = new Dictionary<string, string>
        {
            ["composeFiles"] = string.Join(", ", files),
            ["state"] = state.ToString().ToLowerInvariant()
        };
        if (projectName is not null)
            inspectionDetails.Add("projectName", projectName);
        if (workingDirectory is not null)
            inspectionDetails.Add("workingDirectory", workingDirectory);
        if (enabledProfiles.Length > 0)
            inspectionDetails.Add("profiles", string.Join(", ", enabledProfiles));
        if (state is ComposeStackState.Running)
        {
            inspectionDetails.Add("pull", pull.ToString().ToLowerInvariant());
            inspectionDetails.Add("wait", wait.ToString().ToLowerInvariant());
        }
        if (waitTimeout is { } timeout)
            inspectionDetails.Add("waitTimeout", timeout.ToString("c", CultureInfo.InvariantCulture));
        if (state is not ComposeStackState.Stopped)
            inspectionDetails.Add("removeOrphans", removeOrphans.ToString().ToLowerInvariant());
        if (state is ComposeStackState.Absent)
            inspectionDetails.Add("removeVolumes", removeVolumes.ToString().ToLowerInvariant());

        return s.Reconcile<ApplyState>(
            kind: "docker-compose",
            name: name ?? $"Ensure Compose stack {projectName ?? files[0]} {state}",
            inspectionDetails: inspectionDetails,
            probe: PlatformProfile.Select(Probe(options, TargetOs.Linux), Probe(options, TargetOs.Windows)),
            decide: (result, values) => Decide(options, result, triggers.Any(trigger => values.Read(trigger).Changed)),
            apply: (decision, _) => Apply(options, decision),
            dependencies: triggers,
            result: state == ComposeStackState.Absent ? result => VerifyAbsent(options, result) : null,
            probeScope: ProbeScope(files, envFile, workingDirectory));
    }

    private static ReconcileProbeScope ProbeScope(string[] files, string? envFile, string? workingDirectory)
    {
        List<string> inputs = [.. files.Select(FromWorkingDirectory)];
        List<string> directories = workingDirectory is null ? [] : [workingDirectory];
        // Compose resolves service env_file and other relative inputs from the first file's directory.
        var separator = inputs[0].LastIndexOfAny(['/', '\\']);
        if (separator >= 0)
            directories.Add(inputs[0][..(separator + 1)]);
        if (envFile is not null)
            inputs.Add(FromWorkingDirectory(envFile));
        else
            inputs.Add(FromWorkingDirectory(".env"));

        return new ReconcileProbeScope(files: inputs, directories: directories);

        string FromWorkingDirectory(string path) => workingDirectory is null || path.StartsWith('/') ||
            path.StartsWith('\\') || (path.Length >= 2 && path[1] == ':')
            ? path
            : workingDirectory + "/" + path;
    }

    private static bool IsProjectName(string value) => Regex.IsMatch(value, @"\A[a-z0-9][a-z0-9_-]*\z");
    private static bool IsServiceName(string value) => Regex.IsMatch(value, @"\A[A-Za-z0-9_.-]+\z");
    private static bool IsContainerId(string value) => Regex.IsMatch(value, @"\A[0-9a-f]{12,64}\z");
    private static bool IsHash(string value) => Regex.IsMatch(value, @"\A[0-9a-f]{64}\z");

    private static void ValidatePath(string? path, string parameter)
    {
        if (string.IsNullOrWhiteSpace(path) || path != path.Trim() || path.StartsWith('-') ||
            path.Any(char.IsControl) || path.Contains("://", StringComparison.Ordinal))
            throw new ArgumentException("Expected a nonblank target path without control characters or a leading option prefix.", parameter);
    }

    private const string LinuxMarker = "gantry-compose-linux";
    private const string WindowsMarker = "gantry-compose-windows";
    private const string ConfigMarker = "gantry-compose-config";
    private const string HashMarker = "gantry-compose-hashes";
    private const string DeclaredMarker = "gantry-compose-declared";
    private const string ContainerMarker = "gantry-compose-containers";
    private const string NetworkMarker = "gantry-compose-networks";
    private const string VolumeMarker = "gantry-compose-volumes";

    private const string InspectFormat = """
        {"Id":{{json .Id}},"Service":{{json (index .Config.Labels "com.docker.compose.service")}},"ConfigHash":{{with index .Config.Labels "com.docker.compose.config-hash"}}{{json .}}{{else}}""{{end}},"OneOff":{{json (index .Config.Labels "com.docker.compose.oneoff")}},"Name":{{json .Name}},"State":{{json .State.Status}},"ExitCode":{{json .State.ExitCode}},"Health":{{with index .State "Health"}}{{json .Status}}{{else}}""{{end}},"Networks":[{{$sep := ""}}{{range $name, $network := .NetworkSettings.Networks}}{{$sep}}{{json $name}}{{$sep = ","}}{{end}}],"Volumes":[{{$sep := ""}}{{range .Mounts}}{{if eq .Type "volume"}}{{$sep}}{{json .Name}}{{$sep = ","}}{{end}}{{end}}]}
        """;

    private static string ResourceFormat(string kind) =>
        """{"Name":{{json .Name}},"Project":{{json (.Label "com.docker.compose.project")}},"Key":{{json (.Label "com.docker.compose.KIND")}}}"""
            .Replace("KIND", kind, StringComparison.Ordinal);

    private static string ResourceListCommand(TargetOs os, string kind)
    {
        string[] arguments = [kind, "ls", "--filter", "label=com.docker.compose.project", "--format", ResourceFormat(kind)];
        return os == TargetOs.Linux
            ? "docker " + string.Join(" ", arguments.Select(PosixLiteral)) + " || exit \"$?\""
            : "(Invoke-Docker @(" + string.Join(", ", arguments.Select(PowerShellLiteral)) + ")).Trim() | Where-Object { $_.Length -gt 0 }";
    }

    private static ShellCommand Probe(StackOptions options, TargetOs os) =>
        Script(options, os, ProbeBody(options, os));

    private static string ProbeBody(StackOptions options, TargetOs os)
    {
        var config = ComposeCommand(options, os, ["config", "--format", "json"]);
        // Hash the resolved model, including env_file values. Hashing the original files does not
        // resolve service env_file entries on some Compose versions. Compose escapes literal
        // dollars in its canonical output, so reload with normal interpolation to decode values.
        // The hash model rewriters decode member names, which interpolation does not visit.
        // The canonical model is already validated and normalized. Do not add implicit
        // dependencies on resolved volumes_from container IDs when loading it again.
        var hashes = ComposeCommand(options with { Files = ["-"], Profiles = ["*"] }, os,
            ["config", "--no-consistency", "--no-normalize", "--hash", "*"]);
        var declared = ComposeCommand(options with { Profiles = ["*"] }, os, ["config", "--no-consistency", "--services"]);
        var ps = ComposeCommand(options, os, ["ps", "--all", "--quiet"]);
        if (os == TargetOs.Linux)
        {
            var inspect = $"docker inspect --type container --format {PosixLiteral(InspectFormat)}";
            return $$"""
                config=$({{config}}) || exit "$?"
                declared=$({{declared}}) || exit "$?"
                ids=$({{ps}}) || exit "$?"
                containers=$(
                    if [ -n "$ids" ]; then
                        while IFS= read -r id; do
                            case "$id" in ''|*[!0123456789abcdef]*) exit 1 ;; esac
                            if [ "${#id}" -lt 12 ] || [ "${#id}" -gt 64 ]; then exit 1; fi
                            {{inspect}} "$id" || exit "$?"
                        done <<GANTRY_COMPOSE_IDS
                $ids
                GANTRY_COMPOSE_IDS
                    fi
                ) || exit "$?"
                hash_config=$(printf '%s\n' "$containers" '{{ConfigMarker}}' "$config" | LC_ALL=C awk {{PosixLiteral(LinuxHashModel)}}) || exit "$?"
                hashes=$(printf '%s\n' "$hash_config" | {{hashes}}) || exit "$?"
                printf '%s\n' '{{LinuxMarker}}' '{{ConfigMarker}}' "$config" '{{HashMarker}}'
                if [ -n "$hashes" ]; then printf '%s\n' "$hashes"; fi
                printf '%s\n' '{{DeclaredMarker}}'
                if [ -n "$declared" ]; then printf '%s\n' "$declared"; fi
                printf '%s\n' '{{ContainerMarker}}'
                if [ -n "$containers" ]; then printf '%s\n' "$containers"; fi
                printf '%s\n' '{{NetworkMarker}}'
                {{(options.State == ComposeStackState.Absent ? ResourceListCommand(os, "network") : "")}}
                printf '%s\n' '{{VolumeMarker}}'
                {{(options.RemoveVolumes ? ResourceListCommand(os, "volume") : "")}}
                """;
        }

        return $$"""
            $config = {{config}}
            $declared = ({{declared}}).Trim()
            $ids = ({{ps}}).Trim()
            $containers = @(
                if ($ids.Length -gt 0) {
                    foreach ($id in ($ids -split '\r?\n')) {
                        if ($id -cnotmatch '\A[0-9a-f]{12,64}\z') { throw 'Invalid Compose container ID.' }
                        (Invoke-Docker @('inspect', '--type', 'container', '--format', {{PowerShellLiteral(InspectFormat)}}, $id)).TrimEnd([char]13, [char]10)
                    }
                }
            )
            {{WindowsHashModel}}
            $hashes = ({{hashes}} -standardInput $hashConfig).Trim()
            '{{WindowsMarker}}'
            '{{ConfigMarker}}'
            $config.TrimEnd([char]13, [char]10)
            '{{HashMarker}}'
            if ($hashes.Length -gt 0) { $hashes }
            '{{DeclaredMarker}}'
            if ($declared.Length -gt 0) { $declared }
            '{{ContainerMarker}}'
            $containers
            '{{NetworkMarker}}'
            {{(options.State == ComposeStackState.Absent ? ResourceListCommand(os, "network") : "")}}
            '{{VolumeMarker}}'
            {{(options.RemoveVolumes ? ResourceListCommand(os, "volume") : "")}}
            """;
    }

    // Work on canonical JSON rather than the original Compose files. Decode escaped dollars in
    // member names and rewrite service-level references. Quoted values elsewhere (including
    // environment values and extensions) remain unchanged. Compose resolves these references before labeling containers.
    // Its canonical JSON uses two-space indentation and a separate line for every service and
    // dependency object. A missing referenced container is left unresolved for Compose up.
    internal const string LinuxHashModel = """
        !model {
            if ($0 == "gantry-compose-config") { model = 1; next }
            if ($0 == "") next
            split($0, a, "\"")
            if (a[2] != "Id" || a[4] !~ /^[0-9a-f]+$/ || length(a[4]) != 64 ||
                a[6] != "Service" || a[8] !~ /^[A-Za-z0-9_.-]+$/ ||
                a[14] != "OneOff" || tolower(a[16]) !~ /^(true|false)$/ ||
                a[18] != "Name" || a[20] !~ /^\/[A-Za-z0-9][A-Za-z0-9_.-]*$/) exit 1
            key = ":" a[8]
            if (tolower(a[16]) == "false" && (!(key in names) || a[20] < names[key])) {
                names[key] = a[20]
                ids[key] = a[4]
            }
            next
        }
        {
            lines[++n] = $0
            if ($0 == "  \"services\": {") { services = 1; next }
            if ($0 ~ /^  }[,]?$/) services = 0
            if (services && $0 ~ /^    "[A-Za-z0-9_.-]+": \{$/) {
                split($0, a, "\"")
                selected[":" a[2]] = 1
            }
        }
        END {
            if (!model) exit 1
            services = 0
            section = ""
            for (i = 1; i <= n; i++) {
                row = lines[i]
                if (row == "  \"services\": {") services = 1
                if (row ~ /^  }[,]?$/) services = 0
                if (services) {
                    if (row == "      \"depends_on\": {") section = "depends"
                    else if (row == "      \"volumes_from\": [") section = "volumes"
                    else if (row == "      }" || row == "      }," || row == "      ]" || row == "      ],") {
                        if (section == "depends") sub(/,$/, "", output[k])
                        section = ""
                    } else if (section == "depends" && row ~ /^        "[A-Za-z0-9_.-]+": \{$/) {
                        split(row, a, "\"")
                        if (!((":" a[2]) in selected)) {
                            do { i++ } while (i <= n && lines[i] !~ /^        }[,]?$/)
                            if (i > n) exit 1
                            continue
                        }
                    } else if (section == "volumes" && row ~ /^        "[A-Za-z0-9_.:\/-]+"[,]?$/) {
                        split(row, a, "\"")
                        split(a[2], ref, ":")
                        key = ":" ref[1]
                        if (ref[1] == "container" && ref[2] != "")
                            sub(/"[^"]+"/, "\"" ref[2] "\"", row)
                        else if ((key in selected) && (key in ids))
                            sub(/"[^"]+"/, "\"" ids[key] "\"", row)
                    } else if (row ~ /^      "(network_mode|ipc|pid)": "service:[A-Za-z0-9_.-]+"[,]?$/) {
                        split(row, a, "\"")
                        key = ":" substr(a[4], 9)
                        if ((key in selected) && (key in ids))
                            sub(/"service:[^"]+"/, "\"container:" ids[key] "\"", row)
                    }
                }
                if (match(row, /^ *"([^"\\]|\\.)*":/)) {
                    prefix = substr(row, 1, RLENGTH)
                    suffix = substr(row, RLENGTH + 1)
                    gsub(/\$\$/, "$", prefix)
                    row = prefix suffix
                }
                output[++k] = row
            }
            for (i = 1; i <= k; i++) print output[i]
        }
        """;

    // Keep the same line-level transformation on Windows to avoid reserializing arbitrary
    // Compose data (PowerShell JSON conversion can change case-sensitive keys and numbers).
    internal const string WindowsHashModel = """
        $byService = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
        foreach ($row in $containers) {
            $item = ConvertFrom-Json -InputObject $row
            if ($item.Id -cnotmatch '\A[0-9a-f]{64}\z' -or
                $item.Service -cnotmatch '\A[A-Za-z0-9_.-]+\z' -or
                $item.Name -cnotmatch '\A/[A-Za-z0-9][A-Za-z0-9_.-]*\z' -or
                $item.OneOff -notmatch '\A(true|false)\z') { throw 'Invalid Compose container reference.' }
            if ($item.OneOff -ieq 'false' -and (!$byService.ContainsKey($item.Service) -or
                [StringComparer]::Ordinal.Compare($item.Name, $byService[$item.Service].Name) -lt 0)) {
                $byService[$item.Service] = $item
            }
        }
        $lines = $config.TrimEnd([char]13, [char]10) -split '\r?\n'
        $selected = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        $services = $false
        foreach ($row in $lines) {
            if ($row -ceq '  "services": {') { $services = $true }
            if ($row -cmatch '^  }[,]?$') { $services = $false }
            if ($services -and $row -cmatch '^    "([A-Za-z0-9_.-]+)": \{$') {
                $null = $selected.Add($Matches[1])
            }
        }
        $output = [Collections.Generic.List[string]]::new()
        $services = $false
        $section = ''
        for ($i = 0; $i -lt $lines.Length; $i++) {
            $row = $lines[$i]
            if ($row -ceq '  "services": {') { $services = $true }
            if ($row -cmatch '^  }[,]?$') { $services = $false }
            if ($services) {
                if ($row -ceq '      "depends_on": {') { $section = 'depends' }
                elseif ($row -ceq '      "volumes_from": [') { $section = 'volumes' }
                elseif ($row -cmatch '^      [}\]][,]?$') {
                    if ($section -eq 'depends') {
                        $output[$output.Count - 1] = $output[$output.Count - 1] -replace ',$', ''
                    }
                    $section = ''
                }
                elseif ($section -eq 'depends' -and $row -cmatch '^        "([A-Za-z0-9_.-]+)": \{$') {
                    if (!$selected.Contains($Matches[1])) {
                        do { $i++ } while ($i -lt $lines.Length -and $lines[$i] -cnotmatch '^        }[,]?$')
                        if ($i -ge $lines.Length) { throw 'Invalid canonical Compose model.' }
                        continue
                    }
                }
                elseif ($section -eq 'volumes' -and $row -cmatch '^        "([A-Za-z0-9_.:/-]+)"[,]?$') {
                    $reference = $Matches[1].Split(':')
                    $key = $reference[0]
                    if ($key -ceq 'container' -and $reference.Length -gt 1 -and $reference[1].Length -gt 0) {
                        $row = $row -creplace '"[^"]+"', ('"' + $reference[1] + '"')
                    }
                    elseif ($selected.Contains($key) -and $byService.ContainsKey($key)) {
                        $row = $row -creplace '"[^"]+"', ('"' + $byService[$key].Id + '"')
                    }
                }
                elseif ($row -cmatch '^      "(network_mode|ipc|pid)": "service:([A-Za-z0-9_.-]+)"[,]?$') {
                    $key = $Matches[2]
                    if ($selected.Contains($key) -and $byService.ContainsKey($key)) {
                        $row = $row -creplace '"service:[^"]+"', ('"container:' + $byService[$key].Id + '"')
                    }
                }
            }
            if ($row -cmatch '^ *"([^"\\]|\\.)*":') {
                $prefix = $Matches[0]
                $row = $prefix.Replace('$$', '$') + $row.Substring($prefix.Length)
            }
            $output.Add($row)
        }
        $hashConfig = $output -join "`n"
        """;

    private static ReconcilePlan<ApplyState> Decide(StackOptions options, CommandResult result, bool triggerChanged)
    {
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"Docker Compose probe failed (exit code {result.ExitCode}).");

        var snapshot = ParseSnapshot(result.StandardOutput);
        if (options.ProjectName is not null && options.ProjectName != snapshot.ProjectName)
            throw InvalidSnapshot();

        var containers = snapshot.Containers.Where(container => !container.OneOff).ToArray();
        var active = containers.Where(container => snapshot.Services.ContainsKey(container.Service)).ToArray();
        var orphans = containers.Count(container => !snapshot.DeclaredServices.Contains(container.Service));
        var forceRecreate = false;
        bool changed;
        string summary;
        switch (options.State)
        {
            case ComposeStackState.Running:
                var wrongCount = snapshot.Services.Any(pair =>
                    active.Count(container => container.Service == pair.Key) != pair.Value.Replicas);
                var wrongConfig = active.Any(container => container.ConfigHash != snapshot.Services[container.Service].Hash);
                var wrongState = active.Any(container =>
                    !(container.State == "exited" && container.ExitCode == 0 &&
                        snapshot.Services[container.Service].CompletesSuccessfully) &&
                    (container.State != "running" || container.Health == "unhealthy" ||
                        (options.Wait && container.Health == "starting")));
                var recreateForTrigger = triggerChanged && snapshot.Services.Values.Any(service => service.Replicas > 0);
                forceRecreate = recreateForTrigger || active.Any(container =>
                    (container.State == "running" && container.Health == "unhealthy") ||
                    container.State is "dead" or "paused" or "removing");
                var reasons = new List<string>();
                if (wrongCount) reasons.Add("missing containers or replica count mismatch");
                if (wrongState) reasons.Add("stopped or unhealthy containers or pending health checks");
                if (wrongConfig) reasons.Add("configuration drift");
                if (recreateForTrigger) reasons.Add("changed recreation trigger");
                if (options.RemoveOrphans && orphans > 0) reasons.Add("orphan containers");
                changed = reasons.Count > 0;
                summary = changed ? $"Reconcile Compose stack: {string.Join("; ", reasons)}."
                    : "Compose stack is running.";
                break;
            case ComposeStackState.Stopped:
                changed = active.Any(container => container.State is not ("created" or "exited" or "dead"));
                summary = changed ? "Stop active Compose service containers." : "Compose stack is stopped.";
                break;
            case ComposeStackState.Absent:
                changed = active.Length > 0 || (options.RemoveOrphans && orphans > 0) ||
                    snapshot.StandaloneNetworks || (options.RemoveVolumes && snapshot.StandaloneVolumes);
                summary = changed ? "Remove Compose stack." : "Compose stack has no matching containers or resources to remove.";
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(options));
        }

        return new ReconcilePlan<ApplyState>(changed, new ApplyState(snapshot.Os, forceRecreate), summary);
    }

    private static ShellCommand Apply(StackOptions options, ApplyState decision)
    {
        var arguments = new List<string>();
        switch (options.State)
        {
            case ComposeStackState.Running:
                arguments.AddRange(["up", "-d", "--pull", options.Pull.ToString().ToLowerInvariant()]);
                if (decision.ForceRecreate)
                    arguments.Add("--force-recreate");
                arguments.Add(options.RemoveOrphans ? "--remove-orphans" : "--remove-orphans=false");
                if (options.Wait)
                    arguments.Add("--wait");
                if (options.WaitTimeout is { } timeout)
                    arguments.AddRange(["--wait-timeout", ((int)timeout.TotalSeconds).ToString(CultureInfo.InvariantCulture)]);
                break;
            case ComposeStackState.Stopped:
                arguments.Add("stop");
                break;
            case ComposeStackState.Absent:
                arguments.Add("down");
                arguments.Add(options.RemoveOrphans ? "--remove-orphans" : "--remove-orphans=false");
                if (options.RemoveVolumes)
                    arguments.Add("--volumes");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(options));
        }

        var command = ComposeCommand(options, decision.Os, arguments);
        if (options.State == ComposeStackState.Absent)
        {
            command = decision.Os == TargetOs.Linux
                ? command + " >/dev/null || exit \"$?\""
                : "$null = " + command;
            command += "\n" + ProbeBody(options, decision.Os);
        }
        else if (decision.Os == TargetOs.Linux)
            command += " || exit \"$?\"";
        // In addition to the wait period, allow time for pulls, builds and container startup.
        var transportTimeout = TimeSpan.FromMinutes(30) + (options.WaitTimeout ?? TimeSpan.Zero);
        return Script(options, decision.Os, command, transportTimeout);
    }

    private static ChangeResult VerifyAbsent(StackOptions options, CommandResult result)
    {
        if (Decide(options, result, triggerChanged: false).Changed)
            throw new InvalidOperationException("Docker Compose down did not remove all matching containers or resources. A resource may still be in use.");
        return new ChangeResult(true);
    }

    private static string ComposeCommand(StackOptions options, TargetOs os, IEnumerable<string> arguments)
    {
        var values = new List<string> { "compose" };
        foreach (var file in options.Files)
            values.AddRange(["-f", file]);
        if (options.ProjectName is not null)
            values.AddRange(["--project-name", options.ProjectName]);
        if (options.EnvFile is not null)
            values.AddRange(["--env-file", options.EnvFile]);
        foreach (var profile in options.Profiles)
            values.AddRange(["--profile", profile]);
        values.AddRange(arguments);

        return os == TargetOs.Linux
            ? "docker compose " + string.Join(" ", values.Skip(1).Select(PosixLiteral))
            : "Invoke-Docker @(" + string.Join(", ", values.Select(PowerShellLiteral)) + ")";
    }

    private static ShellCommand Script(StackOptions options, TargetOs os, string body, TimeSpan? timeout = null)
    {
        var environment = options.RemoveOrphans
            ? new Dictionary<string, string> { ["COMPOSE_IGNORE_ORPHANS"] = "false" }
            : null;
        if (os == TargetOs.Linux)
        {
            var directory = options.WorkingDirectory is null
                ? ""
                : $"CDPATH= cd -- {PosixLiteral(options.WorkingDirectory)} >/dev/null || exit \"$?\"\n";
            return new ShellCommand(directory + body, environment, timeout) { PreserveShellState = false };
        }

        // The legacy Windows PowerShell native binder drops embedded quotes. Pass an explicitly
        // encoded Windows command line to ProcessStartInfo, which works on both Windows PowerShell
        // and PowerShell 7. Capture streams concurrently and check each invocation's exit status.
        var script = new StringBuilder("""
            & {
                $ErrorActionPreference = 'Stop'
                $ProgressPreference = 'SilentlyContinue'
                $docker = (Get-Command docker.exe -CommandType Application -ErrorAction Stop).Source
                function Invoke-Docker([string[]]$dockerArguments, [string]$standardInput) {
                    $info = New-Object System.Diagnostics.ProcessStartInfo
                    $info.FileName = $docker
                    $info.UseShellExecute = $false
                    $info.RedirectStandardOutput = $true
                    $info.RedirectStandardError = $true
                    $info.RedirectStandardInput = $PSBoundParameters.ContainsKey('standardInput')
                    $info.StandardOutputEncoding = [Text.Encoding]::UTF8
                    $info.StandardErrorEncoding = [Text.Encoding]::UTF8
                    $info.WorkingDirectory = (Get-Location).ProviderPath
                    $encoded = foreach ($argument in $dockerArguments) {
                        '"' + ($argument -replace '(\\*)"', '$1$1\"' -replace '(\\+)$', '$1$1') + '"'
                    }
                    $info.Arguments = $encoded -join ' '
                    $process = [Diagnostics.Process]::Start($info)
                    try {
                        $out = $process.StandardOutput.ReadToEndAsync()
                        $err = $process.StandardError.ReadToEndAsync()
                        $inputFailed = $false
                        if ($info.RedirectStandardInput) {
                            # Write UTF-8 bytes directly, without a BOM or a dependency on the
                            # StandardInputEncoding property (not available in Windows PowerShell).
                            $stdin = $process.StandardInput.BaseStream
                            try {
                                $bytes = [Text.Encoding]::UTF8.GetBytes($standardInput)
                                $null = $stdin.WriteAsync($bytes, 0, $bytes.Length).GetAwaiter().GetResult()
                            } catch {
                                $inputFailed = $true
                            } finally {
                                $stdin.Dispose()
                            }
                        }
                        $process.WaitForExit()
                        $stdout = $out.GetAwaiter().GetResult()
                        $stderr = $err.GetAwaiter().GetResult()
                        if ($stderr.Length -gt 0) { [Console]::Error.Write($stderr) }
                        if ($process.ExitCode -ne 0) { throw "Docker command failed (exit code $($process.ExitCode))." }
                        if ($inputFailed) { throw 'Failed to send Docker command input.' }
                        $stdout
                    } finally {
                        $process.Dispose()
                    }
                }
            """).Append('\n');
        if (options.WorkingDirectory is not null)
            script.Append("    Push-Location -LiteralPath ").Append(PowerShellLiteral(options.WorkingDirectory))
                .Append("\n    try {\n");
        script.Append(body).Append('\n');
        if (options.WorkingDirectory is not null)
            script.Append("    } finally { Pop-Location }\n");
        script.Append("    $global:LASTEXITCODE = 0\n}\n");
        return new ShellCommand(script.ToString(), environment, timeout) { PreserveShellState = false };
    }

    private static string PosixLiteral(string value) => "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";

    private static string PowerShellLiteral(string value)
    {
        var literal = new StringBuilder(value.Length + 2).Append('\'');
        foreach (var character in value)
        {
            if (character is '\'' or '\u2018' or '\u2019' or '\u201a' or '\u201b')
                literal.Append(character);
            literal.Append(character);
        }
        return literal.Append('\'').ToString();
    }

    private static Snapshot ParseSnapshot(string output)
    {
        try
        {
            var rows = output.TrimEnd('\r', '\n').Split('\n').Select(row => row.TrimEnd('\r')).ToArray();
            var os = rows[0] switch
            {
                LinuxMarker => TargetOs.Linux,
                WindowsMarker => TargetOs.Windows,
                _ => throw InvalidSnapshot()
            };
            if (rows.Length < 6 || rows[1] != ConfigMarker)
                throw InvalidSnapshot();
            var hashIndex = Array.IndexOf(rows, HashMarker, 2);
            var declaredIndex = Array.IndexOf(rows, DeclaredMarker, 2);
            // A declared service can itself be named after the section marker. Container rows
            // are JSON objects, so the final occurrence always identifies the containers section.
            var containerIndex = Array.LastIndexOf(rows, ContainerMarker);
            var networkIndex = Array.LastIndexOf(rows, NetworkMarker);
            var volumeIndex = Array.LastIndexOf(rows, VolumeMarker);
            if (hashIndex < 3 || declaredIndex <= hashIndex || containerIndex <= declaredIndex ||
                networkIndex <= containerIndex || volumeIndex <= networkIndex)
                throw InvalidSnapshot();

            using var config = JsonDocument.Parse(string.Join("\n", rows[2..hashIndex]));
            var projectName = ReadString(config.RootElement, "name");
            if (!IsProjectName(projectName))
                throw InvalidSnapshot();
            var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var row in rows[(hashIndex + 1)..declaredIndex])
            {
                var fields = row.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length != 2 || !IsServiceName(fields[0]) || !IsHash(fields[1]) ||
                    !hashes.TryAdd(fields[0], fields[1]))
                    throw InvalidSnapshot();
            }

            var declaredServices = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows[(declaredIndex + 1)..containerIndex])
                if (!IsServiceName(row) || !declaredServices.Add(row))
                    throw InvalidSnapshot();

            var services = new Dictionary<string, Service>(StringComparer.Ordinal);
            foreach (var service in config.RootElement.GetProperty("services").EnumerateObject())
            {
                if (!declaredServices.Contains(service.Name) || service.Value.ValueKind != JsonValueKind.Object ||
                    !hashes.Remove(service.Name, out var hash))
                    throw InvalidSnapshot();
                var scale = ReadOptionalInt(service.Value, "scale");
                int? replicas = service.Value.TryGetProperty("deploy", out var deploy) &&
                    deploy.ValueKind != JsonValueKind.Null ? ReadOptionalInt(deploy, "replicas") : null;
                if (scale < 0 || replicas < 0 || (scale.HasValue && replicas.HasValue && scale != replicas) ||
                    !services.TryAdd(service.Name, new Service(replicas ?? scale ?? 1, hash, CompletesSuccessfully: false)))
                    throw InvalidSnapshot();
            }
            if (hashes.Count > 0)
                throw InvalidSnapshot();

            foreach (var service in config.RootElement.GetProperty("services").EnumerateObject())
            {
                if (!service.Value.TryGetProperty("depends_on", out var dependencies) ||
                    dependencies.ValueKind == JsonValueKind.Null)
                    continue;
                foreach (var dependency in dependencies.EnumerateObject())
                    if (ReadString(dependency.Value, "condition") == "service_completed_successfully" &&
                        services.TryGetValue(dependency.Name, out var selectedDependency))
                        services[dependency.Name] = selectedDependency with { CompletesSuccessfully = true };
            }

            var containers = new List<Container>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var attachedNetworks = new HashSet<string>(StringComparer.Ordinal);
            var attachedVolumes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows[(containerIndex + 1)..networkIndex])
            {
                using var document = JsonDocument.Parse(row);
                var item = document.RootElement;
                var id = ReadString(item, "Id");
                var service = ReadString(item, "Service");
                var hash = ReadString(item, "ConfigHash");
                var oneOffLabel = ReadString(item, "OneOff");
                var state = ReadString(item, "State");
                var exitCode = item.GetProperty("ExitCode").GetInt64();
                var health = ReadString(item, "Health");
                if (!IsContainerId(id) || !ids.Add(id) || !IsServiceName(service) ||
                    (hash.Length > 0 && !IsHash(hash)) || !bool.TryParse(oneOffLabel, out var oneOff) ||
                    state is not ("created" or "running" or "paused" or "restarting" or "removing" or "exited" or "dead") ||
                    health is not ("" or "none" or "starting" or "healthy" or "unhealthy"))
                    throw InvalidSnapshot();
                containers.Add(new Container(service, hash, oneOff, state, exitCode, health));
                ReadResourceNames(item, "Networks", attachedNetworks);
                ReadResourceNames(item, "Volumes", attachedVolumes);
            }
            var standaloneNetworks = HasStandaloneResource(config.RootElement, "networks", projectName,
                rows[(networkIndex + 1)..volumeIndex], attachedNetworks);
            var standaloneVolumes = HasStandaloneResource(config.RootElement, "volumes", projectName,
                rows[(volumeIndex + 1)..], attachedVolumes);
            return new Snapshot(os, projectName, services, declaredServices, containers,
                standaloneNetworks, standaloneVolumes);
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or FormatException or
            OverflowException or InvalidOperationException)
        {
            throw InvalidSnapshot();
        }
    }

    private static void ReadResourceNames(JsonElement container, string property, HashSet<string> names)
    {
        foreach (var item in container.GetProperty(property).EnumerateArray())
        {
            var name = item.GetString();
            if (string.IsNullOrEmpty(name))
                throw InvalidSnapshot();
            names.Add(name);
        }
    }

    private static bool HasStandaloneResource(JsonElement config, string property, string projectName,
        string[] rows, HashSet<string> attached)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        if (config.TryGetProperty(property, out var resources))
        {
            foreach (var resource in resources.EnumerateObject())
            {
                if (resource.Value.TryGetProperty("external", out var external) && external.GetBoolean())
                    continue;
                if (!names.TryAdd(resource.Name, ReadString(resource.Value, "name")))
                    throw InvalidSnapshot();
            }
        }
        var found = false;
        foreach (var row in rows)
        {
            using var document = JsonDocument.Parse(row);
            var item = document.RootElement;
            var name = ReadString(item, "Name");
            var project = ReadString(item, "Project");
            var key = ReadString(item, "Key");
            // Compose labels alone are not sufficient: require the canonical resource name and
            // declaration key, and leave resources attached to remaining containers alone.
            if (project == projectName && names.TryGetValue(key, out var expectedName) &&
                name == expectedName && !attached.Contains(name))
                found = true;
        }
        return found;
    }

    private static string ReadString(JsonElement element, string property) =>
        element.GetProperty(property).GetString() ?? throw InvalidSnapshot();

    private static int? ReadOptionalInt(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind != JsonValueKind.Null
            ? value.GetInt32() : null;

    private static InvalidOperationException InvalidSnapshot() =>
        new("Docker Compose probe returned an invalid snapshot.");

    private sealed record StackOptions(string[] Files, string? WorkingDirectory, string? ProjectName,
        string? EnvFile, string[] Profiles, ComposeStackState State, ComposePullPolicy Pull,
        bool RemoveOrphans, bool Wait, TimeSpan? WaitTimeout, bool RemoveVolumes);
    private sealed record ApplyState(TargetOs Os, bool ForceRecreate);
    private sealed record Service(int Replicas, string Hash, bool CompletesSuccessfully);
    private sealed record Container(string Service, string ConfigHash, bool OneOff, string State, long ExitCode, string Health);
    private sealed record Snapshot(TargetOs Os, string ProjectName, Dictionary<string, Service> Services,
        HashSet<string> DeclaredServices, List<Container> Containers, bool StandaloneNetworks, bool StandaloneVolumes);
}
