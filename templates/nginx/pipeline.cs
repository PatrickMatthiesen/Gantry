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
