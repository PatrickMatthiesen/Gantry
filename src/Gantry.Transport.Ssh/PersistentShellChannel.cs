using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Gantry.Core.Ir;

namespace Gantry.Transport.Ssh;

/// <summary>Serializes readable commands on an initialized shell stream.</summary>
/// <remarks>Commands that close the interpreter end the channel. Run such commands in a subshell or child process.</remarks>
public sealed class PersistentShellChannel : IAsyncDisposable
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5);
    private readonly Stream _stream;
    private readonly StreamReader _reader;
    private readonly SemaphoreSlim _commands = new(1);
    private readonly char[] _buffer = new char[4096];
    private int _offset;
    private int _length;
    private int _closed;

    public PersistentShellChannel(Stream stream, ShellKind shell)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead || !stream.CanWrite)
            throw new ArgumentException("The shell stream must be duplex.", nameof(stream));
        if (shell is not (ShellKind.Sh or ShellKind.Pwsh))
            throw new ArgumentOutOfRangeException(nameof(shell));

        _stream = stream;
        _reader = new StreamReader(stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        Shell = shell;
    }

    public ShellKind Shell { get; }

    public async ValueTask<CommandResult> ExecuteAsync(
        ShellCommand command,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var script = ShellProtocol.Build(Shell, command, workingDirectory, nonce);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(command.Timeout ?? DefaultTimeout);
        var token = timeout.Token;
        await _commands.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
            token.ThrowIfCancellationRequested();

            // ShellStream's synchronous read can block until the SSH channel closes.
            using var interrupt = token.UnsafeRegister(static state => ((PersistentShellChannel)state!).Close(), this);
            try
            {
                await WriteAsync(script, token).ConfigureAwait(false);
                await ReadUntilAsync($"\u001e{nonce}:out\u001f", capture: false, token).ConfigureAwait(false);
                var stdout = await ReadUntilAsync($"\u001e{nonce}:err\u001f", capture: true, token).ConfigureAwait(false);
                var stderr = await ReadUntilAsync($"\u001e{nonce}:exit:", capture: true, token).ConfigureAwait(false);
                var status = await ReadUntilAsync("\u001f", capture: true, token).ConfigureAwait(false);
                if (!int.TryParse(status, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var exitCode))
                    throw new InvalidDataException("The SSH shell returned an invalid exit status.");

                token.ThrowIfCancellationRequested();
                return new CommandResult(exitCode, stdout, stderr);
            }
            catch
            {
                Close();
                token.ThrowIfCancellationRequested();
                throw;
            }
        }
        finally
        {
            _commands.Release();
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

    private async ValueTask<string> ReadUntilAsync(string marker, bool capture, CancellationToken cancellationToken)
    {
        var result = capture ? new StringBuilder() : null;
        var matched = 0;
        while (true)
        {
            if (_offset == _length)
            {
                _length = await _reader.ReadAsync(_buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                _offset = 0;
                if (_length == 0)
                    throw new EndOfStreamException("The SSH shell closed before it completed the command.");
            }

            var character = _buffer[_offset++];
            if (character == marker[matched])
            {
                if (++matched == marker.Length)
                    return result?.ToString() ?? "";
                continue;
            }

            result?.Append(marker.AsSpan(0, matched));
            // The first character of every frame marker occurs only at its start.
            if (character == marker[0])
                matched = 1;
            else
            {
                matched = 0;
                result?.Append(character);
            }
        }
    }

    private void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
            _stream.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        Close();
        await _commands.WaitAsync().ConfigureAwait(false);
        try
        {
            _reader.Dispose();
        }
        finally
        {
            _commands.Release();
        }
    }
}
