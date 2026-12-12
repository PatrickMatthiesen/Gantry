using System.Security.Cryptography;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Transport.Ssh;
using Xunit;

namespace Gantry.Tests;

public sealed class SshFileDigestTests
{
    [Fact]
    public async Task LinuxHashesBytesAndDistinguishesMissingAndNonregularPaths()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var directory = Directory.CreateTempSubdirectory("gantry-digest-test-");
        try
        {
            await using var session = OpenSession(TargetOs.Linux);
            var file = Path.Combine(directory.FullName, "file\u2028with\u2029'quote'; $(false)");
            var bytes = RandomNumberGenerator.GetBytes(2 * 1024 * 1024);
            await File.WriteAllBytesAsync(file, bytes);
            var result = await session.TryGetFileRevisionAsync(file);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), result?.Sha256);

            var missing = Path.Combine(directory.FullName, "missing");
            Assert.Equal(new FileRevision(null), await session.TryGetFileRevisionAsync(missing));

            var link = Path.Combine(directory.FullName, "link");
            var dangling = Path.Combine(directory.FullName, "dangling");
            var fifo = Path.Combine(directory.FullName, "fifo");
            File.CreateSymbolicLink(link, file);
            File.CreateSymbolicLink(dangling, missing);
            var makeFifo = await session.ExecuteAsync(new ShellCommand($"mkfifo -- {ShellProtocol.QuoteSh(fifo)}"));
            Assert.Equal(0, makeFifo.ExitCode);
            foreach (var path in new[] { directory.FullName, link, dangling, fifo })
                await Assert.ThrowsAsync<IOException>(() => session.TryGetFileRevisionAsync(path).AsTask());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("printf '%s' malformed")]
    [InlineData("exit 127")]
    public async Task LinuxDigestUtilityFailureLeavesTheNormalReadAvailable(string script)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var directory = Directory.CreateTempSubdirectory("gantry-digest-fallback-");
        try
        {
            var command = Path.Combine(directory.FullName, "sha256sum");
            await File.WriteAllTextAsync(command, $"#!/bin/sh\n{script}\n");
            File.SetUnixFileMode(command, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var file = Path.Combine(directory.FullName, "file");
            var bytes = "ordinary file"u8.ToArray();
            await File.WriteAllBytesAsync(file, bytes);
            await using var session = OpenSession(TargetOs.Linux);
            var setup = await session.ExecuteAsync(new ShellCommand(
                $"export PATH={ShellProtocol.QuoteSh(directory.FullName)}:\"$PATH\"") { PreserveShellState = true });
            Assert.Equal(0, setup.ExitCode);

            Assert.Null(await session.TryGetFileRevisionAsync(file));
            Assert.Equal(bytes, (await session.ReadFileAsync(file))?.ToArray());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task WindowsSshDeclinesWithoutExecutingACommand()
    {
        if (!OperatingSystem.IsLinux())
            return;

        await using var session = new SshTargetSession(new TargetHost("local", "localhost", TargetOs.Windows),
            TransportFileRegressionTests.StartShell(ShellKind.Sh, _ => throw new InvalidOperationException("Unexpected command.")),
            (_, _) => throw new NotSupportedException());

        Assert.Null(await session.TryGetFileRevisionAsync(@"C:\file"));
    }

    private static SshTargetSession OpenSession(TargetOs os) => new(new TargetHost("local", "localhost", os),
        TransportFileRegressionTests.StartShell(ShellKind.Sh), (_, _) => throw new NotSupportedException());
}
