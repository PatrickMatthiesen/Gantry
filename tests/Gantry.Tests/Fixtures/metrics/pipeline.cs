using System.Text;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;

namespace Gantry.Tests.Fixtures;

// A pipeline.cs factory with the same signature a Gantry host registers.
internal static class MetricsProject
{
    private static readonly InputSchema Schema = new([
        new("endpoint", InputFieldType.String, Required: true),
        new("credentials", InputFieldType.SecretRef, Required: true)
    ]);

    public static Pipeline Build(IReadOnlyDictionary<string, object?> inputs)
    {
        var values = new PipelineInputs(inputs);
        var endpoint = values.Get("endpoint", "");
        var credentials = values.Get("credentials", new SecretRef("vault", "metrics"));

        return PipelineBuilder.Build("metrics", pipeline =>
            pipeline.Scope(new GroupSelector("metrics"), scope =>
            {
                var probe = scope.ReadExec(new ShellCommand("metrics-agent --version"), name: "Check agent version");
                scope.Assert(scope.Compute(probe, result =>
                    result.ExitCode == 0 && result.StandardOutput.Trim() == "1.4.0"), name: "Require agent 1.4.0");

                var hostname = scope.TargetVar<string>("fqdn");
                var content = scope.Compute<string, ReadOnlyMemory<byte>>(hostname,
                    host => Encoding.UTF8.GetBytes($"endpoint={endpoint}\nhost={host}\n"));
                scope.WriteFile(scope.Platform.Linux("/etc/metrics/config"), content, name: "Write configuration");
                scope.WriteSecretFile(scope.Platform.Linux("/etc/metrics/credentials"), credentials,
                    scope.Platform.Linux(new PosixFileAccess(null, null, UnixFileMode.UserRead | UnixFileMode.UserWrite)),
                    name: "Write credentials");
                scope.ServiceEnsure(scope.Platform.Linux(new SystemdServiceSpec("metrics-agent")), name: "Start agent");
            }), Schema);
    }
}
