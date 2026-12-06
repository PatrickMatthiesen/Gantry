$ErrorActionPreference = 'Stop'

if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:RUNNER_OS -ne 'Windows') {
    throw 'The WinRM fixture requires a disposable GitHub-hosted Windows runner.'
}

function Write-TestEnvironment([string] $name, [string] $value) {
    [IO.File]::AppendAllText($env:GITHUB_ENV, "$name=$value`n", [Text.UTF8Encoding]::new($false))
}

Start-Service WinRM

# Remove any inherited listeners. Do not enable HTTP, Basic, CredSSP,
# unencrypted messages, TrustedHosts or a machine-wide UAC exemption.
Get-ChildItem WSMan:\localhost\Listener | Remove-Item -Recurse -Force
Set-Item WSMan:\localhost\Service\AllowUnencrypted -Value $false
Set-Item WSMan:\localhost\Service\Auth\Basic -Value $false
Set-Item WSMan:\localhost\Service\Auth\CredSSP -Value $false
Set-Item WSMan:\localhost\Service\Auth\Negotiate -Value $true
Set-Item WSMan:\localhost\Service\IPv4Filter -Value '127.0.0.1-127.0.0.1'
Set-Item WSMan:\localhost\Service\IPv6Filter -Value ''
$existingRules = @(Get-NetFirewallRule -Name 'WINRM*' -ErrorAction SilentlyContinue)
if ($existingRules.Count -gt 0) { $existingRules | Disable-NetFirewallRule }
New-NetFirewallRule -Name 'GantryWinRmLoopback' -DisplayName 'Gantry WinRM loopback' -Direction Inbound -Action Allow -Protocol TCP -LocalPort 5986 -LocalAddress 127.0.0.1 -RemoteAddress 127.0.0.1 | Out-Null

$certificate = New-SelfSignedCertificate -Type SSLServerAuthentication -Subject 'CN=localhost' `
    -TextExtension @('2.5.29.17={text}DNS=localhost&IPAddress=127.0.0.1') `
    -CertStoreLocation Cert:\LocalMachine\My -NotAfter (Get-Date).AddHours(2)
if (-not $certificate.HasPrivateKey) { throw 'WinRM test certificate requires a private key.' }
Write-TestEnvironment 'GANTRY_TEST_WINRM_CERT_THUMBPRINT' $certificate.Thumbprint
$hasher = [Security.Cryptography.SHA256]::Create()
try { $sha256 = [BitConverter]::ToString($hasher.ComputeHash($certificate.RawData)).Replace('-', '') }
finally { $hasher.Dispose() }

New-Item WSMan:\localhost\Listener -Address 'IP:127.0.0.1' -Transport HTTPS -Hostname localhost -CertificateThumbPrint $certificate.Thumbprint -Force | Out-Null
Restart-Service WinRM

$listeners = @(Get-ChildItem WSMan:\localhost\Listener)
if ($listeners.Count -ne 1) { throw 'Expected exactly one WinRM listener.' }
$properties = Get-ChildItem ("WSMan:\localhost\Listener\" + $listeners[0].Name)
if (($properties | Where-Object Name -eq 'Transport').Value -ne 'HTTPS') { throw 'Expected HTTPS.' }
if (($properties | Where-Object Name -eq 'CertificateThumbprint').Value -ne $certificate.Thumbprint) { throw 'Unexpected WinRM listener certificate.' }
$addresses = @(($properties | Where-Object Name -like 'ListeningOn_*').Value)
if ($addresses.Count -ne 1 -or $addresses[0] -ne '127.0.0.1') { throw 'WinRM must listen on loopback only.' }

# The built-in administrator has a full local token over NTLM without
# weakening the remote UAC policy for any other account. Only replace
# its password on the disposable runner and preserve its enabled state.
$administrator = Get-LocalUser | Where-Object { $_.SID.Value -like '*-500' }
if ($null -eq $administrator) { throw 'Expected the built-in administrator on the ephemeral runner.' }
$random = [Security.Cryptography.RandomNumberGenerator]::Create()
$bytes = New-Object byte[] 32
try { $random.GetBytes($bytes) }
finally { $random.Dispose() }
try { $password = 'Gantry!aA1' + [Convert]::ToBase64String($bytes) }
finally { [Array]::Clear($bytes, 0, $bytes.Length) }
Write-Output "::add-mask::$password"
Write-TestEnvironment 'GANTRY_TEST_WINRM_USER' $administrator.Name
Write-TestEnvironment 'GANTRY_TEST_WINRM_ADMIN_WAS_ENABLED' ([string]$administrator.Enabled)
Set-LocalUser -Name $administrator.Name -Password (ConvertTo-SecureString $password -AsPlainText -Force)
if (-not $administrator.Enabled) { Enable-LocalUser -Name $administrator.Name }
Write-TestEnvironment 'GANTRY_TEST_WINRM_PASSWORD' $password
Write-TestEnvironment 'GANTRY_TEST_WINRM_DOMAIN' $env:COMPUTERNAME
Write-TestEnvironment 'GANTRY_TEST_WINRM_CERT_SHA256' $sha256
