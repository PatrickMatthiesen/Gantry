using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Transport.WinRm;
using Xunit;

namespace Gantry.Tests;

public sealed class WinRmFileCommandTests
{
    private const string Directory = @"'C:\app\.gantry-1719d483585748e3be6fcb3bb02ab679'";
    private const string Source = @"'C:\app\.gantry-1719d483585748e3be6fcb3bb02ab679\file'";
    private const string Destination = @"'C:\app\config'";

    [Fact]
    public void BackupAndCleanupUseTheSameKnownPrivateDirectory()
    {
        var publication = WinRmTargetSession.WindowsPublishCommand(Source, Destination,
            new FileRevision(new string('a', 64)), backup: true).Script;
        var cleanup = WinRmTargetSession.DeleteStagedFileCommand(Directory).Script;

        Assert.Contains("$backupDirectory = [IO.Path]::GetDirectoryName($source)", publication);
        Assert.Contains("Assert-GantryStageDirectory $backupDirectory", publication);
        Assert.Contains("Walk-GantryDirectory $backupDirectory $false", publication);
        Assert.Contains("Walk-GantryDirectory $parent $false", publication);
        Assert.Contains("[IO.Path]::GetPathRoot($source), [IO.Path]::GetPathRoot($destination)", publication);
        Assert.Contains("[IO.Path]::Combine($backupDirectory, 'backup')", publication);
        Assert.Contains("[IO.File]::Copy($destination, $backupStage, $false)", publication);
        Assert.DoesNotContain(".gantry-backup-", publication);
        Assert.DoesNotContain("CreatePrivateDirectory($backupDirectory", publication);
        Assert.DoesNotContain("[IO.Directory]::Delete($backupDirectory", publication);
        Assert.True(publication.IndexOf("Get-FileHash", StringComparison.Ordinal) <
            publication.IndexOf("[IO.File]::Copy($destination", StringComparison.Ordinal));
        Assert.True(publication.IndexOf("::Move($backupStage, $backup, 1)", StringComparison.Ordinal) <
            publication.IndexOf("::Move($source, $destination, 1)", StringComparison.Ordinal));

        Assert.Contains("$directory = Get-GantryFullPath " + Directory, cleanup);
        Assert.Contains("Assert-GantryStageDirectory $directory", cleanup);
        Assert.Contains("Walk-GantryDirectory $directory $false", cleanup);
        Assert.Contains("[IO.Path]::Combine($directory, 'file')", cleanup);
        Assert.Contains("[IO.Path]::Combine($directory, 'backup')", cleanup);
        Assert.Contains("[IO.FileAttributes]::ReparsePoint", cleanup);
        Assert.Contains("$backupItem.IsReadOnly = $false", cleanup);
        Assert.Contains("$fileItem.IsReadOnly = $false", cleanup);
        Assert.Contains("[IO.File]::Delete($backupStage)", cleanup);
        Assert.Contains("[IO.File]::Delete($file)", cleanup);
        Assert.Contains("[IO.Directory]::Delete($directory, $false)", cleanup);
        Assert.DoesNotContain("Remove-Item", cleanup);
    }

    [WinRmPowerShellFact]
    public async Task BackupAndCleanupScriptsParseInPowerShell()
    {
        await using var shell = TransportFileRegressionTests.StartShell(ShellKind.Pwsh);
        foreach (var script in new[]
        {
            WinRmTargetSession.WindowsPublishCommand(Source, Destination, null, backup: true).Script,
            WinRmTargetSession.DeleteStagedFileCommand(Directory).Script
        })
        {
            var result = await shell.ExecuteAsync(new ShellCommand(
                $"[void][scriptblock]::Create({ShellProtocol.QuotePowerShell(script)})"));
            Assert.Equal(0, result.ExitCode);
        }
    }

    [Fact]
    public async Task OversizedContentIsRejectedBeforeAnyFileChannelIsCreated()
    {
        var clients = 0;
        await using var session = new WinRmTargetSession(new TargetHost("test", "localhost", TargetOs.Windows),
            new Uri("https://localhost:5986/wsman"),
            () =>
            {
                Assert.Equal(1, ++clients);
                return new HttpClient();
            },
            _ => throw new InvalidOperationException("Unexpected reconnect."));
        var content = new byte[WinRmTargetSession.MaxFileSize + 1];

        var stage = await Assert.ThrowsAsync<IOException>(() =>
            session.StageFileAsync(@"relative\stage", content).AsTask());
        var write = await Assert.ThrowsAsync<IOException>(() =>
            session.WriteFileAsync("relative", content).AsTask());

        Assert.Equal("WinRM file exceeds the configured size limit.", stage.Message);
        Assert.Equal(stage.Message, write.Message);
        Assert.Equal(1, clients);
    }

    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"C:\app\.")]
    public async Task FilePathMustNameAFile(string path)
    {
        await using var session = new WinRmTargetSession(new TargetHost("test", "localhost", TargetOs.Windows),
            new Uri("https://localhost:5986/wsman"), () => new HttpClient(),
            _ => throw new InvalidOperationException("Unexpected reconnect."));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            session.GetFileStagePathAsync(path, Guid.NewGuid()).AsTask());
    }

    [Fact]
    public async Task BackupRequiresAResolvedPrivateStagePath()
    {
        var clients = 0;
        await using var session = new WinRmTargetSession(new TargetHost("test", "localhost", TargetOs.Windows),
            new Uri("https://localhost:5986/wsman"),
            () =>
            {
                Assert.Equal(1, ++clients);
                return new HttpClient();
            },
            _ => throw new InvalidOperationException("Unexpected reconnect."));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            session.PublishStagedFileAsync(@"C:\app\ordinary\file", @"C:\app\config", null, backup: true).AsTask());
        Assert.Equal(1, clients);
    }
}
