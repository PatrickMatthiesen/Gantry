namespace Gantry.Cli;

internal sealed record ProjectTemplateInfo(string Name, string Language, string Description, string[] Packages);

internal sealed record ProjectTemplate(ProjectTemplateInfo Info, string Builder, string SampleAddress);

internal static class ScaffoldProjectTemplates
{
    public const string CSharp = "csharp";

    public static IReadOnlyList<ProjectTemplate> Catalog { get; } =
    [
        new(new("backups", CSharp, "Schedule a daily local configuration backup with systemd.",
            ["Gantry.Modules.Linux"]), "GantryProjectTemplates.Backups.Build", "192.0.2.21"),
        new(new("docker", CSharp, "Deploy a Docker Compose web service bound to localhost.",
            ["Gantry.Modules.Docker"]), "GantryProjectTemplates.Docker.Build", "192.0.2.22"),
        new(new("monitoring", CSharp, "Check available disk space on Linux hosts.",
            []), "GantryProjectTemplates.Monitoring.Build", "192.0.2.23"),
        new(new("nginx", CSharp, "Install nginx and publish a sample site on Debian or Ubuntu.",
            ["Gantry.Modules.Apt"]), "GantryProjectTemplates.Nginx.Build", "192.0.2.24")
    ];

    public static ProjectTemplate[] Select(string language, IReadOnlyList<string> options)
    {
        var templates = new List<ProjectTemplate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in options.SelectMany(option => option.Split(',', StringSplitOptions.TrimEntries)))
        {
            if (name.Length == 0)
                throw new ArgumentException("Supply a template name for each comma-separated entry.");
            if (!seen.Add(name))
                continue;

            var template = Catalog.FirstOrDefault(entry => entry.Info.Language == language &&
                entry.Info.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            templates.Add(template ?? throw new ArgumentException(
                $"Unknown template '{name}' for {language}. Run 'gantry templates' to see available templates."));
        }
        return [.. templates];
    }
}
