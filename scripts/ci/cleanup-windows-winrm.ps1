if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:RUNNER_OS -ne 'Windows') {
    return
}

if ($env:GANTRY_TEST_WINRM_USER -and $env:GANTRY_TEST_WINRM_ADMIN_WAS_ENABLED -eq 'False') {
    Disable-LocalUser -Name $env:GANTRY_TEST_WINRM_USER
}
Get-ChildItem WSMan:\localhost\Listener -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force
Remove-NetFirewallRule -Name 'GantryWinRmLoopback' -ErrorAction SilentlyContinue
if ($env:GANTRY_TEST_WINRM_CERT_THUMBPRINT) {
    Remove-Item "Cert:\LocalMachine\My\$env:GANTRY_TEST_WINRM_CERT_THUMBPRINT" -ErrorAction SilentlyContinue
}
Stop-Service WinRM -ErrorAction SilentlyContinue
