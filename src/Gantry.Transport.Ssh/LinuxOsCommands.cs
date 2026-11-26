using System.Text.Json;
using Gantry.Core.Ir;
using Gantry.Core.Platform;

namespace Gantry.Transport.Ssh;

public static class LinuxOsCommands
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
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        return new ShellCommand($"systemctl {verb} -- {QuoteName(service.Name)}");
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
