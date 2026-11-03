$ErrorActionPreference = 'Stop'
$workspace = Split-Path -Parent $PSScriptRoot
$powershell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
foreach ($application in @('Controller','Experience')) {
    if (Get-Process -Name $application -ErrorAction SilentlyContinue) { throw "Stop the real $application before running this fixture." }
    $fixture = Join-Path $PSScriptRoot ('restart-fixture-' + [Guid]::NewGuid().ToString('N'))
    $source = Join-Path $fixture "source & user's output"
    $temporary = Join-Path $fixture 'local temp'
    $cache = if ($application -eq 'Controller') { Join-Path $temporary 'Programs\SaftThings\Controller' } else { Join-Path $temporary 'Programs\SaftThings\Experience' }
    $project = if ($application -eq 'Controller') { 'Controller' } else { 'Experience' }
    $script = if ($application -eq 'Controller') { 'Restart-Controller.ps1' } else { 'Restart-Experience.ps1' }
    New-Item -ItemType Directory -Path $source,$cache -Force | Out-Null
    try {
        $program = Join-Path $fixture 'Fixture.cs'
        @'
using System; using System.IO; using System.Threading;
class Fixture {
 static void Main() {
  File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"started.txt"),
   System.Diagnostics.Process.GetCurrentProcess().Id.ToString());
  Thread.Sleep(Timeout.Infinite);
 }
}
'@ | Set-Content -LiteralPath $program
        & "$env:SystemRoot\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /platform:x64 ('/out:'+(Join-Path $source ($application+'.exe'))) $program
        if ($LASTEXITCODE -ne 0) { throw 'Could not build isolated executable.' }
        Copy-Item -LiteralPath (Join-Path $workspace "$project\$script") -Destination $source
        Copy-Item -LiteralPath (Join-Path $workspace 'Shared\Updates\Stage-ApplicationUpdate.ps1') -Destination $source
        Copy-Item -LiteralPath (Join-Path $workspace 'Shared\Configuration\DeploymentDirectory.ps1') -Destination $source
        $programs = Join-Path $fixture 'Start Menu\Programs'
        $shortcutName = if ($application -eq 'Controller') { 'Controller' } else { 'Experience' }
        $shortcutPath = Join-Path $programs ('Saft Technologies\'+$shortcutName+'.lnk')
        $helperText = [IO.File]::ReadAllText((Join-Path $workspace 'Shared\Windows\StartMenuShortcut.ps1'))
        $helperText = $helperText.Replace("[Environment]::GetFolderPath('Programs')", "'"+$programs.Replace("'","''")+"'")
        [IO.File]::WriteAllText((Join-Path $source 'StartMenuShortcut.ps1'), $helperText)
        $command = [IO.Path]::ChangeExtension($script, '.cmd')
        $names = @(($application+'.exe'), ($application+'.dll'), ($application+'.deps.json'), ($application+'.runtimeconfig.json'), 'appsettings.defaults.json', $script, $command, 'Stage-ApplicationUpdate.ps1', 'DeploymentDirectory.ps1', 'StartMenuShortcut.ps1', 'runtimes\win-x64\native\dependency.dll')
        if ($application -eq 'Controller') { $names += 'appsettings.environment.json' }
        foreach ($name in $names) {
            $path = Join-Path $source $name
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
            if (!(Test-Path -LiteralPath $path)) { [IO.File]::WriteAllText($path, 'version-one') }
        }
        [IO.File]::WriteAllText((Join-Path $source ($application+'.runtimeconfig.json')), '{"runtimeOptions":{"tfm":"net9.0"}}')
        [void][IO.Directory]::CreateDirectory((Join-Path $cache 'Media'))
        [IO.File]::WriteAllText((Join-Path $cache 'Media\keep.mp4'), 'keep local media')
        [IO.File]::WriteAllText((Join-Path $cache 'appsettings.json'), 'keep local configuration')
        [IO.File]::WriteAllText((Join-Path $source 'appsettings.TEST.json'), 'keep deployment configuration')
        function Run-Restart([switch]$AutomaticUpdate, [switch]$UseCached) {
            $start = New-Object Diagnostics.ProcessStartInfo
            $start.FileName = $powershell
            $scriptFolder = if ($UseCached) {$cache} else {$source}
            if ($UseCached -and !(Test-Path -LiteralPath (Join-Path $scriptFolder $script))) {$scriptFolder=Join-Path $temporary ('SaftThings\Packages\'+$application)}
            $start.Arguments = '-NoLogo -NoProfile -ExecutionPolicy Bypass -File "' + (Join-Path $scriptFolder $script) + '" -SourceDirectory "' + $source + '"'
            if ($UseCached) {$start.Arguments += ' -UseCached'}
            if ($AutomaticUpdate) { $start.Arguments += ' -AutomaticUpdate' }
            $start.UseShellExecute = $false; $start.CreateNoWindow = $true
            $start.RedirectStandardOutput = $true; $start.RedirectStandardError = $true
            $start.EnvironmentVariables['SaftThings'] = $fixture
            $start.EnvironmentVariables['OneDrive'] = ''
            $start.EnvironmentVariables['TEMP'] = $temporary
            $start.EnvironmentVariables['TMP'] = $temporary
            $start.EnvironmentVariables['LOCALAPPDATA'] = $temporary
            $process = [Diagnostics.Process]::Start($start)
            if (!$process.WaitForExit(20000)) { $process.Kill(); throw 'Restart fixture timed out.' }
            $output = $process.StandardOutput.ReadToEnd() + $process.StandardError.ReadToEnd()
            return [pscustomobject]@{Code=$process.ExitCode; Output=$output}
        }
        function Write-Manifest([switch]$WithBom) {
            $lines = foreach ($name in $names) { (Get-FileHash -LiteralPath (Join-Path $source $name) -Algorithm SHA256).Hash + '|' + $name }
            [IO.File]::WriteAllText((Join-Path $source 'build-manifest.sha256'), ($lines -join "`n"), [Text.UTF8Encoding]::new([bool]$WithBom))
        }
        function Assert-ManifestMatches {
            $expected = (Get-FileHash -LiteralPath (Join-Path $source 'build-manifest.sha256') -Algorithm SHA256).Hash
            foreach ($folder in @($cache, (Join-Path $temporary ('SaftThings\Packages\'+$application)))) {
                if ((Get-FileHash -LiteralPath (Join-Path $folder 'build-manifest.sha256') -Algorithm SHA256).Hash -cne $expected) {
                    throw 'Staging changed the manifest bytes; the update monitor would restart an unchanged build.'
                }
            }
        }
        # Match MSBuild's UTF-8 BOM output; the old staging path lost the BOM.
        Write-Manifest -WithBom
        $first = Run-Restart
        if ($first.Code -ne 0) { throw $first.Output }
        Assert-ManifestMatches
        if (!(Test-Path -LiteralPath $shortcutPath -PathType Leaf)) { throw 'Manual restart did not create a Start Menu shortcut.' }
        Remove-Item -LiteralPath $shortcutPath -Force
        $firstId = [int][IO.File]::ReadAllText((Join-Path $cache 'started.txt'))
        [IO.File]::WriteAllText((Join-Path $source ($application+'.dll')), 'version-two')
        [IO.File]::WriteAllText((Join-Path $source 'runtimes\win-x64\native\dependency.dll'), 'version-two')
        Write-Manifest
        [IO.File]::WriteAllText((Join-Path $source 'runtimes\win-x64\native\dependency.dll'), 'incomplete sync')
        $incomplete = Run-Restart -AutomaticUpdate
        if ($incomplete.Code -eq 0 -or !(Get-Process -Id $firstId -ErrorAction SilentlyContinue)) { throw 'Partial sync stopped the existing app.' }
        if ([IO.File]::ReadAllText((Join-Path $cache ($application+'.dll'))) -ne 'version-one') { throw 'Partial sync modified the runtime.' }
        [IO.File]::WriteAllText((Join-Path $source 'runtimes\win-x64\native\dependency.dll'), 'version-two')
        $complete = Run-Restart -AutomaticUpdate
        if ($complete.Code -ne 0) { throw $complete.Output }
        Assert-ManifestMatches
        $shell = New-Object -ComObject WScript.Shell
        $shortcut = $shell.CreateShortcut($shortcutPath)
        try {
            if ($shortcut.Arguments -cne ('/d /s /c ""'+(Join-Path $source $command)+'""') -or
                $shortcut.WorkingDirectory -ine $source) { throw 'Automatic restart shortcut points to a temporary stage instead of the original source.' }
        } finally {
            [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($shortcut)
            [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell)
        }
        $secondId = [int][IO.File]::ReadAllText((Join-Path $cache 'started.txt'))
        if ($secondId -eq $firstId -or (Get-Process -Id $firstId -ErrorAction SilentlyContinue)) { throw 'Old executable was not restarted.' }
        foreach ($name in @(($application+'.dll'), 'runtimes\win-x64\native\dependency.dll')) {
            if ([IO.File]::ReadAllText((Join-Path $cache $name)) -ne 'version-two') { throw 'Latest package was not installed.' }
        }
        if ([IO.File]::ReadAllText((Join-Path $cache 'Media\keep.mp4')) -ne 'keep local media' -or
            [IO.File]::ReadAllText((Join-Path $cache 'appsettings.json')) -ne 'keep local configuration' -or
            (Test-Path -LiteralPath (Join-Path $cache 'appsettings.TEST.json'))) { throw 'Update copied or changed user media/configuration.' }
        if (@(Get-ChildItem -LiteralPath $temporary -Directory -Filter 'HomeTechnologies-Update-*').Count) { throw 'Temporary update stage was not removed.' }
        $offline=$source+'.disconnected'
        foreach ($path in @($source,$offline)) {if (![IO.Path]::GetFullPath($path).StartsWith([IO.Path]::GetFullPath($fixture)+'\',[StringComparison]::OrdinalIgnoreCase)) {throw 'Offline simulation escaped the fixture.'}}
        Move-Item -LiteralPath $source -Destination $offline
        $cached=Run-Restart -UseCached
        if ($cached.Code -ne 0) {throw $cached.Output}
        $cachedId=[int][IO.File]::ReadAllText((Join-Path $cache 'started.txt'))
        if ($cachedId -eq $secondId -or !(Get-Process -Id $cachedId -ErrorAction SilentlyContinue)) {throw 'Offline cached restart did not relaunch the verified executable.'}
        [IO.File]::WriteAllText((Join-Path $cache ($application+'.dll')),'tampered')
        $corrupt=Run-Restart -UseCached
        if ($corrupt.Code -eq 0 -or !(Get-Process -Id $cachedId -ErrorAction SilentlyContinue)) {throw 'Corrupt cache was launched or stopped the running instance.'}
        $runningCache=Get-Process -Id $cachedId
        $runningCache.Kill()
        [void]$runningCache.WaitForExit(5000)
        $cleared=Join-Path $fixture 'cleared runtime'
        foreach ($path in @($cache,$cleared)) {if (![IO.Path]::GetFullPath($path).StartsWith([IO.Path]::GetFullPath($fixture)+'\',[StringComparison]::OrdinalIgnoreCase)) {throw 'TEMP simulation escaped fixture.'}}
        Move-Item -LiteralPath $cache -Destination $cleared
        $restored=Run-Restart -UseCached
        if ($restored.Code -ne 0 -or [IO.File]::ReadAllText((Join-Path $cache ($application+'.dll'))) -ne 'version-two') {throw ('Offline restore after TEMP cleanup failed: '+$restored.Output)}
        Write-Output "PASS: $application restored missing runtime from the durable verified package while the source was offline."
        Write-Output "PASS: $application offline restart from verified cache and rejection of corrupt cache without stopping a running instance."
        Write-Output "PASS: $application manual restart, rejected partial update before stopping, verified automatic restart, configuration/media retention and staging cleanup (Windows PowerShell 5.1)."
    } finally {
        foreach ($process in @(Get-Process -Name $application -ErrorAction SilentlyContinue)) {
            if ($process.Path -and $process.Path.StartsWith($fixture+'\',[StringComparison]::OrdinalIgnoreCase)) {
                Stop-Process -Id $process.Id -Force
                [void]$process.WaitForExit(5000)
            }
        }
        $resolved = [IO.Path]::GetFullPath($fixture)
        if (!$resolved.StartsWith([IO.Path]::GetFullPath($PSScriptRoot)+'\',[StringComparison]::OrdinalIgnoreCase)) { throw 'Fixture cleanup escaped its workspace folder.' }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
