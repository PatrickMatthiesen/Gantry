using System.Globalization;
using System.Xml;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using static Gantry.Modules.Windows.WindowsResourceScript;

namespace Gantry.Modules.Windows;

/// <summary>A supported Task Scheduler trigger type.</summary>
public enum WindowsScheduledTaskTriggerKind
{
    Daily,
    AtStartup,
    Once
}

/// <summary>A trigger for a Windows scheduled task.</summary>
/// <param name="Kind">The trigger type.</param>
/// <param name="StartBoundary">The target's local wall-clock time for Daily and Once, with second precision.</param>
/// <param name="RepetitionInterval">An optional interval between invocations after a Daily or Once trigger fires. Repetition has no fixed end time.</param>
public sealed record WindowsScheduledTaskTrigger(WindowsScheduledTaskTriggerKind Kind, DateTime? StartBoundary = null,
    TimeSpan? RepetitionInterval = null);

/// <summary>Desired state of a single-action Windows scheduled task.</summary>
/// <remarks>Principals are SYSTEM, LOCAL SERVICE, or NETWORK SERVICE, optionally qualified with NT AUTHORITY.
/// Tasks run with HighestAvailable and service-account logon.</remarks>
public sealed record WindowsScheduledTask(string TaskName)
{
    public string TaskPath { get; init; } = @"\";
    public WindowsResourceState State { get; init; } = WindowsResourceState.Present;
    public string? Executable { get; init; }
    public string? Arguments { get; init; }
    public string? WorkingDirectory { get; init; }
    public string Principal { get; init; } = "SYSTEM";
    public WindowsScheduledTaskTrigger? Trigger { get; init; }

    /// <summary>The task execution limit. Zero permits unlimited execution time.</summary>
    public TimeSpan ExecutionTimeLimit { get; init; } = TimeSpan.FromDays(3);
}

