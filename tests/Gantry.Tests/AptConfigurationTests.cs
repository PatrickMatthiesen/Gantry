using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Modules.Apt;
using Gantry.Testing;
using Xunit;

namespace Gantry.Tests;

public sealed class AptConfigurationTests
{
    private const string RepoPath = "/etc/apt/sources.list.d/vendor.sources";
    private const string PinPath = "/etc/apt/preferences.d/vendor.pref";
    private const string Uri = "https://packages.example.invalid/debian";
    private const string Keyring = "/usr/share/keyrings/vendor.gpg";

    [Fact]
    public async Task RepositoryAndPinPlanAndApplyAsLinuxFiles()
    {
        var fixture = new PipelineFixture()
            .WithTarget(new TargetHost("linux", "example.invalid", TargetOs.Linux));
        var target = fixture.Target("linux");
        var builder = new PipelineBuilder("APT setup");
        var repository = builder.EnsureAptRepository("vendor", Uri,
            ["bookworm", "bookworm-updates"], ["main", "contrib"], Keyring, name: "Configure vendor");
        var pin = builder.EnsureAptPin("vendor", ["vendor-agent", "vendor-lib*:any"],
            "release o=Vendor, n=bookworm", 900, name: "Prefer vendor");
        var pipeline = builder.Build();
        Assert.Collection(pipeline.Body,
            node => AssertWrite(node, RepoPath, repository),
            node => AssertWrite(node, PinPath, pin));

        var plan = await fixture.PlanAsync(pipeline);
        plan.AssertSucceeded().AssertChanged("linux", "Configure vendor").AssertChanged("linux", "Prefer vendor");
        target.AssertFileMissing(RepoPath);
        target.AssertFileMissing(PinPath);
        target.AssertFileMissing(Keyring);

        var apply = await fixture.ApplyAsync(pipeline);
        apply.AssertSucceeded().AssertChanged("linux", "Configure vendor").AssertChanged("linux", "Prefer vendor");
        target.AssertFile(RepoPath, "Types: deb\nURIs: " + Uri +
            "\nSuites: bookworm bookworm-updates\nComponents: main contrib\nSigned-By: " + Keyring + "\n");
        target.AssertFile(PinPath, "Package: vendor-agent vendor-lib*:any\nPin: release o=Vendor, n=bookworm\nPin-Priority: 900\n");
        target.AssertFileMissing(Keyring);

        var repeatPlan = await fixture.PlanAsync(pipeline);
        repeatPlan.AssertSucceeded()
            .AssertStep("linux", "Configure vendor", PlanDisposition.NoChange)
            .AssertStep("linux", "Prefer vendor", PlanDisposition.NoChange);
        var repeatApply = await fixture.ApplyAsync(pipeline);
        repeatApply.AssertSucceeded()
            .AssertStep("linux", "Configure vendor", StepOutcome.Unchanged)
            .AssertStep("linux", "Prefer vendor", StepOutcome.Unchanged);
    }

    [Fact]
    public async Task FlatRepositoryAndNegativePinAreSupported()
    {
        var fixture = new PipelineFixture()
            .WithTarget(new TargetHost("linux", "example.invalid", TargetOs.Linux));
        var pipeline = PipelineBuilder.Build("APT setup", builder =>
        {
            builder.EnsureAptRepository("vendor", "file:/opt/vendor", ["./"], [], Keyring);
            builder.EnsureAptPin("vendor", ["*"], "origin \"\"", -1);
        });

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded()
            .AssertChanged("linux", "Ensure APT repository vendor")
            .AssertChanged("linux", "Ensure APT pin vendor");
        fixture.Target("linux").AssertFile(RepoPath,
            "Types: deb\nURIs: file:/opt/vendor\nSuites: ./\nSigned-By: " + Keyring + "\n");
        fixture.Target("linux").AssertFile(PinPath, "Package: *\nPin: origin \"\"\nPin-Priority: -1\n");
    }

