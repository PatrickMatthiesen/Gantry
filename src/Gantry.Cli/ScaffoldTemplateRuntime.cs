using System.Globalization;
using System.Text;
using Gantry.Engine;

namespace Gantry.Cli;

internal sealed partial class ScaffoldRuntime
{
    private static string TemplateVersion() => UpdateCommand.InstalledVersion ?? ScaffoldVersion();

    public static ScaffoldResult ListTemplates() => new("Available project templates", null, [],
        Templates: ScaffoldProjectTemplates.Catalog.Select(template => template.Info).ToArray());

    public async Task<ScaffoldResult> UpdateTemplatesAsync(CancellationToken cancellationToken)
    {
        var version = TemplateVersion();
        var path = await new TemplateBundle(http).UpdateAsync(version, cancellationToken);
        return new ScaffoldResult($"Updated Gantry {version} project templates.", Path.GetDirectoryName(path), [path],
            Version: version);
    }

    public async Task<ScaffoldResult> AddTemplatesAsync(AddTemplateOptions settings, CancellationToken cancellationToken)
    {
        var selection = ScaffoldProjectTemplates.Select(ScaffoldProjectTemplates.CSharp, [settings.Templates]);
        var manifestPath = FindManifest(settings.Solution) ?? throw new InvalidOperationException(
            "No Gantry solution was found. Run 'gantry init' or pass --solution <path>.");
        var directory = Path.GetDirectoryName(manifestPath)!;
        var templates = await new TemplateBundle(http).LoadAsync(TemplateVersion(), selection, cancellationToken);

        return WithWriteLock(directory, cancellationToken, () =>
        {
            var files = new List<FileEdit>();
            AddTemplateEdits(directory, manifestPath, templates, files);
            WriteFiles(directory, files);
            var names = string.Join(", ", selection.Select(template => template.Info.Name));
            return new ScaffoldResult($"Added project templates {names}.", directory, RelativeFiles(directory, files));
        });
    }

    private static void AddTemplateEdits(string directory, string manifestPath, ResolvedProjectTemplate[] templates, List<FileEdit> files)
    {
        var resolution = ResolveManifestHost(manifestPath, directory);
        if (resolution.HostPath is not { } hostPath)
            throw new InvalidOperationException("Project templates require a file-based C# solution host.");
        if (!File.Exists(hostPath))
            throw new FileNotFoundException($"Host '{resolution.Display}' does not exist.", hostPath);
        var hostDisplay = Path.GetRelativePath(directory, hostPath);
        if (hostDisplay == ".." || hostDisplay.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            Path.IsPathRooted(hostDisplay))
            throw new InvalidOperationException("Project templates require a host inside the solution directory.");

        var loader = new SolutionLoader();
        var solution = loader.Load(manifestPath);
        var projects = loader.ProjectEntries(solution);
        var inventories = solution.Environments.OrderByDescending(environment => environment.Name == solution.DefaultEnvironment)
            .Select(InventoryName).DefaultIfEmpty("dev")
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToArray();
        var configurations = solution.Environments
            .SelectMany(environment => environment.ProjectConfigs.Values.Prepend(environment)).ToArray();
        var targets = configurations.SelectMany(config => config.Targets).ToArray();
        var usedTargetNames = targets.SelectMany(target => new[] { target.Id, target.Address })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var (manifest, manifestEncoding) = ReadTemplateEdit(manifestPath);
        var (host, hostEncoding) = ReadTemplateEdit(hostPath);

        foreach (var template in templates)
        {
            var name = template.Definition.Info.Name;
            var projectDirectory = Path.Combine(directory, "projects", name);
            var projectEntry = Path.Combine(directory, name);
            if (projects.Any(project => project.Declared.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                Path.TrimEndingDirectorySeparator(project.FullPath).Equals(projectEntry, PathComparison) ||
                Path.TrimEndingDirectorySeparator(project.FullPath).Equals(projectDirectory, PathComparison) ||
                project.FullPath.StartsWith(projectDirectory + Path.DirectorySeparatorChar, PathComparison)))
                throw new InvalidOperationException($"Project '{name}' is already declared in the solution manifest.");
            if (solution.Environments.Any(environment => environment.ProjectConfigs.ContainsKey(name)))
                throw new InvalidOperationException($"Project configuration '{name}' already exists.");
            if (targets.Any(target => target.Groups.Contains(name, StringComparer.Ordinal)))
                throw new InvalidOperationException($"Group '{name}' is already used by existing targets.");

            var nextSuffix = 1;
            var overlays = inventories.Select(inventory =>
            {
                string suffix;
                do
                    suffix = (nextSuffix++).ToString("D2", CultureInfo.InvariantCulture);
                while (!usedTargetNames.Add($"{name}-{suffix}"));
                return (inventory, suffix);
            }).ToArray();
            var address = template.Definition.SampleAddress;
            if (!usedTargetNames.Add(address))
            {
                address = Enumerable.Range(25, 230).Select(octet => $"192.0.2.{octet}")
                    .FirstOrDefault(usedTargetNames.Add) ??
                    throw new InvalidOperationException("No unused example target address is available.");
            }

            AddTemplateFiles(directory, template, overlays, address, hostDisplay, ref manifest, ref host, files);
        }

        files.Add(new FileEdit(manifestPath, manifest, true, manifestEncoding));
        files.Add(new FileEdit(hostPath, host, true, hostEncoding));
    }

    private static (string Text, Encoding Encoding) ReadTemplateEdit(string path)
    {
        using var reader = new StreamReader(path, Utf8WithoutBom);
        var text = reader.ReadToEnd();
        return (text, reader.CurrentEncoding);
    }

    private static void AddTemplateFiles(string directory, ResolvedProjectTemplate resolved,
        IEnumerable<(string Inventory, string TargetSuffix)> overlays, string sampleAddress,
        string hostDisplay, ref string manifest, ref string host, List<FileEdit> files)
    {
        var (template, content) = resolved;
        var name = template.Info.Name;
        var projectDirectory = Path.Combine(directory, "projects", name);
        if (Directory.Exists(projectDirectory) || File.Exists(projectDirectory) || new DirectoryInfo(projectDirectory).LinkTarget is not null)
            throw new IOException($"Template '{name}' requires a new project directory. '{projectDirectory}' already exists.");

        var registration = $""".AddPipeline("{name}", {template.Builder}, project: "{name}")""";
        host = ScaffoldEdits.RegisterPipeline(host, name, template.Builder, registration, hostDisplay, allowExisting: false)
            ?? throw new InvalidOperationException($"Could not register '{name}' in '{hostDisplay}'. Use a host with a single GantryHost runner.");
        var hostDirectory = Path.GetDirectoryName(Path.GetFullPath(hostDisplay, directory))!;
        host = ScaffoldEdits.IncludeTemplateSource(host, Path.GetRelativePath(hostDirectory, Path.Combine(projectDirectory, "pipeline.cs")));
        foreach (var package in template.Info.Packages)
        {
            if (ScaffoldEdits.ReadPackageVersion(host, package) is null)
            {
                var version = ScaffoldEdits.ReadPackageVersion(host, "Gantry.Host") ?? ScaffoldVersion();
                host = ScaffoldEdits.SetPackage(host, package, version);
            }
        }
        manifest = ScaffoldEdits.AddProject(manifest, name, createList: true);
        files.AddRange(ProjectFiles(directory, name, content.Pipeline, content.Config, overlays, force: false,
            suffix => content.Target.Replace("target-suffix", suffix, StringComparison.Ordinal)
                .Replace(template.SampleAddress, sampleAddress, StringComparison.Ordinal)));
    }
}
