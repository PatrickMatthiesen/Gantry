# WinGet integration tests

The read-only `Probe=WinGet` test checks whether WinGet runs under the actual Gantry Windows SSH or WinRM session account. It uses the same executable resolver as Gantry, reads the WinGet version, and searches the `winget` catalog for the exact ID `7zip.7zip`. Each command must exit with code zero, produce usable stdout, and leave stderr empty. The search must return a row with that ID and a package version. [WinGet search options](https://learn.microsoft.com/en-us/windows/package-manager/winget/search)

The separate `Probe=WinGetLifecycle` test installs an exact version with `PackageLag`, exercises `Present`, `Latest` and `Absent`, and checks that repeat runs leave matching state unchanged. It changes the VM's installed packages.

## Fixture prerequisites

Run these tests only against a disposable Windows VM. Run one transport at a time. The Gantry session account needs App Installer registered and a preinitialized `winget` source index. Prepare any required agreements before opting in. Disable automatic source refresh for the session account by setting its effective `source.autoUpdateIntervalInMinutes` to `0`. The source index needs to contain the package selected by the test. The lifecycle test also needs access to the installer and permission to install and uninstall the package without prompts. [WinGet source settings](https://learn.microsoft.com/en-us/windows/package-manager/winget/settings#source-settings)

The resolver checks for a `winget.exe` application on the session's PATH first. Microsoft OpenSSH 10.4 can omit the user PATH from SSH sessions. If PATH resolution fails, the resolver uses the session account's LocalApplicationData known folder to locate its `Microsoft\WindowsApps\winget.exe` alias and runs it by absolute path. If neither lookup succeeds, check App Installer registration and the app execution alias for that account.

Gantry and the fixtures pass `--output-locale en-US` so WinGet emits English messages and list headings for each command. This requires WinGet 1.30 or later. The override applies per invocation. [WinGet 1.30 release notes](https://github.com/microsoft/winget-cli/releases/tag/v1.30.320)

| Transport | Fixture settings |
| --- | --- |
| SSH | `GANTRY_TEST_WIN_HOST`, `GANTRY_TEST_WIN_USER`, `GANTRY_TEST_WIN_KEY` for the private key path, and `GANTRY_TEST_WIN_HOSTKEY` for the pinned SHA-256 host key fingerprint. Set `GANTRY_TEST_WIN_PORT` to override the default port of 22. |
| WinRM over HTTPS on port 5986 | `GANTRY_TEST_WINRM_USER`, `GANTRY_TEST_WINRM_PASSWORD`, `GANTRY_TEST_WINRM_DOMAIN`, and `GANTRY_TEST_WINRM_CERT_SHA256` for the pinned certificate fingerprint. Set `GANTRY_TEST_WINRM_HOST` to the hostname or IP address reachable by the test runner. The default is `127.0.0.1`. The TLS certificate must match that hostname or IP address. |

WinGet over WinRM requires the Windows user profile so WinGet can access `LOCALAPPDATA`. Both WinGet integration tests opt in. In your Gantry host, set `LoadUserProfile` on the WinRM transport you register for these targets. The default is `false`. PowerShell still starts with `-NoProfile`.

```csharp
var winrm = new WinRmTargetTransport(
    target => new UriBuilder("https", target.Address, 5986, "wsman").Uri,
    target => GetWinRmCredential(target))
{
    LoadUserProfile = true
};
```

## Run the read-only probe

Set the corresponding fixture variables outside the test command. Set the opt-in flag and use the filter to select only the WinGet probe.

```powershell
$env:GANTRY_TEST_WIN_WINGET = '1'
dotnet test tests/Gantry.IntegrationTests --filter 'Category=WindowsSsh&Probe=WinGet' --logger 'console;verbosity=detailed'
```

```powershell
$env:GANTRY_TEST_WINRM_WINGET = '1'
dotnet test tests/Gantry.IntegrationTests --filter 'Category=WindowsWinRm&Probe=WinGet' --logger 'console;verbosity=detailed'
```

Without the flag, the probe skips. If the flag is set and fixture settings are missing, the skip reason lists their names. With fixture settings present, session, executable, version, or search failures fail the test. The test output reports the failing command and exit code when available. Common blockers include a missing executable or unregistered App Installer, an unavailable source index, and outstanding source agreements. [WinGet return codes](https://github.com/microsoft/winget-cli/blob/master/doc/windows/package-manager/winget/returnCodes.md)

## Run the lifecycle test

Set the fixture variables for one transport and opt in with its separate lifecycle flag. Use the lifecycle filter so the command selects only that test.

The lifecycle package must be absent before the test starts. The default ID is `BurntSushi.ripgrep.MSVC`. To choose another package, set `GANTRY_TEST_WIN_WINGET_PACKAGE_ID` for SSH or `GANTRY_TEST_WINRM_WINGET_PACKAGE_ID` for WinRM. To exercise an upgrade, set `GANTRY_TEST_WIN_WINGET_VERSION` or `GANTRY_TEST_WINRM_WINGET_VERSION` to an older version that is still installable and that WinGet can upgrade to the catalog version. By default the test installs the catalog version and expects `Latest` to leave it unchanged.

```powershell
$env:GANTRY_TEST_WIN_WINGET_LIFECYCLE = '1'
dotnet test tests/Gantry.IntegrationTests --filter 'Category=WindowsSsh&Probe=WinGetLifecycle' --logger 'console;verbosity=detailed'
```

```powershell
$env:GANTRY_TEST_WINRM_WINGET_LIFECYCLE = '1'
dotnet test tests/Gantry.IntegrationTests --filter 'Category=WindowsWinRm&Probe=WinGetLifecycle' --logger 'console;verbosity=detailed'
```

## Evidence and limits

The read-only probe requests noninteractive operation and closes WinGet stdin. Session startup has a 30-second cancellation deadline. Each command gives WinGet up to 30 seconds to exit and allows five more seconds for its output pipes to close. Gantry applies a 45-second command deadline. The read-only probe runs only version and catalog queries. It never accepts agreements or runs setup, source management, or package changes. WinGet can write its usual diagnostic logs during a query.

A passing read-only probe establishes that the tested transport, account, WinGet version, and source index support an exact catalog lookup without input. A passing lifecycle test establishes installation, repeat behavior and removal for the tested package and fixture. It establishes an upgrade only when the test installs an older version first. Check each transport's test output for its result. A skipped test provides no live evidence.
