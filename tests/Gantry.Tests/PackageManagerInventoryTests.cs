using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Engine;
using Xunit;

namespace Gantry.Tests;

public sealed class PackageManagerInventoryTests
{
    [Fact]
    public void LegacyHostFileAcceptsPackageManagerAsItsOnlyVariable()
    {
        var environment = LoadProject("packageManager: dnf");
        var host = Assert.Single(environment.Targets);

        Assert.Null(host.PackageManager);
        Assert.Null(host.PackageManagerOrigin);
        var variable = Assert.Single(host.Variables);
        Assert.Equal("packageManager", variable.Key);
        Assert.Equal("dnf", variable.Value);
        var entry = Assert.Single(Check(environment).Provenance, entry => entry.Key == "packageManager");
        Assert.Equal("target:node", entry.Scope);
    }

    [Fact]
    public void LegacyHostVariablesPreserveInheritedPackageManager()
    {
        var environment = LoadProject("""
            packageManager: custom catalog
            customChannel: stable
            """, inheritedPackageManager: "apt");
        var host = Assert.Single(environment.Targets);

        Assert.Equal("apt", host.PackageManager);
        var origin = new ConfigOrigin(ConfigLayer.Target, environment.SourceFile, 2);
        Assert.Equal(origin, host.PackageManagerOrigin);
        Assert.Equal("custom catalog", host.Variables["packageManager"]);
        Assert.Equal("stable", host.Variables["customChannel"]);

        var provenance = Check(environment, redact: true).Provenance;
        Assert.Contains(new ResolvedValueInfo("packageManager", "targetPolicy:node", "apt", origin), provenance);
        var variable = Assert.Single(provenance, entry => entry is { Key: "packageManager", Scope: "target:node" });
        Assert.Equal("[redacted]", variable.DisplayValue);
    }

    [Theory]
    [InlineData("id: node")]
    [InlineData("variables: {}")]
    public void ExplicitHostObjectCanOverrideInheritedPackageManager(string targetField)
    {
        var environment = LoadProject($"{targetField}\npackageManager: dnf", inheritedPackageManager: "apt");
        var host = Assert.Single(environment.Targets);

        Assert.Equal("dnf", host.PackageManager);
        var hostFile = Path.Combine(Path.GetDirectoryName(environment.SourceFile!)!, "app", "hosts", "node.yaml");
        Assert.Equal(new ConfigOrigin(ConfigLayer.Target, hostFile, 2), host.PackageManagerOrigin);
        Assert.Empty(host.Variables);
    }

    private static CheckResult Check(EnvironmentConfig environment, bool redact = false) =>
        new PipelineChecker().Check(new EngineRequest(new Pipeline("check", []), environment)
        {
            RedactConfigurationValues = redact
        });

    private static EnvironmentConfig LoadProject(string hostYaml, string? inheritedPackageManager = null)
    {
        var root = Directory.CreateTempSubdirectory("gantry-package-manager-inventory-");
        try
        {
            var packageManagerField = inheritedPackageManager is null ? "" : $", packageManager: {inheritedPackageManager}";
            File.WriteAllText(Path.Combine(root.FullName, "env.yaml"),
                $"targets:\n  - {{id: node, address: node, os: linux{packageManagerField}}}");
            var hosts = root.CreateSubdirectory(Path.Combine("app", "hosts"));
            File.WriteAllText(Path.Combine(hosts.FullName, "node.yaml"), hostYaml);

            var environment = new SolutionLoader().LoadEnvironment(root.FullName);
            return environment.ProjectConfigs["app"];
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
