$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot '..\Shared\Configuration\DeploymentDirectory.ps1')
. (Join-Path $PSScriptRoot '..\Setup\StorageLayout.ps1')
$fixture=Join-Path $env:TEMP ('SaftStorage-'+[Guid]::NewGuid().ToString('N'))
$previousLocal=$env:LOCALAPPDATA;$previousTemp=$env:TEMP;$previousTmp=$env:TMP;$previousProfile=$env:SaftThingsProfile
try {
    $env:LOCALAPPDATA=Join-Path $fixture 'local';$env:TEMP=Join-Path $fixture 'temp';$env:TMP=$env:TEMP;$env:SaftThingsProfile=$null
    $legacy=Join-Path $env:LOCALAPPDATA 'Home Technologies'
    foreach ($relative in @('Configuration\Controller\appsettings.TEST.json','Controller\Media\keep.wav','Launcher\installation.json')) {
        $path=Join-Path $legacy $relative
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path));[IO.File]::WriteAllText($path,'retained bytes')
    }
    $log=Join-Path $env:TEMP 'Experience\logs\Experience\previous.jsonl'
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($log));[IO.File]::WriteAllText($log,'retained diagnostics')
    Repair-SaftStorageLayout
    foreach ($relative in @('Configuration\Controller\appsettings.TEST.json','Controller\Media\keep.wav','Launcher\installation.json')) {
        if ([IO.File]::ReadAllText((Join-Path (Get-SaftDataRoot) $relative)) -cne 'retained bytes' -or !(Test-Path -LiteralPath (Join-Path $legacy $relative))) {throw 'Storage migration lost data or removed the rollback copy.'}
    }
    if ([IO.File]::ReadAllText((Join-Path (Get-SaftLogDirectory 'Experience') 'previous.jsonl')) -cne 'retained diagnostics') {throw 'Diagnostics were left dependent on TEMP.'}
    $installed=Get-SaftRuntimeDirectory 'Experience';$installedData=Get-SaftDataRoot
    $env:SaftThingsProfile='Preview'
    if ((Get-SaftRuntimeDirectory 'Experience') -ieq $installed -or (Get-SaftDataRoot) -ieq $installedData) {throw 'Preview data/runtime are not isolated.'}
    Repair-SaftStorageLayout
    if (Test-Path -LiteralPath (Join-Path (Get-SaftDataRoot) 'storage-layout-v3.json')) {throw 'Preview migrated installed data.'}
    $env:SaftThingsProfile=$null
    [IO.File]::WriteAllText((Join-Path (Get-SaftDataRoot) 'Controller\Media\keep.wav'),'new local version')
    Repair-SaftStorageLayout
    if ([IO.File]::ReadAllText((Join-Path (Get-SaftDataRoot) 'Controller\Media\keep.wav')) -cne 'new local version') {throw 'A rerun reset current data.'}
    $copySource=Join-Path (Get-SaftDataRoot) 'CopySource';$copyDestination=Join-Path (Get-SaftDataRoot) 'CopyDestination'
    [void][IO.Directory]::CreateDirectory($copySource)
    $sourceFile=Join-Path $copySource 'test.mp4';[IO.File]::WriteAllText($sourceFile,'complete source file')
    $locked=[IO.File]::Open($sourceFile,[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
    try {
        $failed=$false
        try {Move-SaftIdentityDirectory $copySource $copyDestination (Join-Path (Get-SaftDataRoot) 'UnusedArchive') -CopyOnly} catch {$failed=$true}
        if (!$failed -or (Test-Path -LiteralPath (Join-Path $copyDestination 'test.mp4'))) {throw 'A failed copy left a final media file that a retry would skip.'}
    } finally {$locked.Dispose()}
    Move-SaftIdentityDirectory $copySource $copyDestination (Join-Path (Get-SaftDataRoot) 'UnusedArchive') -CopyOnly
    if ([IO.File]::ReadAllText((Join-Path $copyDestination 'test.mp4')) -cne 'complete source file') {throw 'Copy retry failed.'}
    Write-Output 'PASS: standard Programs/data/log paths, preview isolation, durable diagnostic migration, rollback copies and idempotent storage migration.'
} finally {
    $env:LOCALAPPDATA=$previousLocal;$env:TEMP=$previousTemp;$env:TMP=$previousTmp;$env:SaftThingsProfile=$previousProfile
    $resolved=[IO.Path]::GetFullPath($fixture)
    if ([IO.Path]::GetDirectoryName($resolved) -ine [IO.Path]::GetFullPath($previousTemp).TrimEnd('\') -or [IO.Path]::GetFileName($resolved) -notmatch '^SaftStorage-[a-f0-9]{32}$') {throw 'Unsafe storage fixture cleanup.'}
    if (Test-Path -LiteralPath $resolved) {Remove-Item -LiteralPath $resolved -Recurse -Force}
}
