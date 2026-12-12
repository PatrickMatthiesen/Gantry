using System.Buffers.Text;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Platform;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Gantry.Transport.Ssh;

/// <summary>Serializes readable commands on an initialized shell stream.</summary>
/// <remarks>Commands that close the interpreter end the channel. Run such commands in a subshell or child process.</remarks>
public sealed class PersistentShellChannel : IAsyncDisposable
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5);
    private readonly Stream _stream;
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private readonly SemaphoreSlim _commands = new(1);
    private readonly byte[] _wire = new byte[4096];
    private readonly char[] _buffer = new char[Encoding.UTF8.GetMaxCharCount(4096)];
    private int _offset;
    private int _length;
    private int _closed;
    private Exception? _transportError;

    public PersistentShellChannel(Stream stream, ShellKind shell)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead || !stream.CanWrite)
            throw new ArgumentException("The shell stream must be duplex.", nameof(stream));
        if (shell is not (ShellKind.Sh or ShellKind.Pwsh))
            throw new ArgumentOutOfRangeException(nameof(shell));

        _stream = stream;
        Shell = shell;
        if (stream is ShellStream sshStream)
            sshStream.ErrorOccurred += OnShellError;
    }

    public ShellKind Shell { get; }

    internal bool IsClosed => Volatile.Read(ref _closed) != 0;

    public ValueTask<CommandResult> ExecuteAsync(ShellCommand command, string? workingDirectory = null,
        CancellationToken cancellationToken = default) =>
        ExecuteCoreAsync(command, workingDirectory, null, null, cancellationToken);

    // The transport coordinates cancellation and teardown with the SSH connection during startup.
    internal ValueTask<CommandResult> ExecuteStartupProbeAsync(ShellCommand command, CancellationToken cancellationToken) =>
        ExecuteCoreAsync(command, null, null, null, cancellationToken, startingUp: true);

    internal ValueTask<CommandResult> WriteFileAsync(ShellCommand command, ReadOnlyMemory<byte> input,
        CancellationToken cancellationToken) => ExecuteCoreAsync(command, null, input, null, cancellationToken);

    internal async ValueTask<ZeroingBuffer?> ReadFileAsync(ShellCommand command, CancellationToken cancellationToken)
    {
        using var output = new EncodedFile();
        var result = await ExecuteCoreAsync(command, null, null, output, cancellationToken).ConfigureAwait(false);
        return result.ExitCode switch
        {
            0 => output.Decode(),
            44 => null,
            _ => throw new IOException("Could not read a regular target file.")
        };
    }

    private async ValueTask<CommandResult> ExecuteCoreAsync(ShellCommand command, string? workingDirectory,
        ReadOnlyMemory<byte>? input, EncodedFile? output, CancellationToken cancellationToken, bool startingUp = false)
    {
        ArgumentNullException.ThrowIfNull(command);
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var script = ShellProtocol.Build(Shell, command, workingDirectory, nonce, input.HasValue);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(command.Timeout ?? DefaultTimeout);
        var token = timeout.Token;
        await _commands.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
            token.ThrowIfCancellationRequested();

            // ShellStream's synchronous read can block until the SSH channel closes.
            using var interrupt = startingUp ? default :
                token.UnsafeRegister(static state => ((PersistentShellChannel)state!).Close(), this);
            try
            {
                if (Shell == ShellKind.Sh && input is { } shPayload)
                {
                    var delimiterLine = script.IndexOf("\n" + ShellProtocol.PayloadDelimiter(nonce) + "\n", StringComparison.Ordinal);
                    if (delimiterLine < 0)
                        throw new InvalidDataException("The generated SSH shell script is missing its payload delimiter.");

                    var payloadOffset = delimiterLine + 1;
                    await WriteAsync(script[..payloadOffset], token).ConfigureAwait(false);
                    await WriteEncodedAsync(shPayload, chunkSize: 57, lineBreaks: true, token).ConfigureAwait(false);
                    await WriteAsync(script[payloadOffset..], token).ConfigureAwait(false);
                }
                else
                    await WriteAsync(script, token).ConfigureAwait(false);

                await ReadUntilAsync($"\u001e{nonce}:out\u001f", capture: false, token).ConfigureAwait(false);
                var errorFrameRead = false;
                if (Shell == ShellKind.Pwsh && input is { } psPayload)
                {
                    // Wait until the file is open before sending payload bytes to PowerShell's stdin.
                    await ReadUntilAsync($"\u001e{nonce}:", capture: false, token).ConfigureAwait(false);
                    var marker = await ReadUntilAsync("\u001f", capture: true, token).ConfigureAwait(false);
                    if (marker == "input")
                        await WriteEncodedAsync(psPayload, ShellProtocol.PowerShellPayloadChunkSize, lineBreaks: false, token)
                            .ConfigureAwait(false);
                    else if (marker == "err")
                        errorFrameRead = true;
                    else
                        throw new InvalidDataException("The SSH shell returned an invalid payload frame.");
                }

                var stdout = errorFrameRead ? "" :
                    await ReadUntilAsync($"\u001e{nonce}:err\u001f", capture: output is null, token, output).ConfigureAwait(false);
                var stderr = await ReadUntilAsync($"\u001e{nonce}:exit:", capture: true, token).ConfigureAwait(false);
                var status = await ReadUntilAsync("\u001f", capture: true, token).ConfigureAwait(false);
                if (!int.TryParse(status, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var exitCode))
                    throw new InvalidDataException("The SSH shell returned an invalid exit status.");
                if (errorFrameRead && exitCode == 0)
                    throw new InvalidDataException("The SSH shell completed the command without reading its payload.");

                token.ThrowIfCancellationRequested();
                return new CommandResult(exitCode, stdout, stderr);
            }
            catch
            {
                if (!startingUp)
                    Close();
                token.ThrowIfCancellationRequested();
                if (Volatile.Read(ref _transportError) is { } error)
                    ExceptionDispatchInfo.Throw(error);
                throw;
            }
        }
        finally
        {
            if (output is not null)
            {
                // The unread suffix only contains framing or diagnostics after a successful read.
                Array.Clear(_buffer, 0, Volatile.Read(ref _closed) == 0 ? _offset : _buffer.Length);
            }
            _commands.Release();
        }
    }

    internal async ValueTask WaitForStartupAsync(string marker, CancellationToken cancellationToken) =>
        await ReadUntilAsync($"\u001e{marker}\u001f", capture: false, cancellationToken).ConfigureAwait(false);

    internal async ValueTask<string> ReadPrivilegeStartupStatusAsync(string marker, CancellationToken cancellationToken)
    {
        await ReadUntilAsync($"\u001e{marker}:", capture: false, cancellationToken).ConfigureAwait(false);
        return await ReadUntilAsync("\u001f", capture: true, cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask WaitForStartupExitAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await _stream.ReadAsync(_wire, cancellationToken).ConfigureAwait(false) != 0) { }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(_wire);
        }
    }

    internal async ValueTask WriteAsync(string input, CancellationToken cancellationToken)
    {
        await _stream.WriteAsync(Encoding.UTF8.GetBytes(input), cancellationToken).ConfigureAwait(false);
        await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask WritePasswordAsync(string password, CancellationToken cancellationToken)
    {
        if (password.AsSpan().ContainsAny('\0', '\r', '\n'))
            throw new ArgumentException("A sudo password cannot contain a line break or NUL.", nameof(password));

        var bytes = new byte[Encoding.UTF8.GetByteCount(password) + 1];
        Encoding.UTF8.GetBytes(password, bytes);
        bytes[^1] = (byte)'\n';
        try
        {
            await _stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private async ValueTask WriteEncodedAsync(ReadOnlyMemory<byte> bytes, int chunkSize, bool lineBreaks,
        CancellationToken token)
    {
        var encodedChunkSize = Base64.GetMaxEncodedToUtf8Length(chunkSize) + (lineBreaks ? 1 : 0);
        var chunkCount = bytes.IsEmpty ? 0 : (bytes.Length - 1) / chunkSize + 1;
        var chunksPerWrite = Math.Min(lineBreaks ? 128 : 1, chunkCount);
        var encoded = new byte[encodedChunkSize * chunksPerWrite];
        try
        {
            for (var offset = 0; offset < bytes.Length;)
            {
                token.ThrowIfCancellationRequested();
                var end = offset + Math.Min(chunkSize * chunksPerWrite, bytes.Length - offset);
                var written = 0;
                while (offset < end)
                {
                    var count = Math.Min(chunkSize, end - offset);
                    Base64.EncodeToUtf8(bytes.Span.Slice(offset, count), encoded.AsSpan(written), out _, out var length);
                    written += length;
                    if (lineBreaks)
                        encoded[written++] = (byte)'\n';
                    offset += count;
                }
                await _stream.WriteAsync(encoded.AsMemory(0, written), token).ConfigureAwait(false);
            }

            await _stream.FlushAsync(token).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encoded);
        }
    }

    private sealed class EncodedFile : IDisposable
    {
        private byte[] _buffer = new byte[4096];
        private int _count;

        public void Append(char character)
        {
            if (character > 127)
                throw new InvalidDataException("The target returned invalid file data.");
            if (_count == _buffer.Length)
            {
                var replacement = new byte[checked(_buffer.Length * 2)];
                _buffer.CopyTo(replacement, 0);
                CryptographicOperations.ZeroMemory(_buffer);
                _buffer = replacement;
            }
            _buffer[_count++] = (byte)character;
        }

        public ZeroingBuffer Decode()
        {
            if (Base64.DecodeFromUtf8InPlace(_buffer.AsSpan(0, _count), out var length) != System.Buffers.OperationStatus.Done)
                throw new InvalidDataException("The target returned invalid file data.");
            return new ZeroingBuffer(_buffer.AsSpan(0, length).ToArray());
        }

        public void Dispose() => CryptographicOperations.ZeroMemory(_buffer);
    }

    private async ValueTask<string> ReadUntilAsync(string marker, bool capture, CancellationToken cancellationToken,
        EncodedFile? output = null)
    {
        var result = capture ? new StringBuilder() : null;
        var matched = 0;
        while (true)
        {
            if (_offset == _length)
            {
                try
                {
                    var read = await _stream.ReadAsync(_wire, cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        if (Volatile.Read(ref _transportError) is { } error)
                            ExceptionDispatchInfo.Throw(error);
                        throw new EndOfStreamException("The SSH shell closed before it completed the command.");
                    }
                    _length = _decoder.GetChars(_wire.AsSpan(0, read), _buffer, flush: false);
                    _offset = 0;
                    if (_length == 0)
                        continue;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(_wire);
                }
            }

            var character = _buffer[_offset];
            if (output is not null)
                _buffer[_offset] = '\0';
            _offset++;
            if (character == marker[matched])
            {
                if (++matched == marker.Length)
                    return result?.ToString() ?? "";
                continue;
            }

            result?.Append(marker.AsSpan(0, matched));
            for (var index = 0; output is not null && index < matched; index++)
                output.Append(marker[index]);
            // The first character of every frame marker occurs only at its start.
            if (character == marker[0])
                matched = 1;
            else
            {
                matched = 0;
                result?.Append(character);
                output?.Append(character);
            }
        }
    }

    private void OnShellError(object? sender, ExceptionEventArgs args)
    {
        if (Interlocked.CompareExchange(ref _transportError, args.Exception, null) is not null)
            return;

        // SSH.NET reports connection errors on its receive thread without closing the shell reader.
        ThreadPool.UnsafeQueueUserWorkItem(static channel => channel.Close(), this, preferLocal: false);
    }

    private void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;
        if (_stream is ShellStream sshStream)
            sshStream.ErrorOccurred -= OnShellError;

        try
        {
            _stream.Dispose();
        }
        catch (Exception) when (Volatile.Read(ref _transportError) is not null)
        {
            // Preserve the error already reported by the SSH connection.
        }
    }

    public async ValueTask DisposeAsync()
    {
        Close();
        await _commands.WaitAsync().ConfigureAwait(false);
        try
        {
            Array.Clear(_buffer);
            CryptographicOperations.ZeroMemory(_wire);
        }
        finally
        {
            _commands.Release();
        }
    }
}
