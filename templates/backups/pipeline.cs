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
