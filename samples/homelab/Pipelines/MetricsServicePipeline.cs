using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;

namespace Gantry.Samples.Homelab;

public static class MetricsServicePipeline
{
    public const string Name = "metrics-service";

    internal static ArtifactSpec DefaultLinux { get; } =
        new(new Uri("https://artifacts.example.com/metrics/1.4.0/linux-amd64.tar.gz"),
            new string('0', 64), "/opt/metrics-agent", Extract: true);

    internal static ArtifactSpec DefaultWindows { get; } =
        new(new Uri("https://artifacts.example.com/metrics/1.4.0/windows-amd64.zip"),
            new string('0', 64), @"C:\Program Files\Metrics Agent", Extract: true);

    internal static SecretRef DefaultSecret { get; } = new("homelab-vault", "metrics-agent-config");

    internal static Pipeline BuildFromInputs(PipelineInputs inputs) => Build(
        HomelabInputs.Artifact(inputs, "metricsLinux", DefaultLinux),
        HomelabInputs.Artifact(inputs, "metricsWindows", DefaultWindows),
        inputs.Get("metricsSecret", DefaultSecret));

    public static Pipeline Build(ArtifactSpec? linux = null, ArtifactSpec? windows = null, SecretRef? secret = null)
    {
        linux ??= DefaultLinux;
        windows ??= DefaultWindows;
        secret ??= DefaultSecret;

        return PipelineBuilder.Build(Name, pipeline =>
        {
            var artifacts = pipeline.Platform.Select(linux, windows);
            var configPath = pipeline.Platform.Select("/etc/metrics-agent/credentials.json",
                @"C:\ProgramData\Metrics Agent\credentials.json");
            var access = pipeline.Platform.Select(
                new PosixFileAccess("metrics-agent", "metrics-agent", UnixFileMode.UserRead | UnixFileMode.UserWrite),
                new NtfsFileAccess([@"NT SERVICE\MetricsAgent"], [], [@"BUILTIN\Administrators", "SYSTEM"]));
            var service = pipeline.Platform.Select(
                new SystemdServiceSpec("metrics-agent", "metrics-agent", "/opt/metrics-agent", Enabled: true),
                new WindowsServiceSpec("MetricsAgent", @"NT SERVICE\MetricsAgent", WindowsServiceStartupType.Automatic));

            pipeline.Scope(new GroupSelector("metrics"), scope =>
            {
                var installed = scope.ArtifactInstall(artifacts, "Install metrics agent 1.4.0");
                var configured = scope.WriteSecretFile(configPath, secret, access, "Write metrics agent credentials (redacted)");
                scope.ServiceEnsure(service, restartOnChange: [installed, configured], name: "Ensure metrics agent is running");
            }, dispatch: new DispatchPolicy.Batch(2), name: "Roll out metrics agent");
        });
    }
}
