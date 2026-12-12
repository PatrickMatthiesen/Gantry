using System.Globalization;
using System.Net.Sockets;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;

namespace Gantry.Transport.Ssh;

public sealed partial class SshTargetSession
{
    private static readonly TimeSpan RebootDispatchTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan BootIdentityTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan InitialReconnectDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan MaximumReconnectDelay = TimeSpan.FromSeconds(5);

    public async ValueTask<ITargetSession> RebootAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (_runAsUser is not null)
            throw new NotSupportedException("Named SSH sessions cannot reboot the target.");
        if (_preserveShellState || _reopenSession is null)
            throw new InvalidOperationException("Reboot requires a reconnectable root SSH session.");
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
            throw new ArgumentOutOfRangeException(nameof(timeout));

        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var token = deadline.Token;
        var phase = "checking for active child sessions";
        Exception? lastReconnectError = null;
        try
        {
            await _lifetime.WaitAsync(token).ConfigureAwait(false);
            try
            {
                ThrowIfDisposed();
                if (_children.Values.Any(child => Volatile.Read(ref child._disposed) == 0))
                    throw new InvalidOperationException("Reboot requires a root SSH session without active child sessions.");
            }
            finally
            {
                _lifetime.Release();
            }

            phase = "reading the initial boot identity";
            string before;
            using (var probeDeadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                probeDeadline.CancelAfter(BootIdentityTimeout);
                try
                {
                    before = await WaitForRebootCommandAsync(
                        commandToken => ReadBootIdentityAsync(this, commandToken), probeDeadline.Token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                }
                catch (Exception) when (probeDeadline.IsCancellationRequested || token.IsCancellationRequested)
                {
                    // An abandoned probe can still be using the old shell. Claim
                    // cleanup now so later disposal cannot wait on that command.
                    _ = ObserveLateCleanupAsync(ClaimOldRootCleanup());
                    throw;
                }
            }
            phase = "sending the reboot command";
            var command = Target.Os switch
            {
                TargetOs.Linux => new ShellCommand("""
                    if command -v systemctl >/dev/null 2>&1 && [ -d /run/systemd/system ]; then
                        exec systemctl reboot
                    else
                        exec reboot
                    fi
                    """, Timeout: RebootDispatchTimeout),
                TargetOs.Windows => new ShellCommand("Restart-Computer -Force -ErrorAction Stop", Timeout: RebootDispatchTimeout),
                _ => throw new NotSupportedException("Reboot requires Linux or Windows.")
            };

            // Do not retry this command, even if the connection closes before the exit frame.
            // Only a new boot identity can confirm that a reboot took place.
            CommandResult? dispatchResult = null;
            try
            {
                using var dispatchDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                dispatchDeadline.CancelAfter(RebootDispatchTimeout);
                dispatchResult = await WaitForRebootCommandAsync(
                    commandToken => ExecuteAsync(command, commandToken), dispatchDeadline.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                (IsDisconnected(error) || error is SshOperationTimeoutException or OperationCanceledException or TimeoutException))
            {
                // A reboot may interrupt the shell before it sends its exit status.
            }
            finally
            {
                // A definite rejection leaves the original shell usable for rescue.
                // An accepted or ambiguous dispatch invalidates the old session.
                if (dispatchResult is null || dispatchResult.ExitCode == 0)
                {
                    var cleanup = ClaimOldRootCleanup();
                    if (token.IsCancellationRequested)
                    {
                        // Preserve the dispatch error and phase if its deadline
                        // has already expired. Cleanup owns the old session.
                        _ = ObserveLateCleanupAsync(cleanup);
                    }
                    else
                    {
                        phase = "closing the old SSH session";
                        await WaitForCleanupAsync(cleanup, token).ConfigureAwait(false);
                    }
                }
            }
            if (dispatchResult is { ExitCode: not 0 })
                throw new InvalidOperationException($"The reboot command failed with exit code {dispatchResult.ExitCode}: {dispatchResult.StandardError.Trim()}");

            phase = "reconnecting and verifying a new boot identity and required elevation";
            var delay = InitialReconnectDelay;
            while (true)
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
                try
                {
                    return await ReconnectBeforeDeadlineAsync(before, token).ConfigureAwait(false);
                }
                catch (Exception error) when (!token.IsCancellationRequested && IsTransientReconnectFailure(error))
                {
                    lastReconnectError = error;
                }

                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaximumReconnectDelay.Ticks));
            }
        }
        catch (Exception error) when (token.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var detail = lastReconnectError is null ? "" : $" Last reconnect result: {lastReconnectError.Message}";
            throw new TimeoutException($"Timed out rebooting SSH target '{Target.Id}' after {timeout} while {phase}.{detail}",
                lastReconnectError ?? error);
        }
        catch (OperationCanceledException error)
        {
            // Shell commands have their own timeouts; these are not caller cancellation.
            throw new TimeoutException($"Timed out while {phase} on SSH target '{Target.Id}'.", error);
        }
    }

    private Task ClaimOldRootCleanup()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return Task.CompletedTask;

        // SSH.NET channel and connection disposal can block synchronously.
        return Task.Run(async () =>
        {
            try { await DisposeClaimedSessionAsync(allowConnectionReuse: false).ConfigureAwait(false); }
            catch (Exception error) when (IsExpectedCleanupFailure(error)) { }
        });
    }

    private static async Task WaitForCleanupAsync(Task cleanup, CancellationToken deadline)
    {
        try
        {
            await cleanup.WaitAsync(deadline).ConfigureAwait(false);
        }
        catch (Exception) when (deadline.IsCancellationRequested)
        {
            _ = ObserveLateCleanupAsync(cleanup);
            throw;
        }
    }

    private static async Task<T> WaitForRebootCommandAsync<T>(
        Func<CancellationToken, ValueTask<T>> command, CancellationToken deadline)
    {
        var attempt = RunRebootWorker(command, deadline);
        try
        {
            var result = await attempt.WaitAsync(deadline).ConfigureAwait(false);
            deadline.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception error) when (deadline.IsCancellationRequested)
        {
            _ = ObserveLateCleanupAsync(attempt);
            // The command can fault while cancellation closes its stream. If
            // the cap expired, treat that race as a canceled command wait.
            if (error is OperationCanceledException)
                throw;
            throw new OperationCanceledException("The SSH reboot command was canceled.", error, deadline);
        }
    }

    private async Task<ITargetSession> ReconnectBeforeDeadlineAsync(string before, CancellationToken deadline)
    {
        // Run the entire attempt off the caller thread, including channel creation,
        // the boot probe, elevation check, and disposal. A canceled wait abandons the attempt, never
        // starts another, and transfers ownership of any late result to cleanup.
        var attempt = RunRebootWorker(token => ReconnectOnceAsync(before, token), deadline);
        try
        {
            var verified = await attempt.WaitAsync(deadline).ConfigureAwait(false);
            deadline.ThrowIfCancellationRequested();
            return verified;
        }
        catch (Exception) when (deadline.IsCancellationRequested)
        {
            _ = Task.Run(() => DisposeLateReconnectAsync(attempt));
            throw;
        }
    }

    private static Task<T> RunRebootWorker<T>(Func<CancellationToken, ValueTask<T>> work, CancellationToken deadline) =>
        Task.Run(async () =>
        {
            // A shell may register a synchronous Close callback on its token. Forward
            // cancellation asynchronously so that it cannot hold up the deadline wait.
            using var cancellation = new CancellationTokenSource();
            Task cancelCallbacks = Task.CompletedTask;
            using var registration = deadline.UnsafeRegister(_ => cancelCallbacks = cancellation.CancelAsync(), null);
            try
            {
                deadline.ThrowIfCancellationRequested();
                cancellation.Token.ThrowIfCancellationRequested();
                return await work(cancellation.Token).ConfigureAwait(false);
            }
            finally
            {
                registration.Dispose();
                // The cancellation callbacks may still be closing the stream.
                await ObserveLateCleanupAsync(cancelCallbacks).ConfigureAwait(false);
            }
        });

    private async ValueTask<ITargetSession> ReconnectOnceAsync(string before, CancellationToken token)
    {
        ITargetSession? candidate = null;
        try
        {
            token.ThrowIfCancellationRequested();
            candidate = await _reopenSession!(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var after = await ReadBootIdentityAsync(candidate, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (before == after)
                throw new BootIdentityException("The target still reports its original boot identity.");

            if (Target.Elevate)
            {
                var elevated = await candidate.CheckElevationAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!elevated)
                    throw new UnauthorizedAccessException($"Could not verify required elevation on SSH target '{Target.Id}' after reboot.");
            }

            var verified = candidate;
            candidate = null;
            return verified;
        }
        finally
        {
            if (candidate is not null)
                await DisposeRebootSessionAsync(candidate).ConfigureAwait(false);
        }
    }

    private static async Task DisposeLateReconnectAsync(Task<ITargetSession> attempt)
    {
        try
        {
            var candidate = await attempt.ConfigureAwait(false);
            await DisposeRebootSessionAsync(candidate).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The caller already received cancellation or timeout. Observe late faults.
        }
    }

    private static async Task ObserveLateCleanupAsync(Task cleanup)
    {
        try { await cleanup.ConfigureAwait(false); }
        catch (Exception) { /* Observe faults after the deadline or cancellation. */ }
    }

    private static async ValueTask<string> ReadBootIdentityAsync(ITargetSession session, CancellationToken token)
    {
        var script = session.Target.Os switch
        {
            TargetOs.Linux => "cat /proc/sys/kernel/random/boot_id",
            TargetOs.Windows => """
                $boot = (Get-CimInstance -ClassName Win32_OperatingSystem -ErrorAction Stop).LastBootUpTime
                if ($null -eq $boot) { throw 'Missing LastBootUpTime.' }
                $boot.ToUniversalTime().Ticks.ToString([Globalization.CultureInfo]::InvariantCulture)
                """,
            _ => throw new NotSupportedException("Reboot requires Linux or Windows.")
        };

        var result = await session.ExecuteAsync(new ShellCommand(script, Timeout: BootIdentityTimeout), token)
            .ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new BootIdentityException($"Could not read the boot identity (exit code {result.ExitCode}): {result.StandardError.Trim()}");

        var identity = result.StandardOutput.Trim();
        // Reject missing or malformed output instead of treating it as a different boot.
        if (session.Target.Os == TargetOs.Linux && Guid.TryParseExact(identity, "D", out var bootId) && bootId != Guid.Empty)
            return bootId.ToString("D");
        if (session.Target.Os == TargetOs.Windows &&
            long.TryParse(identity, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) &&
            ticks > 0 && ticks <= DateTime.MaxValue.Ticks)
            return ticks.ToString(CultureInfo.InvariantCulture);

        throw new BootIdentityException("The target returned an invalid boot identity.");
    }

    private static bool IsDisconnected(Exception error) => error is IOException or SocketException ||
        error is SshConnectionException
        {
            DisconnectReason: DisconnectReason.None or DisconnectReason.ConnectionLost or DisconnectReason.ByApplication
        };

    private static bool IsTransientReconnectFailure(Exception error) =>
        IsDisconnected(error) ||
        error is SshTargetConnectionException { Failure: SshConnectionFailure.Unreachable } ||
        error is SshOperationTimeoutException or OperationCanceledException or TimeoutException or BootIdentityException or ObjectDisposedException ||
        error is SshConnectionException
        {
            DisconnectReason: DisconnectReason.ServiceNotAvailable or DisconnectReason.TooManyConnections
        };

    internal static bool IsExpectedCleanupFailure(Exception error) =>
        error is IOException or SocketException or SshException or TimeoutException or ObjectDisposedException;

    private static async ValueTask DisposeRebootSessionAsync(ITargetSession session)
    {
        try
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception error) when (IsExpectedCleanupFailure(error))
        {
            // The session has attempted to release its resources; a lost connection is expected.
        }
    }

    private sealed class BootIdentityException(string message) : InvalidOperationException(message);
}
