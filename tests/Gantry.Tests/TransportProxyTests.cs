using System.Text;
using System.Text.RegularExpressions;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Transport.Ssh;
using Xunit;

namespace Gantry.Tests;

public sealed class TransportProxyTests
{
    [Fact]
    public void PamConnectionUsesTheProxyEndpointAndShellFileTransfer()
    {
        var proxy = new SshProxyConfig("pam", SshProxyKind.PamProxy, "pam.example")
        {
            Preset = PamProxyPreset.CyberArkPsmp,
            VaultUser = "operator",
            Domain = "corp",
            Port = 2222,
            HostKeySha256 = "SHA256:pam",
            IdentityKey = "~/.ssh/pam",
            ConnectTimeoutSeconds = 11
        };
        var target = WindowsTarget(proxy);
        var plan = SshTargetTransport.BuildConnectionPlan(target);

        Assert.Equal(new SshEndpoint("pam.example", 2222, "operator@admin#corp@windows.example#2200",
            "SHA256:pam", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh/pam"),
            TimeSpan.FromSeconds(11)), plan.Target);
        Assert.Null(plan.Bastion);
        Assert.Equal(FileTransferMode.Shell, plan.FileTransfer);
    }

    [Fact]
    public void ProxyJumpKeepsTheBastionAndTargetCredentialsSeparate()
    {
        var proxy = new SshProxyConfig("jump", SshProxyKind.ProxyJump, "jump.example")
        {
            User = "bastion-user",
            Port = 2222,
            HostKeySha256 = "SHA256:jump",
            IdentityKey = "keys/jump",
            ConnectTimeoutSeconds = 17
        };
        var target = WindowsTarget(proxy);
        var plan = SshTargetTransport.BuildConnectionPlan(target);

        Assert.Equal(new SshEndpoint("jump.example", 2222, "bastion-user", "SHA256:jump", "keys/jump",
            TimeSpan.FromSeconds(17)), plan.Bastion);
        Assert.Equal(new SshEndpoint("windows.example", 2200, "admin", "SHA256:target"), plan.Target);
        Assert.Equal(FileTransferMode.Sftp, plan.FileTransfer);

        var shellProxy = proxy with { User = null, FileTransfer = FileTransferMode.Shell };
        var shellPlan = SshTargetTransport.BuildConnectionPlan(target with { ResolvedProxy = shellProxy });
        Assert.Equal("admin", shellPlan.Bastion?.User);
        Assert.Equal(FileTransferMode.Shell, shellPlan.FileTransfer);
    }

    [Fact]
    public void DirectWindowsKeepsSftpAndPamCanExplicitlyRequestIt()
    {
        var target = WindowsTarget();
        Assert.Equal(FileTransferMode.Sftp, SshTargetTransport.BuildConnectionPlan(target).FileTransfer);

        var proxy = new SshProxyConfig("pam", SshProxyKind.PamProxy, "pam.example")
        {
            Preset = PamProxyPreset.Safeguard,
            FileTransfer = FileTransferMode.Sftp
        };
        Assert.Equal(FileTransferMode.Sftp,
            SshTargetTransport.BuildConnectionPlan(target with { ResolvedProxy = proxy }).FileTransfer);
    }

    [Fact]
    public async Task WindowsShellFramesFileOperationsOnOneChannel()
    {
        const string destination = @"C:\deploy\release's [current]";
        var payload = new byte[3 * ShellProtocol.PowerShellPayloadChunkSize + 1];
        new Random(43).NextBytes(payload);
        var timestamp = new DateTimeOffset(2026, 1, 24, 8, 45, 0, TimeSpan.Zero);
        var stream = new FileShellStream(
            new("ToBase64CharArray", Convert.ToBase64String(payload)),
            new("LastWriteTimeUtc", FormattableString.Invariant($"File\r\n{payload.Length}\r\n{timestamp.Ticks}\r\n")),
            new("CreatePrivateDirectory($directory", Payload: payload),
            new("::SetInheritedDacl($source, $file.SafeFileHandle)", "published"),
            new("::Move($source, $destination, 1)", "published"),
            new("[IO.Directory]::Delete(", ""),
            new("[Gantry.FileRemoval]::Check($path, $true)", "changed"),
            new("ToBase64CharArray", ExitCode: 44),
            new("LastWriteTimeUtc", ExitCode: 44));
        await using var session = ShellSession(stream);

        var read = await session.ReadFileAsync(destination);
        Assert.NotNull(read);
        Assert.Equal(payload, read.Value.ToArray());
        Assert.Contains(@"C:\deploy\release''''s [current]", stream.LastCommand);

        var stat = await session.StatAsync(destination);
        Assert.Equal(new RemoteFileStat(RemoteFileKind.File, payload.Length, timestamp), stat);

        var staged = await session.GetFileStagePathAsync(destination, Guid.Empty);
        Assert.Equal(@"C:\deploy\.gantry-00000000000000000000000000000000\file", staged);
        await session.StageFileAsync(staged, payload);
        Assert.Contains("[Console]::In.ReadBlock", stream.LastCommand);
        Assert.Contains("CreateNew", stream.LastCommand);
        Assert.Equal(4, stream.PayloadWrites);
        Assert.True(await session.PublishStagedFileAsync(staged, destination, expected: null));
        Assert.True(await session.PublishStagedFileAsync(staged, destination, expected: null, preserveStagedAccess: true));
        Assert.DoesNotContain("::SetInheritedDacl($source, $file.SafeFileHandle)", stream.LastCommand);
        await session.DeleteStagedFileAsync(staged);
        Assert.True(await session.DeleteFileAsync(destination, apply: true));
        Assert.Null(await session.ReadFileAsync(destination));
        Assert.Null(await session.StatAsync(destination));
        Assert.Equal(0, stream.PendingCommands);
    }

