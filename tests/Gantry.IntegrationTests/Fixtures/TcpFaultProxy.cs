using System.Net;
using System.Net.Sockets;

namespace Gantry.IntegrationTests.Fixtures;

internal sealed class TcpFaultProxy : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _accept;
    private readonly object _sync = new();
    private readonly List<Connection> _connections = [];

    public TcpFaultProxy(string upstreamHost, int upstreamPort)
    {
        _listener.Start();
        _accept = AcceptAsync(upstreamHost, upstreamPort, _shutdown.Token);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public int ConnectionCount
    {
        get
        {
            lock (_sync)
                return _connections.Count;
        }
    }

    public void DropCurrentConnection()
    {
        lock (_sync)
            _connections[^1].Reset();
    }

    private async Task AcceptAsync(string host, int port, CancellationToken token)
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(token);
                lock (_sync)
                    _connections.Add(new Connection(client, host, port, token));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync();
        await _accept;
        _listener.Stop();
        await Task.WhenAll(_connections.Select(connection => connection.Completion));
        _shutdown.Dispose();
    }

    private sealed class Connection
    {
        private readonly TcpClient _client;
        private readonly TcpClient _upstream = new();

        public Connection(TcpClient client, string host, int port, CancellationToken shutdown)
        {
            _client = client;
            _client.LingerState = new LingerOption(true, 0);
            _upstream.LingerState = new LingerOption(true, 0);
            Completion = RelayAsync(host, port, shutdown);
        }

        public Task Completion { get; }

        public void Reset()
        {
            var clientSocket = _client.Client;
            var upstreamSocket = _upstream.Client;
            clientSocket?.Close(0);
            upstreamSocket?.Close(0);
        }

        private async Task RelayAsync(string host, int port, CancellationToken shutdown)
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
            var token = cancellation.Token;
            try
            {
                await _upstream.ConnectAsync(host, port, token);
                using var downstream = _client.GetStream();
                using var upstream = _upstream.GetStream();
                var toServer = downstream.CopyToAsync(upstream, token);
                var fromServer = upstream.CopyToAsync(downstream, token);
                await Task.WhenAny(toServer, fromServer);
                await cancellation.CancelAsync();
                await Task.WhenAll(toServer, fromServer);
            }
            catch (Exception error) when (error is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
            }
            finally
            {
                _client.Dispose();
                _upstream.Dispose();
            }
        }
    }
}
