#requires -Version 7.0
param([Parameter(Mandatory)][string]$Directory,[Parameter(Mandatory)][string]$UserName,[switch]$StopOnly,[string]$VmId,[string]$WorkspaceId)
$ErrorActionPreference='Stop'
function Assert-NoReparsePoints([string]$PathToCheck) {
 $walk=[IO.Path]::GetFullPath($PathToCheck)
 while($walk){
  if((Test-Path -LiteralPath $walk) -and ((Get-Item -LiteralPath $walk -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'SHARE_SCOPE'}
  $walk=[IO.Path]::GetDirectoryName($walk)
 }
}
function Stop-GuestDriveAgent([string]$TaskName,[string]$Directory,[string]$RuntimeExe) {
 $task=Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
 if($task -and $task.State -eq 'Running'){$task|Stop-ScheduledTask}
 $legacyExe=Join-Path $Directory 'ClaudomeGuestDrive.exe'
 $targets=@($legacyExe,$RuntimeExe)|Where-Object {-not [string]::IsNullOrWhiteSpace($_)}
 $until=[datetime]::UtcNow.AddSeconds(15)
 while($true){
  $procs=@(Get-CimInstance Win32_Process -Filter "Name='ClaudomeGuestDrive.exe'"|Where-Object { $_.ExecutablePath -in $targets })
  if($procs.Count -eq 0){break}
  if([datetime]::UtcNow -gt $until){throw 'SHARE_GUEST_AGENT_STILL_RUNNING'}
  Start-Sleep -Milliseconds 250
 }
}
$Directory=[IO.Path]::GetFullPath($Directory)
$expected=Join-Path ('C:\Users\'+$UserName+'\AppData\Local\ClaudeEnvironmentSetup') 'shared-drive'
if($Directory -ne $expected){throw 'SHARE_SCOPE'}
Assert-NoReparsePoints $Directory
$identity=Get-Content -LiteralPath 'C:\ProgramData\ClaudeBootstrap\identity.json' -Raw|ConvertFrom-Json
if($StopOnly){
 if($VmId -ne $identity.vmId -or $WorkspaceId -ne $identity.workspaceId -or $WorkspaceId -cnotmatch '^[a-f0-9]{32}$'){throw 'SHARE_VM_IDENTITY'}
 $runtimeExe="C:\ProgramData\ClaudomeSharedDrive\$WorkspaceId\ClaudomeGuestDrive.exe"
 Stop-GuestDriveAgent ('ClaudomeSharedDrive-'+$WorkspaceId) $Directory $runtimeExe
 return
}
$manifest=Get-Content -LiteralPath (Join-Path $Directory 'resources.json') -Raw|ConvertFrom-Json
$exeSha=$null
foreach($item in $manifest){
 if($item.name -notin @('ClaudomeGuestDrive.exe','winfsp-2.1.25156.msi')){throw 'SHARE_RESOURCE'}
 $file=Join-Path $Directory $item.name
 if((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $item.sha256){throw 'SHARE_RESOURCE_HASH'}
 if($item.name -eq 'ClaudomeGuestDrive.exe'){$exeSha=$item.sha256}
}
$grantPath=Join-Path $Directory 'grant.json'
$grant=Get-Content -LiteralPath $grantPath -Raw|ConvertFrom-Json
if($grant.VmId -ne $identity.vmId -or $grant.WorkspaceId -ne $identity.workspaceId -or $grant.WorkspaceId -cnotmatch '^[a-f0-9]{32}$'){throw 'SHARE_VM_IDENTITY'}
$account=Get-LocalUser -Name $UserName
$adminSid=[Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
$systemSid=[Security.Principal.SecurityIdentifier]::new('S-1-5-18')
$sec=[Security.AccessControl.DirectorySecurity]::new();$sec.SetAccessRuleProtection($true,$false)
foreach($sid in @($systemSid,$adminSid)){$sec.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))}
$sec.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($account.SID,'ReadAndExecute','ContainerInherit,ObjectInherit','None','Allow'))
Set-Acl -LiteralPath $Directory -AclObject $sec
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
$runtimeBase='C:\ProgramData\ClaudomeSharedDrive'
$runtimeDir=Join-Path $runtimeBase $grant.WorkspaceId
Assert-NoReparsePoints $runtimeDir
New-Item -ItemType Directory -Path $runtimeBase -Force|Out-Null
$baseAcl=[Security.AccessControl.DirectorySecurity]::new();$baseAcl.SetAccessRuleProtection($true,$false)
foreach($sid in @($systemSid,$adminSid)){$baseAcl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))}
Set-Acl -LiteralPath $runtimeBase -AclObject $baseAcl
New-Item -ItemType Directory -Path $runtimeDir -Force|Out-Null
Set-Acl -LiteralPath $runtimeDir -AclObject $baseAcl
Assert-NoReparsePoints $runtimeDir
$taskName='ClaudomeSharedDrive-'+$grant.WorkspaceId
$runtimeExe=Join-Path $runtimeDir 'ClaudomeGuestDrive.exe'
$runtimeGrant=Join-Path $runtimeDir 'grant.json'
Stop-GuestDriveAgent $taskName $Directory $runtimeExe
Copy-Item -LiteralPath (Join-Path $Directory 'ClaudomeGuestDrive.exe') -Destination $runtimeExe -Force
if((Get-FileHash -LiteralPath $runtimeExe -Algorithm SHA256).Hash -ne $exeSha){throw 'SHARE_RESOURCE_HASH'}
Copy-Item -LiteralPath $grantPath -Destination $runtimeGrant -Force
Remove-Item -LiteralPath $grantPath -Force -ErrorAction SilentlyContinue
$statusMirror=Join-Path $Directory 'status.json'
if(Test-Path -LiteralPath $statusMirror){Remove-Item -LiteralPath $statusMirror -Force -ErrorAction SilentlyContinue}
$action=New-ScheduledTaskAction -Execute $runtimeExe -Argument ('"'+$runtimeGrant+'" "'+$statusMirror+'" "'+$account.SID.Value+'"')
$trigger=New-ScheduledTaskTrigger -AtStartup
$principal=New-ScheduledTaskPrincipal -UserId 'NT AUTHORITY\SYSTEM' -LogonType ServiceAccount -RunLevel Highest
$settings=New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 99 -RestartInterval (New-TimeSpan -Minutes 1) -MultipleInstances IgnoreNew -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force|Out-Null
Start-ScheduledTask -TaskName $taskName
Write-Output 'SHARE_PREPARED:请在来宾资源管理器查看 Claudome 共享；重启来宾后会自动重新挂载。'