public static class WindowsScheduledTaskExtensions
{
    /// <summary>Registers or removes a task in an existing Task Scheduler folder.</summary>
    /// <remarks>Requires sufficient rights to manage the task. Replaces the task definition when managed settings drift.</remarks>
    public static ValueRef<ChangeResult> EnsureScheduledTask(this StepBuilder s, WindowsScheduledTask task, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(task);
        ValidateState(task.State);
        ValidateSegment(task.TaskName);
        ArgumentException.ThrowIfNullOrWhiteSpace(task.TaskPath);
        if (task.TaskPath != @"\")
        {
            if (!task.TaskPath.StartsWith('\\') || !task.TaskPath.EndsWith('\\'))
                throw new ArgumentException("TaskPath must start and end with a backslash.", nameof(task));
            foreach (var segment in task.TaskPath[1..^1].Split('\\'))
                ValidateSegment(segment);
        }

        var folder = task.TaskPath == @"\" ? task.TaskPath : task.TaskPath[..^1];
        var setup = $$"""
            $service = New-Object -ComObject 'Schedule.Service'
            $service.Connect()
            $name = {{Literal(task.TaskName)}}
            $folder = $null
            try { $folder = $service.GetFolder({{Literal(folder)}}) }
            catch {
                if ($_.Exception.GetBaseException().HResult -notin @(-2147024894, -2147024893)) { throw }
            }
            function Get-Task {
                if ($null -eq $folder) { return }
                try { $folder.GetTask($name) }
                catch {
                    if ($_.Exception.GetBaseException().HResult -ne -2147024894) { throw }
                }
            }
            """;
        var label = name ?? $"Ensure scheduled task {task.TaskPath}{task.TaskName} {task.State}";
        var details = new Dictionary<string, string>
        {
            ["taskName"] = task.TaskName,
            ["taskPath"] = task.TaskPath,
            ["state"] = task.State.ToString().ToLowerInvariant()
        };
        if (task.State == WindowsResourceState.Absent)
        {
            if (task.Executable is not null || task.Arguments is not null || task.WorkingDirectory is not null ||
                task.Trigger is not null || task.Principal != "SYSTEM" || task.ExecutionTimeLimit != TimeSpan.FromDays(3))
                throw new ArgumentException("Task definition settings require Present state.", nameof(task));

            return WindowsResourceScript.Reconcile(s, "win-scheduled-task", label, details,
                setup + "\nfunction Test-State { return ($null -eq (Get-Task)) }",
                "try { $folder.DeleteTask($name, 0) } catch { if ($null -ne (Get-Task)) { throw } }",
                probeScope: WindowsResourceScript.LiveStateProbe);
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(task.Executable);
        ValidateText(task.Executable);
        ValidateText(task.Arguments ?? "");
        ValidateText(task.WorkingDirectory ?? "");
        ArgumentNullException.ThrowIfNull(task.Principal);
        var sid = task.Principal.ToUpperInvariant() switch
        {
            "SYSTEM" or @"NT AUTHORITY\SYSTEM" => "S-1-5-18",
            "LOCAL SERVICE" or @"NT AUTHORITY\LOCAL SERVICE" => "S-1-5-19",
            "NETWORK SERVICE" or @"NT AUTHORITY\NETWORK SERVICE" => "S-1-5-20",
            _ => throw new ArgumentException("Expected a built-in Task Scheduler service account.", nameof(task))
        };
        var trigger = task.Trigger ?? throw new ArgumentException("A trigger is required for Present state.", nameof(task));
        var type = trigger.Kind switch
        {
            WindowsScheduledTaskTriggerKind.Daily => 2,
            WindowsScheduledTaskTriggerKind.AtStartup => 8,
            WindowsScheduledTaskTriggerKind.Once => 1,
            _ => throw new ArgumentOutOfRangeException(nameof(task), "Unknown task trigger type.")
        };
        if (trigger.Kind == WindowsScheduledTaskTriggerKind.AtStartup
            ? trigger.StartBoundary is not null || trigger.RepetitionInterval is not null
            : trigger.StartBoundary is not { Kind: DateTimeKind.Unspecified } boundary ||
                boundary.Ticks % TimeSpan.TicksPerSecond != 0)
            throw new ArgumentException("Daily and Once require an unspecified local start time at second precision. AtStartup takes no start or repetition.", nameof(task));
        if (trigger.RepetitionInterval is { } interval &&
            (interval < TimeSpan.FromMinutes(1) || interval > TimeSpan.FromDays(31) || interval.Ticks % TimeSpan.TicksPerMinute != 0))
            throw new ArgumentException("Task repetition must be between one minute and 31 days, in whole minutes.", nameof(task));
        if (task.ExecutionTimeLimit < TimeSpan.Zero || task.ExecutionTimeLimit > TimeSpan.FromDays(365) ||
            task.ExecutionTimeLimit.Ticks % TimeSpan.TicksPerSecond != 0)
            throw new ArgumentOutOfRangeException(nameof(task), "Task execution time limit must be zero through 365 days, in whole seconds.");

        setup += "\n" + $$"""
            if ($null -eq $folder) { throw 'Task Scheduler folder does not exist.' }
            $sid = '{{sid}}'
            $account = [Security.Principal.SecurityIdentifier]::new($sid).Translate([Security.Principal.NTAccount]).Value
            $executable = {{Literal(task.Executable)}}
            $arguments = {{Literal(task.Arguments ?? "")}}
            $directory = {{Literal(task.WorkingDirectory ?? "")}}
            $boundary = '{{trigger.StartBoundary?.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)}}'
            $interval = '{{(trigger.RepetitionInterval is { } repeat ? XmlConvert.ToString(repeat) : "")}}'
            $limit = '{{XmlConvert.ToString(task.ExecutionTimeLimit)}}'
            function Test-Duration($actual, $desired) {
                if (-not $actual -or -not $desired) { return (-not $actual -and -not $desired) }
                return ([Xml.XmlConvert]::ToTimeSpan($actual) -eq [Xml.XmlConvert]::ToTimeSpan($desired))
            }
            function Test-State {
                $registered = Get-Task
                if ($null -eq $registered -or -not $registered.Enabled) { return $false }
                $definition = $registered.Definition
                if ($definition.Actions.Count -ne 1 -or $definition.Triggers.Count -ne 1) { return $false }
                $principal = $definition.Principal
                if ($principal.LogonType -ne 5 -or $principal.RunLevel -ne 1 -or -not $principal.UserId) { return $false }
                if ($principal.UserId -ne $sid -and $principal.UserId -ne $account) {
                    $identity = [Security.Principal.NTAccount]::new($principal.UserId)
                    try { $actualSid = $identity.Translate([Security.Principal.SecurityIdentifier]).Value }
                    catch [Security.Principal.IdentityNotMappedException] { return $false }
                    if ($actualSid -ne $sid) { return $false }
                }
                $action = $definition.Actions.Item(1)
                if ($action.Type -ne 0 -or $action.Path -ine $executable -or
                    -not [string]::Equals([string]$action.Arguments, $arguments, [StringComparison]::Ordinal) -or
                    [string]$action.WorkingDirectory -ine $directory) { return $false }
                $trigger = $definition.Triggers.Item(1)
                if ($trigger.Type -ne {{type}} -or -not $trigger.Enabled -or $trigger.EndBoundary -or
                    [string]$trigger.StartBoundary -cne $boundary -or $trigger.Repetition.Duration -or
                    -not (Test-Duration $trigger.Repetition.Interval $interval)) { return $false }
                if ($trigger.Type -eq 2 -and $trigger.DaysInterval -ne 1) { return $false }
                if ($trigger.Type -in @(1, 2) -and $trigger.RandomDelay -and
                    -not (Test-Duration $trigger.RandomDelay 'PT0S')) { return $false }
                if ($trigger.Type -eq 8 -and $trigger.Delay -and
                    -not (Test-Duration $trigger.Delay 'PT0S')) { return $false }
                return (Test-Duration $definition.Settings.ExecutionTimeLimit $limit)
            }
            """;
        details["principal"] = task.Principal;
        details["trigger"] = trigger.Kind.ToString();
        return WindowsResourceScript.Reconcile(s, "win-scheduled-task", label, details, setup, $$"""
            $definition = $service.NewTask(0)
            $definition.Principal.UserId = $account
            $definition.Principal.LogonType = 5
            $definition.Principal.RunLevel = 1
            $definition.Settings.ExecutionTimeLimit = $limit
            $action = $definition.Actions.Create(0)
            $action.Path = $executable
            $action.Arguments = $arguments
            $action.WorkingDirectory = $directory
            $trigger = $definition.Triggers.Create({{type}})
            if ($boundary) { $trigger.StartBoundary = $boundary }
            if ($trigger.Type -eq 2) { $trigger.DaysInterval = 1 }
            if ($interval) { $trigger.Repetition.Interval = $interval }
            [void]$folder.RegisterTaskDefinition($name, $definition, 6, $account, $null, 5, $null)
            """, probeScope: WindowsResourceScript.LiveStateProbe);
    }

    private static void ValidateSegment(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        ValidateText(value);
        if (value != value.Trim() || value.EndsWith('.') || value.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) >= 0)
            throw new ArgumentException("Expected one exact Task Scheduler name or folder segment.", nameof(value));
    }

    private static void ValidateText(string value)
    {
        if (value.Any(char.IsControl) || value.Contains('%') || value.Contains("$(", StringComparison.Ordinal))
            throw new ArgumentException("Task Scheduler fields cannot contain control characters or substitutions.", nameof(value));
    }
}
