using System.Text.Json;
using Gantry.Cli;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Engine;
using Spectre.Console;
using Xunit;

namespace Gantry.Tests;

public sealed class ProxyConfigTests
{
    [Fact]
    public void MergesProxyDefinitionsAndResolvesDefaultsAcrossLayers()
    {
        using var files = new ConfigurationFiles();
        var manifest = files.Write("gantry.solution.yaml", """
            name: test
            defaultProxy: shared
            sshProxies:
              shared: { kind: proxyJump, host: solution.example.com }
              other: { kind: proxyJump, host: other.example.com }
            """);
        files.Write("environments/lab.yaml", """
            targets: [{ id: node, address: node.lab.example.com, os: linux }]
            """);
        var environmentFile = files.Write("environments/home/env.yaml", """
            defaultProxy: local
            sshProxies:
              shared: { kind: proxyJump, host: environment.example.com }
              local: { kind: proxyJump, host: local.example.com }
            targets:
              - { id: node, address: node.home.example.com, os: linux }
              - { id: explicit, address: explicit.home.example.com, os: linux, proxy: shared }
            """);
        var projectFile = files.Write("environments/home/metrics/config.yaml", """
            defaultProxy: shared
            sshProxies:
              shared:
                kind: pamProxy
                preset: custom
                host: project.example.com
                port: 2222
                hostKeySha256: SHA256:example
                vaultUser: operator
                user: bastion
                domain: corp
                service: OpenSSH
                identityKey: ~/.ssh/gantry
                usernameTemplate: '{vaultUser}@{targetUser}@{targetAddress}'
                fileTransfer: shell
                connectTimeoutSeconds: 12
            """);
        var hostFile = files.Write("environments/home/metrics/hosts/explicit.yaml", """
            proxy: other
            """);

        var solution = new SolutionLoader().Load(manifest);
        var lab = Assert.Single(solution.Environments, environment => environment.Name == "lab");
        var home = Assert.Single(solution.Environments, environment => environment.Name == "home");
        var project = home.ProjectConfigs["metrics"];
        Assert.Equal("shared", solution.DefaultProxy);
        Assert.Equal("solution.example.com", solution.SshProxies["shared"].Host);
        Assert.Equal("environment.example.com", home.SshProxies["shared"].Host);
        Assert.Equal("local", home.DefaultProxy);
        Assert.Equal("shared", project.DefaultProxy);
        Assert.Equal("local.example.com", project.SshProxies["local"].Host);
        Assert.Equal(new SshProxyConfig("shared", SshProxyKind.PamProxy, "project.example.com")
        {
            Preset = PamProxyPreset.Custom,
            Port = 2222,
            HostKeySha256 = "SHA256:example",
            VaultUser = "operator",
            User = "bastion",
            Domain = "corp",
            Service = "OpenSSH",
            IdentityKey = "~/.ssh/gantry",
            UsernameTemplate = "{vaultUser}@{targetUser}@{targetAddress}",
            FileTransfer = FileTransferMode.Shell,
            ConnectTimeoutSeconds = 12
        }, project.SshProxies["shared"]);
        AssertSelection(lab, "node", "shared", ConfigLayer.SolutionDefaults, manifest, 2);
        AssertSelection(home, "node", "local", ConfigLayer.Environment, environmentFile, 1);
        AssertSelection(home, "explicit", "shared", ConfigLayer.Target, environmentFile, 7);
        AssertSelection(project, "node", "shared", ConfigLayer.Project, projectFile, 1);
        AssertSelection(project, "explicit", "other", ConfigLayer.Target, hostFile, 1);
    }

    [Fact]
    public void ProjectDefaultAndHostOptOutStayInsideTheirProject()
    {
        using var files = new ConfigurationFiles();
        files.Write("env.yaml", """
            targets:
              - { id: proxied, address: proxied.example.com, os: linux }
              - { id: direct, address: direct.example.com, os: linux }
              - { id: alternate, address: alternate.example.com, os: linux }
            """);
        var projectFile = files.Write("metrics/config.yaml", """
            defaultProxy: corp-pam
            sshProxies:
              corp-pam: { kind: pamProxy, preset: cyberArkPsmp, host: pam.example.com }
              bastion: { kind: proxyJump, host: jump.example.com }
            targets:
              - { id: alternate, proxy: bastion }
            """);
        var hostFile = files.Write("metrics/direct.yaml", "proxy: NoNe");
        files.Write("adguard/config.yaml", "inputs: {}");

        var environment = new SolutionLoader().LoadEnvironment(files.Root);
        var metrics = environment.ProjectConfigs["metrics"];
        var adguard = environment.ProjectConfigs["adguard"];
        AssertSelection(metrics, "proxied", "corp-pam", ConfigLayer.Project, projectFile, 1);
        AssertSelection(metrics, "alternate", "bastion", ConfigLayer.Project, projectFile, 6);
        var direct = Assert.Single(metrics.Targets, target => target.Id == "direct");
        Assert.Null(direct.ResolvedProxy);
        Assert.Equal(new ConfigOrigin(ConfigLayer.Target, hostFile, 1), direct.ProxyOrigin);
        Assert.Contains(new ResolvedValueInfo("proxy", "target:direct", "none", direct.ProxyOrigin!), Check(metrics).Provenance);
        Assert.All(new[] { environment, adguard }, config =>
        {
            Assert.Null(config.DefaultProxy);
            Assert.Empty(config.SshProxies);
            Assert.All(config.Targets, target => Assert.Null(target.ResolvedProxy));
        });
    }

