param([ValidateSet('Start','Restart')][string]$Action='Start', [ValidateSet('Both','Controller','Experience')][string]$Application='Both')
$ErrorActionPreference='Stop'
$env:SaftThingsProfile=$null
$env:SAFT_LOCAL_TEST_ADDRESS=$null
try {
    . (Join-Path $PSScriptRoot 'Setup\DeploymentDirectory.ps1')
    $state=Get-Content -LiteralPath (Join-Path $PSScriptRoot 'installation.json') -Raw | ConvertFrom-Json
    $registered=[Environment]::GetEnvironmentVariable('SaftThings','User')
    $env:SaftThings=if ([string]::IsNullOrWhiteSpace($registered)) {$state.Root} else {$registered}
    $session=(Get-Process -Id $PID).SessionId
    $apps=if ($Application -eq 'Both') { @('Experience','Controller') } else { @($Application) }
    $ps=Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    foreach ($app in $apps) {
        if ($Action -eq 'Start' -and @(Get-Process -Name $app -ErrorAction SilentlyContinue | Where-Object {$_.SessionId -eq $session}).Count) { continue }
        $runtime=if ($app -eq 'Controller') { Get-SaftRuntimeDirectory 'Controller' } else { Get-SaftRuntimeDirectory 'Experience' }
        $script=Join-Path $runtime $(if ($app -eq 'Controller') {'Restart-Controller.ps1'} else {'Restart-Experience.ps1'})
        if (!(Test-Path -LiteralPath $script)) {
            $package=Join-Path $env:LOCALAPPDATA ('SaftThings\Packages\'+$app)
            if (!(Test-Path -LiteralPath (Join-Path $package 'build-manifest.sha256'))) {$package+='.previous'}
            $script=Join-Path $package $(if ($app -eq 'Controller') {'Restart-Controller.ps1'} else {'Restart-Experience.ps1'})
        }
        # Never touch the UNC source on this path. Each app checks it in the background.
        $arguments=@('-NoLogo','-NoProfile','-ExecutionPolicy','Bypass','-File',$script,'-UseCached')
        if ($app -eq 'Experience' -and $Action -eq 'Start') {$arguments+='-StartIfNotRunning'}
        & $ps @arguments
        if ($LASTEXITCODE -ne 0) { throw ($app+' could not start from its verified local package. Run '+(Join-Path $env:SaftThings 'install.cmd')+' to repair it.') }
    }
} catch { Write-Error $_; exit 1 }
