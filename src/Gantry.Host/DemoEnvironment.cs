using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using Gantry.Cli.Pipelines;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Engine;
using Gantry.Engine.Testing;
using Gantry.Secrets;

namespace Gantry.Cli;

internal sealed class DemoEnvironment
{
    private readonly InMemoryTargetTransport _transport = new();
    private readonly Dictionary<TargetOs, List<InMemoryTarget>> _hosts = new()
    {
        [TargetOs.Linux] = [],
        [TargetOs.Windows] = []
    };
    private readonly (string Id, TargetOs Os)[] _inventory;
    private readonly bool _homelab;

    public DemoEnvironment(EnvironmentConfig environment, bool homelab)
    {
        _inventory = Inventory(environment);
        _homelab = homelab;
        foreach (var target in environment.Targets)
        {
            var host = _transport.AddHost(target);
            _hosts[target.Os].Add(host);
            if (!_homelab)
                continue;

            if (target.Os == TargetOs.Linux)
            {
                host.Files["/opt/AdGuardHome/AdGuardHome.yaml"] = "filtering: {rewrites: []}\n"u8.ToArray();
                host.Services["AdGuardHome"] = ServiceState.Running;
                host.Services["metrics-agent"] = ServiceState.Running;
                host.Services["wings"] = ServiceState.Running;
            }
            else
            {
                host.Services["MetricsAgent"] = ServiceState.Running;
            }
        }
    }

    public bool MatchesInventory(EnvironmentConfig environment) => _inventory.SequenceEqual(Inventory(environment));

    public GantryEngine CreateEngine(EnvironmentConfig environment, bool skipSecrets,
        Func<SecretProviderConfig, SecretProviderValidationError?> validateProvider)
    {
        if (!_homelab)
            return new GantryEngine(_transport, new CompositeSecretResolver([]), skipSecrets, validateProvider);

        var inputs = new PipelineInputs(environment.Inputs);
        var secret = inputs.Get("metricsSecret", MetricsServicePipeline.DefaultSecret);
        var wingsVersion = inputs.Get("pelicanWingsVersion", "1.0.0");
        foreach (var host in _hosts[TargetOs.Linux])
        {
            host.CommandHandler = (_, command, _) =>
                ValueTask.FromResult<CommandResult?>(command.Script.EndsWith("/usr/local/bin/wings version",
                    StringComparison.Ordinal) ? new CommandResult(0, $"Wings {wingsVersion}", "") : null);
        }
        var providers = environment.SecretProviders.Select(config => new InMemorySecretProvider(config.Id,
            config.Id == secret.Provider
                ? new Dictionary<string, string> { [secret.Key] = """{"token":"gantry-demo-metrics-token"}""" }
                : new Dictionary<string, string>()));
        return new GantryEngine(_transport, new CompositeSecretResolver(providers), skipSecrets, validateProvider);
    }

    public Pipeline PipelineFor(Pipeline pipeline) => pipeline with { Body = [.. pipeline.Body.Select(Prepare)] };

    private IrNode Prepare(IrNode node) => node switch
    {
        ScopeNode scope => scope with { Body = scope.Body.Select(Prepare).ToArray() },
        ArtifactInstallNode install => install with { Artifact = DemoProfile(install.Artifact) },
        _ => node
    };

    private PlatformProfile<ArtifactSpec> DemoProfile(PlatformProfile<ArtifactSpec> profile)
    {
        if (!profile.HasLinux)
            return PlatformProfile<ArtifactSpec>.WindowsOnly(PrepareArtifact(profile.Windows, TargetOs.Windows));
        var linux = PrepareArtifact(profile.Linux, TargetOs.Linux);
        return profile.HasWindows ? PlatformProfile.Select(linux, PrepareArtifact(profile.Windows, TargetOs.Windows))
            : PlatformProfile<ArtifactSpec>.LinuxOnly(linux);
    }

    private ArtifactSpec PrepareArtifact(ArtifactSpec spec, TargetOs os)
    {
        var (demo, data) = DemoArtifact(spec);
        foreach (var host in _hosts[os])
            host.Artifacts[demo.Source] = data;
        return demo;
    }

    private static (string Id, TargetOs Os)[] Inventory(EnvironmentConfig environment) =>
        environment.Targets.Select(target => (target.Id, target.Os)).ToArray();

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
