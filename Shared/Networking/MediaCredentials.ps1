param([Parameter(Mandatory=$true)][string]$Hostname)
$ErrorActionPreference='Stop'
if ($Hostname.Length -gt 253 -or $Hostname -notmatch '^[A-Za-z0-9_]+(?:[A-Za-z0-9_.-]*[A-Za-z0-9_])?$') { throw 'Invalid Controller hostname.' }
# Use Windows' existing authenticated session or saved credential. Onboarding owns
# credential setup; discovery must never overwrite credentials for the same server.
if (!(Test-Path -LiteralPath ('\\'+$Hostname+'\media'))) {
    throw ('Media access unavailable for '+$Hostname+'. Run install.cmd from your primary SaftThings share to configure share credentials; existing credentials were retained.')
}
