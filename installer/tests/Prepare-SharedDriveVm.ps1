#requires -Version 7.0
param(
    [Parameter(Mandatory)][string]$TestRoot,
    [Parameter(Mandatory)][string]$iso,
    [Parameter(Mandatory)][string]$pwshZip
)
$ErrorActionPreference='Stop'
$vmName='Claudome-052-TestA'
$diskPath=Join-Path $TestRoot 'TestA\system.vhdx'
$project=Split-Path $PSScriptRoot
$mounted=$null;$isoMounted=$false
New-Item -ItemType Directory -Path $TestRoot -Force|Out-Null
Start-Transcript -Path (Join-Path $TestRoot 'prepare-vm.log') -Append|Out-Null
try{
 if(Get-VM -Name $vmName -ErrorAction SilentlyContinue){throw 'TEST_VM_ALREADY_EXISTS'}
 if(Test-Path -LiteralPath $diskPath){throw 'TEST_DISK_ALREADY_EXISTS'}
 $sec=[Security.AccessControl.DirectorySecurity]::new();$sec.SetAccessRuleProtection($true,$false)
 foreach($sid in @([Security.Principal.WindowsIdentity]::GetCurrent().User,[Security.Principal.SecurityIdentifier]::new('S-1-5-18'))){$sec.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))}
 Set-Acl -LiteralPath $TestRoot -AclObject $sec
 $password='Claudome!'+[guid]::NewGuid().ToString('N')
 $cred=[pscredential]::new('ClaudeTest',(ConvertTo-SecureString $password -AsPlainText -Force))
 $cred|Export-Clixml -LiteralPath (Join-Path $TestRoot 'test-credential.clixml')
 New-Item -ItemType Directory -Path (Split-Path $diskPath)|Out-Null
 $null=New-VHD -Path $diskPath -SizeBytes 48GB -Dynamic
 $mounted=Mount-VHD -Path $diskPath -Passthru
 $disk=$mounted|Get-Disk
 if($disk.PartitionStyle -ne 'RAW' -or $disk.IsBoot -or $disk.IsSystem){throw 'TEST_DISK_SCOPE'}
 $disk|Initialize-Disk -PartitionStyle GPT
 $efi=New-Partition -DiskNumber $disk.Number -Size 260MB -GptType '{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}' -AssignDriveLetter
 $efi|Format-Volume -FileSystem FAT32 -Confirm:$false|Out-Null
 $null=New-Partition -DiskNumber $disk.Number -Size 128MB -GptType '{e3c9e316-0b5c-4db8-817d-f92df00215ae}'
 $windows=New-Partition -DiskNumber $disk.Number -UseMaximumSize -AssignDriveLetter
 $windows|Format-Volume -FileSystem NTFS -Confirm:$false|Out-Null
 $vol="$($windows.DriveLetter):\";$boot="$($efi.DriveLetter):"
 $existing=Get-DiskImage -ImagePath $iso
 if(-not $existing.Attached){$null=Mount-DiskImage -ImagePath $iso;$isoMounted=$true}
 $isoDrive=(Get-DiskImage -ImagePath $iso|Get-Volume).DriveLetter
 $wim="$($isoDrive):\sources\install.wim"
 if(-not(Test-Path -LiteralPath $wim)){$wim="$($isoDrive):\sources\install.esd"}
 $images=Get-WindowsImage -ImagePath $wim
 $image=$images|Where-Object ImageName -match 'Pro$|专业版'|Select-Object -First 1
 if(-not $image){$image=$images|Select-Object -First 1}
 Write-Output "Applying image index $($image.ImageIndex) to independent test VHD"
 $null=Expand-WindowsImage -ImagePath $wim -Index $image.ImageIndex -ApplyPath $vol
 $bootstrap=Join-Path $vol 'ProgramData\ClaudeBootstrap'
 New-Item -ItemType Directory -Path (Join-Path $bootstrap 'pwsh') -Force|Out-Null
 $catalog=Get-Content -LiteralPath (Join-Path $project 'ClaudeSetup\Resources\catalog.json') -Raw|ConvertFrom-Json
 $expected=($catalog|Where-Object Id -eq 'pwsh').Sha256
 if((Get-FileHash -LiteralPath $pwshZip).Hash -ne $expected){throw 'PWSH_HASH_MISMATCH'}
 Expand-Archive -LiteralPath $pwshZip -DestinationPath (Join-Path $bootstrap 'pwsh')
 Copy-Item -LiteralPath (Join-Path $project 'ClaudeSetup\Guest\HyperVInitialize.ps1') -Destination (Join-Path $bootstrap 'Initialize.ps1')
 $tokens=$null;$errors=$null
 $ast=[Management.Automation.Language.Parser]::ParseFile((Join-Path $project 'ClaudeSetup\Guest\HyperVWorker.ps1'),[ref]$tokens,[ref]$errors)
 $fn=$ast.FindAll({param($n)$n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'New-HyperVUnattendXml'},$true)|Select-Object -First 1
 Invoke-Expression $fn.Extent.Text
 $xml=New-HyperVUnattendXml 'ClaudeTest' $password '稍后配置' '' 'zh-CN'
 $panther=Join-Path $vol 'Windows\Panther';New-Item -ItemType Directory -Path $panther -Force|Out-Null
 [IO.File]::WriteAllText((Join-Path $panther 'unattend.xml'),$xml,[Text.UTF8Encoding]::new($false))
 & (Join-Path $vol 'Windows\System32\bcdboot.exe') (Join-Path $vol 'Windows') /s $boot /f UEFI
 if($LASTEXITCODE -ne 0){throw 'BCDBOOT_FAILED'}
 Dismount-VHD -Path $diskPath;$mounted=$null
 $vm=New-VM -Name $vmName -Generation 2 -MemoryStartupBytes 4GB -VHDPath $diskPath -Path (Join-Path $TestRoot 'TestA')
 Get-VMNetworkAdapter -VM $vm|Remove-VMNetworkAdapter
 Set-VM -VM $vm -AutomaticCheckpointsEnabled $false -CheckpointType Disabled
 Set-VMProcessor -VM $vm -Count 2
 $null=Set-VMKeyProtector -VM $vm -NewLocalKeyProtector
 Enable-VMTPM -VM $vm
 $mounted=Mount-VHD -Path $diskPath -Passthru
 $winVol=($mounted|Get-Disk|Get-Partition|Where-Object Size -gt 10GB|Get-Volume).DriveLetter
 $workspace=[guid]::NewGuid().ToString('N')
 @{vmId=$vm.Id.ToString('D');workspaceId=$workspace}|ConvertTo-Json|Set-Content -LiteralPath "$($winVol):\ProgramData\ClaudeBootstrap\identity.json" -Encoding utf8
 Dismount-VHD -Path $diskPath;$mounted=$null
 @{vmName=$vmName;vmId=$vm.Id.ToString('D');workspaceId=$workspace;diskPath=$diskPath;user='ClaudeTest'}|ConvertTo-Json|Set-Content -LiteralPath (Join-Path $TestRoot 'test-vm.json') -Encoding utf8
 Start-VM -VM $vm
 Write-Output 'Independent no-network VM started; existing daily VM unchanged.'
}catch{Write-Error $_;exit 1}finally{
 if($mounted){Dismount-VHD -Path $diskPath -ErrorAction Continue}
 if($isoMounted){Dismount-DiskImage -ImagePath $iso -ErrorAction Continue}
 Stop-Transcript|Out-Null
}
