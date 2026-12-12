using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Gantry.Core.Abstractions;
using Gantry.Core.Model;
using Gantry.Engine;
using Gantry.Secrets;

namespace Gantry.Cli;

internal sealed class SavedPlanInputs(string solutionPath)
{
    private static readonly StringComparer FileNameComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly string _root = Directory.Exists(solutionPath) ? solutionPath : Path.GetDirectoryName(solutionPath)!;
    private readonly List<InputFile> _yaml = [];

    public void RecordYaml(string path, string digest) => _yaml.Add(new InputFile(RelativeName(path), digest));

    public SavedPlanContext Bind(string pipelineName, PipelineRegistration registration, EngineRequest request,
        IGantryEngine engine, IEnumerable<ProjectEntry> projects, string? declaredHost, CancellationToken cancellationToken)
    {
        try
        {
            var entry = Assembly.GetEntryAssembly() ?? throw new IOException();
            var assemblies = new[] { entry, registration.Build.Method.Module.Assembly, engine.GetType().Assembly, typeof(SavedPlan).Assembly };
            var assemblyPaths = assemblies.Select(RequireAssemblyPath).ToArray();
            var entryPath = assemblyPaths[0];
            if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is not string runtimeAssemblies ||
                string.IsNullOrWhiteSpace(runtimeAssemblies))
                throw new IOException();

            // Fingerprint the managed binaries selected by the runtime, including dependencies outside the app directory.
            var frameworkDirectory = RuntimeEnvironment.GetRuntimeDirectory();
            var binaries = runtimeAssemblies.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Where(path => !FileNameComparer.Equals(Path.GetDirectoryName(path), Path.TrimEndingDirectorySeparator(frameworkDirectory)))
                .Concat(assemblyPaths)
                .Concat(new[] { Path.ChangeExtension(entryPath, ".deps.json"),
                    Path.ChangeExtension(entryPath, ".runtimeconfig.json") }.Where(File.Exists))
                .Distinct(FileNameComparer)
                .Select(path => new InputFile(Path.GetFileName(path), HashFile(path)))
                .OrderBy(input => input.Name, StringComparer.Ordinal).ThenBy(input => input.Sha256, StringComparer.Ordinal).ToArray();

            var projectInputs = projects.Select(project => project.FullPath)
                .Append(Path.GetFullPath(declaredHost ?? "gantry.cs", _root))
                .Where(File.Exists).Distinct(FileNameComparer)
                .Select(path => new InputFile(RelativeName(path), HashFile(path)))
                .OrderBy(input => input.Name, StringComparer.Ordinal).ToArray();

            var defaultSshUser = Environment.UserName;
            var defaultHostKey = Environment.GetEnvironmentVariable("GANTRY_SSH_HOST_KEY_SHA256");
            var defaultPamUser = Environment.GetEnvironmentVariable("GANTRY_PAM_USER");
            var fingerprint = SavedPlan.Digest(new
            {
                runtime = RuntimeInformation.FrameworkDescription,
                runtimeIdentifier = RuntimeInformation.RuntimeIdentifier,
                modules = assemblies.Select(assembly => assembly.ManifestModule.ModuleVersionId).ToArray(),
                binaries,
                projectInputs,
                yaml = _yaml.OrderBy(input => input.Name, StringComparer.Ordinal).ThenBy(input => input.Sha256, StringComparer.Ordinal),
                pipelineName,
                pipeline = request.Pipeline.Name,
                registration.Project,
                environment = request.Environment.Name,
                request.TargetFilter,
                targets = request.Environment.Targets.Select(target => new
                {
                    target.Id, target.Address, target.Os, target.Port, target.Groups, target.Elevate,
                    target.Proxy, target.ResolvedProxy,
                    user = target.User ?? defaultSshUser,
                    hostKey = target.Variables.TryGetValue("sshHostKeySha256", out var pin) ? pin as string : defaultHostKey,
                    pamUser = target.ResolvedProxy is { Kind: SshProxyKind.PamProxy } proxy
                        ? proxy.VaultUser ?? (string.IsNullOrWhiteSpace(defaultPamUser) ? defaultSshUser : defaultPamUser)
                        : null
                }),
                engine = engine.GetType().FullName
            });
            var redactor = new SecretRedactor();
            return new SavedPlanContext(redactor.Redact(pipelineName), redactor.Redact(request.Environment.Name), fingerprint);
        }
        catch (Exception exception) when (SavedPlan.IsFileError(exception))
        {
            throw SavedPlan.Error("PLAN_ARTIFACT_INPUTS_UNAVAILABLE", "Gantry could not fingerprint the build and solution inputs.");
        }

        string HashFile(string path)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
    }

    [UnconditionalSuppressMessage("SingleFile", "IL3000",
        Justification = "An empty assembly location is the expected result for bundled assemblies. Saved plans reject those inputs because their bytes cannot be hashed from disk.")]
    private static string RequireAssemblyPath(Assembly assembly)
    {
        var path = assembly.Location;
        return string.IsNullOrEmpty(path) ? throw new IOException() : path;
    }

    private string RelativeName(string path) => Path.GetRelativePath(_root, path).Replace(Path.DirectorySeparatorChar, '/');

    private sealed record InputFile(string Name, string Sha256);
}
