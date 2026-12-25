& {
    $ErrorActionPreference = 'Stop'
    $repository = 'PatrickMatthiesen/Gantry'
    $version = $env:GANTRY_VERSION
    if ([string]::IsNullOrEmpty($version)) {
        $release = Invoke-RestMethod -Uri "https://api.github.com/repos/$repository/releases/latest"
        $version = $release.tag_name
    }
    $version = ([string]$version) -creplace '^v', ''
    if ($version -cnotmatch '^[0-9]+\.[0-9]+\.[0-9]+([-+][a-zA-Z0-9.+-]+)?\z') {
        throw "Invalid Gantry release version: '$version'."
    }
    if ([string]::IsNullOrEmpty($env:LOCALAPPDATA)) {
        throw 'LOCALAPPDATA is required to install Gantry on Windows.'
    }

    function Add-GantryPathEntry([string]$pathValue, [string]$directory) {
        foreach ($entry in ($pathValue -split ';')) {
            $expanded = [Environment]::ExpandEnvironmentVariables($entry.Trim().Trim('"')).TrimEnd('\', '/')
            if ($expanded -ieq $directory.TrimEnd('\', '/')) {
                return $pathValue
            }
        }
        if ([string]::IsNullOrEmpty($pathValue)) {
            return $directory
        }
        return "$($pathValue.TrimEnd(';'));$directory"
    }

    $archive = "gantry-$version-win-x64.zip"
    $releaseUrl = "https://github.com/$repository/releases/download/v$version"
    $tempDir = Join-Path ([IO.Path]::GetTempPath()) ("gantry-" + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $tempDir | Out-Null
    try {
        $archivePath = Join-Path $tempDir $archive
        $checksumsPath = Join-Path $tempDir 'SHA256SUMS.txt'
        Write-Host "Downloading Gantry $version for win-x64..."
        Invoke-WebRequest -UseBasicParsing -Uri "$releaseUrl/$archive" -OutFile $archivePath
        Invoke-WebRequest -UseBasicParsing -Uri "$releaseUrl/SHA256SUMS.txt" -OutFile $checksumsPath

        $checksums = Get-Content -LiteralPath $checksumsPath
        $pattern = '^([a-fA-F0-9]{64})\s+\*?' + [regex]::Escape($archive) + '$'
        $expected = @(foreach ($line in $checksums) {
            if ($line -cmatch $pattern) {
                $Matches[1]
            }
        })
        if ($expected.Count -ne 1) {
            throw "Expected one valid SHA-256 checksum for $archive."
        }
        $actual = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash
        if ($actual -ine $expected[0]) {
            throw "SHA-256 checksum mismatch for $archive."
        }

        $extractDir = Join-Path $tempDir 'extracted'
        Expand-Archive -LiteralPath $archivePath -DestinationPath $extractDir
        $binary = Join-Path $extractDir 'gantry.exe'
        if (-not (Test-Path -LiteralPath $binary -PathType Leaf)) {
            throw "Expected gantry.exe in $archive."
        }

        $installDir = Join-Path $env:LOCALAPPDATA 'Gantry/bin'
        New-Item -ItemType Directory -Path $installDir -Force | Out-Null
        $destination = Join-Path $installDir 'gantry.exe'
        if (Test-Path -LiteralPath $destination -PathType Container) {
            throw "$destination is a directory."
        }
        Copy-Item -LiteralPath $binary -Destination $destination -Force
        $templatePattern = '\s+\*?' + [regex]::Escape("gantry-templates-$version.zip") + '$'
        if ($checksums -cmatch $templatePattern) {
            try {
                & $destination templates update
                if ($LASTEXITCODE -ne 0) {
                    throw "Gantry exited with code $LASTEXITCODE."
                }
            }
            catch {
                Write-Warning 'Could not cache project templates. Retry with gantry templates update.'
            }
        }

        $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
        $updatedUserPath = Add-GantryPathEntry $userPath $installDir
        if ($updatedUserPath -cne $userPath) {
            [Environment]::SetEnvironmentVariable('Path', $updatedUserPath, 'User')
        }
        $env:Path = Add-GantryPathEntry $env:Path $installDir
        Write-Host "Installed Gantry $version at $destination"
    }
    finally {
        Remove-Item -LiteralPath $tempDir -Recurse -Force
    }
}
