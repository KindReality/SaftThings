$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot '..\Setup\NativeStorage.ps1')
$original=$env:LOCALAPPDATA
$fixture=Join-Path $env:TEMP ('SaftNativeStorage-'+[Guid]::NewGuid().ToString('N'))
try {
    # Exercise the actual handle resolver as well as the pre-migration guard.
    $actual=Get-SaftPhysicalDirectory $PSScriptRoot
    if ($actual -ine [IO.Path]::GetFullPath($PSScriptRoot)) {throw 'Native directory resolution failed.'}
    $env:LOCALAPPDATA=$fixture
    function Get-SaftPhysicalDirectory([string]$Path) {return $Path}
    Assert-SaftNativeStorageContext
    function Get-SaftPhysicalDirectory([string]$Path) {return (Join-Path $fixture 'Packages\Example\LocalCache\SaftThings')}
    $rejected=$false
    try {Assert-SaftNativeStorageContext} catch {$rejected=$_.Exception.Message -like '*redirecting*File Explorer*'}
    if (!$rejected) {throw 'Virtualized AppData was accepted for installation.'}
    Write-Output 'PASS: native path resolution and redirected-AppData installation guard.'
} finally {
    $env:LOCALAPPDATA=$original
    $resolved=[IO.Path]::GetFullPath($fixture)
    if ([IO.Path]::GetDirectoryName($resolved) -ine [IO.Path]::GetFullPath($env:TEMP).TrimEnd('\') -or [IO.Path]::GetFileName($resolved) -notmatch '^SaftNativeStorage-[a-f0-9]{32}$') {throw 'Unsafe native storage fixture cleanup.'}
    if (Test-Path -LiteralPath $resolved) {Remove-Item -LiteralPath $resolved -Recurse -Force}
}
