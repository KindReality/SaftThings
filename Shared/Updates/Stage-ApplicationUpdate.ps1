# Shared by both restart scripts. Stage and verify before stopping a working app.
function Get-VerifiedApplicationCache([string]$Application) {
    if ($Application -notin @('Controller','Experience')) {throw 'Unknown cached application.'}
    $root=[IO.Path]::GetFullPath((Join-Path (Get-SaftDataRoot) 'Packages')).TrimEnd('\')
    $current=Join-Path $root $Application
    if (Test-Path -LiteralPath (Join-Path $current 'build-manifest.sha256')) {return $current}
    return $current+'.previous'
}
function Save-VerifiedApplicationCache([string]$Stage,[string]$Application) {
    if ($Application -notin @('Controller','Experience')) {throw 'Unknown cached application.'}
    $root=[IO.Path]::GetFullPath((Join-Path (Get-SaftDataRoot) 'Packages')).TrimEnd('\')
    [void][IO.Directory]::CreateDirectory($root)
    $current=Join-Path $root $Application
    $previous=$current+'.previous'
    $pending=Join-Path $root ($Application+'.'+[Guid]::NewGuid().ToString('N'))
    foreach ($path in @($current,$previous,$pending)) {
        if ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($path)) -ine $root) {throw 'Cache escaped the package folder.'}
        if (Test-Path -LiteralPath $path) {
            foreach ($item in @(Get-Item -LiteralPath $path -Force)+@(Get-ChildItem -LiteralPath $path -Recurse -Force)) {
                if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {throw 'The local package cache contains a redirected item.'}
            }
        }
    }
    try {
        [void][IO.Directory]::CreateDirectory($pending)
        foreach ($item in Get-ChildItem -LiteralPath $Stage -Force) {Copy-Item -LiteralPath $item.FullName -Destination $pending -Recurse -Force}
        if (Test-Path -LiteralPath $current) {
            if (Test-Path -LiteralPath $previous) {Remove-Item -LiteralPath $previous -Recurse -Force}
            [IO.Directory]::Move($current,$previous)
        }
        [IO.Directory]::Move($pending,$current)
        if (Test-Path -LiteralPath $previous) {Remove-Item -LiteralPath $previous -Recurse -Force}
    } finally {if (Test-Path -LiteralPath $pending) {Remove-Item -LiteralPath $pending -Recurse -Force}}
}
function New-VerifiedApplicationStage([string]$Source, [string]$Application) {
    $manifestName = 'build-manifest.sha256'
    # The update monitor hashes the manifest file itself. Keep its exact bytes,
    # including its encoding/BOM, so a verified install is not seen as an update.
    $manifestBytes = [IO.File]::ReadAllBytes((Join-Path $Source $manifestName))
    $reader = [IO.StreamReader]::new([IO.MemoryStream]::new($manifestBytes), [Text.Encoding]::UTF8, $true)
    try { $manifest = $reader.ReadToEnd() } finally { $reader.Dispose() }
    $temporaryRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
    $stage = [IO.Path]::GetFullPath((Join-Path $temporaryRoot ('HomeTechnologies-Update-' + [Guid]::NewGuid().ToString('N'))))
    if ([IO.Path]::GetDirectoryName($stage) -ine $temporaryRoot) { throw 'Invalid update staging folder.' }
    [void][IO.Directory]::CreateDirectory($stage)
    $complete = $false
    try {
        $names = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
        foreach ($line in $manifest.Split([char]10)) {
            if (!$line.Trim()) { continue }
            $entry = $line.TrimEnd([char]13).Split([char]'|')
            if ($entry.Count -ne 2 -or $entry[0] -notmatch '^[A-Fa-f0-9]{64}$' -or
                [string]::IsNullOrWhiteSpace($entry[1]) -or [IO.Path]::IsPathRooted($entry[1]) -or $entry[1].Contains(':')) { throw 'Invalid build manifest.' }
            $relative = $entry[1]
            $inputPath = [IO.Path]::GetFullPath((Join-Path $Source $relative))
            $outputPath = [IO.Path]::GetFullPath((Join-Path $stage $relative))
            if (!$inputPath.StartsWith($Source.TrimEnd('\')+'\', [StringComparison]::OrdinalIgnoreCase) -or
                !$outputPath.StartsWith($stage+'\', [StringComparison]::OrdinalIgnoreCase) -or !$names.Add($relative)) { throw 'Invalid build manifest path.' }
            # Working configuration and media must never enter an update package.
            if ($relative -match '^(Media|logs|Configuration)(\\|/|$)' -or $relative -ieq 'appsettings.json' -or
                ($relative -ilike 'appsettings.*' -and $relative -notin @('appsettings.defaults.json','appsettings.environment.json'))) { throw 'Build manifest contains local user data.' }
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($outputPath))
            [IO.File]::Copy($inputPath, $outputPath, $false)
            if ((Get-FileSha256 -LiteralPath $outputPath) -ine $entry[0]) { throw "Build is still syncing: $relative. Existing app was not stopped." }
        }
        $restart = if ($Application -eq 'Controller') { 'Restart-Controller.ps1' } else { 'Restart-Experience.ps1' }
        foreach ($required in @(($Application+'.exe'), ($Application+'.dll'), ($Application+'.deps.json'), ($Application+'.runtimeconfig.json'), 'appsettings.defaults.json', $restart, 'Stage-ApplicationUpdate.ps1', 'DeploymentDirectory.ps1')) {
            if (!$names.Contains($required)) { throw "Build manifest is missing $required." }
        }
        if ($Application -eq 'Controller' -and !$names.Contains('appsettings.environment.json')) { throw 'Controller environment is missing.' }
        if ([Convert]::ToBase64String([IO.File]::ReadAllBytes((Join-Path $Source $manifestName))) -cne
            [Convert]::ToBase64String($manifestBytes)) { throw 'Build changed during staging. Existing app was not stopped.' }
        [IO.File]::WriteAllBytes((Join-Path $stage $manifestName), $manifestBytes)
        $complete = $true
        return $stage
    } finally {
        if (!$complete -and [IO.Path]::GetDirectoryName($stage) -ieq $temporaryRoot -and (Test-Path -LiteralPath $stage)) {
            Remove-Item -LiteralPath $stage -Recurse -Force
        }
    }
}
