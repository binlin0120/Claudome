#requires -Version 7.0
param([Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference='Stop'
$tokens=$null;$errors=$null
$workerPath=Join-Path $PSScriptRoot '..\ClaudeSetup\Guest\HyperVWorker.ps1'
$ast=[Management.Automation.Language.Parser]::ParseFile($workerPath,[ref]$tokens,[ref]$errors)
if($errors.Count){throw 'WORKER_PARSE_FAILED'}
foreach($name in @('Assert-LocalPath','Assert-InstallDiskPath','Assert-InstallDrives','Test-OwnedVmMarker','Test-WindowsDiskCapacity','Confirm-WindowsDisk',
    'Get-DiskExpansionTarget','Test-DiskExpansionGuestReached','Get-DiskExpansionReport','Resolve-DiskExpansionAutoBackupDir','Assert-DiskExpansionAutoBackupSpace','Send-DiskExpansionProgress','New-DiskExpansionBackupCandidatePath','New-DiskExpansionAutoBackup','Ensure-DiskExpansionNativeHelper','Get-DiskExpansionBackupIdentity','Test-DiskExpansionBackupPathBoundary','Test-DiskExpansionBackupReferenced','Test-DiskExpansionBackupCleanupEligible','Assert-DiskExpansionBackup','Assert-ExpansionDiskNotShared','Save-DiskExpansionCheckpoint','Invoke-TaskDiskExpansion','Invoke-TaskDiskExpansionDeleteBackup','Get-WindowsInstallDiagnostics','Get-WindowsInstallProbe')) {
    $definition=$ast.Find({param($a)$a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $name},$true)
    if(-not $definition){throw ('MISSING_PRODUCTION_FUNCTION '+$name)}
    . ([scriptblock]::Create($definition.Extent.Text))
}
$guestFnAst=$ast.Find({param($a)$a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq 'Invoke-DiskExpansionGuest'},$true)
if(-not $guestFnAst){throw 'MISSING_PRODUCTION_FUNCTION Invoke-DiskExpansionGuest'}
$guestScriptBlockAst=$guestFnAst.Find({param($a)$a -is [Management.Automation.Language.ScriptBlockExpressionAst] -and $a.Extent.Text.Contains('Get-PartitionSupportedSize')},$true)
if(-not $guestScriptBlockAst){throw 'MISSING_GUEST_EXPANSION_SCRIPTBLOCK'}
$guestScriptBlock=[scriptblock]::Create($guestScriptBlockAst.ScriptBlock.Extent.Text.TrimStart('{').TrimEnd('}'))

# The worker state machine and validation are real; VM, storage and guest commands are fake.
$rows=[Collections.Generic.List[object]]::new()
$testRoot=[IO.Path]::GetFullPath((Join-Path $OutputDirectory ('expansion-fixture-'+[guid]::NewGuid().ToString('N'))))
function Fixture {
    $root=Join-Path $testRoot ([guid]::NewGuid().ToString('N'))
    $path=Join-Path $root 'machines\FixtureVM\FixtureVM'
    $null=[IO.Directory]::CreateDirectory($path)
    $script:vm=[pscustomobject]@{Id=[guid]::NewGuid();Name='FixtureVM';Path=$path;State='Running';Generation=2;AutomaticCheckpointsEnabled=$false}
    $script:o=[pscustomobject]@{VmName=$vm.Name;Root=$root;WorkspaceId=[guid]::NewGuid().ToString('N');IsoSha256=('a'*64);WindowsImageIndex=6;UserName='FixtureUser';DiskGb=80}
    @{schema=1;vmId=[string]$vm.Id;workspaceId=$o.WorkspaceId;vmName=$vm.Name} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path (Split-Path $path) '.claude-hyperv-owner.json')
    $disk=Join-Path $path 'Windows11.vhdx'; $backup=Join-Path $root 'backup.vhdx'; [IO.File]::WriteAllText($disk,'preserve this fixture');[IO.File]::WriteAllText($backup,'offline backup')
    $script:vhd=[pscustomobject]@{Path=$disk;DiskIdentifier=[guid]::NewGuid();Size=80GB;FileSize=48GB;VhdType='Dynamic';VhdFormat='VHDX';ParentPath='';Attached=$false}
    $script:backupVhd=$vhd.PSObject.Copy(); $backupVhd.Path=$backup
    $script:journal=Join-Path $path '.windows-install.json'
    @{schema=1;vmId=[string]$vm.Id;workspaceId=$o.WorkspaceId;isoSha256=$o.IsoSha256;imageIndex=6;userName=$o.UserName;diskGb=80;diskPath=$disk;diskId=[string]$vhd.DiskIdentifier;phase='ready';preservedDisks=@()} | ConvertTo-Json | Set-Content -LiteralPath $journal
    $script:d=@{vmId=[string]$vm.Id;diskId=[string]$vhd.DiskIdentifier;diskPath=$disk;initialState='Running';fromBytes=80GB;targetBytes=120GB;leaveOff=$false;backupPath=$backup;password='not-a-real-credential'}
    $script:snap=$false;$script:encrypted=$false;$script:nic=$false;$script:free=100GB;$script:badBackup=$false;$script:sameVolumeBackup=$false;$script:failure='';$script:mutations=0;$script:starts=0;$script:stops=0;$script:guestEdits=0;$script:shared=$false;$script:guestAlreadyExpanded=$false;$script:guestUnreadable=$false;$script:lostCommitResponse=$false;$script:defaultEncrypted=$false;$script:decryptCalls=0;$script:orderLog=[Collections.Generic.List[string]]::new();$script:backupRefPath='';$script:backupAttached=$false
}
function Assert($ok,[string]$message='ASSERT_FAILED'){if(-not $ok){throw $message}}
function Reject([string]$Expected,[scriptblock]$Action){try{& $Action | Out-Null}catch{Assert ($_.Exception.Message -eq $Expected) ('expected '+$Expected+', got '+$_.Exception.Message);return};throw ('expected '+$Expected)}
function Check([string]$Name,[scriptblock]$Action){try{Fixture;& $Action;$rows.Add(@{name=$Name;passed=$true})}catch{$rows.Add(@{name=$Name;passed=$false;detail=$_.Exception.Message;line=$_.ScriptStackTrace})}}
function Target-VM($Data){if([string]$Data.vmId -ne [string]$vm.Id){throw 'VM_SCOPE'};$vm}
function Get-VM {$vm;if($shared -or -not [string]::IsNullOrEmpty($backupRefPath)){[pscustomobject]@{Id=[guid]::NewGuid();Name='OtherVM'}}}
function Get-VMSnapshot($VM) {if($snap){[pscustomobject]@{Name='Snapshot'}}}
function Get-VMSecurity($VM) {[pscustomobject]@{Shielded=$encrypted;EncryptStateAndVmMigrationTraffic=$false}}
function Get-VMNetworkAdapter($VM) {if($nic){'Ordinary NIC'}}
function Get-VMHardDiskDrive($VM,$VMSnapshot) {
    if($VM.Id -ne $script:vm.Id -and -not [string]::IsNullOrEmpty($script:backupRefPath)){ return @([pscustomobject]@{Path=$script:backupRefPath}) }
    return @([pscustomobject]@{Path=$script:vhd.Path})
}
function Get-VHD([string]$Path) {
    if($Path -eq $vhd.Path){return $vhd}
    if($Path -eq $backupVhd.Path){$copy=$backupVhd.PSObject.Copy(); $copy.Attached=$backupAttached; return $copy}
    if([IO.File]::Exists($Path) -and $Path -like '*Windows11-pre-expand-*.vhdx'){
        $copy=$vhd.PSObject.Copy(); $copy.Path=$Path; $copy.Size=80GB; $copy.Attached=$backupAttached; return $copy
    }
    throw 'MISSING_VHD'
}
function Test-VHD([string]$Path,$ErrorAction) {
    $ok=(-not $badBackup) -and ($Path -eq $backupVhd.Path -or ([IO.File]::Exists($Path) -and $Path -like '*Windows11-pre-expand-*.vhdx'))
    if($ok){ $script:orderLog.Add('backup-verified') }
    return $ok
}
function Get-ExpansionVolume([string]$Path) { @{free=$free;id=if($Path -eq $vhd.Path -or $sameVolumeBackup){'disk-volume'}else{'backup-volume'}} }
function Start-VM($VM){$script:starts++;$vm.State='Running'}
function Stop-DiskExpansionVm($VM){$script:stops++;if($failure -eq 'shutdown'){throw 'EXPAND_POWER'};$vm.State='Off'}
function Resize-VHD([string]$Path,[long]$SizeBytes,[switch]$Confirm,$ErrorAction){
    Assert ($Path -eq $vhd.Path -and $vm.State -eq 'Off') 'wrong path or power state'
    Assert ((Read-C).diskExpansion.to -eq $SizeBytes) 'journal must be durable before writes'
    if($failure -eq 'before-vhd'){throw 'INJECTED_RESIZE_FAILURE'}
    $script:orderLog.Add('resize-vhd')
    $vhd.Size=$SizeBytes;$script:mutations++
    if($failure -eq 'after-vhd'){throw 'INJECTED_LOST_RESPONSE'}
}
function Invoke-DiskExpansionGuest($Data,[long]$DiskSize,$Plan,[bool]$Apply,[int]$Attempts=1,[bool]$DecryptDefaultEncryption=$false){
    Assert ($vm.State -eq 'Running') 'VM must be running for guest preflight'
    if($guestUnreadable){throw 'EXPAND_GUEST_CHANNEL'}
    if($failure -eq 'layout'){throw 'EXPAND_LAYOUT'}
    if($failure -eq 'guest-encrypted'){throw 'EXPAND_ENCRYPTED'}
    if($DecryptDefaultEncryption -and $defaultEncrypted){
        Assert ($null -ne $Plan -and $Plan.guestDiskId -eq '23c3d2a7-5856-42ab-a790-e3319046f34e') 'decrypt step must re-verify guest disk identity'
        if($failure -eq 'decrypt'){throw 'EXPAND_ENCRYPTED'}
        $script:decryptCalls++
        $script:orderLog.Add('decrypt')
        $script:defaultEncrypted=$false
    }
    if($Apply){
        Assert (-not $defaultEncrypted) 'cannot expand guest partition while still encrypted'
        Assert ([long]$Plan.to -eq $DiskSize -and (Read-C).diskExpansion.stage -eq 'disk-expanded') 'guest expanded before VHD was confirmed'
        if($failure -eq 'guest'){throw 'EXPAND_GUEST_READBACK'}
        $script:orderLog.Add('resize-partition')
        if(-not $guestAlreadyExpanded){$script:guestEdits++}
        $script:guestAlreadyExpanded=$true
        if($failure -eq 'after-guest-before-commit'){throw 'EXPAND_GUEST_READBACK'}
    }
    $partSize=if($Apply -or $guestAlreadyExpanded){$DiskSize-300MB}else{80GB-300MB}
    @{guestDiskId='23c3d2a7-5856-42ab-a790-e3319046f34e';partitionNumber=3;partitionOffset=278MB;partitionBytes=$partSize;volumeBytes=$partSize;unprotectedDefaultEncryption=$defaultEncrypted}
}
function Read-C { [IO.File]::ReadAllText($journal) | ConvertFrom-Json -AsHashtable }
function Apply { Invoke-TaskDiskExpansion $d }
function No-Vhd-Edit { Assert ($mutations -eq 0 -and $vhd.Size -eq 80GB -and [IO.File]::ReadAllText($vhd.Path) -eq 'preserve this fixture') 'unexpected disk write' }

Check 'expand-guest-session-uses-valid-vmid-parameter-set' {
    # PowerShell Direct New-PSSession -VMId does not support -SessionOption; ensure Invoke-DiskExpansionGuest uses Guest-Session.
    $fnText=$guestFnAst.Extent.Text
    Assert (-not $fnText.Contains('-SessionOption')) 'Invoke-DiskExpansionGuest must not pass -SessionOption to New-PSSession -VMId'
    Assert ($fnText.Contains('Guest-Session')) 'Invoke-DiskExpansionGuest should reuse production Guest-Session helper'
}
Check 'expand-ready-preserves-install-size-original-path-id-and-probe' {
    Assert ((Get-WindowsInstallProbe $vm) -eq 'ready') 'baseline not readable'
    $result=Apply; $c=Read-C
    Assert ($mutations -eq 1 -and $guestEdits -eq 1 -and $result.vhdBytes -eq 120GB -and $result.volumeBytes -gt 119GB)
    Assert ($c.diskGb -eq 80 -and $c.confirmedDiskBytes -eq 120GB -and $c.diskPath -eq $d.diskPath -and $c.diskId -eq $d.diskId -and -not $c.diskExpansion)
    Assert ($c.lastDiskExpansion.vmId -eq [string]$vm.Id -and $c.lastDiskExpansion.diskPath -eq $d.diskPath -and $c.lastDiskExpansion.diskId -eq $d.diskId -and $c.lastDiskExpansion.from -eq 80GB -and $c.lastDiskExpansion.to -eq 120GB)
    Assert ((Get-WindowsInstallProbe $vm) -eq 'ready') 'reopen must accept bound expanded disk'
    $vhd.Size=121GB; Assert ((Get-WindowsInstallProbe $vm) -ne 'ready') 'arbitrary size accepted'
}
Check 'expand-read-only-preview-and-cancel-have-no-side-effects' {
    $before=[IO.File]::ReadAllText($journal)
    $rRunning=Get-DiskExpansionReport (Get-DiskExpansionTarget $d) $d
    Assert ($rRunning.vmId -eq [string]$vm.Id -and $rRunning.confirmedDiskBytes -eq 80GB -and $null -eq $rRunning.lastExpansion) 'baseline report metadata wrong'
    Assert ($rRunning.guestVolumeKnown -and $rRunning.guestVolumeBytes -eq (80GB-300MB) -and $rRunning.guestBlocker -eq '' -and -not $rRunning.guestVolumeReached) 'running preview must read C volume'
    $vm.State='Off'
    $rOff=Get-DiskExpansionReport (Get-DiskExpansionTarget $d) $d
    Assert (-not $rOff.guestVolumeKnown -and $rOff.guestVolumeBytes -eq 0 -and $starts -eq 0 -and $stops -eq 0) 'off preview must not start VM'
    Assert ($before -eq [IO.File]::ReadAllText($journal)); No-Vhd-Edit
}
Check 'expand-read-only-preview-surfaces-guest-layout-blocker-without-mutating' {
    $script:failure='layout'
    $before=[IO.File]::ReadAllText($journal)
    $report=Get-DiskExpansionReport (Get-DiskExpansionTarget $d) $d
    Assert (-not $report.guestVolumeKnown -and $report.guestBlocker -eq 'EXPAND_LAYOUT' -and $before -eq [IO.File]::ReadAllText($journal))
    No-Vhd-Edit
}
foreach($condition in @('checkpoint','automatic','other-vm','no-space','bad-backup','encrypted','extra-nic','guest-layout','shutdown','wrong-id')) {
    Check ('expand-blocks-'+$condition) {
        $reason=switch($condition){
            'checkpoint' {$script:snap=$true;'EXPAND_CHECKPOINT'}
            'automatic' {$vm.AutomaticCheckpointsEnabled=$true;'EXPAND_CHECKPOINT'}
            'other-vm' {$script:shared=$true;'EXPAND_SHARED_DISK'}
            'no-space' {$script:free=1GB;'EXPAND_HOST_SPACE'}
            'bad-backup' {$script:badBackup=$true;'EXPAND_BACKUP'}
            'encrypted' {$script:encrypted=$true;'EXPAND_ENCRYPTED'}
            'extra-nic' {$script:nic=$true;'EXPAND_OWNERSHIP'}
            'guest-layout' {$script:failure='layout';'EXPAND_LAYOUT'}
            'shutdown' {$script:failure='shutdown';'EXPAND_POWER'}
            'wrong-id' {$d.diskId=[guid]::NewGuid().ToString();'EXPAND_CHANGED'}
        }
        Reject $reason { Apply };No-Vhd-Edit;Assert (-not (Read-C).diskExpansion) 'preflight wrote a journal'
    }
}
Check 'expand-accepts-same-volume-backup-outside-vm-dir-and-blocks-inside-vm-dir' {
    # Pointing to the original disk itself or a copy inside the VM directory must be rejected.
    $d.backupPath=$vhd.Path
    Reject 'EXPAND_BACKUP' { Apply }; No-Vhd-Edit
    $inVmBackup=Join-Path (Split-Path -Parent $vm.Path) 'inside-backup.vhdx'
    [IO.File]::WriteAllText($inVmBackup,'inside vm dir')
    $backupVhd.Path=$inVmBackup; $d.backupPath=$inVmBackup; $script:sameVolumeBackup=$true
    Reject 'EXPAND_BACKUP' { Apply }; No-Vhd-Edit
    # A verified offline backup in task-root disk-backups\<VmName> on the same host volume must succeed.
    $taskBackupDir=Join-Path $o.Root ('disk-backups\'+$vm.Name)
    $null=[IO.Directory]::CreateDirectory($taskBackupDir)
    $taskBackup=Join-Path $taskBackupDir 'Windows11-backup.vhdx'
    [IO.File]::WriteAllText($taskBackup,'same-volume offline backup')
    $backupVhd.Path=$taskBackup; $d.backupPath=$taskBackup
    $result=Apply
    Assert ($mutations -eq 1 -and $result.vhdBytes -eq 120GB -and $result.volumeBytes -gt 119GB)
}
Check 'expand-auto-backup-creates-verifies-and-records-path' {
    # Same-volume auto backup must fail fast before stopping VM when free space < FileSize + delta + 1GB.
    $d.backupPath=''; $d.autoBackup=$true; $d.backupDirectory=''; $script:sameVolumeBackup=$true
    $script:free=70GB
    Reject 'EXPAND_HOST_SPACE' { Apply }; No-Vhd-Edit; Assert ($stops -eq 0) 'VM stopped despite insufficient auto-backup space'
    # Auto backup directory inside VM folder must be rejected before stopping VM.
    $script:free=150GB; $d.backupDirectory=(Split-Path -Parent $vm.Path)
    Reject 'EXPAND_BACKUP' { Apply }; No-Vhd-Edit; Assert ($stops -eq 0) 'VM stopped despite invalid auto-backup directory'
    # With default task-root disk-backups\<VmName> and sufficient space, auto backup creates, verifies, emits progress events, and records backup path.
    $d.backupDirectory=''
    $script:progressLines=[Collections.Generic.List[string]]::new()
    $script:writer=[pscustomobject]@{}
    $script:writer | Add-Member -MemberType ScriptMethod -Name WriteLine -Value { param([string]$line) $script:progressLines.Add($line) }
    try { $result=Apply } finally { $script:writer=$null }
    $c=Read-C
    Assert ($mutations -eq 1 -and $result.vhdBytes -eq 120GB -and $result.volumeBytes -gt 119GB) 'auto-backup expansion failed'
    Assert (-not [string]::IsNullOrWhiteSpace($result.backupPath) -and [IO.File]::Exists($result.backupPath) -and $result.backupPath -like '*\disk-backups\FixtureVM\Windows11-pre-expand-*.vhdx') 'auto-backup file missing or wrong path'
    Assert ($c.lastDiskExpansion.backupPath -eq $result.backupPath) 'auto-backup path not recorded in lastDiskExpansion'
    $events=@($script:progressLines | ForEach-Object { $_ | ConvertFrom-Json })
    Assert ($events.Count -ge 7 -and ($events | Where-Object { $_.event -eq 'disk-expansion-progress' -and $_.stage -eq 'backup' }).Count -ge 1 -and ($events[-1].percent -eq 100)) 'missing real-time disk-expansion-progress events'
}
Check 'expand-auto-backup-preserves-existing-file-on-name-collision' {
    $backupDir=Join-Path $o.Root ('disk-backups\'+$vm.Name)
    $null=[IO.Directory]::CreateDirectory($backupDir)
    $existingPath=Join-Path $backupDir 'Windows11-pre-expand-20261202-000000-existing.vhdx'
    [IO.File]::WriteAllText($existingPath,'DO_NOT_DELETE_EXISTING_OFFLINE_BACKUP')
    $existingHash=(Get-FileHash -LiteralPath $existingPath -Algorithm SHA256).Hash
    $target=Get-DiskExpansionTarget $d
    $info=Resolve-DiskExpansionAutoBackupDir $target @{backupDirectory=$backupDir}
    $script:free=150GB
    $origCandidateFn=(Get-Item Function:\New-DiskExpansionBackupCandidatePath).ScriptBlock
    try {
        # Case 1: Attempt 0 collides with existing file; attempt 1 picks unique name. Existing file must remain bit-for-bit intact.
        function script:New-DiskExpansionBackupCandidatePath([string]$Dir,[int]$Attempt) {
            if($Attempt -eq 0){ return $existingPath }
            return (Join-Path $Dir 'Windows11-pre-expand-20261202-000000-unique01.vhdx')
        }
        $created=New-DiskExpansionAutoBackup $target $info 80GB 120GB
        Assert ($created.path -ne $existingPath -and [IO.File]::Exists($created.path)) 'collision did not switch to a unique filename'
        Assert ([IO.File]::Exists($existingPath) -and (Get-FileHash -LiteralPath $existingPath -Algorithm SHA256).Hash -eq $existingHash) 'existing backup was modified or deleted on collision retry'
        # Case 2: All attempts collide -> rejects with EXPAND_BACKUP and STILL preserves existing file bit-for-bit.
        function script:New-DiskExpansionBackupCandidatePath([string]$Dir,[int]$Attempt) { return $existingPath }
        Reject 'EXPAND_BACKUP' { New-DiskExpansionAutoBackup $target $info 80GB 120GB }
        Assert ([IO.File]::Exists($existingPath) -and (Get-FileHash -LiteralPath $existingPath -Algorithm SHA256).Hash -eq $existingHash) 'existing backup was deleted after collision exhaustion'
    } finally {
        Set-Item Function:\New-DiskExpansionBackupCandidatePath -Value $origCandidateFn
    }
}
Check 'expand-auto-backup-failure-only-cleans-created-file-and-preserves-existing' {
    $backupDir=Join-Path $o.Root ('disk-backups\'+$vm.Name)
    $null=[IO.Directory]::CreateDirectory($backupDir)
    $existingPath=Join-Path $backupDir 'Windows11-pre-expand-20261202-000000-keepme.vhdx'
    [IO.File]::WriteAllText($existingPath,'PRESERVE_EXISTING_BACKUP_CONTENT')
    $existingHash=(Get-FileHash -LiteralPath $existingPath -Algorithm SHA256).Hash
    $target=Get-DiskExpansionTarget $d
    $info=Resolve-DiskExpansionAutoBackupDir $target @{backupDirectory=$backupDir}
    $script:free=150GB
    # Case 1: Backup verification (Test-VHD) fails -> newly created file is cleaned up, existing backup stays intact.
    $script:badBackup=$true
    Reject 'EXPAND_BACKUP' { New-DiskExpansionAutoBackup $target $info 80GB 120GB }
    $remaining=@(Get-ChildItem -LiteralPath $backupDir -File)
    Assert ($remaining.Count -eq 1 -and $remaining[0].FullName -eq $existingPath -and (Get-FileHash -LiteralPath $existingPath -Algorithm SHA256).Hash -eq $existingHash) 'verification failure did not scope cleanup strictly to newly created file'
    $script:badBackup=$false
    # Case 2: Opening source VHD fails -> zero new file created, existing backup stays intact.
    $lockedSrc=[IO.File]::Open($target.disk,[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
    try {
        Reject 'EXPAND_BACKUP' { New-DiskExpansionAutoBackup $target $info 80GB 120GB }
    } finally { $lockedSrc.Dispose() }
    $remaining2=@(Get-ChildItem -LiteralPath $backupDir -File)
    Assert ($remaining2.Count -eq 1 -and $remaining2[0].FullName -eq $existingPath -and (Get-FileHash -LiteralPath $existingPath -Algorithm SHA256).Hash -eq $existingHash) 'source open failure touched existing backup or left stray file'
}
Check 'expand-blocks-decrypt-and-writes-when-shutdown-or-backup-fails' {
    # 1. Shutdown fails -> Decrypt=0, Resize-VHD=0, Resize-Partition=0.
    $d.backupPath=''; $d.autoBackup=$true; $d.backupDirectory=''; $script:free=150GB; $script:defaultEncrypted=$true; $script:failure='shutdown'
    Reject 'EXPAND_POWER' { Apply }
    Assert ($decryptCalls -eq 0 -and $mutations -eq 0 -and $guestEdits -eq 0) 'Decrypt or disk write ran despite shutdown failure'
    # 2. Auto-backup creation fails (insufficient space) -> Decrypt=0, Resize-VHD=0, Resize-Partition=0.
    Fixture; $d.backupPath=''; $d.autoBackup=$true; $d.backupDirectory=''; $script:sameVolumeBackup=$true; $script:free=70GB; $script:defaultEncrypted=$true
    Reject 'EXPAND_HOST_SPACE' { Apply }
    Assert ($decryptCalls -eq 0 -and $mutations -eq 0 -and $guestEdits -eq 0) 'Decrypt or disk write ran despite auto-backup space failure'
    # 3. Backup verification (Test-VHD) fails -> Decrypt=0, Resize-VHD=0, Resize-Partition=0.
    Fixture; $d.backupPath=''; $d.autoBackup=$true; $d.backupDirectory=''; $script:free=150GB; $script:defaultEncrypted=$true; $script:badBackup=$true
    Reject 'EXPAND_BACKUP' { Apply }
    Assert ($decryptCalls -eq 0 -and $mutations -eq 0 -and $guestEdits -eq 0) 'Decrypt or disk write ran despite backup verification failure'
}
Check 'expand-auto-backup-and-decrypt-strict-ordering-and-backup-retention' {
    # Positive: strict call order must be backup-verified -> decrypt -> resize-vhd -> resize-partition.
    $d.backupPath=''; $d.autoBackup=$true; $d.backupDirectory=''; $script:free=150GB; $script:defaultEncrypted=$true
    $result=Apply
    Assert ($mutations -eq 1 -and $decryptCalls -eq 1 -and $guestEdits -eq 1 -and $result.vhdBytes -eq 120GB) 'backup-then-decrypt flow did not succeed'
    $orderStr=$orderLog -join '>'
    Assert ($orderStr -eq 'backup-verified>decrypt>resize-vhd>resize-partition') ('wrong execution order: '+$orderStr)
    Assert ([IO.File]::Exists($result.backupPath)) 'verified backup missing after completion'
    # Failure during decrypt AFTER backup is verified must preserve the verified backup and perform zero VHD/partition writes.
    Fixture; $d.backupPath=''; $d.autoBackup=$true; $d.backupDirectory=''; $script:free=150GB; $script:defaultEncrypted=$true; $script:failure='decrypt'
    Reject 'EXPAND_ENCRYPTED' { Apply }
    Assert ($mutations -eq 0 -and $guestEdits -eq 0 -and $decryptCalls -eq 0) 'VHD or partition mutated when decrypt failed'
    $bakDir=Join-Path $o.Root ('disk-backups\'+$vm.Name)
    $preserved=@(Get-ChildItem -LiteralPath $bakDir -Filter 'Windows11-pre-expand-*.vhdx' -File)
    Assert ($preserved.Count -eq 1) 'verified backup was deleted when later decrypt step failed'
}
Check 'expand-after-vhd-crash-reopens-and-never-adds-again' {
    $script:failure='after-vhd';Reject 'EXPAND_VHD' {Apply}
    Assert ((Get-WindowsInstallProbe $vm) -eq 'ready') 'pending absolute target invalidated task'
    # VM is Off after Resize-VHD crash: read-only preview must not power it on.
    $pOff=Get-DiskExpansionReport (Get-DiskExpansionTarget $d) $d
    Assert ($pOff.pending -and $pOff.volumePending -and $pOff.fromBytes -eq 80GB -and $pOff.targetBytes -eq 120GB -and $pOff.pendingPartitionBytes -eq (80GB-300MB) -and -not $pOff.guestVolumeKnown -and -not $pOff.guestVolumeReached)
    # If VM is running before C: resize, read-only preview reports unexpanded C: and guestVolumeReached=false.
    $vm.State='Running'
    $pRun=Get-DiskExpansionReport (Get-DiskExpansionTarget $d) $d
    Assert ($pRun.pending -and $pRun.volumePending -and $pRun.guestVolumeKnown -and $pRun.guestVolumeBytes -eq (80GB-300MB) -and -not $pRun.guestVolumeReached)
    $d.targetBytes=160GB;Reject 'EXPAND_CHANGED' {Apply};$d.targetBytes=120GB
    $script:failure='';$null=Apply;Assert ($mutations -eq 1 -and $guestEdits -eq 1)
}
Check 'expand-failure-after-vhd-keeps-stage-and-retries-c-only' {
    $script:failure='guest';Reject 'EXPAND_GUEST_READBACK' {Apply}
    Assert ((Read-C).diskExpansion.stage -eq 'disk-expanded' -and $mutations -eq 1)
    $d.backupPath='';$script:failure='';$null=Apply;Assert ($mutations -eq 1 -and $guestEdits -eq 1)
}
Check 'expand-resumes-cleanly-when-guest-already-expanded-before-commit' {
    $script:failure='after-guest-before-commit';Reject 'EXPAND_GUEST_READBACK' {Apply}
    Assert ($mutations -eq 1 -and $guestEdits -eq 1 -and (Read-C).diskExpansion.stage -eq 'disk-expanded')
    # Read-only preview must identify that C: already reached target (119.7 GiB) and is pending commit, not pending resize.
    $preview=Get-DiskExpansionReport (Get-DiskExpansionTarget $d) $d
    Assert ($preview.pending -and $preview.volumePending -and $preview.pendingPartitionBytes -eq (80GB-300MB) -and $preview.guestVolumeKnown -and $preview.guestVolumeBytes -eq (120GB-300MB) -and $preview.guestVolumeReached) 'preview missed commit-ready state'
    # Unreadable guest state during pending resume must omit reached claim.
    $script:guestUnreadable=$true
    $unreadable=Get-DiskExpansionReport (Get-DiskExpansionTarget $d) $d
    Assert ($unreadable.pending -and $unreadable.volumePending -and -not $unreadable.guestVolumeKnown -and -not $unreadable.guestVolumeReached -and $unreadable.guestBlocker -eq 'EXPAND_GUEST_CHANNEL')
    $script:guestUnreadable=$false
    $d.backupPath='';$script:failure=''
    $result=Apply; $c=Read-C
    Assert ($mutations -eq 1 -and $guestEdits -eq 1 -and $result.vhdBytes -eq 120GB -and $result.volumeBytes -gt 119GB) 'resume must converge without mutating again'
    Assert ($c.confirmedDiskBytes -eq 120GB -and -not $c.diskExpansion) 'checkpoint not committed cleanly'
}
Check 'expand-guest-scriptblock-accepts-4-part-claudome-layout-and-blocks-recovery-after-c' {
    # Real Claudome Win11 installs create 4 partitions: [MSR (Initialize-Disk), EFI, MSR, C:] with C: last.
    $guestDiskGuid='153c85a9-31c6-4d24-94ac-d2eb23a4eef8'
    $msr1=[pscustomobject]@{DiskNumber=0;PartitionNumber=1;Offset=17408;Size=16759808;IsBoot=$false;IsReadOnly=$false;GptType='{e3c9e316-0b5c-4db8-817d-f92df00215ae}'}
    $efi =[pscustomobject]@{DiskNumber=0;PartitionNumber=2;Offset=16777216;Size=272629760;IsBoot=$false;IsReadOnly=$false;GptType='{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}'}
    $msr2=[pscustomobject]@{DiskNumber=0;PartitionNumber=3;Offset=289406976;Size=16777216;IsBoot=$false;IsReadOnly=$false;GptType='{e3c9e316-0b5c-4db8-817d-f92df00215ae}'}
    $cPart=[pscustomobject]@{DiskNumber=0;PartitionNumber=4;Offset=306184192;Size=85592113152;IsBoot=$true;IsReadOnly=$false;GptType='{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}'}
    $rec=[pscustomobject]@{DiskNumber=0;PartitionNumber=5;Offset=85898297344;Size=524288000;IsBoot=$false;IsReadOnly=$false;GptType='{de94bba4-06d1-4d40-a16a-bfd50179d6ac}'}
    $script:mockParts=@($msr1,$efi,$msr2,$cPart)
    function Get-Partition($DriveLetter,$DiskNumber){ if($DriveLetter -eq 'C'){return $cPart}; return $script:mockParts }
    function Get-Disk($Number){ [pscustomobject]@{Number=0;Size=85899345920;PartitionStyle='GPT';IsBoot=$true;IsSystem=$true;IsOffline=$false;IsReadOnly=$false;Guid="{$guestDiskGuid}"} }
    function Get-Volume($DriveLetter){ [pscustomobject]@{FileSystem='NTFS';HealthStatus='Healthy';Size=85592109056} }
    function Get-CimInstance($Namespace,$ClassName,$Filter){ [pscustomobject]@{DriveLetter='C:'} }
    function Invoke-CimMethod($InputObject,$MethodName,$Arguments){ [pscustomobject]@{ReturnValue=0;ConversionStatus=0} }
    function Get-PartitionSupportedSize($DiskNumber,$PartitionNumber){ [pscustomobject]@{SizeMin=40GB;SizeMax=85592113152} }
    $probe=& $guestScriptBlock 85899345920 $null $false $false
    Assert ($probe.partitionNumber -eq 4 -and $probe.partitionBytes -eq 85592113152 -and -not $probe.unprotectedDefaultEncryption) '4-partition Claudome Win11 layout was falsely rejected'
    # Recovery partition after C: must still be rejected with EXPAND_LAYOUT.
    $script:mockParts=@($msr1,$efi,$msr2,$cPart,$rec)
    Reject 'EXPAND_LAYOUT' { & $guestScriptBlock 85899345920 $null $false $false }
}
Check 'expand-guest-scriptblock-decrypts-unprotected-win11-default-and-blocks-real-bitlocker' {
    $guestDiskGuid='153c85a9-31c6-4d24-94ac-d2eb23a4eef8'
    $msr1=[pscustomobject]@{DiskNumber=0;PartitionNumber=1;Offset=17408;Size=16759808;IsBoot=$false;IsReadOnly=$false;GptType='{e3c9e316-0b5c-4db8-817d-f92df00215ae}'}
    $efi =[pscustomobject]@{DiskNumber=0;PartitionNumber=2;Offset=16777216;Size=272629760;IsBoot=$false;IsReadOnly=$false;GptType='{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}'}
    $msr2=[pscustomobject]@{DiskNumber=0;PartitionNumber=3;Offset=289406976;Size=16777216;IsBoot=$false;IsReadOnly=$false;GptType='{e3c9e316-0b5c-4db8-817d-f92df00215ae}'}
    $cPart=[pscustomobject]@{DiskNumber=0;PartitionNumber=4;Offset=306184192;Size=85592113152;IsBoot=$true;IsReadOnly=$false;GptType='{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}'}
    function Get-Partition($DriveLetter,$DiskNumber){ if($DriveLetter -eq 'C'){return $cPart}; return @($msr1,$efi,$msr2,$cPart) }
    function Get-Disk($Number){ [pscustomobject]@{Number=0;Size=85899345920;PartitionStyle='GPT';IsBoot=$true;IsSystem=$true;IsOffline=$false;IsReadOnly=$false;Guid="{$guestDiskGuid}"} }
    function Get-Volume($DriveLetter){ [pscustomobject]@{FileSystem='NTFS';HealthStatus='Healthy';Size=85592109056} }
    function Get-CimInstance($Namespace,$ClassName,$Filter){ [pscustomobject]@{DriveLetter='C:'} }
    function Get-PartitionSupportedSize($DiskNumber,$PartitionNumber){ [pscustomobject]@{SizeMin=40GB;SizeMax=85592113152} }
    function Start-Sleep([int]$Seconds){}
    $script:convStatus=1; $script:protStatus=0; $script:lockStatus=0; $script:keyProtectors=$null; $script:decryptCalls=0
    function Invoke-CimMethod($InputObject,$MethodName,$Arguments){
        switch($MethodName){
            'GetConversionStatus' { return [pscustomobject]@{ReturnValue=0;ConversionStatus=$script:convStatus} }
            'GetProtectionStatus' { return [pscustomobject]@{ReturnValue=0;ProtectionStatus=$script:protStatus} }
            'GetLockStatus'       { return [pscustomobject]@{ReturnValue=0;LockStatus=$script:lockStatus} }
            'GetKeyProtectors'    { return [pscustomobject]@{ReturnValue=0;VolumeKeyProtectorID=$script:keyProtectors} }
            'Decrypt'             { $script:decryptCalls++; $script:convStatus=0; return [pscustomobject]@{ReturnValue=0} }
        }
    }
    # 1. Read-only preview sees Win11 unprotected default encryption without mutating or calling Decrypt.
    $preview=& $guestScriptBlock 85899345920 $null $false $false
    Assert ($preview.unprotectedDefaultEncryption -and $script:decryptCalls -eq 0 -and $preview.volumeBytes -eq 85592109056) 'preview must report unprotected default encryption read-only'
    # 2. Apply preflight with DecryptDefaultEncryption=$true decrypts cleanly and waits for ConversionStatus=0.
    $ready=& $guestScriptBlock 85899345920 $null $false $true
    Assert ($script:decryptCalls -eq 1 -and -not $ready.unprotectedDefaultEncryption -and $script:convStatus -eq 0) 'apply preflight did not auto-decrypt unprotected default encryption'
    # 3. Real BitLocker with ProtectionStatus=1 must hard-block with EXPAND_ENCRYPTED and never call Decrypt.
    $script:convStatus=1; $script:protStatus=1; $script:decryptCalls=0
    Reject 'EXPAND_ENCRYPTED' { & $guestScriptBlock 85899345920 $null $false $true }
    Assert ($script:decryptCalls -eq 0) 'Decrypt was called when ProtectionStatus=1'
    # 4. Real BitLocker with any key protector (even ProtectionStatus=0) must hard-block and never call Decrypt.
    $script:convStatus=1; $script:protStatus=0; $script:keyProtectors=@('{11111111-2222-3333-4444-555555555555}'); $script:decryptCalls=0
    Reject 'EXPAND_ENCRYPTED' { & $guestScriptBlock 85899345920 $null $false $true }
    Assert ($script:decryptCalls -eq 0) 'Decrypt was called when key protectors exist'
}
Check 'expand-guest-scriptblock-rejects-identity-mismatch-before-decrypt' {
    $guestDiskGuid='153c85a9-31c6-4d24-94ac-d2eb23a4eef8'
    $msr1=[pscustomobject]@{DiskNumber=0;PartitionNumber=1;Offset=17408;Size=16759808;IsBoot=$false;IsReadOnly=$false;GptType='{e3c9e316-0b5c-4db8-817d-f92df00215ae}'}
    $efi =[pscustomobject]@{DiskNumber=0;PartitionNumber=2;Offset=16777216;Size=272629760;IsBoot=$false;IsReadOnly=$false;GptType='{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}'}
    $msr2=[pscustomobject]@{DiskNumber=0;PartitionNumber=3;Offset=289406976;Size=16777216;IsBoot=$false;IsReadOnly=$false;GptType='{e3c9e316-0b5c-4db8-817d-f92df00215ae}'}
    $cPart=[pscustomobject]@{DiskNumber=0;PartitionNumber=4;Offset=306184192;Size=85592113152;IsBoot=$true;IsReadOnly=$false;GptType='{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}'}
    function Get-Partition($DriveLetter,$DiskNumber){ if($DriveLetter -eq 'C'){return $cPart}; return @($msr1,$efi,$msr2,$cPart) }
    function Get-Disk($Number){ [pscustomobject]@{Number=0;Size=85899345920;PartitionStyle='GPT';IsBoot=$true;IsSystem=$true;IsOffline=$false;IsReadOnly=$false;Guid="{$guestDiskGuid}"} }
    function Get-Volume($DriveLetter){ [pscustomobject]@{FileSystem='NTFS';HealthStatus='Healthy';Size=85592109056} }
    function Get-CimInstance($Namespace,$ClassName,$Filter){ [pscustomobject]@{DriveLetter='C:'} }
    function Get-PartitionSupportedSize($DiskNumber,$PartitionNumber){ [pscustomobject]@{SizeMin=40GB;SizeMax=85592113152} }
    function Start-Sleep([int]$Seconds){}
    $script:convStatus=1; $script:decryptCalls=0; $script:resizePartCalls=0
    function Resize-Partition($DiskNumber,$PartitionNumber,$Size,[switch]$Confirm){ $script:resizePartCalls++ }
    function Invoke-CimMethod($InputObject,$MethodName,$Arguments){
        switch($MethodName){
            'GetConversionStatus' { return [pscustomobject]@{ReturnValue=0;ConversionStatus=$script:convStatus} }
            'GetProtectionStatus' { return [pscustomobject]@{ReturnValue=0;ProtectionStatus=0} }
            'GetLockStatus'       { return [pscustomobject]@{ReturnValue=0;LockStatus=0} }
            'GetKeyProtectors'    { return [pscustomobject]@{ReturnValue=0;VolumeKeyProtectorID=$null} }
            'Decrypt'             { $script:decryptCalls++; $script:convStatus=0; return [pscustomobject]@{ReturnValue=0} }
        }
    }
    $goodPlan=@{from=85899345920L;to=128849018880L;guestDiskId="{$guestDiskGuid}";partitionNumber=4L;partitionOffset=306184192L;partitionBytes=85592113152L}
    # Four identity counterexamples: GUID, partitionNumber, partitionOffset, partitionBytes mismatch -> EXPAND_LAYOUT with Decrypt=0, Resize-VHD=0, Resize-Partition=0.
    $badPlans=@(
        ($goodPlan.Clone() | ForEach-Object { $_.guestDiskId='{99999999-31c6-4d24-94ac-d2eb23a4eef8}'; $_ }),
        ($goodPlan.Clone() | ForEach-Object { $_.partitionNumber=3L; $_ }),
        ($goodPlan.Clone() | ForEach-Object { $_.partitionOffset=307232768L; $_ }),
        ($goodPlan.Clone() | ForEach-Object { $_.partitionBytes=85591064576L; $_ })
    )
    foreach($bp in $badPlans) {
        $script:convStatus=1; $script:decryptCalls=0; $script:resizePartCalls=0
        Reject 'EXPAND_LAYOUT' { & $guestScriptBlock 85899345920 $bp $false $true }
        Assert ($script:decryptCalls -eq 0 -and $mutations -eq 0 -and $script:resizePartCalls -eq 0 -and $script:convStatus -eq 1) 'Decrypt or write executed despite guest identity mismatch'
    }
    # Positive: matching identity proceeds to decrypt cleanly.
    $script:convStatus=1; $script:decryptCalls=0
    $ok=& $guestScriptBlock 85899345920 $goodPlan $false $true
    Assert ($script:decryptCalls -eq 1 -and -not $ok.unprotectedDefaultEncryption -and $script:convStatus -eq 0) 'matching guest identity did not decrypt'
}
Check 'expand-backup-cleanup-deletes-verified-registered-auto-and-manual-backups' {
    # 1. Auto-backup flow registers 128-bit FileIdInfo + recordId -> eligible -> mutex + handle-bound delete removes file and clears backupIdentity.
    $d.backupPath=''; $d.autoBackup=$true; $d.backupDirectory=''; $script:free=150GB
    $res=Apply
    $rep=Get-DiskExpansionReport (Get-DiskExpansionTarget $d) $d
    $le=$rep.lastExpansion
    Assert ($le.backupCleanupEligible -and $le.backupPath -eq $res.backupPath -and [IO.File]::Exists($res.backupPath) -and
        -not [string]::IsNullOrWhiteSpace($le.recordId) -and $le.backupFsVolumeSerial -match '^[a-f0-9]{16}$' -and $le.backupFsFileId -match '^[a-f0-9]{32}$') 'registered auto backup missing FileIdInfo or recordId'
    # Missing expected record/file identity fields must be rejected even if path matches.
    Reject 'EXPAND_BACKUP_CLEANUP_BLOCKED' { Invoke-TaskDiskExpansionDeleteBackup @{vmId=$d.vmId;backupPath=$res.backupPath} }
    Assert ([IO.File]::Exists($res.backupPath)) 'backup deleted despite missing expected identity fields'
    $del=Invoke-TaskDiskExpansionDeleteBackup @{
        vmId=$d.vmId; backupPath=$res.backupPath; expectedRecordId=$le.recordId; expectedDiskId=$le.diskId;
        expectedFrom=$le.from; expectedTo=$le.to; expectedCompletedUtc=$le.completedUtc;
        expectedFsVolumeSerial=$le.backupFsVolumeSerial; expectedFsFileId=$le.backupFsFileId; expectedHeaderSha256=$le.backupHeaderSha256
    }
    Assert ($del.deletedPath -eq $res.backupPath -and -not [IO.File]::Exists($res.backupPath)) 'verified auto backup was not deleted'
    $cAfter=Read-C
    Assert (-not $cAfter.lastDiskExpansion.Contains('backupIdentity') -and -not [string]::IsNullOrWhiteSpace([string]$cAfter.lastDiskExpansion.backupCleanedUtc)) 'backupIdentity not cleared after cleanup'
    # 2. Manual backup flow ALSO registers 128-bit FileIdInfo + recordId and supports verified one-click cleanup.
    Fixture; $script:free=150GB
    $manualPath=$d.backupPath
    $null=Apply
    $repM=Get-DiskExpansionReport (Get-DiskExpansionTarget $d) $d
    $leM=$repM.lastExpansion
    Assert ($leM.backupCleanupEligible -and $leM.backupPath -eq $manualPath -and $leM.backupFsFileId -match '^[a-f0-9]{32}$') 'registered manual backup missing FileIdInfo'
    $delM=Invoke-TaskDiskExpansionDeleteBackup @{
        vmId=$d.vmId; backupPath=$manualPath; expectedRecordId=$leM.recordId; expectedDiskId=$leM.diskId;
        expectedFrom=$leM.from; expectedTo=$leM.to; expectedCompletedUtc=$leM.completedUtc;
        expectedFsVolumeSerial=$leM.backupFsVolumeSerial; expectedFsFileId=$leM.backupFsFileId; expectedHeaderSha256=$leM.backupHeaderSha256
    }
    Assert ($delM.deletedPath -eq $manualPath -and -not [IO.File]::Exists($manualPath)) 'verified manual backup was not deleted'
}
Check 'expand-backup-cleanup-rejects-same-metadata-same-sha256-different-fileid' {
    $d.backupPath=''; $d.autoBackup=$true; $d.backupDirectory=''; $script:free=150GB
    $res=Apply
    $bakPath=$res.backupPath
    $repBefore=Get-DiskExpansionReport (Get-DiskExpansionTarget $d) $d
    $le=$repBefore.lastExpansion
    Assert ($le.backupCleanupEligible) 'initial backup must be eligible'
    # Replace at the exact same path with IDENTICAL bytes (same length & header SHA-256) and IDENTICAL timestamps, differing ONLY in NTFS FileId!
    $fi=[IO.FileInfo]::new($bakPath)
    $origCreate=$fi.CreationTimeUtc
    $origWrite=$fi.LastWriteTimeUtc
    $bytes=[IO.File]::ReadAllBytes($bakPath)
    $clonePath=$bakPath+'.clone'
    [IO.File]::WriteAllBytes($clonePath,$bytes)
    [IO.File]::Delete($bakPath)
    [IO.File]::Move($clonePath,$bakPath)
    [IO.File]::SetCreationTimeUtc($bakPath,$origCreate)
    [IO.File]::SetLastWriteTimeUtc($bakPath,$origWrite)
    $cloneInfo=[ClaudomeDiskExpandNativeV2]::InspectHandle($bakPath)
    Assert ($cloneInfo.FileLength -eq $bytes.Length -and $cloneInfo.HeaderSha256 -eq $le.backupHeaderSha256 -and $cloneInfo.FsFileId -ne $le.backupFsFileId) 'fixture failed to produce distinct FileId with identical metadata/hash'
    $repAfter=Get-DiskExpansionReport (Get-DiskExpansionTarget $d) $d
    Assert (-not $repAfter.lastExpansion.backupCleanupEligible) 'different-FileId replacement falsely marked eligible'
    Reject 'EXPAND_BACKUP_CLEANUP_MISMATCH' {
        Invoke-TaskDiskExpansionDeleteBackup @{
            vmId=$d.vmId; backupPath=$bakPath; expectedRecordId=$le.recordId; expectedDiskId=$le.diskId;
            expectedFrom=$le.from; expectedTo=$le.to; expectedCompletedUtc=$le.completedUtc;
            expectedFsVolumeSerial=$le.backupFsVolumeSerial; expectedFsFileId=$le.backupFsFileId; expectedHeaderSha256=$le.backupHeaderSha256
        }
    }
    Assert ([IO.File]::Exists($bakPath)) 'replacement file with different FileId was deleted'
}
Check 'expand-backup-cleanup-rejects-stale-record-reusing-same-path' {
    $d.backupPath=''; $d.autoBackup=$true; $d.backupDirectory=''; $script:free=150GB
    $res=Apply
    $bakPath=$res.backupPath
    $rep1=Get-DiskExpansionReport (Get-DiskExpansionTarget $d) $d
    $le1=$rep1.lastExpansion
    Assert ($le1.backupCleanupEligible) 'first record must be eligible'
    # Simulate another expansion record overwriting lastDiskExpansion while reusing the same backup path during confirmation window.
    $c=Read-C
    $c.lastDiskExpansion.recordId=[guid]::NewGuid().ToString('N')
    $c.lastDiskExpansion.completedUtc=[datetime]::UtcNow.AddSeconds(5).ToString('o')
    $c | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $journal
    # Old confirmation request (bound to le1.recordId) must be rejected even though the path and file are still there!
    Reject 'EXPAND_BACKUP_CLEANUP_MISMATCH' {
        Invoke-TaskDiskExpansionDeleteBackup @{
            vmId=$d.vmId; backupPath=$bakPath; expectedRecordId=$le1.recordId; expectedDiskId=$le1.diskId;
            expectedFrom=$le1.from; expectedTo=$le1.to; expectedCompletedUtc=$le1.completedUtc;
            expectedFsVolumeSerial=$le1.backupFsVolumeSerial; expectedFsFileId=$le1.backupFsFileId; expectedHeaderSha256=$le1.backupHeaderSha256
        }
    }
    Assert ([IO.File]::Exists($bakPath)) 'file deleted by stale record confirmation request'
}
Check 'expand-backup-cleanup-rejects-replaced-or-modified-file-at-same-path' {
    $d.backupPath=''; $d.autoBackup=$true; $d.backupDirectory=''; $script:free=150GB
    $res=Apply
    $bakPath=$res.backupPath
    $le=(Get-DiskExpansionReport (Get-DiskExpansionTarget $d) $d).lastExpansion
    # Replace the file at the exact same path with a different VHDX (simulating swap during confirmation window).
    [IO.File]::Delete($bakPath)
    [IO.File]::WriteAllText($bakPath,'DIFFERENT_REPLACEMENT_VHDX_CONTENT_MUST_NOT_BE_DELETED')
    $replacementHash=(Get-FileHash -LiteralPath $bakPath -Algorithm SHA256).Hash
    $rep=Get-DiskExpansionReport (Get-DiskExpansionTarget $d) $d
    Assert (-not $rep.lastExpansion.backupCleanupEligible) 'replaced file falsely marked eligible'
    Reject 'EXPAND_BACKUP_CLEANUP_MISMATCH' {
        Invoke-TaskDiskExpansionDeleteBackup @{
            vmId=$d.vmId; backupPath=$bakPath; expectedRecordId=$le.recordId; expectedDiskId=$le.diskId;
            expectedFrom=$le.from; expectedTo=$le.to; expectedCompletedUtc=$le.completedUtc;
            expectedFsVolumeSerial=$le.backupFsVolumeSerial; expectedFsFileId=$le.backupFsFileId; expectedHeaderSha256=$le.backupHeaderSha256
        }
    }
    Assert ([IO.File]::Exists($bakPath) -and (Get-FileHash -LiteralPath $bakPath -Algorithm SHA256).Hash -eq $replacementHash) 'replacement file was deleted or altered'
}
Check 'expand-backup-cleanup-blocks-legacy-missing-identity-and-referenced-or-attached-backup' {
    $d.backupPath=''; $d.autoBackup=$true; $d.backupDirectory=''; $script:free=150GB
    $res=Apply
    $bakPath=$res.backupPath
    $bakHash=(Get-FileHash -LiteralPath $bakPath -Algorithm SHA256).Hash
    $le=(Get-DiskExpansionReport (Get-DiskExpansionTarget $d) $d).lastExpansion
    $req=@{
        vmId=$d.vmId; backupPath=$bakPath; expectedRecordId=$le.recordId; expectedDiskId=$le.diskId;
        expectedFrom=$le.from; expectedTo=$le.to; expectedCompletedUtc=$le.completedUtc;
        expectedFsVolumeSerial=$le.backupFsVolumeSerial; expectedFsFileId=$le.backupFsFileId; expectedHeaderSha256=$le.backupHeaderSha256
    }
    # 1. Referenced by a VM or snapshot -> blocked & preserved.
    $script:backupRefPath=$bakPath
    $repRef=Get-DiskExpansionReport (Get-DiskExpansionTarget $d) $d
    Assert (-not $repRef.lastExpansion.backupCleanupEligible) 'referenced backup falsely marked eligible'
    Reject 'EXPAND_BACKUP_CLEANUP_REFERENCED' { Invoke-TaskDiskExpansionDeleteBackup $req }
    Assert ([IO.File]::Exists($bakPath) -and (Get-FileHash -LiteralPath $bakPath -Algorithm SHA256).Hash -eq $bakHash) 'referenced backup was deleted'
    $script:backupRefPath=''
    # 2. Attached VHDX -> blocked & preserved.
    $script:backupAttached=$true
    $repAtt=Get-DiskExpansionReport (Get-DiskExpansionTarget $d) $d
    Assert (-not $repAtt.lastExpansion.backupCleanupEligible) 'attached backup falsely marked eligible'
    Reject 'EXPAND_BACKUP_CLEANUP_REFERENCED' { Invoke-TaskDiskExpansionDeleteBackup $req }
    Assert ([IO.File]::Exists($bakPath) -and (Get-FileHash -LiteralPath $bakPath -Algorithm SHA256).Hash -eq $bakHash) 'attached backup was deleted'
    $script:backupAttached=$false
    # 3. Legacy record missing fsVolumeSerial / fsFileId -> keep path display, disable cleanup & reject.
    $c=Read-C; $null=$c.lastDiskExpansion.backupIdentity.Remove('fsFileId'); $c | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $journal
    $repLegFs=Get-DiskExpansionReport (Get-DiskExpansionTarget $d) $d
    Assert (-not $repLegFs.lastExpansion.backupCleanupEligible -and $repLegFs.lastExpansion.backupPath -eq $bakPath) 'legacy record missing fsFileId must disable cleanup'
    Reject 'EXPAND_BACKUP_CLEANUP_BLOCKED' { Invoke-TaskDiskExpansionDeleteBackup $req }
    Assert ([IO.File]::Exists($bakPath) -and (Get-FileHash -LiteralPath $bakPath -Algorithm SHA256).Hash -eq $bakHash) 'legacy missing-fsFileId backup was deleted'
    # 4. Legacy record without backupIdentity (path-only) -> not eligible, blocked & preserved.
    $c=Read-C; $null=$c.lastDiskExpansion.Remove('backupIdentity'); $c | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $journal
    $repLeg=Get-DiskExpansionReport (Get-DiskExpansionTarget $d) $d
    Assert (-not $repLeg.lastExpansion.backupCleanupEligible -and $repLeg.lastExpansion.backupPath -eq $bakPath) 'legacy path-only record must keep path display but disable cleanup'
    Reject 'EXPAND_BACKUP_CLEANUP_BLOCKED' { Invoke-TaskDiskExpansionDeleteBackup $req }
    Assert ([IO.File]::Exists($bakPath) -and (Get-FileHash -LiteralPath $bakPath -Algorithm SHA256).Hash -eq $bakHash) 'legacy path-only backup was deleted'
}
Check 'expand-guest-scriptblock-skips-resize-partition-when-already-reached' {
    # Run the real production guest scriptblock with mocked storage cmdlets to prove Resize-Partition is not invoked when C: already reached target.
    $script:realResizeCalls=0
    $guestDiskGuid='23c3d2a7-5856-42ab-a790-e3319046f34e'
    $plan=@{from=80GB;to=120GB;guestDiskId=$guestDiskGuid;partitionNumber=3;partitionOffset=278MB;partitionBytes=(80GB-280MB)}
    $cPart=[pscustomobject]@{DiskNumber=0;PartitionNumber=3;Offset=278MB;Size=(120GB-280MB);IsBoot=$true;IsReadOnly=$false;GptType='{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}'}
    $efiPart=[pscustomobject]@{DiskNumber=0;PartitionNumber=1;Offset=1MB;Size=260MB;IsBoot=$false;IsReadOnly=$false;GptType='{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}'}
    $msrPart=[pscustomobject]@{DiskNumber=0;PartitionNumber=2;Offset=261MB;Size=16MB;IsBoot=$false;IsReadOnly=$false;GptType='{e3c9e316-0b5c-4db8-817d-f92df00215ae}'}
    function Get-Partition($DriveLetter,$DiskNumber){ if($DriveLetter -eq 'C'){return $cPart}; return @($efiPart,$msrPart,$cPart) }
    function Get-Disk($Number){ [pscustomobject]@{Number=0;Size=120GB;PartitionStyle='GPT';IsBoot=$true;IsSystem=$true;IsOffline=$false;IsReadOnly=$false;Guid=$guestDiskGuid} }
    function Get-Volume($DriveLetter){ [pscustomobject]@{FileSystem='NTFS';HealthStatus='Healthy';Size=(120GB-280MB)} }
    function Get-CimInstance($Namespace,$ClassName,$Filter){ [pscustomobject]@{DriveLetter='C:'} }
    function Invoke-CimMethod($InputObject,$MethodName,$Arguments){ [pscustomobject]@{ReturnValue=0;ConversionStatus=0} }
    # Even with tiny 1 MB alignment slack above current size (Offset+SizeMax = 120GB-1MB, within 16MB GPT tail), alreadyReached must skip Resize-Partition!
    function Get-PartitionSupportedSize($DiskNumber,$PartitionNumber){ [pscustomobject]@{SizeMin=40GB;SizeMax=(120GB-279MB)} }
    function Resize-Partition($DiskNumber,$PartitionNumber,$Size,[switch]$Confirm){ $script:realResizeCalls++ }
    $out=& $guestScriptBlock 120GB $plan $true $false
    Assert ($realResizeCalls -eq 0 -and $out.volumeBytes -eq (120GB-280MB) -and $out.partitionBytes -eq (120GB-280MB)) 'Resize-Partition was called even though C: already reached target'
}
Check 'expand-lost-response-after-commit-surfaces-committed-record-on-readback' {
    # Simulate committed expansion whose success response was lost before reaching UI.
    $null=Apply
    $report=Get-DiskExpansionReport (Get-DiskExpansionTarget $d) $d
    Assert (-not $report.pending -and -not $report.volumePending -and $report.vhdBytes -eq 120GB -and $report.confirmedDiskBytes -eq 120GB)
    Assert ($null -ne $report.lastExpansion -and $report.lastExpansion.vmId -eq [string]$vm.Id -and $report.lastExpansion.diskPath -eq $d.diskPath -and
        $report.lastExpansion.diskId -eq $d.diskId -and $report.lastExpansion.from -eq 80GB -and $report.lastExpansion.to -eq 120GB -and
        $report.lastExpansion.prePartitionBytes -eq (80GB-300MB) -and $report.lastExpansion.partitionBytes -gt 119GB -and $report.lastExpansion.volumeBytes -gt 119GB)
    Assert ($report.guestVolumeKnown -and $report.guestVolumeBytes -gt 119GB) 'live readback should also measure expanded C:'
    # If read-only probe later reports EXPAND_LAYOUT, committed record must stay intact while surfacing EXPAND_LAYOUT blocker.
    $script:failure='layout'
    $layoutReport=Get-DiskExpansionReport (Get-DiskExpansionTarget $d) $d
    Assert ($null -ne $layoutReport.lastExpansion -and -not $layoutReport.guestVolumeKnown -and $layoutReport.guestBlocker -eq 'EXPAND_LAYOUT') 'layout failure must keep lastExpansion and surface EXPAND_LAYOUT'
    $script:failure=''
    # Legacy checkpoint without lastDiskExpansion must still load cleanly.
    $c=Read-C; $null=$c.Remove('lastDiskExpansion'); $c | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $journal
    $legacy=Get-DiskExpansionReport (Get-DiskExpansionTarget $d) $d
    Assert ($null -eq $legacy.lastExpansion -and $legacy.confirmedDiskBytes -eq 120GB -and (Get-WindowsInstallProbe $vm) -eq 'ready')
}
Check 'expand-journal-before-vhd-retries-same-target' {
    $script:failure='before-vhd';Reject 'EXPAND_VHD' {Apply};No-Vhd-Edit
    Assert ((Read-C).diskExpansion.stage -eq 'prepared' -and (Get-WindowsInstallProbe $vm) -eq 'ready')
    $script:failure='';$null=Apply;Assert ($mutations -eq 1)
}
Check 'expand-off-vm-restores-power-state-after-success' {
    $vm.State='Off';$d.initialState='Off';$d.leaveOff=$true
    $r=Apply;Assert ($r.state -eq 'Off' -and $starts -eq 2 -and $stops -eq 2 -and $mutations -eq 1)
    # Read-only readback while VM stays Off must expose persisted prePartitionBytes/partitionBytes/volumeBytes with no guest blocker.
    $offReport=Get-DiskExpansionReport (Get-DiskExpansionTarget $d) $d
    Assert ($offReport.state -eq 'Off' -and -not $offReport.guestVolumeKnown -and $offReport.guestBlocker -eq '' -and
        $null -ne $offReport.lastExpansion -and $offReport.lastExpansion.prePartitionBytes -eq (80GB-300MB) -and
        $offReport.lastExpansion.partitionBytes -gt 119GB -and $offReport.lastExpansion.volumeBytes -gt 119GB)
}
Check 'expand-off-vm-preflight-layout-rejected-without-writing' {
    $vm.State='Off';$d.initialState='Off';$d.leaveOff=$true;$script:failure='layout'
    Reject 'EXPAND_LAYOUT' {Apply};No-Vhd-Edit;Assert ($vm.State -eq 'Off')
}
[IO.Directory]::CreateDirectory($OutputDirectory) | Out-Null
@{passed=@($rows|Where-Object passed).Count;failed=@($rows|Where-Object { -not $_.passed }).Count;checks=$rows} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'hyperv-disk-expansion-tests.json') -Encoding utf8NoBOM
Write-Output ("Hyper-V disk expansion passed={0} failed={1}" -f @($rows|Where-Object passed).Count, @($rows|Where-Object { -not $_.passed }).Count)
$rows | Where-Object { -not $_.passed } | Format-List
if(@($rows|Where-Object { -not $_.passed }).Count){exit 1}
