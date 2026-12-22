$ErrorActionPreference='Stop'
$workspace=Split-Path -Parent $PSScriptRoot
. (Join-Path $workspace 'Setup\Installation.ps1')
# Compile the actual native connection wrapper without making a connection.
$nativeConnection=(Get-Item Function:\Connect-SaftShare).ScriptBlock.Ast.Find({param($node)
    $node -is [Management.Automation.Language.StringConstantExpressionAst] -and $node.StringConstantType -eq 'SingleQuotedHereString'
},$true).Value
if (!('SaftSetup.ShareConnection' -as [type])) {Add-Type $nativeConnection}
$fixture=Join-Path $env:TEMP ('SaftOnboarding-'+[Guid]::NewGuid().ToString('N'))
$previousLocal=$env:LOCALAPPDATA
$previousComputer=$env:COMPUTERNAME
$previousProfile=$env:SaftThingsProfile
try {
    $env:SaftThingsProfile=$null
    # Exercise the real credential selection/save flow without opening a prompt or
    # changing the test user's Windows Credential Manager.
    $originalCredentialWriter=(Get-Item Function:\Set-SaftStoredCredential).ScriptBlock
    $originalShareConnector=(Get-Item Function:\Connect-SaftShare).ScriptBlock
    try {
        $script:connectionResult=0
        function Connect-SaftShare([string]$SharePath,[PSCredential]$Credential) {
            $script:connectedShare=$SharePath
            $script:connectedUser=$Credential.UserName
            if ($script:connectionResult -eq 0) {$script:shareReadable=$true}
            return $script:connectionResult
        }
        function Set-SaftStoredCredential([string]$Server,[PSCredential]$Credential) {
            $script:savedShareCredential=[pscustomobject]@{Server=$Server;Credential=$Credential}
        }
        $testPassword=ConvertTo-SecureString 'FixtureOnlyNotReal' -AsPlainText -Force
        foreach ($case in @(
            @('MicrosoftAccount\owner@example.test','MicrosoftAccount\owner@example.test'),
            @('owner@example.test','MicrosoftAccount\owner@example.test'),
            @('ALPHA\kindr','ALPHA\kindr'),
            @('SaftKiosk','ALPHA\SaftKiosk'),
            @('ALPHA\SaftKiosk','ALPHA\SaftKiosk'))) {
            Save-SaftShareCredential -Server ALPHA -Credential ([PSCredential]::new($case[0],$testPassword))
            if ($script:savedShareCredential.Server -cne 'ALPHA' -or
                $script:savedShareCredential.Credential.UserName -cne $case[1] -or
                $script:connectedShare -cne '\\ALPHA\SaftThings' -or $script:connectedUser -cne $case[1] -or
                $script:savedShareCredential.Credential.Password -ne $testPassword) {throw 'Share credentials were restricted to kiosk accounts or were not saved.'}
        }
        Save-SaftShareCredential -Server ALPHA -Credential ([PSCredential]::new('ALPHA\kindr',$testPassword)) -SharePath '\\ALPHA\media'
        if ($script:connectedShare -cne '\\ALPHA\media') {throw 'Media authentication connected to the wrong share.'}
        foreach ($code in @(1326,1219)) {
            $script:connectionResult=$code
            $script:savedShareCredential=$null
            $failure=$null
            try {Save-SaftShareCredential -Server ALPHA -Credential ([PSCredential]::new('ALPHA\kindr',$testPassword))} catch {$failure=$_.Exception.Message}
            if (!$failure -or $failure -notlike ('*Windows error '+$code+'*') -or $script:savedShareCredential) {throw 'Authentication failure was hidden or overwrote saved credentials.'}
        }
        $originalCredentialSaver=(Get-Item Function:\Save-SaftShareCredential).ScriptBlock
        try {
            function Test-Path {
                [CmdletBinding()]
                param($LiteralPath,$PathType)
                if ($LiteralPath -eq '\\SHOWHUB\SaftThings') {
                    if (!$script:shareReadable -and $script:sharePermissionDenied) {
                        Write-Error -Message 'Access is denied.' -Category PermissionDenied
                    }
                    return $script:shareReadable
                }
                Microsoft.PowerShell.Management\Test-Path @PSBoundParameters
            }
            $script:sharePermissionDenied=$false
            function Save-SaftShareCredential {param($Server,$SharePath) $script:credentialPrompts++;$script:shareReadable=$true}
            $script:credentialPrompts=0;$script:shareReadable=$true;$script:connectedShare=$null
            Assert-SaftShareAccess '\\SHOWHUB\SaftThings'
            if ($script:connectedShare -or $script:credentialPrompts) {throw 'A working share session caused a redundant connection or prompt.'}
            $script:shareReadable=$false;$script:connectionResult=0
            Assert-SaftShareAccess '\\SHOWHUB\SaftThings'
            if ($script:credentialPrompts -ne 0) {throw 'Reusable Windows credentials caused an interactive prompt.'}
            $script:shareReadable=$false;$script:connectionResult=53
            $offline=$false
            try {Assert-SaftShareAccess '\\SHOWHUB\SaftThings'} catch {$offline=$_.Exception.Message -like '*could not be reached*'}
            if (!$offline -or $script:credentialPrompts) {throw 'An offline primary was reported as a password problem.'}
            $script:sharePermissionDenied=$true
            foreach ($code in @(5,1326)) {
                $script:shareReadable=$false;$script:connectionResult=$code
                $promptsBefore=$script:credentialPrompts
                Assert-SaftShareAccess '\\SHOWHUB\SaftThings'
                if ($script:credentialPrompts -ne ($promptsBefore+1)) {throw 'An access-denied provider error prevented the credential prompt.'}
            }
            $script:shareReadable=$false;$script:connectionResult=1219
            $conflict=$false
            try {Assert-SaftShareAccess '\\SHOWHUB\SaftThings'} catch {$conflict=$_.Exception.Message -like '*another account*'}
            if (!$conflict -or $script:credentialPrompts -ne 2) {throw 'A conflicting Windows session was misreported as a password problem.'}
            # The share can accept a connection while its NTFS ACL still denies access.
            function Connect-SaftShare {param($SharePath,$Credential) return 0}
            $script:shareReadable=$false
            $denied=$false
            try {Assert-SaftShareAccess '\\SHOWHUB\SaftThings'} catch {$denied=$_.Exception.Message -like '*NTFS permissions*'}
            if (!$denied -or $script:credentialPrompts -ne 2) {throw 'A connected but unreadable folder lost its actionable permissions diagnostic.'}
        } finally {
            Set-Item Function:\Save-SaftShareCredential $originalCredentialSaver
            Remove-Item Function:\Test-Path
        }
        $rejected=$false
        try {ConvertTo-SaftShareUserName ALPHA '  '} catch {$rejected=$true}
        if (!$rejected) {throw 'An empty share username was accepted.'}
        Write-Output 'PASS: Microsoft accounts and permitted local accounts use the same saved-credential flow; no real credentials changed.'
    } finally {
        Set-Item Function:\Set-SaftStoredCredential $originalCredentialWriter
        Set-Item Function:\Connect-SaftShare $originalShareConnector
        Remove-Variable savedShareCredential -Scope Script -ErrorAction SilentlyContinue
        Remove-Variable connectionResult,connectedShare,connectedUser,shareReadable,sharePermissionDenied,credentialPrompts -Scope Script -ErrorAction SilentlyContinue
    }
    $root=Join-Path $fixture "share & user's packages"
    foreach ($app in @('Controller','Experience')) {
        $folder=Join-Path $root $app;[void][IO.Directory]::CreateDirectory($folder)
        [IO.File]::WriteAllText((Join-Path $folder 'build-manifest.sha256'),'fixture')
        [IO.File]::WriteAllText((Join-Path $folder 'appsettings.defaults.json'),'{"Default":true}')
    }
    $plan=Get-SaftInstallationPlan -InvocationDirectory '\\SHOWHUB\SaftThings'
    if ($plan.Root -ine '\\SHOWHUB\SaftThings' -or $plan.Installer -ine '\\SHOWHUB\SaftThings\install.cmd') {throw 'Setup did not use the invocation share as its primary.'}
    if ($plan.Configuration -ine (Join-Path (Get-SaftDataRoot) 'Configuration') -or $plan.BackupConfiguration -ine '\\SHOWHUB\SaftThings\Configuration') {throw 'Setup did not distinguish local configuration from shared backup storage.'}
    $another=Get-SaftInstallationPlan -InvocationDirectory '\\OTHERPRIMARY\SaftThings'
    if ($another.Root -ine '\\OTHERPRIMARY\SaftThings') {throw 'Primary selection is tied to one hostname.'}
    if ($plan.PSObject.Properties.Name -contains 'Mode' -or $plan.PSObject.Properties.Name -contains 'KioskStartup') {throw 'Removed account modes remain in the setup plan.'}
    $isolated=Get-SaftInstallationPlan -Root $root
    if ($isolated.Root -ine $root) {throw 'The explicit staging root was not preserved.'}
    $incomplete=Join-Path $fixture 'incomplete deployment'
    [void][IO.Directory]::CreateDirectory($incomplete)
    $incompleteRejected=$false
    try {Invoke-SaftInstallation -Root $incomplete} catch {$incompleteRejected=$_.Exception.Message -like '*Incomplete deployment*Existing local copies were not stopped*'}
    if (!$incompleteRejected) {throw 'An incomplete package was not rejected clearly before installation.'}
    $unprepared=$false
    try {Get-SaftInstallationPlan -InvocationDirectory $root} catch {$unprepared=$_.Exception.Message -like '*Setup-Primary.cmd*'}
    if (!$unprepared) {throw 'An unprepared local folder silently selected a hardcoded primary.'}
    Write-SaftJson (Join-Path $root 'deployment.json') @{PrimaryHost='SHOWHUB';MediaHost='SHOWHUB'}
    if ((Get-SaftInstallationPlan -InvocationDirectory $root).Root -ine '\\SHOWHUB\SaftThings') {throw 'Local prepared-primary metadata was not resolved to its UNC share.'}
    $cachedLauncher=Join-Path $fixture 'cached launcher'
    Write-SaftJson (Join-Path $cachedLauncher 'installation.json') @{Root='\\SHOWHUB\SaftThings'}
    if ((Get-SaftInstallationPlan -InvocationDirectory $cachedLauncher).Root -ine '\\SHOWHUB\SaftThings') {throw 'Cached installer repair lost its primary.'}
    if ((Get-SaftInstallationPlan -Root '\\EXPLICIT\SaftThings' -InvocationDirectory '\\OTHER\SaftThings').Root -ine '\\EXPLICIT\SaftThings') {throw 'Explicit installation source was ignored.'}
    $primaryPlan=Invoke-SaftPrimarySetup -Root $root -Plan | ConvertFrom-Json
    if ($primaryPlan.SourceRoot -ine $root -or $primaryPlan.LocalRoot -notlike '*\SaftThings\Deployment' -or $primaryPlan.Root -ine ('\\'+[Environment]::MachineName+'\SaftThings')) {throw 'Primary preparation plan did not use the standard deployment path and actual machine name.'}
    $remotePrimaryRejected=$false
    try {Invoke-SaftPrimarySetup -Root '\\SHOWHUB\SaftThings' -Plan} catch {$remotePrimaryRejected=$true}
    if (!$remotePrimaryRejected) {throw 'Primary preparation accepted a remote folder.'}

    # Never elevate or create actual shares in the primary-wrapper fixture.
    $originalInstaller=(Get-Item Function:\Invoke-SaftInstallation).ScriptBlock
    $originalRuntimePreparer=(Get-Item Function:\Save-SaftRuntimeInstaller).ScriptBlock
    $originalPublisher=(Get-Item Function:\Publish-SaftDeployment).ScriptBlock
    $originalPrimaryContext=(Get-Item Function:\New-SaftPrimaryContext).ScriptBlock
    $testDeployment=Join-Path $fixture 'published deployment'
    $primaryLocal=$env:LOCALAPPDATA
    $env:LOCALAPPDATA=Join-Path $fixture 'primary user'
    $liveDeployment=Join-Path $fixture 'existing live deployment'
    Write-SaftJson (Join-Path $root 'build.json') @{Profile='Preview'}
    Write-SaftJson (Join-Path $root 'Configuration\Controller\appsettings.TEST.json') @{Scene='preview-only'}
    Write-SaftJson (Join-Path $liveDeployment 'Configuration\Controller\appsettings.TEST.json') @{Scene='production'}
    Write-SaftJson (Join-Path $testDeployment 'Configuration\Controller\appsettings.TEST.json') @{Scene='stale-staged-copy'}
    try {
        function Publish-SaftDeployment {param($Source,$Destination) [void][IO.Directory]::CreateDirectory($Destination)}
        function New-SaftPrimaryContext {param($Source,$NetworkRoot) return $Source}
        function Get-SmbShare {param($Name,$ErrorAction) return [pscustomobject]@{Path=$liveDeployment}}
        $script:primarySetupFails=$false;$script:primaryInstallRoot=$null
        function Save-SaftRuntimeInstaller([string]$Root) {$script:preparedRuntimeRoot=$Root}
        function Start-Process {
            param($FilePath,$ArgumentList,$Verb,[switch]$Wait,[switch]$PassThru,$WindowStyle)
            if ($Verb -ne 'RunAs' -or $ArgumentList -notlike '*-Action PrepareShare*' -or $ArgumentList -notmatch '-ResultFile "([^"]+)"') {throw 'Primary setup did not delegate explicit share preparation.'}
            [IO.File]::WriteAllText($Matches[1],$(if ($script:primarySetupFails) {'fixture share failure'} else {'OK'}))
            [pscustomobject]@{ExitCode=$(if ($script:primarySetupFails) {1} else {0})}
        }
        function Invoke-SaftInstallation {param($Action,$Root,$InvocationDirectory) $script:primaryInstallRoot=$Root;$script:primaryInstallSource=$InvocationDirectory}
        Invoke-SaftPrimarySetup -Root $root -Destination $testDeployment
        if ($script:preparedRuntimeRoot -ine $root -or $script:primaryInstallRoot -ine $primaryPlan.Root -or $script:primaryInstallSource -ine $testDeployment) {throw 'Primary setup did not finish with the shared installer in the original user session.'}
        if ((Get-Content -LiteralPath (Join-Path $testDeployment 'Configuration\Controller\appsettings.TEST.json') -Raw | ConvertFrom-Json).Scene -ne 'production') {throw 'Primary preparation published preview settings or retained a stale staged copy.'}
        $script:primarySetupFails=$true;$script:primaryInstallRoot=$null
        $failed=$false
        try {Invoke-SaftPrimarySetup -Root $root -Destination $testDeployment} catch {$failed=$_.Exception.Message -like '*fixture share failure*'}
        if (!$failed -or $script:primaryInstallRoot) {throw 'Primary setup continued after share preparation failed.'}
    } finally {
        Set-Item Function:\Invoke-SaftInstallation $originalInstaller
        Set-Item Function:\Save-SaftRuntimeInstaller $originalRuntimePreparer
        Set-Item Function:\Publish-SaftDeployment $originalPublisher
        Set-Item Function:\New-SaftPrimaryContext $originalPrimaryContext
        Remove-Item Function:\Get-SmbShare
        Remove-Item Function:\Start-Process
        Remove-Variable primarySetupFails,primaryInstallRoot,primaryInstallSource,preparedRuntimeRoot -Scope Script -ErrorAction SilentlyContinue
        $env:LOCALAPPDATA=$primaryLocal
    }
    foreach ($case in @(@(53,'could not be reached'),@(67,'share was not found'),@(1326,'account could not access'),@(1219,'another account'))) {
        if ((Get-SaftShareConnectionError '\\SHOWHUB\SaftThings' $case[0]) -notlike ('*'+$case[1]+'*')) {throw 'Share errors are not distinguished clearly.'}
    }
    Write-Output 'PASS: arbitrary primary names, explicit primary setup and shared client installation, cached repair, and network/authentication diagnostics (no real elevation or shares changed).'
    $env:LOCALAPPDATA=Join-Path $fixture 'local'
    $env:COMPUTERNAME='ONBOARDTEST'
    $atomic=Join-Path $fixture 'atomic.json'
    Write-SaftJson $atomic @{Value=1}
    Write-SaftJson $atomic @{Value=2}
    if ((Get-Content -LiteralPath $atomic -Raw | ConvertFrom-Json).Value -ne 2 -or (Get-Content -LiteralPath ($atomic+'.bak') -Raw | ConvertFrom-Json).Value -ne 1) {throw 'Atomic replacement did not retain the previous state.'}
    foreach ($app in @('Controller','Experience')) {
        [IO.File]::WriteAllText((Join-Path $root ($app+'\appsettings.ONBOARDTEST.json')),'{"Retain":123}')
        [IO.File]::WriteAllText((Join-Path $root ($app+'\appsettings.ONBOARDTEST.json.bak')),'{"Retain":122}')
    }
    Initialize-SaftConfiguration $root -MigrateOnly
    Initialize-SaftConfiguration $root
    foreach ($app in @('Controller','Experience')) {
        $remote=Join-Path $root ('Configuration\'+$app+'\appsettings.ONBOARDTEST.json')
        $local=Join-Path $env:LOCALAPPDATA ('SaftThings\Configuration\'+$app+'\appsettings.ONBOARDTEST.json')
        if ([IO.File]::ReadAllText($remote) -cne '{"Retain":123}' -or [IO.File]::ReadAllText($local) -cne '{"Retain":123}' -or
            [IO.File]::ReadAllText($remote+'.bak') -cne '{"Retain":122}' -or (Test-Path -LiteralPath ($local+'.sync.json')) -or
            (Test-Path -LiteralPath (Join-Path $root ($app+'\appsettings.ONBOARDTEST.json')))) {throw 'Primary migration lost a backup or created an obsolete sync baseline.'}
        [IO.File]::WriteAllText($local,'{"LocalEdit":true}')
        [IO.File]::WriteAllText($local+'.bak','{"LocalBackup":true}')
        [IO.File]::WriteAllText($local+'.sync.json','{"PreservedLegacy":true}')
        [IO.File]::WriteAllText($remote,'{"DifferentSharedEdit":true}')
    }
    Initialize-SaftConfiguration $root
    foreach ($app in @('Controller','Experience')) {
        $remote=Join-Path $root ('Configuration\'+$app+'\appsettings.ONBOARDTEST.json')
        $local=Join-Path $env:LOCALAPPDATA ('SaftThings\Configuration\'+$app+'\appsettings.ONBOARDTEST.json')
        if ([IO.File]::ReadAllText($local) -cne '{"LocalEdit":true}' -or [IO.File]::ReadAllText($local+'.bak') -cne '{"LocalBackup":true}' -or
            [IO.File]::ReadAllText($remote) -cne '{"DifferentSharedEdit":true}' -or [IO.File]::ReadAllText($local+'.sync.json') -cne '{"PreservedLegacy":true}') {throw 'Setup changed existing local configuration, backups or the share.'}
    }
    $env:COMPUTERNAME='RESTORE'
    foreach ($app in @('Controller','Experience')) {
        $remote=Join-Path $root ('Configuration\'+$app+'\appsettings.RESTORE.json')
        [IO.File]::WriteAllText($remote,'invalid configuration')
        [IO.File]::WriteAllText($remote+'.bak','{"Restored":true}')
    }
    Initialize-SaftConfiguration $root
    foreach ($app in @('Controller','Experience')) {
        $remote=Join-Path $root ('Configuration\'+$app+'\appsettings.RESTORE.json')
        $local=Join-Path (Get-SaftDataRoot) ('Configuration\'+$app+'\appsettings.RESTORE.json')
        if ([IO.File]::ReadAllText($local) -cne '{"Restored":true}' -or [IO.File]::ReadAllText($remote) -cne 'invalid configuration') {throw 'Fresh installation did not recover from a valid shared previous backup without writing the share.'}
        [IO.File]::Move($local,$local+'.bak')
        [IO.File]::WriteAllText($remote,'{"Shared":true}')
    }
    Initialize-SaftConfiguration $root
    foreach ($app in @('Controller','Experience')) {
        $local=Join-Path (Get-SaftDataRoot) ('Configuration\'+$app+'\appsettings.RESTORE.json')
        if ((Test-Path -LiteralPath $local) -or [IO.File]::ReadAllText($local+'.bak') -cne '{"Restored":true}') {throw 'The local recovery copy did not take precedence over a shared backup.'}
    }
    $env:COMPUTERNAME='LEGACY'
    foreach ($app in @('Controller','Experience')) {
        [IO.File]::WriteAllText((Join-Path $root ($app+'\appsettings.LEGACY.json')),'{"Legacy":true}')
    }
    Initialize-SaftConfiguration $root
    foreach ($app in @('Controller','Experience')) {
        $remote=Join-Path $root ('Configuration\'+$app+'\appsettings.LEGACY.json')
        $local=Join-Path (Get-SaftDataRoot) ('Configuration\'+$app+'\appsettings.LEGACY.json')
        if ([IO.File]::ReadAllText($local) -cne '{"Legacy":true}' -or (Test-Path -LiteralPath $remote) -or
            [IO.File]::ReadAllText((Join-Path $root ($app+'\appsettings.LEGACY.json'))) -cne '{"Legacy":true}') {throw 'Client initialization unexpectedly migrated a legacy package file to the share.'}
        [IO.File]::WriteAllText($remote,'{"OtherBackup":true}')
    }
    Initialize-SaftConfiguration $root -MigrateOnly
    foreach ($app in @('Controller','Experience')) {
        if ([IO.File]::ReadAllText((Join-Path $root ('Configuration\'+$app+'\appsettings.LEGACY.json'))) -cne '{"OtherBackup":true}' -or
            [IO.File]::ReadAllText((Join-Path $root ($app+'\appsettings.LEGACY.json'))) -cne '{"Legacy":true}') {throw 'Primary migration lost a conflicting legacy or shared copy.'}
    }
    $env:COMPUTERNAME='FRESH'
    Initialize-SaftConfiguration $root
    foreach ($app in @('Controller','Experience')) {
        $local=Join-Path (Get-SaftDataRoot) ('Configuration\'+$app+'\appsettings.FRESH.json')
        if ([IO.File]::ReadAllText($local) -cne '{"Default":true}' -or (Test-Path -LiteralPath (Join-Path $root ('Configuration\'+$app+'\appsettings.FRESH.json')))) {throw 'A fresh installation requires writing the deployment share.'}
    }
    $env:COMPUTERNAME='ONBOARDTEST'
    $env:SaftThingsProfile='Preview'
    Initialize-SaftConfiguration $root
    foreach ($app in @('Controller','Experience')) {
        $previewLocal=Join-Path (Get-SaftDataRoot) ('Configuration\'+$app+'\appsettings.ONBOARDTEST.json')
        if ([IO.File]::ReadAllText($previewLocal) -cne '{"DifferentSharedEdit":true}') {throw 'Preview configuration was not initialized in its isolated data folder.'}
        [IO.File]::WriteAllText($previewLocal,'{"PreviewOnly":true}')
    }
    $env:SaftThingsProfile=$null
    foreach ($app in @('Controller','Experience')) {
        $local=Join-Path (Get-SaftDataRoot) ('Configuration\'+$app+'\appsettings.ONBOARDTEST.json')
        if ([IO.File]::ReadAllText($local) -cne '{"LocalEdit":true}') {throw 'Preview settings altered the installed local configuration.'}
    }
    Write-Output 'PASS: local settings are authoritative, clients initialize without share writes, shared recovery and legacy migration preserve copies, preview data stays isolated.'
    $launcher=Join-Path $fixture 'launcher';$programs=Join-Path $fixture 'programs';$startup=Join-Path $fixture 'startup';$desktop=Join-Path $fixture 'desktop'
    foreach ($folder in @($launcher,$programs,$startup,$desktop)) {[void][IO.Directory]::CreateDirectory($folder)}
    [IO.File]::WriteAllText((Join-Path $startup 'Saft Things.lnk'),'previous startup entry')
    New-SaftLauncherLinks -Launcher $launcher -ProgramsDirectory $programs -StartupDirectory $startup -DesktopDirectory $desktop
    $shell=New-Object -ComObject WScript.Shell
    try {
        foreach ($name in @('Controller','Experience')) {
            $link=$shell.CreateShortcut((Join-Path $programs ('Saft Technologies\'+$name+'.lnk')))
            if ($link.Arguments -notmatch 'Launcher.ps1' -or $link.WorkingDirectory -ine $launcher -or $link.TargetPath -match '^\\\\') {throw 'Shortcut depends on the network source.'}
        }
    } finally {[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell)}
    if ((Test-Path -LiteralPath (Join-Path $startup 'Saft Things.lnk')) -or !(Test-Path -LiteralPath (Join-Path $launcher 'PreviousStartup.lnk')) -or !(Test-Path -LiteralPath (Join-Path $desktop 'Sound Control Panel.lnk'))) {throw 'Startup cleanup or the audio configuration icon failed.'}
    New-SaftLauncherLinks -Launcher $launcher -ProgramsDirectory $programs -StartupDirectory $startup -DesktopDirectory $desktop
    if (Test-Path -LiteralPath (Join-Path $startup 'Saft Things.lnk')) {throw 'Installation retained an automatic sign-in entry.'}
    # Exercise actual NTFS access using this test user's SID, without creating any
    # account/share or changing permissions outside this isolated owned subtree.
    $permissions=Join-Path $fixture 'permissions'
    $writable=Join-Path $permissions 'Configuration'
    $package=Join-Path $permissions 'Controller'
    [void][IO.Directory]::CreateDirectory($writable);[void][IO.Directory]::CreateDirectory($package)
    $binary=Join-Path $package 'test.exe';[IO.File]::WriteAllText($binary,'retain package')
    $rootAcl=Get-Acl -LiteralPath $permissions;$configAcl=Get-Acl -LiteralPath $writable
    try {
        $testSid=[Security.Principal.WindowsIdentity]::GetCurrent().User
        $noncanonical=New-Object Security.AccessControl.DirectorySecurity
        $noncanonical.SetSecurityDescriptorSddlForm(('D:P(A;OICI;FA;;;'+$testSid.Value+')(D;OICI;WD;;;'+$testSid.Value+')'))
        if ($noncanonical.AreAccessRulesCanonical) {throw 'The ACL regression fixture is not reproducing the reported ordering problem.'}
        $before=[Security.AccessControl.RawSecurityDescriptor]::new($noncanonical.Sddl)
        $repaired=ConvertTo-SaftCanonicalPermissions $noncanonical
        $after=[Security.AccessControl.RawSecurityDescriptor]::new($repaired.Sddl)
        $beforeRules=@($before.DiscretionaryAcl | ForEach-Object {$bytes=New-Object byte[] $_.BinaryLength;$_.GetBinaryForm($bytes,0);[Convert]::ToBase64String($bytes)} | Sort-Object)
        $afterRules=@($after.DiscretionaryAcl | ForEach-Object {$bytes=New-Object byte[] $_.BinaryLength;$_.GetBinaryForm($bytes,0);[Convert]::ToBase64String($bytes)} | Sort-Object)
        if (!$repaired.AreAccessRulesCanonical -or ($beforeRules -join '|') -cne ($afterRules -join '|')) {throw 'ACL ordering changed access rights or lost entries.'}
        Set-SaftDeploymentPermissions $permissions ([Security.Principal.WindowsIdentity]::GetCurrent().User)
        Set-SaftDeploymentPermissions $permissions ([Security.Principal.WindowsIdentity]::GetCurrent().User)
        if (!(Get-Acl -LiteralPath $writable).AreAccessRulesCanonical) {throw 'Repeated setup left configuration permissions in an invalid order.'}
        try {[IO.File]::WriteAllText($binary,'bad');throw 'Kiosk permissions allowed overwriting a package.'}
        catch {if ($_.Exception.Message -notmatch 'denied') {throw}}
        try {[IO.File]::WriteAllText((Join-Path $permissions 'new.exe'),'bad');throw 'Kiosk permissions allowed creating a root package file.'}
        catch {if ($_.Exception.Message -notmatch 'denied') {throw}}
        if ([IO.File]::ReadAllText($binary) -ne 'retain package') {throw 'Package read access was lost.'}
        $settings=Join-Path $writable 'settings.json'
        Write-SaftJson $settings @{Value=1};Write-SaftJson $settings @{Value=2}
        if ((Get-Content -LiteralPath $settings -Raw | ConvertFrom-Json).Value -ne 2) {throw 'Configuration was not writable under kiosk permissions.'}
        $ownerName=Set-SaftDeploymentOwnerAccess $permissions
        if ($ownerName -ine $rootAcl.Owner) {throw 'Deployment owner identity changed.'}
        foreach ($directory in @($permissions,$writable)) {
            $ownerRights=@((Get-Acl -LiteralPath $directory).Access | Where-Object {
                $_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]) -eq $testSid -and
                !$_.IsInherited -and $_.AccessControlType -eq 'Allow' -and
                ($_.FileSystemRights -band [Security.AccessControl.FileSystemRights]::FullControl) -eq [Security.AccessControl.FileSystemRights]::FullControl
            })
            if (!$ownerRights.Count) {throw 'Explicit owner full control is missing.'}
        }
        function Get-SmbShare {param($Name,$ErrorAction) [pscustomobject]@{Name='SaftThings';Path=$permissions}}
        function Get-SmbShareAccess {param($Name) @()}
        if (Test-SaftDeploymentOwnerAccess $permissions) {throw 'Normal installation would miss a missing owner share grant.'}
        function Get-SmbShareAccess {param($Name) [pscustomobject]@{AccountName=$ownerName;AccessControlType='Allow';AccessRight='Full'}}
        if (!(Test-SaftDeploymentOwnerAccess $permissions)) {throw 'A repaired owner grant would repeatedly request elevation.'}
        if (!(Test-SaftDeploymentOwnerAccess '\\OTHERPRIMARY\SaftThings')) {throw 'Client installation tried to repair the remote share.'}
        if (Get-SaftLocalDeploymentShare '\\OTHERPRIMARY\SaftThings') {throw 'A client was classified as the remote deployment host.'}
        if (!(Get-SaftLocalDeploymentShare ('\\'+[Environment]::MachineName+'\SaftThings'))) {throw 'The locally hosted deployment share was not recognized.'}
        try {Set-SaftDeploymentShare '\\OTHERPRIMARY\SaftThings';throw 'A remote share was allowed as a primary preparation target.'}
        catch {if ($_.Exception.Message -notlike 'PrepareShare must run*') {throw}}
    } finally {Set-SaftDirectoryPermissions $permissions $rootAcl;Set-SaftDirectoryPermissions $writable $configAcl}
    'PASS actual NTFS package read-only access, denial of new package writes, and writable/atomically replaceable Configuration (isolated current-user fixture).'
    'PASS canonical UNC source, removal of account modes, configuration/backup migration, cache retention, local shortcuts, audio icon and manual startup and preservation/removal of old sign-in entries.'
} finally {
    $env:LOCALAPPDATA=$previousLocal;$env:COMPUTERNAME=$previousComputer;$env:SaftThingsProfile=$previousProfile
    $resolved=[IO.Path]::GetFullPath($fixture)
    if ([IO.Path]::GetDirectoryName($resolved) -ine [IO.Path]::GetFullPath($env:TEMP).TrimEnd('\') -or [IO.Path]::GetFileName($resolved) -notmatch '^SaftOnboarding-[a-f0-9]{32}$') {throw 'Unsafe fixture cleanup path.'}
    Remove-Item -LiteralPath $resolved -Recurse -Force -ErrorAction SilentlyContinue
}
