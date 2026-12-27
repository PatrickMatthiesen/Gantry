using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using PSWSMan.Lib;

namespace Gantry.Transport.WinRm;

internal sealed partial class WinRmTargetSession : ITargetSession
{
    internal const int MaxFileSize = 47 * 1024 * 1024;

    private readonly Uri _uri;
    private readonly Func<HttpClient> _createClient;
    private readonly Func<CancellationToken, ValueTask<ITargetSession>> _reopen;
    private readonly bool _isChild;
    private readonly SemaphoreSlim _lifetime = new(1);
    private readonly Dictionary<string, WinRmTargetSession> _children = new(StringComparer.Ordinal);
    private readonly Channel _shell;
    private Channel? _fileShell;
    private bool _disposed;

    internal WinRmTargetSession(TargetHost target, Uri uri, Func<HttpClient> createClient,
        Func<CancellationToken, ValueTask<ITargetSession>> reopen, bool isChild = false,
        HttpClient? rootClient = null, Func<HttpClient, bool>? retainRootClient = null)
    {
        Target = target;
        _uri = uri;
        _createClient = createClient;
        _reopen = reopen;
        _isChild = isChild;
        _shell = new Channel(uri, rootClient ?? createClient(), retainRootClient);
    }

    public TargetHost Target { get; }
    internal bool LoadUserProfile { get; init; }

    internal Task InitializeAsync(CancellationToken token) => _shell.InitializeAsync(LoadUserProfile, token);