    [Fact]
    public async Task CheckExplainShowsProxySelectionAndItsSource()
    {
        using var files = new ConfigurationFiles();
        var manifest = files.Write("gantry.solution.yaml", """
            name: test
            projects: [Pipelines.csproj]
            """);
        files.Write("Pipelines.csproj",
            "<Project><PropertyGroup><GantryPipelineRegistry>homelab</GantryPipelineRegistry></PropertyGroup></Project>");
        files.Write("env.yaml", """
            name: home
            secretProviders: [{ id: homelab-vault, kind: env }]
            targets:
              - { id: node, address: node.example.com, os: linux, groups: [metrics] }
              - { id: other, address: other.example.com, os: linux, groups: [metrics] }
            """);
        var project = files.Write("metrics/config.yaml", """
            sshProxies:
              corp-pam: { kind: pamProxy, preset: wallix, host: pam.example.com }
            defaultProxy: corp-pam
            """);
        using var terminal = new StringWriter();
        using var json = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false },
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(terminal)
        });
        console.Profile.Width = 120;
        string[] args = ["check", "metrics-service", "--env", "home", "--target", "node",
            "--explain", "--solution", manifest];

        Assert.True(await Program.RunAsync(args, console: console) == 0, terminal.ToString());
        Assert.Contains("target:node", terminal.ToString());
        Assert.Contains(Path.Combine("metrics", "config.yaml") + ":3", terminal.ToString());
        Assert.True(await Program.RunAsync([.. args, "--json"], console: console, jsonOutput: json) == 0, json.ToString());
        using var document = JsonDocument.Parse(json.ToString());
        var entry = Assert.Single(document.RootElement.GetProperty("provenance").EnumerateArray(),
            value => value.GetProperty("scope").GetString() == "target:node");
        Assert.Equal("target:node", entry.GetProperty("scope").GetString());
        Assert.Equal("proxy", entry.GetProperty("key").GetString());
        Assert.Equal("corp-pam", entry.GetProperty("displayValue").GetString());
        var origin = entry.GetProperty("origin");
        Assert.Equal("project", origin.GetProperty("layer").GetString());
        Assert.Equal(project, origin.GetProperty("filePath").GetString());
        Assert.Equal(3, origin.GetProperty("line").GetInt32());
    }

    [Theory]
    [InlineData("corp-pma", "", 1)]
    [InlineData("corp-pam", ", proxy: corp-pma", 5)]
    public void ReportsUnknownProxyAtItsSelectionWithASpellingSuggestion(string defaultSelection,
        string explicitSelection, int expectedLine)
    {
        using var files = new ConfigurationFiles();
        var file = files.Write("lab.yaml", $$"""
            defaultProxy: {{defaultSelection}}
            sshProxies:
              corp-pam: { kind: proxyJump, host: jump.example.com }
            targets:
              - { id: node, address: node.example.com, os: linux{{explicitSelection}} }
            """);

        var environment = new SolutionLoader().LoadEnvironment(file);
        var diagnostic = Assert.Single(Check(environment).Diagnostics);
        Assert.Equal("PROXY_UNKNOWN", diagnostic.Code);
        Assert.Equal(file, diagnostic.FilePath);
        Assert.Equal(expectedLine, diagnostic.Line);
        Assert.Equal("Did you mean 'corp-pam'?", diagnostic.Suggestion);
    }

    [Theory]
    [InlineData("pam.example.com", 22, 30, "{targetUsername}", 8, "targetUsername")]
    [InlineData("pam.example.com", 65536, 30, "{targetUser}", 6, "port")]
    [InlineData("pam.example.com", 22, 0, "{targetUser}", 7, "connectTimeoutSeconds")]
    [InlineData("", 22, 30, "{targetUser}", 5, "host")]
    public void ValidatesOnlyProxyDefinitionsInUseAndReportsTheInvalidField(string host, int port,
        int timeout, string template, int line, string message)
    {
        using var files = new ConfigurationFiles();
        var file = files.Write("env.yaml", $$"""
            defaultProxy: corp-pam
            sshProxies:
              corp-pam:
                kind: pamProxy
                host: '{{host}}'
                port: {{port}}
                connectTimeoutSeconds: {{timeout}}
                usernameTemplate: '{{template}}'
              unused: { kind: proxyJump, port: 0 }
            targets:
              - { id: first, address: first.example.com, os: linux }
              - { id: second, address: second.example.com, os: linux }
            """);
        var environment = new SolutionLoader().LoadEnvironment(file);
        var diagnostic = Assert.Single(Check(environment).Diagnostics);
        Assert.Equal("PROXY_CONFIG_INVALID", diagnostic.Code);
        Assert.Equal(file, diagnostic.FilePath);
        Assert.Equal(line, diagnostic.Line);
        Assert.Contains(message, diagnostic.Message);
    }

    private static void AssertSelection(EnvironmentConfig environment, string targetId, string proxyId,
        ConfigLayer layer, string file, int line)
    {
        var target = Assert.Single(environment.Targets, target => target.Id == targetId);
        Assert.Same(environment.SshProxies[proxyId], target.ResolvedProxy);
        Assert.Equal(new ConfigOrigin(layer, file, line), target.ProxyOrigin);
    }

    private static CheckResult Check(EnvironmentConfig environment) =>
        new PipelineChecker().Check(new EngineRequest(new Pipeline("check", []), environment));

    private sealed class ConfigurationFiles : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("gantry-proxy-");

        public string Root => _root.FullName;

        public string Write(string relativePath, string content)
        {
            var path = Path.GetFullPath(Path.Combine(Root, relativePath));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
            return path;
        }

        public void Dispose() => _root.Delete(recursive: true);
    }
}
