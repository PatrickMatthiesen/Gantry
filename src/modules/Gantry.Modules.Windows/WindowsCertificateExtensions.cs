using System.Text;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;

namespace Gantry.Modules.Windows;

/// <summary>Target Windows certificate store name.</summary>
public enum WindowsCertificateStoreName
{
    /// <summary>Personal certificates (Cert:\&lt;Location&gt;\My).</summary>
    My,

    /// <summary>Trusted Root Certification Authorities (Cert:\&lt;Location&gt;\Root).</summary>
    Root,

    /// <summary>Intermediate Certification Authorities (Cert:\&lt;Location&gt;\CA).</summary>
    CA,

    /// <summary>Trusted People (Cert:\&lt;Location&gt;\TrustedPeople).</summary>
    TrustedPeople,

    /// <summary>Trusted Publishers (Cert:\&lt;Location&gt;\TrustedPublisher).</summary>
    TrustedPublisher
}

/// <summary>Target Windows certificate store location.</summary>
public enum WindowsCertificateStoreLocation
{
    /// <summary>Machine-wide certificate store (Cert:\LocalMachine).</summary>
    LocalMachine,

    /// <summary>Current user certificate store (Cert:\CurrentUser).</summary>
    CurrentUser
}

/// <summary>Desired presence of one X.509 certificate in a Windows certificate store.</summary>
/// <remarks>
/// Certificates are probed and removed by their exact 40-character SHA-1 <see cref="Thumbprint"/>.
/// For password-protected <c>.pfx</c> archives, supply <see cref="PasswordFilePath"/> pointing to a
/// target-local secret file (for example, written with <c>WriteSecretFile</c>); plaintext passwords
/// are never accepted in the pipeline specification or embedded in generated PowerShell scripts.
/// </remarks>
public sealed record WindowsCertificate(string Thumbprint, bool Installed = true)
{
    public WindowsCertificateStoreName StoreName { get; init; } = WindowsCertificateStoreName.My;
    public WindowsCertificateStoreLocation StoreLocation { get; init; } = WindowsCertificateStoreLocation.LocalMachine;

    /// <summary>Target-local absolute path to a <c>.cer</c>, <c>.crt</c>, or <c>.pfx</c> file. Required when <see cref="Installed"/> is true.</summary>
    public string? SourcePath { get; init; }

    /// <summary>Optional target-local absolute path to a secret file containing the <c>.pfx</c> import password.</summary>
    public string? PasswordFilePath { get; init; }

    /// <summary>Marks an imported <c>.pfx</c> private key as exportable. Defaults to <see langword="false"/>.</summary>
    public bool Exportable { get; init; }

    /// <summary>Timeout for the certificate import or removal command. The probe uses the transport default.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(2);
}

public static class WindowsCertificateExtensions
{
    private const string Kind = "win-certificate";

    /// <summary>Imports or removes an X.509 certificate in a Windows certificate store when its presence differs.</summary>
    /// <remarks>
    /// Probes the target store using <c>System.Security.Cryptography.X509Certificates.X509Store</c>
    /// (compatible with Windows PowerShell 5.1 and PowerShell 7+). When importing, verifies that the
    /// loaded certificate's SHA-1 thumbprint matches <see cref="WindowsCertificate.Thumbprint"/> before
    /// adding it to the store.
    /// </remarks>
    public static ValueRef<ChangeResult> EnsureWindowsCertificate(
        this StepBuilder s, WindowsCertificate certificate, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(certificate);
        var spec = ValidateAndSnapshot(certificate);

        return s.Reconcile<bool>(
            kind: Kind,
            name: name ?? $"Ensure Windows certificate {spec.Thumbprint} in {spec.StoreLocation}\\{spec.StoreName} {(spec.Installed ? "installed" : "removed")}",
            inspectionDetails: new Dictionary<string, string>
            {
                ["thumbprint"] = spec.Thumbprint,
                ["storeName"] = spec.StoreName.ToString(),
                ["storeLocation"] = spec.StoreLocation.ToString(),
                ["state"] = spec.Installed ? "present" : "absent"
            },
            probe: s.Platform.Windows(Probe(spec)),
            decide: (result, _) => Decide(spec, result),
            apply: (_, _) => Mutation(spec),
            result: ParseMutation,
            probeScope: WindowsResourceScript.LiveStateProbe);
    }

    private sealed record CertificateSpec(
        string Thumbprint,
        bool Installed,
        WindowsCertificateStoreName StoreName,
        WindowsCertificateStoreLocation StoreLocation,
        string? SourcePath,
        bool IsPfx,
        string? PasswordFilePath,
        bool Exportable,
        TimeSpan Timeout);

