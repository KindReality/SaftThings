# Shared by launchers; compatible with inbox Windows PowerShell 5.1.
function Test-SaftPreview {return $env:SaftThingsProfile -ieq 'Preview'}
function Get-SaftDataRoot {
    $path=Join-Path $env:LOCALAPPDATA 'SaftThings'
    if (Test-SaftPreview) {$path=Join-Path $path 'Preview'}
    return [IO.Path]::GetFullPath($path)
}
function Get-SaftProgramsRoot {
    $path=Join-Path $env:LOCALAPPDATA 'Programs\SaftThings'
    if (Test-SaftPreview) {$path=Join-Path $path 'Preview'}
    return [IO.Path]::GetFullPath($path)
}
function Get-SaftRuntimeDirectory([string]$Application) {
    if ($Application -notin @('Controller','Experience')) {throw 'Unknown application.'}
    return Join-Path (Get-SaftProgramsRoot) $Application
}
function Get-SaftLogDirectory([string]$Application) {return Join-Path (Get-SaftDataRoot) ('Logs\'+$Application)}
function Get-SaftThingsRoot {
    param([string]$Root)
    $deploymentRoot = $Root
    if (!$PSBoundParameters.ContainsKey('Root')) {
        $deploymentRoot = [Environment]::GetEnvironmentVariable('SaftThings', 'Process')
        if ($null -eq $deploymentRoot) { $deploymentRoot = [Environment]::GetEnvironmentVariable('SaftThings', 'User') }
        if ($null -eq $deploymentRoot) { $deploymentRoot = [Environment]::GetEnvironmentVariable('SaftThings', 'Machine') }
    }
    if ([string]::IsNullOrWhiteSpace($deploymentRoot) -or $deploymentRoot -notmatch '^(?:[A-Za-z]:[\\/]|\\\\[^\\/]+[\\/][^\\/]+(?:[\\/]|$))') {
        throw 'Set the SaftThings environment variable to the absolute deployment folder containing Controller and Experience.'
    }
    return [IO.Path]::GetFullPath($deploymentRoot)
}

function Initialize-SaftThingsEnvironment {
    $root = Get-SaftThingsRoot
    # Children inherit a value even when Explorer has not seen a newly set user variable yet.
    $env:SaftThings = $root
    return $root
}
