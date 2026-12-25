using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Gantry.Cli;

internal static class WindowsUpdate
{
    private const string StagePrefix = ".gantry-update-";
    private const string HelperPrefix = ".gantry-update-helper-";
    private const string Ready = "gantry-update-ready";
    private const string Committed = "gantry-update-committed";
    private const string ErrorSuffix = ".exe.error.log";
    private const uint ReplaceExisting = 0x1;
    private static readonly byte[] Commit = [1];
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ParentExitTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan RetryTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(750);
    private const FileAttributes NonRegular = FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device;

    // The caller must preserve the stage on success or HandoffUnconfirmedException.
    internal static async Task ScheduleAsync(string destination, string stagedPath, byte[] originalHash,
        Version version, bool hasTemplateBundle, FileStream updateLock, CancellationToken cancellationToken)
    {
        var installedPath = GetInstalledPath();
        var directory = Path.GetDirectoryName(installedPath)!;
        if (!SamePath(destination, installedPath) || !SamePath(CanonicalProcessPath(Environment.ProcessPath), installedPath)
            || !SamePath(Path.GetDirectoryName(stagedPath), directory)
            || !HasUpdateName(Path.GetFileName(stagedPath), StagePrefix, ".staged")
            || originalHash.Length != SHA256.HashSizeInBytes)
        {
            throw new IOException("The Windows update requires the installed Gantry executable and a staged file beside it.");
        }

        var stagedHash = await HashAsync(stagedPath, cancellationToken);

        var id = Guid.NewGuid().ToString("N");
        var helperName = HelperPrefix + id + ".exe";
        var helperPath = Path.Combine(directory, helperName);
        var errorPath = Path.Combine(directory, HelperPrefix + id + ErrorSuffix);
        var created = false;
        var commitAttempted = false;
        try
        {
            using (var source = OpenRegularFile(installedPath))
            {
                var currentHash = await SHA256.HashDataAsync(source, cancellationToken);
                if (!originalHash.AsSpan().SequenceEqual(currentHash))
                    throw new IOException("The installed Gantry executable changed before the update was scheduled.");

                source.Position = 0;
                using var copy = new FileStream(helperPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                created = true;
                await source.CopyToAsync(copy, cancellationToken);
            }

            using var pipe = new NamedPipeServerStream(PipeName(id), PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var current = Process.GetCurrentProcess();
            var start = new ProcessStartInfo(helperPath)
            {
                UseShellExecute = false,
                StartDetached = true,
                InheritedHandles = [updateLock.SafeFileHandle],
                WorkingDirectory = directory,
            };
            foreach (var arg in new[]
            {
                "--apply-staged-update", helperName, Path.GetFileName(stagedPath),
                current.Id.ToString(CultureInfo.InvariantCulture),
                current.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture),
                Convert.ToHexString(originalHash), Convert.ToHexString(stagedHash), version.ToString(),
                hasTemplateBundle ? "1" : "0",
            })
            {
                start.ArgumentList.Add(arg);
            }

            using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            startup.CancelAfter(StartupTimeout);
            using var helper = Process.Start(start) ?? throw new IOException("Could not start the Windows update helper.");
            try
            {
                var connect = pipe.WaitForConnectionAsync(startup.Token);
                var exited = helper.WaitForExitAsync(startup.Token);
                if (await Task.WhenAny(connect, exited) == exited && !pipe.IsConnected)
                {
                    await exited;
                    throw new IOException($"The Windows update helper exited before connecting (exit code {helper.ExitCode}).");
                }

                await connect;
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                var response = await reader.ReadLineAsync(startup.Token);
                if (response != Ready)
                    throw new IOException(response ?? "The Windows update helper exited before acknowledging the update.");

                startup.Token.ThrowIfCancellationRequested();
                // Delivery can race a pipe error or timeout. Preserve the stage from
                // this point and give the helper a bounded window to confirm receipt.
                commitAttempted = true;
                using var confirmation = new CancellationTokenSource(StartupTimeout);
                await pipe.WriteAsync(Commit, confirmation.Token);
                if (await reader.ReadLineAsync(confirmation.Token) != Committed)
                    throw new IOException("The Windows update helper did not acknowledge the commit.");
            }
            catch (Exception exception) when (commitAttempted &&
                exception is IOException or OperationCanceledException)
            {
                throw new HandoffUnconfirmedException(errorPath, exception);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new IOException("The Windows update helper timed out during startup.");
            }
            finally
            {
                startup.Cancel();
                if (!commitAttempted)
                    TryStopHelper(helper);
            }
        }
        catch (Win32Exception exception)
        {
            throw new IOException($"Could not start the Windows update helper: {exception.Message}", exception);
        }
        finally
        {
            if (created && !commitAttempted)
                TryDeleteUpdateFile(helperPath);
        }
    }

    internal sealed class HandoffUnconfirmedException(string errorPath, Exception cause)
        : IOException($"Could not confirm the Windows update handoff. The helper may still apply the update. " +
            $"Check the installed version after this command exits. If the update fails, see '{errorPath}'.", cause);

    internal static async Task<int> RunHelperAsync(string[] helperArgs, CancellationToken cancellationToken)
    {
        string? errorPath = null;
        string? stagedPath = null;
        Version? version = null;
        var committed = false;
        try
        {
            if (helperArgs is not [var helperName, var stageName, var pid, var start, var original, var staged, var release, var templates]
                || !HasUpdateName(helperName, HelperPrefix, ".exe")
                || !HasUpdateName(stageName, StagePrefix, ".staged")
                || !int.TryParse(pid, NumberStyles.None, CultureInfo.InvariantCulture, out var parentId)
                || parentId <= 0 || parentId == Environment.ProcessId
                || !long.TryParse(start, NumberStyles.None, CultureInfo.InvariantCulture, out var parentStart)
                || original.Length != SHA256.HashSizeInBytes * 2 || staged.Length != SHA256.HashSizeInBytes * 2
                || !Version.TryParse(release, out version)
                || templates is not ("0" or "1"))
            {
                throw new IOException("Invalid Windows update helper arguments.");
            }
            var hasTemplateBundle = templates == "1";

            var destination = GetInstalledPath();
            var directory = Path.GetDirectoryName(destination)!;
            if (!SamePath(CanonicalProcessPath(Environment.ProcessPath), Path.Combine(directory, helperName)))
                throw new IOException("The Windows update helper must run from the Gantry installation directory.");

            var originalHash = Convert.FromHexString(original);
            var stagedHash = Convert.FromHexString(staged);
            stagedPath = Path.Combine(directory, stageName);
            var id = helperName.Substring(HelperPrefix.Length, 32);
            EnsureRegularFile(Path.Combine(directory, helperName));

            using var parent = Process.GetProcessById(parentId);
            using (var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            using (var pipe = new NamedPipeClientStream(".", PipeName(id), PipeDirection.InOut,
                       PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
            {
                startup.CancelAfter(StartupTimeout);
                await pipe.ConnectAsync(startup.Token);
                try
                {
                    // Take a handle before acknowledging so waiting cannot target a reused PID.
                    _ = parent.SafeHandle;
                    if (parent.StartTime.ToUniversalTime().Ticks != parentStart
                        || !SamePath(CanonicalProcessPath(parent.MainModule?.FileName), destination))
                    {
                        throw new IOException("The Windows update requester is not the installed Gantry process.");
                    }
                }
                catch (Exception exception) when (exception is IOException or InvalidOperationException or Win32Exception)
                {
                    await WriteLineAsync(pipe, $"The Windows update helper could not identify its parent: {exception.Message}",
                        startup.Token);
                    return 1;
                }

                errorPath = Path.Combine(directory, HelperPrefix + id + ErrorSuffix);
                await WriteLineAsync(pipe, Ready, startup.Token);
                var commit = new byte[Commit.Length];
                await pipe.ReadExactlyAsync(commit, startup.Token);
                if (!commit.AsSpan().SequenceEqual(Commit))
                    throw new IOException("The Windows update requester did not commit the handoff.");
                committed = true;
                await WriteLineAsync(pipe, Committed, startup.Token);
            }

            using (var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                wait.CancelAfter(ParentExitTimeout);
                try
                {
                    await parent.WaitForExitAsync(wait.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new IOException("The Gantry update requester did not exit within two minutes.");
                }
            }

            await ReplaceAsync(destination, stagedPath, originalHash, stagedHash, cancellationToken);
            stagedPath = null;
            if (hasTemplateBundle)
            {
                // Warm the template cache using the newly installed executable; keep failures non-fatal.
                try
                {
                    await UpdateCommand.TryWarmTemplateCacheAsync(destination, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // The executable has already been replaced; exit cleanly.
                }
            }
            return 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
            or InvalidOperationException or Win32Exception or FormatException or OperationCanceledException)
        {
            var message = $"Gantry could not apply the scheduled Windows update. {exception.Message}";
            if (errorPath is not null)
                TryWriteError(errorPath, $"Update to {version}, staged at '{stagedPath}'. {message}");
            Console.Error.WriteLine(message);
            return 1;
        }
        finally
        {
            if (committed && stagedPath is not null)
                TryDeleteUpdateFile(stagedPath);
        }
    }

    private static void TryStopHelper(Process helper)
    {
        try
        {
            if (!helper.HasExited)
                helper.Kill();
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
        {
            // Closing the pipe also tells the helper that no commit will arrive.
        }
    }

    private static async Task ReplaceAsync(string destination, string stagedPath, byte[] originalHash,
        byte[] stagedHash, CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                ValidateInstallDirectory(Path.GetDirectoryName(destination)!);
                using (var stage = OpenRegularFile(stagedPath))
                using (var installed = OpenRegularFile(destination))
                {
                    await VerifyAsync(stage, stagedHash, "staged", cancellationToken);
                    await VerifyAsync(installed, originalHash, "installed", cancellationToken);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException &&
                IsRetryableFileError(exception.HResult & 0xffff) && elapsed.Elapsed < RetryTimeout)
            {
                // A process such as a scanner can hold either file open for a short time.
                await Task.Delay(RetryInterval, cancellationToken);
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            // Both names are in the same directory. Omit COPY_ALLOWED to require one rename.
            if (MoveFileEx(stagedPath, destination, ReplaceExisting))
                return;

            var error = Marshal.GetLastPInvokeError();
            if (!IsRetryableFileError(error) || elapsed.Elapsed >= RetryTimeout)
            {
                var cause = new Win32Exception(error);
                throw new IOException($"Could not replace '{destination}' with '{stagedPath}': {cause.Message}", cause);
            }
            await Task.Delay(RetryInterval, cancellationToken);
        }
    }

    private static bool IsRetryableFileError(int error) => error is 5 or 32 or 33;

    private static async Task VerifyAsync(FileStream file, byte[] expectedHash, string description,
        CancellationToken cancellationToken)
    {
        var hash = await SHA256.HashDataAsync(file, cancellationToken);
        if (!hash.AsSpan().SequenceEqual(expectedHash))
            throw new IOException($"The {description} Gantry executable changed after scheduling. Run 'gantry update' again.");
    }

    private static async Task<byte[]> HashAsync(string path, CancellationToken cancellationToken)
    {
        using var file = OpenRegularFile(path);
        return await SHA256.HashDataAsync(file, cancellationToken);
    }

    private static FileStream OpenRegularFile(string path)
    {
        EnsureRegularFile(path);
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    private static void EnsureRegularFile(string path)
    {
        if ((File.GetAttributes(path) & NonRegular) != 0)
            throw new IOException($"Expected a regular file at '{path}'.");
    }

    private static void ValidateInstallDirectory(string path)
    {
        for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
        {
            if ((File.GetAttributes(directory.FullName) & (FileAttributes.Directory | FileAttributes.ReparsePoint))
                != FileAttributes.Directory)
            {
                throw new IOException($"Expected a regular directory at '{directory.FullName}'.");
            }
        }
    }

    internal static string GetInstalledPath()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new IOException("The Windows update helper requires Windows x64.");

        var localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        if (localAppData is null || !Path.IsPathFullyQualified(localAppData))
            localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!Path.IsPathFullyQualified(localAppData))
            throw new IOException("The Windows Local Application Data directory is unavailable.");

        var installed = new FileInfo(Path.Combine(localAppData, "Gantry", "bin", "gantry.exe"));
        var canonical = UpdateCommand.ResolveParentLinks(installed);
        ValidateInstallDirectory(Path.GetDirectoryName(canonical)!);
        return canonical;
    }

    internal static string? CanonicalProcessPath(string? path)
    {
        if (path is null || !Path.IsPathFullyQualified(path))
            return null;

        var file = new FileInfo(path);
        return UpdateCommand.ResolveParentLinks(file.ResolveLinkTarget(returnFinalTarget: true) ?? file);
    }

    private static bool SamePath(string? first, string second) =>
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    private static bool HasUpdateName(string name, string prefix, string suffix) =>
        name.Length == prefix.Length + 32 + suffix.Length
        && name.StartsWith(prefix, StringComparison.Ordinal)
        && name.EndsWith(suffix, StringComparison.Ordinal)
        && Guid.TryParseExact(name.AsSpan(prefix.Length, 32), "N", out _);

    private static string PipeName(string id) => "gantry-update-" + id;

    private static ValueTask WriteLineAsync(Stream stream, string message, CancellationToken cancellationToken) =>
        stream.WriteAsync(Encoding.UTF8.GetBytes(message + "\n"), cancellationToken);

    // The caller must hold the update lock and call this before creating a new stage.
    internal static void CleanPreviousUpdates(string destination)
    {
        try
        {
            var directory = Path.GetDirectoryName(destination)!;
            ValidateInstallDirectory(directory);
            var mayHaveActiveHelper = false;
            foreach (var path in Directory.EnumerateFiles(directory, HelperPrefix + "*.exe"))
            {
                if (HasUpdateName(Path.GetFileName(path), HelperPrefix, ".exe") && !TryDeleteUpdateFile(path))
                    mayHaveActiveHelper = true;
            }
            // Earlier helpers can keep running after releasing the caller's lock.
            // Windows will deny deleting their executable while they are active.
            if (mayHaveActiveHelper)
                return;

            foreach (var path in Directory.EnumerateFiles(directory, StagePrefix + "*"))
            {
                var name = Path.GetFileName(path);
                if (HasUpdateName(name, HelperPrefix, ErrorSuffix) || HasUpdateName(name, StagePrefix, ".staged"))
                    TryDeleteUpdateFile(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Cleanup is best effort.
        }
    }

    private static bool TryDeleteUpdateFile(string path)
    {
        try
        {
            ValidateInstallDirectory(Path.GetDirectoryName(path)!);
            EnsureRegularFile(path);
            File.Delete(path);
            return true;
        }
        catch (FileNotFoundException)
        {
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryWriteError(string path, string message)
    {
        try
        {
            ValidateInstallDirectory(Path.GetDirectoryName(path)!);
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(file);
            writer.WriteLine(message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The helper also reports the failure on stderr if available.
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string existingFile, string replacementPath, uint flags);
}