    private static CertificateSpec ValidateAndSnapshot(WindowsCertificate certificate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(certificate.Thumbprint);
        if (certificate.Thumbprint.Length != 40 || !certificate.Thumbprint.All(char.IsAsciiHexDigit))
            throw new ArgumentException("Thumbprint must be a 40-character hexadecimal SHA-1 thumbprint.", nameof(certificate));
        var thumbprint = certificate.Thumbprint.ToUpperInvariant();

        if (!Enum.IsDefined(certificate.StoreName))
            throw new ArgumentOutOfRangeException(nameof(certificate), "Unknown Windows certificate store name.");
        if (!Enum.IsDefined(certificate.StoreLocation))
            throw new ArgumentOutOfRangeException(nameof(certificate), "Unknown Windows certificate store location.");
        if (certificate.StoreLocation == WindowsCertificateStoreLocation.CurrentUser &&
            certificate.StoreName == WindowsCertificateStoreName.Root)
            throw new ArgumentException("CurrentUser Root certificate store operations require an interactive prompt on Windows and are not supported in remote sessions.", nameof(certificate));
        if (certificate.Timeout <= TimeSpan.Zero || certificate.Timeout > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(certificate), "Timeout must be positive and at most one day.");

        if (!certificate.Installed)
        {
            if (certificate.SourcePath is not null || certificate.PasswordFilePath is not null || certificate.Exportable)
                throw new ArgumentException("SourcePath, PasswordFilePath, and Exportable are installation options.", nameof(certificate));

            return new CertificateSpec(
                thumbprint,
                Installed: false,
                certificate.StoreName,
                certificate.StoreLocation,
                SourcePath: null,
                IsPfx: false,
                PasswordFilePath: null,
                Exportable: false,
                certificate.Timeout);
        }

        if (certificate.SourcePath is null)
            throw new ArgumentException("SourcePath is required when Installed is true.", nameof(certificate));

        var sourcePath = ValidateLocalWindowsPath(certificate.SourcePath, nameof(certificate.SourcePath));
        var isPfx = sourcePath.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase);
        var isCert = sourcePath.EndsWith(".cer", StringComparison.OrdinalIgnoreCase) ||
                     sourcePath.EndsWith(".crt", StringComparison.OrdinalIgnoreCase);
        if (!isPfx && !isCert)
            throw new ArgumentException("SourcePath must refer to a .cer, .crt, or .pfx file.", nameof(certificate));

        string? passwordFilePath = null;
        if (certificate.PasswordFilePath is not null)
        {
            if (!isPfx)
                throw new ArgumentException("PasswordFilePath is only supported for .pfx certificates.", nameof(certificate));
            passwordFilePath = ValidateLocalWindowsPath(certificate.PasswordFilePath, nameof(certificate.PasswordFilePath));
        }

        if (!isPfx && certificate.Exportable)
            throw new ArgumentException("Exportable is only supported for .pfx certificates.", nameof(certificate));

