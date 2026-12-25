using System.Security.Cryptography;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Transport.Ssh;
using Xunit;

namespace Gantry.Tests;

public sealed class SshFilesystemCommandsTests
{
    [Fact]
    public async Task LinuxFileDeletionRejectsDirectoriesAndUnlinksDanglingAndDirectorySymlinks()
    {
        if (!OperatingSystem.IsLinux())
            return;
        using var temp = new TemporaryDirectory();
        var file = Path.Combine(temp.Path, "file ' name");
        var directory = Path.Combine(temp.Path, "directory");
        var link = Path.Combine(temp.Path, "directory link");
        var dangling = Path.Combine(temp.Path, "dangling link");
        Directory.CreateDirectory(directory);
        File.WriteAllText(file, "old");
        File.WriteAllText(Path.Combine(directory, "child"), "keep");
        Directory.CreateSymbolicLink(link, directory);
        File.CreateSymbolicLink(dangling, "missing");
        await using var session = LinuxSession();

        var shared = Directory.CreateDirectory(Path.Combine(temp.Path, "shared")).FullName;
        File.SetUnixFileMode(shared, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);
        var sharedFile = Path.Combine(shared, "file");
        File.WriteAllText(sharedFile, "keep");

        foreach (var apply in new[] { false, true })
        {
            await Assert.ThrowsAsync<IOException>(() => session.DeleteFileAsync(sharedFile, apply).AsTask());
            Assert.True(File.Exists(sharedFile));
            await Assert.ThrowsAsync<IOException>(() => session.DeleteFileAsync(directory, apply).AsTask());
            await Assert.ThrowsAsync<IOException>(() =>
                session.DeleteFileAsync(Path.Combine(link, "child"), apply).AsTask());
            await Assert.ThrowsAsync<IOException>(() => session.DeleteFileAsync(link + "/", apply).AsTask());
            Assert.False(await session.DeleteFileAsync(Path.Combine(temp.Path, "absent", "file"), apply));
        }

        foreach (var path in new[] { file, link, dangling })
        {
            Assert.True(await session.DeleteFileAsync(path, apply: false));
            Assert.NotNull(await session.StatAsync(path));
            Assert.True(await session.DeleteFileAsync(path, apply: true));
            Assert.Null(await session.StatAsync(path));
            Assert.False(await session.DeleteFileAsync(path, apply: true));
        }
        Assert.Equal("keep", File.ReadAllText(Path.Combine(directory, "child")));
    }

    [Fact]
    public async Task LinuxDirectoryWalkRejectsLinksAndCreatesMissingParentsOnlyOnApply()
    {
        if (!OperatingSystem.IsLinux())
            return;
        using var temp = new TemporaryDirectory();
        var parent = Path.Combine(temp.Path, "first ' level");
        var child = Path.Combine(parent, "second");
        var conflict = Path.Combine(temp.Path, "link");
        Directory.CreateSymbolicLink(conflict, temp.Path);
        await using var session = LinuxSession();

        Assert.True(await session.EnsureDirectoryAsync(child, apply: false));
        Assert.False(Directory.Exists(parent));
        Assert.True(await session.EnsureDirectoryAsync(child, apply: true));
        Assert.True(Directory.Exists(child));
        Assert.False(await session.EnsureDirectoryAsync(child, apply: true));

        await Assert.ThrowsAsync<IOException>(() =>
            session.EnsureDirectoryAsync(Path.Combine(conflict, "new"), apply: true).AsTask());
        Assert.False(Directory.Exists(Path.Combine(temp.Path, "new")));
        await Assert.ThrowsAsync<IOException>(() =>
            session.EnsureDirectoryAsync(conflict, apply: false).AsTask());
        File.WriteAllText(Path.Combine(child, "file"), "original");
        await Assert.ThrowsAsync<IOException>(() =>
            session.EnsureDirectoryAsync(Path.Combine(child, "file"), apply: true).AsTask());
    }