    [Theory]
    [InlineData("buster/updates", false)]
    [InlineData("packages/vendor/", true)]
    [InlineData("/packages/vendor/", true)]
    [InlineData("./packages/vendor/", true)]
    [InlineData("/", true)]
    public async Task RepositoryAcceptsHierarchicalSuitesAndFlatPaths(string suite, bool flat)
    {
        var fixture = new PipelineFixture()
            .WithTarget(new TargetHost("linux", "example.invalid", TargetOs.Linux));
        const string uri = "file:///opt/vendor";
        var pipeline = PipelineBuilder.Build("APT setup", builder =>
            builder.EnsureAptRepository("vendor", uri, [suite], flat ? [] : ["main"], Keyring));

        (await fixture.ApplyAsync(pipeline)).AssertSucceeded();
        var components = flat ? "" : "Components: main\n";
        fixture.Target("linux").AssertFile(RepoPath,
            $"Types: deb\nURIs: {uri}\nSuites: {suite}\n{components}Signed-By: {Keyring}\n");
    }

    [Theory]
    [InlineData("../vendor")]
    [InlineData("a/b")]
    [InlineData(".hidden")]
    [InlineData("vendor.sources")]
    [InlineData("vendor\nEnabled: no")]
    [InlineData("")]
    public void BothHelpersRejectUnsafeFileIdentifiers(string id)
    {
        var builder = new PipelineBuilder("APT setup");
        Assert.Throws<ArgumentException>(() =>
            builder.EnsureAptRepository(id, Uri, ["bookworm"], ["main"], Keyring));
        Assert.Throws<ArgumentException>(() => builder.EnsureAptPin(id, ["*"], "version *", 100));
        Assert.Empty(builder.Build().Body);
    }

    [Theory]
    [InlineData("packages.example.invalid")]
    [InlineData("https://packages.example.invalid\nTrusted: yes")]
    [InlineData("https://packages.example.invalid https://other.example.invalid")]
    [InlineData("https://user:password@packages.example.invalid")]
    [InlineData("https://packages.example.invalid#comment")]
    [InlineData("https:///")]
    [InlineData("file://remote.example.invalid/opt/vendor")]
    [InlineData("file://localhost/opt/vendor")]
    public void RepositoryRejectsInvalidUri(string uri) =>
        Assert.Throws<ArgumentException>(() => new PipelineBuilder("APT setup")
            .EnsureAptRepository("vendor", uri, ["bookworm"], ["main"], Keyring));

    [Theory]
    [InlineData("vendor.gpg")]
    [InlineData("/usr/share/../vendor.gpg")]
    [InlineData("/usr/share/keyrings/vendor.gpg /tmp/other.gpg")]
    [InlineData("/usr/share/keyrings/vendor.gpg,/tmp/other.gpg")]
    [InlineData("/usr/share/keyrings/vendor.gpg\r\nTrusted: yes")]
    [InlineData("/")]
    public void RepositoryRejectsInvalidKeyring(string signedBy) =>
        Assert.Throws<ArgumentException>(() => new PipelineBuilder("APT setup")
            .EnsureAptRepository("vendor", Uri, ["bookworm"], ["main"], signedBy));

    [Theory]
    [InlineData("bookworm\nTrusted: yes")]
    [InlineData("bookworm bookworm-updates")]
    [InlineData("../bookworm/")]
    [InlineData("/../bookworm/")]
    [InlineData("./../bookworm/")]
    [InlineData("./packages/../bookworm/")]
    [InlineData("/packages/./bookworm/")]
    [InlineData("//bookworm/")]
    [InlineData(".//bookworm/")]
    [InlineData("buster//updates")]
    [InlineData("buster/../updates")]
    [InlineData("buster/./updates")]
    [InlineData("buster/%2e%2e/updates")]
    [InlineData("/buster")]
    [InlineData("./buster")]
    [InlineData("#comment")]
    public void RepositoryRejectsInvalidSuite(string suite) =>
        Assert.Throws<ArgumentException>(() => new PipelineBuilder("APT setup")
            .EnsureAptRepository("vendor", Uri, [suite], suite.EndsWith('/') ? [] : ["main"], Keyring));

    [Theory]
    [InlineData("main\r\nEnabled: no")]
    [InlineData("main contrib")]
    [InlineData("../main")]
    [InlineData("#comment")]
    public void RepositoryRejectsInvalidComponent(string component) =>
        Assert.Throws<ArgumentException>(() => new PipelineBuilder("APT setup")
            .EnsureAptRepository("vendor", Uri, ["bookworm"], [component], Keyring));

