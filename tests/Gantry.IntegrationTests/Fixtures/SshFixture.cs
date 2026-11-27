using System.Diagnostics;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Images;
using DotNet.Testcontainers.Networks;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Engine;
using Gantry.Secrets;
using Gantry.Transport.Ssh;
using Renci.SshNet;
using Xunit;

namespace Gantry.IntegrationTests.Fixtures;

[CollectionDefinition(Name)]
public sealed class SshCollection : ICollectionFixture<SshFixture>
{
    public const string Name = "Docker SSH";
}

public sealed class SshFixture : IAsyncLifetime
{
    private readonly DirectoryInfo _keys = Directory.CreateTempSubdirectory("gantry-ssh-");
    private readonly IFutureDockerImage _image = new ImageFromDockerfileBuilder()
        .WithDockerfileDirectory(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Sshd"))
        .Build();
    private readonly List<IContainer> _containers = [];
    private readonly List<INetwork> _networks = [];

    private PrivateKeyFile? _identity;

    public string KeyPath => Path.Combine(_keys.FullName, "id_ed25519");
    public string SudoPassword { get; } = Guid.NewGuid().ToString("N");
    public SshServer Server { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        using var keygen = Process.Start(new ProcessStartInfo("ssh-keygen")
        {
            ArgumentList = { "-q", "-t", "ed25519", "-N", "", "-f", KeyPath },
            UseShellExecute = false
        }) ?? throw new InvalidOperationException("Could not start ssh-keygen.");
        await keygen.WaitForExitAsync(timeout.Token);
        Assert.Equal(0, keygen.ExitCode);
        _identity = new PrivateKeyFile(KeyPath);
        await _image.CreateAsync(timeout.Token);
        Server = await StartAsync(cancellationToken: timeout.Token);
    }

    public async Task<INetwork> CreateNetworkAsync()
    {
        var network = new NetworkBuilder().Build();
        _networks.Add(network);
        await network.CreateAsync();
        return network;
    }

    public async Task<SshServer> StartAsync(INetwork? network = null, string? alias = null, bool publish = true,
        string? allowedUser = null, CancellationToken cancellationToken = default)
    {
        var builder = new ContainerBuilder(_image)
            .WithEnvironment("GANTRY_TEST_SUDO_PASSWORD", SudoPassword)
            .WithResourceMapping(await File.ReadAllBytesAsync(KeyPath + ".pub", cancellationToken), new FileInfo("/fixture-key.pub"))
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(22));
        if (publish)
            builder = builder.WithPortBinding(22, true);
        if (network is not null)
            builder = builder.WithNetwork(network).WithNetworkAliases(alias!);
        if (allowedUser is not null)
            builder = builder.WithEnvironment("GANTRY_ALLOWED_USER", allowedUser);
        var container = builder.Build();
        _containers.Add(container);
        await container.StartAsync(cancellationToken);
        var key = await ExecAsync(container, "ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub");
        return new SshServer(container, publish ? container.Hostname : alias!,
            publish ? container.GetMappedPublicPort(22) : 22, key.Split(' ')[1]);
    }

    public static async Task<string> ExecAsync(IContainer container, string script)
    {
        var result = await container.ExecAsync(["sh", "-ec", script]);
        Assert.True(result.ExitCode == 0, result.Stderr);
        return result.Stdout.Trim();
    }

    public SshTargetTransport Transport(Func<TargetHost, string?>? password = null, Action<TargetHost>? connected = null)
    {
        return new SshTargetTransport(target =>
        {
            connected?.Invoke(target);
            return new ConnectionInfo(target.Address, target.Port, target.User!,
                new PrivateKeyAuthenticationMethod(target.User!, _identity!))
            {
                Timeout = TimeSpan.FromSeconds(10)
            };
        }, (target, key) => target.Variables["sshHostKeySha256"] as string == "SHA256:" + key.FingerPrintSHA256,
            password);
    }

    public static async Task<CommandResult> RunAsync(ITargetSession session, string script)
    {
        var result = await session.ExecuteAsync(new ShellCommand(script));
        Assert.True(result.ExitCode == 0, result.StandardError);
        return result;
    }

    public static EngineRequest Request(TargetHost target, string name, Action<PipelineBuilder> build) =>
        new(PipelineBuilder.Build(name, build), new EnvironmentConfig("integration") { Targets = [target] });

    public static GantryEngine Engine(ITargetTransport transport) => new(transport, new CompositeSecretResolver([]));

    public static void AssertSuccess(ApplyResult result) =>
        Assert.True(result.Succeeded, string.Join(Environment.NewLine, result.Diagnostics));

    public async Task DisposeAsync()
    {
        try
        {
            foreach (var container in Enumerable.Reverse(_containers))
                await container.DisposeAsync();
            foreach (var network in _networks)
                await network.DisposeAsync();
            await _image.DisposeAsync();
        }
        finally
        {
            _identity?.Dispose();
            _keys.Delete(recursive: true);
        }
    }
}

public sealed record SshServer(IContainer Container, string Host, int Port, string Pin)
{
    public TargetHost Target(string user = "gantry", bool elevate = false) =>
        new("ssh", Host, TargetOs.Linux)
        {
            User = user,
            Port = Port,
            Elevate = elevate,
            Variables = new Dictionary<string, object?> { ["sshHostKeySha256"] = Pin }
        };

    public Task<string> ExecAsync(string script) => SshFixture.ExecAsync(Container, script);
}
