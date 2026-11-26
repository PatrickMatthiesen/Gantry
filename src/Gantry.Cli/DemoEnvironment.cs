using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using Gantry.Cli.Pipelines;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Engine;
using Gantry.Engine.Testing;
using Gantry.Secrets;

namespace Gantry.Cli;

internal sealed class DemoEnvironment
{
    private static readonly (ArtifactSpec Spec, byte[] Data) MetricsLinux = DemoArtifact(MetricsServicePipeline.DefaultLinux);
    private static readonly (ArtifactSpec Spec, byte[] Data) MetricsWindows = DemoArtifact(MetricsServicePipeline.DefaultWindows);
    private static readonly (ArtifactSpec Spec, byte[] Data) Panel = DemoArtifact(PelicanUpdatePipeline.DefaultPanel);
    private static readonly (ArtifactSpec Spec, byte[] Data) Wings = DemoArtifact(PelicanUpdatePipeline.DefaultWings);

    private readonly InMemoryTargetTransport _transport = new();
    private readonly (string Id, TargetOs Os)[] _inventory;

    public DemoEnvironment(EnvironmentConfig environment)
    {
        _inventory = Inventory(environment);
        foreach (var target in environment.Targets)
        {
            var host = _transport.AddHost(target);
            if (target.Os == TargetOs.Linux)
            {
                host.Files["/opt/AdGuardHome/AdGuardHome.yaml"] = "filtering: {rewrites: []}\n"u8.ToArray();
                host.Services["AdGuardHome"] = ServiceState.Running;
                host.Services["metrics-agent"] = ServiceState.Running;
                host.Services["wings"] = ServiceState.Running;
                AddArtifact(host, MetricsLinux);
                AddArtifact(host, Panel);
                AddArtifact(host, Wings);
                host.CommandHandler = (_, command, _) =>
                    ValueTask.FromResult<CommandResult?>(command.Script.EndsWith("/usr/local/bin/wings version",
                        StringComparison.Ordinal) ? new CommandResult(0, "Wings 1.0.0", "") : null);
            }
            else
            {
                host.Services["MetricsAgent"] = ServiceState.Running;
                AddArtifact(host, MetricsWindows);
            }
        }
    }

    public bool MatchesInventory(EnvironmentConfig environment) => _inventory.SequenceEqual(Inventory(environment));

    public GantryEngine CreateEngine(EnvironmentConfig environment, bool skipSecrets)
    {
        var secret = MetricsServicePipeline.DefaultSecret;
        var providers = environment.SecretProviders.Select(config => new InMemorySecretProvider(config.Id,
            config.Id == secret.Provider
                ? new Dictionary<string, string> { [secret.Key] = """{"token":"gantry-demo-metrics-token"}""" }
                : new Dictionary<string, string>()));
        return new GantryEngine(_transport, new CompositeSecretResolver(providers), skipSecrets);
    }

    public Pipeline PipelineFor(Pipeline pipeline) => pipeline.Name switch
    {
        MetricsServicePipeline.Name => MetricsServicePipeline.Build(MetricsLinux.Spec, MetricsWindows.Spec),
        PelicanUpdatePipeline.Name => PelicanUpdatePipeline.Build(Panel.Spec, Wings.Spec),
        _ => pipeline
    };

    private static (string Id, TargetOs Os)[] Inventory(EnvironmentConfig environment) =>
        environment.Targets.Select(target => (target.Id, target.Os)).ToArray();

    private static void AddArtifact(InMemoryTarget host, (ArtifactSpec Spec, byte[] Data) artifact) =>
        host.Artifacts.AddOrUpdate(artifact.Spec.Source, artifact.Data, (_, _) => artifact.Data);

    private static (ArtifactSpec Spec, byte[] Data) DemoArtifact(ArtifactSpec spec)
    {
        var payload = "Gantry demo artifact\n"u8.ToArray();
        var data = payload;
        if (spec.Extract)
        {
            using var output = new MemoryStream();
            if (spec.Source.AbsolutePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
                using var file = zip.CreateEntry("demo.txt").Open();
                file.Write(payload);
            }
            else
            {
                using var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true);
                using var tar = new TarWriter(gzip, TarEntryFormat.Ustar, leaveOpen: true);
                using var file = new MemoryStream(payload);
                tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "demo.txt") { DataStream = file });
            }
            data = output.ToArray();
        }
        return (spec with { Sha256 = Convert.ToHexString(SHA256.HashData(data)) }, data);
    }
}
