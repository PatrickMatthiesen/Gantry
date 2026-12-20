using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Modules.Apt;
using Gantry.Modules.Docker;
using Gantry.Modules.Linux;
using Gantry.Modules.Packages;
using Xunit;

namespace Gantry.Tests;

public sealed class ModuleInspectionDetailsTests
{
    [Fact]
    public void ReconcileCopiesInspectionDetailsAndKeepsPlanDetailsSeparate()
    {
        var metadata = new Dictionary<string, string> { ["state"] = "present" };
        var pipeline = PipelineBuilder.Build("Declarations", builder =>
        {
            var probe = builder.Platform.Linux(new ShellCommand("probe"));
            builder.Reconcile("example", "Inspection", "Plan text", metadata, probe,
                (_, _) => throw new InvalidOperationException("The probe decision must not run."),
                (bool _, IValueReader _) => throw new InvalidOperationException("The apply callback must not run."));
            builder.Reconcile("example", "Legacy", "Legacy text", probe,
                (_, _) => new ReconcilePlan<bool>(false, false), (_, _) => new ShellCommand("apply"));
            metadata["state"] = "absent";
            metadata.Add("other", "added later");
        });

        Assert.Collection(pipeline.Body,
            node =>
            {
                var reconcile = Assert.IsAssignableFrom<ReconcileNode>(node);
                Assert.Equal("Plan text", reconcile.PlanDetails);
                Assert.NotNull(reconcile.InspectionDetails);
                Assert.Equal(new KeyValuePair<string, string>("state", "present"), Assert.Single(reconcile.InspectionDetails));
            },
            node =>
            {
                var reconcile = Assert.IsAssignableFrom<ReconcileNode>(node);
                Assert.Equal("Legacy text", reconcile.PlanDetails);
                Assert.Null(reconcile.InspectionDetails);
            });
    }

    [Fact]
    public void AptDetailsIncludePinsAndCachePolicy()
    {
        var pipeline = PipelineBuilder.Build("APT packages", builder => builder.EnsureAptPackages(
            new Dictionary<string, string> { ["curl"] = "1:7.88.1-10", ["jq"] = "1.6-2.1" },
            updateCache: true, noInstallRecommends: true, cacheValidTime: TimeSpan.FromHours(1)));

        var details = Details(pipeline);
        Assert.Equal("curl, jq", details["packages"]);
        Assert.Equal("curl=1:7.88.1-10, jq=1.6-2.1", details["exactVersions"]);
        Assert.Equal("present", details["state"]);
        Assert.Equal("true", details["updateCache"]);
        Assert.Equal("01:00:00", details["cacheValidTime"]);
        Assert.Equal("true", details["noInstallRecommends"]);
    }

    [Fact]
    public void AptSystemUpgradeDetailsIncludeUpgradePolicy()
    {
        var pipeline = PipelineBuilder.Build("APT upgrade", builder => builder.EnsureAptSystemUpgrade(
            AptUpgradeMode.Full, updateCache: false, autoremove: true, autoclean: true, cacheValidTime: TimeSpan.Zero));

        var details = Details(pipeline);
        Assert.Equal("full", details["mode"]);
        Assert.Equal("false", details["updateCache"]);
        Assert.Equal("00:00:00", details["cacheValidTime"]);
        Assert.Equal("true", details["autoremove"]);
        Assert.Equal("true", details["autoclean"]);
    }

    [Fact]
    public void PortablePackageVariantsCarryTheirOwnDeclarations()
    {
        var pipeline = PipelineBuilder.Build("Portable packages", builder => builder.EnsurePackages(
            [new PackageSpec("httpd", Apt: "apache2", WinGet: "Apache.HTTPServer")], PackageState.Latest));

        var variants = Assert.IsType<ReconcileByTargetNode>(Assert.Single(pipeline.Body)).Variants;
        AssertDetails("apt", "apache2", "upgradeOnly");
        AssertDetails("dnf", "httpd", "latest");
        AssertDetails("winget", "Apache.HTTPServer", "latest");

        void AssertDetails(string manager, string package, string state)
        {
            var details = variants[manager].InspectionDetails;
            Assert.NotNull(details);
            Assert.Equal(package, details["packages"]);
            Assert.Equal(state, details["state"]);
            Assert.DoesNotContain("exactVersions", details.Keys);
        }
    }

    [Fact]
    public void ComposeDetailsIncludeOrderedFilesAndPoliciesWithoutEnvironmentFile()
    {
        var pipeline = PipelineBuilder.Build("Compose stack", builder => builder.EnsureComposeStack(
            ["compose.yaml", "override.yaml"], projectName: "demo", envFile: "private.env",
            profiles: ["web"], pull: ComposePullPolicy.Always, removeOrphans: true,
            wait: true, waitTimeout: TimeSpan.FromSeconds(45)));

        var details = Details(pipeline);
        Assert.Equal("compose.yaml, override.yaml", details["composeFiles"]);
        Assert.Equal("demo", details["projectName"]);
        Assert.Equal("web", details["profiles"]);
        Assert.Equal("running", details["state"]);
        Assert.Equal("always", details["pull"]);
        Assert.Equal("true", details["wait"]);
        Assert.Equal("00:00:45", details["waitTimeout"]);
        Assert.Equal("true", details["removeOrphans"]);
        Assert.DoesNotContain("envFile", details.Keys);
        Assert.DoesNotContain("private.env", details.Values);
    }

    [Fact]
    public void LinuxConfigRemovalDetailsIncludeOnlyPathAndState()
    {
        var pipeline = PipelineBuilder.Build("Linux configuration", builder =>
            builder.EnsureSudoersRule("demo", state: LinuxResourceState.Absent));

        var details = Details(pipeline);
        Assert.Equal(2, details.Count);
        Assert.Equal("/etc/sudoers.d/demo", details["path"]);
        Assert.Equal("absent", details["state"]);
    }

    private static IReadOnlyDictionary<string, string> Details(Pipeline pipeline)
    {
        var details = Assert.IsAssignableFrom<ReconcileNode>(Assert.Single(pipeline.Body)).InspectionDetails;
        Assert.NotNull(details);
        return details;
    }
}
