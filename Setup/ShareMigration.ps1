function Copy-SaftCurrentConfiguration([string]$Source,[string]$Destination,[string]$Backup) {
    $sourceFolder=Join-Path $Source 'Configuration'
    if (!(Test-Path -LiteralPath $sourceFolder)) {return}
    foreach ($file in @(Get-ChildItem -LiteralPath $sourceFolder -Recurse -File)) {
        if ($file.Name -match '\.(lock|tmp)$') {continue}
        $relative=$file.FullName.Substring($sourceFolder.Length+1)
        $target=Join-Path $Destination ('Configuration\'+$relative)
        # A new package owns its streaming catalog. Preserve a legacy copy only
        # when the destination package did not provide one.
        if ($relative -ieq 'Experience\streaming-catalog.json' -and (Test-Path -LiteralPath $target -PathType Leaf)) {continue}
        if (Test-Path -LiteralPath $target) {
            if ((Get-SaftHash $target) -ceq (Get-SaftHash $file.FullName)) {continue}
            $previous=Join-Path $Backup ('Configuration\'+$relative)
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($previous));[IO.File]::Copy($target,$previous,$false)
        }
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
        $pending=$target+'.'+[Guid]::NewGuid().ToString('N')+'.tmp'
        try {
            [IO.File]::Copy($file.FullName,$pending,$false)
            if ([IO.File]::Exists($target)) {[IO.File]::Replace($pending,$target,[NullString]::Value)} else {[IO.File]::Move($pending,$target)}
        } finally {if ([IO.File]::Exists($pending)) {[IO.File]::Delete($pending)}}
    }
}
function New-SaftShareWithAccess([string]$Name,[string]$Path,[string]$Descriptor,$Access) {
    if (![string]::IsNullOrWhiteSpace($Descriptor)) {
        # Preserve raw SIDs too: an old/unresolved ACE must not prevent a move.
        $dacl=([Security.AccessControl.RawSecurityDescriptor]::new($Descriptor)).GetSddlForm([Security.AccessControl.AccessControlSections]::Access)
        New-SmbShare -Name $Name -Path $Path -SecurityDescriptor $dacl | Out-Null
        return
    }
    $administrators=([Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')).Translate([Security.Principal.NTAccount]).Value
    New-SmbShare -Name $Name -Path $Path -FullAccess $administrators | Out-Null
    foreach ($entry in $Access) {
        if ($entry.AccessControlType.ToString() -eq 'Deny') {Block-SmbShareAccess -Name $Name -AccountName $entry.AccountName -Force | Out-Null}
        else {Grant-SmbShareAccess -Name $Name -AccountName $entry.AccountName -AccessRight $entry.AccessRight -Force | Out-Null}
    }
}
function Set-SaftShareLocation([string]$Name,[string]$Path,[string]$PreviousPath) {
    Assert-SaftAdministrator
    $share=Get-SmbShare -Name $Name -ErrorAction SilentlyContinue
    if (!$share -or $share.Path -ieq $Path) {return}
    if (!$PreviousPath -or $share.Path -ine $PreviousPath) {throw ('The '+$Name+' share changed unexpectedly; it was not replaced.')}
    if (![IO.Directory]::Exists($Path)) {throw ('The new share folder does not exist: '+$Path+'. The existing '+$Name+' share was preserved.')}
    $access=@(Get-SmbShareAccess -Name $Name)
    $backup=Join-Path $env:LOCALAPPDATA ('SaftThings\DeploymentBackups\ShareMove-'+[Guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($backup)
    Write-SaftJson (Join-Path $backup 'share.json') @{Name=$Name;PreviousPath=$share.Path;Path=$Path;SecurityDescriptor=$share.SecurityDescriptor;Access=@($access | Select-Object AccountName,AccessControlType,AccessRight)}
    # Refresh after the administrator prompt so edits made while it was pending
    # are included in the new location. The old share remains the authority here.
    if ($Name -eq 'SaftThings') {Copy-SaftCurrentConfiguration -Source $share.Path -Destination $Path -Backup $backup}
    Remove-SmbShare -Name $Name -Force -Confirm:$false
    try {
        New-SaftShareWithAccess $Name $Path $share.SecurityDescriptor $access
    } catch {
        $failure=$_
        $current=Get-SmbShare -Name $Name -ErrorAction SilentlyContinue
        if ($current -and $current.Path -ieq $Path) {Remove-SmbShare -Name $Name -Force -Confirm:$false}
        if (!(Get-SmbShare -Name $Name -ErrorAction SilentlyContinue)) {
            New-SaftShareWithAccess $Name $share.Path $share.SecurityDescriptor $access
        }
        throw $failure
    }
}
