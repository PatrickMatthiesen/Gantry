namespace Gantry.Modules.Windows;

internal static class WinGetPackageScript
{
    internal const string ResolveExecutable = """
        $exe = & {
            $winget = @(Microsoft.PowerShell.Core\Get-Command -Name winget.exe -CommandType Application -ErrorAction SilentlyContinue)
            if ($winget.Count -gt 0) { return $winget[0].Path }

            $localAppData = [Environment]::GetFolderPath('LocalApplicationData')
            if ($localAppData) {
                $alias = [IO.Path]::Combine($localAppData, 'Microsoft\WindowsApps\winget.exe')
                try {
                    # Check the directory entry without opening or resolving the App Execution Alias.
                    $attributes = [IO.File]::GetAttributes($alias)
                    if (-not ($attributes -band [IO.FileAttributes]::Directory)) { return $alias }
                } catch [IO.IOException], [UnauthorizedAccessException] {
                    # Report the unavailable alias below.
                }
            }

            throw 'Could not resolve winget.exe on PATH or at LocalApplicationData\Microsoft\WindowsApps\winget.exe. Check that App Installer is registered and the alias is enabled for the session account.'
        }
        """;

    internal const string Snapshot = ResolveExecutable + "\n" + """
        function Invoke-WinGetNative($arguments, $seconds) {
            # The persistent PowerShell session owns stdin. WinGet must receive a closed pipe.
            $start = [Diagnostics.ProcessStartInfo]::new()
            $start.FileName = $exe
            $start.Arguments = "$arguments --source winget --disable-interactivity --no-progress --output-locale en-US"
            $start.UseShellExecute = $false
            $start.CreateNoWindow = $true
            $start.RedirectStandardInput = $true
            $start.RedirectStandardOutput = $true
            $start.RedirectStandardError = $true
            $start.StandardOutputEncoding = [Text.Encoding]::UTF8
            $start.StandardErrorEncoding = [Text.Encoding]::UTF8
            $process = [Diagnostics.Process]::new()
            $process.StartInfo = $start
            $started = $false
            $timedOut = $false
            try {
                $started = $process.Start()
                if (-not $started) { throw 'winget.exe did not start.' }
                $process.StandardInput.Close()
                $stdout = $process.StandardOutput.ReadToEndAsync()
                $stderr = $process.StandardError.ReadToEndAsync()
                if (-not $process.WaitForExit($seconds * 1000) -or
                    -not [Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]@($stdout, $stderr), 5000)) {
                    $timedOut = $true
                    return @{ TimedOut = $true }
                }
                return @{ ExitCode = $process.ExitCode; Text = $stdout.Result; ErrorText = $stderr.Result }
            } finally {
                try {
                    try {
                        if ($started -and -not $process.HasExited) {
                            # Terminate only the process started above. Installers may outlive WinGet.
                            try { $process.Kill() } catch { if (-not $process.HasExited) { throw } }
                            if (-not $process.WaitForExit(5000)) { throw 'WinGet did not stop after termination.' }
                        }
                    } finally {
                        if ($started) {
                            # Windows PowerShell leaves redirected readers open when disposing the process.
                            try { $process.StandardOutput.Dispose() } finally { $process.StandardError.Dispose() }
                        }
                    }
                } catch {
                    # Preserve the indeterminate outcome if cleanup fails.
                    if (-not $timedOut) { throw }
                } finally {
                    $process.Dispose()
                }
            }
        }

        function Format-WinGetDiagnostic($text) {
            $text = ($text -replace '[\x00-\x1f\x7f]', ' ').Trim()
            return $text.Substring(0, [Math]::Min(600, $text.Length))
        }

        function Fail-WinGet($operation, $result) {
            $diagnostic = Format-WinGetDiagnostic ($result.ErrorText + ' ' + $result.Text)
            throw ('WinGet {0} failed (0x{1:X8}). {2}' -f $operation, $result.ExitCode, $diagnostic)
        }

        function Get-WinGetColumn($line, $header, $column, $next) {
            $start = $header.Groups[$column].Index
            if ($start -ge $line.Length -or -not $header.Groups[$column].Success) { return '' }
            $end = $line.Length
            if ($next -and $header.Groups[$next].Success) {
                $end = [Math]::Min($end, $header.Groups[$next].Index)
            }
            return $line.Substring($start, $end - $start).Trim()
        }

        function Read-WinGetRow($id, $upgrades) {
            $arguments = "list --id $id --exact"
            if ($upgrades) { $arguments += ' --upgrade-available' }
            $result = Invoke-WinGetNative $arguments 35
            if ($result.TimedOut) { throw "WinGet $arguments timed out." }
            if ($result.ErrorText.Trim() -or ($result.ExitCode -ne 0 -and $result.ExitCode -ne 0x8A150014)) {
                Fail-WinGet $arguments $result
            }

            $text = $result.Text.Trim()
            $noInstalledMatch = 'No installed package found matching input criteria.'
            if ($result.ExitCode -eq 0x8A150014) {
                if (-not $text -or $text -ceq $noInstalledMatch) { return $null }
                Fail-WinGet $arguments $result
            }
            # List can also return success when filtering leaves no rows.
            if ($text -ceq $noInstalledMatch -or ($upgrades -and $text -ceq 'No available upgrade found.')) {
                return $null
            }

            $lines = @($text -split '\r?\n' | Where-Object { $_.Trim() })
            $tableStart = 0
            if ($upgrades -and $lines.Count -ge 2 -and $lines[0] -ceq $noInstalledMatch -and
                $lines[1] -ceq 'The following packages have an upgrade available, but require explicit targeting for upgrade:') {
                $tableStart = 2
            }
            $tableLines = $lines.Count - $tableStart
            if ($upgrades -and $tableStart -eq 0 -and $tableLines -eq 4 -and $lines[3].Trim() -ceq '1 upgrades available.') {
                $tableLines--
            }
            if ($tableLines -ne 3 -or $lines[$tableStart + 1].Trim() -cnotmatch '\A-{3,}\z') {
                throw "WinGet $arguments returned an ambiguous or unrecognized list. $(Format-WinGetDiagnostic $text)"
            }
            $header = [regex]::Match($lines[$tableStart], '\AName +(?<id>Id) +(?<version>Version)(?: +(?<available>Available))?(?: +(?<source>Source))? *\z')
            if (-not $header.Success) {
                throw "WinGet $arguments returned an ambiguous or unrecognized list. $(Format-WinGetDiagnostic $text)"
            }

            $line = $lines[$tableStart + 2]
            $idStart = $header.Groups['id'].Index
            $versionStart = $header.Groups['version'].Index
            $idColumn = Get-WinGetColumn $line $header 'id' 'version'
            $versionEnd = if ($header.Groups['available'].Success) { 'available' } else { 'source' }
            $installed = Get-WinGetColumn $line $header 'version' $versionEnd
            $available = Get-WinGetColumn $line $header 'available' 'source'
            $source = Get-WinGetColumn $line $header 'source' $null
            if ($line.Length -le $versionStart -or $line[$idStart - 1] -cne ' ' -or
                $line[$versionStart - 1] -cne ' ' -or -not $line.Substring(0, $idStart).Trim() -or
                $idColumn -cne $id -or $installed -cnotmatch $versionPattern -or
                ($available -and ($available -cnotmatch $versionPattern -or $available -ieq 'Unknown' -or $available -ceq $installed)) -or
                ($upgrades -and (-not $available -or $installed -ieq 'Unknown')) -or ($source -and $source -cne 'winget')) {
                throw "WinGet $arguments returned an unrecognized package row. $(Format-WinGetDiagnostic $line)"
            }
            return @{ Id = $id; Installed = $installed; Available = $available }
        }

        function Read-WinGetPackage($id) {
            $row = Read-WinGetRow $id $false
            if ($null -eq $row) { return @{ Id = $id; Installed = ''; Available = '' } }
            if ($row.Installed -ieq 'Unknown' -and ($desired -ne 'Present' -or $pin)) {
                throw "WinGet cannot ensure $desired for $id because its installed version is unknown."
            }
            if ($desired -eq 'Latest') {
                $upgrade = Read-WinGetRow $id $true
                if ($null -eq $upgrade) {
                    if ($row.Available) { throw "WinGet reported conflicting upgrade availability for $id." }
                } elseif ($upgrade.Installed -cne $row.Installed -or $upgrade.Available -cne $row.Available) {
                    throw "WinGet reported conflicting upgrade availability for $id."
                }
            } else {
                $row.Available = ''
            }
            return $row
        }

        function Read-Snapshot {
            foreach ($id in $packageIds) { Read-WinGetPackage $id }
        }

        function Write-Snapshot($marker, $rows) {
            [Console]::WriteLine($marker)
            foreach ($row in $rows) {
                [Console]::WriteLine([string]::Join([char]9, [string[]]@($row.Id, $row.Installed, $row.Available)))
            }
        }
        """;

