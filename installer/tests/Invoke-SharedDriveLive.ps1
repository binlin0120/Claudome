#requires -Version 7.0
param([Parameter(Mandatory)][string]$TestRoot,[switch]$VerifyRevoke,[switch]$VerifyTaskFolder,[switch]$ProductUi)
$ErrorActionPreference='Stop'
$repo=Split-Path (Split-Path $PSScriptRoot)
if($ProductUi -and $VerifyRevoke){throw 'PRODUCT_UI_REVOCATION_REQUIRES_UI'}
$runRoot=if($ProductUi){Join-Path $TestRoot 'product-ui-workspace'}elseif($VerifyTaskFolder){Join-Path $TestRoot 'task-folder-verification'}else{$TestRoot}
Start-Transcript -Path (Join-Path $runRoot 'live-test.log') -Append|Out-Null
$session=$null
try{
 $fixture=Get-Content -LiteralPath (Join-Path $TestRoot 'test-vm.json') -Raw|ConvertFrom-Json
 if($fixture.vmName -ne 'Claudome-052-TestA'){throw 'TEST_SCOPE'}
 $vm=Get-VM -Id $fixture.vmId
 if($vm.Name -ne $fixture.vmName -or -not $vm.Path.StartsWith($TestRoot+'\',[StringComparison]::OrdinalIgnoreCase)){throw 'TEST_SCOPE'}
 if(@(Get-VMNetworkAdapter -VM $vm).Count -ne 0){throw 'TEST_REQUIRES_NO_NIC'}
 $beforeDisk=@(Get-VMHardDiskDrive -VM $vm|ForEach-Object Path)
 if($beforeDisk.Count -ne 1 -or $beforeDisk[0] -ne $fixture.diskPath){throw 'TEST_DISK_SCOPE'}
 $cred=Import-Clixml -LiteralPath (Join-Path $TestRoot 'test-credential.clixml')
 $deadline=[DateTime]::UtcNow.AddMinutes(6)
 while(-not $session -and [DateTime]::UtcNow -lt $deadline){
  try{$session=New-PSSession -VMId $vm.Id -Credential $cred -ConfigurationName 'PowerShell.7' -ErrorAction Stop}
  catch{Start-Sleep -Seconds 5}
 }
 if(-not $session){throw 'TEST_GUEST_NOT_READY'}
 Write-Output 'PowerShell Direct test session ready'
 $guestDir='C:\Users\ClaudeTest\AppData\Local\ClaudeEnvironmentSetup\shared-drive'
 if(-not $ProductUi){
  $grant=Get-Content -LiteralPath (Join-Path $runRoot 'test-grant.json') -Raw|ConvertFrom-Json
  $servicePath='HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Virtualization\GuestCommunicationServices\'+$grant.ServiceId
  $label='ClaudomeSharedDrive '+$vm.Id.ToString('D')
  if(Test-Path -LiteralPath $servicePath){if((Get-ItemPropertyValue -LiteralPath $servicePath -Name ElementName) -ne $label){throw 'SERVICE_SCOPE'}}
  else{New-Item -Path $servicePath -Force|Out-Null;New-ItemProperty -LiteralPath $servicePath -Name ElementName -Value $label -PropertyType String|Out-Null}
  $guestDir='C:\ProgramData\ClaudomeSharedDrive\'+$fixture.workspaceId
  Invoke-Command -Session $session -ScriptBlock {
   param($dir,$legacyDir,$workspace)
   $name='ClaudomeSharedDrive-'+$workspace
   $task=Get-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue
   if($task -and $task.State -eq 'Running'){ $task|Stop-ScheduledTask }
   $legacyExe=Join-Path $legacyDir 'ClaudomeGuestDrive.exe'
   $runtimeExe=Join-Path $dir 'ClaudomeGuestDrive.exe'
   $deadline=[datetime]::UtcNow.AddSeconds(15)
   while(Get-CimInstance Win32_Process -Filter "Name='ClaudomeGuestDrive.exe'"|Where-Object { $_.ExecutablePath -in @($legacyExe,$runtimeExe) }){
    if([datetime]::UtcNow -gt $deadline){throw 'TEST_GUEST_AGENT_STILL_RUNNING'}
    Start-Sleep -Milliseconds 250
   }
   $adminSid=[Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
   $systemSid=[Security.Principal.SecurityIdentifier]::new('S-1-5-18')
   foreach($target in @('C:\ProgramData\ClaudomeSharedDrive',$dir)){
    New-Item -ItemType Directory -Path $target -Force|Out-Null
    $acl=[Security.AccessControl.DirectorySecurity]::new();$acl.SetOwner($adminSid);$acl.SetAccessRuleProtection($true,$false)
    foreach($sid in @($systemSid,$adminSid)){$acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))}
    Set-Acl -LiteralPath $target -AclObject $acl
   }
   $status=Join-Path $dir 'status.json';if(Test-Path -LiteralPath $status){Remove-Item -LiteralPath $status -Force}
  } -ArgumentList $guestDir,'C:\Users\ClaudeTest\AppData\Local\ClaudeEnvironmentSetup\shared-drive',$fixture.workspaceId
  $files=@(
   @{source=(Join-Path $repo 'installer\artifacts\shared-drive\guest\ClaudomeGuestDrive.exe');name='ClaudomeGuestDrive.exe'},
   @{source=(Join-Path $repo 'installer\artifacts\shared-drive\winfsp-2.1.25156.msi');name='winfsp-2.1.25156.msi'},
   @{source=(Join-Path $runRoot 'test-grant.json');name='grant.json'},
   @{source=(Join-Path $repo 'installer\ClaudeSetup\Guest\SharedDriveInstall.ps1');name='SharedDriveInstall.ps1'}
  )
  $inventory=@()
  foreach($f in $files){Copy-Item -LiteralPath $f.source -Destination ($guestDir+'\'+$f.name) -ToSession $session
  if($f.name -in @('ClaudomeGuestDrive.exe','winfsp-2.1.25156.msi')){$inventory+=@{name=$f.name;sha256=(Get-FileHash -LiteralPath $f.source).Hash}}}
  $manifest=Join-Path $runRoot 'resources.json';$inventory|ConvertTo-Json|Set-Content -LiteralPath $manifest -Encoding utf8
  Copy-Item -LiteralPath $manifest -Destination ($guestDir+'\resources.json') -ToSession $session
  $exeSha=($inventory|Where-Object name -eq 'ClaudomeGuestDrive.exe').sha256
  $msiSha=($inventory|Where-Object name -eq 'winfsp-2.1.25156.msi').sha256
  Invoke-Command -Session $session -ScriptBlock {param($dir,$exeSha,$msiSha)& ($dir+'\SharedDriveInstall.ps1') -Directory $dir -UserName 'ClaudeTest' -ExpectedExeSha256 $exeSha -ExpectedMsiSha256 $msiSha} -ArgumentList $guestDir,$exeSha,$msiSha
 }
 $deadline=[DateTime]::UtcNow.AddMinutes(2);$status=$null
 while([DateTime]::UtcNow -lt $deadline){
  $status=Invoke-Command -Session $session -ScriptBlock {param($dir)if(Test-Path -LiteralPath ($dir+'\status.json')){Get-Content -LiteralPath ($dir+'\status.json') -Raw}} -ArgumentList $guestDir
  if($status -and ($status|ConvertFrom-Json).state -eq 'mounted'){break}
  Start-Sleep -Seconds 3
 }
 if(-not $status -or ($status|ConvertFrom-Json).state -ne 'mounted'){throw 'TEST_MOUNT_FAILED'}
 $drive=($status|ConvertFrom-Json).drive
 $hostReport=if($ProductUi){'product-ui-result.json'}else{'host-ready.json'}
 $hostEvidence=Get-Content -LiteralPath (Join-Path $runRoot $hostReport) -Raw|ConvertFrom-Json
 if($ProductUi -and ($hostEvidence.passed -ne $true -or $hostEvidence.vm -ne $fixture.vmName)){throw 'PRODUCT_UI_AUTHORIZATION_NOT_VERIFIED'}
 $hostFiles=$hostEvidence.files
 $run=[guid]::NewGuid().ToString('N')
 $hostName='host-'+$run+'.txt';$guestName='来宾-'+$run+'.txt';$token='claudome-052-'+$run
 $outside=''
 if($ProductUi -or $VerifyTaskFolder){
  $workspace=if($ProductUi){$runRoot}else{Join-Path $runRoot 'fixture-task'};$expectedShare=Join-Path $workspace 'Claudome 共享'
  if([IO.Path]::GetFullPath($hostFiles) -cne $expectedShare){throw 'TEST_SHARED_TASK_CHILD_SCOPE'}
  $null=New-Item -Path (Join-Path $workspace 'private') -ItemType Directory -Force
  $outside='private\sentinel-'+$run+'.txt'
  [IO.File]::WriteAllText((Join-Path $workspace $outside),$token)
 }
 [IO.File]::WriteAllText((Join-Path $hostFiles $hostName),$token,[Text.UTF8Encoding]::new($false))
 $probe=Invoke-Command -Session $session -ScriptBlock {
  param($dir,$drive,$run,$hostName,$guestName,$token,$outside)
  if($drive -notmatch '^[A-Z]:\\?$' -or $run -cnotmatch '^[a-f0-9]{32}$'){throw 'TEST_SCOPE'}
  $probeDir=Join-Path $dir ('io-test-'+$run);$null=New-Item -Path $probeDir -ItemType Directory
  $taskName='ClaudomeShareTest-'+$run
  @{drive=$drive;hostName=$hostName;guestName=$guestName;token=$token;outside=$outside}|ConvertTo-Json|Set-Content -LiteralPath (Join-Path $probeDir 'input.json') -Encoding utf8
@'
$ErrorActionPreference='Stop'
try {
 $p=Get-Content -LiteralPath (Join-Path $PSScriptRoot 'input.json') -Raw | ConvertFrom-Json
 $path=$p.drive.TrimEnd('\')+'\'
 if([IO.File]::ReadAllText($path+$p.hostName) -ne $p.token){throw 'TEST_HOST_TO_GUEST'}
 $enc=[Text.UTF8Encoding]::new($false)
 [IO.File]::WriteAllText($path+'temporary-'+$p.guestName,$p.token,$enc)
 [IO.File]::Move($path+'temporary-'+$p.guestName,$path+$p.guestName)
 [IO.File]::WriteAllText($path+'remove-'+$p.guestName,$p.token,$enc)
 [IO.File]::Delete($path+'remove-'+$p.guestName)
 $result=@{passed=$true;removed=(-not [IO.File]::Exists($path+'remove-'+$p.guestName));sessionId=(Get-Process -Id $PID).SessionId}
}catch{$result=@{passed=$false;error=$_.Exception.Message}}
$result|ConvertTo-Json|Set-Content -LiteralPath (Join-Path $PSScriptRoot 'result.new') -Encoding utf8
[IO.File]::Move((Join-Path $PSScriptRoot 'result.new'),(Join-Path $PSScriptRoot 'result.json'))
'@ | Set-Content -LiteralPath (Join-Path $probeDir 'probe.ps1') -Encoding utf8
  $action=New-ScheduledTaskAction -Execute 'C:\ProgramData\ClaudeBootstrap\pwsh\pwsh.exe' -Argument ('-NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -File "'+(Join-Path $probeDir 'probe.ps1')+'"')
  $principal=New-ScheduledTaskPrincipal -UserId 'ClaudeTest' -LogonType Interactive -RunLevel Limited
  $settings=New-ScheduledTaskSettingsSet -ExecutionTimeLimit (New-TimeSpan -Seconds 45)
  try{
   $null=Register-ScheduledTask -TaskName $taskName -Action $action -Principal $principal -Settings $settings
   Start-ScheduledTask -TaskName $taskName
   $deadline=[datetime]::UtcNow.AddSeconds(45);$resultPath=Join-Path $probeDir 'result.json'
   while(-not(Test-Path -LiteralPath $resultPath) -and [datetime]::UtcNow -lt $deadline){Start-Sleep -Milliseconds 500}
   if(-not(Test-Path -LiteralPath $resultPath)){throw 'TEST_INTERACTIVE_TIMEOUT'}
   Get-Content -LiteralPath $resultPath -Raw|ConvertFrom-Json
  }finally{Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue}
 } -ArgumentList $guestDir,$drive,$run,$hostName,$guestName,$token,$outside
 if(-not $probe.passed){throw ('INTERACTIVE_IO: '+$probe.error)}
 if([IO.File]::ReadAllText((Join-Path $hostFiles $guestName)) -ne $token){throw 'TEST_GUEST_TO_HOST'}
 if(-not $probe.removed -or (Test-Path -LiteralPath (Join-Path $hostFiles ('remove-'+$guestName)))){throw 'TEST_DELETE'}
 $revoked=$false
 if($VerifyRevoke){
  $pending=Invoke-Command -Session $session -ScriptBlock {
   param($dir,$drive,$run,$hostName)
   $probeDir=Join-Path $dir ('io-test-'+$run)
   $target=$drive.TrimEnd('\')+'\'+$hostName
   $exec='C:\ProgramData\ClaudeBootstrap\pwsh\pwsh.exe';$taskName='ClaudomeShareRevokeTest-'+$run
   $source=Join-Path $probeDir 'revoke.ps1'
@'
param([string]$Target)
$ErrorActionPreference='Stop'
$file=$null
try {
 $file=[IO.FileStream]::new($Target,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::ReadWrite,1,[IO.FileOptions]::RandomAccess)
 Set-Content -LiteralPath (Join-Path $PSScriptRoot 'opened.txt') -Value 'opened'
 $deadline=[datetime]::UtcNow.AddSeconds(35)
 while(-not(Test-Path -LiteralPath (Join-Path $PSScriptRoot 'revoked.txt')) -and [datetime]::UtcNow -lt $deadline){Start-Sleep -Milliseconds 250}
 if(-not(Test-Path -LiteralPath (Join-Path $PSScriptRoot 'revoked.txt'))){throw 'TEST_REVOCATION_TIMEOUT'}
 $denied=$false
 try { $null=$file.ReadByte() } catch [IO.IOException] { $denied=$true } catch [UnauthorizedAccessException] { $denied=$true }
 $report=@{heldHandleDenied=$denied;reopenDenied=(-not [IO.File]::Exists($Target))}
} catch { $report=@{error=$_.Exception.Message} }
finally{if($file){$file.Dispose()}}
$report|ConvertTo-Json|Set-Content -LiteralPath (Join-Path $PSScriptRoot 'revoke.new') -Encoding utf8
[IO.File]::Move((Join-Path $PSScriptRoot 'revoke.new'),(Join-Path $PSScriptRoot 'revoke.json'))
'@ | Set-Content -LiteralPath $source -Encoding utf8
   $args='-NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -File "'+$source+'" -Target "'+$target+'"'
   $action=New-ScheduledTaskAction -Execute $exec -Argument $args
   $principal=New-ScheduledTaskPrincipal -UserId 'ClaudeTest' -LogonType Interactive -RunLevel Limited
   $settings=New-ScheduledTaskSettingsSet -ExecutionTimeLimit (New-TimeSpan -Seconds 75)
   $null=Register-ScheduledTask -TaskName $taskName -Action $action -Principal $principal -Settings $settings
   Start-ScheduledTask -TaskName $taskName
   @{probeDir=$probeDir;name=$taskName}
  } -ArgumentList $guestDir,$drive,$run,$hostName
  try{
   $opened=Invoke-Command -Session $session -ScriptBlock {param($dir)$until=[datetime]::UtcNow.AddSeconds(20);while([datetime]::UtcNow -lt $until){if(Test-Path -LiteralPath (Join-Path $dir 'opened.txt')){return $true};if(Test-Path -LiteralPath (Join-Path $dir 'revoke.json')){break};Start-Sleep -Milliseconds 250};return $false} -ArgumentList $pending.probeDir
   if(-not $opened){throw 'TEST_HOLD_FILE_NOT_READY'}
   $control=Join-Path $runRoot 'host-control.json';$done=Join-Path $runRoot 'host-control-done.json';$requestUtc=[datetime]::UtcNow
   if(Test-Path -LiteralPath $control){throw 'TEST_HOST_CONTROL_BUSY'}
   [IO.File]::WriteAllText($control+'.new',(@{action='revoke';vmId=$fixture.vmId}|ConvertTo-Json -Compress));[IO.File]::Move($control+'.new',$control)
   $until=[datetime]::UtcNow.AddSeconds(12);$acknowledged=$false
   while([datetime]::UtcNow -lt $until){
    if((Test-Path -LiteralPath $done) -and (Get-Item -LiteralPath $done).LastWriteTimeUtc -ge $requestUtc){$ack=Get-Content -LiteralPath $done -Raw|ConvertFrom-Json;if($ack.action -eq 'revoke' -and $ack.vmId -eq $fixture.vmId){$acknowledged=$true;break}}
    Start-Sleep -Milliseconds 250
   }
   if(-not $acknowledged){throw 'TEST_REVOKE_ACK'}
   $revoke=Invoke-Command -Session $session -ScriptBlock {
    param($dir)
    Set-Content -LiteralPath (Join-Path $dir 'revoked.txt') -Value 'revoked'
    $until=[datetime]::UtcNow.AddSeconds(20);$result=Join-Path $dir 'revoke.json'
    while(-not(Test-Path -LiteralPath $result) -and [datetime]::UtcNow -lt $until){Start-Sleep -Milliseconds 250}
    if(-not(Test-Path -LiteralPath $result)){throw 'TEST_REVOKE_RESULT_MISSING'}
    Get-Content -LiteralPath $result -Raw|ConvertFrom-Json
   } -ArgumentList $pending.probeDir
   if(-not $revoke.heldHandleDenied -or -not $revoke.reopenDenied){throw ('TEST_REVOCATION_IO: '+($revoke|ConvertTo-Json -Compress))}
   $revoked=$true
  }finally{Invoke-Command -Session $session -ScriptBlock {param($name)Unregister-ScheduledTask -TaskName $name -Confirm:$false -ErrorAction SilentlyContinue} -ArgumentList $pending.name}
 }
 if(($ProductUi -or $VerifyTaskFolder) -and [IO.File]::ReadAllText((Join-Path $workspace $outside)) -ne $token){throw 'TEST_OUTSIDE_CONTENT_CHANGED'}
 $afterDisk=@(Get-VMHardDiskDrive -VM $vm|ForEach-Object Path)
 if($afterDisk.Count -ne 1 -or $afterDisk[0] -ne $beforeDisk[0]){throw 'TEST_DISK_CHANGED'}
 $result=@{sameVhd=$true;mounted=$true;hostSharedDirectory=$hostFiles;taskChildVerified=[bool]($ProductUi -or $VerifyTaskFolder);outsideNotExposed=[bool]($ProductUi -or $VerifyTaskFolder);productUi=[bool]$ProductUi;hostFile=$hostName;guestFile=$guestName;revocationVerified=$revoked;rename=$true;delete=$true;interactiveSessionId=$probe.sessionId;drive=$drive;hostToGuest=$true;guestToHost=$true;nics=@(Get-VMNetworkAdapter -VM $vm).Count;vmName=$vm.Name;timeUtc=[DateTime]::UtcNow}
 $result|ConvertTo-Json|Set-Content -LiteralPath (Join-Path $runRoot 'shared-drive-live-result.json') -Encoding utf8
 Write-Output 'Bidirectional real drive I/O succeeded without virtual network adapters'
}catch{
 @{failed=$true;error=$_.Exception.Message;timeUtc=[DateTime]::UtcNow}|ConvertTo-Json|Set-Content -LiteralPath (Join-Path $runRoot 'shared-drive-live-error.json') -Encoding utf8
 Write-Error $_;exit 1
}finally{if($session){Remove-PSSession $session};Stop-Transcript|Out-Null}
