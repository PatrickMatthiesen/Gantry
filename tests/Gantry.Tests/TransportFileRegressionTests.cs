using System.Diagnostics;
using System.Text;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Transport.Ssh;
using Xunit;

namespace Gantry.Tests;

public sealed class TransportFileRegressionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LinuxStagesRestrictedBytesAndChecksTheRevisionBeforeReplacing(bool elevate)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var directory = Directory.CreateTempSubdirectory("gantry-stage-test-");
        var destination = Path.Combine(directory.FullName, "final file");
        var payload = Enumerable.Range(0, 512).Select(value => (byte)value).ToArray();
        try
        {
            await using var shell = StartShell(ShellKind.Sh);
            await using var session = new SshTargetSession(new TargetHost("local", "localhost", TargetOs.Linux)
                { Elevate = elevate }, shell, (_, _) => throw new NotSupportedException());

            var staged = await session.GetFileStagePathAsync(destination, Guid.NewGuid());
            await session.StageFileAsync(staged, payload);

            Assert.Equal(directory.FullName, Path.GetDirectoryName(Path.GetDirectoryName(staged)));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(staged));
            Assert.Equal(payload, File.ReadAllBytes(staged));
            Assert.False(File.Exists(destination));

            File.WriteAllText(destination, "concurrent write");
            Assert.False(await session.PublishStagedFileAsync(staged, destination, new FileRevision(null)));
            Assert.Equal("concurrent write", File.ReadAllText(destination));
            Assert.True(await session.PublishStagedFileAsync(staged, destination, expected: null));
            Assert.Equal(payload, File.ReadAllBytes(destination));
            using var read = await session.ReadSecretFileAsync(destination);
            Assert.NotNull(read);
            Assert.Equal(payload, read.Bytes.ToArray());

            await session.DeleteStagedFileAsync(staged);
            Assert.Single(directory.GetFileSystemInfos());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriteFileUsesAFreshChannelAfterTheFileShellFaults(bool cleanupFails)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var directory = Directory.CreateTempSubdirectory("gantry-closed-shell-");
        try
        {
            var destination = Path.Combine(directory.FullName, "final");
            var writeFailure = new IOException("Lost the publication channel.");
            await using var shell = StartShell(ShellKind.Sh, bytes =>
            {
                if (Encoding.UTF8.GetString(bytes.Span).Contains("flock -x", StringComparison.Ordinal))
                    throw writeFailure;
            });
            var cleanupAttempts = 0;
            await using var session = new SshTargetSession(new TargetHost("local", "localhost", TargetOs.Linux),
                shell, (kind, _) =>
                {
                    cleanupAttempts++;
                    Assert.Single(Directory.GetDirectories(directory.FullName));
                    return cleanupFails
                        ? throw new IOException("Could not open the cleanup channel.")
                        : ValueTask.FromResult(StartShell(kind));
                });

            var failure = await Assert.ThrowsAsync<IOException>(() =>
                session.WriteFileAsync(destination, "payload"u8.ToArray()).AsTask());

            Assert.Same(writeFailure, failure);
            Assert.Equal(1, cleanupAttempts);
            Assert.Equal(cleanupFails ? 1 : 0, Directory.GetFileSystemEntries(directory.FullName).Length);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task LinuxRejectsAStagingParentThatEndsInNewline()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var directory = Directory.CreateTempSubdirectory("gantry-stage-test-");
        try
        {
            var parent = directory.CreateSubdirectory("parent\n");
            directory.CreateSubdirectory("parent");
            var destination = Path.Combine(parent.FullName, "final");
            await using var shell = StartShell(ShellKind.Sh);
            await using var session = new SshTargetSession(new TargetHost("local", "localhost", TargetOs.Linux),
                shell, (_, _) => throw new NotSupportedException());

            await Assert.ThrowsAsync<ArgumentException>(() => session.GetFileStagePathAsync(destination, Guid.NewGuid()).AsTask());
            Assert.Empty(parent.GetFileSystemInfos());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task PowerShellReturnsDirectAndNativeStderrWithNonzeroStatus()
    {
        if (!ExecutableAvailable("pwsh"))
            return;
        var native = OperatingSystem.IsWindows()
            ? """cmd.exe /d /c "echo native-out& echo native-error 1>&2& exit /b 23" """
            : """sh -c 'echo native-out; echo native-error >&2; exit 23' """;
        await using var shell = StartShell(ShellKind.Pwsh);
        var result = await shell.ExecuteAsync(new ShellCommand(
            $"'pipeline-out'; [Console]::Error.WriteLine('direct-error'); {native}", Timeout: TimeSpan.FromSeconds(15)));

        Assert.Equal(23, result.ExitCode);
        Assert.Contains("pipeline-out", result.StandardOutput);
        Assert.Contains("native-out", result.StandardOutput);
        Assert.DoesNotContain("direct-error", result.StandardOutput);
        Assert.Contains("native-error", result.StandardError);
        Assert.Contains("direct-error", result.StandardError);
    }

    [Fact]
    public void PasswordAuthenticationLaunchesOneStdinAuthenticatedSudo()
    {
        var command = SshTargetTransport.PasswordSudoCommand("sh", "ready");

        Assert.Equal(2, command.Split("sudo", StringSplitOptions.None).Length);
        Assert.Contains("exec sudo -S -p '' -- sh -c", command);
        Assert.Contains("IFS= read -r line", command);
        Assert.DoesNotContain("sudo -n", command);
        Assert.DoesNotContain(" -v", command);
    }

    [Fact]
    public void WindowsPublicationUsesSameVolumeRenameWithTheStagedAcl()
    {
        var command = SshTargetSession.WindowsPublishCommand("'C:\\stage\\file'", "'C:\\destination'",
            new FileRevision(new string('a', 64)), preserveStagedAccess: true);

        Assert.Contains("MoveFileExW", command.Script);
        Assert.Contains("::Move($source, $destination, 1)", command.Script);
        Assert.DoesNotContain("File]::Replace", command.Script);
        Assert.True(command.Script.IndexOf("Get-FileHash", StringComparison.Ordinal) <
            command.Script.IndexOf("::Move(", StringComparison.Ordinal));
    }

    [Fact]
    public void WindowsOrdinaryPublicationAppliesTheInheritedDaclBeforeRename()
    {
        var command = SshTargetSession.WindowsPublishCommand("'C:\\stage\\file'", "'C:\\destination'", null);

        const string inherit = "::SetInheritedDacl($source, $file.SafeFileHandle)";
        Assert.Contains("[IO.Path]::GetDirectoryName($destination)", command.Script);
        Assert.Contains(inherit, command.Script);
        Assert.True(command.Script.IndexOf(inherit, StringComparison.Ordinal) <
            command.Script.IndexOf("::Move($source", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WindowsOrdinaryPublicationInheritsDestinationDacl(bool replace)
    {
        if (!OperatingSystem.IsWindows() || !ExecutableAvailable("pwsh"))
            return;

        var directory = Directory.CreateTempSubdirectory("gantry-inheritance-test-");
        try
        {
            var parent = ShellProtocol.QuotePowerShell(directory.FullName);
            var destination = ShellProtocol.QuotePowerShell(Path.Combine(directory.FullName, "final"));
            var stagingDirectory = ShellProtocol.QuotePowerShell(Path.Combine(directory.FullName, ".gantry-stage"));
            var staged = ShellProtocol.QuotePowerShell(Path.Combine(directory.FullName, ".gantry-stage", "file"));
            await using var shell = StartShell(ShellKind.Pwsh);
            var prepare = await shell.ExecuteAsync(new ShellCommand($$"""
                & {
                    $ErrorActionPreference = 'Stop'
                    $acl = Get-Acl -LiteralPath {{parent}}
                    $sid = [Security.Principal.SecurityIdentifier]::new('S-1-5-19')
                    $rule = [Security.AccessControl.FileSystemAccessRule]::new($sid, 'Read', 'ObjectInherit', 'None', 'Allow')
                    $acl.AddAccessRule($rule)
                    Set-Acl -LiteralPath {{parent}} -AclObject $acl
                    if (${{(replace ? "true" : "false")}}) { [IO.File]::WriteAllText({{destination}}, 'old') }
                }
                """));
            Assert.Equal(0, prepare.ExitCode);
            Assert.Equal(0, (await shell.ExecuteAsync(SshTargetSession.WindowsStageDirectoryCommand(stagingDirectory))).ExitCode);
            Assert.Equal(0, (await shell.ExecuteAsync(new ShellCommand($"[IO.File]::WriteAllText({staged}, 'new')"))).ExitCode);

            var command = SshTargetSession.WindowsPublishCommand(staged, destination, null);
            const string rename = "if (![Gantry.AtomicFile]::Move";
            var interrupted = await shell.ExecuteAsync(command with
            {
                Script = command.Script.Replace(rename, "throw 'Interrupted before rename.'\n" + rename, StringComparison.Ordinal)
            });

            Assert.NotEqual(0, interrupted.ExitCode);
            Assert.Contains("Interrupted before rename.", interrupted.StandardError);
            await AssertInheritedDacl(staged);
            var destinationPath = Path.Combine(directory.FullName, "final");
            if (replace)
                Assert.Equal("old", File.ReadAllText(destinationPath));
            else
                Assert.False(File.Exists(destinationPath));

            var published = await shell.ExecuteAsync(command);

            Assert.Equal(0, published.ExitCode);
            await AssertInheritedDacl(destination);
            Assert.Equal("new", File.ReadAllText(destinationPath));
            Assert.Empty(directory.EnumerateFiles(".gantry-acl-*"));

            async Task AssertInheritedDacl(string path)
            {
                var inherited = await shell.ExecuteAsync(new ShellCommand($$"""
                    $acl = Get-Acl -LiteralPath {{path}}
                    !$acl.AreAccessRulesProtected -and [bool]($acl.Access | Where-Object {
                        $_.IsInherited -and $_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value -eq 'S-1-5-19'
                    })
                    """));
                Assert.Equal("True", inherited.StandardOutput.Trim());
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task WindowsReplacementKeepsTheStagedDacl()
    {
        if (!OperatingSystem.IsWindows() || !ExecutableAvailable("pwsh"))
            return;

        var directory = Directory.CreateTempSubdirectory("gantry-acl-test-");
        try
        {
            var destination = ShellProtocol.QuotePowerShell(Path.Combine(directory.FullName, "final"));
            var stagingDirectory = ShellProtocol.QuotePowerShell(Path.Combine(directory.FullName, ".gantry-stage"));
            var staged = ShellProtocol.QuotePowerShell(Path.Combine(directory.FullName, ".gantry-stage", "file"));
            await using var shell = StartShell(ShellKind.Pwsh);
            var stageCreated = await shell.ExecuteAsync(SshTargetSession.WindowsStageDirectoryCommand(stagingDirectory));
            Assert.Equal(0, stageCreated.ExitCode);
            var prepared = await shell.ExecuteAsync(new ShellCommand($$"""
                & {
                    $ErrorActionPreference = 'Stop'
                    [IO.File]::WriteAllText({{destination}}, 'old')
                    $stagingAcl = Get-Acl -LiteralPath {{stagingDirectory}}
                    if (!$stagingAcl.AreAccessRulesProtected -or $stagingAcl.Access.Count -gt 2) {
                        throw 'Expected the staging directory to have a private ACL.'
                    }
                    $file = [IO.File]::Open({{staged}}, 'CreateNew', 'Write', 'None')
                    try {
                        $bytes = [Text.Encoding]::UTF8.GetBytes('new')
                        $file.Write($bytes, 0, $bytes.Length)
                    } finally { $file.Dispose() }
                    $acl = Get-Acl -LiteralPath {{staged}}
                    $acl.SetAccessRuleProtection($true, $true)
                    Set-Acl -LiteralPath {{staged}} -AclObject $acl
                    (Get-Acl -LiteralPath {{staged}}).Sddl
                }
                """));
            Assert.Equal(0, prepared.ExitCode);
            var replaced = await shell.ExecuteAsync(SshTargetSession.WindowsPublishCommand(staged, destination, null, preserveStagedAccess: true));
            Assert.Equal(0, replaced.ExitCode);
            var actual = await shell.ExecuteAsync(new ShellCommand($"(Get-Acl -LiteralPath {destination}).Sddl"));
            Assert.Equal(prepared.StandardOutput.Trim(), actual.StandardOutput.Trim());
            Assert.Equal("new", File.ReadAllText(Path.Combine(directory.FullName, "final")));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("LocalSystem", "1")]
    [InlineData("NT AUTHORITY\\LocalService", "0")]
    [InlineData("DOMAIN\\service-account", null)]
    [InlineData("DOMAIN\\managed-account$", "0")]
    public async Task WindowsSettingsCheckValidatesChangedServiceAccounts(string account, string? expectedStatus)
    {
        if (!ExecutableAvailable("pwsh"))
            return;

        const string mockService = """
            function Get-Service { @{ Name = 'metrics' } }
            function Get-CimInstance { @{ Name = 'metrics'; StartName = 'LocalSystem'; StartMode = 'Auto' } }
            function Get-ItemProperty { @{ DelayedAutoStart = 0 } }

            """;
        var check = WindowsOsCommands.CheckServiceSettings(new WindowsServiceSpec("metrics", account,
            WindowsServiceStartupType.Automatic));
        await using var shell = StartShell(ShellKind.Pwsh);

        var result = await shell.ExecuteAsync(check with { Script = mockService + check.Script });

        if (expectedStatus is null)
        {
            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("The service account requires credentials.", result.StandardError);
        }
        else
        {
            Assert.Equal(0, result.ExitCode);
            Assert.Equal(expectedStatus, result.StandardOutput.Trim());
        }
    }

    private static bool ExecutableAvailable(string name)
    {
        var file = OperatingSystem.IsWindows() ? name + ".exe" : name;
        return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Any(directory => File.Exists(Path.Combine(directory, file)));
    }

    internal static PersistentShellChannel StartShell(ShellKind shell, Action<ReadOnlyMemory<byte>>? beforeWrite = null)
    {
        var start = new ProcessStartInfo(shell == ShellKind.Pwsh ? "pwsh" : "/bin/sh")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        if (shell == ShellKind.Pwsh)
        {
            foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", "-" })
                start.ArgumentList.Add(argument);
        }
        return new PersistentShellChannel(new ProcessStream(Process.Start(start)!, beforeWrite), shell);
    }

    private sealed class ProcessStream(Process process, Action<ReadOnlyMemory<byte>>? beforeWrite) : Stream
    {
        private readonly Stream _input = process.StandardInput.BaseStream;
        private readonly Stream _output = process.StandardOutput.BaseStream;
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => _output.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            _output.ReadAsync(buffer, token);
        public override void Write(byte[] buffer, int offset, int count) => _input.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            beforeWrite?.Invoke(buffer);
            return _input.WriteAsync(buffer, token);
        }
        public override void Flush() => _input.Flush();
        public override Task FlushAsync(CancellationToken token) => _input.FlushAsync(token);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _input.Dispose();
                if (!process.WaitForExit(1000))
                    process.Kill(entireProcessTree: true);
                _output.Dispose();
                process.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
