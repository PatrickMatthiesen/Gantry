using System.Globalization;
using System.Text;
using Gantry.Engine;

namespace Gantry.Cli;

internal sealed partial class ScaffoldRuntime
{
    public static ScaffoldResult ListTemplates() => new("Available project templates", null, [],
        Templates: ScaffoldProjectTemplates.Catalog.Select(template => template.Info).ToArray());

    public Task<ScaffoldResult> AddAsync(AddOptions settings, CancellationToken cancellationToken)
    {
        if (settings.Templates.Length > 0 || settings.Skills)
        {
            if (settings.Package is not null || settings.Version is not null)
            {
                var option = settings.Templates.Length > 0 ? "--template" : "--skills";
                throw new ArgumentException($"Use {option} separately from a NuGet package ID or --version.");
            }
            return Task.FromResult(AddScaffold(settings, cancellationToken));
        }

        if (settings.Package is null)
            throw new ArgumentException("Specify a NuGet package ID or use --template <name> or --skills.");
        return AddPackageAsync(settings, settings.Package, cancellationToken);
    }

    private static ScaffoldResult AddScaffold(AddOptions settings, CancellationToken cancellationToken)
    {
        var templates = ScaffoldProjectTemplates.Select(ScaffoldProjectTemplates.CSharp, settings.Templates);
        var manifestPath = FindManifest(settings.Solution) ?? throw new InvalidOperationException(
            "No Gantry solution was found. Run 'gantry init' or pass --solution <path>.");
        var directory = Path.GetDirectoryName(manifestPath)!;
        if (settings.Skills)
            CheckSkillDirectory(new DirectoryInfo(directory));

        return WithWriteLock(directory, cancellationToken, () =>
        {
            var files = new List<FileEdit>();
            var messages = new List<string>();
            if (settings.Skills)
            {
                if (!File.Exists(manifestPath))
                    throw new FileNotFoundException($"Solution manifest '{manifestPath}' does not exist.", manifestPath);
                AddSkillFiles(directory, files);
                messages.Add(files.Count == 0 ? "Bundled agent skills are already installed." : "Installed bundled agent skills.");
            }
            if (templates.Length > 0)
            {
                AddTemplateEdits(directory, manifestPath, templates, files);
                var names = string.Join(", ", templates.Select(template => template.Info.Name));
                messages.Add($"Added project templates {names}.");
            }

            WriteFiles(directory, files);
            return new ScaffoldResult(string.Join(" ", messages), directory, RelativeFiles(directory, files));
        });
    }

    private static void AddTemplateEdits(string directory, string manifestPath, ProjectTemplate[] templates, List<FileEdit> files)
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
            var name = template.Info.Name;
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
            var address = template.SampleAddress;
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

    private static void AddTemplateFiles(string directory, ProjectTemplate template,
        IEnumerable<(string Inventory, string TargetSuffix)> overlays, string sampleAddress,
        string hostDisplay, ref string manifest, ref string host, List<FileEdit> files)
    {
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
        files.AddRange(ProjectFiles(directory, name, template.Source, overlays, force: false, sampleAddress));
    }
}