    public async ValueTask<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken = default)
    {
        await _lifetime.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            return await _shell.ExecuteAsync(command, cancellationToken).ConfigureAwait(false);
        }
        finally { _lifetime.Release(); }
    }

    internal async ValueTask<CommandResult> ExecuteFileAsync(ShellCommand command, CancellationToken cancellationToken,
        ReadOnlyMemory<byte>? standardInput = null)
    {
        await _lifetime.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var channel = await GetFileChannelAsync(cancellationToken).ConfigureAwait(false);
            return await channel.ExecuteAsync(command, cancellationToken, standardInput).ConfigureAwait(false);
        }
        finally { _lifetime.Release(); }
    }

    internal async ValueTask<ZeroingBuffer?> ReadFilePayloadAsync(ShellCommand command, CancellationToken cancellationToken)
    {
        await _lifetime.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var channel = await GetFileChannelAsync(cancellationToken).ConfigureAwait(false);
            return await channel.ReadFileAsync(command, cancellationToken).ConfigureAwait(false);
        }
        finally { _lifetime.Release(); }
    }

    private async Task<Channel> GetFileChannelAsync(CancellationToken token)
    {
        if (_fileShell is { IsClosed: false })
            return _fileShell;
        // File commands have their own interpreter state. A failed transfer closes
        // that channel; a later cleanup operation can open a new one.
        var channel = new Channel(_uri, _createClient());
        try
        {
            await channel.InitializeAsync(LoadUserProfile, token).ConfigureAwait(false);
            _fileShell = channel;
            return channel;
        }
        catch
        {
            await channel.CloseAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask<ITargetSession> OpenChildSessionAsync(string name, ShellKind? shell = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (shell is not (null or ShellKind.Pwsh))
            throw new NotSupportedException("WinRM supports PowerShell only.");

        await _lifetime.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            // A child publishes disposal only after its channel cleanup completes.
            // Prune without acquiring child locks or changing the active child set.
            foreach (var entry in _children.Where(entry => Volatile.Read(ref entry.Value._disposed)).ToArray())
                _children.Remove(entry.Key);
            if (_children.ContainsKey(name))
                throw new InvalidOperationException("A child WinRM session with that name is already open.");

            var child = new WinRmTargetSession(Target, _uri, _createClient, _reopen, isChild: true)
            {
                LoadUserProfile = LoadUserProfile
            };
            try
            {
                await child.InitializeAsync(cancellationToken).ConfigureAwait(false);
                _children[name] = child;
                return child;
            }
            catch
            {
                await child.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally { _lifetime.Release(); }
    }

    public async ValueTask<bool> CheckElevationAsync(CancellationToken cancellationToken = default)
    {
        var result = await ExecuteAsync(new ShellCommand("""
            $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
            try {
                $principal = [Security.Principal.WindowsPrincipal]::new($identity)
                $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
            } finally { $identity.Dispose() }
            """), cancellationToken).ConfigureAwait(false);
        return result.ExitCode == 0 && result.StandardOutput.Trim().Equals("True", StringComparison.OrdinalIgnoreCase);
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public async ValueTask DisposeAsync()
    {
        await _lifetime.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
                return;
            try { await CloseChannelsAsync(retainConnection: true).ConfigureAwait(false); }
            finally { Volatile.Write(ref _disposed, true); }
        }
        finally { _lifetime.Release(); }
    }

    private Task CloseChannelsAsync(bool retainConnection = false) =>
        Task.WhenAll(_children.Values.Select(child => child.DisposeAsync().AsTask())
            .Append(_shell.CloseAsync(retainConnection))
            .Append(_fileShell?.CloseAsync() ?? Task.CompletedTask));

    private sealed class Channel
    {
        private const int EnvelopeSize = 150 * 1024;
        // Each framed stream is bounded to 64 MiB (~48 MiB decoded file data).
        private const int OutputLimit = 64 * 1024 * 1024;
        private const int SendChunkSize = 48 * 1024;
        private const string ShellUri = "http://schemas.microsoft.com/wbem/wsman/1/windows/shell/cmd";
        private readonly Uri _uri;
        private readonly HttpClient _http;
        private readonly Func<HttpClient, bool>? _retainClient;
        private readonly WinRSClient _shell;
        private Guid? _command;
        private bool _created;
        private bool _initialized;
        internal bool IsClosed { get; private set; }

        internal Channel(Uri uri, HttpClient http, Func<HttpClient, bool>? retainClient = null)
        {
            _uri = uri;
            _http = http;
            _retainClient = retainClient;
            _shell = new WinRSClient(new WSManClient(uri, EnvelopeSize, TimeSpan.FromSeconds(20), "en-US"), ShellUri);
        }

        internal async Task InitializeAsync(bool loadUserProfile, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            var token = timeout.Token;
            try
            {
                var options = new OptionSet();
                options.Add("WINRS_CODEPAGE", "65001");
                options.Add("WINRS_NOPROFILE", loadUserProfile ? "FALSE" : "TRUE");
                var response = await ExchangeAsync<WSManCreateResponse>(_shell.Create(options: options), token).ConfigureAwait(false);
                _shell.ProcessCreateResponse(response);
                _created = true;
                var start = _shell.Command("powershell.exe", ["-NoLogo -NoProfile -NonInteractive -Command -"], noShell: true);
                _command = (await ExchangeAsync<WSManCommandResponse>(start, token).ConfigureAwait(false)).CommandId;
                var ready = await ExecuteAsync(new ShellCommand(ShellProtocol.WindowsInitialization + "'ready'",
                    Timeout: TimeSpan.FromSeconds(30)), token).ConfigureAwait(false);
                if (ready.ExitCode != 0 || ready.StandardOutput.Trim() != "ready")
                    throw new IOException("The WinRM shell did not initialize.");
                _initialized = true;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("The WinRM shell did not initialize before its deadline.");
            }
        }

        private async Task<T> ExchangeAsync<T>(WSManRequest request, CancellationToken token) where T : IWSManPayload<T>
        {
            byte[]? buffer = null;
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(token);
            operation.CancelAfter(TimeSpan.FromSeconds(45));
            try
            {
                if (request.Content.Length > EnvelopeSize)
                    throw new TransportIOException("WinRM request exceeds the envelope limit.");
                using var message = new HttpRequestMessage(HttpMethod.Post, _uri)
                {
                    Content = new ByteArrayContent(request.Content),
                    Version = HttpVersion.Version11,
                    VersionPolicy = HttpVersionPolicy.RequestVersionExact
                };
                message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/soap+xml") { CharSet = "UTF-8" };
                using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, operation.Token).ConfigureAwait(false);
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    throw new UnauthorizedAccessException("WinRM authentication or authorization failed.");
                if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "application/soap+xml", StringComparison.OrdinalIgnoreCase) ||
                    (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.InternalServerError))
                    throw new TransportIOException($"Unexpected WinRM HTTP response status {(int)response.StatusCode}.");

                if (response.Content.Headers.ContentLength > EnvelopeSize)
                    throw new TransportIOException("WinRM response exceeds the envelope limit.");
                buffer = new byte[EnvelopeSize + 1];
                await using var stream = await response.Content.ReadAsStreamAsync(operation.Token).ConfigureAwait(false);
                var length = 0;
                while (length < buffer.Length)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(length), operation.Token).ConfigureAwait(false);
                    if (read == 0) break;
                    length += read;
                }
                if (length > EnvelopeSize)
                    throw new TransportIOException("WinRM response exceeds the envelope limit.");

                var parsed = typeof(T) == typeof(WSManReceiveResponse)
                    ? (T)(object)WSManReceiveResponse.Parse(buffer.AsSpan(0, length), request.MessageId, _command)
                    : T.Parse(buffer.AsSpan(0, length), request.MessageId);
                if (!response.IsSuccessStatusCode)
                {
                    if (parsed is WSManReceiveResponse receive)
                        foreach (var chunk in receive.Chunks)
                            CryptographicOperations.ZeroMemory(chunk.Data);
                    throw new TransportIOException("WinRM returned a failed HTTP response.");
                }

                return parsed;
            }
            catch (WSManFault fault) when (typeof(T) == typeof(WSManReceiveResponse) && fault.WSManFaultCode == unchecked((int)0x80338029))
            {
                // A Receive operation timeout is normal while a command is running.
                throw new ReceiveTimeoutException();
            }
            catch (WSManFault fault)
            {
                throw new IOException(fault.WSManFaultCode is int code
                    ? $"WinRM returned SOAP fault 0x{code:X8}."
                    : "WinRM returned a SOAP fault.");
            }
            catch (OperationCanceledException)
            {
                token.ThrowIfCancellationRequested();
                throw new TimeoutException("WinRM HTTP operation timed out.");
            }
            catch (HttpRequestException error)
            {
                throw new HttpRequestException(error.HttpRequestError,
                    $"WinRM HTTPS request failed ({error.HttpRequestError}).", null, error.StatusCode);
            }
            catch (UnauthorizedAccessException) { throw new UnauthorizedAccessException("WinRM authentication or authorization failed."); }
            catch (TimeoutException) { throw new TimeoutException("WinRM HTTP operation timed out."); }
            catch (TransportIOException error) { throw new IOException(error.Message); }
            catch (Exception) { throw new IOException("WinRM received an invalid or incomplete response."); }
            finally
            {
                CryptographicOperations.ZeroMemory(request.Content);
                if (buffer is not null) CryptographicOperations.ZeroMemory(buffer);
            }
        }

        internal async ValueTask<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken token,
            ReadOnlyMemory<byte>? input = null) =>
            (await ExecuteCoreAsync(command, token, input, false).ConfigureAwait(false)).Result;

        internal async ValueTask<ZeroingBuffer?> ReadFileAsync(ShellCommand command, CancellationToken token)
        {
            var result = await ExecuteCoreAsync(command, token, null, true).ConfigureAwait(false);
            return result.Result.ExitCode switch
            {
                0 => result.Payload,
                44 => null,
                _ => throw new IOException("Could not read a regular WinRM target file.")
            };
        }

        private async Task<(CommandResult Result, ZeroingBuffer? Payload)> ExecuteCoreAsync(ShellCommand command,
            CancellationToken cancellationToken, ReadOnlyMemory<byte>? input, bool readPayload)
        {
            ArgumentNullException.ThrowIfNull(command);
            ObjectDisposedException.ThrowIf(IsClosed, this);
            var nonce = Guid.NewGuid().ToString("N");
            // The framed expression has exactly one terminating LF. Unicode line
            // separators within its quoted values are content, not input terminators.
            var script = ShellProtocol.Build(ShellKind.Pwsh, command, null, nonce, input.HasValue,
                inMemoryPowerShellErrors: true, rejectCaseInsensitiveEnvironmentDuplicates: true)[..^1] + "\r\n";
            if (!_initialized)
                script = ShellProtocol.WinRmWriterDefinition + script;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(command.Timeout ?? TimeSpan.FromMinutes(5));
            var token = timeout.Token;
            token.ThrowIfCancellationRequested();
            var bytes = Encoding.UTF8.GetBytes(script);
            using var output = new WireBuffer(OutputLimit);
            using var stderr = new WireBuffer(OutputLimit);
            var startMarker = Encoding.ASCII.GetBytes($"\u001e{nonce}:out\u001f");
            var inputMarker = Encoding.ASCII.GetBytes($"\u001e{nonce}:input\u001f");
            var errorMarker = Encoding.ASCII.GetBytes($"\u001e{nonce}:err\u001f");
            var exitMarker = Encoding.ASCII.GetBytes($"\u001e{nonce}:exit:");
            int start = -1, error = -1, exit = -1, finish = -1;
            int scan = 0;
            bool sentInput = false;
            try
            {
                for (int offset = 0; offset < bytes.Length; offset += SendChunkSize)
                    await SendBytesAsync(bytes.AsMemory(offset, Math.Min(SendChunkSize, bytes.Length - offset)), token).ConfigureAwait(false);
                while (true)
                {
                    WSManReceiveResponse received;
                    try
                    {
                        received = await ExchangeAsync<WSManReceiveResponse>(_shell.Receive("stdout stderr", _command), token).ConfigureAwait(false);
                    }
                    catch (ReceiveTimeoutException) { continue; }

                    try
                    {
                        foreach (var chunk in received.Chunks)
                            (chunk.Name == "stdout" ? output : stderr).Append(chunk.Data);
                    }
                    finally
                    {
                        foreach (var chunk in received.Chunks)
                            CryptographicOperations.ZeroMemory(chunk.Data);
                    }

                    if (start < 0)
                    {
                        start = output.Find(startMarker, scan);
                        if (start >= 0) { start += startMarker.Length; scan = start; }
                        else scan = Math.Max(0, output.Length - startMarker.Length + 1);
                    }

                    if (start >= 0 && input is { } payload && !sentInput && error < 0)
                    {
                        var ready = output.Find(inputMarker, scan);
                        var failed = output.Find(errorMarker, scan);
                        if (ready >= 0 && (failed < 0 || ready < failed))
                        {
                            await SendPayloadAsync(payload, token).ConfigureAwait(false);
                            sentInput = true;
                            start = ready + inputMarker.Length;
                            scan = start;
                        }
                        else if (failed < 0)
                        {
                            scan = Math.Max(start, output.Length - Math.Max(inputMarker.Length, errorMarker.Length) + 1);
                            if (received.State == CommandState.Done)
                                throw new EndOfStreamException("The persistent WinRM interpreter exited.");
                            continue;
                        }
                    }

                    if (start >= 0 && error < 0)
                    {
                        error = output.Find(errorMarker, scan);
                        scan = error >= 0 ? error + errorMarker.Length : Math.Max(start, output.Length - errorMarker.Length + 1);
                    }
                    if (error >= 0 && exit < 0)
                    {
                        exit = output.Find(exitMarker, scan);
                        scan = exit >= 0 ? exit + exitMarker.Length : Math.Max(error + errorMarker.Length, output.Length - exitMarker.Length + 1);
                    }
                    if (exit >= 0)
                        finish = output.Find([0x1f], scan);

                    if (finish >= 0)
                    {
                        var status = output.Slice(exit + exitMarker.Length, finish - exit - exitMarker.Length);
                        // A complete overflow frame leaves the interpreter synchronized.
                        // Discard all output, including stdout and any raw WinRS stderr.
                        if (status.SequenceEqual("diagnostic-limit"u8))
                        {
                            token.ThrowIfCancellationRequested();
                            break;
                        }
                        if (!Utf8Parser.TryParse(status, out int code, out int consumed) || consumed != status.Length)
                            throw new InvalidDataException("Invalid WinRM command exit status.");
                        if (input.HasValue && !sentInput && code == 0)
                            throw new InvalidDataException("The WinRM shell completed without reading its payload.");

                        token.ThrowIfCancellationRequested();
                        if (readPayload)
                        {
                            if (code != 0) return (new(code, "", ""), null);
                            var encoded = output.Slice(start, error - start);
                            if (Base64.DecodeFromUtf8InPlace(encoded, out var count) != System.Buffers.OperationStatus.Done)
                                throw new InvalidDataException("The WinRM target returned invalid file data.");
                            if (count > MaxFileSize)
                                throw new IOException("WinRM file exceeds the configured size limit.");
                            return (new(code, "", ""), new ZeroingBuffer(encoded[..count].ToArray()));
                        }
                        if (input.HasValue)
                            return (new(code, "", ""), null);
                        return (new(code,
                            Encoding.UTF8.GetString(output.Slice(start, error - start)),
                            Encoding.UTF8.GetString(output.Slice(error + errorMarker.Length, exit - error - errorMarker.Length)) +
                            Encoding.UTF8.GetString(stderr.Slice(0, stderr.Length))), null);
                    }
                    if (received.State == CommandState.Done)
                        throw new EndOfStreamException("The persistent WinRM interpreter exited.");
                }
            }
            catch
            {
                await CloseAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (timeout.IsCancellationRequested)
                    throw new TimeoutException("The WinRM command timed out.");
                throw;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
            throw new IOException("WinRM diagnostic output exceeds the configured limit.");
        }

        private async Task SendBytesAsync(ReadOnlyMemory<byte> data, CancellationToken token)
        {
            var chunk = data.ToArray();
            try { await ExchangeAsync<WSManSendResponse>(_shell.Send("stdin", chunk, _command), token).ConfigureAwait(false); }
            finally { CryptographicOperations.ZeroMemory(chunk); }
        }

        private async Task SendPayloadAsync(ReadOnlyMemory<byte> payload, CancellationToken token)
        {
            var encoded = new byte[Base64.GetMaxEncodedToUtf8Length(ShellProtocol.PowerShellPayloadChunkSize)];
            try
            {
                for (int offset = 0; offset < payload.Length; offset += ShellProtocol.PowerShellPayloadChunkSize)
                {
                    var length = Math.Min(ShellProtocol.PowerShellPayloadChunkSize, payload.Length - offset);
                    Base64.EncodeToUtf8(payload.Span.Slice(offset, length), encoded, out _, out var written);
                    await SendBytesAsync(encoded.AsMemory(0, written), token).ConfigureAwait(false);
                    CryptographicOperations.ZeroMemory(encoded);
                }
            }
            finally { CryptographicOperations.ZeroMemory(encoded); }
        }

        internal async Task CloseAsync(bool retainConnection = false)
        {
            if (IsClosed) return;
            IsClosed = true;
            bool cleaned = _initialized;
            try
            {
                if (_command is Guid command)
                {
                    using var signal = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    try { await ExchangeAsync<WSManSignalResponse>(_shell.Signal(SignalCode.Terminate, command), signal.Token).ConfigureAwait(false); }
                    catch (Exception) { cleaned = false; /* Try Delete even if Signal failed. */ }
                }
                if (_created)
                {
                    using var delete = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    try { await ExchangeAsync<WSManDeleteResponse>(_shell.Delete(), delete.Token).ConfigureAwait(false); }
                    catch (Exception) { cleaned = false; }
                }
            }
            finally
            {
                try
                {
                    if (!retainConnection || !cleaned || _retainClient?.Invoke(_http) != true)
                        _http.Dispose();
                }
                catch (Exception) { /* Preserve the operation error during best-effort cleanup. */ }
            }
        }

        // Only errors authored inside this exchange may preserve their message.
        private sealed class TransportIOException(string message) : IOException(message);
        private sealed class ReceiveTimeoutException : IOException;
    }

    // Accumulate raw framing bytes and erase all backing arrays, including
    // previous allocations when a file response grows.
    private sealed class WireBuffer(int limit) : IDisposable
    {
        private byte[] _buffer = new byte[4096];
        public int Length { get; private set; }

        public void Append(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length > limit - Length)
                throw new IOException("WinRM output exceeds the configured limit.");
            int required = Length + bytes.Length;
            if (required > _buffer.Length)
            {
                var next = new byte[Math.Min(limit, Math.Max(required, _buffer.Length * 2))];
                _buffer.AsSpan(0, Length).CopyTo(next);
                CryptographicOperations.ZeroMemory(_buffer);
                _buffer = next;
            }
            bytes.CopyTo(_buffer.AsSpan(Length));
            Length += bytes.Length;
        }

        public int Find(ReadOnlySpan<byte> marker, int offset)
        {
            var index = _buffer.AsSpan(offset, Length - offset).IndexOf(marker);
            return index < 0 ? -1 : offset + index;
        }

        public Span<byte> Slice(int offset, int length) => _buffer.AsSpan(offset, length);

        public void Dispose() => CryptographicOperations.ZeroMemory(_buffer);
    }
}
