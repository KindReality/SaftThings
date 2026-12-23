# Developer-side verification only. Secondary machines continue using their verified local packages.
. (Join-Path $PSScriptRoot '..\Setup\DeploymentPackage.ps1')

function Get-SaftGitCommit([string]$Repository, [string]$Reference) {
    $commit = (& git -C $Repository rev-parse --verify ($Reference + '^{commit}') 2>$null)
    if ($LASTEXITCODE -ne 0 -or $commit -notmatch '^[0-9a-fA-F]{40}$') {
        throw ('Unable to verify Git commit ' + $Reference + '.')
    }
    return $commit.ToLowerInvariant()
}

function Get-SaftOriginMain([string]$Repository, [switch]$Fetch) {
    if ($Fetch) {
        & git -C $Repository fetch --quiet origin 'refs/heads/main:refs/remotes/origin/main' 2>$null | Out-Null
        if ($LASTEXITCODE -ne 0) {throw 'Unable to fetch GitHub origin/main.'}
    }
    return Get-SaftGitCommit $Repository 'refs/remotes/origin/main'
}

function Assert-SaftReleaseSource([string]$Repository, [switch]$Fetch) {
    $expected = Get-SaftOriginMain $Repository -Fetch:$Fetch
    $head = Get-SaftGitCommit $Repository HEAD
    $changes = & git -C $Repository status --porcelain=v1 --untracked-files=normal 2>$null
    if ($LASTEXITCODE -ne 0) {throw 'Unable to verify the source working tree.'}
    if ($changes) {throw 'Release requires a clean committed working tree.'}
    if ($head -cne $expected) {throw ('Release HEAD ' + $head + ' differs from origin/main ' + $expected + '.')}
    return $head
}

function Get-SaftAppCommit([string]$PackageDirectory, [ValidateSet('Controller','Experience')][string]$Application) {
    # The .NET SDK stamps SourceRevisionId into the committed build's ProductVersion.
    $dll = Join-Path $PackageDirectory ($Application + '.dll')
    $version = [Diagnostics.FileVersionInfo]::GetVersionInfo($dll).ProductVersion
    if ($version -notmatch '\+([0-9a-fA-F]{40})$') {throw ($Application + ' has no verifiable Git commit in its ProductVersion.')}
    return $Matches[1].ToLowerInvariant()
}

function Assert-SaftReleasePackage([string]$Root, [string]$Commit) {
    if ($Commit -notmatch '^[0-9a-fA-F]{40}$') {throw 'Expected a complete, 40-character release commit.'}
    $snapshot = New-SaftDeploymentSnapshot $Root
    try {
        # Compare the published root installer/setup/catalog with the files verified in both manifests.
        foreach ($file in Get-ChildItem -LiteralPath $snapshot -Recurse -File) {
            $relative = $file.FullName.Substring($snapshot.Length + 1)
            if ($relative -match '^(Controller|Experience)\\') {continue}
            if ((Get-FileSha256 (Join-Path $Root $relative)) -cne (Get-FileSha256 $file.FullName)) {
                throw ('Release setup or catalog differs from the verified package: ' + $relative)
            }
        }
        foreach ($app in @('Controller','Experience')) {
            $actual = Get-SaftAppCommit (Join-Path $snapshot $app) $app
            if ($actual -ine $Commit) {throw ($app + ' was built from ' + $actual + ', expected ' + $Commit + '.')}
        }
        $fingerprint = Get-SaftPackageFingerprint $snapshot
        if ((Get-SaftPackageFingerprint $Root) -cne $fingerprint) {throw 'Release manifests changed during verification.'}
        return $fingerprint
    } finally {Remove-SaftDeploymentSnapshot $snapshot}
}

function Write-SaftReleaseStatus {
    [CmdletBinding()]
    param([string]$Repository, [string]$Destination, [switch]$Fetch)
    $current = $true
    $expected = $null
    try { $expected = Get-SaftOriginMain $Repository -Fetch:$Fetch }
    catch {
        Write-Warning ('Release status could not verify GitHub main: ' + $_.Exception.Message)
        $current = $false
        if ($Fetch) {
            try { $expected = Get-SaftOriginMain $Repository }
            catch {Write-Warning 'No locally known origin/main commit is available.'}
        }
    }
    if ($expected) {
        $reference = if ($Fetch -and $current) {'GitHub main'} else {'Locally known origin/main'}
        Write-Host ($reference + ': ' + $expected)
    }
    if (!(Test-Path -LiteralPath $Destination -PathType Container)) {
        Write-Warning ('Deployment folder is unavailable: ' + $Destination)
        return $false
    }
    Write-Host ('Deployment: ' + $Destination)
    $commits = @{}
    foreach ($app in @('Controller','Experience')) {
        try {
            $commits[$app] = Get-SaftAppCommit (Join-Path $Destination $app) $app
            Write-Host ($app + ': ' + $commits[$app])
        } catch {
            Write-Warning ($app + ' release identity unavailable: ' + $_.Exception.Message)
            $current = $false
        }
    }
    if ($commits.Count -eq 2 -and $commits.Controller -cne $commits.Experience) {
        Write-Warning 'Release drift: the common Controller and Experience were built from different commits.'
        $current = $false
    }
    $checkCommit = if ($expected) {$expected} else {$commits.Controller}
    if ($checkCommit) {
        try {
            $fingerprint = Assert-SaftReleasePackage $Destination $checkCommit
            Write-Host ('Verified manifest fingerprint: ' + $fingerprint)
        } catch {
            Write-Warning ('Release drift or verification failed: ' + $_.Exception.Message + ' Run Release.cmd from current, clean main.')
            $current = $false
        }
    } else {$current = $false}

    # Existing host-specific packages can remain valid test sources but can also hide a common release update.
    foreach ($folder in Get-ChildItem -LiteralPath $Destination -Directory | Where-Object {
        $_.Name -match '^(Controller|Experience)\.[A-Za-z0-9-]{1,15}$' -and
            (Test-Path -LiteralPath (Join-Path $_.FullName 'build-manifest.sha256'))
    }) {
        $app = $folder.Name.Split('.')[0]
        try {
            $commit = Get-SaftAppCommit $folder.FullName $app
            $manifest = Join-Path $folder.FullName 'build-manifest.sha256'
            $common = Join-Path (Join-Path $Destination $app) 'build-manifest.sha256'
            if ((Get-FileSha256 $manifest) -cne (Get-FileSha256 $common) -or $commit -cne $commits[$app]) {
                Write-Warning ('Host-specific package ' + $folder.Name + ' differs from the common deployment (' + $commit + '). Reconcile it if this host should use the common release.')
                $current = $false
            } else {
                $verified = New-VerifiedApplicationStage $folder.FullName $app
                try {
                    if ((Get-FileSha256 (Join-Path $verified 'build-manifest.sha256')) -cne (Get-FileSha256 $common)) {
                        throw 'The host package changed during verification.'
                    }
                } finally {
                    $verified = [IO.Path]::GetFullPath($verified)
                    if ([IO.Path]::GetDirectoryName($verified) -ine [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') -or
                        [IO.Path]::GetFileName($verified) -notmatch '^HomeTechnologies-Update-[a-f0-9]{32}$') {throw 'Unsafe release verification stage path.'}
                    Remove-Item -LiteralPath $verified -Recurse -Force
                }
                Write-Host ($folder.Name + ': verified common manifest and commit')
            }
        } catch {
            Write-Warning ('Host-specific package ' + $folder.Name + ' could not be verified: ' + $_.Exception.Message)
            $current = $false
        }
    }
    if ($current) {Write-Host 'Release status: verified and current.'}
    return $current
}
