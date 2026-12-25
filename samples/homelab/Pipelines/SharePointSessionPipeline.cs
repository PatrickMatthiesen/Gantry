using Gantry.Core.Dsl;
using Gantry.Core.Ir;

namespace Gantry.Samples.Homelab;

public static class SharePointSessionPipeline
{
    public const string Name = "sharepoint-session";

    internal static Pipeline BuildFromInputs(PipelineInputs inputs) => Build(
        inputs.Parse<Uri?>("sharePointAdminUrl", null, HomelabInputs.HttpUri),
        HomelabInputs.Guid(inputs, "sharePointClientId"),
        HomelabInputs.Guid(inputs, "sharePointTenantId"),
        inputs.Parse<string?>("sharePointThumbprint", null,
            value => value.Length == 40 && value.All(char.IsAsciiHexDigit) ? value : null),
        HomelabInputs.Sites(inputs));

    public static Pipeline Build(
        Uri? adminUrl = null,
        Guid? clientId = null,
        Guid? tenantId = null,
        string? certificateThumbprint = null,
        IReadOnlyList<Uri>? sites = null)
    {
        adminUrl ??= new Uri("https://contoso-admin.sharepoint.com");
        sites ??= [new Uri("https://contoso.sharepoint.com/sites/Engineering"), new Uri("https://contoso.sharepoint.com/sites/Operations")];

        return PipelineBuilder.Build(Name, pipeline =>
        {
            pipeline.Scope(new ExactlyOneSelector(new GroupSelector("sharepoint")), scope =>
            {
                scope.Session("sharepoint", init =>
                {
                    init.ExecWrite(init.Platform.Windows(new ShellCommand(
                        "Import-Module Microsoft.Online.SharePoint.PowerShell -ErrorAction Stop")),
                        name: "Import SharePoint Online module");
                    init.ExecWrite(init.Platform.Windows(new ShellCommand("""
                        Connect-SPOService -Url $env:GANTRY_SPO_ADMIN_URL -ClientId $env:GANTRY_SPO_CLIENT_ID -TenantId $env:GANTRY_SPO_TENANT_ID -CertificateThumbprint $env:GANTRY_SPO_THUMBPRINT -ErrorAction Stop
                        """, new Dictionary<string, string>
                    {
                        ["GANTRY_SPO_ADMIN_URL"] = adminUrl.AbsoluteUri,
                        ["GANTRY_SPO_CLIENT_ID"] = (clientId ?? Guid.Empty).ToString(),
                        ["GANTRY_SPO_TENANT_ID"] = (tenantId ?? Guid.Empty).ToString(),
                        ["GANTRY_SPO_THUMBPRINT"] = certificateThumbprint ?? new string('0', 40)
                    })), "Connect to SharePoint Online");
                }, body =>
                {
                    for (var index = 0; index < sites.Count; index++)
                    {
                        body.ExecWrite(body.Platform.Windows(new ShellCommand(
                            "Set-SPOSite -Identity $env:GANTRY_SPO_SITE -SharingCapability Disabled -ErrorAction Stop",
                            new Dictionary<string, string> { ["GANTRY_SPO_SITE"] = sites[index].AbsoluteUri })),
                            $"Disable external sharing on site {index + 1}");
                    }
                }, shell: ShellKind.Pwsh);
            }, name: "Configure SharePoint sites");
        });
    }
}
