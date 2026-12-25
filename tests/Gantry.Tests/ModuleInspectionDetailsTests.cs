using System.Text.Json;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Engine;
using Gantry.Modules.Apt;
using Gantry.Modules.Docker;
using Gantry.Modules.Linux;
using Gantry.Modules.Packages;
using Gantry.Modules.Windows;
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
            builder.Reconcile("example", "Inspection", probe,
                (_, _) => throw new InvalidOperationException("The probe decision must not run."),
                (bool _, IValueReader _) => throw new InvalidOperationException("The apply callback must not run."),
                planDetails: "Plan text", inspectionDetails: metadata);
            builder.Reconcile("example", "Plan only", probe,
                (_, _) => new ReconcilePlan<bool>(false, false), (_, _) => new ShellCommand("apply"),
                planDetails: "Plan only");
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
                Assert.Equal("Plan only", reconcile.PlanDetails);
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
    public void LinuxInspectionDescribesAccountsAndTimersWithoutFreeFormContents()
    {
        var pipeline = PipelineBuilder.Build("Linux declarations", graph =>
        {
            graph.EnsureLinuxUser("demo", uid: 1001, primaryGroup: "operators", comment: "private-marker");
            graph.EnsureLinuxGroup("operators", gid: 1002);
            graph.EnsureLinuxGroupMember("operators", "demo");
            graph.EnsureSystemdTimer("demo-job", "/usr/bin/private-marker", "daily");
            graph.EnsureSystemdTimer("old-job", state: LinuxResourceState.Absent);
        });
        var inspection = Inspect(pipeline, TargetOs.Linux);
        var reconciles = inspection.Tree.Where(node => node.ReconcileKind is not null).ToArray();

        Assert.Equal(9, reconciles.Length);
        Assert.Equal("1001", reconciles[0].Details!["uid"]);
        Assert.Equal("operators", reconciles[1].Details!["group"]);
        Assert.Equal("demo", reconciles[2].Details!["member"]);
        Assert.All(reconciles[3..6], node =>
        {
            Assert.Equal("demo-job.timer", node.Details!["timerUnit"]);
            Assert.Equal("present", node.Details["state"]);
        });
        Assert.All(reconciles[6..], node =>
        {
            Assert.Equal("old-job.service", node.Details!["serviceUnit"]);
            Assert.Equal("absent", node.Details["state"]);
        });
        Assert.DoesNotContain("private-marker", JsonSerializer.Serialize(inspection));
    }

    [Fact]
    public void WindowsInspectionDescribesResourcesWithoutPayloadsOrCredentials()
    {
        const string thumbprint = "1234567890123456789012345678901234567890";
        var pipeline = PipelineBuilder.Build("Windows declarations", graph =>
        {
            graph.EnsureWindowsLocalUser(new("demo") { FullName = "private-marker", Enabled = false });
            graph.EnsureWindowsLocalUser(new("old", WindowsResourceState.Absent));
            graph.EnsureWindowsLocalGroupMember("Operators", "demo");
            graph.EnsureWindowsUserRight("SeServiceLogonRight", "demo");
            graph.EnsureRegistryValue(new(WindowsRegistryHive.LocalMachine, WindowsRegistryView.Registry64,
                @"Software\Example", "ApiToken", Value: "private-marker"));
            graph.EnsureWindowsFirewallRule(new("status") { Description = "private-marker" });
            graph.EnsureScheduledTask(new("report")
            {
                Executable = @"C:\Tools\report.exe",
                Arguments = "--token private-marker",
                Trigger = new(WindowsScheduledTaskTriggerKind.AtStartup)
            });
            graph.EnsureScheduledTask(new("old-report") { State = WindowsResourceState.Absent });
            graph.EnsureWindowsCertificate(new(thumbprint)
            {
                SourcePath = @"C:\Staging\private-marker.pfx",
                PasswordFilePath = @"C:\Staging\private-marker.txt"
            });
            graph.EnsureWindowsFeature(new("Web-Server") { Source = @"C:\Staging\private-marker" });
            graph.EnsurePackage(new WindowsInstaller(@"C:\Installers\tool.exe")
            {
                UninstallKeyName = "example-tool",
                SilentArguments = ["/quiet", "/property=private-marker"]
            });
        });
        var inspection = Inspect(pipeline, TargetOs.Windows);
        var nodes = inspection.Tree;

        Assert.Equal("demo", nodes[0].Details!["user"]);
        Assert.Equal("absent", nodes[1].Details!["state"]);
        Assert.Equal("Operators", nodes[2].Details!["group"]);
        Assert.Equal("SeServiceLogonRight", nodes[3].Details!["right"]);
        Assert.Equal("String", nodes[4].Details!["valueKind"]);
        Assert.Equal("status", nodes[5].Details!["ruleName"]);
        Assert.Equal("AtStartup", nodes[6].Details!["trigger"]);
        Assert.Equal("absent", nodes[7].Details!["state"]);
        Assert.Equal(thumbprint, nodes[8].Details!["thumbprint"]);
        Assert.Equal("Web-Server", nodes[9].Details!["feature"]);
        Assert.Equal("example-tool", nodes[10].Details!["uninstallKeyName"]);
        Assert.DoesNotContain("private-marker", JsonSerializer.Serialize(inspection));
    }

    private static PipelineInspection Inspect(Pipeline pipeline, TargetOs os) =>
        PipelineInspector.InspectDetailed(new EngineRequest(pipeline, new EnvironmentConfig("test")
        {
            Targets = [new TargetHost("node", "node", os)]
        }));

    [Fact]
    public void LinuxConfigRemovalDetailsIncludeOnlyPathAndState()
    {
        var pipeline = PipelineBuilder.Build("Linux configuration", builder =>
            builder.EnsureSudoersRule("demo", state: LinuxResourceState.Absent));

        var details = Assert.Single(Inspect(pipeline, TargetOs.Linux).Tree).Details!;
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
