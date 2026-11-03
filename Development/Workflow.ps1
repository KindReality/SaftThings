param([ValidateSet('Build','Preview','StopPreview','Publish')][string]$Action='Preview',[string]$Destination)
$ErrorActionPreference='Stop'
$repository=Split-Path -Parent $PSScriptRoot
$preview=Join-Path $repository 'artifacts\preview'
. (Join-Path $repository 'Setup\Installation.ps1')
. (Join-Path $repository 'Setup\DeploymentPackage.ps1')
try {
    if ($Action -eq 'Build') {
        & dotnet build (Join-Path $repository 'SaftThings.sln') -c Release -m:1 -p:UseSharedCompilation=false
        if ($LASTEXITCODE -ne 0) {throw 'Build failed; nothing was published.'}
        $snapshot=New-SaftDeploymentSnapshot $preview
        try {Write-SaftJson (Join-Path $preview 'build.json') @{Fingerprint=(Get-SaftPackageFingerprint $snapshot);BuiltUtc=[DateTime]::UtcNow.ToString('o')}}
        finally {Remove-SaftDeploymentSnapshot $snapshot}
        Write-Host ('Preview is ready at '+$preview+'. Run Preview.cmd to evaluate it, then Publish.cmd to promote these exact files.')
        exit 0
    }
    if ($Action -eq 'Publish') {
        $build=Get-Content -LiteralPath (Join-Path $preview 'build.json') -Raw | ConvertFrom-Json
        if ($build.Fingerprint -cne (Get-SaftPackageFingerprint $preview)) {throw 'Preview changed after the complete build. Run Build.cmd again.'}
        if (!$Destination) {$Destination=Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'SaftThings\Deployment'}
        Publish-SaftDeployment -Source $preview -Destination $Destination
        exit 0
    }
    $env:SaftThingsProfile='Preview'
    $env:SaftThings=$preview
    if ($Action -eq 'StopPreview') {
        foreach ($app in @('Controller','Experience')) {
            $executable=Join-Path (Get-SaftRuntimeDirectory $app) ($app+'.exe')
            foreach ($process in @(Get-Process -Name $app -ErrorAction SilentlyContinue)) {
                if ($process.Path -ieq $executable) {
                    [void]$process.CloseMainWindow()
                    if (!$process.WaitForExit(4000)) {Stop-Process -Id $process.Id -Force}
                }
            }
        }
        Write-Host 'Preview stopped. Published files and installed configuration were unchanged.'
        exit 0
    }
    if (Get-Process Controller,Experience -ErrorAction SilentlyContinue) {throw 'Close the installed Controller and Experience before starting preview; only one pair runs at a time.'}
    . (Join-Path $repository 'Setup\NativeStorage.ps1')
    Assert-SaftNativeStorageContext
    $snapshot=New-SaftDeploymentSnapshot $preview
    Remove-SaftDeploymentSnapshot $snapshot
    Initialize-SaftConfiguration $preview
    foreach ($app in @('Controller','Experience')) {[void][IO.Directory]::CreateDirectory((Join-Path (Get-SaftDataRoot) ($app+'\Media')))}
    foreach ($app in @('Controller','Experience')) {
        $path=Join-Path $preview ('Configuration\'+$app+'\appsettings.'+$env:COMPUTERNAME+'.json')
        $settings=Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
        foreach ($entry in @{ConfigurationMode=$true;UdpEventsPort=54342;UdpCommandsPort=54343}.GetEnumerator()) {$settings | Add-Member -MemberType NoteProperty -Name $entry.Key -Value $entry.Value -Force}
        if ($app -eq 'Controller') {
            foreach ($entry in @{DefinitionsPort=54344;ExperienceSupervisionEnabled=$false;Arduinos=@();ArduinoDiscovery=@{Enabled=$false};PeerDiscovery=@{Enabled=$false}}.GetEnumerator()) {$settings | Add-Member -MemberType NoteProperty -Name $entry.Key -Value $entry.Value -Force}
        } else {
            $settings | Add-Member -MemberType NoteProperty -Name InventoryPort -Value 54345 -Force
            $settings | Add-Member -MemberType NoteProperty -Name LocalController -Value @{Port=54344;Enabled=$true;MediaSyncEnabled=$true} -Force
        }
        Write-SaftJson $path $settings
        Copy-Item -LiteralPath $path -Destination (Join-Path (Get-SaftDataRoot) ('Configuration\'+$app+'\'+[IO.Path]::GetFileName($path))) -Force
    }
    $ps=Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    foreach ($app in @('Controller','Experience')) {
        # Existing shared routing supports two distinct loopback receivers.
        $env:SAFT_LOCAL_TEST_ADDRESS=if ($app -eq 'Controller') {'127.0.0.2'} else {'127.0.0.3'}
        $restart=if ($app -eq 'Controller') {'Restart-Controller.ps1'} else {'Restart-Experience.ps1'}
        & $ps -NoLogo -NoProfile -ExecutionPolicy Bypass -File (Join-Path $preview ($app+'\'+$restart)) -AutomaticUpdate
        if ($LASTEXITCODE -ne 0) {throw ($app+' preview failed to start.')}
    }
    Write-Host 'Preview is running with separate local data and loopback networking. Stop it with Preview.cmd -Action StopPreview.'
} catch {Write-Host ('ERROR: '+$_.Exception.Message) -ForegroundColor Red;exit 1}
