using Gantry.Core.Model;
using Xunit;

namespace Gantry.Tests;

public sealed class SshProxyModelTests
{
    [Theory]
    [InlineData(PamProxyPreset.CyberArkPsmp, null, null, 22, "vault@admin@target.example")]
    [InlineData(PamProxyPreset.CyberArkPsmp, "corp", null, 22, "vault@admin#corp@target.example")]
    [InlineData(PamProxyPreset.CyberArkPsmp, null, null, 2222, "vault@admin@target.example#2222")]
    [InlineData(PamProxyPreset.CyberArkPsmp, "corp", null, 2222, "vault@admin#corp@target.example#2222")]
    [InlineData(PamProxyPreset.BeyondTrust, null, null, 22, "vault+admin+target.example")]
    [InlineData(PamProxyPreset.BeyondTrust, "corp", null, 22, "vault+admin@corp+target.example")]
    [InlineData(PamProxyPreset.Wallix, null, null, 22, "admin@@target.example+OpenSSH:vault")]
    [InlineData(PamProxyPreset.Wallix, "corp", "SSH", 22, "admin@corp@target.example+SSH:vault")]
    [InlineData(PamProxyPreset.Safeguard, "corp", "SSH", 2222, "vault%admin@target.example")]
    public void FormatsBuiltInPamUsername(
        PamProxyPreset preset, string? domain, string? service, int port, string expected)
    {
        var proxy = PamProxy(preset) with { Domain = domain, Service = service };

        Assert.Equal(expected, PamUsernameFormatter.Format(proxy, "admin", "target.example", port));
    }

    [Fact]
    public void CustomTemplateReplacesAllPlaceholdersWithoutReevaluatingValues()
    {
        var proxy = PamProxy(PamProxyPreset.Custom) with
        {
            VaultUser = "vault{targetUser}",
            Domain = "corp",
            Service = "SSH",
            UsernameTemplate = "{vaultUser}/{targetUser}@{domain}/{targetAddress}:{targetPort}/{service}/{targetUser}"
        };

        Assert.Empty(PamUsernameFormatter.ValidateTemplate(proxy.UsernameTemplate));
        Assert.Equal("vault{targetUser}/admin@corp/target.example:2222/SSH/admin",
            PamUsernameFormatter.Format(proxy, "admin", "target.example", 2222));
    }

    [Fact]
    public void CustomTemplateUsesEmptyValuesForUnsetOptionalFields()
    {
        var proxy = PamProxy(PamProxyPreset.Custom) with { UsernameTemplate = "{domain}/{service}/{targetPort}" };

        Assert.Equal("//22", PamUsernameFormatter.Format(proxy, "admin", "target.example"));
    }

    [Fact]
    public void CustomTemplateReportsUnknownPlaceholderNames()
    {
        const string template = "{unknown}@{targetAddress}/{TargetPort}";
        var proxy = PamProxy(PamProxyPreset.Custom) with { UsernameTemplate = template };

        Assert.Equal(new[] { "unknown", "TargetPort" }, PamUsernameFormatter.ValidateTemplate(template));
        Assert.Throws<ArgumentException>(() => PamUsernameFormatter.Format(proxy, "admin", "target.example"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{vaultUser")]
    [InlineData("vault}")]
    [InlineData("{{vaultUser}}")]
    [InlineData("{}")]
    [InlineData("{vaultUser} {targetUser}")]
    [InlineData("{vaultUser}\t{targetUser}")]
    [InlineData("{vaultUser}\n{targetUser}")]
    [InlineData("{vaultUser}\r{targetUser}")]
    [InlineData("{vaultUser}\u001b{targetUser}")]
    [InlineData("{vaultUser}\u00a0{targetUser}")]
    public void CustomTemplateRejectsInvalidSyntaxAndCharacters(string template)
    {
        var proxy = PamProxy(PamProxyPreset.Custom) with { UsernameTemplate = template };

        Assert.NotEmpty(PamUsernameFormatter.ValidateTemplate(template));
        Assert.Throws<ArgumentException>(() => PamUsernameFormatter.Format(proxy, "admin", "target.example"));
    }

    [Fact]
    public void CustomPresetRequiresAUsernameTemplate()
    {
        Assert.Throws<ArgumentNullException>(
            () => PamUsernameFormatter.Format(PamProxy(PamProxyPreset.Custom), "admin", "target.example"));
    }

    [Theory]
    [InlineData("~/.ssh/id_proxy")]
    [InlineData("~\\.ssh/id_proxy")]
    public void IdentityKeyPathExpandsHomeDirectory(string path)
    {
        var proxy = PamProxy(PamProxyPreset.Safeguard) with { IdentityKey = path };
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        Assert.Equal(Path.Join(home, ".ssh/id_proxy"), proxy.ResolveIdentityKeyPath());
    }

    private static SshProxyConfig PamProxy(PamProxyPreset preset) =>
        new("pam", SshProxyKind.PamProxy, "proxy.example") { Preset = preset, VaultUser = "vault" };
}