    internal const string Apply = """
        function Test-WinGetDesired($row) {
            if ($desired -eq 'Absent') { return -not $row.Installed }
            if (-not $row.Installed) { return $false }
            if ($pin) { return $row.Installed -ceq $pin }
            return $desired -ne 'Latest' -or -not $row.Available
        }

        function Assert-WinGetUnchanged($row, $expected) {
            if (-not (Test-WinGetDesired $row) -and "$($row.Installed)/$($row.Available)" -cne $expected) {
                throw "WinGet state changed for $($row.Id) after the probe. Re-run the reconciliation."
            }
        }

        $before = @(Read-Snapshot)
        for ($i = 0; $i -lt $before.Count; $i++) {
            Assert-WinGetUnchanged $before[$i] $observed[$i]
        }
        for ($i = 0; $i -lt $before.Count; $i++) {
            $row = $before[$i]
            if (Test-WinGetDesired $row) { continue }
            $id = $row.Id
            # The batch scan or an earlier installer can leave an inventory record stale.
            if ($before.Count -gt 1) {
                $row = Read-WinGetPackage $id
                Assert-WinGetUnchanged $row $observed[$i]
                if (Test-WinGetDesired $row) { continue }
            }
            if ($desired -eq 'Absent') {
                $arguments = "uninstall --id $id --exact --silent --version $($row.Installed)"
            } elseif (-not $row.Installed) {
                $arguments = "install --id $id --exact --silent --no-upgrade --dependency-source winget"
                if ($pin) { $arguments += " --version $pin" }
            } else {
                $arguments = "upgrade --id $id --exact --silent"
                if ($pin) { $arguments += " --version $pin" }
            }
            $result = Invoke-WinGetNative $arguments 600
            if ($result.TimedOut) {
                $global:LASTEXITCODE = $mutationTimeoutExitCode
                return
            }
            if ($result.ExitCode -ne 0 -or $result.ErrorText.Trim()) {
                if ($pin -and $row.Installed -and $result.ExitCode -in @(0x8A15002B, 0x8A15004F)) {
                    $global:LASTEXITCODE = $unsupportedVersionExitCode
                    return
                }
                Fail-WinGet $arguments $result
            }
        }
        """;
}
