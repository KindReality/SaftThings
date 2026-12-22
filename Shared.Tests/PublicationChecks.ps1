param([string]$PreviewDirectory)
$ErrorActionPreference='Stop'
$workspace=Split-Path -Parent $PSScriptRoot
if (!$PreviewDirectory) {$PreviewDirectory=Join-Path $workspace 'artifacts\preview'}
. (Join-Path $workspace 'Setup\Installation.ps1')
$fixture=Join-Path $env:TEMP ('SaftPublication-'+[Guid]::NewGuid().ToString('N'))
$snapshot=$null
$previousLocal=$env:LOCALAPPDATA
$previousComputer=$env:COMPUTERNAME
try {
    $preview=$PreviewDirectory
    $catalog='Configuration\Experience\streaming-catalog.json'
    $catalogHash=Get-FileSha256 (Join-Path $workspace 'Setup\streaming-catalog.json')
    foreach ($relative in @($catalog,('Controller\Onboarding\'+$catalog),('Experience\Onboarding\'+$catalog))) {
        if ((Get-FileSha256 (Join-Path $preview $relative)) -cne $catalogHash) {throw 'The build did not stage the exact streaming catalog.'}
    }
    $snapshot=New-SaftDeploymentSnapshot $preview
    $destination=Join-Path $fixture 'deployment'
    Publish-SaftDeployment -Source $snapshot -Destination $destination
    if ((Get-FileSha256 (Join-Path $destination $catalog)) -cne $catalogHash) {throw 'Fresh publication did not install the streaming catalog.'}
    $env:LOCALAPPDATA=Join-Path $fixture 'local'
    $env:COMPUTERNAME='BETA'
    Initialize-SaftConfiguration $destination
    foreach ($app in @('Controller','Experience')) {
        $relative='Configuration\'+$app+'\appsettings.BETA.json'
        $local=Join-Path (Get-SaftDataRoot) $relative
        if (!(Test-Path -LiteralPath $local -PathType Leaf) -or (Test-Path -LiteralPath (Join-Path $destination $relative))) {throw 'Fresh BETA configuration was not initialized locally or setup required share writes.'}
    }
    $retained=@('Configuration\Controller\appsettings.KEEP.json','Configuration\Experience\appsettings.BETA.json','Experience\Media\keep.mp4')
    foreach ($relative in $retained) {
        $path=Join-Path $destination $relative
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path));[IO.File]::WriteAllText($path,'preserved local data')
    }
    [IO.File]::WriteAllText((Join-Path $destination $catalog),'previous catalog')
    $hostOverride=Join-Path $destination 'Experience.ALPHA\build-manifest.sha256'
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($hostOverride))
    [IO.File]::WriteAllText($hostOverride,'host-specific release')
    Publish-SaftDeployment -Source $snapshot -Destination $destination
    if ((Get-FileSha256 (Join-Path $destination $catalog)) -cne $catalogHash) {throw 'Updating a deployment did not replace its previous streaming catalog.'}
    if ([IO.File]::ReadAllText($hostOverride) -cne 'host-specific release') {throw 'A common publication overwrote a host-specific release.'}
    if ((Get-SaftPackageFingerprint $destination) -cne (Get-SaftPackageFingerprint $snapshot)) {throw 'Publication rebuilt or changed manifest bytes.'}
    foreach ($relative in $retained) {
        if ([IO.File]::ReadAllText((Join-Path $destination $relative)) -cne 'preserved local data') {throw 'Publication overwrote working data.'}
    }
    $legacy=Join-Path $fixture 'legacy'
    $legacyCatalog=Join-Path $legacy $catalog
    $legacySettings=Join-Path $legacy 'Configuration\Experience\appsettings.MIGRATED.json'
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($legacyCatalog))
    [IO.File]::WriteAllText($legacyCatalog,'previous catalog')
    [IO.File]::WriteAllText($legacySettings,'preserved migrated host settings')
    Copy-SaftCurrentConfiguration -Source $legacy -Destination $destination -Backup (Join-Path $fixture 'migration-backup')
    if ((Get-FileSha256 (Join-Path $destination $catalog)) -cne $catalogHash -or
        [IO.File]::ReadAllText((Join-Path $destination 'Configuration\Experience\appsettings.MIGRATED.json')) -cne 'preserved migrated host settings') {throw 'Share migration overwrote the managed catalog or lost working settings.'}

    # Even a manifest-verified package may not publish a second file under Configuration.
    $forbidden='Configuration\Experience\appsettings.FORBIDDEN.json'
    foreach ($app in @('Controller','Experience')) {
        $manifest=Join-Path $snapshot ($app+'\build-manifest.sha256')
        $payload='Onboarding\'+$forbidden
        $file=Join-Path $snapshot ($app+'\'+$payload)
        [IO.File]::WriteAllText($file,'forbidden configuration')
        [IO.File]::WriteAllBytes($manifest+'.fixture-backup',[IO.File]::ReadAllBytes($manifest))
        [IO.File]::AppendAllText($manifest,([Environment]::NewLine+(Get-FileSha256 $file)+'|'+$payload+[Environment]::NewLine))
    }
    $rejected=$false
    try {Publish-SaftDeployment -Source $snapshot -Destination $destination} catch {$rejected=$_.Exception.Message -like '*overwrite deployment data*'}
    if (!$rejected -or (Test-Path -LiteralPath (Join-Path $destination $forbidden))) {throw 'The publisher allowed another managed configuration file.'}
    foreach ($app in @('Controller','Experience')) {
        $manifest=Join-Path $snapshot ($app+'\build-manifest.sha256')
        [IO.File]::WriteAllBytes($manifest,[IO.File]::ReadAllBytes($manifest+'.fixture-backup'))
        [IO.File]::Delete($manifest+'.fixture-backup')
        [IO.File]::Delete((Join-Path $snapshot ($app+'\Onboarding\'+$forbidden)))
    }
    $before=Get-FileSha256 (Join-Path $destination 'Controller\Controller.dll')
    [IO.File]::WriteAllText((Join-Path $snapshot 'Controller\Controller.dll'),'incomplete build')
    $rejected=$false
    try {Publish-SaftDeployment -Source $snapshot -Destination $destination} catch {$rejected=$true}
    if (!$rejected -or (Get-FileSha256 (Join-Path $destination 'Controller\Controller.dll')) -cne $before) {throw 'A partial package changed the live deployment.'}
    Write-Output 'PASS: exact tested-byte promotion, fresh BETA deployment and catalog update, share migration, configuration allowlist and configuration/media retention.'
    Write-Output 'PASS: complete-package preflight and separate source/deployment folders.'
} finally {
    $env:LOCALAPPDATA=$previousLocal
    $env:COMPUTERNAME=$previousComputer
    if ($snapshot) {Remove-SaftDeploymentSnapshot $snapshot}
    $resolved=[IO.Path]::GetFullPath($fixture)
    if ([IO.Path]::GetDirectoryName($resolved) -ine [IO.Path]::GetFullPath($env:TEMP).TrimEnd('\') -or [IO.Path]::GetFileName($resolved) -notmatch '^SaftPublication-[a-f0-9]{32}$') {throw 'Unsafe publication fixture cleanup.'}
    if (Test-Path -LiteralPath $resolved) {Remove-Item -LiteralPath $resolved -Recurse -Force}
}
