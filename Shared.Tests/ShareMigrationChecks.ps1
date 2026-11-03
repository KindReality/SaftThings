$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot '..\Setup\Installation.ps1')
$fixture=Join-Path $env:TEMP ('SaftShareMove-'+[Guid]::NewGuid().ToString('N'))
$previousLocal=$env:LOCALAPPDATA
try {
    $env:LOCALAPPDATA=Join-Path $fixture 'local'
    $old=Join-Path $fixture 'previous';$new=Join-Path $fixture 'current'
    [void][IO.Directory]::CreateDirectory($old);[void][IO.Directory]::CreateDirectory($new)
    $script:shareState=[pscustomobject]@{Name='SaftThings';Path=$old}
    $script:failNew=$false
    $script:grants=New-Object 'Collections.Generic.List[string]'
    function Assert-SaftAdministrator {}
    function Get-SmbShare {param($Name,$ErrorAction) return $script:shareState}
    function Get-SmbShareAccess {param($Name) @(
        [pscustomobject]@{AccountName='PRIMARY\Reader';AccessRight='Read';AccessControlType='Allow'},
        [pscustomobject]@{AccountName='PRIMARY\Publisher';AccessRight='Full';AccessControlType='Allow'},
        [pscustomobject]@{AccountName='PRIMARY\Blocked';AccessRight='Full';AccessControlType='Deny'})}
    function Remove-SmbShare {param($Name,[switch]$Force,[switch]$Confirm) $script:shareState=$null}
    function New-SmbShare {
        param($Name,$Path,$FullAccess,$SecurityDescriptor)
        if ($script:failNew -and $Path -eq $new) {throw 'fixture new share failure'}
        $script:shareState=[pscustomobject]@{Name=$Name;Path=$Path}
        $script:savedDescriptor=$SecurityDescriptor
    }
    function Grant-SmbShareAccess {param($Name,$AccountName,$AccessRight,[switch]$Force) $script:grants.Add($AccountName+':'+$AccessRight)}
    function Block-SmbShareAccess {param($Name,$AccountName,[switch]$Force) $script:grants.Add($AccountName+':Deny')}
    Set-SaftShareLocation -Name SaftThings -Path $new -PreviousPath $old
    if ($script:shareState.Path -ne $new -or 'PRIMARY\Reader:Read' -notin $script:grants -or 'PRIMARY\Publisher:Full' -notin $script:grants -or 'PRIMARY\Blocked:Deny' -notin $script:grants) {throw 'Share relocation lost access entries.'}
    $script:shareState=[pscustomobject]@{Name='SaftThings';Path=$old};$script:failNew=$true
    $failed=$false
    try {Set-SaftShareLocation -Name SaftThings -Path $new -PreviousPath $old} catch {$failed=$_.Exception.Message -like '*fixture new share failure*'}
    if (!$failed -or $script:shareState.Path -ne $old) {throw 'A failed relocation did not restore the previous share.'}
    $changed=$false
    try {Set-SaftShareLocation -Name SaftThings -Path $new -PreviousPath (Join-Path $fixture 'unexpected')} catch {$changed=$true}
    if (!$changed -or $script:shareState.Path -ne $old) {throw 'An unexpectedly changed share was replaced.'}
    $missing=$false
    try {Set-SaftShareLocation -Name SaftThings -Path (Join-Path $fixture 'missing') -PreviousPath $old} catch {$missing=$_.Exception.Message -like '*does not exist*'}
    if (!$missing -or $script:shareState.Path -ne $old) {throw 'A missing destination changed the existing share.'}
    $script:failNew=$false
    $descriptor='O:SYG:SYD:(A;;FR;;;S-1-5-21-111-222-333-9999)'
    $script:shareState=[pscustomobject]@{Name='SaftThings';Path=$old;SecurityDescriptor=$descriptor}
    Set-SaftShareLocation -Name SaftThings -Path $new -PreviousPath $old
    $expectedDacl=([Security.AccessControl.RawSecurityDescriptor]::new($descriptor)).GetSddlForm([Security.AccessControl.AccessControlSections]::Access)
    if ($script:savedDescriptor -cne $expectedDacl) {throw 'Share permissions containing an unresolved SID were not preserved.'}
    Write-Output 'PASS: share access-entry preservation, guarded relocation and rollback (all SMB/elevation operations simulated).'
} finally {
    $env:LOCALAPPDATA=$previousLocal
    $resolved=[IO.Path]::GetFullPath($fixture)
    if ([IO.Path]::GetDirectoryName($resolved) -ine [IO.Path]::GetFullPath($env:TEMP).TrimEnd('\') -or [IO.Path]::GetFileName($resolved) -notmatch '^SaftShareMove-[a-f0-9]{32}$') {throw 'Unsafe share migration fixture cleanup.'}
    if (Test-Path -LiteralPath $resolved) {Remove-Item -LiteralPath $resolved -Recurse -Force}
}
