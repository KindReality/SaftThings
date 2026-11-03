param([switch]$Plan)
$ErrorActionPreference='Stop'
$entry=Join-Path (Split-Path -Parent $PSScriptRoot) 'Install-SaftThings.ps1'
if (!(Test-Path -LiteralPath $entry)) {
    $entry=Join-Path $env:LOCALAPPDATA 'SaftThings\Launcher\Install-SaftThings.ps1'
    if (!(Test-Path -LiteralPath $entry)) {$entry=Join-Path $PSScriptRoot 'Onboarding\Install-SaftThings.ps1'}
}
$arguments=@('-NoLogo','-NoProfile','-ExecutionPolicy','Bypass','-File',$entry)
if ($Plan) {$arguments+='-Plan'}
& (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe') @arguments
exit $LASTEXITCODE