    [Fact]
    public void RepositoryRequiresConsistentSuitesAndComponents()
    {
        var builder = new PipelineBuilder("APT setup");
        Assert.Throws<ArgumentException>(() => builder.EnsureAptRepository("vendor", Uri, [], ["main"], Keyring));
        Assert.Throws<ArgumentException>(() => builder.EnsureAptRepository("vendor", Uri, ["bookworm"], [], Keyring));
        Assert.Throws<ArgumentException>(() => builder.EnsureAptRepository("vendor", Uri, ["./"], ["main"], Keyring));
        Assert.Throws<ArgumentException>(() => builder.EnsureAptRepository("vendor", Uri, ["./", "bookworm"], [], Keyring));
    }

    [Theory]
    [InlineData("vendor-agent\nPin: version *")]
    [InlineData("vendor-agent vendor-lib")]
    [InlineData("../vendor-agent")]
    [InlineData("-vendor-agent")]
    [InlineData("#comment")]
    [InlineData("")]
    public void PinRejectsInvalidPackageSelector(string package) =>
        Assert.Throws<ArgumentException>(() => new PipelineBuilder("APT setup")
            .EnsureAptPin("vendor", [package], "version *", 100));

    [Theory]
    [InlineData("version *\r\nPin-Priority: 1001")]
    [InlineData("version *\n Package: *")]
    [InlineData("version *\0")]
    [InlineData("version * # comment")]
    [InlineData("version")]
    [InlineData("unsupported *")]
    [InlineData("release a=")]
    [InlineData("release bad=stable")]
    [InlineData("origin one.example.invalid two.example.invalid")]
    [InlineData("")]
    public void PinRejectsInvalidExpression(string pin) =>
        Assert.Throws<ArgumentException>(() => new PipelineBuilder("APT setup")
            .EnsureAptPin("vendor", ["*"], pin, 100));

    [Theory]
    [InlineData("version 1.2.*")]
    [InlineData("source-version 1.2.*")]
    public void PinRejectsVersionPinsWithGenericPackageSelector(string pin)
    {
        var builder = new PipelineBuilder("APT setup");
        Assert.Throws<ArgumentException>(() => builder.EnsureAptPin("vendor", ["*"], pin, 900));
        Assert.Empty(builder.Build().Body);
    }

    [Fact]
    public void PinRequiresPackages()
    {
        var builder = new PipelineBuilder("APT setup");
        Assert.Throws<ArgumentException>(() => builder.EnsureAptPin("vendor", [], "version *", 100));
        Assert.Empty(builder.Build().Body);
    }

    [Theory]
    [InlineData(-32767)]
    [InlineData(32767)]
    public async Task PinAcceptsPriorityBoundaries(int priority)
    {
        var fixture = new PipelineFixture()
            .WithTarget(new TargetHost("linux", "example.invalid", TargetOs.Linux));
        var pipeline = PipelineBuilder.Build("APT setup", builder =>
            builder.EnsureAptPin("vendor", ["vendor-agent"], "version *", priority));
        (await fixture.ApplyAsync(pipeline)).AssertSucceeded();
        fixture.Target("linux").AssertFile(PinPath, $"Package: vendor-agent\nPin: version *\nPin-Priority: {priority}\n");
    }

    [Theory]
    [InlineData(-32769)]
    [InlineData(-32768)]
    [InlineData(0)]
    [InlineData(32768)]
    [InlineData(int.MinValue)]
    [InlineData(int.MaxValue)]
    public void PinRejectsUnsupportedPriority(int priority)
    {
        var builder = new PipelineBuilder("APT setup");
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.EnsureAptPin("vendor", ["vendor-agent"], "version *", priority));
        Assert.Empty(builder.Build().Body);
    }

    private static void AssertWrite(IrNode node, string path, ValueRef<ChangeResult> output)
    {
        var write = Assert.IsType<WriteFileNode>(node);
        Assert.Same(output, write.Output);
        Assert.Equal(path, write.Path.Linux);
        Assert.False(write.Path.HasWindows);
        Assert.NotNull(write.Access);
        Assert.False(write.Access.HasWindows);
        var access = Assert.IsType<PosixFileAccess>(write.Access.Linux);
        Assert.Equal("root", access.Owner);
        Assert.Equal("root", access.Group);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
            access.Mode);
        Assert.Null(write.ValidateCommand);
        Assert.False(write.Backup);
    }
}
