$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

if (-not (Get-Service sshd -ErrorAction SilentlyContinue)) {
    Add-WindowsCapability -Online -Name OpenSSH.Server~~~~0.0.1.0
}
Stop-Service sshd

$ssh = Join-Path $env:SystemRoot 'System32\OpenSSH'
$config = Join-Path $env:ProgramData 'ssh'
New-Item -ItemType Directory -Path $config -Force | Out-Null
$identity = Join-Path $env:RUNNER_TEMP 'gantry-ssh'
& "$ssh\ssh-keygen.exe" -q -t ed25519 -N '' -f $identity
& "$ssh\ssh-keygen.exe" -A

$authorizedKeys = Join-Path $config 'administrators_authorized_keys'
Get-Content "$identity.pub" | Set-Content $authorizedKeys -Encoding ascii
& icacls.exe $authorizedKeys /inheritance:r /grant:r '*S-1-5-32-544:F' '*S-1-5-18:F'
@'
ListenAddress 127.0.0.1
HostKey __PROGRAMDATA__/ssh/ssh_host_ed25519_key
PubkeyAuthentication yes
PasswordAuthentication no
AuthorizedKeysFile __PROGRAMDATA__/ssh/administrators_authorized_keys
'@ | Set-Content "$config\sshd_config" -Encoding ascii
& "$ssh\sshd.exe" -t -f "$config\sshd_config"
Start-Service sshd

$user = $env:USERNAME.ToLowerInvariant()
& "$ssh\ssh.exe" -o BatchMode=yes -o StrictHostKeyChecking=accept-new -o "UserKnownHostsFile=$env:RUNNER_TEMP/gantry-known-hosts" -i $identity "$user@127.0.0.1" whoami
$fingerprint = (& "$ssh\ssh-keygen.exe" -lf "$config\ssh_host_ed25519_key.pub").Split(' ')[1]
"GANTRY_TEST_WIN_HOST=127.0.0.1" >> $env:GITHUB_ENV
"GANTRY_TEST_WIN_USER=$user" >> $env:GITHUB_ENV
"GANTRY_TEST_WIN_KEY=$identity" >> $env:GITHUB_ENV
"GANTRY_TEST_WIN_HOSTKEY=$fingerprint" >> $env:GITHUB_ENV
