# Preserve local data when a product's executable/assembly identity is renamed.
# Discover previous identities from our own runtime/package metadata, not aliases
# that keep retired product names in the current source.
function Move-SaftIdentityDirectory([string]$Source,[string]$Destination,[string]$Archive,[switch]$CopyOnly) {
    if (!(Test-Path -LiteralPath $Source -PathType Container)) {return}
    $allowedRoots=@('Home Technologies','SaftThings','Programs\SaftThings' | ForEach-Object {[IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA $_)).TrimEnd('\')+'\'})
    $legacyRuntime=[IO.Path]::GetFullPath((Join-Path ([IO.Path]::GetTempPath()) 'Experience')).TrimEnd('\')
    foreach ($path in @($Source,$Destination,$Archive)) {
        $absolute=[IO.Path]::GetFullPath($path)
        $allowed=@($allowedRoots | Where-Object {$absolute.StartsWith($_,[StringComparison]::OrdinalIgnoreCase)}).Count -gt 0
        if (![IO.Path]::IsPathRooted($path) -or (!$allowed -and $absolute -ine $legacyRuntime -and !$absolute.StartsWith($legacyRuntime+'\',[StringComparison]::OrdinalIgnoreCase))) {throw 'Storage migration must stay inside known per-user application folders.'}
    }
    $Source=[IO.Path]::GetFullPath($Source).TrimEnd('\')
    $Destination=[IO.Path]::GetFullPath($Destination).TrimEnd('\')
    if ($Source -ieq $Destination -or $Destination.StartsWith($Source+'\',[StringComparison]::OrdinalIgnoreCase)) {throw 'Invalid identity migration target.'}
    foreach ($item in @((Get-Item -LiteralPath $Source -Force))+@(Get-ChildItem -LiteralPath $Source -Recurse -Force)) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {throw 'Identity migration cannot move redirected data.'}
    }
    if (Test-Path -LiteralPath $Destination) {
        foreach ($item in @((Get-Item -LiteralPath $Destination -Force))+@(Get-ChildItem -LiteralPath $Destination -Recurse -Force)) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {throw 'Identity migration cannot write into redirected data.'}
        }
    }
    if (!(Test-Path -LiteralPath $Destination) -and !$CopyOnly) {
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Destination))
        try {[IO.Directory]::Move($Source,$Destination);return}
        catch [IO.IOException] { [void][IO.Directory]::CreateDirectory($Destination) }
        catch [UnauthorizedAccessException] { [void][IO.Directory]::CreateDirectory($Destination) }
    }
    # Never overwrite a newer destination or discard a conflicting local file.
    foreach ($file in @(Get-ChildItem -LiteralPath $Source -Recurse -File -Force)) {
        $relative=$file.FullName.Substring($Source.Length+1)
        $target=Join-Path $Destination $relative
        if (!(Test-Path -LiteralPath $target)) {
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
            if ($CopyOnly) {
                $pending=$target+'.migration.'+[Guid]::NewGuid().ToString('N')+'.tmp'
                try {[IO.File]::Copy($file.FullName,$pending,$false);[IO.File]::Move($pending,$target)}
                finally {if ([IO.File]::Exists($pending)) {[IO.File]::Delete($pending)}}
                continue
            }
            try {[IO.File]::Move($file.FullName,$target)}
            catch [IO.IOException] {[IO.File]::Copy($file.FullName,$target,$false)}
            catch [UnauthorizedAccessException] {[IO.File]::Copy($file.FullName,$target,$false)}
        }
    }
    if ($CopyOnly) {return}
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Archive))
    try {[IO.Directory]::Move($Source,$Archive)}
    catch [IO.IOException] {Write-Warning ('Data is available at '+$Destination+'. The previous folder is in use and was retained at '+$Source+'.')}
    catch [UnauthorizedAccessException] {Write-Warning ('Data is available at '+$Destination+'. The previous folder could not be archived and was retained at '+$Source+'.')}
}
function Repair-SaftExperienceIdentity([string]$Root,[string]$RuntimeDirectory=(Join-Path ([IO.Path]::GetTempPath()) 'Experience')) {
    # Once migration reached the current data root, retained legacy metadata is
    # rollback material; do not recreate intermediate folders on every restart.
    if (Test-Path -LiteralPath (Join-Path $env:LOCALAPPDATA 'SaftThings\storage-layout-v3.json')) {return}
    $applicationDataRoot=Join-Path $env:LOCALAPPDATA 'Home Technologies'
    $packages=Join-Path $applicationDataRoot 'Packages'
    $identities=New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    $locations=@($RuntimeDirectory)+@(Get-ChildItem -LiteralPath $packages -Directory -ErrorAction SilentlyContinue | Select-Object -ExpandProperty FullName)
    foreach ($location in $locations) {
        if (!(Test-Path -LiteralPath (Join-Path $location 'Restart-Experience.ps1'))) {continue}
        foreach ($metadata in @(Get-ChildItem -LiteralPath $location -Filter '*.runtimeconfig.json' -File)) {
            $identity=$metadata.Name -replace '\.runtimeconfig\.json$',''
            if ($identity -notin @('Experience','Controller','.','..') -and
                (Test-Path -LiteralPath (Join-Path $location ($identity+'.exe'))) -and
                (Test-Path -LiteralPath (Join-Path $location ($identity+'.dll')))) {[void]$identities.Add($identity)}
        }
    }
    foreach ($identity in $identities) {
        # Stop only this user's prior executable from the known local runtime.
        $expected=Join-Path $RuntimeDirectory ($identity+'.exe')
        $session=(Get-Process -Id $PID).SessionId
        foreach ($process in @(Get-Process -Name $identity -ErrorAction SilentlyContinue)) {
            if ($process.SessionId -eq $session -and $process.Path -ieq $expected) {
                [void]$process.CloseMainWindow()
                if (!$process.WaitForExit(3000)) {Stop-Process -Id $process.Id -Force}
                if (!$process.WaitForExit(5000)) {throw 'The previous presentation process did not stop; its data was retained.'}
            }
        }
        $backup=Join-Path $applicationDataRoot ('DeploymentBackups\Identity-'+[Guid]::NewGuid().ToString('N'))
        Move-SaftIdentityDirectory (Join-Path $applicationDataRoot $identity) (Join-Path $applicationDataRoot 'Experience') (Join-Path $backup 'LocalData')
        Move-SaftIdentityDirectory (Join-Path $applicationDataRoot ('Configuration\'+$identity)) (Join-Path $applicationDataRoot 'Configuration\Experience') (Join-Path $backup 'Configuration')
        foreach ($baseline in @(Get-ChildItem -LiteralPath (Join-Path $applicationDataRoot 'Configuration\Experience') -Filter '*.sync.json' -File -ErrorAction SilentlyContinue)) {
            $state=Get-Content -LiteralPath $baseline.FullName -Raw | ConvertFrom-Json
            if ($state.Source) {
                $state.Source=Join-Path $Root ('Configuration\Experience\'+($baseline.Name -replace '\.sync\.json$',''))
                [IO.File]::WriteAllText($baseline.FullName,($state | ConvertTo-Json -Depth 12),[Text.UTF8Encoding]::new($false))
            }
        }
        foreach ($name in @($identity,$identity+'.previous')) {
            $oldPackage=Join-Path $packages $name
            if (Test-Path -LiteralPath $oldPackage -PathType Container) {
                [void][IO.Directory]::CreateDirectory($backup)
                [IO.Directory]::Move($oldPackage,(Join-Path $backup $name))
            }
        }
        Write-Host 'Preserved local presentation settings and media under the Experience application name.'
    }
}
