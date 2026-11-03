. (Join-Path $PSScriptRoot 'ApplicationIdentity.ps1')
function Repair-SaftStorageLayout {
    if (Test-SaftPreview) {return}
    $legacy=Join-Path $env:LOCALAPPDATA 'Home Technologies'
    $current=Get-SaftDataRoot
    $marker=Join-Path $current 'storage-layout-v3.json'
    if (Test-Path -LiteralPath $marker) {return}
    $archive=Join-Path $current ('MigrationBackups\'+[Guid]::NewGuid().ToString('N'))
    $legacyExperience=Join-Path ([IO.Path]::GetTempPath()) 'Experience'
    $legacyController=Join-Path $legacy 'Controller\Application'
    $session=(Get-Process -Id $PID).SessionId
    foreach ($app in @('Controller','Experience')) {
        $old=if ($app -eq 'Controller') {$legacyController} else {$legacyExperience}
        foreach ($process in @(Get-Process -Name $app -ErrorAction SilentlyContinue)) {
            if ($process.SessionId -eq $session -and $process.Path -ieq (Join-Path $old ($app+'.exe'))) {
                [void]$process.CloseMainWindow()
                if (!$process.WaitForExit(3000)) {Stop-Process -Id $process.Id -Force}
                if (!$process.WaitForExit(5000)) {throw 'Previous runtime did not stop; migration was cancelled.'}
            }
        }
        Move-SaftIdentityDirectory (Join-Path $old ('logs\'+$app)) (Get-SaftLogDirectory $app) (Join-Path $archive ('Logs\'+$app)) -CopyOnly
    }
    foreach ($name in @('Configuration','Controller\Media','Experience\Media','Packages','Launcher')) {
        Move-SaftIdentityDirectory (Join-Path $legacy $name) (Join-Path $current $name) (Join-Path $archive $name) -CopyOnly
    }
    [void][IO.Directory]::CreateDirectory($current)
    [IO.File]::WriteAllText($marker,'{"Version":3}',[Text.UTF8Encoding]::new($false))
    # Original folders remain available for rollback until installation and share
    # migration are complete. Never remove live media beneath an existing SMB share.
}
