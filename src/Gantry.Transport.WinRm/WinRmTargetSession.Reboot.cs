using System.Globalization;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;

namespace Gantry.Transport.WinRm;

internal sealed partial class WinRmTargetSession
{
    private static readonly ShellCommand BootIdentityCommand = new("""
        $machine = Get-ItemPropertyValue -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Cryptography' -Name MachineGuid -ErrorAction Stop
        $boot = (Get-CimInstance -ClassName Win32_OperatingSystem -ErrorAction Stop).LastBootUpTime
        if ($null -eq $boot) { throw 'Missing LastBootUpTime.' }
        $machine + '|' + $boot.ToUniversalTime().Ticks.ToString([Globalization.CultureInfo]::InvariantCulture)
        """, Timeout: TimeSpan.FromSeconds(30));

    public async ValueTask<ITargetSession> RebootAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (_isChild)
            throw new InvalidOperationException("Reboot requires a root WinRM session.");
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
            throw new ArgumentOutOfRangeException(nameof(timeout));

        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var token = deadline.Token;
        var phase = "checking for active child sessions";
        try
        {
            BootIdentity before;
            await _lifetime.WaitAsync(token).ConfigureAwait(false);
            try
            {
                ThrowIfDisposed();
                if (_children.Values.Any(child => !Volatile.Read(ref child._disposed)))
                    throw new InvalidOperationException("Reboot requires a root WinRM session without active child sessions.");

                phase = "reading the initial boot identity";
                before = ParseBootIdentity(await _shell.ExecuteAsync(BootIdentityCommand, token).ConfigureAwait(false));
                phase = "sending the reboot command";

                CommandResult? dispatch = null;
                try
                {
                    // Dispatch once. A lost connection does not prove the command failed.
                    dispatch = await _shell.ExecuteAsync(new ShellCommand("Restart-Computer -Force -ErrorAction Stop",
                        Timeout: TimeSpan.FromSeconds(30)), token).ConfigureAwait(false);
                }
                catch (Exception error) when (!token.IsCancellationRequested && IsTransientReconnectFailure(error))
                {
                    // A new boot identity is required to confirm the reboot.
                }
                finally
                {
                    if (dispatch is null || dispatch.ExitCode == 0)
                    {
                        _disposed = true;
                        await CloseChannelsAsync().ConfigureAwait(false);
                    }
                }
                if (dispatch is { ExitCode: not 0 })
                    throw new InvalidOperationException($"The reboot command failed with exit code {dispatch.ExitCode}.");
            }
            finally { _lifetime.Release(); }

            phase = "reconnecting and verifying the machine identity, new boot identity and required elevation";
            var delay = TimeSpan.FromMilliseconds(250);
            while (true)
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
                ITargetSession? candidate = null;
                try
                {
                    candidate = await _reopen(token).ConfigureAwait(false);
                    var after = ParseBootIdentity(await candidate.ExecuteAsync(BootIdentityCommand, token).ConfigureAwait(false));
                    if (before.MachineId != after.MachineId)
                        throw new InvalidOperationException("The WinRM endpoint reported a different machine identity after reboot.");
                    if (before.BootTicks == after.BootTicks)
                        throw new BootIdentityException();
                    if (Target.Elevate && !await candidate.CheckElevationAsync(token).ConfigureAwait(false))
                        throw new UnauthorizedAccessException("Could not verify required elevation after the WinRM target rebooted.");

                    token.ThrowIfCancellationRequested();
                    var replacement = candidate;
                    candidate = null;
                    return replacement;
                }
                catch (Exception error) when (!token.IsCancellationRequested && IsTransientReconnectFailure(error))
                {
                    // The service may be accepting connections before the new boot completes.
                }
                finally
                {
                    if (candidate is not null)
                        await candidate.DisposeAsync().ConfigureAwait(false);
                }

                delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 5000));
            }
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException($"Timed out rebooting the WinRM target while {phase}.");
        }
    }

    private readonly record struct BootIdentity(Guid MachineId, long BootTicks);

    private static BootIdentity ParseBootIdentity(CommandResult result)
    {
        var fields = result.StandardOutput.Trim().Split('|');
        if (result.ExitCode != 0 || fields.Length != 2 ||
            !Guid.TryParseExact(fields[0], "D", out var machineId) || machineId == Guid.Empty ||
            !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) ||
            ticks <= 0 || ticks > DateTime.MaxValue.Ticks)
            throw new BootIdentityException();
        return new(machineId, ticks);
    }

    private static bool IsTransientReconnectFailure(Exception error) =>
        error is IOException or TimeoutException or BootIdentityException ||
        error is HttpRequestException { HttpRequestError: not HttpRequestError.SecureConnectionError and not HttpRequestError.UserAuthenticationError };

    private sealed class BootIdentityException() : InvalidOperationException("The WinRM target did not report a valid new boot identity.");
}
