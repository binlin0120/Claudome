#requires -Version 7.0
param([Parameter(Mandatory)][string]$Directory,[Parameter(Mandatory)][string]$UserName,[switch]$StopOnly,[string]$VmId,[string]$WorkspaceId)
$ErrorActionPreference='Stop'
$Directory=[IO.Path]::GetFullPath($Directory)
$expected=Join-Path ('C:\Users\'+$UserName+'\AppData\Local\ClaudeEnvironmentSetup') 'shared-drive'
if($Directory -ne $expected){throw 'SHARE_SCOPE'}
$walk=$Directory
while($walk){if((Get-Item -LiteralPath $walk -Force).Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'SHARE_SCOPE'};$walk=[IO.Path]::GetDirectoryName($walk)}
$identity=Get-Content -LiteralPath 'C:\ProgramData\ClaudeBootstrap\identity.json' -Raw|ConvertFrom-Json
if($StopOnly){
 if($VmId -ne $identity.vmId -or $WorkspaceId -ne $identity.workspaceId -or $WorkspaceId -cnotmatch '^[a-f0-9]{32}$'){throw 'SHARE_VM_IDENTITY'}
 $task=Get-ScheduledTask -TaskName ('ClaudomeSharedDrive-'+$WorkspaceId) -ErrorAction SilentlyContinue
 if($task -and $task.State -eq 'Running'){$task|Stop-ScheduledTask}
 $agent=Join-Path $Directory 'ClaudomeGuestDrive.exe';$until=[datetime]::UtcNow.AddSeconds(15)
 while(Get-CimInstance Win32_Process -Filter "Name='ClaudomeGuestDrive.exe'"|Where-Object ExecutablePath -eq $agent){
  if([datetime]::UtcNow -gt $until){throw 'SHARE_GUEST_AGENT_STILL_RUNNING'}
  Start-Sleep -Milliseconds 250
 }
 return
}
$manifest=Get-Content -LiteralPath (Join-Path $Directory 'resources.json') -Raw|ConvertFrom-Json
foreach($item in $manifest){
 if($item.name -notin @('ClaudomeGuestDrive.exe','winfsp-2.1.25156.msi')){throw 'SHARE_RESOURCE'}
 $file=Join-Path $Directory $item.name
 if((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $item.sha256){throw 'SHARE_RESOURCE_HASH'}
}
$grant=Get-Content -LiteralPath (Join-Path $Directory 'grant.json') -Raw|ConvertFrom-Json
if($grant.VmId -ne $identity.vmId -or $grant.WorkspaceId -ne $identity.workspaceId){throw 'SHARE_VM_IDENTITY'}
$account=Get-LocalUser -Name $UserName
$sec=[Security.AccessControl.DirectorySecurity]::new();$sec.SetAccessRuleProtection($true,$false)
foreach($sid in @($account.SID,[Security.Principal.SecurityIdentifier]::new('S-1-5-18'))){$sec.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))}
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
$taskName='ClaudomeSharedDrive-'+$grant.WorkspaceId
Stop-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
$exe=Join-Path $Directory 'ClaudomeGuestDrive.exe';$config=Join-Path $Directory 'grant.json'
$action=New-ScheduledTaskAction -Execute $exe -Argument ('"'+$config+'"')
$trigger=New-ScheduledTaskTrigger -AtLogOn -User $UserName
$principal=New-ScheduledTaskPrincipal -UserId $UserName -LogonType Interactive -RunLevel Limited
$settings=New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force|Out-Null
Start-ScheduledTask -TaskName $taskName
Write-Output 'SHARE_PREPARED:请在来宾资源管理器查看 Claudome 共享；来宾未登录时会在登录后挂载。'
