$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot '..\Setup\ApplicationIdentity.ps1')
$fixture=Join-Path $env:TEMP ('SaftIdentity-'+[Guid]::NewGuid().ToString('N'))
$previousLocal=$env:LOCALAPPDATA
try {
    $env:LOCALAPPDATA=Join-Path $fixture 'local'
    $applicationDataRoot=Join-Path $env:LOCALAPPDATA 'Home Technologies'
    $runtime=Join-Path $fixture 'runtime'
    $previous='PresentationBeforeRename'
    $package=Join-Path $applicationDataRoot ('Packages\'+$previous)
    foreach ($location in @($runtime,$package)) {
        [void][IO.Directory]::CreateDirectory($location)
        foreach ($name in @('Restart-Experience.ps1',($previous+'.exe'),($previous+'.dll'),($previous+'.runtimeconfig.json'))) {
            [IO.File]::WriteAllText((Join-Path $location $name),'fixture, never executed')
        }
    }
    $media=Join-Path $applicationDataRoot ($previous+'\Media')
    $cache=Join-Path $applicationDataRoot ('Configuration\'+$previous)
    $destinationMedia=Join-Path $applicationDataRoot 'Experience\Media'
    foreach ($folder in @($media,$cache,$destinationMedia)) {[void][IO.Directory]::CreateDirectory($folder)}
    [IO.File]::WriteAllText((Join-Path $media 'keep.wav'),'preserve media')
    [IO.File]::WriteAllText((Join-Path $media 'collision.wav'),'preserve earlier local file')
    [IO.File]::WriteAllText((Join-Path $destinationMedia 'collision.wav'),'preserve canonical file')
    [IO.File]::WriteAllText((Join-Path $cache 'appsettings.TEST.json'),'preserve configuration bytes')
    [IO.File]::WriteAllText((Join-Path $cache 'appsettings.TEST.json.sync.json'),'{"Source":"previous source","Hash":"retained hash"}')
    Repair-SaftExperienceIdentity -Root '\\PRIMARY\SaftThings' -RuntimeDirectory $runtime
    if ([IO.File]::ReadAllText((Join-Path $destinationMedia 'keep.wav')) -cne 'preserve media' -or
        [IO.File]::ReadAllText((Join-Path $destinationMedia 'collision.wav')) -cne 'preserve canonical file' -or
        [IO.File]::ReadAllText((Join-Path $applicationDataRoot 'Configuration\Experience\appsettings.TEST.json')) -cne 'preserve configuration bytes') {throw 'Identity migration changed configuration or lost media.'}
    $baseline=Get-Content -LiteralPath (Join-Path $applicationDataRoot 'Configuration\Experience\appsettings.TEST.json.sync.json') -Raw | ConvertFrom-Json
    if ($baseline.Source -cne '\\PRIMARY\SaftThings\Configuration\Experience\appsettings.TEST.json' -or $baseline.Hash -cne 'retained hash') {throw 'Identity migration lost the configuration sync baseline.'}
    $retained=@(Get-ChildItem -LiteralPath (Join-Path $applicationDataRoot 'DeploymentBackups') -Filter 'collision.wav' -Recurse -File)
    if ($retained.Count -ne 1 -or [IO.File]::ReadAllText($retained[0].FullName) -cne 'preserve earlier local file' -or (Test-Path -LiteralPath $package)) {throw 'Conflicts or previous verified packages were not archived.'}
    Repair-SaftExperienceIdentity -Root '\\PRIMARY\SaftThings' -RuntimeDirectory $runtime
    if ([IO.File]::ReadAllText((Join-Path $destinationMedia 'keep.wav')) -cne 'preserve media') {throw 'A repeated identity migration changed media.'}
    $lockedSource=Join-Path $applicationDataRoot 'LockedPreviousData'
    $lockedDestination=Join-Path $applicationDataRoot 'RestoredData'
    [void][IO.Directory]::CreateDirectory($lockedSource)
    [IO.File]::WriteAllText((Join-Path $lockedSource 'keep.txt'),'retained despite directory lock')
    $lockedFile=Join-Path $lockedSource 'keep.txt'
    $directoryHandle=[IO.File]::Open($lockedFile,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    try {
        Move-SaftIdentityDirectory $lockedSource $lockedDestination (Join-Path $applicationDataRoot 'DeploymentBackups\LockedPreviousData')
        if ([IO.File]::ReadAllText((Join-Path $lockedDestination 'keep.txt')) -cne 'retained despite directory lock') {throw 'A locked source directory prevented data recovery.'}
    } finally {$directoryHandle.Dispose()}
    $marker=Join-Path $env:LOCALAPPDATA 'SaftThings\storage-layout-v3.json'
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($marker))
    [IO.File]::WriteAllText($marker,'{"Version":3}')
    $late=Join-Path $applicationDataRoot ($previous+'\Media\late.wav')
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($late));[IO.File]::WriteAllText($late,'rollback only')
    Repair-SaftExperienceIdentity -Root '\\PRIMARY\SaftThings' -RuntimeDirectory $runtime
    if (!(Test-Path -LiteralPath $late) -or (Test-Path -LiteralPath (Join-Path $destinationMedia 'late.wav'))) {throw 'Completed storage migration revisited retained legacy data.'}
    Write-Output 'PASS: product identity discovery, media/configuration retention, conflict/package archiving, sync baseline and safe reruns.'
} finally {
    $env:LOCALAPPDATA=$previousLocal
    $resolved=[IO.Path]::GetFullPath($fixture)
    if ([IO.Path]::GetDirectoryName($resolved) -ine [IO.Path]::GetFullPath($env:TEMP).TrimEnd('\') -or [IO.Path]::GetFileName($resolved) -notmatch '^SaftIdentity-[a-f0-9]{32}$') {throw 'Unsafe identity fixture cleanup.'}
    if (Test-Path -LiteralPath $resolved) {Remove-Item -LiteralPath $resolved -Recurse -Force}
}
