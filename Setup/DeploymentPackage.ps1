# A complete, verified two-application snapshot. Never rebuild during promotion.
$stageHelper=Join-Path $PSScriptRoot 'Stage-ApplicationUpdate.ps1'
if (!(Test-Path -LiteralPath $stageHelper)) {$stageHelper=Join-Path $PSScriptRoot '..\Shared\Updates\Stage-ApplicationUpdate.ps1'}
. $stageHelper
function Get-FileSha256([string]$LiteralPath) {
    $algorithm=[Security.Cryptography.SHA256]::Create();$stream=[IO.File]::OpenRead($LiteralPath)
    try {[BitConverter]::ToString($algorithm.ComputeHash($stream)).Replace('-','')} finally {$stream.Dispose();$algorithm.Dispose()}
}
function Get-SaftPackageFingerprint([string]$Root) {
    return ((Get-FileSha256 (Join-Path $Root 'Controller\build-manifest.sha256'))+':'+(Get-FileSha256 (Join-Path $Root 'Experience\build-manifest.sha256')))
}
function New-SaftDeploymentSnapshot([string]$Source) {
    $Source=[IO.Path]::GetFullPath($Source).TrimEnd('\')
    $snapshot=Join-Path ([IO.Path]::GetTempPath()) ('SaftDeployment-'+[Guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($snapshot)
    try {
        foreach ($app in @('Controller','Experience')) {
            $stage=New-VerifiedApplicationStage (Join-Path $Source $app) $app
            [IO.Directory]::Move($stage,(Join-Path $snapshot $app))
        }
        # Root setup files and the managed streaming catalog must be exactly the files tested in both app packages.
        $onboarding=Join-Path $snapshot 'Controller\Onboarding'
        foreach ($file in Get-ChildItem -LiteralPath $onboarding -Recurse -File) {
            $relative=$file.FullName.Substring($onboarding.Length+1)
            if ($relative -match '^(Configuration|Media|logs)(\\|/|$)' -and $relative -ine 'Configuration\Experience\streaming-catalog.json') {throw 'A package attempted to overwrite deployment data.'}
            $other=Join-Path $snapshot ('Experience\Onboarding\'+$relative)
            if (!(Test-Path -LiteralPath $other) -or (Get-FileSha256 $other) -cne (Get-FileSha256 $file.FullName)) {throw 'Controller and Experience setup files differ. Build the complete solution.'}
            $target=Join-Path $snapshot $relative
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
            [IO.File]::Copy($file.FullName,$target,$false)
        }
        foreach ($name in @('install.cmd','Setup-Primary.cmd','Install-SaftThings.ps1','Configuration\Experience\streaming-catalog.json')) {
            if (!(Test-Path -LiteralPath (Join-Path $snapshot $name))) {throw ('Missing required deployment file: '+$name+'. Build the complete solution.')}
        }
        return $snapshot
    } catch {Remove-SaftDeploymentSnapshot $snapshot;throw}
}
function Remove-SaftDeploymentSnapshot([string]$Path) {
    $temporaryRoot=[IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
    $Path=[IO.Path]::GetFullPath($Path).TrimEnd('\')
    if ([IO.Path]::GetDirectoryName($Path) -ine $temporaryRoot -or [IO.Path]::GetFileName($Path) -notmatch '^SaftDeployment-[a-f0-9]{32}$') {throw 'Unsafe deployment snapshot cleanup path.'}
    if (Test-Path -LiteralPath $Path) {Remove-Item -LiteralPath $Path -Recurse -Force}
}
function Publish-SaftDeployment([string]$Source,[string]$Destination,[string[]]$ReconcileHostOverrides=@()) {
    foreach ($hostname in $ReconcileHostOverrides) {
        if ($hostname -notmatch '^[A-Za-z0-9-]{1,15}$') {throw 'Invalid hostname for deployment override reconciliation.'}
    }
    $Source=[IO.Path]::GetFullPath($Source).TrimEnd('\')
    $Destination=[IO.Path]::GetFullPath($Destination).TrimEnd('\')
    if ((!$Destination.StartsWith('\\') -and $Destination -eq [IO.Path]::GetPathRoot($Destination).TrimEnd('\')) -or $Destination -ieq $Source -or $Destination.StartsWith($Source+'\',[StringComparison]::OrdinalIgnoreCase) -or $Source.StartsWith($Destination+'\',[StringComparison]::OrdinalIgnoreCase)) {throw 'Choose a separate deployment directory, not a drive root or overlapping preview/source folder.'}
    $snapshot=New-SaftDeploymentSnapshot $Source
    try {
        [void][IO.Directory]::CreateDirectory($Destination)
        # Reject redirected managed destinations before replacing any files.
        foreach ($directory in @($Destination)+@('Controller','Experience','Setup' | ForEach-Object {Join-Path $Destination $_})) {
            if (Test-Path -LiteralPath $directory) {
                foreach ($item in @((Get-Item -LiteralPath $directory -Force))+@(Get-ChildItem -LiteralPath $directory -Recurse -Force)) {
                    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {throw 'The deployment contains a redirected managed path.'}
                }
            }
        }
        $hostReleases=@(Get-ChildItem -LiteralPath $Destination -Directory | Where-Object {
            $_.Name -match '^(Controller|Experience)\.[A-Za-z0-9-]{1,15}$' -and
                (Test-Path -LiteralPath (Join-Path $_.FullName 'build-manifest.sha256') -PathType Leaf)
        })
        $selectedReleases=@($hostReleases | Where-Object {$_.Name.Split('.')[1] -in $ReconcileHostOverrides})
        $targets=@([pscustomobject]@{Source=$snapshot;Destination=$Destination})
        foreach ($release in $selectedReleases) {
            $app=$release.Name.Split('.')[0]
            $targets+= [pscustomobject]@{Source=(Join-Path $snapshot $app);Destination=$release.FullName}
        }
        $manifests=New-Object 'Collections.Generic.List[object]'
        foreach ($publication in $targets) {
            foreach ($file in Get-ChildItem -LiteralPath $publication.Source -Recurse -File) {
                $relative=$file.FullName.Substring($publication.Source.Length+1)
                $target=[IO.Path]::GetFullPath((Join-Path $publication.Destination $relative))
                if (!$target.StartsWith($publication.Destination+'\',[StringComparison]::OrdinalIgnoreCase) -or
                    ($relative -match '^(Configuration|Media|logs)(\\|/|$)' -and $relative -ine 'Configuration\Experience\streaming-catalog.json')) {throw 'A package attempted to overwrite deployment data.'}
                if ($file.Name -eq 'build-manifest.sha256') {$manifests.Add([pscustomobject]@{Source=$file.FullName;Target=$target});continue}
                [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
                $pending=$target+'.'+[Guid]::NewGuid().ToString('N')+'.tmp'
                try {
                    [IO.File]::Copy($file.FullName,$pending,$false)
                    if ([IO.File]::Exists($target)) {[IO.File]::Replace($pending,$target,[NullString]::Value)} else {[IO.File]::Move($pending,$target)}
                } finally {if ([IO.File]::Exists($pending)) {[IO.File]::Delete($pending)}}
            }
        }
        # Publish all app manifests only after every app/setup payload is in place.
        $catalog='Configuration\Experience\streaming-catalog.json'
        if ((Get-FileSha256 (Join-Path $Destination $catalog)) -cne (Get-FileSha256 (Join-Path $snapshot $catalog))) {throw 'Published streaming catalog bytes differ from the tested package.'}
        foreach ($manifest in $manifests) {
            $pending=$manifest.Target+'.'+[Guid]::NewGuid().ToString('N')+'.tmp'
            try {
                [IO.File]::Copy($manifest.Source,$pending,$false)
                if ([IO.File]::Exists($manifest.Target)) {[IO.File]::Replace($pending,$manifest.Target,[NullString]::Value)} else {[IO.File]::Move($pending,$manifest.Target)}
            } finally {if ([IO.File]::Exists($pending)) {[IO.File]::Delete($pending)}}
        }
        if ((Get-SaftPackageFingerprint $Destination) -cne (Get-SaftPackageFingerprint $snapshot)) {throw 'Published manifest bytes differ from the tested package.'}
        foreach ($release in $selectedReleases) {
            $app=$release.Name.Split('.')[0]
            $hash=Get-FileSha256 (Join-Path $release.FullName 'build-manifest.sha256')
            if ($hash -cne (Get-FileSha256 (Join-Path $snapshot ($app+'\build-manifest.sha256')))) {throw ('Published override manifest differs from the tested package: '+$release.Name)}
            Write-Host ('Reconciled '+$release.Name+' with the common manifest '+$hash+'.')
        }
        Write-Host ('Published verified package to '+$Destination+'. Configuration and media retained.')
        $unselectedReleases=@($hostReleases | Where-Object {$_.Name.Split('.')[1] -notin $ReconcileHostOverrides})
        if ($unselectedReleases.Count) {
            Write-Warning ('Host-specific update sources remain in this deployment: '+($unselectedReleases.Name -join ', ')+'. Those hosts do not follow the common package updates until the overrides are reconciled.')
        }
    } finally {Remove-SaftDeploymentSnapshot $snapshot}
}
