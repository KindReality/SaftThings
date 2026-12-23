param([ValidateSet('Build','Preview','StopPreview','Publish','Release')][string]$Action='Preview',
      [string]$Destination,[switch]$CheckOnly,[string]$ReconcileHostOverrides)
$ErrorActionPreference='Stop'
$repository=Split-Path -Parent $PSScriptRoot
$preview=Join-Path $repository 'artifacts\preview'
. (Join-Path $repository 'Setup\Installation.ps1')
. (Join-Path $repository 'Setup\DeploymentPackage.ps1')
. (Join-Path $PSScriptRoot 'ReleaseVerification.ps1')

function Build-SaftPreview([string]$Commit) {
    $arguments=@('build',(Join-Path $repository 'SaftThings.sln'),'-c','Release','-m:1','-p:UseSharedCompilation=false')
    if ($Commit) {$arguments+=@('--no-incremental',('-p:SourceRevisionId='+$Commit))}
    & dotnet @arguments
    if ($LASTEXITCODE -ne 0) {throw 'Build failed; nothing was published.'}
    $snapshot=New-SaftDeploymentSnapshot $preview
    try {
        Write-SaftJson (Join-Path $preview 'build.json') @{
            Fingerprint=(Get-SaftPackageFingerprint $snapshot);BuiltUtc=[DateTime]::UtcNow.ToString('o');Commit=$Commit
        }
    } finally {Remove-SaftDeploymentSnapshot $snapshot}
}

function Invoke-SaftReleaseChecks {
    # These checks use local fixtures, mock devices and loopback or offscreen rendering.
    # Physical AV verification is performed separately on the deployed destination.
    Push-Location -LiteralPath $repository
    try {
        $checks=@(
            @{Project='Controller.Tests';Option='--background'},
            @{Project='Controller.Tests';Option='--updates'},
            @{Project='Controller.Tests';Option='--release-info'},
            @{Project='Experience.Tests';Option='--updates'},
            @{Project='Experience.Tests';Option='--release-info'},
            @{Project='Experience.Tests';Option='--background'},
            @{Project='Experience.Tests';Option='--spotify'},
            @{Project='Experience.Tests';Option='--streaming-catalog'},
            @{Project='Experience.Tests';Option='--capture'}
        )
        foreach ($check in $checks) {
            & dotnet run --no-build -c Release --project $check.Project -- $check.Option
            if ($LASTEXITCODE -ne 0) {throw ('Release check failed: '+$check.Project+' '+$check.Option)}
        }
        & dotnet run --no-build -c Release --project Telemetry.Tests
        if ($LASTEXITCODE -ne 0) {throw 'Release check failed: Telemetry.Tests'}
        & (Join-Path $repository 'Shared.Tests\PublicationChecks.ps1') -PreviewDirectory $preview
        & (Join-Path $repository 'Shared.Tests\ReleaseVerificationChecks.ps1') -PreviewDirectory $preview
    } finally {Pop-Location}
}

try {
    if (!$Destination) {$Destination=Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'SaftThings\Deployment'}
    if ($Action -eq 'Release') {
        if ($CheckOnly) {
            if (Write-SaftReleaseStatus $repository $Destination -Fetch) {exit 0}
            exit 1
        }
        $hosts=@()
        if ($ReconcileHostOverrides) {$hosts=@($ReconcileHostOverrides.Split(',') | ForEach-Object {$_.Trim()})}
        $commit=Assert-SaftReleaseSource $repository -Fetch
        Write-Host ('Building committed release '+$commit)
        Build-SaftPreview $commit
        $fingerprint=Assert-SaftReleasePackage $preview $commit
        Invoke-SaftReleaseChecks
        if ((Assert-SaftReleaseSource $repository -Fetch) -cne $commit) {throw 'GitHub main changed during the build. Start a new release.'}
        if ((Assert-SaftReleasePackage $preview $commit) -cne $fingerprint) {throw 'The verified preview changed during release checks.'}
        Publish-SaftDeployment -Source $preview -Destination $Destination -ReconcileHostOverrides $hosts
        if ((Assert-SaftReleasePackage $Destination $commit) -cne $fingerprint) {throw 'The published release differs from the verified build.'}
        if (!(Write-SaftReleaseStatus $repository $Destination -Fetch)) {throw 'Release published, but source or host version drift remains. Review the warnings above.'}
        Write-Host ('RELEASE VERIFIED: '+$commit)
        exit 0
    }
    if ($Action -eq 'Build') {
        Build-SaftPreview
        try {[void](Write-SaftReleaseStatus $repository $Destination)}
        catch {Write-Warning ('Could not check deployment drift: '+$_.Exception.Message)}
        Write-Host ('Preview is ready at '+$preview+'. Run Preview.cmd to evaluate it. Use Release.cmd for a committed, tested production release.')
        exit 0
    }
    if ($Action -eq 'Publish') {
        $build=Get-Content -LiteralPath (Join-Path $preview 'build.json') -Raw | ConvertFrom-Json
        if ($build.Fingerprint -cne (Get-SaftPackageFingerprint $preview)) {throw 'Preview changed after the complete build. Run Build.cmd again.'}
        if (!$build.Commit) {Write-Warning 'This preview has no verified clean source commit. Use Release.cmd for production publication.'}
        Publish-SaftDeployment -Source $preview -Destination $Destination
        try {[void](Write-SaftReleaseStatus $repository $Destination)}
        catch {Write-Warning ('Could not check deployment drift: '+$_.Exception.Message)}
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
        $path=Join-Path (Get-SaftDataRoot) ('Configuration\'+$app+'\appsettings.'+$env:COMPUTERNAME+'.json')
        $source=if (Test-Path -LiteralPath $path) {$path} else {$path+'.bak'}
        $settings=Get-Content -LiteralPath $source -Raw | ConvertFrom-Json
        foreach ($entry in @{ConfigurationMode=$true;UdpEventsPort=54342;UdpCommandsPort=54343}.GetEnumerator()) {$settings | Add-Member -MemberType NoteProperty -Name $entry.Key -Value $entry.Value -Force}
        if ($app -eq 'Controller') {
            foreach ($entry in @{DefinitionsPort=54344;ExperienceSupervisionEnabled=$false;Arduinos=@();ArduinoDiscovery=@{Enabled=$false};PeerDiscovery=@{Enabled=$false}}.GetEnumerator()) {$settings | Add-Member -MemberType NoteProperty -Name $entry.Key -Value $entry.Value -Force}
        } else {
            $settings | Add-Member -MemberType NoteProperty -Name InventoryPort -Value 54345 -Force
            $settings | Add-Member -MemberType NoteProperty -Name LocalController -Value @{Port=54344;Enabled=$true;MediaSyncEnabled=$true} -Force
        }
        Write-SaftJson $path $settings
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
