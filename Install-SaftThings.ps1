param(
    [ValidateSet('Install','Start','Restart','PreparePrimary','PrepareShare','PreparePrerequisites','MachineSetup')][string]$Action='Install',
    [string]$Root,
    [switch]$Plan,
    [string]$ResultFile,
    [string]$ExperienceRuntimePath,
    [string]$UserDataDirectory,
    [int]$RequestingProcessId,
    [long]$RequestingProcessStartTicks
)
$ErrorActionPreference='Stop'
# Installation always targets the installed profile; preview has its own launcher.
$env:SaftThingsProfile=$null
$env:SAFT_LOCAL_TEST_ADDRESS=$null
try {
    if ($RequestingProcessId) {
        $requester=Get-Process -Id $RequestingProcessId -ErrorAction SilentlyContinue
        if (!$requester -or $requester.StartTime.ToUniversalTime().Ticks -ne $RequestingProcessStartTicks) {throw 'This setup request was cancelled or superseded. Run the installer again.'}
    }
    [void]$PSBoundParameters.Remove('RequestingProcessId')
    [void]$PSBoundParameters.Remove('RequestingProcessStartTicks')
    if (!$Plan) {
        . (Join-Path $PSScriptRoot 'Setup\NativeStorage.ps1')
        Assert-SaftNativeStorageContext
    }
    . (Join-Path $PSScriptRoot 'Setup\Installation.ps1')
    Invoke-SaftInstallation @PSBoundParameters -InvocationDirectory $PSScriptRoot
    exit 0
} catch {
    $detail=$_.Exception.Message+[Environment]::NewLine+$_.InvocationInfo.PositionMessage+[Environment]::NewLine+$_.ScriptStackTrace
    if ($ResultFile) { [IO.File]::WriteAllText($ResultFile, $detail) }
    try {
        $data=if ($UserDataDirectory) {$UserDataDirectory} else {Join-Path $env:LOCALAPPDATA 'SaftThings'}
        $logs=Join-Path $data 'Logs\Setup';[void][IO.Directory]::CreateDirectory($logs)
        [IO.File]::WriteAllText((Join-Path $logs ([DateTime]::UtcNow.ToString('yyyyMMddTHHmmssfff')+'-'+$Action+'.txt')),$detail)
    } catch {}
    Write-Host ('ERROR: '+$detail) -ForegroundColor Red
    exit 1
}