    [Fact]
    public async Task WindowsShellWaitsForThePrivateFileBeforeSendingPayload()
    {
        var stream = new FileShellStream(
            new("CreatePrivateDirectory($directory", ExitCode: 1),
            new("CreatePrivateDirectory($directory", Payload: []),
            new("[Gantry.FileRemoval]::Check($path, $true)", "unchanged"));
        await using var session = ShellSession(stream);
        const string destination = @"C:\deploy\file";
        var staged = await session.GetFileStagePathAsync(destination, Guid.Empty);

        await Assert.ThrowsAsync<IOException>(async () => await session.StageFileAsync(staged, "test"u8.ToArray()));
        await session.StageFileAsync(staged, ReadOnlyMemory<byte>.Empty);
        Assert.False(await session.DeleteFileAsync(destination, apply: true));
        Assert.Equal(0, stream.PayloadWrites);
        Assert.Equal(0, stream.PendingCommands);
    }

    private static TargetHost WindowsTarget(SshProxyConfig? proxy = null) => new("win", "windows.example", TargetOs.Windows)
    {
        Port = 2200,
        User = "admin",
        Variables = new Dictionary<string, object?> { ["sshHostKeySha256"] = "SHA256:target" },
        ResolvedProxy = proxy
    };

    private static SshTargetSession ShellSession(Stream stream) => new(WindowsTarget(),
        new PersistentShellChannel(stream, ShellKind.Pwsh),
        (_, _) => throw new InvalidOperationException("The file operation opened another SSH channel."));

    private sealed record Frame(string Command, string Output = "", int ExitCode = 0, byte[]? Payload = null);

    private sealed class FileShellStream(params Frame[] frames) : Stream
    {
        private readonly Queue<Frame> _frames = new(frames);
        private readonly MemoryStream _output = new();
        private Frame? _upload;
        private int _uploadOffset;
        private string _nonce = "";
        public string LastCommand { get; private set; } = "";
        public int PayloadWrites { get; private set; }
        public int PendingCommands => _frames.Count;
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count)
        {
            var text = Encoding.UTF8.GetString(buffer, offset, count);
            if (_upload?.Payload is { } payload)
            {
                Assert.Equal(_output.Length, _output.Position);
                var length = Math.Min(payload.Length - _uploadOffset, ShellProtocol.PowerShellPayloadChunkSize);
                Assert.Equal(Convert.ToBase64String(payload, _uploadOffset, length), text);
                _uploadOffset += length;
                PayloadWrites++;
                if (_uploadOffset == payload.Length)
                {
                    Respond(Completion(_upload));
                    _upload = null;
                    _uploadOffset = 0;
                }
                return;
            }

            var frame = _frames.Dequeue();
            LastCommand = text;
            Assert.Contains(frame.Command, LastCommand, StringComparison.Ordinal);
            _nonce = Regex.Match(LastCommand, "[0-9A-F]{32}:out").Value.Split(':')[0];
            Assert.NotEmpty(_nonce);

            var start = $"\u001e{_nonce}:out\u001f";
            if (frame.Payload is not null)
            {
                Assert.Contains($"{_nonce}:input", LastCommand, StringComparison.Ordinal);
                start += $"\u001e{_nonce}:input\u001f";
                if (frame.Payload.Length > 0)
                {
                    _upload = frame;
                    Respond(start);
                    return;
                }
            }

            Respond(start + Completion(frame));
        }

        private string Completion(Frame frame) =>
            $"{frame.Output}\u001e{_nonce}:err\u001f\u001e{_nonce}:exit:{frame.ExitCode}\u001f";

        private void Respond(string response)
        {
            _output.SetLength(0);
            _output.Write(Encoding.UTF8.GetBytes(response));
            _output.Position = 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => _output.Read(buffer, offset, Math.Min(count, 17));
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _output.Dispose();
            base.Dispose(disposing);
        }
    }
}
