using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gantry.Core.Abstractions;
using Gantry.Core.Model;

namespace Gantry.Cli;

internal sealed record SavedPlan(int SchemaVersion, SavedPlanContext Context, string[] Targets,
    SavedPlanStep[] Steps, string ObservationsSha256)
{
    private const int Version = 1;
    private const int MaxBytes = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        Converters = { new JsonStringEnumConverter<PlanDisposition>(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    public static SavedPlan Capture(SavedPlanContext context, PlanResult plan)
    {
        if (plan.Steps.Any(step => step.Disposition == PlanDisposition.Deferred))
            throw Error("PLAN_ARTIFACT_DEFERRED",
                "A saved plan requires a preflight with no deferred steps. Review the live plan before applying.");

        // Targets can advance concurrently. Preserve each target's step order, including repeated paths.
        var steps = plan.Steps.OrderBy(step => step.IsController).ThenBy(step => step.TargetId, StringComparer.Ordinal).ToArray();
        var warnings = plan.Diagnostics.Select(diagnostic => new { diagnostic.Code, diagnostic.Severity })
            .OrderBy(diagnostic => diagnostic.Code, StringComparer.Ordinal).ThenBy(diagnostic => diagnostic.Severity);
        var observations = Digest(new
        {
            steps = steps.Select(step => new { step.Summary, step.Diff, step.ReconcileKind }),
            warnings
        });
        return new SavedPlan(Version, context, plan.TargetIds.Order(StringComparer.Ordinal).ToArray(),
            steps.Select(step => new SavedPlanStep(step.TargetId, step.Path.ToArray(), step.Disposition, step.IsController))
                .ToArray(), observations);
    }

    public void ValidateContext(SavedPlanContext current)
    {
        if (Context != current)
            throw Error("PLAN_ARTIFACT_CONTEXT_MISMATCH",
                "The approved plan does not match the current build, solution inputs, pipeline, environment, or target filter. Save and review a new plan.");
    }

    public void ValidatePreflight(PlanResult plan)
    {
        var fresh = Capture(Context, plan);
        if (!Encode(this).AsSpan().SequenceEqual(Encode(fresh)))
            throw Error("PLAN_ARTIFACT_DRIFT",
                "Fresh preflight differs from the approved plan. Save and review a new plan.");
    }

    public static SavedPlan Read(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length is <= 0 or > MaxBytes)
                throw new JsonException();
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1)
                throw new JsonException();
            var plan = JsonSerializer.Deserialize<SavedPlan>(bytes, JsonOptions);
            if (plan is null || plan.SchemaVersion != Version || !IsDigest(plan.Context.InputsSha256) ||
                !IsDigest(plan.ObservationsSha256) || plan.Targets.Any(string.IsNullOrWhiteSpace) ||
                plan.Steps.Any(step => step is null || string.IsNullOrWhiteSpace(step.Target) ||
                    step.Path.Length == 0 || step.Path.Any(segment => segment is null) ||
                    step.Disposition == PlanDisposition.Deferred))
                throw new JsonException();
            return plan;
        }
        catch (JsonException)
        {
            throw Error("PLAN_ARTIFACT_INVALID", "The approved plan is malformed or has an unsupported schema version.");
        }
        catch (Exception exception) when (IsFileError(exception))
        {
            throw Error("PLAN_ARTIFACT_UNREADABLE", "Gantry could not read the approved plan file.");
        }
    }

    public void Write(string path, CancellationToken cancellationToken)
    {
        string? temporary = null;
        try
        {
            var bytes = Encode(this);
            if (bytes.Length > MaxBytes)
                throw Error("PLAN_ARTIFACT_TOO_LARGE", "The saved plan exceeds the artifact size limit.");

            var destination = Path.GetFullPath(path);
            var stagingPath = Path.Combine(Path.GetDirectoryName(destination)!, $".gantry-plan-{Guid.NewGuid():N}.tmp");
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(stagingPath, options))
            {
                temporary = stagingPath;
                stream.Write(bytes);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: true);
            temporary = null;
        }
        catch (Exception exception) when (IsFileError(exception))
        {
            throw Error("PLAN_ARTIFACT_UNWRITABLE", "Gantry could not write the saved plan file.");
        }
        finally
        {
            if (temporary is not null)
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (Exception exception) when (IsFileError(exception))
                {
                    // Preserve the original write or cancellation diagnostic.
                }
            }
        }
    }

    internal static string Digest<T>(T value) => Convert.ToHexString(SHA256.HashData(Encode(value)));

    internal static CliDiagnosticException Error(string code, string message) =>
        new(new Diagnostic(code, DiagnosticSeverity.Error, message));

    internal static bool IsFileError(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private static byte[] Encode<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);

    private static bool IsDigest(string value) => value.Length == 64 &&
        value.All(character => char.IsAsciiHexDigitUpper(character));
}

internal sealed record SavedPlanContext(string Pipeline, string Environment, string InputsSha256);

internal sealed record SavedPlanStep(string Target, string[] Path, PlanDisposition Disposition, bool IsController);
