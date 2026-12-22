[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string[]]$MediaRoots = @(
        (Join-Path $env:LOCALAPPDATA 'SaftThings\Controller\Media'),
        (Join-Path $env:LOCALAPPDATA 'SaftThings\Experience\Media')
    )
)

$ErrorActionPreference = 'Stop'
$manifest = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'Archived-Halloween-Media.json') -Raw | ConvertFrom-Json
$archived = @($manifest.Files | Group-Object RelativePath)
$removed = 0L
$bytes = 0L
$retained = 0L

foreach ($configuredRoot in $MediaRoots) {
    if (!(Test-Path -LiteralPath $configuredRoot -PathType Container)) { continue }
    $root = (Resolve-Path -LiteralPath $configuredRoot).Path.TrimEnd('\')
    if ($root -notmatch '\\SaftThings\\(Controller|Experience)\\Media$') {
        throw "Expected a SaftThings Controller or Experience Media folder: $root"
    }
    for ($directory = Get-Item -LiteralPath $root; $null -ne $directory; $directory = $directory.Parent) {
        if ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Redirected media location: $($directory.FullName)"
        }
    }
    foreach ($group in $archived) {
        $relativePath = $group.Name
        if ([IO.Path]::IsPathRooted($relativePath) -or $relativePath -match '(^|[\\/])\.\.([\\/]|$)') {
            throw "Invalid archive manifest path: $relativePath"
        }
        $path = [IO.Path]::GetFullPath((Join-Path $root $relativePath))
        if (!$path.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) { throw "Invalid archive path: $path" }
        if (!(Test-Path -LiteralPath $path -PathType Leaf)) { continue }
        $file = Get-Item -LiteralPath $path -Force
        $candidates = @($group.Group | Where-Object { $_.Length -eq $file.Length })
        if ($candidates.Count -eq 0 -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) { $retained++; continue }
        $directory = $file.Directory
        $redirected = $false
        while ($directory.FullName -ine $root) {
            if ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) { $redirected = $true; break }
            $directory = $directory.Parent
        }
        if ($redirected) { $retained++; continue }
        # Peer media synchronization uses the same length and UTC timestamp to
        # recognize an identical copy. Hash only files with differing metadata.
        $matchingMetadata = @($candidates | Where-Object {
            $_.LastWriteUtc -and ([DateTime]$_.LastWriteUtc).ToUniversalTime() -eq $file.LastWriteTimeUtc
        })
        if ($matchingMetadata.Count -ne 1) {
            $hash = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
            if (!($candidates.Sha256 -contains $hash)) { $retained++; continue }
        }
        if ($PSCmdlet.ShouldProcess($path, 'Remove archived duplicate')) {
            Remove-Item -LiteralPath $path -Force
            $removed++
            $bytes += $file.Length
        }
    }
}

Write-Host ("Removed {0} verified duplicates ({1:N2} GiB). Retained {2} differing or redirected files." -f $removed, ($bytes / 1GB), $retained)