    [Fact]
    public async Task LinuxDirectoryPreflightRefusesExplicitOwnerUnderSharedParent()
    {
        if (!OperatingSystem.IsLinux())
            return;
        using var temp = new TemporaryDirectory();
        var shared = Path.Combine(temp.Path, "shared");
        Directory.CreateDirectory(shared);
        File.SetUnixFileMode(shared, (UnixFileMode)Convert.ToInt32("1777", 8));
        var child = Path.Combine(shared, "child");
        var access = new PosixFileAccess("requested-owner", null, UnixFileMode.UserRead);
        await using var session = LinuxSession();

        foreach (var apply in new[] { false, true })
        {
            var error = await Assert.ThrowsAsync<IOException>(() =>
                session.EnsureDirectoryAsync(child, apply, access: access).AsTask());
            Assert.Contains("shared writable parent", error.Message);
            Assert.False(Directory.Exists(child));
        }

        Assert.True(await session.EnsureDirectoryAsync(child, apply: true));
        Assert.True(await session.EnsureDirectoryAsync(Path.Combine(child, "nested"), apply: false, access: access));
        foreach (var apply in new[] { false, true })
        {
            await Assert.ThrowsAsync<IOException>(() =>
                session.EnsureDirectoryAsync(child, apply, access: access).AsTask());
            Assert.True(Directory.Exists(child));
        }
    }

