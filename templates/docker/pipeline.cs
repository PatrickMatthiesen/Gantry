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
