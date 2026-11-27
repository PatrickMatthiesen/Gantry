using System.Text.Json;
using Gantry.Core.Abstractions;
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

    [Theory]
    [InlineData(InputFormat.IpAddress, "192.0.2.10", "example.com")]
    [InlineData(InputFormat.IpAddress, "2001:db8::10", "192.0.2.256")]
    [InlineData(InputFormat.Ipv4, "192.0.2.10", "2001:db8::10")]
    [InlineData(InputFormat.Ipv4, "127.0.0.1", "127.1")]
    [InlineData(InputFormat.Ipv6, "2001:db8::10", "192.0.2.10")]
    [InlineData(InputFormat.Ipv6, "::ffff:192.0.2.10", "[2001:db8::10]:22")]
    [InlineData(InputFormat.Fqdn, "Panel01.home.arpa.", "panel01")]
    [InlineData(InputFormat.Fqdn, "db-01.home.arpa", "-db.home.arpa")]
    [InlineData(InputFormat.Fqdn, "db.home.arpa", "192.0.2.10")]
    [InlineData(InputFormat.Uri, "https://example.com/status", "/status")]
    [InlineData(InputFormat.Uri, "urn:example:test", "https://example.com/invalid path")]
    public void SchemaValidatesStringFormatsWithSourceLocations(InputFormat format, string valid, string invalid)
    {
        var schema = new InputSchema([new("value", InputFieldType.String, Format: format)]);
        Assert.True(schema.Validate(new Dictionary<string, object?> { ["value"] = valid }).IsValid);

        var result = schema.Validate(new Dictionary<string, object?> { ["value"] = invalid },
            "env.yaml", new Dictionary<string, int> { ["value"] = 12 });

        Assert.False(result.IsValid);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("INPUT_FORMAT", diagnostic.Code);
        Assert.Equal("env.yaml", diagnostic.FilePath);
        Assert.Equal(12, diagnostic.Line);
        Assert.NotNull(diagnostic.Suggestion);
    }

    [Fact]
    public void OpenSchemaAllowsUnknownKeysAndStillEnforcesRequiredFieldsAndPatterns()
    {
        var schema = new InputSchema([
            new("fqdn", InputFieldType.String, Required: true, Format: InputFormat.Fqdn, Pattern: @"\A[^.]+\.home\.arpa\z")
        ], allowUnknownKeys: true);
        var values = new Dictionary<string, object?> { ["fqdn"] = "panel.home.arpa", ["pipelineKey"] = true };

        Assert.True(schema.AllowUnknownKeys);
        Assert.True(schema.Validate(values).IsValid);
        values["fqdn"] = "panel.example.com";
        var pattern = Assert.Single(schema.Validate(values, "config.yaml",
            new Dictionary<string, int> { ["fqdn"] = 4 }).Diagnostics);
        Assert.Equal("INPUT_FORMAT", pattern.Code);
        Assert.Equal("config.yaml", pattern.FilePath);
        Assert.Equal(4, pattern.Line);
        Assert.NotNull(pattern.Suggestion);
        values.Remove("fqdn");
        Assert.Equal("INPUT_REQUIRED", Assert.Single(schema.Validate(values).Diagnostics).Code);
    }

    [Fact]
    public void SchemaRejectsInvalidPatternDefinitionsAndReportsMatchTimeout()
    {
        Assert.Throws<ArgumentException>(() => new InputSchema([new("value", InputFieldType.String, Pattern: "[")]));
        Assert.Throws<ArgumentException>(() => new InputSchema([new("value", InputFieldType.Int, Format: InputFormat.Ipv4)]));
        var schema = new InputSchema([new("value", InputFieldType.String, Pattern: "^(a+)+$")]);

        var diagnostic = Assert.Single(schema.Validate(new Dictionary<string, object?>
        {
            ["value"] = new string('a', 4096) + "!"
        }).Diagnostics);

        Assert.Equal("INPUT_FORMAT", diagnostic.Code);
        Assert.Contains("timed out", diagnostic.Message);
    }

    [Theory]
    [InlineData("wings01", "wings01.home.arpa", "wings*", true)]
    [InlineData("wings", "wings.home.arpa", "wings*", true)]
    [InlineData("wings01", "wings01.home.arpa", "*.HOME.ARPA", true)]
    [InlineData("panel01", "panel01.home.arpa", "panel0?", true)]
    [InlineData("panel001", "panel001.home.arpa", "panel0?", false)]
    [InlineData("panel01", "panel01.home.arpa", "PANEL01", true)]
    [InlineData("panel01", "panel01.home.arpa", "panel", false)]
    [InlineData("panel01", "panel01.home.arpa", "panel[0-9]*", false)]
    [InlineData("wings0102", "wings0102.home.arpa", "*01*?2", true)]
    public void TargetGlobMatchesWholeIdOrAddress(string id, string address, string pattern, bool expected)
    {
        Assert.Equal(expected, TargetGlobMatcher.Matches(new TargetHost(id, address, TargetOs.Linux), pattern));
    }

    [Fact]
    public void ProvenanceRedactsSecretReferencesBeforeRenderingOrSerialization()
    {
        var origin = new ConfigOrigin(ConfigLayer.Environment, "env.yaml", 8);
        var secret = new SecretRef("private-provider", "private-key", "private-version");
        var direct = ResolvedValueInfo.FromValue("token", "input", secret, origin);
        var nested = ResolvedValueInfo.FromValue("settings", "target:panel01",
            new Dictionary<string, object?> { ["tokens"] = new[] { secret }, ["enabled"] = true }, origin);
        var json = JsonSerializer.Serialize(new CheckResult([]) { Provenance = [direct, nested] });

        Assert.Equal("[redacted]", direct.DisplayValue);
        Assert.Equal(origin, direct.Origin);
        Assert.Equal("""{"tokens":["[redacted]"],"enabled":true}""", nested.DisplayValue);
        Assert.DoesNotContain("private-provider", json);
        Assert.DoesNotContain("private-key", json);
        Assert.DoesNotContain("private-version", json);
    }
}