    [Fact]
    public async Task LinuxDirectoryWalkClearsGroupAndOtherWriteBits()
    {
        if (!OperatingSystem.IsLinux())
            return;
        using var temp = new TemporaryDirectory();
        await using var shell = TransportFileRegressionTests.StartShell(ShellKind.Sh);
        Assert.Equal(0, (await shell.ExecuteAsync(new ShellCommand("umask 000"))).ExitCode);
        var parent = Path.Combine(temp.Path, "parent");
        var child = Path.Combine(parent, "child");
        Assert.Equal(0, (await shell.ExecuteAsync(SshTargetSession.LinuxDirectoryCommand(child, true))).ExitCode);
        foreach (var path in new[] { parent, child })
            Assert.Equal((UnixFileMode)0, File.GetUnixFileMode(path) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite));
    }

    [Fact]
    public async Task LinuxDirectoryAndSymlinkPlanRejectUntrustedParents()
    {
        if (!OperatingSystem.IsLinux())
            return;
        using var temp = new TemporaryDirectory();
        var shared = Path.Combine(temp.Path, "shared");
        Directory.CreateDirectory(shared);
        File.SetUnixFileMode(shared, (UnixFileMode)Convert.ToInt32("0777", 8));
        await using var session = LinuxSession();
        var child = Path.Combine(shared, "child");
        foreach (var apply in new[] { false, true })
        {
            await Assert.ThrowsAsync<IOException>(() => session.EnsureDirectoryAsync(child, apply).AsTask());
            await Assert.ThrowsAsync<IOException>(() => session.EnsureSymlinkAsync(child, "target", apply).AsTask());
        }
        Assert.Empty(Directory.GetFileSystemEntries(shared));
    }

    [Fact]
    public async Task LinuxSymlinkComparesDanglingTargetAndRejectsRegularFiles()
    {
        if (!OperatingSystem.IsLinux())
            return;
        using var temp = new TemporaryDirectory();
        var path = Path.Combine(temp.Path, "link ' name");
        const string target = "missing ' target";
        await using var session = LinuxSession();

        var missingParent = Path.Combine(temp.Path, "absent", "link");
        var missing = await Assert.ThrowsAsync<IOException>(() =>
            session.EnsureSymlinkAsync(missingParent, target, apply: false).AsTask());
        Assert.Contains("parent must exist", missing.Message);
        Assert.True(await session.EnsureSymlinkAsync(missingParent, target, apply: false, allowMissingParent: true));
        await Assert.ThrowsAsync<IOException>(() =>
            session.EnsureSymlinkAsync(missingParent, target, apply: true, allowMissingParent: true).AsTask());
        Assert.False(Directory.Exists(Path.GetDirectoryName(missingParent)));
        Assert.True(await session.EnsureSymlinkAsync(path, target, apply: false));
        Assert.True(await session.EnsureSymlinkAsync(path, target, apply: true));
        Assert.Equal(target, new FileInfo(path).LinkTarget);
        Assert.False(await session.EnsureSymlinkAsync(path, target, apply: false));
        Assert.True(await session.EnsureSymlinkAsync(path, "different", apply: true));
        Assert.Equal("different", new FileInfo(path).LinkTarget);

        var regular = Path.Combine(temp.Path, "regular");
        File.WriteAllText(regular, "original");
        await Assert.ThrowsAsync<IOException>(() => session.EnsureSymlinkAsync(regular, target, apply: true).AsTask());
        Assert.Equal("original", File.ReadAllText(regular));
    }

    [Fact]
    public async Task LinuxBackupChecksRevisionAndRejectsLinkWithoutChangingReferent()
    {
        if (!OperatingSystem.IsLinux())
            return;
        using var temp = new TemporaryDirectory();
        var path = Path.Combine(temp.Path, "live");
        var backup = path + ".bak";
        File.WriteAllText(path, "original");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.GroupRead);
        await using var session = LinuxSession();
        var stage = await session.GetFileStagePathAsync(path, Guid.NewGuid());
        await session.StageFileAsync(stage, "replacement"u8.ToArray());
        try
        {
            Assert.False(await session.PublishStagedFileAsync(stage, path, new FileRevision(null), backup: true));
            Assert.False(File.Exists(backup));

            var referent = Path.Combine(temp.Path, "referent");
            File.WriteAllText(referent, "untouched");
            File.CreateSymbolicLink(backup, referent);
            var expected = new FileRevision(Convert.ToHexString(SHA256.HashData("original"u8)));
            await Assert.ThrowsAsync<IOException>(() =>
                session.PublishStagedFileAsync(stage, path, expected, backup: true).AsTask());
            Assert.Equal("original", File.ReadAllText(path));
            Assert.Equal("untouched", File.ReadAllText(referent));
            Assert.Equal(referent, new FileInfo(backup).LinkTarget);

            File.Delete(backup);
            Assert.True(await session.PublishStagedFileAsync(stage, path, expected, backup: true));
            Assert.Equal("original", File.ReadAllText(backup));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.GroupRead, File.GetUnixFileMode(backup));
            Assert.Equal("replacement", File.ReadAllText(path));
            Assert.Empty(Directory.GetDirectories(temp.Path, ".gantry-backup.*"));
        }
        finally
        {
            await session.DeleteStagedFileAsync(stage);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(23)]
    public async Task WindowsValidationUsesChildExitCodeEvenWithDiagnosticStderr(int exitCode)
    {
        if (!PowerShellAvailable())
            return;
        await using var shell = TransportFileRegressionTests.StartShell(ShellKind.Pwsh);
        const string path = "file's name; $(echo bad)";
        var template = $"Write-Output %s ; [Console]::Error.WriteLine('diagnostic'); exit {exitCode}";
        var result = await shell.ExecuteAsync(SshTargetSession.ValidationCommand(path, template, TargetOs.Windows));
        Assert.Equal(exitCode, result.ExitCode);
        Assert.Contains(path, result.StandardOutput);
        Assert.Contains("diagnostic", result.StandardOutput);
        Assert.Empty(result.StandardError);

        var nativeValidator = OperatingSystem.IsWindows()
            ? $"""Write-Output %s ; cmd.exe /d /c "echo native-diagnostic 1>&2& exit /b {exitCode}" """
            : $"Write-Output %s ; sh -c 'echo native-diagnostic >&2; exit {exitCode}'";
        var nativeResult = await shell.ExecuteAsync(SshTargetSession.ValidationCommand(path, nativeValidator, TargetOs.Windows));
        Assert.Equal(exitCode, nativeResult.ExitCode);
        Assert.Contains("native-diagnostic", nativeResult.StandardOutput);
        Assert.Empty(nativeResult.StandardError);
        Assert.Equal(0, (await shell.ExecuteAsync(new ShellCommand("'ok'"))).ExitCode);

        // Ordinary shell commands still treat diagnostic native stderr as failure.
        var native = OperatingSystem.IsWindows()
            ? """cmd.exe /d /c "echo generic-error 1>&2" """
            : """sh -c 'echo generic-error >&2' """;
        var generic = await shell.ExecuteAsync(new ShellCommand(native));
        Assert.NotEqual(0, generic.ExitCode);
        Assert.Contains("generic-error", generic.StandardError);
    }

    [Theory]
    [InlineData(TargetOs.Linux, ShellKind.Sh, "echo %s", "sh -e -c")]
    [InlineData(TargetOs.Windows, ShellKind.Pwsh, "Write-Output %s", "-EncodedCommand")]
    public async Task ValidationPassesPathAsDataAndCapturesFailure(TargetOs os, ShellKind shellKind, string template,
        string isolation)
    {
        const string path = "file's name; $(echo bad)";
        var command = SshTargetSession.ValidationCommand(path, template, os);
        Assert.Contains(isolation, command.Script);
        Assert.DoesNotContain(path, command.Script);
        Assert.Equal(path, command.Environment!["GANTRY_VALIDATION_PATH"]);

        if (shellKind == ShellKind.Sh && !OperatingSystem.IsLinux())
            return;
        if (shellKind == ShellKind.Pwsh && !PowerShellAvailable())
            return;
        await using var shell = TransportFileRegressionTests.StartShell(shellKind);
        var result = await shell.ExecuteAsync(command);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(path, result.StandardOutput.Trim());

        var failure = shellKind == ShellKind.Sh
            ? "test -n %s ; exit 23"
            : OperatingSystem.IsWindows() ? "Write-Output %s ; cmd.exe /d /c 'exit /b 23'" :
                "Write-Output %s ; sh -c 'exit 23'";
        var failed = await shell.ExecuteAsync(SshTargetSession.ValidationCommand(path, failure, os));
        Assert.Equal(23, failed.ExitCode);
        if (shellKind == ShellKind.Pwsh)
        {
            var terminated = await shell.ExecuteAsync(SshTargetSession.ValidationCommand(path,
                "Write-Output %s ; throw 'invalid'", os));
            Assert.NotEqual(0, terminated.ExitCode);
        }
        Assert.Equal(0, (await shell.ExecuteAsync(new ShellCommand(shellKind == ShellKind.Sh ? "true" : "'ok'"))).ExitCode);
    }

    [Theory]
    [InlineData("test '%s'")]
    [InlineData("test %s %s")]
    [InlineData("test prefix%s")]
    [InlineData("test %s/suffix")]
    public void ValidationRejectsNonStandaloneOrRepeatedPlaceholders(string template)
    {
        Assert.Throws<ArgumentException>(() => SshTargetSession.ValidationCommand("file", template, TargetOs.Linux));
        Assert.Throws<ArgumentException>(() => SshTargetSession.ValidationCommand("file", template, TargetOs.Windows));
    }

    [Fact]
    public void WindowsDirectoryAndSymlinkCommandsUseLiteralPathsAndGuardReparsePoints()
    {
        var path = ShellProtocol.QuotePowerShell(@"C:\parent's [name]\link");
        var directory = SshTargetSession.WindowsDirectoryCommand(path, false).Script;
        Assert.Contains(path, directory);
        Assert.Contains("Get-Item -LiteralPath", directory);
        Assert.Contains("ReparsePoint", directory);
        Assert.Contains("Walk-GantryDirectory $path $false", directory);

        const string target = @"..\other's [target]";
        var symlink = SshTargetSession.WindowsSymlinkCommand(path, target, true).Script;
        Assert.Contains(ShellProtocol.QuotePowerShell(target), symlink);
        Assert.Contains("$item.LinkType -ne 'SymbolicLink'", symlink);
        Assert.Contains("CreateSymbolicLinkW", symlink);
        Assert.Contains("::CreateLink($path, $target, $isDirectory)", symlink);
        var plan = SshTargetSession.WindowsSymlinkCommand(path, target, false).Script;
        foreach (var command in new[] { symlink, plan })
        {
            Assert.Contains("StringComparison]::Ordinal", command);
            Assert.Contains("$global:LASTEXITCODE = 48", command);
            Assert.Contains("$global:LASTEXITCODE = 47", command);
            Assert.DoesNotContain("DeleteLink", command);
            Assert.DoesNotContain("::Move(", command);
            Assert.Contains("-contains '..'", command);
            Assert.Contains("Get-GantryFullPath", command);
        }
        Assert.True(symlink.IndexOf("$global:LASTEXITCODE = 48", StringComparison.Ordinal) <
            symlink.IndexOf("::CreateLink($path", StringComparison.Ordinal));
        Assert.DoesNotContain("::CreateLink(", plan);
        Assert.Contains("'changed'; return",
            SshTargetSession.WindowsSymlinkCommand(path, target, false, allowMissingParent: true).Script);
        Assert.Contains("-contains '..'", directory);
        Assert.Throws<ArgumentException>(() => SshTargetSession.WindowsSymlinkCommand(path, "bad\ntarget", false));
        Assert.Throws<ArgumentException>(() => SshTargetSession.LinuxSymlinkCommand("/tmp/link", "bad\ntarget", false));
    }

    [Fact]
    public void WindowsBackupRunsAfterRevisionCheckAndBeforeAtomicPublication()
    {
        var command = SshTargetSession.WindowsPublishCommand("'C:\\stage\\file'", "'C:\\destination'",
            new FileRevision(new string('a', 64)), backup: true).Script;
        Assert.Contains("$destination + '.bak'", command);
        Assert.Contains("Assert-GantryBackupPath", command);
        Assert.Contains("CreatePrivateDirectory($backupDirectory", command);
        Assert.Contains("[IO.FileAttributes]::ReadOnly", command);
        Assert.Contains("Assert-GantryBackupPath $destination $true", command);
        Assert.Contains("Assert-GantryBackupPath $backup $false", command);
        Assert.Contains("Get-Acl -LiteralPath $destination -Audit", command);
        Assert.DoesNotContain("Set-Acl -LiteralPath $backupStage", command);
        Assert.Contains("::SetBackupSecurity($backupStage, $acl.GetSecurityDescriptorBinaryForm()", command);
        Assert.Contains("SetFileSecurity(path, information, descriptor.AddrOfPinnedObject())", command);
        Assert.Contains("owner | group | dacl", command);
        Assert.Contains("information |= sacl", command);
        Assert.Contains("Get-Acl -LiteralPath $backupStage -Audit", command);
        Assert.Contains("Equals($expectedAcl, $copiedAcl", command);
        Assert.Contains("$copiedSecurity.AreAccessRulesProtected -ne $acl.AreAccessRulesProtected", command);
        Assert.Contains("$copiedSecurity.AreAuditRulesProtected -ne $acl.AreAuditRulesProtected", command);
        Assert.Contains("$copiedItem.Attributes -ne $target.Attributes", command);
        Assert.Contains("$copiedItem.LastWriteTimeUtc -ne $target.LastWriteTimeUtc", command);
        Assert.True(command.IndexOf("::SetInheritedDacl($source", StringComparison.Ordinal) <
            command.IndexOf("CreatePrivateDirectory($backupDirectory", StringComparison.Ordinal));
        Assert.True(command.IndexOf("Equals($expectedAcl, $copiedAcl", StringComparison.Ordinal) <
            command.IndexOf("::Move($backupStage, $backup, 1)", StringComparison.Ordinal));
        Assert.True(command.IndexOf("$copiedItem.Attributes -ne $target.Attributes", StringComparison.Ordinal) <
            command.IndexOf("::Move($backupStage, $backup, 1)", StringComparison.Ordinal));
        Assert.True(command.IndexOf("Get-FileHash", StringComparison.Ordinal) <
            command.IndexOf("::Move($backupStage, $backup, 1)", StringComparison.Ordinal));
        Assert.True(command.IndexOf("::Move($backupStage, $backup, 1)", StringComparison.Ordinal) <
            command.IndexOf("::Move($source, $destination, 1)", StringComparison.Ordinal));
        Assert.DoesNotContain("$destination + '.bak'",
            SshTargetSession.WindowsPublishCommand("'C:\\stage\\file'", "'C:\\destination'", null).Script);
    }

    [Fact]
    public void WindowsPublicationsUseCommonDirectoryMutexForBackupAndDirectWrites()
    {
        var expected = new FileRevision(new string('a', 64));
        var backup = SshTargetSession.WindowsPublishCommand("'C:\\stage\\file'", "'C:\\app\\config'",
            expected, backup: true).Script;
        var direct = SshTargetSession.WindowsPublishCommand("'C:\\stage\\file'", "'C:\\app\\config.bak'",
            expected).Script;

        foreach (var command in new[] { backup, direct })
        {
            Assert.Contains("$parent = [IO.Path]::GetDirectoryName($destination)", command);
            Assert.Contains("GetBytes($parent.ToUpperInvariant())", command);
            Assert.Contains("Global\\Gantry.Directory.", command);
            Assert.DoesNotContain("GetBytes($destination.ToUpperInvariant())", command);
            Assert.True(command.IndexOf("$mutex.WaitOne", StringComparison.Ordinal) <
                command.IndexOf("Get-FileHash", StringComparison.Ordinal));
            Assert.True(command.IndexOf("::Move($source, $destination, 1)", StringComparison.Ordinal) <
                command.IndexOf("$mutex.ReleaseMutex()", StringComparison.Ordinal));
        }
        Assert.True(backup.IndexOf("::Move($backupStage, $backup, 1)", StringComparison.Ordinal) <
            backup.IndexOf("$mutex.ReleaseMutex()", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WindowsBackupNativeInteropCompilesInPowerShell()
    {
        if (!PowerShellAvailable())
            return;
        var script = SshTargetSession.WindowsPublishCommand("'C:\\stage\\file'", "'C:\\destination'",
            null, backup: true).Script;
        var start = script.IndexOf("Add-Type -TypeDefinition @'", StringComparison.Ordinal);
        var end = script.IndexOf("\n'@", start, StringComparison.Ordinal) + 3;
        Assert.True(start >= 0 && end > start);
        await using var shell = TransportFileRegressionTests.StartShell(ShellKind.Pwsh);
        var result = await shell.ExecuteAsync(new ShellCommand(script[start..end] +
            "\n[Gantry.AtomicFile].GetMethod('SetBackupSecurity').Name"));
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("SetBackupSecurity", result.StandardOutput.Trim());

        // Parse the whole generated script as well. None of its Windows calls run here.
        var parsed = await shell.ExecuteAsync(new ShellCommand(
            $"[void][scriptblock]::Create({ShellProtocol.QuotePowerShell(script)})"));
        Assert.Equal(0, parsed.ExitCode);
    }

    [WinRmPowerShellFact]
    public async Task WindowsFileDeletionScriptParsesAndNativeInteropCompiles()
    {
        var script = SshTargetSession.WindowsDeleteFileCommand("'C:\\directory\\file'", apply: true).Script;
        var guardStart = script.IndexOf("$requested = ", StringComparison.Ordinal);
        var guardEnd = script.IndexOf("$path = Get-GantryFullPath", guardStart, StringComparison.Ordinal);
        var nativeStart = script.IndexOf("Add-Type -TypeDefinition @'", StringComparison.Ordinal);
        var nativeEnd = script.IndexOf("\n'@", nativeStart, StringComparison.Ordinal) + 3;
        await using var shell = TransportFileRegressionTests.StartShell(ShellKind.Pwsh);

        var parsed = await shell.ExecuteAsync(new ShellCommand(
            $"[void][scriptblock]::Create({ShellProtocol.QuotePowerShell(script)})"));
        Assert.Equal(0, parsed.ExitCode);
        var native = await shell.ExecuteAsync(new ShellCommand(script[guardStart..guardEnd] +
            script[nativeStart..nativeEnd] + "\n[Gantry.FileRemoval].GetMethod('Check').Name"));
        Assert.Equal(0, native.ExitCode);
        Assert.Equal("Check", native.StandardOutput.Trim());
    }

    private static bool PowerShellAvailable() => (Environment.GetEnvironmentVariable("PATH") ?? "")
        .Split(Path.PathSeparator).Any(path => File.Exists(Path.Combine(path, OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh")));

    private static SshTargetSession LinuxSession() => new(new TargetHost("local", "localhost", TargetOs.Linux),
        TransportFileRegressionTests.StartShell(ShellKind.Sh), (_, _) => throw new NotSupportedException());

    private sealed class TemporaryDirectory : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("gantry-fs-test-");
        public string Path => _directory.FullName;
        public void Dispose() => _directory.Delete(recursive: true);
    }
}
