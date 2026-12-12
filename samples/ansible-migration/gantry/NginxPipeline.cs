using System.Text;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Platform;

namespace Gantry.Samples.AnsibleMigration;

internal static class NginxPipeline
{
    public const string Name = "nginx";

    public static Pipeline Build() =>
        PipelineBuilder.Build(Name, pipeline =>
            pipeline.Scope(new GroupSelector("nginx"), scope =>
            {
                var serverName = scope.TargetVar<string>("nginx_server_name");
                var config = scope.Compute<string, ReadOnlyMemory<byte>>(serverName, RenderConfig);
                var access = new PosixFileAccess("root", "root",
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                var written = scope.WriteFile(scope.Platform.Linux("/etc/nginx/conf.d/gantry-example.conf"),
                    config, scope.Platform.Linux(access), name: "Write nginx configuration");
                scope.When(scope.Compute(written, change => change.Changed), handler =>
                    handler.ServiceEnsure(handler.Platform.Linux(new SystemdServiceSpec("nginx")),
                        name: "Reload nginx on change", reloadOnChange: [written]),
                    name: "Check nginx configuration change");
            }));

    private static ReadOnlyMemory<byte> RenderConfig(string serverName) =>
        Encoding.UTF8.GetBytes($$"""
            server {
                listen 8080;
                server_name {{serverName}};

                location / {
                    return 200 "Migrated to Gantry\n";
                }
            }

            """.ReplaceLineEndings("\n"));
}
