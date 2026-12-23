param([string]$PreviewDirectory)
$ErrorActionPreference = 'Stop'
$workspace = Split-Path -Parent $PSScriptRoot
. (Join-Path $workspace 'Development\ReleaseVerification.ps1')
if (!$PreviewDirectory) {$PreviewDirectory = Join-Path $workspace 'artifacts\preview'}
$fixture = Join-Path ([IO.Path]::GetTempPath()) ('SaftReleaseVerification-' + [Guid]::NewGuid().ToString('N'))
$snapshot = $null

function Assert-Rejected([scriptblock]$Operation, [string]$Message) {
    $rejected = $false
    try { & $Operation | Out-Null } catch { $rejected = $true }
    if (!$rejected) {throw $Message}
}

function Invoke-FixtureGit([string[]]$GitArguments) {
    & git -C $fixture @GitArguments | Out-Null
    if ($LASTEXITCODE -ne 0) {throw 'Unable to prepare release verification Git fixture.'}
}

try {
    [void][IO.Directory]::CreateDirectory($fixture)
    Invoke-FixtureGit @('init','--quiet')
    $sample = Join-Path $fixture 'sample.txt'
    [IO.File]::WriteAllText($sample, 'source content')
    Invoke-FixtureGit @('add','sample.txt')
    Invoke-FixtureGit @('-c','user.name=SaftThings Test','-c','user.email=test@example.invalid','commit','--quiet','-m','Fixture commit','--no-gpg-sign','--no-verify')
    $head = Get-SaftGitCommit $fixture HEAD
    Invoke-FixtureGit @('update-ref','refs/remotes/origin/main',$head)
    if ((Assert-SaftReleaseSource $fixture) -cne $head) {throw 'Clean tracking commit was not accepted.'}
    [IO.File]::WriteAllText($sample, 'uncommitted change')
    Assert-Rejected {Assert-SaftReleaseSource $fixture} 'Dirty tracked source was accepted.'
    [IO.File]::WriteAllText($sample, 'source content')
    $extra = Join-Path $fixture 'untracked.txt'
    [IO.File]::WriteAllText($extra, 'untracked change')
    Assert-Rejected {Assert-SaftReleaseSource $fixture} 'Untracked source was accepted.'
    [IO.File]::Delete($extra)
    [IO.File]::WriteAllText($sample, 'second commit')
    Invoke-FixtureGit @('-c','user.name=SaftThings Test','-c','user.email=test@example.invalid','commit','-a','--quiet','-m','Diverged commit','--no-gpg-sign','--no-verify')
    Assert-Rejected {Assert-SaftReleaseSource $fixture} 'Clean but divergent source was accepted.'
    Write-Host 'PASS: release accepts only clean origin/main source; tracked, untracked, and divergent files are rejected.'

    $commit = Get-SaftGitCommit $workspace HEAD
    if ((Get-SaftAppCommit (Join-Path $PreviewDirectory 'Controller') 'Controller') -cne $commit) {throw 'The Controller preview is not identified as the checked-out commit.'}
    if ((Get-SaftAppCommit (Join-Path $PreviewDirectory 'Experience') 'Experience') -cne $commit) {throw 'The preview does not contain a matching application pair.'}
    $snapshot = New-SaftDeploymentSnapshot $PreviewDirectory
    $fingerprint = Assert-SaftReleasePackage $snapshot $commit
    if ($fingerprint -cne (Get-SaftPackageFingerprint $PreviewDirectory)) {throw 'Release verification did not preserve the tested manifest fingerprint.'}
    $foreign = if ($commit -eq ('0' * 40)) {'1' * 40} else {'0' * 40}
    Assert-Rejected {Assert-SaftReleasePackage $snapshot $foreign} 'A package with the wrong commit identity was accepted.'
    Assert-Rejected {Assert-SaftReleasePackage $snapshot 'abcdef0'} 'An abbreviated release commit was accepted.'
    # Status reports manifest/catalog drift against the locally known remote reference.
    if (!(Write-SaftReleaseStatus $workspace $snapshot)) {throw 'A complete matching release was not called current.'}
    if (Write-SaftReleaseStatus $fixture $snapshot -WarningAction SilentlyContinue) {throw 'A release different from the remote commit was called current.'}
    if (Write-SaftReleaseStatus $workspace (Join-Path $fixture 'missing-deployment') -WarningAction SilentlyContinue) {throw 'A missing deployment was called current.'}
    $catalog = Join-Path $snapshot 'Configuration\Experience\streaming-catalog.json'
    [IO.File]::WriteAllText($catalog, 'changed catalog')
    Assert-Rejected {Assert-SaftReleasePackage $snapshot $commit} 'A stale root catalog was accepted.'
    Write-Host 'PASS: complete commit metadata, exact app manifests, package pairing, and embedded catalog are checked.'
} finally {
    if ($snapshot) {Remove-SaftDeploymentSnapshot $snapshot}
    $resolved = [IO.Path]::GetFullPath($fixture)
    if ([IO.Path]::GetDirectoryName($resolved) -ine [IO.Path]::GetTempPath().TrimEnd('\') -or
        [IO.Path]::GetFileName($resolved) -notmatch '^SaftReleaseVerification-[a-f0-9]{32}$') {throw 'Unsafe release fixture cleanup path.'}
    if (Test-Path -LiteralPath $resolved) {Remove-Item -LiteralPath $resolved -Recurse -Force}
}
