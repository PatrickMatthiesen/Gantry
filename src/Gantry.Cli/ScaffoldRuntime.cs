using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Gantry.Core.Model;
using Gantry.Engine;
using Gantry.Host;
using NuGet.Versioning;

namespace Gantry.Cli;

internal sealed partial class ScaffoldRuntime
{
    private const string HostFileName = "gantry.cs";
    private static readonly Encoding Utf8WithoutBom = new UTF8Encoding(false);

    public async Task<ScaffoldResult> InitAsync(InitOptions settings, CancellationToken cancellationToken)
    {
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(settings.Directory ?? "."));
        var name = settings.Name ?? Path.GetFileName(directory);
        if (settings.Name is null && name.Length == 0)
            name = "gantry";
        if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl))
            throw new ArgumentException("Specify a non-empty solution name on one line.");

        var version = ScaffoldVersion();
        var templates = await new TemplateBundle(http).LoadAsync(TemplateVersion(),
            ScaffoldProjectTemplates.Select(ScaffoldProjectTemplates.CSharp, settings.Templates), cancellationToken);
        string[] nextSteps = ["gantry list", "gantry show example", "gantry check example --explain"];
        if (!settings.Json && !directory.Equals(Directory.GetCurrentDirectory(), PathComparison))
            nextSteps = ["Use cd to enter the solution directory shown above.", .. nextSteps];
        if (settings.Skills)
            CheckSkillDirectory(new DirectoryInfo(directory));

        return WithWriteLock(directory, cancellationToken, () =>
        {
            if (settings.Force)
                CheckInitReset(directory);

            (string Inventory, string TargetSuffix)[] overlays = [("dev", "01"), ("prod", "prod-01")];
            var files = ProjectFiles(directory, "example", "Example", overlays,
                settings.Force, useBaseline: true);
            var manifest = ScaffoldTemplates.Manifest(name);
            var host = ScaffoldTemplates.Host(version);
            foreach (var template in templates)
                AddTemplateFiles(directory, template, overlays, template.Definition.SampleAddress, HostFileName,
                    ref manifest, ref host, files);
            files.InsertRange(0,
            [
                NewFile(directory, HostFileName, host.TrimEnd('\r', '\n'), settings.Force),
                NewFile(directory, SolutionLoader.DefaultFileName, manifest.TrimEnd('\r', '\n'), settings.Force),
                NewFile(directory, "environments/dev.yaml", ScaffoldTemplates.Dev, settings.Force),
                NewFile(directory, "environments/prod.yaml", ScaffoldTemplates.Prod, settings.Force),
                NewFile(directory, "modules/Baseline.cs", ScaffoldTemplates.Module("Baseline"), settings.Force)
            ]);
            var ignore = Path.Combine(directory, ".gitignore");
            var existing = File.Exists(ignore) ? File.ReadAllText(ignore) : "";
            var newline = ScaffoldEdits.NewLine(existing);
            var missing = ScaffoldTemplates.GitIgnore.Split('\n')
                .Except(existing.Split('\n').Select(line => line.TrimEnd('\r')), StringComparer.Ordinal).ToArray();
            if (missing.Length > 0)
            {
                var separator = existing.Length == 0 || existing.EndsWith('\n') ? "" : newline;
                files.Insert(2, new FileEdit(ignore, existing + separator + string.Join(newline, missing) + newline, true));
            }

            if (settings.Skills)
                AddSkillFiles(directory, files);

            WriteFiles(directory, files);
            return new ScaffoldResult($"Initialized '{name}' in '{directory}'.", directory, RelativeFiles(directory, files), nextSteps);
        });
    }

    private static void CheckInitReset(string directory)
    {
        const string guidance = "Run 'gantry init' in a new directory to create a fresh solution.";
        var manifest = new FileInfo(ManifestInDirectory(directory));
        if (manifest.LinkTarget is not null)
            throw new IOException($"Expected a regular file at '{manifest.FullName}'.");
        if (manifest.Exists)
        {
            var starterEntry = Path.Combine(directory, "example");
            var extra = new SolutionLoader().LoadProjectEntries(manifest.FullName).FirstOrDefault(project =>
                !Path.TrimEndingDirectorySeparator(project.FullPath).Equals(starterEntry, PathComparison));
            if (extra is not null)
                throw new InvalidOperationException($"Cannot run 'gantry init --force' because the manifest registers project '{extra.Declared}'. {guidance}");
        }

        var projects = new DirectoryInfo(Path.Combine(directory, "projects"));
        if (projects.Exists && projects.LinkTarget is null)
        {
            var extra = projects.EnumerateDirectories().FirstOrDefault(project => !project.Name.Equals("example", PathComparison));
            if (extra is not null)
                throw new InvalidOperationException($"Cannot run 'gantry init --force' because project directory 'projects/{extra.Name}' exists. {guidance}");
        }
    }

    public ScaffoldResult AddProject(AddProjectOptions settings, CancellationToken cancellationToken)
    {
        var (name, type) = ParseName(settings.Name);
        var manifestPath = FindManifest(settings.Solution) ?? throw new InvalidOperationException(
            "No Gantry solution was found. Run 'gantry init' or pass --solution <path>.");
        var directory = Path.GetDirectoryName(manifestPath)!;

        return WithWriteLock(directory, cancellationToken, () =>
        {
            var solution = new SolutionLoader().Load(manifestPath);
            var projectDirectory = Path.Combine(directory, "projects", name);
            var ownProjectCollision = false;
            var collisionMessage = $"Group '{name}' is already used by existing targets. Choose another project name.";
            // Target filters match IDs and addresses across all environments, ignoring case.
            var usedTargetNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var environment in solution.Environments)
            {
                ReserveTargets(environment);
                if (environment.Targets.Any(target => target.Groups.Contains(name, StringComparer.Ordinal)))
                    throw new InvalidOperationException(collisionMessage);

                foreach (var (project, config) in environment.ProjectConfigs)
                {
                    // The loader also supports legacy environment-local projects. Only exempt
                    // a configuration loaded from the project files this command replaces.
                    var ownProject = project == name && (File.Exists(Path.Combine(projectDirectory, "config.yaml")) ||
                        File.Exists(Path.Combine(projectDirectory, "envs", InventoryName(environment) + ".yaml")));
                    if (!settings.Force || !ownProject)
                        ReserveTargets(config);
                    if (!config.Targets.Any(target => target.Groups.Contains(name, StringComparer.Ordinal)))
                        continue;
                    if (!ownProject)
                        throw new InvalidOperationException(collisionMessage);
                    ownProjectCollision = true;
                }
            }
            if (ownProjectCollision && !settings.Force)
                throw new InvalidOperationException(collisionMessage + " Pass --force to recreate the existing project.");

            // Put the selected default first to retain the existing <project>-01 target ID.
            var inventories = solution.Environments
                .OrderByDescending(environment => environment.Name == solution.DefaultEnvironment)
                .Select(InventoryName)
                .DefaultIfEmpty("dev")
                .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            // Avoid merging shared targets or making existing target filters ambiguous.
            var nextSuffix = 1;
            var overlays = inventories.Select(inventory =>
            {
                string suffix;
                do
                    suffix = (nextSuffix++).ToString("D2", CultureInfo.InvariantCulture);
                while (usedTargetNames.Contains($"{name}-{suffix}"));
                return (inventory, suffix);
            }).ToArray();
            var files = ProjectFiles(directory, name, type, overlays, settings.Force);
            var manifest = File.ReadAllText(manifestPath);
            var updatedManifest = ScaffoldEdits.AddProject(manifest, name);
            if (updatedManifest != manifest)
                files.Add(new FileEdit(manifestPath, updatedManifest, true));

            var builder = $"{type}Project.Build";
            var registration = $""".AddPipeline("{name}", {builder}, project: "{name}")""";
            var resolution = ResolveManifestHost(manifestPath, directory);
            string[]? steps = [$"Add this registration before .RunAsync() in your host: {registration}"];
            if (resolution.HostPath is { } hostPath && File.Exists(hostPath))
            {
                var hostDisplay = Path.GetRelativePath(directory, hostPath);
                var host = File.ReadAllText(hostPath);
                if (ScaffoldEdits.RegisterPipeline(host, name, builder, registration, hostDisplay) is { } updatedHost)
                {
                    if (updatedHost != host)
                        files.Add(new FileEdit(hostPath, updatedHost, true));
                    steps = null;
                }
                else
                {
                    steps = [$"Add this registration before .RunAsync() in {hostDisplay}: {registration}"];
                }
            }

            WriteFiles(directory, files);
            return new ScaffoldResult($"Created project '{name}'.", directory, RelativeFiles(directory, files), steps);

            void ReserveTargets(EnvironmentConfig config)
            {
                foreach (var target in config.Targets)
                {
                    usedTargetNames.Add(target.Id);
                    usedTargetNames.Add(target.Address);
                }
            }
        });
    }

    public ScaffoldResult AddModule(AddModuleOptions settings, CancellationToken cancellationToken)
    {
        var (name, type) = ParseName(settings.Name);
        var manifest = FindManifest(settings.Solution) ?? throw new InvalidOperationException(
            "No Gantry solution was found. Run 'gantry init' or pass --solution <path>.");
        var directory = Path.GetDirectoryName(manifest)!;

        return WithWriteLock(directory, cancellationToken, () =>
        {
            if (!File.Exists(manifest))
                throw new FileNotFoundException($"Solution manifest '{manifest}' does not exist.", manifest);
            var flat = Path.Combine(directory, "modules", $"{type}.cs");
            var folder = Path.Combine(directory, "modules", name, $"{type}Module.cs");
            var alternative = settings.Folder ? flat : folder;
            if (File.Exists(alternative))
                throw new IOException($"'{alternative}' already defines {type}Module.");

            FileEdit[] files = [NewFile(directory, settings.Folder ? folder : flat,
                ScaffoldTemplates.Module(type), settings.Force)];
            WriteFiles(directory, files);
            return new ScaffoldResult($"Created module '{name}'.", directory, RelativeFiles(directory, files));
        });
    }

    public async Task<ScaffoldResult> AddPackageAsync(AddPackageOptions settings, CancellationToken cancellationToken)
    {
        var package = settings.Name;
        if (package.Length > 100 || !PackageIdPattern().IsMatch(package))
            throw new ArgumentException("Specify a NuGet package ID containing letters, digits, dots, hyphens or underscores.");

        var manifest = FindManifest(settings.Solution);
        if (manifest is not null && !File.Exists(manifest))
            throw new FileNotFoundException($"Solution manifest '{manifest}' does not exist.", manifest);
        var current = Directory.GetCurrentDirectory();
        var directory = manifest is null ? current : Path.GetDirectoryName(manifest)!;
        string path;
        if (manifest is not null)
        {
            var resolution = ResolveManifestHost(manifest, directory);
            if (resolution.NonFileHostPath is { } nonFileHostPath)
            {
                var commandPath = Path.GetRelativePath(current, nonFileHostPath);
                var quoted = commandPath.Any(char.IsWhiteSpace) ? $"\"{commandPath}\"" : commandPath;
                throw new InvalidOperationException(
                    $"Host '{resolution.Display}' is not a file-based .cs host. Use 'dotnet add {quoted} package {package}' instead.");
            }

            path = resolution.HostPath!;
            if (resolution.IsExplicit)
            {
                if (!File.Exists(path))
                    throw new FileNotFoundException($"Host '{resolution.Display}' does not exist.", path);
            }
            else if (!File.Exists(path))
            {
                var currentHost = Path.Combine(current, HostFileName);
                if (settings.Solution is null && File.Exists(currentHost))
                {
                    directory = current;
                    path = currentHost;
                }
                else
                {
                    throw new FileNotFoundException($"No {HostFileName} was found in '{directory}'. Run 'gantry init' first.", path);
                }
            }
        }
        else
        {
            path = Path.Combine(current, HostFileName);
            if (!File.Exists(path))
                throw new FileNotFoundException($"No {HostFileName} was found in '{current}'. Run 'gantry init' first.", path);
        }

        var hostDisplay = Path.GetRelativePath(directory, path);
        var version = settings.Version;
        if (version is null)
        {
            using var defaultClient = http is null ? new HttpClient { Timeout = TimeSpan.FromSeconds(30) } : null;
            version = await NuGetVersionLookup.LatestAsync(http ?? defaultClient!, package, cancellationToken);
        }
        else if (version.Any(char.IsWhiteSpace) || !NuGetVersion.TryParse(version, out _))
            throw new ArgumentException("Specify a valid NuGet version, such as '1.2.3'.");

        return WithWriteLock(directory, cancellationToken, () =>
        {
            var host = File.ReadAllText(path);
            var updated = ScaffoldEdits.SetPackage(host, package, version);
            if (updated == host)
                return new ScaffoldResult($"'{package}@{version}' is already in {hostDisplay}.", directory, [],
                    Package: package, Version: version);

            WriteFiles(Path.GetDirectoryName(path)!, [new FileEdit(path, updated, true)]);
            return new ScaffoldResult($"Set '{package}@{version}' in {hostDisplay}.", directory, [hostDisplay],
                Package: package, Version: version);
        });
    }

    private static string? FindManifest(string? option)
    {
        var path = CliContextResolver.FindSolution(option, Directory.GetCurrentDirectory());
        if (path is null || !Directory.Exists(path))
            return path;
        return ManifestInDirectory(path);
    }

    private static string ManifestInDirectory(string directory)
    {
        var yaml = Path.Combine(directory, SolutionLoader.DefaultFileName);
        var yml = Path.ChangeExtension(yaml, ".yml");
        return File.Exists(yaml) || !File.Exists(yml) ? yaml : yml;
    }

    private static string ScaffoldVersion()
    {
        var installed = UpdateCommand.InstalledVersion;
        return installed != "1.0.0" && NuGetVersion.TryParse(installed, out _) ? installed! : "0.3.0";
    }

    private static (string Name, string Type) ParseName(string input)
    {
        if (!ScaffoldNamePattern().IsMatch(input))
            throw new ArgumentException("Use a name that starts with a letter and contains letters, digits, hyphens or underscores.");

        var split = WordBoundary().Replace(input, "-").Replace('_', '-');
        var name = split.ToLowerInvariant();
        if (name.Length > 60)
            throw new ArgumentException("Use a name of at most 60 characters after conversion to kebab-case.");
        if (name is "con" or "prn" or "aux" or "nul" || ReservedDeviceName().IsMatch(name))
            throw new ArgumentException($"'{input}' is a reserved filename.");

        var type = string.Concat(name.Split('-').Select(word => char.IsAsciiDigit(word[0])
            ? "_" + word
            : char.ToUpperInvariant(word[0]) + word[1..]));
        return (name, type);
    }

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9]*(?:[-_][A-Za-z0-9]+)*\z")]
    private static partial Regex ScaffoldNamePattern();

    [GeneratedRegex(@"(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])")]
    private static partial Regex WordBoundary();

    [GeneratedRegex(@"\A(?:com|lpt)[0-9]\z")]
    private static partial Regex ReservedDeviceName();

    [GeneratedRegex(@"\A[A-Za-z0-9_]+(?:[.-][A-Za-z0-9_]+)*\z")]
    private static partial Regex PackageIdPattern();

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    // The loader matches overlays to the inventory filename, which can differ from its display name.
    private static string InventoryName(EnvironmentConfig environment) =>
        environment.SourceFile is not { } source ? environment.Name : Path.GetFileName(source) == "env.yaml"
            ? Path.GetFileName(Path.GetDirectoryName(source)!) : Path.GetFileNameWithoutExtension(source);

    private static List<FileEdit> ProjectFiles(string directory, string name, string type,
        IEnumerable<(string Inventory, string TargetSuffix)> overlays, bool force, bool useBaseline = false)
        => ProjectFiles(directory, name, ScaffoldTemplates.Pipeline(name, type, useBaseline), ScaffoldTemplates.ProjectConfig,
            overlays, force, suffix => ScaffoldTemplates.ProjectEnvironment(name, suffix, "192.0.2.10"));

    private static List<FileEdit> ProjectFiles(string directory, string name, string pipeline, string config,
        IEnumerable<(string Inventory, string TargetSuffix)> overlays, bool force, Func<string, string> target)
    {
        var project = Path.Combine("projects", name);
        List<FileEdit> files =
        [
            NewFile(directory, Path.Combine(project, "pipeline.cs"), pipeline, force),
            NewFile(directory, Path.Combine(project, "config.yaml"), config, force)
        ];
        foreach (var (inventory, targetSuffix) in overlays)
        {
            if (inventory.Length == 0 || inventory is "." or ".." ||
                inventory.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || inventory.Contains('\\'))
                throw new InvalidOperationException($"Cannot use '{inventory}' as an environment filename.");

            files.Add(NewFile(directory, Path.Combine(project, "envs", inventory + ".yaml"), target(targetSuffix), force));
        }
        return files;
    }

    private static FileEdit NewFile(string directory, string path, string content, bool overwrite)
    {
        var text = content.ReplaceLineEndings();
        if (!text.EndsWith(Environment.NewLine, StringComparison.Ordinal))
            text += Environment.NewLine;
        return new FileEdit(Path.Combine(directory, path), text, overwrite);
    }

    private static string[] RelativeFiles(string directory, IReadOnlyList<FileEdit> files) =>
        files.Select(file => Path.GetRelativePath(directory, file.Path)).ToArray();

    private static ScaffoldResult WithWriteLock(string directory, CancellationToken cancellationToken, Func<ScaffoldResult> write)
    {
        var canonical = CanonicalDirectory(new DirectoryInfo(directory));
        var key = OperatingSystem.IsWindows() ? canonical.ToUpperInvariant() : canonical;
        using var mutex = new Mutex(false, "Gantry.Scaffold." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(10)))
                throw new IOException($"Another Gantry command is updating '{directory}'. Try again.");
        }
        catch (AbandonedMutexException)
        {
            // The previous process exited without releasing the mutex. This process now owns it.
        }
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return write();
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private static string CanonicalDirectory(DirectoryInfo directory) =>
        directory.Exists || directory.Parent is null
            ? UpdateCommand.ResolveParentLinks(directory)
            : Path.Combine(CanonicalDirectory(directory.Parent), directory.Name);

    private static void WriteFiles(string directory, IReadOnlyList<FileEdit> files)
    {
        foreach (var file in files)
        {
            if (Directory.Exists(file.Path) || new FileInfo(file.Path).LinkTarget is not null)
                throw new IOException($"Expected a regular file at '{file.Path}'.");
            if (!file.Overwrite && File.Exists(file.Path))
                throw new IOException($"'{file.Path}' already exists. Pass --force to overwrite it.");

            for (var parent = new DirectoryInfo(Path.GetDirectoryName(file.Path)!);
                parent is not null && !parent.FullName.Equals(directory, PathComparison); parent = parent.Parent)
            {
                if (parent.LinkTarget is not null || File.Exists(parent.FullName))
                    throw new IOException($"Expected a directory at '{parent.FullName}'.");
            }
        }

        // Stage the whole set before publication and keep originals until publication completes.
        var staged = new List<(FileEdit Edit, string Temporary, string? Backup)>();
        var published = 0;
        try
        {
            foreach (var file in files)
            {
                var parent = Directory.CreateDirectory(Path.GetDirectoryName(file.Path)!).FullName;
                var temporary = Path.Combine(parent, $".gantry-scaffold-{Guid.NewGuid():N}.tmp");
                var backup = file.Overwrite && File.Exists(file.Path) ? temporary + ".bak" : null;
                staged.Add((file, temporary, backup));
                File.WriteAllBytes(temporary, file.Content);
                if (!OperatingSystem.IsWindows() && backup is not null)
                    File.SetUnixFileMode(temporary, File.GetUnixFileMode(file.Path));
            }

            foreach (var (edit, temporary, backup) in staged)
            {
                if (backup is null)
                    File.Move(temporary, edit.Path);
                else
                    File.Replace(temporary, edit.Path, backup);
                published++;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            var rollbackErrors = new List<string>();
            for (var index = published - 1; index >= 0; index--)
            {
                var (edit, _, backup) = staged[index];
                try
                {
                    if (backup is null)
                        File.Delete(edit.Path);
                    else
                        File.Move(backup, edit.Path, overwrite: true);
                }
                catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException)
                {
                    var recovery = backup is null ? $"Remove '{edit.Path}'." : $"Restore '{backup}' to '{edit.Path}'.";
                    rollbackErrors.Add($"{rollback.Message} {recovery}");
                }
            }

            if (rollbackErrors.Count > 0)
                throw new IOException($"{exception.Message} {string.Join(" ", rollbackErrors)}", exception);
            throw;
        }
        finally
        {
            foreach (var (_, temporary, _) in staged)
                File.Delete(temporary);
        }

        foreach (var (_, _, backup) in staged)
        {
            if (backup is not null)
                File.Delete(backup);
        }
    }

    private static HostResolution ResolveManifestHost(string manifestPath, string directory)
    {
        var (host, entries) = new SolutionLoader().LoadLaunchEntries(manifestPath);
        if (host is not null)
        {
            return HasExtension(host.FullPath, ".cs")
                ? new HostResolution(host.FullPath, host.Declared, IsExplicit: true, NonFileHostPath: null)
                : new HostResolution(null, host.Declared, IsExplicit: true, NonFileHostPath: host.FullPath);
        }

        var csprojEntries = entries.Where(project => HasExtension(project.FullPath, ".csproj")).ToArray();
        if (csprojEntries.Length > 0)
        {
            var launchable = csprojEntries.FirstOrDefault(project => File.Exists(project.FullPath));
            var entry = launchable ?? csprojEntries[0];
            return new HostResolution(null, entry.Declared, IsExplicit: false, NonFileHostPath: entry.FullPath);
        }

        var defaultHost = Path.Combine(directory, HostFileName);
        return new HostResolution(defaultHost, HostFileName, IsExplicit: false, NonFileHostPath: null);
    }

    private static bool HasExtension(string path, string extension) =>
        Path.GetExtension(path).Equals(extension, StringComparison.OrdinalIgnoreCase);

    private sealed record HostResolution(string? HostPath, string Display, bool IsExplicit, string? NonFileHostPath);
    private sealed record FileEdit(string Path, byte[] Content, bool Overwrite)
    {
        public FileEdit(string path, string content, bool overwrite, Encoding? encoding = null)
            : this(path, Encode(content, encoding ?? Utf8WithoutBom), overwrite)
        {
        }

        private static byte[] Encode(string content, Encoding encoding) =>
            [.. encoding.GetPreamble(), .. encoding.GetBytes(content)];
    }
}
