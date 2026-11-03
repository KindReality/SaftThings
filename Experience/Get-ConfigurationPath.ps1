function Get-ExperienceConfigurationPath {
    $helper=Join-Path $PSScriptRoot 'DeploymentDirectory.ps1'
    if (!(Test-Path -LiteralPath $helper)) {$helper=Join-Path $PSScriptRoot '..\Shared\Configuration\DeploymentDirectory.ps1'}
    . $helper
    Join-Path (Get-SaftDataRoot) ('Configuration\Experience\appsettings.'+$env:COMPUTERNAME+'.json')
}
