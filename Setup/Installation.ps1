# One onboarding implementation, compatible with Windows PowerShell 5.1.
if ($PSVersionTable.PSEdition -eq 'Desktop') {
    # Windows PowerShell can inherit incompatible PowerShell 7/custom module paths.
    $saftInboxModules=[IO.Path]::Combine($PSHOME,'Modules')
    # Setup only needs Windows inbox modules. Isolate this process and its restart
    # children from incompatible modules; the user's registered settings are unchanged.
    $env:PSModulePath=$saftInboxModules
    Import-Module -Name ([IO.Path]::Combine($saftInboxModules,'Microsoft.PowerShell.Security','Microsoft.PowerShell.Security.psd1')) -Global -ErrorAction Stop
}
$pathHelper=Join-Path $PSScriptRoot 'DeploymentDirectory.ps1'
if (!(Test-Path -LiteralPath $pathHelper)) {$pathHelper=Join-Path $PSScriptRoot '..\Shared\Configuration\DeploymentDirectory.ps1'}
. $pathHelper
. (Join-Path $PSScriptRoot 'DeploymentPackage.ps1')
. (Join-Path $PSScriptRoot 'ShareMigration.ps1')
function Test-SaftPackages([string]$Root) {
    return (Test-Path -LiteralPath (Join-Path $Root 'Controller\build-manifest.sha256') -PathType Leaf) -and
        (Test-Path -LiteralPath (Join-Path $Root 'Experience\build-manifest.sha256') -PathType Leaf)
}
function Get-SaftInstallationPlan {
    param([string]$Root,[string]$InvocationDirectory)
    $selected=$Root
    if ([string]::IsNullOrWhiteSpace($selected)) {
        if ($InvocationDirectory -match '^\\\\[^\\]+\\[^\\]+') {$selected=$InvocationDirectory}
        elseif ($InvocationDirectory) {
            $state=Join-Path $InvocationDirectory 'installation.json'
            $metadata=Join-Path $InvocationDirectory 'deployment.json'
            if (Test-Path -LiteralPath $state) {$selected=(Get-Content -LiteralPath $state -Raw | ConvertFrom-Json).Root}
            elseif (Test-Path -LiteralPath $metadata) {
                $deployment=Get-Content -LiteralPath $metadata -Raw | ConvertFrom-Json
                $primary=$deployment.PrimaryHost
                if (!$primary) {$primary=$deployment.MediaHost} # Existing prepared deployments.
                if ($primary -notmatch '^[A-Za-z0-9_]+(?:[A-Za-z0-9_.-]*[A-Za-z0-9_])?$') {throw 'Invalid primary hostname in deployment.json.'}
                $selected='\\'+$primary+'\SaftThings'
            }
        }
    }
    if ([string]::IsNullOrWhiteSpace($selected)) {throw 'Run install.cmd from \\<primary>\SaftThings. To prepare a new primary, run Setup-Primary.cmd locally in its deployment folder.'}
    if ($selected -notmatch '^(?:[A-Za-z]:[\\/]|\\\\[^\\/]+[\\/][^\\/]+(?:[\\/]|$))') {throw 'The deployment root must be an absolute local or UNC path.'}
    $selected=[IO.Path]::GetFullPath($selected).TrimEnd('\')
    [pscustomobject]@{Root=$selected;Installer=(Join-Path $selected 'install.cmd');Configuration=(Join-Path (Get-SaftDataRoot) 'Configuration');BackupConfiguration=(Join-Path $selected 'Configuration');Launcher=(Join-Path $env:LOCALAPPDATA 'SaftThings\Launcher')}
}
function Write-SaftJson([string]$Path,$Value) {
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Path))
    $temporary=$Path+'.'+[Guid]::NewGuid().ToString('N')+'.tmp'
    try {
        [IO.File]::WriteAllText($temporary,($Value | ConvertTo-Json -Depth 12), (New-Object Text.UTF8Encoding($false)))
        if ([IO.File]::Exists($Path)) { [IO.File]::Replace($temporary,$Path,$Path+'.bak') } else { [IO.File]::Move($temporary,$Path) }
    } finally { if ([IO.File]::Exists($temporary)) {[IO.File]::Delete($temporary)} }
}
function Get-SaftHash([string]$Path,[string]$Algorithm='SHA256') {
    $stream=[IO.File]::OpenRead($Path); $hash=[Security.Cryptography.HashAlgorithm]::Create($Algorithm)
    try { [BitConverter]::ToString($hash.ComputeHash($stream)).Replace('-','') } finally {$stream.Dispose();$hash.Dispose()}
}
function Initialize-SaftConfiguration([string]$Root,[switch]$MigrateOnly) {
    foreach ($app in @('Controller','Experience')) {
        $package=Join-Path $Root $app
        $sharedFolder=Join-Path $Root ('Configuration\'+$app)
        if ($MigrateOnly) {
            # Only primary preparation migrates package-adjacent host settings.
            # Preserve an existing shared backup and any different legacy copy.
            [void][IO.Directory]::CreateDirectory($sharedFolder)
            foreach ($old in @(Get-ChildItem -LiteralPath $package -Filter 'appsettings.*.json*' -File)) {
                if ($old.Name -match '^appsettings\.(defaults|environment)\.json' -or $old.Name -notmatch '^appsettings\.[^.]+\.json(?:\.bak)?$') {continue}
                $target=Join-Path $sharedFolder $old.Name
                if (Test-Path -LiteralPath $target) {
                    if ((Get-SaftHash $target) -ne (Get-SaftHash $old.FullName)) {
                        Write-Warning ('Retained different configuration copies: '+$old.FullName+' and '+$target)
                        continue
                    }
                } else { Copy-Item -LiteralPath $old.FullName -Destination $target }
                try { Remove-Item -LiteralPath $old.FullName -Force -ErrorAction Stop } catch { Write-Warning ('Retained legacy configuration: '+$old.FullName) }
            }
            continue
        }
        $name='appsettings.'+$env:COMPUTERNAME+'.json'
        $shared=Join-Path $sharedFolder $name
        $local=Join-Path (Get-SaftDataRoot) ('Configuration\'+$app+'\'+$name)
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($local))
        # The installed configuration and its local recovery copy are authoritative.
        if ((Test-Path -LiteralPath $local) -or (Test-Path -LiteralPath ($local+'.bak'))) {continue}

        # A fresh installation may restore its own host's backup without share write access.
        $legacy=Join-Path $package $name
        $json=$null
        foreach ($source in @($shared,($shared+'.bak'),$legacy,($legacy+'.bak'),(Join-Path $package 'appsettings.defaults.json'))) {
            try {
                if (!(Test-Path -LiteralPath $source -PathType Leaf)) {continue}
                $candidate=[IO.File]::ReadAllText($source)
                if (!$candidate.TrimStart().StartsWith('{')) {throw 'Expected a JSON configuration object.'}
                $null=$candidate | ConvertFrom-Json -ErrorAction Stop
                $json=$candidate
                break
            } catch { Write-Warning ('Could not restore configuration from '+$source+': '+$_.Exception.Message) }
        }
        if ($null -eq $json) {throw ('No valid configuration source was found for '+$local)}
        $temporary=$local+'.'+[Guid]::NewGuid().ToString('N')+'.tmp'
        try {
            [IO.File]::WriteAllText($temporary,$json,(New-Object Text.UTF8Encoding($false)))
            if (!(Test-Path -LiteralPath $local) -and !(Test-Path -LiteralPath ($local+'.bak'))) {
                [IO.File]::Move($temporary,$local)
            }
        } finally { if ([IO.File]::Exists($temporary)) {[IO.File]::Delete($temporary)} }
    }
}
function New-SaftLauncherLinks {
    param([string]$Launcher,
        [string]$ProgramsDirectory=[Environment]::GetFolderPath('Programs'),
        [string]$StartupDirectory=[Environment]::GetFolderPath('Startup'),
        [string]$DesktopDirectory=[Environment]::GetFolderPath('Desktop'))
    $shell=New-Object -ComObject WScript.Shell
    try {
        foreach ($directory in @($ProgramsDirectory,$StartupDirectory,$DesktopDirectory)) {
            if ([string]::IsNullOrWhiteSpace($directory)) {throw 'A required current-user shortcut folder is unavailable.'}
            [void][IO.Directory]::CreateDirectory($directory)
        }
        $programs=Join-Path $ProgramsDirectory 'Saft Technologies'
        [void][IO.Directory]::CreateDirectory($programs)
        foreach ($app in @('Controller','Experience')) {
            $name=$app
            $link=$shell.CreateShortcut((Join-Path $programs ($name+'.lnk')))
            $link.TargetPath=Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
            $link.Arguments='-NoLogo -NoProfile -ExecutionPolicy Bypass -File "'+(Join-Path $Launcher 'Launcher.ps1')+'" -Application '+$app
            $link.WorkingDirectory=$Launcher; $link.WindowStyle=7
            $link.IconLocation=(Join-Path $Launcher ($app+'.ico'));$link.Save()
        }
        $startup=Join-Path $StartupDirectory 'Saft Things.lnk'
        if (Test-Path -LiteralPath $startup) {
            $backup=Join-Path $Launcher 'PreviousStartup.lnk'
            if (!(Test-Path -LiteralPath $backup)) {Copy-Item -LiteralPath $startup -Destination $backup}
            Remove-Item -LiteralPath $startup
        }
        $legacy=Join-Path $StartupDirectory 'SaftThings - Controller and Experience.cmd'
        if ((Test-Path -LiteralPath $legacy) -and ([IO.File]::ReadAllText($legacy) -match 'Restart-Controller|Restart-Experience')) {
            $backup=Join-Path $Launcher 'PreviousStartup.cmd'
            if (!(Test-Path -LiteralPath $backup)) {Copy-Item -LiteralPath $legacy -Destination $backup}
            Remove-Item -LiteralPath $legacy
        }
        $audio=$shell.CreateShortcut((Join-Path $DesktopDirectory 'Sound Control Panel.lnk'))
        $audio.TargetPath=Join-Path $env:SystemRoot 'System32\control.exe';$audio.Arguments='mmsys.cpl';$audio.IconLocation=(Join-Path $env:SystemRoot 'System32\mmsys.cpl')+',0';$audio.Save()
    } finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell) }
}
function Copy-SaftSetupFile([string]$Source,[string]$Destination) {
    $pending=$Destination+'.'+[Guid]::NewGuid().ToString('N')+'.tmp'
    try {
        [IO.File]::Copy($Source,$pending)
        if ([IO.File]::Exists($Destination)) {[IO.File]::Replace($pending,$Destination,$Destination+'.bak')}
        else {[IO.File]::Move($pending,$Destination)}
    } finally {if ([IO.File]::Exists($pending)) {[IO.File]::Delete($pending)}}
}
function Update-SaftLocalLauncher([string]$Package) {
    if (Test-SaftPreview) {return}
    $launcher=Join-Path (Get-SaftDataRoot) 'Launcher'
    if (!(Test-Path -LiteralPath (Join-Path $launcher 'installation.json'))) {return}
    $onboarding=Join-Path $Package 'Onboarding'
    foreach ($name in @('Install-SaftThings.ps1','install.cmd')) {Copy-SaftSetupFile (Join-Path $onboarding $name) (Join-Path $launcher $name)}
    foreach ($file in @(Get-ChildItem -LiteralPath (Join-Path $onboarding 'Setup') -File)) {
        Copy-SaftSetupFile $file.FullName (Join-Path $launcher ('Setup\'+$file.Name))
    }
    Copy-SaftSetupFile (Join-Path $onboarding 'Setup\Launcher.ps1') (Join-Path $launcher 'Launcher.ps1')
    foreach ($app in @('Controller','Experience')) {Copy-SaftSetupFile (Join-Path $onboarding 'Setup\Application.ico') (Join-Path $launcher ($app+'.ico'))}
}
function ConvertTo-SaftShareUserName([string]$Server,[string]$UserName) {
    $name=$UserName.Trim()
    if ([string]::IsNullOrWhiteSpace($name)) {throw 'Enter an account permitted on the deployment server.'}
    if ($name.Contains('\')) {return $name}
    if ($name.Contains('@')) {return 'MicrosoftAccount\'+$name}
    return $Server+'\'+$name
}
function Save-SaftShareCredential([string]$Server,[PSCredential]$Credential,[string]$SharePath) {
    if ([string]::IsNullOrWhiteSpace($SharePath)) {$SharePath='\\'+$Server+'\SaftThings'}
    if ($SharePath -notmatch '^\\\\([^\\]+)\\([^\\]+)(?:\\|$)' -or $Matches[1] -ine $Server) {throw 'The share path must belong to the selected deployment server.'}
    $remote='\\'+$Matches[1]+'\'+$Matches[2]
    if (!$Credential) {
        $Credential=$Host.UI.PromptForCredential('Saft Things share access',
            ('Enter an account permitted on '+$Server+'. Use MicrosoftAccount\your-email and your account password (not a PIN), or '+$Server+'\SaftKiosk. Credentials are saved automatically for your Windows user.'),'',$Server)
    }
    if (!$Credential) {throw 'Share credential entry was cancelled.'}
    $user=ConvertTo-SaftShareUserName $Server $Credential.UserName
    $normalized=[PSCredential]::new($user,$Credential.Password)
    $result=Connect-SaftShare $remote $normalized
    if ($result -ne 0) {
        throw ((Get-SaftShareConnectionError $remote $result)+' Saved credentials were not replaced.')
    }
    Set-SaftStoredCredential $Server $normalized
    Write-Host ('Share credentials saved in Windows Credential Manager for '+$Server+'.')
}
function Connect-SaftShare([string]$SharePath,[PSCredential]$Credential) {
    if (!('SaftSetup.ShareConnection' -as [type])) {
        Add-Type @'
using System; using System.Runtime.InteropServices;
namespace SaftSetup { public static class ShareConnection {
[StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)] struct Resource { public uint Scope,Type,DisplayType,Usage; public string LocalName,RemoteName,Comment,Provider; }
[DllImport("mpr.dll", CharSet=CharSet.Unicode, ExactSpelling=true)] static extern int WNetAddConnection2W(ref Resource resource,IntPtr password,string user,uint flags);
public static int Connect(string path,string user,IntPtr password) { var resource=new Resource { Type=1,RemoteName=path }; return WNetAddConnection2W(ref resource,password,user,4); }
} }
'@
    }
    if (!$Credential) {return [SaftSetup.ShareConnection]::Connect($SharePath,[NullString]::Value,[IntPtr]::Zero)}
    # Authenticate without a drive letter or password in a process command line.
    $secret=[Runtime.InteropServices.Marshal]::SecureStringToCoTaskMemUnicode($Credential.Password)
    try {return [SaftSetup.ShareConnection]::Connect($SharePath,$Credential.UserName,$secret)}
    finally {[Runtime.InteropServices.Marshal]::ZeroFreeCoTaskMemUnicode($secret)}
}
function Get-SaftShareConnectionError([string]$SharePath,[int]$Code) {
    $detail=([ComponentModel.Win32Exception]::new($Code)).Message
    $reason=switch ($Code) {
        {$_ -in @(53,64,121,1231,1232)} {'The primary could not be reached. Check its name, network connection and file sharing.';break}
        67 {'The network share was not found. Prepare the primary share first.';break}
        1219 {'Windows already has a connection to this server using another account. Close its open shares and reconnect using one account. Existing connections were not disconnected.';break}
        {$_ -in @(5,86,1244,1326,1330,1331,1385,1909)} {'The account could not access the share. Check its password and share permissions.';break}
        default {'The network share connection failed.'}
    }
    return ($reason+' '+$SharePath+' (Windows error '+$Code+'): '+$detail)
}
function Assert-SaftShareAccess([string]$SharePath) {
    if (Test-Path -LiteralPath $SharePath -PathType Container -ErrorAction SilentlyContinue) {return}
    if ($SharePath -notmatch '^\\\\([^\\]+)\\([^\\]+)(?:\\|$)') {throw 'Expected an absolute network share path.'}
    $server=$Matches[1];$remote='\\'+$server+'\'+$Matches[2]
    $result=Connect-SaftShare $remote
    if ($result -in @(5,86,1244,1326,1330,1331,1385,1909)) {Save-SaftShareCredential -Server $server -SharePath $SharePath}
    elseif ($result -ne 0) {throw (Get-SaftShareConnectionError $remote $result)}
    if (!(Test-Path -LiteralPath $SharePath -PathType Container -ErrorAction SilentlyContinue)) {throw ('Connected to '+$remote+' but cannot read '+$SharePath+'. Check the folder location and NTFS permissions.')}
}
function Set-SaftStoredCredential([string]$Server,[PSCredential]$Credential) {
    # Windows Credential Manager protects the secret; it is never a command-line argument.
    if (!('SaftSetup.Credentials' -as [type])) {
        Add-Type @'
using System; using System.ComponentModel; using System.Runtime.InteropServices;
namespace SaftSetup { public static class Credentials {
[StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)] struct C { public uint Flags,Type; public string TargetName,Comment; public long LastWritten; public uint Size; public IntPtr Secret; public uint Persist,Count; public IntPtr Attributes; public string Alias,User; }
[DllImport("advapi32.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern bool CredWrite(ref C c,uint f);
public static void Save(string server,string user,IntPtr secret,int length) { var c=new C { Type=2,TargetName=server,User=user,Secret=secret,Size=(uint)(length*2),Persist=2 }; if(!CredWrite(ref c,0)) throw new Win32Exception(Marshal.GetLastWin32Error()); }
} }
'@
    }
    $secret=[Runtime.InteropServices.Marshal]::SecureStringToCoTaskMemUnicode($credential.Password)
    try { [SaftSetup.Credentials]::Save($Server,$credential.UserName,$secret,$credential.Password.Length) }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeCoTaskMemUnicode($secret) }
}
function Assert-SaftAdministrator {
    $principal=New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run this preparation action as administrator.' }
}
function ConvertTo-SaftCanonicalPermissions([Security.AccessControl.DirectorySecurity]$Permissions) {
    if ($Permissions.AreAccessRulesCanonical) {return $Permissions}
    $raw=[Security.AccessControl.RawSecurityDescriptor]::new($Permissions.Sddl)
    $ordered=[Security.AccessControl.RawAcl]::new($raw.DiscretionaryAcl.Revision,$raw.DiscretionaryAcl.Count)
    # Keep inherited entries in their existing ancestor order. Explicit denies
    # precede explicit allows; no rights, identities or inheritance flags change.
    $entries=@(for ($index=0;$index -lt $raw.DiscretionaryAcl.Count;$index++) {
        $ace=$raw.DiscretionaryAcl[$index]
        $rank=if (([int]$ace.AceFlags -band [int][Security.AccessControl.AceFlags]::Inherited) -ne 0) {2}
            elseif ($ace -is [Security.AccessControl.QualifiedAce] -and $ace.AceQualifier -eq [Security.AccessControl.AceQualifier]::AccessDenied) {0}
            else {1}
        [pscustomobject]@{Rank=$rank;Index=$index;Ace=$ace}
    })
    foreach ($entry in @($entries | Sort-Object Rank,Index)) {$ordered.InsertAce($ordered.Count,$entry.Ace)}
    $raw.DiscretionaryAcl=$ordered
    $bytes=New-Object byte[] $raw.BinaryLength
    $raw.GetBinaryForm($bytes,0)
    $canonical=New-Object Security.AccessControl.DirectorySecurity
    $canonical.SetSecurityDescriptorBinaryForm($bytes,[Security.AccessControl.AccessControlSections]::Access)
    if (!$canonical.AreAccessRulesCanonical) {throw 'The existing access rules could not be ordered safely; permissions were retained.'}
    return $canonical
}
function Set-SaftDirectoryPermissions([string]$Path,[Security.AccessControl.DirectorySecurity]$Permissions) {
    # Apply the DACL only. Ownership and auditing remain untouched, and a user
    # changing permissions on their own folder does not need SeSecurityPrivilege.
    $Permissions=ConvertTo-SaftCanonicalPermissions $Permissions
    $access=New-Object Security.AccessControl.DirectorySecurity
    $access.SetSecurityDescriptorSddlForm($Permissions.Sddl,[Security.AccessControl.AccessControlSections]::Access)
    if ($PSVersionTable.PSVersion.Major -le 5) {[IO.Directory]::SetAccessControl($Path,$access)}
    else {[IO.FileSystemAclExtensions]::SetAccessControl((New-Object IO.DirectoryInfo($Path)),$access)}
}
function Set-SaftDeploymentPermissions([string]$Root,[Security.Principal.SecurityIdentifier]$KioskSid) {
    $configuration=Join-Path $Root 'Configuration'
    if ((Get-Item -LiteralPath $Root -Force).LinkType -or (Get-Item -LiteralPath $configuration -Force).LinkType) {throw 'Deployment permission targets must not be links or junctions.'}
    # Deny kiosk writes on the entire package tree, including files published later.
    # Configuration gets a protected DACL that preserves other users' existing rights.
    $inherit=[Security.AccessControl.InheritanceFlags]'ContainerInherit,ObjectInherit'
    $none=[Security.AccessControl.PropagationFlags]::None
    $acl=ConvertTo-SaftCanonicalPermissions (Get-Acl -LiteralPath $Root)
    foreach ($rule in @($acl.Access | Where-Object {$_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]) -eq $KioskSid -and !$_.IsInherited})) {$acl.RemoveAccessRuleSpecific($rule)}
    $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($KioskSid,'ReadAndExecute,Synchronize',$inherit,$none,'Allow')))
    $deny=[Security.AccessControl.FileSystemRights]'Write,Delete,DeleteSubdirectoriesAndFiles,ChangePermissions,TakeOwnership'
    $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($KioskSid,$deny,$inherit,$none,'Deny')))
    Set-SaftDirectoryPermissions $Root $acl
    $acl=ConvertTo-SaftCanonicalPermissions (Get-Acl -LiteralPath $configuration)
    $acl.SetAccessRuleProtection($true,$true)
    $acl=ConvertTo-SaftCanonicalPermissions $acl
    foreach ($rule in @($acl.Access | Where-Object {$_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]) -eq $KioskSid -and $_.AccessControlType -eq 'Deny'})) {$acl.RemoveAccessRuleSpecific($rule)}
    $acl.SetAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($KioskSid,'Modify',$inherit,$none,'Allow')))
    Set-SaftDirectoryPermissions $configuration $acl
}
function Get-SaftLocalDeploymentShare([string]$Root) {
    if ($Root -match '^\\\\([^\\]+)\\') {
        if ($Matches[1] -ine [Environment]::MachineName) {return $null}
    }
    $share=Get-SmbShare -Name SaftThings -ErrorAction SilentlyContinue
    if ($share -and $Root.TrimEnd('\') -ieq ('\\'+[Environment]::MachineName+'\SaftThings')) {return $share}
    if ($share -and [IO.Path]::GetFullPath($share.Path).TrimEnd('\') -ieq [IO.Path]::GetFullPath($Root).TrimEnd('\')) {return $share}
    return $null
}
function Test-SaftDeploymentOwnerAccess([string]$Root) {
    $localShare=Get-SaftLocalDeploymentShare $Root
    if (!$localShare) {return $true}
    $Root=$localShare.Path
    try {
        $owner=(Get-Acl -LiteralPath $Root).Owner
        $full=@(Get-SmbShareAccess -Name SaftThings | Where-Object {
            $_.AccountName -ieq $owner -and $_.AccessControlType.ToString() -eq 'Allow' -and $_.AccessRight.ToString() -eq 'Full'
        })
        if (!$full.Count) {return $false}
        $sid=([Security.Principal.NTAccount]::new($owner)).Translate([Security.Principal.SecurityIdentifier])
        foreach ($directory in @($Root,(Join-Path $Root 'Configuration'))) {
            $rules=@((Get-Acl -LiteralPath $directory).Access | Where-Object {
                $_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]) -eq $sid -and !$_.IsInherited -and
                $_.AccessControlType -eq 'Allow' -and
                ($_.FileSystemRights -band [Security.AccessControl.FileSystemRights]::FullControl) -eq [Security.AccessControl.FileSystemRights]::FullControl
            })
            if (!$rules.Count) {return $false}
        }
        return $true
    } catch {return $false}
}
function Set-SaftDeploymentOwnerAccess([string]$Root) {
    # Microsoft-account Windows profiles still have a local account SID. Use the
    # folder's actual owner, rather than granting a second cloud/unknown SID.
    $owner=(Get-Acl -LiteralPath $Root).Owner
    $ownerSid=([Security.Principal.NTAccount]::new($owner)).Translate([Security.Principal.SecurityIdentifier])
    foreach ($directory in @($Root,(Join-Path $Root 'Configuration'))) {
        $acl=ConvertTo-SaftCanonicalPermissions (Get-Acl -LiteralPath $directory)
        $acl.SetAccessRule([Security.AccessControl.FileSystemAccessRule]::new($ownerSid,
            [Security.AccessControl.FileSystemRights]::FullControl,
            [Security.AccessControl.InheritanceFlags]'ContainerInherit,ObjectInherit',
            [Security.AccessControl.PropagationFlags]::None,[Security.AccessControl.AccessControlType]::Allow))
        Set-SaftDirectoryPermissions $directory $acl
    }
    return $owner
}
function Set-SaftDeploymentShare([string]$Root) {
    $Root=[IO.Path]::GetFullPath($Root).TrimEnd('\')
    if ($Root.StartsWith('\\')) {throw 'PrepareShare must run on the computer hosting the local deployment folder.'}
    if ($Root -ieq [IO.Path]::GetPathRoot($Root).TrimEnd('\')) {throw 'The deployment root cannot be an entire drive.'}
    Assert-SaftAdministrator
    if ((Get-Item -LiteralPath $Root -Force).LinkType) {throw 'The deployment root must not be a symbolic link or junction.'}
    if (!(Test-SaftPackages $Root)) {throw 'PrepareShare requires a complete deployment.'}
    $backup=Join-Path $env:LOCALAPPDATA ('SaftThings\DeploymentBackups\Share-'+[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss'))
    [void][IO.Directory]::CreateDirectory($backup)
    (Get-Acl -LiteralPath $Root).Sddl | Set-Content -LiteralPath (Join-Path $backup 'Root.sddl')
    $existing=Get-SmbShare -Name SaftThings -ErrorAction SilentlyContinue
    if ($existing -and $existing.Path -ine $Root) {
        $standard=Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'SaftThings\Deployment'
        if ($Root -ine $standard) {throw 'The existing SaftThings share points elsewhere; it was not changed.'}
        Set-SaftShareLocation -Name SaftThings -Path $Root -PreviousPath $existing.Path
        $existing=Get-SmbShare -Name SaftThings
    }
    if ($existing) {Get-SmbShareAccess -Name SaftThings | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $backup 'Share.json')}
    $user=Get-LocalUser -Name SaftKiosk -ErrorAction SilentlyContinue
    if (!$user) {
        $password=Read-Host 'New SaftKiosk password (save securely for new kiosks)' -AsSecureString
        if ($password.Length -lt 9) {throw 'Use at least 9 characters for the kiosk share password. Special characters are optional.'}
        $confirm=Read-Host 'Confirm SaftKiosk password' -AsSecureString
        $a=[Runtime.InteropServices.Marshal]::SecureStringToBSTR($password);$b=[Runtime.InteropServices.Marshal]::SecureStringToBSTR($confirm)
        try {if ([Runtime.InteropServices.Marshal]::PtrToStringBSTR($a) -cne [Runtime.InteropServices.Marshal]::PtrToStringBSTR($b)) {throw 'Passwords do not match.'}}
        finally {[Runtime.InteropServices.Marshal]::ZeroFreeBSTR($a);[Runtime.InteropServices.Marshal]::ZeroFreeBSTR($b)}
        $user=New-LocalUser -Name SaftKiosk -Password $password -AccountNeverExpires -PasswordNeverExpires -UserMayNotChangePassword -Description 'Saft Things kiosk deployment access'
    }
    $admin=Get-LocalGroup -SID 'S-1-5-32-544'
    if (@(Get-LocalGroupMember -Group $admin | Where-Object {$_.SID -eq $user.SID}).Count) {throw 'SaftKiosk must not be an administrator.'}
    $users=Get-LocalGroup -SID 'S-1-5-32-545'
    if (!@(Get-LocalGroupMember -Group $users | Where-Object {$_.SID -eq $user.SID}).Count) {Add-LocalGroupMember -Group $users -Member $user}
    Initialize-SaftConfiguration $Root -MigrateOnly
    $configuration=Join-Path $Root 'Configuration'
    # Protect only this deployment root; preserve all existing non-kiosk access and ownership.
    # An explicit write deny overrides inherited Users/Everyone write rights for this account.
    (Get-Acl -LiteralPath $configuration).Sddl | Set-Content -LiteralPath (Join-Path $backup 'Configuration.sddl')
    Set-SaftDeploymentPermissions $Root $user.SID
    $owner=Set-SaftDeploymentOwnerAccess $Root
    $account=$env:COMPUTERNAME+'\SaftKiosk'
    Set-Service -Name LanmanServer -StartupType Automatic
    Start-Service -Name LanmanServer
    if (!$existing) {New-SmbShare -Name SaftThings -Path $Root -ChangeAccess $account -FullAccess @($admin.Name,$owner) | Out-Null}
    else {Grant-SmbShareAccess -Name SaftThings -AccountName $account -AccessRight Change -Force | Out-Null}
    # Remote UAC can filter administrator-group membership. The owner's explicit
    # share entry keeps their normal Microsoft-account login fully usable.
    Grant-SmbShareAccess -Name SaftThings -AccountName $owner -AccessRight Full -Force | Out-Null
    $media=Get-SmbShare -Name media -ErrorAction SilentlyContinue
    if ($media) {
        $acl=ConvertTo-SaftCanonicalPermissions (Get-Acl -LiteralPath $media.Path)
        $acl.SetAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($user.SID,'ReadAndExecute','ContainerInherit,ObjectInherit','None','Allow')))
        Set-SaftDirectoryPermissions $media.Path $acl
        Grant-SmbShareAccess -Name media -AccountName $account -AccessRight Read -Force | Out-Null
    }
    $rule=Get-NetFirewallRule -Name 'SaftThings.Deployment.SMB' -ErrorAction SilentlyContinue
    if ($rule) {Set-NetFirewallRule -Name $rule.Name -Direction Inbound -Action Allow -Enabled True -Profile Private,Public -Protocol TCP -LocalPort 445 -RemoteAddress LocalSubnet | Out-Null}
    else {New-NetFirewallRule -Name 'SaftThings.Deployment.SMB' -DisplayName 'Saft Things deployment share' -Direction Inbound -Action Allow -Profile Private,Public -Protocol TCP -LocalPort 445 -RemoteAddress LocalSubnet | Out-Null}
    Write-SaftJson (Join-Path $Root 'deployment.json') @{PrimaryHost=[Environment]::MachineName;MediaHost=[Environment]::MachineName}
    Write-Host ('Share ready: \\'+$env:COMPUTERNAME+'\SaftThings. ACL backup: '+$backup)
}
$script:SaftDesktopRuntimeChannel = '10.0'

function Get-SaftPreparedDesktopRuntime([string]$Root) {
    $folder = Join-Path $Root 'Prerequisites'
    $metadata = Join-Path $folder 'runtime.json'
    $installer = Join-Path $folder 'windowsdesktop-runtime-win-x64.exe'
    if (!(Test-Path -LiteralPath $metadata -PathType Leaf) -or !(Test-Path -LiteralPath $installer -PathType Leaf)) {return}
    try {
        $runtime = Get-Content -LiteralPath $metadata -Raw | ConvertFrom-Json -ErrorAction Stop
        if ($runtime.Version -match ('^' + [regex]::Escape($script:SaftDesktopRuntimeChannel) + '\.\d+$')) {return $runtime}
    } catch {
        Write-Warning "Invalid Desktop Runtime metadata in $folder"
    }
}

function Save-SaftRuntimeInstaller([string]$Root) {
    $ProgressPreference='SilentlyContinue'
    [Net.ServicePointManager]::SecurityProtocol=[Net.SecurityProtocolType]::Tls12
    $metadata=Invoke-RestMethod "https://builds.dotnet.microsoft.com/dotnet/release-metadata/$script:SaftDesktopRuntimeChannel/releases.json" -TimeoutSec 30
    $desktop=$metadata.releases[0].windowsdesktop
    $file=@($desktop.files | Where-Object {$_.rid -eq 'win-x64' -and $_.name -like '*.exe'})[0]
    if (!$file -or $file.url -notmatch '^https://(?:builds\.dotnet\.microsoft\.com|download\.visualstudio\.microsoft\.com)/') {throw 'Official runtime metadata did not provide the expected x64 desktop installer.'}
    $folder=Join-Path $Root 'Prerequisites';[void][IO.Directory]::CreateDirectory($folder)
    $path=Join-Path $folder 'windowsdesktop-runtime-win-x64.exe'
    $temp=$path+'.download'
    try {
        if ((Test-Path -LiteralPath $path) -and (Get-SaftHash $path 'SHA512') -ieq $file.hash) {Copy-Item -LiteralPath $path -Destination $temp}
        else {Invoke-WebRequest -UseBasicParsing -Uri $file.url -OutFile $temp -TimeoutSec 180}
        if ((Get-SaftHash $temp 'SHA512') -ine $file.hash) {throw 'Runtime download checksum mismatch.'}
        $sig=Get-AuthenticodeSignature -LiteralPath $temp
        if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation') {throw 'Runtime installer signature is not valid Microsoft code.'}
        Move-Item -LiteralPath $temp -Destination $path -Force
        Write-SaftJson (Join-Path $folder 'runtime.json') @{Version=$desktop.version;Sha512=$file.hash;Url=$file.url;File='windowsdesktop-runtime-win-x64.exe';MicrosoftSigner=$sig.SignerCertificate.Thumbprint}
    } finally {if (Test-Path -LiteralPath $temp) {Remove-Item -LiteralPath $temp -Force}}
}
function Test-SaftDesktopRuntime {
    $dotnet=Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
    $runtimePattern = '^Microsoft\.WindowsDesktop\.App ' + [regex]::Escape($script:SaftDesktopRuntimeChannel) + '\.'
    return (Test-Path -LiteralPath $dotnet) -and [bool]@(& $dotnet --list-runtimes | Where-Object {$_ -match $runtimePattern}).Count
}
function New-SaftPrimaryContext([string]$Source,[string]$NetworkRoot) {
    . (Join-Path $Source 'Setup\ApplicationIdentity.ps1')
    Repair-SaftExperienceIdentity -Root $NetworkRoot
    . (Join-Path $Source 'Setup\StorageLayout.ps1')
    Repair-SaftStorageLayout
    $launcher=Join-Path ([IO.Path]::GetTempPath()) ('SaftSetup-'+[Guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($launcher)
    foreach ($name in @('Install-SaftThings.ps1','install.cmd')) {Copy-Item -LiteralPath (Join-Path $Source $name) -Destination $launcher -Force}
    Copy-Item -LiteralPath (Join-Path $Source 'Setup') -Destination $launcher -Recurse -Force
    Write-SaftJson (Join-Path $launcher 'setup-user.json') @{Sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value}
    if (!(Test-SaftDesktopRuntime)) {Copy-Item -LiteralPath (Join-Path $Source 'Prerequisites') -Destination $launcher -Recurse -Force}
    return $launcher
}
function Invoke-SaftPrimarySetup([string]$Root,[string]$InvocationDirectory,[switch]$Plan,[string]$Destination) {
    if (!$Root) {$Root=$InvocationDirectory}
    if (!$Root -or $Root -notmatch '^[A-Za-z]:[\\/]') {throw 'Run Setup-Primary.cmd locally in the deployment folder on the intended primary computer.'}
    $Root=[IO.Path]::GetFullPath($Root).TrimEnd('\')
    if ($Root -ieq [IO.Path]::GetPathRoot($Root).TrimEnd('\')) {throw 'The deployment root cannot be an entire drive.'}
    if (!(Test-SaftPackages $Root) -and (Test-SaftPackages (Join-Path $Root 'artifacts\preview'))) {$Root=Join-Path $Root 'artifacts\preview'}
    $networkRoot='\\'+[Environment]::MachineName+'\SaftThings'
    $sourceRoot=$Root
    if (!$Destination) {$Destination=Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'SaftThings\Deployment'}
    if ($Plan) {[pscustomobject]@{Action='PreparePrimary';SourceRoot=$sourceRoot;LocalRoot=$destination;Root=$networkRoot} | ConvertTo-Json;return}
    if (!(Test-SaftPackages $Root)) {throw 'Primary setup requires the complete deployment folder containing Controller and Experience.'}
    if (!(Get-SaftPreparedDesktopRuntime $Root)) {
        $prepared=Get-SmbShare -Name SaftThings -ErrorAction SilentlyContinue
        if ($prepared -and (Get-SaftPreparedDesktopRuntime $prepared.Path)) {
            Copy-Item -LiteralPath (Join-Path $prepared.Path 'Prerequisites') -Destination $Root -Recurse -Force
        } else {Save-SaftRuntimeInstaller $Root}
    }
    if ($sourceRoot -ine $destination) {Publish-SaftDeployment -Source $sourceRoot -Destination $destination}
    foreach ($name in @('Prerequisites','Configuration')) {
        $sources=@()
        $isPreview=(Test-Path -LiteralPath (Join-Path $sourceRoot 'preview-package.json')) -or (Test-Path -LiteralPath (Join-Path $sourceRoot 'build.json'))
        if ($name -ne 'Configuration' -or !$isPreview) {$sources+=Join-Path $sourceRoot $name}
        $existing=Get-SmbShare -Name SaftThings -ErrorAction SilentlyContinue
        if ($existing -and $existing.Path -ine $sourceRoot -and $existing.Path -ine $destination -and $name -eq 'Configuration') {$sources+=Join-Path $existing.Path $name}
        foreach ($from in $sources) {
            if (!(Test-Path -LiteralPath $from) -or $from -ieq (Join-Path $destination $name)) {continue}
            if ($name -eq 'Configuration') {
                Copy-SaftCurrentConfiguration -Source ([IO.Path]::GetDirectoryName($from)) -Destination $destination -Backup (Join-Path (Get-SaftDataRoot) ('DeploymentBackups\PrimaryConfiguration-'+[Guid]::NewGuid().ToString('N')))
                continue
            }
            foreach ($file in @(Get-ChildItem -LiteralPath $from -Recurse -File)) {
                $target=Join-Path $destination ($name+'\'+$file.FullName.Substring($from.Length+1))
                if (!(Test-Path -LiteralPath $target)) {[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target));[IO.File]::Copy($file.FullName,$target,$false)}
            }
        }
    }
    $Root=$destination
    $context=New-SaftPrimaryContext -Source $Root -NetworkRoot $networkRoot
    $result=Join-Path ([IO.Path]::GetTempPath()) ('SaftPrimary-'+[Guid]::NewGuid().ToString('N')+'.txt')
    try {
        $arguments='-NoLogo -NoProfile -ExecutionPolicy Bypass -File "'+(Join-Path $context 'Install-SaftThings.ps1')+'" -Action PrepareShare -Root "'+$Root+'" -UserDataDirectory "'+(Get-SaftDataRoot)+'" -ExperienceRuntimePath "'+(Join-Path (Get-SaftRuntimeDirectory 'Experience') 'Experience.exe')+'" -ResultFile "'+$result+'"'
        $arguments+=' -RequestingProcessId '+$PID+' -RequestingProcessStartTicks '+(Get-Process -Id $PID).StartTime.ToUniversalTime().Ticks
        $process=Start-Process -FilePath (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe') -ArgumentList $arguments -Verb RunAs -Wait -PassThru -WindowStyle Maximized
        if ($process.ExitCode -ne 0 -or !(Test-Path -LiteralPath $result) -or [IO.File]::ReadAllText($result) -cne 'OK') {
            $detail=if (Test-Path -LiteralPath $result) {[IO.File]::ReadAllText($result)} else {'The administrator setup did not complete.'}
            throw ('Primary share preparation failed: '+$detail)
        }
    } finally {
        if ([IO.File]::Exists($result)) {[IO.File]::Delete($result)}
        if ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($context)) -ieq [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') -and [IO.Path]::GetFileName($context) -match '^SaftSetup-[a-f0-9]{32}$') {
            if (Test-Path -LiteralPath $context) {Remove-Item -LiteralPath $context -Recurse -Force}
        }
    }
    # Return to the original Windows user for the same installation clients use.
    Invoke-SaftInstallation -Action Install -Root $networkRoot -InvocationDirectory $Root
}
function Invoke-SaftInstallation {
    param([string]$Action='Install',[string]$Root,[switch]$Plan,[string]$ResultFile,[string]$ExperienceRuntimePath,[string]$UserDataDirectory,[string]$InvocationDirectory)
    if ($Action -in @('Start','Restart')) {
        & (Join-Path $env:LOCALAPPDATA 'SaftThings\Launcher\Launcher.ps1') -Action $Action
        return
    }
    if ($Action -eq 'PreparePrimary') {Invoke-SaftPrimarySetup -Root $Root -InvocationDirectory $InvocationDirectory -Plan:$Plan;return}
    if ($Action -in @('PrepareShare','PreparePrerequisites','MachineSetup')) {
        if (!$Root) {throw 'Specify -Root for preparation actions.'}
        if ($Plan) {[pscustomobject]@{Action=$Action;Root=$Root} | ConvertTo-Json;return}
        if ($Action -eq 'PrepareShare') {
            Set-SaftDeploymentShare $Root
            if ($UserDataDirectory -and $ExperienceRuntimePath) {
                Invoke-SaftInstallation -Action MachineSetup -Root $Root -UserDataDirectory $UserDataDirectory -ExperienceRuntimePath $ExperienceRuntimePath -InvocationDirectory $InvocationDirectory
            }
            if ($ResultFile) {[IO.File]::WriteAllText($ResultFile,'OK')}
            return
        }
        if ($Action -eq 'PreparePrerequisites') {Save-SaftRuntimeInstaller $Root;return}
        Assert-SaftAdministrator
        if (!(Test-SaftDesktopRuntime)) {
            $metadata=Get-SaftPreparedDesktopRuntime $InvocationDirectory
            if (!$metadata) {throw "A verified .NET $script:SaftDesktopRuntimeChannel Desktop Runtime installer is required."}
            $installer=Join-Path $InvocationDirectory 'Prerequisites\windowsdesktop-runtime-win-x64.exe'
            if ((Get-SaftHash $installer 'SHA512') -ine $metadata.Sha512) {throw 'Offline runtime installer checksum mismatch.'}
            # Publication verifies Microsoft's signature online. The trusted source
            # supplies its pinned checksum; offline kiosks must not need certificate
            # downloads or online revocation servers to install these identical bytes.
            if (!$metadata.MicrosoftSigner -or $metadata.Url -notmatch '^https://(?:builds\.dotnet\.microsoft\.com|download\.visualstudio\.microsoft\.com)/') {throw 'The offline runtime metadata has not been verified by the publisher.'}
            $process=Start-Process -FilePath $installer -ArgumentList '/install /quiet /norestart' -Wait -PassThru -WindowStyle Hidden
            if ($process.ExitCode -notin @(0,3010) -or !(Test-SaftDesktopRuntime)) {throw 'Desktop Runtime installation failed.'}
        }
        . (Join-Path $InvocationDirectory 'Setup\NetworkAccess.ps1')
        Set-SaftNetworkAccess 'Controller' (Join-Path ([IO.Path]::GetDirectoryName([IO.Path]::GetDirectoryName($ExperienceRuntimePath))) 'Controller\Controller.exe')
        Set-SaftNetworkAccess 'Experience' $ExperienceRuntimePath # explicit original user's installed program path
        $userSid=(Get-Content -LiteralPath (Join-Path $InvocationDirectory 'setup-user.json') -Raw | ConvertFrom-Json).Sid
        # Snapshot endpoints use TcpListener, so no HTTP.sys URL ACL is needed.
        $media=Join-Path $UserDataDirectory 'Controller\Media'
        [void][IO.Directory]::CreateDirectory($media)
        $share=Get-SmbShare -Name media -ErrorAction SilentlyContinue
        if ($share -and $share.Path -ine $media) {
            $previousMedia=Join-Path ([IO.Path]::GetDirectoryName($UserDataDirectory)) 'Home Technologies\Controller\Media'
            if ($share.Path -ine $previousMedia) {throw 'The existing media share points elsewhere; it was preserved. Resolve its path before installing.'}
            Set-SaftShareLocation -Name media -Path $media -PreviousPath $previousMedia
            $share=Get-SmbShare -Name media
        }
        $owner=(New-Object Security.Principal.SecurityIdentifier($userSid)).Translate([Security.Principal.NTAccount]).Value
        Set-Service -Name LanmanServer -StartupType Automatic
        Start-Service -Name LanmanServer
        if (!$share) {New-SmbShare -Name media -Path $media -ChangeAccess $owner | Out-Null}
        $kiosk=Get-LocalUser -Name SaftKiosk -ErrorAction SilentlyContinue
        if ($kiosk) {
            $acl=ConvertTo-SaftCanonicalPermissions (Get-Acl -LiteralPath $media)
            $acl.SetAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($kiosk.SID,'ReadAndExecute','ContainerInherit,ObjectInherit','None','Allow')))
            Set-SaftDirectoryPermissions $media $acl
            Grant-SmbShareAccess -Name media -AccountName ($env:COMPUTERNAME+'\SaftKiosk') -AccessRight Read -Force | Out-Null
        }
        # The deployment share is explicitly provisioned on the chosen primary. Normal installation
        # repairs only a missing owner grant; clients never publish this share.
        if ((Get-SaftLocalDeploymentShare $Root) -and !(Test-SaftDeploymentOwnerAccess $Root)) {
            $deploymentOwner=Set-SaftDeploymentOwnerAccess (Get-SaftLocalDeploymentShare $Root).Path
            Grant-SmbShareAccess -Name SaftThings -AccountName $deploymentOwner -AccessRight Full -Force | Out-Null
        }
        if ($ResultFile) {[IO.File]::WriteAllText($ResultFile,'OK')}
        return
    }
    $selection=Get-SaftInstallationPlan -Root $Root -InvocationDirectory $InvocationDirectory
    if ($Plan) {$selection | ConvertTo-Json;return}
    $Root=$selection.Root
    $InvocationDirectory=$Root
    if ($Root.StartsWith('\\')) {Assert-SaftShareAccess $Root}
    if (!(Test-SaftPackages $Root)) {throw ('Incomplete deployment at '+$Root+': Controller or Experience build manifest is missing. Finish publishing both packages before installing. Existing local copies were not stopped.')}
    $deploymentMetadata=Join-Path $Root 'deployment.json'
    if (Test-Path -LiteralPath $deploymentMetadata) {
        $server=(Get-Content -LiteralPath $deploymentMetadata -Raw | ConvertFrom-Json).MediaHost
        if ($server -and $server -ine $env:COMPUTERNAME) {Assert-SaftShareAccess ('\\'+$server+'\media')}
    }
    # Check a complete snapshot before changing environment, configuration or machine settings.
    function Get-FileSha256([string]$LiteralPath) {Get-SaftHash $LiteralPath}
    . (Join-Path $InvocationDirectory 'Setup\Stage-ApplicationUpdate.ps1')
    foreach ($app in @('Controller','Experience')) {
        $verified=New-VerifiedApplicationStage -Source (Join-Path $Root $app) -Application $app
        if ([IO.Path]::GetDirectoryName($verified) -ine [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') -or [IO.Path]::GetFileName($verified) -notmatch '^HomeTechnologies-Update-[a-f0-9]{32}$') {throw 'Unexpected package staging folder.'}
        Remove-Item -LiteralPath $verified -Recurse -Force
    }
    . (Join-Path $InvocationDirectory 'Setup\ApplicationIdentity.ps1')
    Repair-SaftExperienceIdentity -Root $Root
    . (Join-Path $InvocationDirectory 'Setup\StorageLayout.ps1')
    Repair-SaftStorageLayout
    # For UNC sources Windows may already have authenticated the script. Do not replace
    # that session's credential. Only prompt if access is actually unavailable.
    [Environment]::SetEnvironmentVariable('SaftThings',$Root,'User');$env:SaftThings=$Root
    $launcher=$selection.Launcher;[void][IO.Directory]::CreateDirectory($launcher)
    foreach ($name in @('Install-SaftThings.ps1','install.cmd')) {Copy-Item -LiteralPath (Join-Path $InvocationDirectory $name) -Destination $launcher -Force}
    Copy-Item -LiteralPath (Join-Path $InvocationDirectory 'Setup') -Destination $launcher -Recurse -Force
    Copy-Item -LiteralPath (Join-Path $InvocationDirectory 'Setup\Launcher.ps1') -Destination (Join-Path $launcher 'Launcher.ps1') -Force
    Write-SaftJson (Join-Path $launcher 'setup-user.json') @{Sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value}
    $prereqs=Join-Path $Root 'Prerequisites'
    if (!(Test-SaftDesktopRuntime)) {
        if (!(Get-SaftPreparedDesktopRuntime $Root)) {throw 'The deployment publisher must run -Action PreparePrerequisites before onboarding this machine offline.'}
        Copy-Item -LiteralPath $prereqs -Destination $launcher -Recurse -Force
    }
    # UAC runs only this local copy, so alternate administrator credentials never need UNC access.
    . (Join-Path $InvocationDirectory 'Setup\NetworkAccess.ps1')
    $controller=Join-Path (Get-SaftRuntimeDirectory 'Controller') 'Controller.exe'
    $experience=Join-Path (Get-SaftRuntimeDirectory 'Experience') 'Experience.exe'
    $mediaShare=Get-SmbShare -Name media -ErrorAction SilentlyContinue
    if (!(Test-SaftDesktopRuntime) -or !(Test-SaftNetworkAccess 'Controller' $controller) -or !(Test-SaftNetworkAccess 'Experience' $experience) -or !$mediaShare -or $mediaShare.Path -ine (Join-Path (Get-SaftDataRoot) 'Controller\Media') -or !(Test-SaftDeploymentOwnerAccess $Root)) {
        $result=Join-Path $launcher ('setup-result-'+[Guid]::NewGuid().ToString('N')+'.txt')
        $adminArguments='-NoLogo -NoProfile -ExecutionPolicy Bypass -File "'+(Join-Path $launcher 'Install-SaftThings.ps1')+'" -Action MachineSetup -Root "'+$Root+'" -UserDataDirectory "'+(Join-Path $env:LOCALAPPDATA 'SaftThings')+'" -ExperienceRuntimePath "'+$experience+'" -ResultFile "'+$result+'"'
        $adminArguments+=' -RequestingProcessId '+$PID+' -RequestingProcessStartTicks '+(Get-Process -Id $PID).StartTime.ToUniversalTime().Ticks
        try {
            $admin=Start-Process -FilePath (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe') -ArgumentList $adminArguments -Verb RunAs -Wait -PassThru
            if ($admin.ExitCode -ne 0 -or !(Test-Path -LiteralPath $result) -or ([IO.File]::ReadAllText($result)).Trim() -ne 'OK') {
                $detail=if (Test-Path -LiteralPath $result) {[IO.File]::ReadAllText($result)} else {'The administrator step was cancelled or did not return a result.'}
                throw ('Administrator preparation failed; no applications were started. '+$detail)
            }
        } finally {if(Test-Path -LiteralPath $result){Remove-Item -LiteralPath $result -Force}}
    }
    Initialize-SaftConfiguration $Root
    Write-SaftJson (Join-Path $launcher 'installation.json') @{Root=$Root;Version=2}
    $ps=Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    foreach ($app in @('Experience','Controller')) {
        $script=Join-Path $Root ($app+'\'+$(if ($app -eq 'Controller') {'Restart-Controller.ps1'} else {'Restart-Experience.ps1'}))
        & $ps -NoLogo -NoProfile -ExecutionPolicy Bypass -File $script -AutomaticUpdate
        if ($LASTEXITCODE -ne 0) {throw ($app+' installation failed; configuration and media were retained.')}
    }
    foreach ($app in @('Controller','Experience')) {Copy-Item -LiteralPath (Join-Path $InvocationDirectory 'Setup\Application.ico') -Destination (Join-Path $launcher ($app+'.ico')) -Force}
    New-SaftLauncherLinks $launcher
    Write-Host ('Saft Things ready. Source: '+$Root+'. Use the Start Menu to start the applications manually. Local copies check this share for updates.')
    Write-Host 'Right-click Controller in the folder opening now to choose Pin to Start and Pin to taskbar (under Show more options if needed).'
    try {
        $controllerShortcut=Join-Path ([Environment]::GetFolderPath('Programs')) 'Saft Technologies\Controller.lnk'
        Start-Process -FilePath (Join-Path $env:SystemRoot 'explorer.exe') -ArgumentList ('/select,"'+$controllerShortcut+'"') | Out-Null
    } catch {
        Write-Warning ('Installation completed. To pin Controller, find it under Start > All apps > Saft Technologies. The shortcut folder could not be opened: '+$_.Exception.Message)
    }
}
