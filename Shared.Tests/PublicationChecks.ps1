$ErrorActionPreference='Stop'
$workspace=Split-Path -Parent $PSScriptRoot
. (Join-Path $workspace 'Setup\Installation.ps1')
$fixture=Join-Path $env:TEMP ('SaftPublication-'+[Guid]::NewGuid().ToString('N'))
$snapshot=$null
try {
    $snapshot=New-SaftDeploymentSnapshot (Join-Path $workspace 'artifacts\preview')
    $destination=Join-Path $fixture 'deployment'
    foreach ($relative in @('Configuration\Controller\appsettings.KEEP.json','Experience\Media\keep.mp4')) {
        $path=Join-Path $destination $relative
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path));[IO.File]::WriteAllText($path,'preserved local data')
    }
    Publish-SaftDeployment -Source $snapshot -Destination $destination
    Publish-SaftDeployment -Source $snapshot -Destination $destination
    if ((Get-SaftPackageFingerprint $destination) -cne (Get-SaftPackageFingerprint $snapshot)) {throw 'Publication rebuilt or changed manifest bytes.'}
    foreach ($relative in @('Configuration\Controller\appsettings.KEEP.json','Experience\Media\keep.mp4')) {
        if ([IO.File]::ReadAllText((Join-Path $destination $relative)) -cne 'preserved local data') {throw 'Publication overwrote working data.'}
    }
    $before=Get-FileSha256 (Join-Path $destination 'Controller\Controller.dll')
    [IO.File]::WriteAllText((Join-Path $snapshot 'Controller\Controller.dll'),'incomplete build')
    $rejected=$false
    try {Publish-SaftDeployment -Source $snapshot -Destination $destination} catch {$rejected=$true}
    if (!$rejected -or (Get-FileSha256 (Join-Path $destination 'Controller\Controller.dll')) -cne $before) {throw 'A partial package changed the live deployment.'}
    Write-Output 'PASS: exact tested-byte promotion, complete-package preflight, separate source/deployment folders and configuration/media retention.'
} finally {
    if ($snapshot) {Remove-SaftDeploymentSnapshot $snapshot}
    $resolved=[IO.Path]::GetFullPath($fixture)
    if ([IO.Path]::GetDirectoryName($resolved) -ine [IO.Path]::GetFullPath($env:TEMP).TrimEnd('\') -or [IO.Path]::GetFileName($resolved) -notmatch '^SaftPublication-[a-f0-9]{32}$') {throw 'Unsafe publication fixture cleanup.'}
    if (Test-Path -LiteralPath $resolved) {Remove-Item -LiteralPath $resolved -Recurse -Force}
}
