using System.Text.Json;
using Gantry.Core.Ir;
using Gantry.Core.Platform;

namespace Gantry.Transport.Shared;

internal static class LinuxOsCommands
{
    public static ShellCommand ReadServiceState(SystemdServiceSpec service)
    {
        ArgumentNullException.ThrowIfNull(service);
        return new ShellCommand($$"""
            (
            status=0
            state=$(systemctl show --property=LoadState --property=ActiveState -- {{QuoteName(service.Name)}}) || status=$?
            case "$state" in
                *'LoadState=not-found'*) printf '%s\n' '{"state":"Missing"}' ;;
                *)
                    if [ "$status" -ne 0 ]; then exit "$status"; fi
                    case "$state" in
                        *'ActiveState=active'*) printf '%s\n' '{"state":"Running"}' ;;
                        *'ActiveState=inactive'*|*'ActiveState=failed'*) printf '%s\n' '{"state":"Stopped"}' ;;
                        *) printf '%s\n' '{"state":"Unknown"}' ;;
                    esac ;;
            esac
            )
            """);
    }

    public static ShellCommand ChangeService(SystemdServiceSpec service, ServiceAction action)
    {
        ArgumentNullException.ThrowIfNull(service);
        var verb = action switch
        {
            ServiceAction.Start => "start",
            ServiceAction.Stop => "stop",
            ServiceAction.Restart => "restart",
            ServiceAction.Reload => "reload",
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        return new ShellCommand($"systemctl {verb} -- {QuoteName(service.Name)}");
    }

    public static ShellCommand CheckServiceSettings(SystemdServiceSpec service)
    {
        var unit = QuoteName(service.Name);
        return new ShellCommand($$"""
            (
                settings=$(systemctl show --property=UnitFileState --property=User --property=WorkingDirectory -- {{unit}}) || exit $?
                {{Check("User", service.User, 0)}}
                {{Check("WorkingDirectory", service.WorkingDirectory, 0)}}
                {{Check("UnitFileState", service.Enabled is { } enabled ? enabled ? "enabled" : "disabled" : null, 2)}}
                printf '%s\n' 1
            )
            """);

        static string Check(string property, string? value, int drift) => value is null ? "" :
            $"if ! printf '%s\n' \"$settings\" | grep -Fxq -- {ShellProtocol.QuoteSh(property + "=" + value)}; then printf '{drift}\n'; exit 0; fi";
    }

    public static ShellCommand SetServiceSettings(SystemdServiceSpec service)
    {
        var unitName = service.Name.EndsWith(".service", StringComparison.Ordinal) ? service.Name : service.Name + ".service";
        if (unitName.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('_' or '.' or '-' or '@')))
            throw new ArgumentException("Invalid systemd service name.", nameof(service));

        var config = "[Service]\n";
        if (service.User is { } user)
            config += "User=" + UnitValue(user) + "\n";
        if (service.WorkingDirectory is { } directory)
            config += "WorkingDirectory=" + UnitValue(directory) + "\n";
        var directoryPath = "/etc/systemd/system/" + unitName + ".d";
        var writeConfig = service.User is null && service.WorkingDirectory is null ? "" : $$"""
            dir={{ShellProtocol.QuoteSh(directoryPath)}}
            mkdir -p -- "$dir" || exit $?
            stage=$(mktemp -- "$dir/.gantry.XXXXXXXXXX") || exit $?
            trap 'rm -f -- "$stage"' EXIT
            printf '%s' {{ShellProtocol.QuoteSh(config)}} > "$stage" &&
                chmod 0644 -- "$stage" &&
                mv -fT -- "$stage" "$dir/50-gantry.conf" &&
                systemctl daemon-reload || exit $?
            """;
        var setEnabled = service.Enabled is { } enabled
            ? $"systemctl {(enabled ? "enable" : "disable")} -- {QuoteName(service.Name)} || exit $?" : "";
        return new ShellCommand($"(\n{writeConfig}\n{setEnabled}\nexit 0\n)");

        static string UnitValue(string value)
        {
            if (value.Any(char.IsControl) || value.Contains('\\'))
                throw new ArgumentException("Invalid systemd service setting.");
            return value.Replace("%", "%%", StringComparison.Ordinal);
        }
    }

    public static ServiceState ParseServiceState(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("state").GetString() switch
        {
            "Missing" => ServiceState.Missing,
            "Stopped" => ServiceState.Stopped,
            "Running" => ServiceState.Running,
            _ => ServiceState.Unknown
        };
    }

    private static string QuoteName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Contains('\0') || name.AsSpan().ContainsAny('*', '?', '['))
            throw new ArgumentException("A systemd unit name must name one unit.", nameof(name));

        return ShellProtocol.QuoteSh(name);
    }
}
