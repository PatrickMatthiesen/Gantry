namespace Gantry.Cli;

internal sealed record ProjectTemplateInfo(string Name, string Language, string Description, string[] Packages);

internal sealed record ProjectTemplate(ProjectTemplateInfo Info, string Builder, string Source, string SampleAddress);

internal static class ScaffoldProjectTemplates
{
    public const string CSharp = "csharp";

    public static IReadOnlyList<ProjectTemplate> Catalog { get; } =
    [
        new(new("backups", CSharp, "Schedule a daily local configuration backup with systemd.",
            ["Gantry.Modules.Linux"]), "GantryProjectTemplates.Backups.Build", Backups, "192.0.2.21"),
        new(new("docker", CSharp, "Deploy a Docker Compose web service bound to localhost.",
            ["Gantry.Modules.Docker"]), "GantryProjectTemplates.Docker.Build", Docker, "192.0.2.22"),
        new(new("monitoring", CSharp, "Check available disk space on Linux hosts.",
            []), "GantryProjectTemplates.Monitoring.Build", Monitoring, "192.0.2.23"),
        new(new("nginx", CSharp, "Install nginx and publish a sample site on Debian or Ubuntu.",
            ["Gantry.Modules.Apt"]), "GantryProjectTemplates.Nginx.Build", Nginx, "192.0.2.24")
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

    private const string Nginx = """"
        using System.Text;
        using Gantry.Core.Dsl;
        using Gantry.Core.Ir;
        using Gantry.Core.Platform;
        using Gantry.Modules.Apt;

        namespace GantryProjectTemplates;

        static class Nginx
        {
            public static Pipeline Build() =>
                PipelineBuilder.Build("nginx", pipeline =>
                    pipeline.Scope(new GroupSelector("nginx"), scope =>
                    {
                        scope.EnsureAptPackage("nginx", updateCache: true);

                        var config = """
                            server {
                                listen 8080;
                                server_name _;
                                location / {
                                    default_type text/plain;
                                    return 200 "Hello from Gantry\n";
                                }
                            }
                            """;
                        var site = scope.WriteFile(
                            scope.Platform.Linux("/etc/nginx/conf.d/gantry-example.conf"),
                            Encoding.UTF8.GetBytes(config + "\n"));
                        scope.ServiceEnsure(scope.Platform.Linux(new SystemdServiceSpec("nginx", Enabled: true)),
                            reloadOnChange: [site]);
                    }));
        }
        """";

    private const string Docker = """"
        using System.Text;
        using Gantry.Core.Dsl;
        using Gantry.Core.Ir;
        using Gantry.Modules.Docker;

        namespace GantryProjectTemplates;

        static class Docker
        {
            public static Pipeline Build() =>
                PipelineBuilder.Build("docker", pipeline =>
                    pipeline.Scope(new GroupSelector("docker"), scope =>
                    {
                        const string directory = "/opt/gantry-example";
                        const string composeFile = directory + "/compose.yaml";
                        var compose = """
                            services:
                              web:
                                image: nginx:1.28-alpine
                                restart: unless-stopped
                                ports:
                                  - "127.0.0.1:8081:80"
                            """;
                        scope.EnsureDirectory(scope.Platform.Linux(directory));
                        var written = scope.WriteFile(scope.Platform.Linux(composeFile),
                            Encoding.UTF8.GetBytes(compose + "\n"));
                        scope.EnsureComposeStack(composeFile, projectName: "gantry-example", recreateOnChange: [written]);
                    }));
        }
        """";

    private const string Monitoring = """
        using Gantry.Core.Dsl;
        using Gantry.Core.Ir;

        namespace GantryProjectTemplates;

        static class Monitoring
        {
            public static Pipeline Build() =>
                PipelineBuilder.Build("monitoring", pipeline =>
                    pipeline.Scope(new GroupSelector("monitoring"), scope =>
                    {
                        const int maximumDiskUsagePercent = 85;
                        var usage = scope.ReadExec(scope.Platform.Linux(new ShellCommand(
                            "LC_ALL=C df -P / | awk 'NR == 2 { sub(/%$/, \"\", $5); print $5 }'")),
                            name: "Read root filesystem usage");
                        var healthy = scope.Compute(usage, result =>
                            result.ExitCode == 0 &&
                            int.TryParse(result.StandardOutput.Trim(), out var percent) &&
                            percent < maximumDiskUsagePercent);
                        scope.Assert(healthy, name: $"Root filesystem usage is below {maximumDiskUsagePercent}%");
                    }));
        }
        """;

    private const string Backups = """"
        using Gantry.Core.Dsl;
        using Gantry.Core.Ir;
        using Gantry.Core.Platform;
        using Gantry.Modules.Linux;

        namespace GantryProjectTemplates;

        static class Backups
        {
            public static Pipeline Build() =>
                PipelineBuilder.Build("backups", pipeline =>
                    pipeline.Scope(new GroupSelector("backups"), scope =>
                    {
                        var access = new PosixFileAccess("root", "root",
                            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                        scope.EnsureDirectory(scope.Platform.Linux("/var/backups/gantry"), scope.Platform.Linux(access));
                        scope.EnsureSystemdTimer("gantry-etc-backup", ("""
                            [Service]
                            Type=oneshot
                            UMask=0077
                            ExecStart=/usr/bin/tar -czf /var/backups/gantry/etc.tar.gz.next -C / etc
                            ExecStart=/usr/bin/mv -f /var/backups/gantry/etc.tar.gz.next /var/backups/gantry/etc.tar.gz
                            """, """
                            [Timer]
                            OnCalendar=daily
                            Persistent=true

                            [Install]
                            WantedBy=timers.target
                            """));
                    }));
        }
        """";
}
