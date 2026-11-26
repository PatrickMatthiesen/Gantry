using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Xunit;

namespace Gantry.Tests;

public sealed class ModelTests
{
    [Fact]
    public void PlatformProfilesRejectWrongOsAndReportMissingSpecs()
    {
        var posix = new PosixFileAccess(null, null, UnixFileMode.UserRead);
        var ntfs = new NtfsFileAccess([], [], ["Administrators"]);
        var profile = PlatformProfile.Select(posix, ntfs);
        Assert.Same(posix, profile.Linux);
        Assert.Same(ntfs, profile.Select(TargetOs.Windows));
        Assert.Throws<ArgumentOutOfRangeException>(() => profile.Select((TargetOs)123));
        Assert.Throws<ArgumentException>(() => new PlatformProfile<FileAccessSpec>(ntfs, posix));
        Assert.Throws<ArgumentException>(() => PlatformProfile<ServiceSpec>.LinuxOnly(
            new WindowsServiceSpec("metrics", null, WindowsServiceStartupType.Automatic)));
        Assert.Throws<ArgumentNullException>(() => PlatformProfile.Select<string>(null!, "windows"));

        var linux = PlatformProfile<string>.LinuxOnly("/etc/config");
        Assert.True(linux.TrySelect(TargetOs.Linux, out var path));
        Assert.Equal("/etc/config", path);
        Assert.False(linux.TrySelect(TargetOs.Windows, out _));
        Assert.Throws<InvalidOperationException>(() => linux.Windows);
    }

    [Fact]
    public void TargetSelectorsDeduplicateUnionAndRequireExactlyOneHost()
    {
        var panel = new TargetHost("panel", "panel.example.com", TargetOs.Linux) { Groups = ["pelican"] };
        var wings = new TargetHost("wings", "wings.example.com", TargetOs.Linux) { Groups = ["pelican"] };
        TargetHost[] inventory = [panel, wings];

        var union = new UnionSelector(new HostSelector("wings"), new GroupSelector("pelican"));
        Assert.Equal(inventory, union.Resolve(inventory));
        Assert.Same(panel, Assert.Single(new ExactlyOneSelector(new HostSelector("panel")).Resolve(inventory)));
        Assert.Throws<InvalidOperationException>(() => new ExactlyOneSelector(new GroupSelector("pelican")).Resolve(inventory));
        Assert.Throws<InvalidOperationException>(() => new ExactlyOneSelector(new HostSelector("missing")).Resolve(inventory));
    }

    [Fact]
    public void SchemaAcceptsAllSupportedTypesAndOptionalFieldOmission()
    {
        var schema = new InputSchema([
            new("text", InputFieldType.String, Required: true, NonEmpty: true),
            new("port", InputFieldType.Int, Required: true),
            new("enabled", InputFieldType.Bool, Required: true),
            new("metadata", InputFieldType.Object, Required: true, NonEmpty: true),
            new("servers", InputFieldType.Array, Required: true, NonEmpty: true),
            new("password", InputFieldType.SecretRef, Required: true),
            new("comment", InputFieldType.String)
        ]);
        var result = schema.Validate(new Dictionary<string, object?>
        {
            ["text"] = "team",
            ["port"] = 22L,
            ["enabled"] = false,
            ["metadata"] = new Dictionary<string, object?> { ["region"] = "eu" },
            ["servers"] = new[] { "server" },
            ["password"] = new SecretRef("vault", "db", "v1")
        });
        Assert.True(result.IsValid);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void SchemaReportsMissingEmptyWrongTypeAndUnknownKeysWithSourceLocations()
    {
        var schema = new InputSchema([
            new("name", InputFieldType.String, Required: true),
            new("tag", InputFieldType.String, NonEmpty: true),
            new("port", InputFieldType.Int),
            new("secret", InputFieldType.SecretRef),
            new("array", InputFieldType.Array, NonEmpty: true),
            new("metadata", InputFieldType.Object, NonEmpty: true)
        ]);
        var result = schema.Validate(new Dictionary<string, object?>
        {
            ["tag"] = " ",
            ["port"] = "22",
            ["secret"] = "never print this",
            ["array"] = Array.Empty<int>(),
            ["metadata"] = new Dictionary<string, object?>(),
            ["extra"] = null
        }, "environment.yaml", new Dictionary<string, int> { ["tag"] = 2, ["extra"] = 9 });

        Assert.False(result.IsValid);
        Assert.Equal(new[] { "INPUT_REQUIRED", "INPUT_EMPTY", "INPUT_TYPE", "INPUT_TYPE", "INPUT_EMPTY", "INPUT_EMPTY", "INPUT_UNKNOWN" },
            result.Diagnostics.Select(d => d.Code));
        Assert.Equal(2, result.Diagnostics[1].Line);
        Assert.Equal(9, result.Diagnostics[^1].Line);
        Assert.All(result.Diagnostics, diagnostic =>
        {
            Assert.Equal("environment.yaml", diagnostic.FilePath);
            Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
            Assert.NotNull(diagnostic.Suggestion);
            Assert.DoesNotContain("never print this", diagnostic.Message);
        });
    }

    [Fact]
    public void SchemaUsesExactKeySpellingAndRejectsDuplicateDefinitions()
    {
        var schema = new InputSchema([new("name", InputFieldType.String, Required: true)]);
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["NAME"] = "server" };
        Assert.Collection(schema.Validate(values).Diagnostics,
            missing => Assert.Equal("INPUT_REQUIRED", missing.Code),
            unknown => Assert.Equal("INPUT_UNKNOWN", unknown.Code));
        Assert.Throws<ArgumentException>(() => new InputSchema([.. schema.Fields, .. schema.Fields]));
        Assert.Throws<ArgumentException>(() => new SecretRef("vault", ""));
    }
}
