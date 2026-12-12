using System.Security.Cryptography;
using Gantry.Core.Abstractions;
using Gantry.Core.Model;
using Renci.SshNet;

namespace Gantry.Transport.Ssh;

public sealed partial class SshTargetTransport
{
    ValueTask<PreflightTargetSession> IPreflightTargetTransport.OpenPreflightSessionAsync(
        TargetHost target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        return OpenSessionCoreAsync(target, cancellationToken, retainConnection: CanReuseConnection(target));
    }

    async ValueTask<ITargetSession> IPreflightTargetTransport.OpenApplySessionAsync(
        TargetHost target, IAsyncDisposable connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (CanReuseConnection(target) && connection is SshPreflightConnection previous)
            return (await OpenSessionCoreAsync(target, cancellationToken, previous: previous).ConfigureAwait(false)).Session;

        await connection.DisposeAsync().ConfigureAwait(false);
        return await OpenSessionAsync(target, cancellationToken).ConfigureAwait(false);
    }

    internal bool CanReuseConnection(TargetHost target) => _connectionInfo is null && !target.Elevate;

    internal static async ValueTask<PreflightTargetSession> OpenApplyWithFallbackAsync(
        Func<ValueTask<PreflightTargetSession>> openReused, Func<ValueTask<PreflightTargetSession>> openFresh,
        CancellationToken cancellationToken)
    {
        try
        {
            return await openReused().ConfigureAwait(false);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested && CanRetrySessionStartup(error))
        {
            // Both attempts only open a session. The apply has not run any steps.
            return await openFresh().ConfigureAwait(false);
        }
    }

    private static bool CanRetrySessionStartup(Exception error) => error switch
    {
        SshTargetConnectionException connection => connection.Failure == SshConnectionFailure.Unreachable,
        OperationCanceledException or InvalidOperationException => true,
        _ => SshTargetSession.IsExpectedCleanupFailure(error)
    };

    internal sealed record ConnectionBinding(string Id, string Address, TargetOs Os, int Port, string? User, bool Elevate,
        SshProxyConfig? Proxy, SshConnectionPlan Plan, string Identity, string? JumpIdentity)
    {
        internal static ConnectionBinding From(TargetHost target, SshConnectionPlan plan, PrivateKeyFile identity,
            PrivateKeyFile? jumpIdentity) => new(target.Id, target.Address, target.Os, target.Port, target.User,
            target.Elevate, target.ResolvedProxy, plan, Fingerprint(identity), jumpIdentity is null ? null : Fingerprint(jumpIdentity));

        private static string Fingerprint(PrivateKeyFile key) =>
            Convert.ToHexString(SHA256.HashData(key.HostKeyAlgorithms.First().Data));
    }

    private sealed record ConnectedClients(SshClient Target, SshClient? Bastion, ForwardedPortLocal? Forward)
    {
        internal bool IsConnected => Target.IsConnected && (Bastion?.IsConnected ?? true) && (Forward?.IsStarted ?? true);
    }

    private sealed class SshPreflightConnection(SshTargetTransport transport, ConnectionBinding binding,
        ConnectedClients clients) : IAsyncDisposable
    {
        private ConnectedClients? _clients = clients;
        private bool _ready;

        public void FinishPreflight(bool reusable)
        {
            if (reusable && _clients?.IsConnected == true)
                _ready = true;
            else
                Close();
        }

        public ConnectedClients? Take(SshTargetTransport owner, ConnectionBinding expected) =>
            _ready && ReferenceEquals(owner, transport) && expected == binding && _clients?.IsConnected == true
                ? Interlocked.Exchange(ref _clients, null)
                : null;

        public ValueTask DisposeAsync()
        {
            Close();
            return ValueTask.CompletedTask;
        }

        private void Close()
        {
            if (Interlocked.Exchange(ref _clients, null) is not { } current)
                return;
            try { SshTargetSession.DisposeConnections(null, current.Target, current.Bastion, current.Forward); }
            catch (Exception error) when (SshTargetSession.IsExpectedCleanupFailure(error))
            {
                // A disconnected connection still needs all of its resources disposed.
            }
        }
    }
}
