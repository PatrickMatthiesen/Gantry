using System.Text;
using System.Text.RegularExpressions;
using Gantry.Core.Ir;
using Gantry.Transport.Ssh;
using Xunit;

namespace Gantry.Tests;

public sealed class BufferedSshUploadTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(57, 1)]
    [InlineData(58, 1)]
    [InlineData(7296, 1)]
    [InlineData(7297, 2)]
    [InlineData(1024 * 1024, 144)]
    public async Task LinuxUploadBatchesWritesWithoutChangingWireBytes(int length, int expectedWrites)
    {
        var payload = new byte[length];
        new Random(41).NextBytes(payload);
        var expected = new StringBuilder();
        for (var offset = 0; offset < payload.Length; offset += 57)
            expected.Append(Convert.ToBase64String(payload, offset, Math.Min(57, payload.Length - offset))).Append('\n');

        using var stream = new CountingShellStream();
        await using var channel = new PersistentShellChannel(stream, ShellKind.Sh);

        var result = await channel.WriteFileAsync(new ShellCommand("base64 -d"), payload, default);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expectedWrites, stream.PayloadWrites.Count);
        Assert.Equal(expected.ToString(), Encoding.ASCII.GetString(stream.WirePayload.ToArray()));
        Assert.All(stream.PayloadWrites, AssertZeroed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LinuxUploadZerosItsBatchWhenTheStreamFailsOrIsCanceled(bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        using var stream = new CountingShellStream(() =>
        {
            if (cancel)
                cancellation.Cancel();
            else
                throw new IOException("Upload write failed.");
        });
        await using var channel = new PersistentShellChannel(stream, ShellKind.Sh);
        var payload = new byte[16000];
        var upload = () => channel.WriteFileAsync(new ShellCommand("base64 -d"), payload, cancellation.Token).AsTask();

        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(upload);
        else
            await Assert.ThrowsAsync<IOException>(upload);

        Assert.True(stream.Closed);
        AssertZeroed(Assert.Single(stream.PayloadWrites));
    }

    private static void AssertZeroed(ReadOnlyMemory<byte> bytes) =>
        Assert.False(bytes.Span.ContainsAnyExcept((byte)0));

    private sealed class CountingShellStream(Action? onPayloadWrite = null) : MemoryStream
    {
        private string? _nonce;
        public List<ReadOnlyMemory<byte>> PayloadWrites { get; } = [];
        public MemoryStream WirePayload { get; } = new();
        public bool Closed { get; private set; }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_nonce is null)
            {
                var match = Regex.Match(Encoding.ASCII.GetString(bytes.Span), "__gantry_payload_([A-F0-9]{32})");
                Assert.True(match.Success);
                _nonce = match.Groups[1].Value;
            }
            else if (bytes.Span.StartsWith("__gantry_payload_"u8))
            {
                var frames = $"\u001e{_nonce}:out\u001f\u001e{_nonce}:err\u001f\u001e{_nonce}:exit:0\u001f";
                Write(Encoding.ASCII.GetBytes(frames));
                Position = 0;
            }
            else
            {
                PayloadWrites.Add(bytes);
                WirePayload.Write(bytes.Span);
                onPayloadWrite?.Invoke();
            }
            return ValueTask.CompletedTask;
        }

        protected override void Dispose(bool disposing)
        {
            Closed = true;
            if (disposing)
                WirePayload.Dispose();
            base.Dispose(disposing);
        }
    }
}
