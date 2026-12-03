#requires -Version 7.0
param(
 [Parameter(Mandatory)][string]$Directory,
 [Parameter(Mandatory)][string]$UserName,
 [switch]$StopOnly,
 [string]$VmId,
 [string]$WorkspaceId,
 [string]$ExpectedExeSha256,
 [string]$ExpectedMsiSha256
)
$ErrorActionPreference='Stop'
function Assert-NoReparsePoints([string]$PathToCheck) {
 $walk=[IO.Path]::GetFullPath($PathToCheck)
 while($walk){
  if((Test-Path -LiteralPath $walk) -and ((Get-Item -LiteralPath $walk -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'SHARE_SCOPE'}
  $walk=[IO.Path]::GetDirectoryName($walk)
 }
}
function Assert-TrustedControlledDirectory([string]$PathToCheck) {
 Assert-NoReparsePoints $PathToCheck
 if(-not(Test-Path -LiteralPath $PathToCheck -PathType Container)){throw 'SHARE_SCOPE'}
 $acl=Get-Acl -LiteralPath $PathToCheck
 $ownerSid=$acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
 if($ownerSid -notin @('S-1-5-18','S-1-5-32-544') -or -not $acl.AreAccessRulesProtected){throw 'SHARE_SCOPE'}
 foreach($rule in $acl.Access){
  $sid=$rule.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value
  if($sid -notin @('S-1-5-18','S-1-5-32-544')){throw 'SHARE_SCOPE'}
 }
 foreach($item in Get-ChildItem -LiteralPath $PathToCheck -Force -ErrorAction SilentlyContinue){
  if($item.Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'SHARE_SCOPE'}
 }
}
function Stop-GuestDriveAgent([string]$TaskName,[string]$LegacyExe,[string]$RuntimeExe) {
 $task=Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
 if($task -and $task.State -eq 'Running'){$task|Stop-ScheduledTask}
 $targets=@($LegacyExe,$RuntimeExe)|Where-Object {-not [string]::IsNullOrWhiteSpace($_)}
 $until=[datetime]::UtcNow.AddSeconds(15)
 while($true){
  $procs=@(Get-CimInstance Win32_Process -Filter "Name='ClaudomeGuestDrive.exe'"|Where-Object { $_.ExecutablePath -in $targets })
  if($procs.Count -eq 0){break}
  if([datetime]::UtcNow -gt $until){throw 'SHARE_GUEST_AGENT_STILL_RUNNING'}
  Start-Sleep -Milliseconds 250
 }
}
function Test-PathSafeNoReparse([string]$PathToCheck) {
 $walk=[IO.Path]::GetFullPath($PathToCheck)
 while($walk){
  if((Test-Path -LiteralPath $walk) -and ((Get-Item -LiteralPath $walk -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)){return $false}
  $walk=[IO.Path]::GetDirectoryName($walk)
 }
 return $true
}
$Directory=[IO.Path]::GetFullPath($Directory)
$identity=Get-Content -LiteralPath 'C:\ProgramData\ClaudeBootstrap\identity.json' -Raw|ConvertFrom-Json
if(([string]$identity.workspaceId) -cnotmatch '^[a-f0-9]{32}$'){throw 'SHARE_VM_IDENTITY'}
$controlledBase=[IO.Path]::GetFullPath('C:\ProgramData\ClaudomeSharedDrive')
$expectedControlled=[IO.Path]::GetFullPath((Join-Path $controlledBase ([string]$identity.workspaceId)))
if($Directory -ne $expectedControlled){throw 'SHARE_SCOPE'}
Assert-TrustedControlledDirectory $controlledBase
Assert-TrustedControlledDirectory $Directory
$userShareDir=[IO.Path]::GetFullPath((Join-Path ('C:\Users\'+$UserName+'\AppData\Local\ClaudeEnvironmentSetup') 'shared-drive'))
$legacyExe=Join-Path $userShareDir 'ClaudomeGuestDrive.exe'
$runtimeExe=Join-Path $Directory 'ClaudomeGuestDrive.exe'
if($StopOnly){
 if($VmId -ne $identity.vmId -or $WorkspaceId -ne $identity.workspaceId -or $WorkspaceId -cnotmatch '^[a-f0-9]{32}$'){throw 'SHARE_VM_IDENTITY'}
 Stop-GuestDriveAgent ('ClaudomeSharedDrive-'+$WorkspaceId) $legacyExe $runtimeExe
 return
}
$manifest=Get-Content -LiteralPath (Join-Path $Directory 'resources.json') -Raw|ConvertFrom-Json
$verifiedHashes=@{}
foreach($item in $manifest){
 if($item.name -notin @('ClaudomeGuestDrive.exe','winfsp-2.1.25156.msi')){throw 'SHARE_RESOURCE'}
 $file=Join-Path $Directory $item.name
 if(-not(Test-Path -LiteralPath $file -PathType Leaf) -or ((Get-Item -LiteralPath $file -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'SHARE_SCOPE'}
 $actualSha=(Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant()
 $declaredSha=([string]$item.sha256).ToLowerInvariant()
 if($actualSha -ne $declaredSha){throw 'SHARE_RESOURCE_HASH'}
 $verifiedHashes[$item.name]=$actualSha
}
if(-not $verifiedHashes['ClaudomeGuestDrive.exe'] -or -not $verifiedHashes['winfsp-2.1.25156.msi']){throw 'SHARE_RESOURCE'}
if($ExpectedExeSha256 -and $verifiedHashes['ClaudomeGuestDrive.exe'] -ne $ExpectedExeSha256.ToLowerInvariant()){throw 'SHARE_RESOURCE_HASH'}
if($ExpectedMsiSha256 -and $verifiedHashes['winfsp-2.1.25156.msi'] -ne $ExpectedMsiSha256.ToLowerInvariant()){throw 'SHARE_RESOURCE_HASH'}
$grantPath=Join-Path $Directory 'grant.json'
if(-not(Test-Path -LiteralPath $grantPath -PathType Leaf) -or ((Get-Item -LiteralPath $grantPath -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -or (Get-Item -LiteralPath $grantPath -Force).Length -gt 8192){throw 'SHARE_SCOPE'}
$grant=Get-Content -LiteralPath $grantPath -Raw|ConvertFrom-Json
if($grant.VmId -ne $identity.vmId -or $grant.WorkspaceId -ne $identity.workspaceId -or $grant.WorkspaceId -cnotmatch '^[a-f0-9]{32}$'){throw 'SHARE_VM_IDENTITY'}
$account=Get-LocalUser -Name $UserName
$adminSid=[Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
$systemSid=[Security.Principal.SecurityIdentifier]::new('S-1-5-18')
$msi=Join-Path $Directory 'winfsp-2.1.25156.msi'
$sig=Get-AuthenticodeSignature -LiteralPath $msi
if($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch 'NAVIMATICS LLC'){throw 'SHARE_DEPENDENCY_SIGNATURE'}
$winfsp=Get-ItemPropertyValue -LiteralPath 'HKLM:\SOFTWARE\WOW6432Node\WinFsp' -Name InstallDir -ErrorAction SilentlyContinue
if(-not $winfsp -or -not(Test-Path -LiteralPath (Join-Path $winfsp 'bin\winfsp-x64.dll'))){
 $psi=[Diagnostics.ProcessStartInfo]::new('msiexec.exe');$psi.UseShellExecute=$false;$psi.CreateNoWindow=$true
 # The pinned MSI's default level installs F.Main/F.User (driver and managed runtime).
 $log=Join-Path $Directory 'winfsp-install.log'
 foreach($a in @('/i',$msi,'/qn','/norestart','INSTALLLEVEL=1','/L*v',$log)){$psi.ArgumentList.Add($a)}
 $process=[Diagnostics.Process]::Start($psi)
 if(-not $process.WaitForExit(120000)){throw 'SHARE_DEPENDENCY_PENDING'}
 if($process.ExitCode -notin @(0,3010)){throw ('SHARE_DEPENDENCY_INSTALL_FAILED: '+$process.ExitCode)}
}
$taskName='ClaudomeSharedDrive-'+$grant.WorkspaceId
Stop-GuestDriveAgent $taskName $legacyExe $runtimeExe
# Clean legacy v0.5.3 artifacts from user profile dir if safe (no reparse points).
$statusMirror=''
if(Test-PathSafeNoReparse $userShareDir){
 New-Item -ItemType Directory -Path $userShareDir -Force|Out-Null
 $userSec=[Security.AccessControl.DirectorySecurity]::new();$userSec.SetOwner($adminSid);$userSec.SetAccessRuleProtection($true,$false)
 foreach($sid in @($systemSid,$adminSid)){$userSec.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))}
 $userSec.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($account.SID,'ReadAndExecute','ContainerInherit,ObjectInherit','None','Allow'))
 Set-Acl -LiteralPath $userShareDir -AclObject $userSec
 foreach($stale in @('ClaudomeGuestDrive.exe','winfsp-2.1.25156.msi','grant.json','resources.json','SharedDriveInstall.ps1','status.json')){
  $stalePath=Join-Path $userShareDir $stale
  if(Test-Path -LiteralPath $stalePath -PathType Leaf){Remove-Item -LiteralPath $stalePath -Force -ErrorAction SilentlyContinue}
 }
 $statusMirror=Join-Path $userShareDir 'status.json'
}
$primaryStatus=Join-Path $Directory 'status.json'
if(Test-Path -LiteralPath $primaryStatus){Remove-Item -LiteralPath $primaryStatus -Force -ErrorAction SilentlyContinue}
# Re-verify controlled directory & final runnable executable hash right before scheduling SYSTEM task.
Assert-TrustedControlledDirectory $Directory
if((Get-FileHash -LiteralPath $runtimeExe -Algorithm SHA256).Hash.ToLowerInvariant() -ne $verifiedHashes['ClaudomeGuestDrive.exe']){throw 'SHARE_RESOURCE_HASH'}
$argList=@('"' + $grantPath + '"')
if($statusMirror){$argList+=('"' + $statusMirror + '"')}else{$argList+='""'}
$argList+=('"' + $account.SID.Value + '"')
$action=New-ScheduledTaskAction -Execute $runtimeExe -Argument ($argList -join ' ')
$trigger=New-ScheduledTaskTrigger -AtStartup
$principal=New-ScheduledTaskPrincipal -UserId 'NT AUTHORITY\SYSTEM' -LogonType ServiceAccount -RunLevel Highest
$settings=New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 99 -RestartInterval (New-TimeSpan -Minutes 1) -MultipleInstances IgnoreNew -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force|Out-Null
Start-ScheduledTask -TaskName $taskName
Write-Output 'SHARE_PREPARED:请在来宾资源管理器查看 Claudome 共享；重启来宾后会自动重新挂载。'
