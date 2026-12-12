using System.Net;
using Gantry.Core.Abstractions;
using Gantry.Core.Model;

namespace Gantry.Transport.WinRm;

public sealed partial class WinRmTargetTransport
{
    bool IPreflightTargetTransport.SupportsReuseWhenSelected => true;

    ValueTask<PreflightTargetSession> IPreflightTargetTransport.OpenPreflightSessionAsync(
        TargetHost target, CancellationToken cancellationToken) =>
        OpenSessionCoreAsync(target, cancellationToken, retainConnection: true);

    async ValueTask<ITargetSession> IPreflightTargetTransport.OpenApplySessionAsync(
        TargetHost target, IAsyncDisposable connection, CancellationToken cancellationToken) =>
        (await OpenSessionCoreAsync(target, cancellationToken, previous: connection).ConfigureAwait(false)).Session;

    private sealed record ConnectionBinding(Uri Endpoint, NetworkCredential Credential,
        WinRmAuthentication Authentication, string? CertificatePin)
    {
        internal bool Matches(ConnectionBinding other) =>
            Endpoint == other.Endpoint && Authentication == other.Authentication && CertificatePin == other.CertificatePin &&
            Credential.UserName == other.Credential.UserName && Credential.Domain == other.Credential.Domain &&
            Credential.Password == other.Credential.Password;
    }

    private sealed class WinRmPreflightConnection(WinRmTargetTransport transport, ConnectionBinding binding) : IAsyncDisposable
    {
        private readonly Lock _lifetime = new();
        private HttpClient? _client;
        private bool _closed;

        internal bool TryRetain(HttpClient client)
        {
            lock (_lifetime)
            {
                if (_closed)
                    return false;
                _client = client;
                return true;
            }
        }

        internal HttpClient? Take(WinRmTargetTransport owner, ConnectionBinding? expected) =>
            ReferenceEquals(transport, owner) && expected is not null && binding.Matches(expected) ? Close() : null;

        public ValueTask DisposeAsync()
        {
            try { Close()?.Dispose(); }
            catch (Exception) { /* Disposal is best effort. */ }
            return ValueTask.CompletedTask;
        }

        private HttpClient? Close()
        {
            lock (_lifetime)
            {
                _closed = true;
                var client = _client;
                _client = null;
                return client;
            }
        }
    }
}
