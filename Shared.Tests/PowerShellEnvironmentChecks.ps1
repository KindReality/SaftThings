$ErrorActionPreference='Stop'
$workspace=Split-Path -Parent $PSScriptRoot
$fixture=Join-Path $env:TEMP ('SaftModulePaths-'+[Guid]::NewGuid().ToString('N'))
$powershell=Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
try {
    $bad=Join-Path $fixture 'Modules\Microsoft.PowerShell.Security\99.0.0'
    [void][IO.Directory]::CreateDirectory($bad)
    [IO.File]::WriteAllText((Join-Path $bad 'Microsoft.PowerShell.Security.psd1'),"@{RootModule='Broken.psm1';ModuleVersion='99.0.0';GUID='ddab160f-5c67-47af-913d-198a4072e666';FunctionsToExport=@('Get-Credential')}")
    [IO.File]::WriteAllText((Join-Path $bad 'Broken.psm1'),"throw 'FixtureSecurityModuleCannotLoad'")
    $check=Join-Path $fixture 'Check.ps1'
    $script=@'
$ErrorActionPreference='Stop'
$env:PSModulePath='__BAD__'+[IO.Path]::PathSeparator+$env:PSModulePath
$reproduced=$false
try {Import-Module Microsoft.PowerShell.Security -Force -ErrorAction Stop}
catch {if ($_.Exception.Message -like '*FixtureSecurityModuleCannotLoad*') {$reproduced=$true} else {throw}}
if (!$reproduced) {throw 'The fixture did not reproduce conflicting module discovery.'}
. '__INSTALLATION__'
$credentialCommand=Get-Command Microsoft.PowerShell.Security\Get-Credential -CommandType Cmdlet -ErrorAction Stop
$aclCommand=Get-Command Microsoft.PowerShell.Security\Get-Acl -CommandType Cmdlet -ErrorAction Stop
$inbox=$PSHOME
if ($credentialCommand.Module.ModuleBase -ine $inbox -or $aclCommand.Module.ModuleBase -ine $inbox -or $credentialCommand.ImplementingType.Assembly.GetName().Version.Major -ne 3) {throw 'Setup did not load the matching inbox Security module.'}
if (($env:PSModulePath -split [IO.Path]::PathSeparator)[0] -ine [IO.Path]::Combine($PSHOME,'Modules')) {throw 'Child processes would inherit the wrong module precedence.'}
'PASS: conflicting Security module reproduced; inbox credential/ACL commands and child module precedence restored without opening a password prompt.'
'@
    $script=$script.Replace('__BAD__',(Join-Path $fixture 'Modules').Replace("'","''")).Replace('__INSTALLATION__',(Join-Path $workspace 'Setup\Installation.ps1').Replace("'","''"))
    [IO.File]::WriteAllText($check,$script,(New-Object Text.UTF8Encoding($false)))
    & $powershell -NoLogo -NoProfile -ExecutionPolicy Bypass -File $check
    if ($LASTEXITCODE -ne 0) {throw 'PowerShell module environment checks failed.'}
} finally {
    $resolved=[IO.Path]::GetFullPath($fixture)
    if ([IO.Path]::GetDirectoryName($resolved) -ine [IO.Path]::GetFullPath($env:TEMP).TrimEnd('\') -or [IO.Path]::GetFileName($resolved) -notmatch '^SaftModulePaths-[a-f0-9]{32}$') {throw 'Unsafe fixture cleanup path.'}
    if (Test-Path -LiteralPath $resolved) {Remove-Item -LiteralPath $resolved -Recurse -Force}
}
