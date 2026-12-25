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
