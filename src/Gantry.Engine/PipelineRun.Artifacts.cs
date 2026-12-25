using System.Text;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;

namespace Gantry.Engine;

internal sealed partial class PipelineRun
{
    private static string StagePath(string path) => $"{path}.gantry-{Guid.NewGuid():N}";

    private async Task<OperationResult> InstallArtifact(HostContext host, ArtifactSpec artifact, ValueRef<ChangeResult> output)
    {
        if (!PipelineChecker.ValidArtifactSpec(artifact))
            throw new StepException("ARTIFACT_SPEC", "The artifact requires an HTTP(S) source, destination and a pinned SHA-256 digest.");

        var separator = host.Os == TargetOs.Linux ? '/' : '\\';
        var destination = artifact.Destination.TrimEnd(host.Os == TargetOs.Linux ? ['/'] : ['/', '\\']);
        var receipt = $"{destination}{separator}{TargetCommands.ArtifactReceipt}";
        if (string.IsNullOrWhiteSpace(destination) || host.Os == TargetOs.Windows && destination.EndsWith(':'))
            throw new StepException("ARTIFACT_DESTINATION", "The artifact destination must name a file or directory below the root.");

        if (Planning && IsProvisional(host, destination))
        {
            host.Defer(output);
            return new OperationResult(PlanDisposition.Deferred, "Provisional artifact comparison.");
        }

        var digest = artifact.Extract
            ? await ReadReceipt(host, receipt).ConfigureAwait(false)
            : await ReadDigest(host, destination).ConfigureAwait(false);
        var changed = !DigestMatches(digest, artifact.Sha256);
        if (!changed)
            return SetChange(host, output, false);

        var archive = StagePath(destination);
        // Check the staging parent with the same guard used by cleanup before downloading or publishing.
        if (await host.ControlSession.DeleteFileAsync(archive, apply: false, cancellationToken).ConfigureAwait(false))
            throw new StepException("ARTIFACT_STAGE", "The artifact staging path is already occupied.");
        if (Planning)
            return SetChange(host, output, true);

        string? extracted = null;
        try
        {
            var download = TargetCommands.Download(host.Os, artifact.Source, archive);
            await DownloadWithRetry(host, download).ConfigureAwait(false);
            if (!DigestMatches(await ReadDigest(host, archive).ConfigureAwait(false), artifact.Sha256))
                throw new StepException("ARTIFACT_DIGEST", "The downloaded artifact did not match its pinned SHA-256 digest.");

            if (artifact.Extract)
            {
                extracted = StagePath(destination);
                await RunCommand(host, TargetCommands.Extract(host.Os, artifact, archive, extracted), "ARTIFACT_EXTRACT",
                    "Could not extract the verified artifact.").ConfigureAwait(false);
                await RunCommand(host, TargetCommands.PublishDirectory(host.Os, extracted, destination, StagePath(destination)),
                    "ARTIFACT_PUBLISH", "Could not publish the extracted artifact directory.").ConfigureAwait(false);
                extracted = null;
            }
            else
            {
                await host.ControlSession.AtomicReplaceAsync(archive, destination, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            try
            {
                if (extracted is not null)
                    await RunCommand(host, TargetCommands.RemoveDirectory(host.Os, extracted), "STAGE_CLEANUP",
                        "Could not remove the staged artifact directory.", CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                await host.ControlSession.DeleteFileAsync(archive, apply: true, CancellationToken.None).ConfigureAwait(false);
            }
        }
        return SetChange(host, output, true);
    }

    private async Task<string> ReadReceipt(HostContext host, string path) =>
        await host.ControlSession.ReadFileAsync(path, cancellationToken).ConfigureAwait(false) is { } data
            ? Encoding.ASCII.GetString(data.Span).Trim() : "";

    private async Task<string> ReadDigest(HostContext host, string path)
    {
        var result = await RunCommand(host, TargetCommands.ReadDigest(host.Os, path), "ARTIFACT_DIGEST",
            "Could not read the target artifact digest.").ConfigureAwait(false);
        return result.StandardOutput.Trim();
    }

    private async Task DownloadWithRetry(HostContext host, ShellCommand command)
    {
        // The download writes only to its private staging path. Publication and arbitrary write commands are one attempt.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await RunCommand(host, command, "ARTIFACT_DOWNLOAD", "Could not download the artifact.")
                    .ConfigureAwait(false);
                return;
            }
            catch (Exception exception) when (attempt < 3 && !cancellationToken.IsCancellationRequested &&
                exception is StepException or IOException or TimeoutException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static bool DigestMatches(string actual, string expected) =>
        actual.Equals(expected, StringComparison.OrdinalIgnoreCase);
}