        return new CertificateSpec(
            thumbprint,
            Installed: true,
            certificate.StoreName,
            certificate.StoreLocation,
            sourcePath,
            isPfx,
            passwordFilePath,
            certificate.Exportable,
            certificate.Timeout);
    }

    private static string ValidateLocalWindowsPath(string path, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path, paramName);
        var normalized = path.Replace('/', '\\');
        if (normalized.Length < 4 || !char.IsAsciiLetter(normalized[0]) || normalized[1] != ':' || normalized[2] != '\\' ||
            normalized[3..].Split('\\').Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
                part.Any(character => char.IsControl(character) || "<>:\"|?*".Contains(character))))
            throw new ArgumentException($"{paramName} must be an absolute local Windows file path.", paramName);
        return normalized;
    }

    private static ShellCommand Probe(CertificateSpec spec)
    {
        var thumbprint = Literal(spec.Thumbprint);
        var storeName = FormatDotNetStoreName(spec.StoreName);
        var storeLocation = FormatDotNetStoreLocation(spec.StoreLocation);
        return Script($$"""
            $thumbprint = {{thumbprint}}
            $store = [System.Security.Cryptography.X509Certificates.X509Store]::new(
                [System.Security.Cryptography.X509Certificates.StoreName]::{{storeName}},
                [System.Security.Cryptography.X509Certificates.StoreLocation]::{{storeLocation}})
            try {
                $store.Open([System.Security.Cryptography.X509Certificates.OpenFlags]::ReadOnly)
                $matches = $store.Certificates.Find(
                    [System.Security.Cryptography.X509Certificates.X509FindType]::FindByThumbprint,
                    $thumbprint,
                    $false)
                {{(spec.IsPfx ? "$matches = @($matches | Where-Object { $_.HasPrivateKey })" : "")}}
                if ($matches.Count -gt 0) { 'present' } else { 'absent' }
            } finally {
                $store.Close()
            }
            """);
    }

    private static ReconcilePlan<bool> Decide(CertificateSpec spec, CommandResult result)
    {
        var present = ReadOutput(result, "probe") switch
        {
            "present" => true,
            "absent" => false,
            _ => throw new InvalidOperationException("Unexpected Windows certificate probe output.")
        };

        var changed = present != spec.Installed;
        var summary = changed
            ? spec.Installed ? "Certificate is absent. Import certificate." : "Certificate is present. Remove certificate."
            : present ? "Certificate is present." : "Certificate is absent.";
        return new ReconcilePlan<bool>(changed, present, summary);
    }

    private static ShellCommand Mutation(CertificateSpec spec) =>
        spec.Installed ? ImportCommand(spec) : RemoveCommand(spec);

    private static ShellCommand ImportCommand(CertificateSpec spec)
    {
        var thumbprint = Literal(spec.Thumbprint);
        var sourcePath = Literal(spec.SourcePath!);
        var storeName = FormatDotNetStoreName(spec.StoreName);
        var storeLocation = FormatDotNetStoreLocation(spec.StoreLocation);

        string loadCertificate;
        if (!spec.IsPfx)
        {
            loadCertificate = """
                $cert = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new($sourcePath)
                """;
        }
        else
        {
            var keySetFlag = spec.StoreLocation == WindowsCertificateStoreLocation.LocalMachine
                ? "MachineKeySet"
                : "UserKeySet";
            var exportableFlag = spec.Exportable
                ? " -bor [System.Security.Cryptography.X509Certificates.X509KeyStorageFlags]::Exportable"
                : "";
            var flagsExpr =
                $"[System.Security.Cryptography.X509Certificates.X509KeyStorageFlags]::{keySetFlag}" +
                " -bor [System.Security.Cryptography.X509Certificates.X509KeyStorageFlags]::PersistKeySet" +
                exportableFlag;

            if (spec.PasswordFilePath is { } pwdPath)
            {
                loadCertificate = $$"""
                    $passwordFilePath = {{Literal(pwdPath)}}
                    if (-not [IO.File]::Exists($passwordFilePath)) { throw 'Certificate password file does not exist or is inaccessible.' }
                    if (([IO.FileInfo]::new($passwordFilePath).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                        throw 'Certificate password file must not be a reparse point.'
                    }
                    $flags = {{flagsExpr}}
                    $rawPassword = [IO.File]::ReadAllText($passwordFilePath, [Text.UTF8Encoding]::new($false))
                    if ($rawPassword.EndsWith("`r`n", [StringComparison]::Ordinal)) {
                        $rawPassword = $rawPassword.Substring(0, $rawPassword.Length - 2)
                    } elseif ($rawPassword.EndsWith("`n", [StringComparison]::Ordinal)) {
                        $rawPassword = $rawPassword.Substring(0, $rawPassword.Length - 1)
                    }
                    $securePassword = [System.Security.SecureString]::new()
                    try {
                        foreach ($ch in $rawPassword.ToCharArray()) {
                            $securePassword.AppendChar($ch)
                        }
                        $securePassword.MakeReadOnly()
                        $rawPassword = $null
                        $cert = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new($sourcePath, $securePassword, $flags)
                    } finally {
                        $rawPassword = $null
                        $securePassword.Dispose()
                    }
                    """;
            }
            else
            {
                loadCertificate = $$"""
                    $flags = {{flagsExpr}}
                    $cert = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new($sourcePath, [string]$null, $flags)
                    """;
            }
        }

        return Script($$"""
            $thumbprint = {{thumbprint}}
            $sourcePath = {{sourcePath}}
            if (-not [IO.File]::Exists($sourcePath)) { throw 'Certificate source file does not exist or is inaccessible.' }
            if (([IO.FileInfo]::new($sourcePath).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw 'Certificate source file must not be a reparse point.'
            }
            $cert = $null
            try {
                {{loadCertificate}}
                if ($cert.Thumbprint -ne $thumbprint) {
                    throw 'Imported certificate thumbprint does not match expected thumbprint.'
                }
                {{(spec.IsPfx ? "if (-not $cert.HasPrivateKey) { throw 'Imported PFX certificate does not contain a private key.' }" : "")}}
                $store = [System.Security.Cryptography.X509Certificates.X509Store]::new(
                    [System.Security.Cryptography.X509Certificates.StoreName]::{{storeName}},
                    [System.Security.Cryptography.X509Certificates.StoreLocation]::{{storeLocation}})
                try {
                    $store.Open([System.Security.Cryptography.X509Certificates.OpenFlags]::ReadWrite)
                    $store.Add($cert)
                    $verify = $store.Certificates.Find(
                        [System.Security.Cryptography.X509Certificates.X509FindType]::FindByThumbprint,
                        $thumbprint,
                        $false)
                    {{(spec.IsPfx ? "$verify = @($verify | Where-Object { $_.HasPrivateKey })" : "")}}
                    if ($verify.Count -eq 0) { throw 'Certificate import verification failed.' }
                    'changed'
                } finally {
                    $store.Close()
                }
            } finally {
                if ($null -ne $cert) { $cert.Reset() }
            }
            """, spec.Timeout);
    }

    private static ShellCommand RemoveCommand(CertificateSpec spec)
    {
        var thumbprint = Literal(spec.Thumbprint);
        var storeName = FormatDotNetStoreName(spec.StoreName);
        var storeLocation = FormatDotNetStoreLocation(spec.StoreLocation);
        return Script($$"""
            $thumbprint = {{thumbprint}}
            $store = [System.Security.Cryptography.X509Certificates.X509Store]::new(
                [System.Security.Cryptography.X509Certificates.StoreName]::{{storeName}},
                [System.Security.Cryptography.X509Certificates.StoreLocation]::{{storeLocation}})
            try {
                $store.Open([System.Security.Cryptography.X509Certificates.OpenFlags]::ReadWrite)
                $matches = $store.Certificates.Find(
                    [System.Security.Cryptography.X509Certificates.X509FindType]::FindByThumbprint,
                    $thumbprint,
                    $false)
                if ($matches.Count -eq 0) {
                    'unchanged'
                } else {
                    foreach ($cert in $matches) {
                        $store.Remove($cert)
                    }
                    $remaining = $store.Certificates.Find(
                        [System.Security.Cryptography.X509Certificates.X509FindType]::FindByThumbprint,
                        $thumbprint,
                        $false)
                    if ($remaining.Count -gt 0) { throw 'Certificate removal verification failed.' }
                    'changed'
                }
            } finally {
                $store.Close()
            }
            """, spec.Timeout);
    }

    private static ChangeResult ParseMutation(CommandResult result) => ReadOutput(result, "mutation") switch
    {
        "changed" => new ChangeResult(true),
        "unchanged" => new ChangeResult(false),
        _ => throw new InvalidOperationException("Unexpected Windows certificate mutation output.")
    };

    private static string ReadOutput(CommandResult result, string phase)
    {
        if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.StandardError))
            throw new InvalidOperationException($"Windows certificate {phase} failed (exit code {result.ExitCode}).");
        return result.StandardOutput.EndsWith("\r\n", StringComparison.Ordinal) ? result.StandardOutput[..^2]
            : result.StandardOutput.EndsWith('\n') ? result.StandardOutput[..^1]
            : result.StandardOutput;
    }

    private static string FormatDotNetStoreName(WindowsCertificateStoreName storeName) => storeName switch
    {
        WindowsCertificateStoreName.My => "My",
        WindowsCertificateStoreName.Root => "Root",
        WindowsCertificateStoreName.CA => "CertificateAuthority",
        WindowsCertificateStoreName.TrustedPeople => "TrustedPeople",
        WindowsCertificateStoreName.TrustedPublisher => "TrustedPublisher",
        _ => throw new ArgumentOutOfRangeException(nameof(storeName))
    };

    private static string FormatDotNetStoreLocation(WindowsCertificateStoreLocation storeLocation) => storeLocation switch
    {
        WindowsCertificateStoreLocation.LocalMachine => "LocalMachine",
        WindowsCertificateStoreLocation.CurrentUser => "CurrentUser",
        _ => throw new ArgumentOutOfRangeException(nameof(storeLocation))
    };

    private static ShellCommand Script(string body, TimeSpan? timeout = null) => new($$"""
        & {
            $ErrorActionPreference = 'Stop'
            $WarningPreference = 'SilentlyContinue'
            $ProgressPreference = 'SilentlyContinue'
            $InformationPreference = 'SilentlyContinue'
            $VerbosePreference = 'SilentlyContinue'
            $DebugPreference = 'SilentlyContinue'
            $WhatIfPreference = $false
            $ConfirmPreference = 'None'
            {{body}}
            $global:LASTEXITCODE = 0
        }
        """, Timeout: timeout);

    // PowerShell recognizes typographic single quotes as delimiters, too.
    private static string Literal(string value)
    {
        var literal = new StringBuilder(value.Length + 2).Append('\'');
        foreach (var character in value)
        {
            if (character is '\'' or '\u2018' or '\u2019' or '\u201a' or '\u201b')
                literal.Append(character);
            literal.Append(character);
        }
        return literal.Append('\'').ToString();
    }
}
