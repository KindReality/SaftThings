$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '..\Shared\Configuration\DeploymentDirectory.ps1')
$previous = $env:SaftThings
$oneDrive = $env:OneDrive
try {
    $root = Join-Path ([IO.Path]::GetTempPath()) "Saft Things & user's deployment"
    $env:SaftThings = $root
    $env:OneDrive = $null
    if ((Initialize-SaftThingsEnvironment) -cne $root) { throw 'SaftThings did not resolve without OneDrive.' }
    foreach ($invalid in @(' ', 'relative', 'C:relative', '\root-relative')) {
        $rejected = $false
        try { Get-SaftThingsRoot -Root $invalid | Out-Null } catch { $rejected = $true }
        if (!$rejected) { throw "Invalid deployment root accepted: $invalid" }
    }
    if ((Get-SaftThingsRoot -Root '\\server\share\SaftThings') -ne '\\server\share\SaftThings') { throw 'UNC deployment root rejected.' }
    $registered = [Environment]::GetEnvironmentVariable('SaftThings', 'User')
    if (!$registered) { $registered = [Environment]::GetEnvironmentVariable('SaftThings', 'Machine') }
    if ($registered) {
        $env:SaftThings = $null
        if ((Get-SaftThingsRoot) -cne [IO.Path]::GetFullPath($registered)) { throw 'Newly registered deployment root was not found.' }
    }
    Write-Output 'PASS: PowerShell deployment-root resolution without OneDrive, special characters, invalid roots, UNC paths and registered values.'
} finally {
    $env:SaftThings = $previous
    $env:OneDrive = $oneDrive
}
