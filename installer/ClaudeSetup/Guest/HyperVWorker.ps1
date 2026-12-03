#requires -Version 7.0
param([string]$PipeName='',[switch]$ProbeGuestStatus,[string]$SpawnerPipeName='',[string]$RecoveryPipeName='',[switch]$SpawnerOnly)
$ErrorActionPreference='Stop';$ProgressPreference='SilentlyContinue'
$script:supervisedChildren=[Collections.Concurrent.ConcurrentDictionary[int,Diagnostics.Process]]::new()
$script:sharedState=[Collections.Concurrent.ConcurrentDictionary[string,string]]::new()
$script:recoveryStop=[ref]$false
$script:recoveryPs=$null
$script:recoveryHandle=$null
$script:workerScriptPath=$PSCommandPath
function Register-SupervisedChild([Diagnostics.Process]$Process) {
    if($null -eq $Process){return}
    $script:supervisedChildren[$Process.Id]=$Process
}
function Unregister-SupervisedChild([int]$ProcessId) {
    $removed=$null
    [void]$script:supervisedChildren.TryRemove($ProcessId,[ref]$removed)
}
function Stop-SupervisedChildren {
    foreach($childPid in @($script:supervisedChildren.Keys)) {
        $proc=$null
        if($script:supervisedChildren.TryRemove($childPid,[ref]$proc) -and $proc) {
            try { if(-not $proc.HasExited){ $proc.Kill($true); $null=$proc.WaitForExit(1500) } } catch { }
            try { $proc.Dispose() } catch { }
        }
    }
}
if(-not $ProbeGuestStatus) {
    if($PipeName -notmatch '^ClaudeSetup-[a-f0-9]{32}$'){exit 1}
    if($SpawnerPipeName) {
        if($SpawnerOnly -or $SpawnerPipeName -notmatch '^ClaudeSetup-[a-f0-9]{32}$'){exit 1}
        try {
            $spStart=[Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME 'pwsh.exe'))
            $spStart.UseShellExecute=$false;$spStart.CreateNoWindow=$true
            foreach($a in @('-NoLogo','-NoProfile','-File',$PSCommandPath,'-PipeName',$SpawnerPipeName,'-SpawnerOnly')){$spStart.ArgumentList.Add($a)}
            $spProc=[Diagnostics.Process]::Start($spStart)
            if($spProc){Register-SupervisedChild $spProc}
        } catch { }
    }
    if($RecoveryPipeName) {
        if($SpawnerOnly -or $RecoveryPipeName -notmatch '^ClaudeSetup-[a-f0-9]{32}$'){exit 1}
        try {
            $script:recoveryPs=[powershell]::Create()
            $null=$script:recoveryPs.AddScript({
                param($recPipeName,$workerPath,$psHomePath,$childMap,$shared,$stopRef)
                $ErrorActionPreference='Stop'
                while(-not $stopRef.Value) {
                    $rp=$null;$rr=$null;$rw=$null
                    try {
                        $rp=[IO.Pipes.NamedPipeClientStream]::new('.',$recPipeName,[IO.Pipes.PipeDirection]::InOut,[IO.Pipes.PipeOptions]::None,[Security.Principal.TokenImpersonationLevel]::Identification)
                        $rp.Connect(500)
                        $rr=[IO.StreamReader]::new($rp,[Text.Encoding]::UTF8,$false,4096,$true)
                        $rw=[IO.StreamWriter]::new($rp,[Text.UTF8Encoding]::new($false),4096,$true);$rw.AutoFlush=$true
                        while(-not $stopRef.Value -and $null -ne ($rl=$rr.ReadLine())) {
                            $req=$null
                            $resp=@{ok=$false;value='';code='HYPERV_STEP_FAILED'}
                            try {
                                $req=$rl | ConvertFrom-Json
                                $rd=$req.data
                                if($req.operation -eq 'exit'){break}
                                if($req.operation -eq 'init') {
                                    $resp=@{ok=$true;value='initialized';code='OK'}
                                } elseif($req.operation -eq 'launch-verifier') {
                                    $rootVal=''
                                    if(-not $shared.TryGetValue('root',[ref]$rootVal) -or -not $rootVal){throw 'VM_SCOPE'}
                                    if(([string]$rd.pipeName) -notmatch '^ClaudeSetup-[a-f0-9]{32}$'){throw 'VM_SCOPE'}
                                    $parentDir=[IO.Path]::GetFullPath((Join-Path $rootVal 'private')).TrimEnd('\')+'\'
                                    $fullScript=[IO.Path]::GetFullPath([string]$rd.scriptPath)
                                    if(-not $fullScript.StartsWith($parentDir,[StringComparison]::OrdinalIgnoreCase)){throw 'VM_SCOPE'}
                                    $part=$fullScript
                                    while($part){if((Test-Path -LiteralPath $part) -and ((Get-Item -LiteralPath $part -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'VM_SCOPE'};$part=[IO.Path]::GetDirectoryName($part)}
                                    if((Get-FileHash -LiteralPath $fullScript -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $workerPath -Algorithm SHA256).Hash){throw 'VM_SCOPE'}
                                    $si=[Diagnostics.ProcessStartInfo]::new((Join-Path $psHomePath 'pwsh.exe'))
                                    $si.UseShellExecute=$false;$si.CreateNoWindow=$true
                                    $childArgs=@('-NoLogo','-NoProfile','-File',$fullScript,'-PipeName',[string]$rd.pipeName,'-SpawnerOnly')
                                    foreach($ca in $childArgs){$si.ArgumentList.Add($ca)}
                                    $cp=[Diagnostics.Process]::Start($si)
                                    if($cp){$childMap[$cp.Id]=$cp}
                                    $resp=@{ok=$true;value=[string]$cp.Id;code='OK'}
                                } else {
                                    throw 'UNSUPPORTED_OPERATION'
                                }
                            } catch {
                                $code=$_.Exception.Message
                                if($code -notin @('VM_SCOPE','UNSUPPORTED_OPERATION')){$code='HYPERV_STEP_FAILED'}
                                $resp=@{ok=$false;value='';code=$code}
                            }
                            if($null -ne $req -and $null -ne $req.id -and [string]$req.id -ne ''){$resp['id']=[string]$req.id}
                            $rw.WriteLine(($resp | ConvertTo-Json -Compress -Depth 4))
                        }
                    } catch {
                        if(-not $stopRef.Value){Start-Sleep -Milliseconds 120}
                    } finally {
                        if($rw){try{$rw.Dispose()}catch{}}
                        if($rr){try{$rr.Dispose()}catch{}}
                        if($rp){try{$rp.Dispose()}catch{}}
                    }
                }
            }).AddArgument($RecoveryPipeName).AddArgument($PSCommandPath).AddArgument($PSHOME).AddArgument($script:supervisedChildren).AddArgument($script:sharedState).AddArgument($script:recoveryStop)
            $script:recoveryHandle=$script:recoveryPs.BeginInvoke()
        } catch { }
    }
    $pipe=[IO.Pipes.NamedPipeClientStream]::new('.',$PipeName,[IO.Pipes.PipeDirection]::InOut,[IO.Pipes.PipeOptions]::None,[Security.Principal.TokenImpersonationLevel]::Identification)
    $pipe.Connect(180000)
    $reader=[IO.StreamReader]::new($pipe,[Text.Encoding]::UTF8,$false,4096,$true)
    $writer=[IO.StreamWriter]::new($pipe,[Text.UTF8Encoding]::new($false),4096,$true);$writer.AutoFlush=$true
}
$o=$null;$verificationOnly=$false;$displayOnly=$false;$spawnerOnly=[bool]$SpawnerOnly
function Assert-LocalPath([string]$Path,[string]$Parent) {
    $full=[IO.Path]::GetFullPath($Path);$base=[IO.Path]::GetFullPath($Parent).TrimEnd('\')+'\'
    if(-not $full.StartsWith($base,[StringComparison]::OrdinalIgnoreCase)){throw 'VM_SCOPE'}
    $part=$full
    while($part){if((Test-Path -LiteralPath $part) -and ((Get-Item -LiteralPath $part -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'VM_SCOPE'};$part=[IO.Path]::GetDirectoryName($part)}
    return $full
}
function Target-VM($Data) {
    if(-not $Data.vmId){throw 'VM_SCOPE'}
    $vm=Get-VM -Id ([guid]$Data.vmId)
    $expected=Join-Path $o.Root ('machines\'+$o.VmName)
    $actual=[IO.Path]::GetFullPath($vm.Path).TrimEnd('\');$base=[IO.Path]::GetFullPath($expected).TrimEnd('\')
    if($vm.Name -ne $o.VmName -or ($actual -ne $base -and -not $actual.StartsWith($base+'\',[StringComparison]::OrdinalIgnoreCase))){throw 'VM_SCOPE'}
    $null=Assert-LocalPath (Join-Path $actual 'scope-check') $expected
    return $vm
}
function Test-OwnedVmMarker([string]$MarkerPath,[string]$WorkspaceId,[string]$VmName) {
    if(-not [IO.File]::Exists($MarkerPath)){return $false}
    try {
        $marker=[IO.File]::ReadAllText($MarkerPath) | ConvertFrom-Json -AsHashtable
        return ($marker.schema -eq 1 -and [string]$marker.workspaceId -eq $WorkspaceId -and [string]$marker.vmName -eq $VmName)
    } catch { return $false }
}
function Save-OwnedVmMarker([string]$MarkerPath,[string]$WorkspaceId,[string]$VmName,[string]$VmId='',[hashtable]$VideoState=$null) {
    $parent=[IO.Path]::GetDirectoryName($MarkerPath)
    $null=Assert-LocalPath $MarkerPath $parent
    $tmp=$MarkerPath+'.new'
    $doc=[ordered]@{schema=1;workspaceId=$WorkspaceId;vmName=$VmName;vmId=$VmId}
    if($VideoState){
        $doc['defaultVideo']=$VideoState
    }
    $json=$doc | ConvertTo-Json -Compress -Depth 4
    [IO.File]::WriteAllText($tmp,$json,[Text.UTF8Encoding]::new($false))
    [IO.File]::Move($tmp,$MarkerPath,$true)
}
function Set-NewTaskVmDefaultVideo($Vm,[int]$Width=1920,[int]$Height=1080) {
    $result=[ordered]@{requested="${Width}x${Height}";applied='';resolutionType='';verified=$false}
    if(-not $Vm -or -not (Get-Command Set-VMVideo -ErrorAction SilentlyContinue)){return $result}
    try {
        Set-VMVideo -VM $Vm -HorizontalResolution $Width -VerticalResolution $Height -ResolutionType Maximum -ErrorAction Stop
        $video=Get-VMVideo -VM $Vm -ErrorAction Stop
        $actualW=[int]$video.HorizontalResolution
        $actualH=[int]$video.VerticalResolution
        $actualType=[string]$video.ResolutionType
        $result['applied']="${actualW}x${actualH}"
        $result['resolutionType']=$actualType
        $result['verified']=$actualType -eq 'Maximum' -and $actualW -eq $Width -and $actualH -eq $Height
    } catch {
        $result['verified']=$false
    }
    return $result
}
function Resolve-OrCreateTaskVm($Data) {
    if($Data.vmId){return [string](Target-VM $Data).Id}
    $path=Assert-LocalPath (Join-Path $o.Root ('machines\'+$o.VmName)) $o.Root
    $marker=Assert-LocalPath (Join-Path $path '.claude-hyperv-owner.json') $path
    $existingVm=Get-VM -Name $o.VmName -ErrorAction SilentlyContinue
    $pathExists=[IO.Directory]::Exists($path) -or [IO.File]::Exists($path)
    if($existingVm) {
        $existingPath=[IO.Path]::GetFullPath([string]$existingVm.Path).TrimEnd('\')
        $expectedPath=[IO.Path]::GetFullPath($path).TrimEnd('\')
        if(($existingPath -eq $expectedPath -or $existingPath.StartsWith($expectedPath+'\',[StringComparison]::OrdinalIgnoreCase)) -and
            (Test-OwnedVmMarker $marker ([string]$o.WorkspaceId) ([string]$o.VmName))) {
            Get-VMNetworkAdapter -VM $existingVm | Remove-VMNetworkAdapter
            Save-OwnedVmMarker $marker ([string]$o.WorkspaceId) ([string]$o.VmName) ([string]$existingVm.Id)
            return [string]$existingVm.Id
        }
        throw 'VM_COLLISION'
    }
    if($pathExists) {
        $owned=([IO.Directory]::Exists($path)) -and (Test-OwnedVmMarker $marker ([string]$o.WorkspaceId) ([string]$o.VmName))
        $others=if([IO.Directory]::Exists($path)){@([IO.Directory]::GetFileSystemEntries($path) | Where-Object { [IO.Path]::GetFileName($_) -notin @('.claude-hyperv-owner.json','.claude-hyperv-owner.json.new') })}else{@('file')}
        if(-not $owned -or $others.Count -gt 0){throw 'VM_COLLISION'}
    } else {
        [void][IO.Directory]::CreateDirectory($path)
    }
    $videoWidth=[int]$Data.videoLimitWidth
    if($videoWidth -eq 0){$videoWidth=1920}
    if($videoWidth -notin @(1920,2560,3840)){throw 'DISPLAY_TIER_INVALID'}
    $videoHeight=[int]($videoWidth*9/16)
    Save-OwnedVmMarker $marker ([string]$o.WorkspaceId) ([string]$o.VmName) ''
    $vm=New-VM -Name $o.VmName -Path $path -Generation 2 -MemoryStartupBytes ([long]$o.MemoryMb*1MB) -NoVHD
    Get-VMNetworkAdapter -VM $vm | Remove-VMNetworkAdapter
    $videoState=Set-NewTaskVmDefaultVideo $vm $videoWidth $videoHeight
    Save-OwnedVmMarker $marker ([string]$o.WorkspaceId) ([string]$o.VmName) ([string]$vm.Id) $videoState
    return [string]$vm.Id
}
function Test-VMKeyProtectorPresent($Vm) {
    $protector=Get-VMKeyProtector -VM $Vm
    if($null -eq $protector){return $false}
    if($protector -is [byte[]]){
        if($protector.Length -eq 0){return $false}
        # Real Hyper-V VMs without a key protector emit a 4-byte empty header (00-00-00-04).
        if($protector.Length -eq 4 -and $protector[0] -eq 0 -and $protector[1] -eq 0 -and $protector[2] -eq 0 -and $protector[3] -in @(0, 4)){return $false}
        return $true
    }
    if($protector -is [System.Collections.ICollection]){
        if($protector.Count -eq 0){return $false}
        if($protector.Count -eq 1 -and $protector[0] -is [byte[]]){
            $inner=[byte[]]$protector[0]
            if($inner.Length -eq 0){return $false}
            if($inner.Length -eq 4 -and $inner[0] -eq 0 -and $inner[1] -eq 0 -and $inner[2] -eq 0 -and $inner[3] -in @(0, 4)){return $false}
        }
        return $true
    }
    return $true
}
function Enable-TaskVirtualTpm($Vm) {
    if((Get-VMSecurity -VM $Vm).TpmEnabled){return}
    try{$present=Test-VMKeyProtectorPresent $Vm}catch{Save-HyperVErrorContext $_;throw 'VM_KEY_PROTECTOR_READ_FAILED'}
    if(-not $present){
        try{
            Set-VMKeyProtector -VM $Vm -NewLocalKeyProtector
            if(-not(Test-VMKeyProtectorPresent $Vm)){throw 'VM_KEY_PROTECTOR_SETUP_FAILED'}
        }catch{Save-HyperVErrorContext $_;throw 'VM_KEY_PROTECTOR_SETUP_FAILED'}
    }
    $script:tpmErrorHResult = $null
    try { Enable-VMTPM -VM $Vm }
    catch { Save-HyperVErrorContext $_;$script:tpmErrorHResult = [int]$_.Exception.GetBaseException().HResult; throw 'VM_TPM_ENABLE_FAILED' }
}
function Guest-Session($Data,[switch]$Default) {
    $vm=Target-VM $Data
    $cred=[pscredential]::new([string]$o.UserName,(ConvertTo-SecureString -String ([string]$Data.password) -AsPlainText -Force))
    if ($Default) { return New-PSSession -VMId $vm.Id -Credential $cred -ErrorAction Stop }
    New-PSSession -VMId $vm.Id -Credential $cred -ConfigurationName 'PowerShell.7' -ErrorAction Stop
}
function Get-TaskGpuEvaluation($Vm = $null) {
    $vmReasons = [Collections.Generic.List[string]]::new()
    $vmEligible = $true
    if ($null -ne $Vm) {
        if ($Vm.Generation -ne 2) { $vmReasons.Add('GPU_VM_NOT_GEN2') }
        if (@(Get-VMNetworkAdapter -VM $Vm -ErrorAction Stop).Count -ne 0) { $vmReasons.Add('GPU_VM_HAS_NIC') }
        $vmEligible = ($vmReasons.Count -eq 0)
    }
    $hasHostCmd = [bool](Get-Command Get-VMHostPartitionableGpu -ErrorAction SilentlyContinue)
    $hasAdapterCmd = [bool](Get-Command Get-VMGpuPartitionAdapter -ErrorAction SilentlyContinue)
    $commandAvailable = ($hasHostCmd -and $hasAdapterCmd)
    $eligible = [Collections.Generic.List[object]]::new()
    $skipped = [Collections.Generic.List[hashtable]]::new()
    $partitionableCount = 0
    $enumeratedCount = 0
    $nvidiaCount = 0
    $hostQueryFailed = $false

    if ($commandAvailable) {
        $partitions = @()
        try {
            $partitions = @(Get-VMHostPartitionableGpu -ErrorAction Stop)
            $partitionableCount = $partitions.Count
        } catch {
            $hostQueryFailed = $true
            $skipped.Add(@{ deviceId=''; deviceName=''; code='HOST_GPU_QUERY_FAILED'; detail='枚举宿主机可分区显卡失败' })
        }
        if (-not $hostQueryFailed) {
            $drivers = @()
            try { $drivers = @(Get-CimInstance Win32_PnPSignedDriver -Filter "DeviceClass='DISPLAY'" -ErrorAction Stop) }
            catch {
                $hostQueryFailed = $true
                $skipped.Add(@{ deviceId=''; deviceName=''; code='DRIVER_ENUM_FAILED'; detail='枚举宿主机显示驱动失败' })
            }
            $enumeratedCount = $drivers.Count
            $driverRoot = Join-Path $env:SystemRoot 'System32\DriverStore\FileRepository'
            foreach ($driver in $drivers) {
                $devId = [string]$driver.DeviceID
                $devName = if ($driver.DeviceName) { [string]$driver.DeviceName } else { $devId }
                if ($devId -notlike 'PCI\VEN_10DE&*') {
                    $skipped.Add(@{ deviceId=$devId; deviceName=$devName; code='NON_NVIDIA'; detail='非 NVIDIA 显卡' })
                    continue
                }
                $nvidiaCount++
                if (!$driver.IsSigned) {
                    $skipped.Add(@{ deviceId=$devId; deviceName=$devName; code='UNSIGNED'; detail='未签名显示驱动' })
                    continue
                }
                $gpu = @($partitions | Where-Object {
                    ([string]$_.Name).Replace('#','\').StartsWith(('\\?\' + $devId + '\'), [StringComparison]::OrdinalIgnoreCase)
                })
                if ($gpu.Count -ne 1) {
                    $skipped.Add(@{ deviceId=$devId; deviceName=$devName; code='NOT_PARTITIONABLE'; detail='未在 Hyper-V 可分区 GPU 列表中唯一匹配' })
                    continue
                }
                $serviceName = $null
                try {
                    $serviceName = (Get-PnpDeviceProperty -InstanceId $devId -KeyName DEVPKEY_Device_Service -ErrorAction Stop).Data
                } catch {
                    $skipped.Add(@{ deviceId=$devId; deviceName=$devName; code='PNP_QUERY_FAILED'; detail='设备 PnP 属性查询失败' })
                    continue
                }
                if ($serviceName -ne 'nvlddmkm') {
                    $skipped.Add(@{ deviceId=$devId; deviceName=$devName; code='SERVICE_NOT_NVLDDMKM'; detail=("驱动服务为 {0}，非 nvlddmkm" -f [string]$serviceName) })
                    continue
                }
                try {
                    $service = Get-CimInstance Win32_SystemDriver -Filter "Name='nvlddmkm'" -ErrorAction Stop
                    if (-not $service -or [string]::IsNullOrWhiteSpace([string]$service.PathName)) {
                        $skipped.Add(@{ deviceId=$devId; deviceName=$devName; code='GPU_DRIVER_PATH'; detail='未找到 nvlddmkm 驱动文件路径' })
                        continue
                    }
                    $sys = Assert-LocalPath ([string]$service.PathName) $driverRoot
                    $folder = Split-Path -Parent $sys
                    if ((Split-Path -Parent $folder) -ne $driverRoot -or
                        (Split-Path -Leaf $folder) -notmatch '^nv[a-z0-9_]+\.inf_amd64_[a-f0-9]+$' -or
                        !(Test-Path -LiteralPath $sys -PathType Leaf)) {
                        $skipped.Add(@{ deviceId=$devId; deviceName=$devName; code='GPU_DRIVER_PATH'; detail='NVIDIA 驱动目录不在标准 DriverStore\FileRepository 下或缺少 nvlddmkm.sys' })
                        continue
                    }
                } catch {
                    $skipped.Add(@{ deviceId=$devId; deviceName=$devName; code='GPU_DRIVER_PATH'; detail='NVIDIA 驱动文件路径不在标准 DriverStore\FileRepository 下或核验失败' })
                    continue
                }
                $eligible.Add([pscustomobject]@{ Name=$devName; Path=[string]$gpu[0].Name; Folder=$folder; Sys=$sys })
            }
        }
    }

    $reasonCode = ''
    $reasonDetail = ''
    if (-not $vmEligible) {
        if ($vmReasons.Contains('GPU_VM_NOT_GEN2')) {
            $reasonCode = 'GPU_VM_NOT_GEN2'
            $reasonDetail = '当前虚拟机不是第二代（Gen2）Hyper-V 虚拟机，不支持共享 GPU。'
        } else {
            $reasonCode = 'GPU_VM_HAS_NIC'
            $reasonDetail = '当前虚拟机仍存在普通虚拟网卡，共享 GPU 仅支持无普通虚拟网卡的受控 Hyper-V 虚拟机。'
        }
    } elseif (-not $commandAvailable) {
        $reasonCode = 'GPU_COMMAND_UNAVAILABLE'
        $reasonDetail = '当前宿主机缺少 Hyper-V GPU 分区管理命令（Get-VMHostPartitionableGpu / Get-VMGpuPartitionAdapter），请检查系统版本与 Hyper-V 模块。'
    } elseif ($hostQueryFailed) {
        $reasonCode = 'GPU_HOST_QUERY_FAILED'
        $reasonDetail = '读取宿主机显卡或可分区 GPU 列表失败，请确认管理员权限与 Hyper-V 服务状态后刷新重试。'
    } elseif ($eligible.Count -gt 1) {
        $names = ($eligible | ForEach-Object { $_.Name }) -join '、'
        $reasonCode = 'GPU_MULTIPLE_CANDIDATES'
        $reasonDetail = "检测到 $($eligible.Count) 张满足条件的 NVIDIA 可分区显卡（$names），当前版本仅支持单张目标 NVIDIA 显卡。"
    } elseif ($eligible.Count -eq 0) {
        $driverPathSkips = @($skipped | Where-Object { $_.code -eq 'GPU_DRIVER_PATH' })
        if ($driverPathSkips.Count -gt 0) {
            $reasonCode = 'GPU_DRIVER_PATH'
            $reasonDetail = "检测到可分区 NVIDIA 显卡，但宿主机 nvlddmkm 驱动路径未通过 DriverStore\FileRepository 核验（共检查 $enumeratedCount 个显示设备，可用候选 0 个）。请重新安装标准版 NVIDIA 官方驱动后重试。"
        } elseif ($partitionableCount -eq 0) {
            $reasonCode = 'GPU_NO_PARTITIONABLE'
            $reasonDetail = "宿主机未枚举到可由 Hyper-V 分区的显卡（显示设备 $enumeratedCount 个，NVIDIA $nvidiaCount 个，可分区 0 个）。请确认宿主机显卡与驱动支持 GPU-P。"
        } elseif ($nvidiaCount -eq 0) {
            $reasonCode = 'GPU_NO_NVIDIA'
            $reasonDetail = "宿主机检测到 $partitionableCount 个可分区设备，但未发现已签名的 NVIDIA 显卡（共检查 $enumeratedCount 个显示设备）。当前版本仅支持 NVIDIA 显卡。"
        } else {
            $nvSkips = @($skipped | Where-Object { $_.code -ne 'NON_NVIDIA' } | ForEach-Object {
                if ($_.deviceName) { "$($_.deviceName)：$($_.detail)" } else { $_.detail }
            })
            $skipText = if ($nvSkips.Count -gt 0) { $nvSkips -join '；' } else { '无可用候选' }
            $reasonCode = 'GPU_NO_ELIGIBLE_CANDIDATE'
            $reasonDetail = "宿主机共检查 $enumeratedCount 个显示设备（NVIDIA $nvidiaCount 个，可用候选 0 个），均未通过筛选：$skipText。"
        }
    }

    return [ordered]@{
        vmEligible = $vmEligible
        vmReasons = @($vmReasons)
        commandAvailable = $commandAvailable
        partitionableCount = $partitionableCount
        enumeratedCount = $enumeratedCount
        nvidiaCount = $nvidiaCount
        eligible = @($eligible)
        eligibleCount = $eligible.Count
        skipped = @($skipped)
        reasonCode = $reasonCode
        reasonDetail = $reasonDetail
    }
}
function Get-TaskGpuDevice {
    return @((Get-TaskGpuEvaluation $null).eligible)
}
function Get-TaskGpuMarkerPath($Vm) {
    Assert-LocalPath (Join-Path $Vm.Path '.claudome-gpu.json') $Vm.Path
}
function Read-TaskGpuMarker($Vm, $Adapters) {
    $path = Get-TaskGpuMarkerPath $Vm
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) { return $null }
    $record = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
    if ($record.schema -ne 1 -or $record.vmId -ne [string]$Vm.Id -or $record.workspaceId -ne $o.WorkspaceId -or
        $record.low -lt 0 -or $record.high -lt 0 -or $record.low -gt 4GB -or $record.high -gt 1TB -or
        ($Adapters.Count -gt 0 -and ($Adapters.Count -ne 1 -or !$record.adapterId -or $record.adapterId -ne [string]$Adapters[0].Id))) {
        throw 'GPU_MARKER_MISMATCH'
    }
    return $record
}
function Read-TaskGpuDeviceProblem($Vm, $Data, [string]$Model) {
    if (!$Data.password) { return $null }
    $job = $null
    try {
        $credential = [pscredential]::new([string]$o.UserName, (ConvertTo-SecureString -String ([string]$Data.password) -AsPlainText -Force))
        $job = Invoke-Command -VMId $Vm.Id -Credential $credential -AsJob -ErrorAction Stop -ArgumentList $Model -ScriptBlock {
            param($model)
            $devices = @(Get-CimInstance Win32_PnPEntity -Filter "PNPClass='Display' AND Service='VirtualRender'" -ErrorAction Stop |
                Where-Object Name -eq $model)
            if ($devices.Count -eq 1 -and $null -ne $devices[0].ConfigManagerErrorCode) {
                [int]$devices[0].ConfigManagerErrorCode
            }
        }
        $null = Wait-Job -Job $job -Timeout 12
        if ($job.State -eq 'Completed') {
            $codes = @(Receive-Job -Job $job -ErrorAction Stop)
            # Remoting decorates integer results with session properties. Serialize a plain Int32.
            if ($codes.Count -eq 1 -and $codes[0] -is [int]) { return [int]$codes[0] }
        }
    } catch { return $null }
    finally { if ($job) { Remove-Job -Job $job -Force -ErrorAction SilentlyContinue } }
}
function Get-TaskGpuStatus($Vm, $Data = $null) {
    $adapters = @()
    if (Get-Command Get-VMGpuPartitionAdapter -ErrorAction SilentlyContinue) {
        $adapters = @(Get-VMGpuPartitionAdapter -VM $Vm -ErrorAction Stop)
    }
    $record = Read-TaskGpuMarker $Vm $adapters
    $eval = Get-TaskGpuEvaluation $Vm
    $devices = @($eval.eligible)
    $mode = if($record -and $adapters.Count){'enabled'}elseif($record){'restore'}elseif($adapters.Count){'external'}else{'off'}
    [ordered]@{
        supported=($eval.vmEligible -and $devices.Count -eq 1)
        model=if($record){[string]$record.model}elseif($devices.Count -eq 1){[string]$devices[0].Name}else{''}
        mode=$mode
        running=($Vm.State -eq 'Running')
        problemCode=if($record -and $adapters.Count -eq 1 -and $Vm.State -eq 'Running' -and $Data) {
            Read-TaskGpuDeviceProblem $Vm $Data ([string]$record.model)
        }else{$null}
        reasonCode=if($mode -eq 'off' -and -not ($eval.vmEligible -and $devices.Count -eq 1)){[string]$eval.reasonCode}else{''}
        reasonDetail=if($mode -eq 'off' -and -not ($eval.vmEligible -and $devices.Count -eq 1)){[string]$eval.reasonDetail}else{''}
        commandAvailable=[bool]$eval.commandAvailable
        enumeratedCount=[int]$eval.enumeratedCount
        eligibleCount=[int]$eval.eligibleCount
        skippedDevices=@($eval.skipped)
    } | ConvertTo-Json -Compress -Depth 4
}
function Get-TaskGpuDriverAclItems([string]$Path) {
    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push($Path)
    while ($pending.Count) {
        $item = Get-Item -LiteralPath $pending.Pop() -Force -ErrorAction Stop
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'GPU_DRIVER_PATH' }
        $item
        if ($item.PSIsContainer) {
            foreach ($child in [IO.Directory]::EnumerateFileSystemEntries($item.FullName)) { $pending.Push($child) }
        }
    }
}
function Test-TaskGpuDriverReadAccess([string]$Path) {
    $rights = [Security.AccessControl.FileSystemRights]::ReadAndExecute
    $acl = Get-Acl -LiteralPath $Path -ErrorAction Stop
    foreach ($rule in $acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {
        if ($rule.IdentityReference.Value -ne 'S-1-5-32-545' -or
            ($rule.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly)) { continue }
        if ($rule.AccessControlType -eq 'Allow' -and ($rule.FileSystemRights -band $rights) -eq $rights) { return $true }
    }
    return $false
}
function Install-TaskGpuDriver($Session, $Vm, $Device, [switch]$PermissionsOnly) {
    $package = Split-Path -Leaf $Device.Folder
    $items = @(Get-TaskGpuDriverAclItems $Device.Folder)
    $files = @($items | Where-Object { !$_.PSIsContainer })
    $hash = (Get-FileHash -LiteralPath $Device.Sys -Algorithm SHA256 -ErrorAction Stop).Hash
    $size = ($files | Measure-Object Length -Sum).Sum
    $verificationFunctions = @(${function:Get-TaskGpuDriverAclItems}.ToString(), ${function:Test-TaskGpuDriverReadAccess}.ToString())
    $paths = Invoke-Command -Session $Session -ArgumentList @([string]$Vm.Id, [string]$o.WorkspaceId, $package, $hash, $size, $files.Count, [bool]$PermissionsOnly, $verificationFunctions) -ScriptBlock {
        param($vmId,$workspaceId,$package,$hash,$size,$count,$permissionsOnly,$verificationFunctions)
        $ErrorActionPreference = 'Stop'
        ${function:Get-TaskGpuDriverAclItems} = [scriptblock]::Create($verificationFunctions[0])
        ${function:Test-TaskGpuDriverReadAccess} = [scriptblock]::Create($verificationFunctions[1])
        $id = Get-Content -LiteralPath 'C:\ProgramData\ClaudeBootstrap\identity.json' -Raw | ConvertFrom-Json
        if ($id.vmId -ne $vmId -or $id.workspaceId -ne $workspaceId -or $package -notmatch '^nv[a-z0-9_]+\.inf_amd64_[a-f0-9]+$') { throw 'VM_SCOPE' }
        $root = Join-Path $env:SystemRoot 'System32\HostDriverStore\FileRepository'
        $path = Join-Path $root $package
        for ($part = $path; $part; $part = [IO.Path]::GetDirectoryName($part)) {
            if ((Test-Path -LiteralPath $part) -and ((Get-Item -LiteralPath $part -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'VM_SCOPE' }
        }
        if (Test-Path -LiteralPath $path) {
            # The old installer moved the package from Windows\Temp, retaining its restrictive ACL.
            $items = @(Get-TaskGpuDriverAclItems $path)
            $blocked = $items | Where-Object { !(Test-TaskGpuDriverReadAccess $_.FullName) } | Select-Object -First 1
            if ($permissionsOnly -and !$blocked) { return @{ state='ready' } }
            $files = @($items | Where-Object { !$_.PSIsContainer })
            if ($files.Count -ne $count -or ($files | Measure-Object Length -Sum).Sum -ne $size -or
                (Get-FileHash -LiteralPath (Join-Path $path 'nvlddmkm.sys')).Hash -ne $hash) { throw 'GPU_GUEST_DRIVER_CONFLICT' }
            if (!$blocked) { return @{ state='ready' } }
            return @{ state='needs-permissions'; final=$path }
        }
        if ($permissionsOnly) { return @{ state='missing' } }
        if ([IO.DriveInfo]::new($env:SystemDrive).AvailableFreeSpace -lt ($size + 512MB)) { throw 'GPU_GUEST_DISK_FULL' }
        New-Item -ItemType Directory -Path $root -Force | Out-Null
        if (!(Test-TaskGpuDriverReadAccess $root)) { throw 'GPU_DRIVER_PERMISSIONS' }
        # Create staging under the destination parent so every file inherits the DriverStore ACL.
        $stage = Join-Path $root ('.ClaudomeGpu-' + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $stage | Out-Null
        return @{ state='staging'; final=$path; staging=$stage }
    } -ErrorAction Stop
    if ($paths.state -in 'ready','missing') { return [string]$paths.state }
    if ($paths.state -eq 'needs-permissions') {
        # A reused package must match the signed host package before changing who can load it.
        $manifest = [ordered]@{}
        foreach ($file in $files) {
            $relative = $file.FullName.Substring($Device.Folder.Length + 1)
            $manifest[$relative] = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256 -ErrorAction Stop).Hash
        }
        Invoke-Command -Session $Session -ArgumentList @($paths.final, ($manifest | ConvertTo-Json -Compress), $verificationFunctions) -ScriptBlock {
            param($path,$manifestJson,$verificationFunctions)
            $ErrorActionPreference = 'Stop'
            ${function:Get-TaskGpuDriverAclItems} = [scriptblock]::Create($verificationFunctions[0])
            ${function:Test-TaskGpuDriverReadAccess} = [scriptblock]::Create($verificationFunctions[1])
            $items = @(Get-TaskGpuDriverAclItems $path)
            $files = @($items | Where-Object { !$_.PSIsContainer })
            $expected = @{}
            foreach ($property in ($manifestJson | ConvertFrom-Json).PSObject.Properties) { $expected[$property.Name] = [string]$property.Value }
            if ($files.Count -ne $expected.Count) { throw 'GPU_GUEST_DRIVER_CONFLICT' }
            foreach ($file in $files) {
                $relative = $file.FullName.Substring($path.Length + 1)
                if (!$expected.ContainsKey($relative) -or (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash -ne $expected[$relative]) {
                    throw 'GPU_GUEST_DRIVER_CONFLICT'
                }
            }
            if (!(Test-TaskGpuDriverReadAccess (Split-Path -Parent $path))) { throw 'GPU_DRIVER_PERMISSIONS' }
            # Reset only this verified package, parent first. This also allows retries after a partial update.
            $icacls = Join-Path $env:SystemRoot 'System32\icacls.exe'
            & $icacls $path /reset /t /q | Out-Null
            if ($LASTEXITCODE -ne 0) { throw 'GPU_DRIVER_PERMISSIONS' }
            foreach ($item in $items) {
                if (!(Test-TaskGpuDriverReadAccess $item.FullName)) { throw 'GPU_DRIVER_PERMISSIONS' }
            }
        } -ErrorAction Stop
        return 'permissions-repaired'
    }
    try {
        Copy-Item -LiteralPath $Device.Folder -Destination $paths.staging -ToSession $Session -Recurse -ErrorAction Stop
        Invoke-Command -Session $Session -ArgumentList @($paths.staging, $paths.final, $hash, $size, $files.Count, $verificationFunctions) -ScriptBlock {
            param($stage,$final,$hash,$size,$count,$verificationFunctions)
            $ErrorActionPreference = 'Stop'
            ${function:Get-TaskGpuDriverAclItems} = [scriptblock]::Create($verificationFunctions[0])
            ${function:Test-TaskGpuDriverReadAccess} = [scriptblock]::Create($verificationFunctions[1])
            $package = Join-Path $stage (Split-Path -Leaf $final)
            $items = @(Get-TaskGpuDriverAclItems $package)
            $files = @($items | Where-Object { !$_.PSIsContainer })
            if ($files.Count -ne $count -or ($files | Measure-Object Length -Sum).Sum -ne $size -or
                (Get-FileHash -LiteralPath (Join-Path $package 'nvlddmkm.sys')).Hash -ne $hash) { throw 'GPU_DRIVER_VERIFY_FAILED' }
            foreach ($item in $items) {
                if (!(Test-TaskGpuDriverReadAccess $item.FullName)) { throw 'GPU_DRIVER_PERMISSIONS' }
            }
            [IO.Directory]::Move($package,$final)
        } -ErrorAction Stop
    } finally {
        Invoke-Command -Session $Session -ArgumentList $paths.staging, $verificationFunctions[0] -ScriptBlock {
            param($stage,$enumerateItems)
            ${function:Get-TaskGpuDriverAclItems} = [scriptblock]::Create($enumerateItems)
            $root = Join-Path $env:SystemRoot 'System32\HostDriverStore\FileRepository'
            if ((Split-Path -Leaf $stage) -notmatch '^\.ClaudomeGpu-[a-f0-9]{32}$' -or
                (Split-Path -Parent ([IO.Path]::GetFullPath($stage))) -ne $root -or
                !(Test-Path -LiteralPath $stage -PathType Container)) { return }
            for ($part = $root; $part; $part = [IO.Path]::GetDirectoryName($part)) {
                if ((Get-Item -LiteralPath $part -Force -ErrorAction Stop).Attributes -band [IO.FileAttributes]::ReparsePoint) { return }
            }
            $entries = @(Get-TaskGpuDriverAclItems $stage)
            for ($i = $entries.Count - 1; $i -ge 0; $i--) {
                $entry = $entries[$i]
                if ($entry.PSIsContainer) { [IO.Directory]::Delete($entry.FullName,$false) }
                else { [IO.File]::Delete($entry.FullName) }
            }
        } -ErrorAction SilentlyContinue
    }
    return 'ready'
}
function Stop-TaskGpuVmGracefully($Vm) {
    if ($Vm.State -eq 'Off') { return $Vm }
    if ($Vm.State -ne 'Running') { throw 'GPU_VM_STATE' }
    $job = Stop-VM -VM $Vm -AsJob -Confirm:$false -ErrorAction Stop
    try {
        $null = Wait-Job -Job $job -Timeout 75
        if ($job.State -ne 'Completed') { throw 'GPU_VM_SHUTDOWN' }
        Receive-Job -Job $job -ErrorAction Stop | Out-Null
    } finally { Remove-Job -Job $job -Force -ErrorAction SilentlyContinue }
    $Vm = Get-VM -Id $Vm.Id -ErrorAction Stop
    if ($Vm.State -ne 'Off') { throw 'GPU_VM_SHUTDOWN' }
    return $Vm
}
function Save-TaskGpuMarker($Vm, $Record) {
    $path = Get-TaskGpuMarkerPath $Vm
    $temp = Assert-LocalPath ($path + '.new') $Vm.Path
    [IO.File]::WriteAllText($temp, ($Record | ConvertTo-Json -Compress), [Text.UTF8Encoding]::new($false))
    [IO.File]::Move($temp,$path,$true)
}
function Restore-TaskGpuSettings($Vm, $Record) {
    Set-VM -VM $Vm -GuestControlledCacheTypes ([bool]$Record.cache) -LowMemoryMappedIoSpace ([long]$Record.low) -HighMemoryMappedIoSpace ([long]$Record.high) -ErrorAction Stop
    $path = Get-TaskGpuMarkerPath $Vm
    if (Test-Path -LiteralPath $path -PathType Leaf) { Remove-Item -LiteralPath $path -ErrorAction Stop }
}
function Repair-TaskGpuDesktopPairing($Session, $Vm, $Record) {
    Invoke-Command -Session $Session -ArgumentList ([string]$Vm.Id),([string]$o.WorkspaceId),([string]$Record.model) -ScriptBlock {
        param($vmId, $workspaceId, $model)
        $identity = Get-Content -LiteralPath 'C:\ProgramData\ClaudeBootstrap\identity.json' -Raw -ErrorAction Stop | ConvertFrom-Json
        if ($identity.vmId -ne $vmId -or $identity.workspaceId -ne $workspaceId) { throw 'VM_SCOPE' }
        $devices = @(Get-CimInstance Win32_PnPEntity -Filter "PNPClass='Display' AND Service='VirtualRender'" -ErrorAction Stop | Where-Object Name -eq $model)
        if ($devices.Count -ne 1 -or $devices[0].ConfigManagerErrorCode -ne 43) { throw 'GPU_REPAIR_NOT_REQUIRED' }
        $path = 'HKLM:\SYSTEM\CurrentControlSet\Control\GraphicsDrivers'
        $name = 'GpuVirtualizationFlags'
        $key = Get-Item -LiteralPath $path -ErrorAction Stop
        $flags = $key.GetValue($name)
        if ($null -ne $flags -and $key.GetValueKind($name) -ne [Microsoft.Win32.RegistryValueKind]::DWord) { throw 'GPU_REPAIR_FLAGS' }
        # Pairing is enabled by default when the value is absent. Preserve every other bit.
        $newFlags = [int]$flags -band (-bnot 0x8)
        New-ItemProperty -LiteralPath $path -Name $name -Value $newFlags -PropertyType DWord -Force -ErrorAction Stop | Out-Null
        if ((Get-Item -LiteralPath $path -ErrorAction Stop).GetValue($name) -ne $newFlags) { throw 'GPU_REPAIR_FLAGS' }
    } -ErrorAction Stop
}
function Repair-TaskGpuLoginDisplay($Data) {
    $vm = Target-VM $Data
    if ($vm.State -ne 'Running' -or !$Data.password -or $vm.Generation -ne 2 -or
        @(Get-VMNetworkAdapter -VM $vm -ErrorAction Stop).Count -or
        !(Get-Command Get-VMGpuPartitionAdapter -ErrorAction SilentlyContinue)) { return 'not-applicable' }
    $gate = [Threading.Mutex]::new($false, ('Global\Claudome-Gpu-' + $vm.Id.ToString('N')))
    $held = $false
    $session = $null
    try {
        try { $held = $gate.WaitOne(0) } catch [Threading.AbandonedMutexException] { $held = $true }
        if (!$held) { return 'busy' }
        $adapters = @(Get-VMGpuPartitionAdapter -VM $vm -ErrorAction Stop)
        $record = Read-TaskGpuMarker $vm $adapters
        if ($adapters.Count -ne 1 -or !$record) { return 'not-applicable' }
        $devices = @(Get-TaskGpuDevice | Where-Object { $_.Path -eq $adapters[0].InstancePath -and $_.Name -eq $record.model })
        if ($devices.Count -ne 1) { return 'unavailable' }
        $session = Guest-Session $Data -Default
        return Install-TaskGpuDriver $session $vm $devices[0] -PermissionsOnly
    } finally {
        if ($session) { Remove-PSSession -Session $session -ErrorAction SilentlyContinue }
        if ($held) { $gate.ReleaseMutex() }
        $gate.Dispose()
    }
}
function Set-TaskGpuPartition($Data, [bool]$Enable, [switch]$Repair) {
    $vm = Target-VM $Data
    $mutex = [Threading.Mutex]::new($false, ('Global\Claudome-Gpu-' + ([guid]$vm.Id).ToString('N')))
    $held = $false
    try {
        try { $held = $mutex.WaitOne(0) }
        catch [Threading.AbandonedMutexException] { $held = $true }
        if (!$held) { throw 'GPU_CHANGE_IN_PROGRESS' }
        $vm = Target-VM $Data
        if ($vm.Generation -ne 2 -or @(Get-VMNetworkAdapter -VM $vm -ErrorAction Stop).Count) { throw 'GPU_VM_SCOPE' }
        $adapters = @(Get-VMGpuPartitionAdapter -VM $vm -ErrorAction Stop)
        $record = Read-TaskGpuMarker $vm $adapters
        if ($Repair) {
            if (!$record -or $adapters.Count -ne 1 -or $vm.State -ne 'Running') { throw 'GPU_VM_STATE' }
            $eval = Get-TaskGpuEvaluation $vm
            $devices = @($eval.eligible | Where-Object { $_.Path -eq $adapters[0].InstancePath -and $_.Name -eq $record.model })
            if ($devices.Count -ne 1) {
                if ($eval.reasonCode -eq 'GPU_DRIVER_PATH') { throw 'GPU_DRIVER_PATH' }
                throw 'GPU_UNSUPPORTED'
            }
            $session = Guest-Session $Data -Default
            try {
                $null = Install-TaskGpuDriver $session $vm $devices[0]
                if ((Read-TaskGpuDeviceProblem $vm $Data $record.model) -eq 43) {
                    Repair-TaskGpuDesktopPairing $session $vm $record
                }
            } finally { Remove-PSSession -Session $session }
            $vm = Stop-TaskGpuVmGracefully $vm
            Start-VM -VM $vm -ErrorAction Stop
        } elseif ($Enable) {
            if ($record -or $adapters.Count -or $vm.State -ne 'Running') { throw 'GPU_VM_STATE' }
            $eval = Get-TaskGpuEvaluation $vm
            if (-not $eval.vmEligible) { throw 'GPU_VM_SCOPE' }
            $devices = @($eval.eligible)
            if ($devices.Count -gt 1) { throw 'GPU_MULTIPLE_CANDIDATES' }
            if ($devices.Count -ne 1) {
                if ($eval.reasonCode -eq 'GPU_DRIVER_PATH') { throw 'GPU_DRIVER_PATH' }
                throw 'GPU_UNSUPPORTED'
            }
            $gpu = $devices[0]
            $session = Guest-Session $Data -Default
            try { $null = Install-TaskGpuDriver $session $vm $gpu }
            finally { Remove-PSSession -Session $session }
            $vm = Stop-TaskGpuVmGracefully $vm
            $original = @{ schema=1; vmId=[string]$vm.Id; workspaceId=[string]$o.WorkspaceId; model=$gpu.Name;
                low=[long]$vm.LowMemoryMappedIoSpace; high=[long]$vm.HighMemoryMappedIoSpace; cache=[bool]$vm.GuestControlledCacheTypes; adapterId='' }
            $added = $null
            try {
                Save-TaskGpuMarker $vm $original
                Set-VM -VM $vm -GuestControlledCacheTypes $true -LowMemoryMappedIoSpace 1GB -HighMemoryMappedIoSpace 32GB -ErrorAction Stop
                $added = Add-VMGpuPartitionAdapter -VM $vm -InstancePath $gpu.Path -Passthru -ErrorAction Stop
                $original.adapterId = [string]$added.Id
                $attached = @(Get-VMGpuPartitionAdapter -VM $vm -ErrorAction Stop)
                if (!$original.adapterId -or $attached.Count -ne 1 -or [string]$attached[0].Id -ne $original.adapterId) { throw 'GPU_MARKER_MISMATCH' }
                Save-TaskGpuMarker $vm $original
                Start-VM -VM $vm -ErrorAction Stop
            } catch {
                $failure = $_
                if ((Get-VM -Id $vm.Id).State -eq 'Off') {
                    if ($added) { Remove-VMGpuPartitionAdapter -VMGpuPartitionAdapter $added -ErrorAction Stop }
                    Restore-TaskGpuSettings $vm $original
                    Start-VM -VM $vm -ErrorAction SilentlyContinue
                }
                throw $failure
            }
        } else {
            if (!$record) { throw 'GPU_NOT_MANAGED' }
            $restart = $vm.State -eq 'Running'
            $vm = Stop-TaskGpuVmGracefully $vm
            if ($adapters.Count) { Remove-VMGpuPartitionAdapter -VMGpuPartitionAdapter $adapters[0] -ErrorAction Stop }
            Restore-TaskGpuSettings $vm $record
            if ($restart) { Start-VM -VM $vm -ErrorAction Stop }
        }
        Get-TaskGpuStatus (Get-VM -Id $vm.Id)
    } finally {
        if ($held) { $mutex.ReleaseMutex() }
        $mutex.Dispose()
    }
}
function Read-GuestBootstrap($Session, $VmId, $WorkspaceId, [bool]$NamedSession) {
    Invoke-Command -Session $Session -ScriptBlock {
        param($vmId, $workspaceId, $namedSession)
        $setup = Get-ItemProperty 'HKLM:\SYSTEM\Setup'
        if ([int]$setup.SystemSetupInProgress -ne 0 -or [int]$setup.OOBEInProgress -ne 0) { return 'WindowsSetup' }
        $root = 'C:\ProgramData\ClaudeBootstrap'
        $identityPath = Join-Path $root 'identity.json'
        if (!(Test-Path -LiteralPath $identityPath -PathType Leaf)) { return 'BootstrapMissing' }
        $identity = Get-Content -LiteralPath $identityPath -Raw | ConvertFrom-Json
        if ($identity.vmId -ne $vmId -or $identity.workspaceId -ne $workspaceId) { throw 'VM_SCOPE' }

        $lockPath = Join-Path $root 'initialize.lock'
        $running = $false
        if (Test-Path -LiteralPath $lockPath -PathType Leaf) {
            try { $handle = [IO.File]::Open($lockPath, 'Open', 'Read', 'ReadWrite'); $handle.Dispose() }
            catch [IO.IOException] { $running = $true }
        }
        $statusPath = Join-Path $root 'initialize-status.json'
        if (Test-Path -LiteralPath $statusPath -PathType Leaf) {
            $stream = [IO.File]::Open($statusPath, 'Open', 'Read', ([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
            try {
                if ($stream.Length -gt 4096) { return 'StatusUnavailable' }
                $statusReader = [IO.StreamReader]::new($stream)
                try { $status = $statusReader.ReadToEnd() | ConvertFrom-Json }
                finally { $statusReader.Dispose() }
            } finally { $stream.Dispose() }
            if ($status.vmId -ne $vmId -or $status.workspaceId -ne $workspaceId) { throw 'VM_SCOPE' }
            $phase = switch ($status.phase) {
                'prepare' { 'PreparingBootstrap' }
                'remoting' { 'PreparingRemoting' }
                'loopback' { 'PreparingLoopback' }
                'endpoint' { 'VerifyingEndpoint' }
                default { 'Initializing' }
            }
            if ($running) { return $phase }
            if ($status.state -ne 'ready') { return ('Failed' + $phase) }
        } elseif ($running) { return 'Initializing' }
        else {
            # A legacy first-logon script has no lock or progress record.
            $legacyFile = Join-Path $root 'Initialize.ps1'
            $legacyExe = Join-Path $root 'pwsh\pwsh.exe'
            $legacy = @(Get-CimInstance Win32_Process -Filter "Name='pwsh.exe'" -ErrorAction SilentlyContinue |
                Where-Object { $_.ExecutablePath -eq $legacyExe -and
                    $_.CommandLine -and $_.CommandLine.IndexOf($legacyFile, [StringComparison]::OrdinalIgnoreCase) -ge 0 })
            if ($legacy.Count) { return 'Initializing' }
        }
        if ($namedSession -and $PSVersionTable.PSVersion.Major -ge 7) { return 'Ready' }
        return 'EndpointUnavailable'
    } -ArgumentList $VmId, $WorkspaceId, $NamedSession
}

function Get-GuestSessionFailure($ErrorRecord) {
    $cause = $ErrorRecord.Exception
    while ($cause) {
        if (($cause -is [ComponentModel.Win32Exception] -and $cause.NativeErrorCode -eq 1326) -or
            $cause.HResult -in @(1326, -2147023570) -or
            ($cause.PSObject.Properties['ErrorCode'] -and $cause.ErrorCode -in @(1326, -2147023570))) { return 'CredentialsRejected' }
        $cause = $cause.InnerException
    }
    if ($ErrorRecord.CategoryInfo.Category -eq 'AuthenticationError') { return 'CredentialsRejected' }
    if ($ErrorRecord.CategoryInfo.Category -eq 'PermissionDenied') { return 'AccessDenied' }
    return 'SessionUnavailable'
}

function Write-GuestProbeTiming([string]$stage, [long]$ms, [string]$detail) {
    try {
        if (-not $o -or -not $o.Root) { return }
        $priv = Join-Path ([string]$o.Root) 'private'
        if (-not (Test-Path -LiteralPath $priv -PathType Container)) { return }
        $file = Join-Path $priv 'boot-timings.jsonl'
        $entry = (@{ utc = [DateTime]::UtcNow.ToString('O'); run = 'worker'; stage = $stage; ms = $ms; detail = $detail } | ConvertTo-Json -Compress)
        [IO.File]::AppendAllText($file, $entry + [Environment]::NewLine, [Text.UTF8Encoding]::new($false))
    } catch {}
}

function Invoke-WakeGuestLoopbackWinRm($Session, [string]$VmId, [string]$WorkspaceId) {
    try {
        return [string](Invoke-Command -Session $Session -ScriptBlock {
            param($vmId, $workspaceId)
            $setup = Get-ItemProperty 'HKLM:\SYSTEM\Setup' -ErrorAction SilentlyContinue
            if (-not $setup -or [int]$setup.SystemSetupInProgress -ne 0 -or [int]$setup.OOBEInProgress -ne 0) { return 'setup' }
            $root = 'C:\ProgramData\ClaudeBootstrap'
            $idPath = Join-Path $root 'identity.json'
            $stPath = Join-Path $root 'initialize-status.json'
            if (!(Test-Path -LiteralPath $idPath -PathType Leaf) -or !(Test-Path -LiteralPath $stPath -PathType Leaf)) { return 'uninitialized' }
            $id = Get-Content -LiteralPath $idPath -Raw | ConvertFrom-Json
            $st = Get-Content -LiteralPath $stPath -Raw | ConvertFrom-Json
            if ($id.vmId -ne $vmId -or $id.workspaceId -ne $workspaceId -or $st.vmId -ne $vmId -or $st.workspaceId -ne $workspaceId -or $st.state -ne 'ready') { return 'unverified' }
            $regPath = 'HKLM:\SYSTEM\CurrentControlSet\Services\WinRM'
            $reg = Get-ItemProperty -Path $regPath -ErrorAction SilentlyContinue
            if ($reg -and [int]$reg.DelayedAutoStart -ne 0) {
                Set-ItemProperty -Path $regPath -Name DelayedAutoStart -Value 0 -Type DWord -Force -ErrorAction SilentlyContinue
                & sc.exe config WinRM start= auto *> $null
            }
            $svc = Get-Service -Name WinRM -ErrorAction SilentlyContinue
            if ($svc -and $svc.Status -ne 'Running') {
                # Only start WinRM if inbound WinRM firewall rules remain disabled.
                $enabledInbound = @(Get-NetFirewallRule -Name 'WINRM*' -ErrorAction SilentlyContinue | Where-Object { $_.Enabled -eq 'True' -and $_.Direction -eq 'Inbound' -and $_.Action -eq 'Allow' })
                if ($enabledInbound.Count -gt 0) { return 'firewall-unsafe' }
                Start-Service -Name WinRM -ErrorAction Stop
                $svc.WaitForStatus('Running', [TimeSpan]::FromSeconds(8))
                return 'started'
            }
            return 'already-running'
        } -ArgumentList $VmId, $WorkspaceId)
    } catch {
        return 'wake-error'
    }
}

function Invoke-GuestStatusProbeDirect($Data) {
    $vm = Target-VM $Data
    $hb = ''
    $hasLog = [bool](Get-Command Write-GuestProbeTiming -ErrorAction SilentlyContinue)
    $hasWake = [bool](Get-Command Invoke-WakeGuestLoopbackWinRm -ErrorAction SilentlyContinue)
    if (Get-Command Get-VMIntegrationService -ErrorAction SilentlyContinue) {
        try {
            $hbSvc = Get-VMIntegrationService -VM $vm -ErrorAction SilentlyContinue | Where-Object { $_.Id.ToString() -match '84eaae65-2f2e-45f5-9bb5-0e857dc8eb47' -or $_.Name -match 'Heartbeat|检测信号' } | Select-Object -First 1
            if ($hbSvc) {
                $hbOp = if ($hbSvc.PSObject.Properties['PrimaryOperationalStatus']) { [string]$hbSvc.PrimaryOperationalStatus } else { '' }
                $hb = $hbOp + ':' + [string]$hbSvc.PrimaryStatusDescription
                if ($hbSvc.Enabled -and $hbOp -and $hbOp -ne 'Ok') {
                    if ($hasLog) { Write-GuestProbeTiming 'probe_heartbeat_skip' 0 "hb=$hb" }
                    return 'SessionUnavailable'
                }
            }
        } catch {}
    }

    $wakeWinRm = $hasWake -and $Data.PSObject.Properties['wakeWinRm'] -and [bool]$Data.wakeWinRm
    if ($wakeWinRm) {
        $defSw = [Diagnostics.Stopwatch]::StartNew()
        $fallback = $null
        try {
            $fallback = Guest-Session $Data -Default
        } catch {
            $f2 = Get-GuestSessionFailure $_
            if ($hasLog) { Write-GuestProbeTiming 'probe_default_wake' $defSw.ElapsedMilliseconds "hb=$hb;fail=$f2" }
            if ($f2 -ne 'SessionUnavailable') { return $f2 }
        }
        if ($fallback) {
            try {
                $woke = Invoke-WakeGuestLoopbackWinRm $fallback ([string]$vm.Id) ([string]$o.WorkspaceId)
                if ($hasLog) { Write-GuestProbeTiming 'probe_default_wake' $defSw.ElapsedMilliseconds "hb=$hb;wake=$woke" }
                if ($woke -in @('started','already-running')) {
                    $namedAfter = $null
                    $ps7Sw = [Diagnostics.Stopwatch]::StartNew()
                    try { $namedAfter = Guest-Session $Data } catch {}
                    if ($namedAfter) {
                        try {
                            $st = Read-GuestBootstrap $namedAfter ([string]$vm.Id) ([string]$o.WorkspaceId) $true
                            if ($hasLog) { Write-GuestProbeTiming 'probe_ps7_after_wake' $ps7Sw.ElapsedMilliseconds "status=$st" }
                            return $st
                        } finally { Remove-PSSession $namedAfter }
                    }
                }
                return Read-GuestBootstrap $fallback ([string]$vm.Id) ([string]$o.WorkspaceId) $false
            } finally { Remove-PSSession $fallback }
        }
    }

    $named = $null
    $sw = [Diagnostics.Stopwatch]::StartNew()
    try {
        $named = Guest-Session $Data
        if ($hasLog) { Write-GuestProbeTiming 'probe_ps7_connect' $sw.ElapsedMilliseconds "hb=$hb;ok=true" }
    }
    catch {
        $failure = Get-GuestSessionFailure $_
        if ($hasLog) { Write-GuestProbeTiming 'probe_ps7_connect' $sw.ElapsedMilliseconds "hb=$hb;fail=$failure" }
        if ($failure -ne 'SessionUnavailable') { return $failure }
    }
    if ($named) {
        $readSw = [Diagnostics.Stopwatch]::StartNew()
        try {
            $st = Read-GuestBootstrap $named ([string]$vm.Id) ([string]$o.WorkspaceId) $true
            if ($hasLog) { Write-GuestProbeTiming 'probe_ps7_read' $readSw.ElapsedMilliseconds "status=$st" }
            return $st
        }
        finally { Remove-PSSession $named }
    }

    try { $fallback = Guest-Session $Data -Default }
    catch { return Get-GuestSessionFailure $_ }
    try {
        if ($hasWake) {
            $woke = Invoke-WakeGuestLoopbackWinRm $fallback ([string]$vm.Id) ([string]$o.WorkspaceId)
            if ($woke -eq 'started') {
                $namedAfter = $null
                try { $namedAfter = Guest-Session $Data } catch {}
                if ($namedAfter) {
                    try { return Read-GuestBootstrap $namedAfter ([string]$vm.Id) ([string]$o.WorkspaceId) $true }
                    finally { Remove-PSSession $namedAfter }
                }
            }
        }
        return Read-GuestBootstrap $fallback ([string]$vm.Id) ([string]$o.WorkspaceId) $false
    }
    finally { Remove-PSSession $fallback }
}

function Get-HyperVGuestStatus($Data, [int]$TimeoutMs = 12000) {
    $vm = Target-VM $Data
    if ($Data.PSObject.Properties['timeoutMs'] -and [int]$Data.timeoutMs -ge 2000 -and [int]$Data.timeoutMs -le 20000) {
        $TimeoutMs = [int]$Data.timeoutMs
    }
    $wakeWinRm = $Data.PSObject.Properties['wakeWinRm'] -and [bool]$Data.wakeWinRm
    if (Get-Command Get-VMIntegrationService -ErrorAction SilentlyContinue) {
        try {
            $hbSvc = Get-VMIntegrationService -VM $vm -ErrorAction SilentlyContinue | Where-Object { $_.Id.ToString() -match '84eaae65-2f2e-45f5-9bb5-0e857dc8eb47' -or $_.Name -match 'Heartbeat|检测信号' } | Select-Object -First 1
            if ($hbSvc -and $hbSvc.Enabled -and $hbSvc.PSObject.Properties['PrimaryOperationalStatus']) {
                $hbOp = [string]$hbSvc.PrimaryOperationalStatus
                if ($hbOp -and $hbOp -ne 'Ok') {
                    if (Get-Command Write-GuestProbeTiming -ErrorAction SilentlyContinue) { Write-GuestProbeTiming 'probe_heartbeat_fast_skip' 0 "hb=$hbOp" }
                    return 'SessionUnavailable'
                }
            }
        } catch {}
    }
    if (-not $script:workerScriptPath -or -not [IO.File]::Exists($script:workerScriptPath)) {
        return Invoke-GuestStatusProbeDirect $Data
    }
    $pwshExe = Join-Path $PSHOME 'pwsh.exe'
    if (-not [IO.File]::Exists($pwshExe)) {
        return Invoke-GuestStatusProbeDirect $Data
    }
    $start = [Diagnostics.ProcessStartInfo]::new($pwshExe)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($a in @('-NoLogo','-NoProfile','-NonInteractive','-File',$script:workerScriptPath,'-ProbeGuestStatus')) {
        $start.ArgumentList.Add($a)
    }
    $child = [Diagnostics.Process]::Start($start)
    if (-not $child) { return 'SessionUnavailable' }
    Register-SupervisedChild $child
    try {
        $payload = @{
            options = $o
            data = @{ vmId = [string]$Data.vmId; password = [string]$Data.password; wakeWinRm = $wakeWinRm }
        } | ConvertTo-Json -Compress -Depth 4
        $child.StandardInput.WriteLine($payload)
        $child.StandardInput.Close()
        $outTask = $child.StandardOutput.ReadToEndAsync()
        $errTask = $child.StandardError.ReadToEndAsync()
        if (-not $child.WaitForExit($TimeoutMs)) {
            try { $child.Kill($true); $child.WaitForExit(2000) | Out-Null } catch { }
            return 'SessionUnavailable'
        }
        $child.WaitForExit()
        $stdout = $outTask.GetAwaiter().GetResult()
        $null = $errTask.Wait(500)
        foreach ($line in ($stdout -split "`r?`n")) {
            if ($line -match '^STATUS:([A-Za-z0-9]+)$') {
                return $Matches[1]
            }
        }
        return 'SessionUnavailable'
    } finally {
        Unregister-SupervisedChild $child.Id
        $child.Dispose()
    }
}

function Copy-VerifiedGuestResource($Session, $Data, $Source, [string]$UserName, [string]$Temporary, [string]$WorkspaceId = [string]$o.WorkspaceId) {
    if ($Data.sha256 -notmatch '^[a-fA-F0-9]{64}$' -or [long]$Data.size -le 0) { throw 'GUEST_COPY_INVALID' }
    $destination = [string]$Data.destination
    $script:copyStage = 'destination'
    $alreadyPresent = Invoke-Command -Session $Session -ScriptBlock {
        param($path, $user, $workspaceId, $hash, $size)
        $root = [IO.Path]::GetFullPath("C:\Users\$user\AppData\Local\ClaudeEnvironmentSetup")
        if (![IO.Path]::IsPathFullyQualified($path)) { throw 'VM_SCOPE' }
        $canonicalPath = [IO.Path]::GetFullPath($path)
        $parent = [IO.Path]::GetDirectoryName($canonicalPath)
        $trustedShare = $false
        if ($parent -ne $root) {
            $trustedShareRoot = if ($workspaceId -cmatch '^[a-f0-9]{32}$') { [IO.Path]::GetFullPath("C:\ProgramData\ClaudomeSharedDrive\$workspaceId") } else { '' }
            $approvedFiles = @('ClaudomeGuestDrive.exe', 'winfsp-2.1.25156.msi')
            $leaf = [IO.Path]::GetFileName($canonicalPath)
            $approvedShareFile = $trustedShareRoot -and ($parent -eq $trustedShareRoot) -and ($leaf -in $approvedFiles)
            $trustedShare = $approvedShareFile
            $approvedClipboardLauncher = $parent -eq (Join-Path $root 'clipboard-sync') -and
                $leaf -eq ('ClaudomeClipboardLauncher-' + $hash.Substring(0,16) + '.exe')
            if ($path -ne $canonicalPath -or !($approvedShareFile -or $approvedClipboardLauncher)) { throw 'VM_SCOPE' }
        }
        if (!(Test-Path -LiteralPath $parent -PathType Container)) { throw 'GUEST_COPY_DIRECTORY' }
        for ($part = $parent; $part; $part = [IO.Path]::GetDirectoryName($part)) {
            if ((Get-Item -LiteralPath $part -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'VM_SCOPE' }
        }
        if ($trustedShare) {
            $acl = Get-Acl -LiteralPath $parent
            $ownerSid = $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
            if ($ownerSid -notin @('S-1-5-18', 'S-1-5-32-544') -or -not $acl.AreAccessRulesProtected) { throw 'VM_SCOPE' }
            foreach ($rule in $acl.Access) {
                $sid = $rule.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value
                if ($sid -notin @('S-1-5-18', 'S-1-5-32-544')) { throw 'VM_SCOPE' }
            }
        }
        if (Test-Path -LiteralPath $path) {
            $item = Get-Item -LiteralPath $path -Force
            if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'VM_SCOPE' }
            if ($item.Length -eq $size -and (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -eq $hash) { return $true }
        }
        if ([IO.DriveInfo]::new([IO.Path]::GetPathRoot($path)).AvailableFreeSpace -lt $size) { throw 'GUEST_COPY_DISK_FULL' }
        return $false
    } -ArgumentList $destination, $UserName, $WorkspaceId, ([string]$Data.sha256), ([long]$Data.size)
    try {
        if ($alreadyPresent) { return }
        $script:copyStage = 'transfer'
        Copy-Item -LiteralPath $Source -Destination $Temporary -ToSession $Session -Force
        $script:copyStage = 'verify'
        Invoke-Command -Session $Session -ScriptBlock {
            param($temp, $path, $hash, $size)
            $item = Get-Item -LiteralPath $temp -Force
            if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                $item.Length -ne $size -or (Get-FileHash -LiteralPath $temp -Algorithm SHA256).Hash -ne $hash) { throw 'GUEST_COPY_HASH' }
            [IO.File]::Move($temp, $path, $true)
        } -ArgumentList $temporary, $destination, ([string]$Data.sha256), ([long]$Data.size)
    } finally {
        if ($Session.State -eq 'Opened') {
            try {
                Invoke-Command -Session $Session -ScriptBlock {
                    param($path)
                    if (Test-Path -LiteralPath $path -PathType Leaf) { Remove-Item -LiteralPath $path -Force }
                } -ArgumentList $temporary
            } catch { }
        }
    }
}

function Send-VerifiedGuestResource($Data, $Source) {
    $temporary = [string]$Data.destination + '.claudome-transfer-' + [guid]::NewGuid().ToString('N') + '.tmp'
    for ($attempt = 0; $attempt -lt 2; $attempt++) {
        $session = $null
        try {
            $script:copyStage = 'session'
            $session = Guest-Session $Data
            Copy-VerifiedGuestResource $session $Data $Source ([string]$o.UserName) $temporary
            return
        } catch {
            $transport = $_.Exception
            while ($transport -and $transport -isnot [Management.Automation.Remoting.PSRemotingTransportException]) {
                $transport = $transport.InnerException
            }
            if ($attempt -ne 0 -or !$session -or (!$transport -and $session.State -notin 'Broken','Disconnected')) { throw }
        } finally { if ($session) { Remove-PSSession $session } }
    }
}

function Disable-HostMetadata($Vm) {
    $service=@(Get-VMIntegrationService -VM $Vm | Where-Object {$_.Id.ToString() -match '2a34b1c2-fd73-4043-8a5b-dd2159bc743f' -or $_.Name -match 'Key-Value|Data Exchange|数据交换|键值'})
    if($service.Count -ne 1){throw 'BOUNDARY_METADATA'}
    $service | Disable-VMIntegrationService
    if(@(Get-VMIntegrationService -VM $Vm | Where-Object {$_.Id -eq $service[0].Id -and $_.Enabled}).Count){throw 'BOUNDARY_METADATA'}
}
function Console-Owner($Vm){return 'HKLM:\SOFTWARE\Claudome\HyperVConsolePolicy\Owners\'+[string]$Vm.Id}
function Use-BasicConsolePolicy {
    if(($null -ne $o.PSObject.Properties['AudioPlaybackEnabled'] -and [bool]$o.AudioPlaybackEnabled) -or
       ($null -ne $o.PSObject.Properties['MicrophoneEnabled'] -and [bool]$o.MicrophoneEnabled)){
        return $false
    }
    if([bool]$o.HyperVBasicConsoleConfirmed){return $true}
    if($null -ne $o.PSObject.Properties['SharedClipboardEnabled']){return -not [bool]$o.SharedClipboardEnabled}
    return $true
}
function Get-ConsoleAggregatedEnhancedTarget([string]$Root,[string]$CurrentVmId,[bool]$CurrentVmNeedsEnhanced){
    if($CurrentVmNeedsEnhanced){return $true}
    $ownersPath=Join-Path $Root 'Owners'
    $children=@(Get-ChildItem -LiteralPath $ownersPath -ErrorAction SilentlyContinue)
    foreach($child in $children){
        $childPath=[string]$child.PSPath
        if([string]::IsNullOrEmpty($childPath)){continue}
        $leaf=Split-Path -Leaf $childPath
        if($CurrentVmId -and $leaf -ieq $CurrentVmId){continue}
        try{
            $need=Get-ItemPropertyValue -LiteralPath $childPath -Name NeedsEnhanced -ErrorAction Stop
            if([int]$need -ne 0){return $true}
        }catch{}
    }
    return $false
}
function Invoke-ConsolePolicyLock([scriptblock]$Action){
    $mutex=[Threading.Mutex]::new($false,'Global\Claudome-HyperVConsolePolicy');$held=$false
    try{
        try{$held=$mutex.WaitOne([TimeSpan]::FromSeconds(15))}catch [Threading.AbandonedMutexException]{$held=$true}
        if(-not $held){throw 'HYPERV_CONSOLE_POLICY'}
        & $Action
    }finally{if($held){$mutex.ReleaseMutex()};$mutex.Dispose()}
}
function Guard-Console($Vm){
    Invoke-ConsolePolicyLock {
    $root='HKLM:\SOFTWARE\Claudome\HyperVConsolePolicy';$current=[bool](Get-VMHost).EnableEnhancedSessionMode
    $original=$current;if(Test-Path -LiteralPath $root){$original=[bool](Get-ItemPropertyValue -LiteralPath $root -Name OriginalEnabled)}
    $vmNeedsEnhanced=(-not (Use-BasicConsolePolicy))
    $target=if(Get-Command Get-ConsoleAggregatedEnhancedTarget -ErrorAction SilentlyContinue){
        Get-ConsoleAggregatedEnhancedTarget $root ([string]$Vm.Id) $vmNeedsEnhanced
    }else{$vmNeedsEnhanced}
    $basic=(-not $target)
    if($basic -and $original -and -not $o.HyperVBasicConsoleConfirmed){throw 'HYPERV_CONSOLE_CONSENT'}
    if($basic -and $current -and $Vm.State -ne 'Off'){throw 'HYPERV_CONSOLE_SHUTDOWN'}
    if(-not(Test-Path -LiteralPath $root)){New-Item -Path $root -Force | Out-Null;New-ItemProperty -LiteralPath $root -Name OriginalEnabled -PropertyType DWord -Value ([int]$current) | Out-Null}
    $owner=Console-Owner $Vm
    if(Test-Path -LiteralPath $owner){if((Get-ItemPropertyValue -LiteralPath $owner -Name WorkspaceId) -ne $o.WorkspaceId){throw 'VM_SCOPE'}}
    else{New-Item -Path $owner -Force | Out-Null;New-ItemProperty -LiteralPath $owner -Name WorkspaceId -Value ([string]$o.WorkspaceId) -PropertyType String | Out-Null}
    New-ItemProperty -LiteralPath $owner -Name NeedsEnhanced -PropertyType DWord -Value ([int]$vmNeedsEnhanced) -Force | Out-Null
    if($current -ne $target){Set-VMHost -EnableEnhancedSessionMode $target}
    if([bool](Get-VMHost).EnableEnhancedSessionMode -ne $target){throw 'HYPERV_CONSOLE_POLICY'}
    if($vmNeedsEnhanced -and (Get-Command Set-VM -ErrorAction SilentlyContinue)){
        # Windows 10/11 guests require VMBus Enhanced Session transport (HvSocket leaves Windows guests at EnhancedSessionModeState=6).
        Set-VM -VM $Vm -EnhancedSessionTransportType VMBus
    }
    }
}
function Verify-Console($Vm){
    $root='HKLM:\SOFTWARE\Claudome\HyperVConsolePolicy'
    $owner=Console-Owner $Vm
    $vmNeedsEnhanced=(-not (Use-BasicConsolePolicy))
    $target=if(Get-Command Get-ConsoleAggregatedEnhancedTarget -ErrorAction SilentlyContinue){
        Get-ConsoleAggregatedEnhancedTarget $root ([string]$Vm.Id) $vmNeedsEnhanced
    }else{$vmNeedsEnhanced}
    if([bool](Get-VMHost).EnableEnhancedSessionMode -ne $target -or -not(Test-Path -LiteralPath $owner) -or (Get-ItemPropertyValue -LiteralPath $owner -Name WorkspaceId) -ne $o.WorkspaceId){throw 'HYPERV_CONSOLE_POLICY'}
}
function Restore-Console($Vm){
    Invoke-ConsolePolicyLock {
    if($Vm.State -ne 'Off'){throw 'HYPERV_CONSOLE_SHUTDOWN'}
    $root='HKLM:\SOFTWARE\Claudome\HyperVConsolePolicy';$owner=Console-Owner $Vm
    if(-not(Test-Path -LiteralPath $root)){return 'nothing-to-restore'}
    if(Test-Path -LiteralPath $owner){if((Get-ItemPropertyValue -LiteralPath $owner -Name WorkspaceId) -ne $o.WorkspaceId){throw 'VM_SCOPE'};Remove-Item -LiteralPath $owner}
    $others=@(Get-ChildItem -LiteralPath (Join-Path $root 'Owners') -ErrorAction SilentlyContinue)
    if($others.Count){
        if(Get-Command Get-ConsoleAggregatedEnhancedTarget -ErrorAction SilentlyContinue){
            $remainingNeed=Get-ConsoleAggregatedEnhancedTarget $root '' $false
            if([bool](Get-VMHost).EnableEnhancedSessionMode -ne $remainingNeed){
                Set-VMHost -EnableEnhancedSessionMode $remainingNeed
                if([bool](Get-VMHost).EnableEnhancedSessionMode -ne $remainingNeed){throw 'HYPERV_CONSOLE_POLICY'}
            }
        }
        return 'kept-for-other-environments'
    }
    $original=[bool](Get-ItemPropertyValue -LiteralPath $root -Name OriginalEnabled);Set-VMHost -EnableEnhancedSessionMode $original
    if([bool](Get-VMHost).EnableEnhancedSessionMode -ne $original){throw 'HYPERV_CONSOLE_POLICY'}
    if(Test-Path -LiteralPath (Join-Path $root 'Owners')){Remove-Item -LiteralPath (Join-Path $root 'Owners')}
    Remove-Item -LiteralPath $root
    return 'restored'
    }
}
function Assert-NoNetworkAdapter($Vm) {
    if(@(Get-VMNetworkAdapter -VM $Vm).Count -ne 0){throw 'BOUNDARY_NICS'}
}
function Bus-ServicePath($Data) {
    if($Data.workspaceId -ne $o.WorkspaceId -or ([string]$Data.serviceId) -notmatch '^[a-fA-F0-9-]{36}$'){throw 'VM_SCOPE'}
    return 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Virtualization\GuestCommunicationServices\'+([guid]$Data.serviceId).ToString()
}
function Clipboard-ServicePath($Data) {
    if($Data.workspaceId -ne $o.WorkspaceId -or ([string]$Data.clipboardServiceId) -notmatch '^[a-fA-F0-9-]{36}$'){throw 'VM_SCOPE'}
    return 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Virtualization\GuestCommunicationServices\'+([guid]$Data.clipboardServiceId).ToString()
}
function Verify-BusService($Data,$Vm) {
    Assert-NoNetworkAdapter $Vm
    Verify-Console $Vm
    $path=Bus-ServicePath $Data;$expected='Claudome '+[string]$Vm.Id+' '+[string]$o.WorkspaceId
    if(-not(Test-Path -LiteralPath $path) -or (Get-ItemPropertyValue -LiteralPath $path -Name ElementName) -ne $expected){throw 'BOUNDARY_SERVICE'}
    if($Data.PSObject.Properties['clipboardServiceId'] -and -not [string]::IsNullOrWhiteSpace([string]$Data.clipboardServiceId)) {
        $clipPath=Clipboard-ServicePath $Data;$clipExpected='ClaudomeClipboard '+[string]$Vm.Id+' '+[string]$o.WorkspaceId
        if(-not(Test-Path -LiteralPath $clipPath) -or (Get-ItemPropertyValue -LiteralPath $clipPath -Name ElementName) -ne $clipExpected){throw 'BOUNDARY_SERVICE'}
    }
    $metadata=@(Get-VMIntegrationService -VM $Vm | Where-Object {$_.Id.ToString() -match '2a34b1c2-fd73-4043-8a5b-dd2159bc743f' -or $_.Name -match 'Key-Value|Data Exchange|数据交换|键值'})
    if($metadata.Count -ne 1 -or $metadata[0].Enabled){throw 'BOUNDARY_METADATA'}
}
function Send-InstallProgress([string]$Step,$Percent=$null) {
    if($Step -notin @('recovery','disk','apply-image','boot','cleanup')){throw 'HYPERV_STEP_FAILED'}
    if($null -ne $Percent -and ($Percent -lt 0 -or $Percent -gt 100)){throw 'HYPERV_STEP_FAILED'}
    if($writer){$writer.WriteLine((@{event='install-progress';step=$Step;percent=$Percent} | ConvertTo-Json -Compress))}
}
function Convert-DismPercent([string]$Line) {
    foreach($m in [regex]::Matches($Line,'(?<![0-9])([0-9]{1,3}(?:\.[0-9]+)?)%')) {
        $number=[double]::Parse($m.Groups[1].Value,[Globalization.CultureInfo]::InvariantCulture)
        if($number -ge 0 -and $number -le 100){return $number}
    }
    return $null
}
function Apply-WindowsImageWithProgress([string]$Source,[int]$Index,[string]$Target) {
    $start=[Diagnostics.ProcessStartInfo]::new((Join-Path $env:WINDIR 'System32\dism.exe'))
    $start.UseShellExecute=$false;$start.CreateNoWindow=$true;$start.RedirectStandardOutput=$true;$start.RedirectStandardError=$true
    foreach($arg in @('/English','/Apply-Image',('/ImageFile:'+$Source),('/Index:'+$Index),('/ApplyDir:'+$Target),'/CheckIntegrity','/Verify')){$start.ArgumentList.Add($arg)}
    $process=[Diagnostics.Process]::Start($start)
    if(-not $process){throw 'WINDOWS_IMAGE_APPLY_FAILED'}
    $errorTask=$process.StandardError.ReadToEndAsync();$line=[Text.StringBuilder]::new();$last=-1
    try {
        Send-InstallProgress 'apply-image' 0
        while(($value=$process.StandardOutput.Read()) -ne -1) {
            if($value -in @(10,13)) {
                $percent=Convert-DismPercent $line.ToString();$null=$line.Clear()
                if($null -ne $percent -and [int]$percent -ne $last){$last=[int]$percent;Send-InstallProgress 'apply-image' $percent}
            }elseif($line.Length -lt 4096){$null=$line.Append([char]$value)}
        }
        $process.WaitForExit();$null=$errorTask.GetAwaiter().GetResult()
        if($process.ExitCode -ne 0){
            $script:windowsNativeCode=$process.ExitCode
            throw 'WINDOWS_IMAGE_APPLY_FAILED'
        }
        Send-InstallProgress 'apply-image' 100
    }finally{
        # If the UI pipe closes, keep draining until DISM exits before the VHD
        # is unmounted. A pause never leaves a detached installer writing a disk.
        $drain=$process.StandardOutput.ReadToEndAsync();$process.WaitForExit()
        $null=$drain.GetAwaiter().GetResult();$null=$errorTask.GetAwaiter().GetResult();$process.Dispose()
    }
}
function Clear-FailedWindowsDisks($Vm) {
    $journal=Assert-LocalPath (Join-Path $Vm.Path '.windows-install.json') $Vm.Path
    if(-not(Test-Path -LiteralPath $journal)){return @{deleted=0;remaining=0}}
    $c=Get-WindowsCheckpoint $Vm -AllowAttached
    if($c.phase -ne 'ready'){throw 'DISK_SCOPE'}
    $active=Assert-InstallDiskPath ([string]$c.diskPath) $Vm
    $references=@()
    foreach($other in @(Get-VM)) {
        $references+=@(Get-VMHardDiskDrive -VM $other | ForEach-Object {[IO.Path]::GetFullPath($_.Path)})
        foreach($snapshot in @(Get-VMSnapshot -VM $other)){$references+=@(Get-VMHardDiskDrive -VMSnapshot $snapshot | ForEach-Object {[IO.Path]::GetFullPath($_.Path)})}
    }
    $allReferences=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach($reference in $references) {
        $walk=$reference;$depth=0
        while($walk) {
            $full=[IO.Path]::GetFullPath($walk)
            if(-not $allReferences.Add($full)){break}
            if(++$depth -gt 128){throw 'DISK_SCOPE'}
            $diskInfo=Get-VHD -Path $full;$walk=[string]$diskInfo.ParentPath
        }
    }
    $references=@($allReferences)
    # Check every target first. Deletion is limited to checkpoint-listed files
    # directly within this task's VM directory; no recursive directory cleanup.
    $plan=@()
    foreach($old in @($c.preservedDisks | Sort-Object -Unique)) {
        $path=Assert-InstallDiskPath ([string]$old) $Vm
        if([IO.Path]::GetDirectoryName($path) -ne [IO.Path]::GetFullPath($Vm.Path).TrimEnd('\') -or $path -eq $active -or $path -in $references){throw 'DISK_SCOPE'}
        if(Test-Path -LiteralPath $path){$info=Get-Item -LiteralPath $path;$plan+=@(@{path=$path;length=$info.Length;time=$info.LastWriteTimeUtc})}
    }
    $deleted=0;Send-InstallProgress 'cleanup'
    foreach($item in $plan) {
        try {
            $null=Assert-InstallDiskPath $item.path $Vm;$info=Get-Item -LiteralPath $item.path
            if($info.Length -ne $item.length -or $info.LastWriteTimeUtc -ne $item.time){continue}
            # An in-use/mounted VHD cannot be deleted; no Force or dismount here.
            Remove-Item -LiteralPath $item.path -ErrorAction Stop;$deleted++
            $c.preservedDisks=@($c.preservedDisks | Where-Object {$_ -ne $item.path})
            Save-WindowsCheckpoint $journal $c
        }catch [IO.IOException] {}catch [UnauthorizedAccessException] {}
    }
    $c.preservedDisks=@($c.preservedDisks | Where-Object {Test-Path -LiteralPath $_})
    Save-WindowsCheckpoint $journal $c
    return @{deleted=$deleted;remaining=@($c.preservedDisks).Count}
}

function Save-WindowsCheckpoint([string]$Path,$Checkpoint) {
    $null=Assert-LocalPath $Path $o.Root
    $temporary=Assert-LocalPath ($Path+'.new') $o.Root
    $Checkpoint | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $temporary -Encoding utf8NoBOM
    Move-Item -LiteralPath $temporary -Destination $Path -Force
}
function Assert-InstallDiskPath([string]$Path,$Vm) {
    $full=Assert-LocalPath $Path $Vm.Path
    if([IO.Path]::GetFileName($full) -notmatch '^Windows11(?:-retry-[a-f0-9]{32})?\.vhdx$'){throw 'DISK_SCOPE'}
    return $full
}
function Assert-InstallDrives($Vm,[string]$Path) {
    $drives=@(Get-VMHardDiskDrive -VM $Vm)
    if($drives.Count -gt 1 -or @($drives | Where-Object {[IO.Path]::GetFullPath($_.Path) -ne $Path}).Count){throw 'DISK_SCOPE'}
    return $drives
}
function Get-WindowsCheckpoint($Vm,[switch]$AllowAttached) {
    $path=Assert-LocalPath (Join-Path $Vm.Path '.windows-install.json') $Vm.Path
    $disk=Assert-InstallDiskPath (Join-Path $Vm.Path 'Windows11.vhdx') $Vm
    $hadCheckpoint=Test-Path -LiteralPath $path
    if($hadCheckpoint) {
        if((Get-Item -LiteralPath $path).Length -gt 65536){throw 'DISK_SCOPE'}
        $c=Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -AsHashtable
        if($c.schema -ne 1 -or $c.vmId -ne [string]$Vm.Id -or $c.workspaceId -ne $o.WorkspaceId -or $c.isoSha256 -ne $o.IsoSha256 -or $c.imageIndex -ne $o.WindowsImageIndex -or $c.userName -ne $o.UserName -or $c.diskGb -ne $o.DiskGb -or $c.phase -notin @('planned','applying','image-ready','ready') -or @($c.preservedDisks).Count -gt 128){throw 'DISK_SCOPE'}
        $disk=Assert-InstallDiskPath ([string]$c.diskPath) $Vm
        foreach($old in @($c.preservedDisks)){$null=Assert-InstallDiskPath ([string]$old) $Vm}
    } else {
        # Import only the old installer's completed, task-scoped marker. An
        # incomplete disk is never formatted again or inferred to be bootable.
        $ready=Assert-LocalPath (Join-Path $Vm.Path '.windows-applied') $Vm.Path
        $legacy=(Test-Path -LiteralPath $ready) -and (Get-Content -LiteralPath $ready -Raw).Trim() -eq 'applied'
        $c=@{schema=1;vmId=[string]$Vm.Id;workspaceId=[string]$o.WorkspaceId;isoSha256=[string]$o.IsoSha256;imageIndex=[int]$o.WindowsImageIndex;userName=[string]$o.UserName;diskGb=[int]$o.DiskGb;diskPath=$disk;diskId='';phase='planned';preservedDisks=@()}
        if($legacy){$vhd=Get-VHD -Path $disk;$c.diskId=[string]$vhd.DiskIdentifier;$c.phase='image-ready'}
    }
    if($AllowAttached -and $c.phase -ne 'ready'){throw 'DISK_SCOPE'}
    $drives=@(Assert-InstallDrives $Vm $disk)
    if($c.phase -notin @('image-ready','ready') -and $drives.Count){throw 'HYPERV_DISK_RECOVERY'}
    if($c.phase -in @('image-ready','ready')) {
        $null=Confirm-WindowsDisk $c $Vm -AllowAttached:$AllowAttached
    } elseif(Test-Path -LiteralPath $disk) {
        # A partially applied Windows image cannot be resumed with DISM safely.
        # Keep it byte-for-byte; a new generation uses a different filename.
        if($drives.Count -or @($c.preservedDisks).Count -ge 128){throw 'HYPERV_DISK_RECOVERY'}
        $c.preservedDisks=@($c.preservedDisks)+@($disk)
        $c.diskPath=Assert-InstallDiskPath (Join-Path $Vm.Path ('Windows11-retry-'+[guid]::NewGuid().ToString('N')+'.vhdx')) $Vm
        $c.diskId='';$c.phase='planned'
    } elseif($c.phase -ne 'planned') {throw 'HYPERV_DISK_RECOVERY'}
    if(-not $hadCheckpoint -or $c.phase -ne 'ready'){Save-WindowsCheckpoint $path $c}
    return $c
}
# diskGb stays the original installation size. Only the disk bound to the ready
# checkpoint can have an independently confirmed or pending absolute capacity.
function Test-WindowsDiskCapacity($Checkpoint,[long]$Actual) {
    $isInt={param($v) $v -is [long] -or $v -is [int]}
    $initial=[long]$o.DiskGb*1GB
    $confirmed=$initial
    if($Checkpoint.Contains('confirmedDiskBytes')) {
        $cb=$Checkpoint.confirmedDiskBytes
        if($Checkpoint.phase -ne 'ready' -or -not (& $isInt $cb) -or [long]$cb -lt $initial -or [long]$cb -gt 64TB -or ([long]$cb % 1GB) -ne 0){return $false}
        $confirmed=[long]$cb
    }
    if(-not $Checkpoint.Contains('diskExpansion')){return $Actual -eq $confirmed}
    $r=$Checkpoint.diskExpansion
    if($Checkpoint.phase -ne 'ready' -or $r -isnot [System.Collections.IDictionary] -or $r.schema -ne 1 -or
        -not (& $isInt $r.from) -or -not (& $isInt $r.to) -or -not (& $isInt $r.partitionBytes) -or
        -not (& $isInt $r.partitionOffset) -or -not (& $isInt $r.partitionNumber)){return $false}
    $from=[long]$r.from;$to=[long]$r.to;$pb=[long]$r.partitionBytes;$po=[long]$r.partitionOffset;$pn=[long]$r.partitionNumber
    if($from -ne $confirmed -or $to -le $from -or $to -gt 64TB -or ($to % 1GB) -ne 0 -or
        $r.vmId -ne $Checkpoint.vmId -or $r.diskId -ne $Checkpoint.diskId -or $r.diskPath -ne $Checkpoint.diskPath -or
        $r.stage -notin @('prepared','disk-expanded') -or $r.leaveOff -isnot [bool] -or
        $pb -le 0 -or $pb -ge $from -or $po -le 0 -or $po -gt ($from-$pb) -or
        $pn -le 0 -or $pn -gt 128 -or $r.guestDiskId -notmatch '^\{?[a-fA-F0-9-]{36}\}?$'){return $false}
    return ($Actual -eq $to -or ($r.stage -eq 'prepared' -and $Actual -eq $from))
}
function Confirm-WindowsDisk($Checkpoint,$Vm,[switch]$AllowAttached) {
    $path=Assert-InstallDiskPath ([string]$Checkpoint.diskPath) $Vm
    $vhd=Get-VHD -Path $path
    if([IO.Path]::GetFullPath($vhd.Path) -ne $path -or [string]$vhd.DiskIdentifier -ne $Checkpoint.diskId -or -not $Checkpoint.diskId -or -not (Test-WindowsDiskCapacity $Checkpoint $vhd.Size) -or $vhd.VhdFormat -ne 'VHDX' -or $vhd.VhdType -ne 'Dynamic' -or $vhd.ParentPath){throw 'DISK_SCOPE'}
    if($vhd.Attached -and -not $AllowAttached){throw 'HYPERV_DISK_MOUNTED'}
    return $vhd
}
function Get-DiskExpansionTarget($Data) {
    $vm=Target-VM $Data
    $owner=Assert-LocalPath (Join-Path (Join-Path $o.Root ('machines\'+$o.VmName)) '.claude-hyperv-owner.json') $o.Root
    if(-not (Test-OwnedVmMarker $owner ([string]$o.WorkspaceId) ([string]$o.VmName))){throw 'EXPAND_OWNERSHIP'}
    $marker=[IO.File]::ReadAllText($owner) | ConvertFrom-Json -AsHashtable
    if([string]$marker.vmId -ne [string]$vm.Id -or $vm.Generation -ne 2){throw 'EXPAND_OWNERSHIP'}
    if(@(Get-VMSnapshot -VM $vm).Count -or $vm.AutomaticCheckpointsEnabled){throw 'EXPAND_CHECKPOINT'}
    $sec=Get-VMSecurity -VM $vm
    if(-not $sec -or $sec.Shielded -or $sec.EncryptStateAndVmMigrationTraffic){throw 'EXPAND_ENCRYPTED'}
    if(@(Get-VMNetworkAdapter -VM $vm).Count){throw 'EXPAND_OWNERSHIP'}
    $path=Assert-LocalPath (Join-Path $vm.Path '.windows-install.json') $vm.Path
    if(-not [IO.File]::Exists($path) -or ([IO.FileInfo]::new($path)).Length -gt 65536){throw 'EXPAND_OWNERSHIP'}
    $c=[IO.File]::ReadAllText($path) | ConvertFrom-Json -AsHashtable
    if($c.schema -ne 1 -or $c.vmId -ne [string]$vm.Id -or $c.workspaceId -ne $o.WorkspaceId -or $c.isoSha256 -ne $o.IsoSha256 -or
        $c.imageIndex -ne $o.WindowsImageIndex -or $c.userName -ne $o.UserName -or $c.diskGb -ne $o.DiskGb -or $c.phase -ne 'ready' -or @($c.preservedDisks).Count -gt 128){throw 'EXPAND_OWNERSHIP'}
    $disk=Assert-InstallDiskPath ([string]$c.diskPath) $vm
    if(@(Assert-InstallDrives $vm $disk).Count -ne 1){throw 'EXPAND_OWNERSHIP'}
    $vhd=Confirm-WindowsDisk $c $vm -AllowAttached
    if(([IO.File]::GetAttributes($disk) -band [IO.FileAttributes]::Encrypted)){throw 'EXPAND_ENCRYPTED'}
    return @{vm=$vm; checkpoint=$c; checkpointPath=$path; disk=$disk; vhd=$vhd; pending=$c.diskExpansion}
}
function Get-ExpansionVolume([string]$Path) {
    if(-not [IO.Path]::IsPathFullyQualified($Path) -or $Path.StartsWith('\\')){throw 'EXPAND_HOST_SPACE'}
    try {
        # Resolve the volume from the actual file rather than assume the drive letter is the volume.
        $vol=@(Get-Volume -FilePath $Path -ErrorAction Stop)
        if($vol.Count -ne 1 -or $vol[0].DriveType -notin @('Fixed','Removable') -or $vol[0].FileSystem -notin @('NTFS','ReFS') -or
            -not $vol[0].UniqueId -or $null -eq $vol[0].SizeRemaining){throw 'EXPAND_HOST_SPACE'}
        return @{ free=[long]$vol[0].SizeRemaining; id=[string]$vol[0].UniqueId }
    }catch{throw 'EXPAND_HOST_SPACE'}
}
function Test-DiskExpansionGuestReached($Plan,[long]$PartitionBytes,[long]$VolumeBytes) {
    if(-not $Plan){return $false}
    $isInt={param($v) $v -is [long] -or $v -is [int]}
    if(-not (& $isInt $Plan.partitionBytes) -or -not (& $isInt $Plan.from) -or -not (& $isInt $Plan.to)){return $false}
    $min=[long]$Plan.partitionBytes+([long]$Plan.to-[long]$Plan.from)-16MB
    return ($PartitionBytes -ge $min -and $VolumeBytes -ge ($min-16MB))
}
function Get-DiskExpansionReport($Target,$Data=$null) {
    $r=$Target.pending
    $size=[long]$Target.vhd.Size
    $isInt={param($v) $v -is [long] -or $v -is [int]}
    $confirmed=[long]$o.DiskGb*1GB
    if($Target.checkpoint.Contains('confirmedDiskBytes') -and (& $isInt $Target.checkpoint.confirmedDiskBytes)) {
        $confirmed=[long]$Target.checkpoint.confirmedDiskBytes
    }
    $last=$null
    if($Target.checkpoint.Contains('lastDiskExpansion') -and $Target.checkpoint.lastDiskExpansion -is [System.Collections.IDictionary]) {
        $le=$Target.checkpoint.lastDiskExpansion
        if((& $isInt $le.from) -and (& $isInt $le.to) -and (& $isInt $le.volumeBytes) -and $le.diskId) {
            $cleanupEligible=$false
            $backupSize=0L
            $backupFsVol=''
            $backupFsId=''
            $backupSha=''
            if($le.Contains('backupIdentity') -and $le.backupIdentity -is [System.Collections.IDictionary]) {
                $biMeta=$le.backupIdentity
                if($biMeta.Contains('fsVolumeSerial')){$backupFsVol=[string]$biMeta.fsVolumeSerial}
                if($biMeta.Contains('fsFileId')){$backupFsId=[string]$biMeta.fsFileId}
                if($biMeta.Contains('headerSha256')){$backupSha=[string]$biMeta.headerSha256}
            }
            if(-not $r -and [long]$le.to -eq $size -and $confirmed -eq $size -and
                $le.Contains('backupIdentity') -and $le.backupIdentity -is [System.Collections.IDictionary]) {
                $check=Test-DiskExpansionBackupCleanupEligible $Target $le
                $cleanupEligible=[bool]$check.eligible
                $backupSize=[long]$check.fileLength
            }
            $last=@{
                recordId=if($le.Contains('recordId')){[string]$le.recordId}else{''}
                vmId=if($le.Contains('vmId')){[string]$le.vmId}else{''}
                diskPath=if($le.Contains('diskPath')){[string]$le.diskPath}else{''}
                diskId=[string]$le.diskId
                from=[long]$le.from
                to=[long]$le.to
                prePartitionBytes=if($le.Contains('prePartitionBytes') -and (& $isInt $le.prePartitionBytes)){[long]$le.prePartitionBytes}else{0L}
                partitionBytes=if($le.Contains('partitionBytes') -and (& $isInt $le.partitionBytes)){[long]$le.partitionBytes}else{0L}
                volumeBytes=[long]$le.volumeBytes
                backupPath=if($le.Contains('backupPath')){[string]$le.backupPath}else{''}
                backupCleanupEligible=$cleanupEligible
                backupSizeBytes=$backupSize
                backupFsVolumeSerial=$backupFsVol
                backupFsFileId=$backupFsId
                backupHeaderSha256=$backupSha
                completedUtc=if($le.Contains('completedUtc')){[string]$le.completedUtc}else{''}
            }
        }
    }
    $guestKnown=$false;$guestVol=0L;$guestPart=0L;$guestBlocker='';$guestDefaultEnc=$false
    # Only probe guest C: read-only if VM is already running and caller passed credentials; never power on a stopped VM.
    if($Target.vm.State -eq 'Running' -and $null -ne $Data -and -not [string]::IsNullOrEmpty([string]$Data.password)) {
        try {
            $g=Invoke-DiskExpansionGuest $Data $size $r $false 1 $false
            $guestKnown=$true;$guestVol=[long]$g.volumeBytes;$guestPart=[long]$g.partitionBytes;$guestDefaultEnc=[bool]$g.unprotectedDefaultEncryption
        } catch {
            $code=$_.Exception.Message
            if($code -match '^EXPAND_(LAYOUT|ENCRYPTED|GUEST_CHANNEL)$'){$guestBlocker=$code}
        }
    }
    $volumePending=[bool]($r -and $size -eq [long]$r.to)
    $guestReached=[bool]($volumePending -and $guestKnown -and (Test-DiskExpansionGuestReached $r $guestPart $guestVol))
    return @{vmId=[string]$Target.vm.Id; state=[string]$Target.vm.State; diskPath=$Target.disk; diskId=[string]$Target.vhd.DiskIdentifier; vhdBytes=$size;
        vhdFileBytes=if($Target.vhd.FileSize -gt 0){[long]$Target.vhd.FileSize}else{0L};
        freeBytes=(Get-ExpansionVolume $Target.disk).free; fromBytes=if($r){[long]$r.from}else{$size}; targetBytes=if($r){[long]$r.to}else{0L};
        pending=[bool]$r; volumePending=$volumePending; leaveOff=if($r){[bool]$r.leaveOff}else{$Target.vm.State -eq 'Off'};
        pendingPartitionBytes=if($r -and (& $isInt $r.partitionBytes)){[long]$r.partitionBytes}else{0L};
        guestVolumeKnown=$guestKnown; guestVolumeBytes=$guestVol; guestPartitionBytes=$guestPart; guestVolumeReached=$guestReached; guestBlocker=$guestBlocker;
        guestDefaultEncryption=$guestDefaultEnc; confirmedDiskBytes=$confirmed; lastExpansion=$last}
}
function Resolve-DiskExpansionAutoBackupDir($Target,$Data) {
    $raw=if($null -ne $Data -and -not [string]::IsNullOrWhiteSpace([string]$Data.backupDirectory)){[string]$Data.backupDirectory}else{Join-Path $o.Root ('disk-backups\'+$o.VmName)}
    try {
        $root=[IO.Path]::GetPathRoot($raw)
        if([string]::IsNullOrWhiteSpace($root)){throw 'EXPAND_BACKUP'}
        $full=Assert-LocalPath $raw $root
        $vmDir=[IO.Path]::GetFullPath((Join-Path $o.Root ('machines\'+$o.VmName))).TrimEnd('\')+'\'
        $diskDir=[IO.Path]::GetFullPath((Split-Path -Parent $Target.disk)).TrimEnd('\')+'\'
        $fullSlash=$full.TrimEnd('\')+'\'
        if($fullSlash.StartsWith($vmDir,[StringComparison]::OrdinalIgnoreCase) -or
            $fullSlash.StartsWith($diskDir,[StringComparison]::OrdinalIgnoreCase)){throw 'EXPAND_BACKUP'}
        $probe=$full
        while(-not (Test-Path -LiteralPath $probe) -and $probe -ne $root) { $probe=Split-Path -Parent $probe }
        $vol=Get-ExpansionVolume $probe
        return @{ dir=$full; volume=$vol }
    } catch { throw 'EXPAND_BACKUP' }
}
function Assert-DiskExpansionAutoBackupSpace($Target,$BackupInfo,[long]$From,[long]$To) {
    $diskVol=Get-ExpansionVolume $Target.disk
    $fileBytes=if($Target.vhd.FileSize -gt 0){[long]$Target.vhd.FileSize}else{[long]([IO.FileInfo]::new($Target.disk)).Length}
    if($BackupInfo.volume.id -eq $diskVol.id) {
        if($diskVol.free -lt ($fileBytes+($To-$From)+1GB)){throw 'EXPAND_HOST_SPACE'}
    } else {
        if($diskVol.free -lt (($To-$From)+512MB) -or $BackupInfo.volume.free -lt ($fileBytes+512MB)){throw 'EXPAND_HOST_SPACE'}
    }
}
function Send-DiskExpansionProgress([string]$Stage,[string]$Message,$Percent=$null) {
    if($null -ne $Percent){$Percent=[math]::Max(0,[math]::Min(100,[int]$Percent))}
    if($writer){$writer.WriteLine((@{event='disk-expansion-progress';stage=$Stage;message=$Message;percent=$Percent} | ConvertTo-Json -Compress))}
}
function New-DiskExpansionBackupCandidatePath([string]$Dir,[int]$Attempt) {
    $stamp=[datetime]::Now.ToString('yyyyMMdd-HHmmss')
    $suffix=[guid]::NewGuid().ToString('N').Substring(0,8)
    return (Join-Path $Dir ("Windows11-pre-expand-$stamp-$suffix.vhdx"))
}
function New-DiskExpansionAutoBackup($Target,$BackupInfo,[long]$From,[long]$To) {
    Assert-DiskExpansionAutoBackupSpace $Target $BackupInfo $From $To
    $null=[IO.Directory]::CreateDirectory($BackupInfo.dir)
    $dest=''
    $createdDest=$false
    try {
        $total=[long]([IO.FileInfo]::new($Target.disk)).Length
        $totalGib=[math]::Round($total/1GB,2)
        Send-DiskExpansionProgress 'backup' ("步骤 3/5：正在自动创建离线备份（0 / $totalGib GiB，0%）…") 25
        $buf=New-Object byte[] (4*1024*1024)
        $copied=0L
        $lastReport=[Diagnostics.Stopwatch]::StartNew()
        $srcStream=[IO.File]::Open($Target.disk,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
        try {
            $dstStream=$null
            for($attempt=0;$attempt -lt 8;$attempt++) {
                $candidate=New-DiskExpansionBackupCandidatePath $BackupInfo.dir $attempt
                try {
                    $dstStream=[IO.File]::Open($candidate,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
                    $dest=$candidate
                    $createdDest=$true
                    break
                } catch [IO.IOException] {
                    if([IO.File]::Exists($candidate)){ continue }
                    throw
                }
            }
            if(-not $createdDest -or $null -eq $dstStream){ throw 'EXPAND_BACKUP' }
            try {
                while(($read=$srcStream.Read($buf,0,$buf.Length)) -gt 0) {
                    $dstStream.Write($buf,0,$read)
                    $copied+=$read
                    if($total -gt 0 -and $lastReport.ElapsedMilliseconds -ge 900) {
                        $ratio=[math]::Min(1.0,[double]$copied/[double]$total)
                        $copyPct=[int][math]::Round($ratio*100)
                        $overallPct=25+[int][math]::Round($ratio*43)
                        $copiedGib=[math]::Round($copied/1GB,2)
                        Send-DiskExpansionProgress 'backup' ("步骤 3/5：正在自动创建离线备份（$copiedGib / $totalGib GiB，$copyPct%）…") $overallPct
                        $lastReport.Restart()
                    }
                }
                $dstStream.Flush($true)
            } finally { $dstStream.Dispose() }
        } finally { $srcStream.Dispose() }
        Send-DiskExpansionProgress 'verify-backup' '步骤 3/5：离线备份已复制，正在执行 Test-VHD 完整性校验…' 70
        $identity=Assert-DiskExpansionBackup $Target $dest $From $To
        return $identity
    } catch {
        if($createdDest -and -not [string]::IsNullOrEmpty($dest) -and [IO.File]::Exists($dest)){try{[IO.File]::Delete($dest)}catch{}}
        if($_.Exception.Message -eq 'EXPAND_HOST_SPACE'){throw 'EXPAND_HOST_SPACE'}
        throw 'EXPAND_BACKUP'
    }
}
function Ensure-DiskExpansionNativeHelper {
    if('ClaudomeDiskExpandNativeV2' -as [type]){ return }
    Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

public sealed class ClaudomeBackupHandleInfoV2
{
    public long FileLength { get; set; }
    public long CreationUtcTicks { get; set; }
    public long LastWriteUtcTicks { get; set; }
    public string HeaderSha256 { get; set; } = "";
    public string FsVolumeSerial { get; set; } = "";
    public string FsFileId { get; set; } = "";
}

public static class ClaudomeDiskExpandNativeV2
{
    private const uint GENERIC_READ = 0x80000000;
    private const uint DELETE = 0x00010000;
    private const uint FILE_SHARE_NONE = 0;
    private const uint FILE_SHARE_READ = 1;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x10;
    private const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x400;
    private const int FileDispositionInfo = 4;
    private const int FileIdInfo = 18;
    private const int EdgeBytes = 2 * 1024 * 1024;

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME { public uint Low; public uint High; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint FileAttributes;
        public FILETIME CreationTime;
        public FILETIME LastAccessTime;
        public FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_DISPOSITION_INFO { [MarshalAs(UnmanagedType.U1)] public bool DeleteFile; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out BY_HANDLE_FILE_INFORMATION lpFileInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle hFile, int FileInformationClass, IntPtr lpFileInformation, uint dwBufferSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFilePointerEx(SafeFileHandle hFile, long liDistanceToMove, out long lpNewFilePointer, uint dwMoveMethod);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(SafeFileHandle hFile, byte[] lpBuffer, uint nNumberOfBytesToRead, out uint lpNumberOfBytesRead, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle hFile, int FileInformationClass, ref FILE_DISPOSITION_INFO lpFileInformation, uint dwBufferSize);

    private static long ToTicks(FILETIME ft) => DateTime.FromFileTimeUtc(((long)ft.High << 32) | ft.Low).Ticks;

    private static void ReadFileIdInfo(SafeFileHandle handle, out string volumeSerial, out string fileId)
    {
        IntPtr buf = Marshal.AllocHGlobal(24);
        try
        {
            if (!GetFileInformationByHandleEx(handle, FileIdInfo, buf, 24))
                throw new IOException("file id failed: " + Marshal.GetLastWin32Error());
            ulong vol = unchecked((ulong)Marshal.ReadInt64(buf, 0));
            var idBytes = new byte[16];
            Marshal.Copy(IntPtr.Add(buf, 8), idBytes, 0, 16);
            volumeSerial = vol.ToString("x16");
            fileId = Convert.ToHexString(idBytes).ToLowerInvariant();
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static void HashRegion(SafeFileHandle handle, IncrementalHash hash, long offset, long length)
    {
        if (!SetFilePointerEx(handle, offset, out _, 0)) throw new IOException("seek failed");
        var buf = new byte[65536];
        long remaining = length;
        while (remaining > 0)
        {
            uint chunk = (uint)Math.Min(buf.Length, remaining);
            if (!ReadFile(handle, buf, chunk, out uint read, IntPtr.Zero)) throw new IOException("read failed");
            if (read == 0) break;
            hash.AppendData(buf, 0, (int)read);
            remaining -= read;
        }
    }

    private static ClaudomeBackupHandleInfoV2 ReadInfo(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info)) throw new IOException("stat failed");
        if ((info.FileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) != 0)
            throw new IOException("reparse or directory rejected");
        ReadFileIdInfo(handle, out var fsVolumeSerial, out var fsFileId);
        long len = ((long)info.FileSizeHigh << 32) | info.FileSizeLow;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (len <= (long)EdgeBytes * 2)
        {
            if (len > 0) HashRegion(handle, hash, 0, len);
        }
        else
        {
            HashRegion(handle, hash, 0, EdgeBytes);
            HashRegion(handle, hash, len - EdgeBytes, EdgeBytes);
        }
        return new ClaudomeBackupHandleInfoV2
        {
            FileLength = len,
            CreationUtcTicks = ToTicks(info.CreationTime),
            LastWriteUtcTicks = ToTicks(info.LastWriteTime),
            HeaderSha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(),
            FsVolumeSerial = fsVolumeSerial,
            FsFileId = fsFileId
        };
    }

    public static ClaudomeBackupHandleInfoV2 InspectHandle(string path)
    {
        using var handle = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException("open failed: " + Marshal.GetLastWin32Error());
        return ReadInfo(handle);
    }

    public static bool DeleteVerifiedHandle(
        string path,
        long expectedLen,
        long expectedCreationTicks,
        long expectedWriteTicks,
        string expectedHeaderSha256,
        string expectedFsVolumeSerial,
        string expectedFsFileId)
    {
        if (string.IsNullOrWhiteSpace(expectedHeaderSha256) ||
            string.IsNullOrWhiteSpace(expectedFsVolumeSerial) ||
            string.IsNullOrWhiteSpace(expectedFsFileId))
            return false;
        using var handle = CreateFileW(path, GENERIC_READ | DELETE, FILE_SHARE_NONE, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero);
        if (handle.IsInvalid) return false;
        var live = ReadInfo(handle);
        if (live.FileLength != expectedLen ||
            live.CreationUtcTicks != expectedCreationTicks ||
            live.LastWriteUtcTicks != expectedWriteTicks ||
            !string.Equals(live.HeaderSha256, expectedHeaderSha256, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(live.FsVolumeSerial, expectedFsVolumeSerial, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(live.FsFileId, expectedFsFileId, StringComparison.OrdinalIgnoreCase))
            return false;
        var disp = new FILE_DISPOSITION_INFO { DeleteFile = true };
        return SetFileInformationByHandle(handle, FileDispositionInfo, ref disp, (uint)Marshal.SizeOf<FILE_DISPOSITION_INFO>());
    }
}
'@
}
function Get-DiskExpansionBackupIdentity($Target,[string]$FullPath,$BackupVhd,$BackupVolume) {
    Ensure-DiskExpansionNativeHelper
    $h=[ClaudomeDiskExpandNativeV2]::InspectHandle($FullPath)
    return @{
        schema=1
        vmId=[string]$Target.vm.Id
        diskId=[string]$Target.vhd.DiskIdentifier
        path=$FullPath
        volumeId=[string]$BackupVolume.id
        fsVolumeSerial=[string]$h.FsVolumeSerial
        fsFileId=[string]$h.FsFileId
        fileLength=[long]$h.FileLength
        creationUtcTicks=[long]$h.CreationUtcTicks
        lastWriteUtcTicks=[long]$h.LastWriteUtcTicks
        headerSha256=[string]$h.HeaderSha256
        vhdBytes=[long]$BackupVhd.Size
    }
}
function Test-DiskExpansionBackupPathBoundary($Target,[string]$Path) {
    if([string]::IsNullOrWhiteSpace($Path) -or [IO.Path]::GetExtension($Path) -ne '.vhdx'){return $null}
    try {
        $full=Assert-LocalPath $Path ([IO.Path]::GetPathRoot($Path))
        $vol=Get-ExpansionVolume $full
        $vmDir=[IO.Path]::GetFullPath((Join-Path $o.Root ('machines\'+$o.VmName))).TrimEnd('\')+'\'
        $diskDir=[IO.Path]::GetFullPath((Split-Path -Parent $Target.disk)).TrimEnd('\')+'\'
        if($full.Equals($Target.disk,[StringComparison]::OrdinalIgnoreCase) -or
            $full.StartsWith($vmDir,[StringComparison]::OrdinalIgnoreCase) -or
            $full.StartsWith($diskDir,[StringComparison]::OrdinalIgnoreCase)){return $null}
        return @{ path=$full; volume=$vol }
    } catch { return $null }
}
function Test-DiskExpansionBackupReferenced([string]$FullPath) {
    foreach($candidateVm in @(Get-VM)) {
        $references=@(Get-VMHardDiskDrive -VM $candidateVm)
        foreach($snapshot in @(Get-VMSnapshot -VM $candidateVm)) { $references+=@(Get-VMHardDiskDrive -VMSnapshot $snapshot) }
        foreach($drive in $references) {
            if(-not $drive.Path){continue}
            $candidate=[IO.Path]::GetFullPath([string]$drive.Path)
            for($depth=0; $depth -lt 32; $depth++) {
                if($candidate.Equals($FullPath,[StringComparison]::OrdinalIgnoreCase)){return $true}
                if([IO.Path]::GetExtension($candidate) -notin @('.avhdx','.avhd','.vhdx','.vhd')){break}
                try { $meta=Get-VHD -Path $candidate } catch { break }
                if(-not $meta.ParentPath){break}
                $candidate=[IO.Path]::GetFullPath([string]$meta.ParentPath,[IO.Path]::GetDirectoryName($candidate))
            }
        }
    }
    return $false
}
function Test-DiskExpansionBackupCleanupEligible($Target,$LastEntry) {
    $isInt={param($v) $v -is [long] -or $v -is [int]}
    $no=@{eligible=$false;fileLength=0L;reason='EXPAND_BACKUP_CLEANUP_BLOCKED';path=''}
    if(-not $LastEntry -or -not $LastEntry.Contains('backupIdentity') -or -not ($LastEntry.backupIdentity -is [System.Collections.IDictionary])){return $no}
    $bi=$LastEntry.backupIdentity
    if($bi.schema -ne 1 -or [string]$bi.vmId -ne [string]$Target.vm.Id -or [string]$bi.diskId -ne [string]$Target.vhd.DiskIdentifier -or
        [string]$LastEntry.vmId -ne [string]$Target.vm.Id -or [string]$LastEntry.diskId -ne [string]$Target.vhd.DiskIdentifier -or
        [string]::IsNullOrWhiteSpace([string]$LastEntry.recordId) -or [string]::IsNullOrWhiteSpace([string]$LastEntry.completedUtc) -or
        -not (& $isInt $bi.fileLength) -or -not (& $isInt $bi.creationUtcTicks) -or -not (& $isInt $bi.lastWriteUtcTicks) -or -not (& $isInt $bi.vhdBytes) -or
        [string]::IsNullOrWhiteSpace([string]$bi.path) -or [string]::IsNullOrWhiteSpace([string]$bi.volumeId) -or
        [string]::IsNullOrWhiteSpace([string]$bi.headerSha256) -or
        [string]::IsNullOrWhiteSpace([string]$bi.fsVolumeSerial) -or [string]::IsNullOrWhiteSpace([string]$bi.fsFileId)){return $no}
    if([string]$bi.fsVolumeSerial -notmatch '^[a-fA-F0-9]{16}$' -or [string]$bi.fsFileId -notmatch '^[a-fA-F0-9]{32}$'){return $no}
    $bound=Test-DiskExpansionBackupPathBoundary $Target ([string]$bi.path)
    if(-not $bound -or $bound.path -ne [string]$bi.path -or [string]$bound.volume.id -ne [string]$bi.volumeId){return @{eligible=$false;fileLength=0L;reason='EXPAND_BACKUP_CLEANUP_MISMATCH';path=[string]$bi.path}}
    if(-not [IO.File]::Exists($bound.path)){return @{eligible=$false;fileLength=0L;reason='EXPAND_BACKUP_CLEANUP_MISMATCH';path=$bound.path}}
    if(Test-DiskExpansionBackupReferenced $bound.path){return @{eligible=$false;fileLength=0L;reason='EXPAND_BACKUP_CLEANUP_REFERENCED';path=$bound.path}}
    try {
        $vhdMeta=Get-VHD -Path $bound.path
        if($vhdMeta.Attached -or $vhdMeta.ParentPath -or $vhdMeta.VhdFormat -ne 'VHDX' -or $vhdMeta.VhdType -ne 'Dynamic' -or
            [string]$vhdMeta.DiskIdentifier -ne [string]$bi.diskId -or [long]$vhdMeta.Size -ne [long]$bi.vhdBytes){
            return @{eligible=$false;fileLength=0L;reason=if($vhdMeta.Attached){'EXPAND_BACKUP_CLEANUP_REFERENCED'}else{'EXPAND_BACKUP_CLEANUP_MISMATCH'};path=$bound.path}
        }
        Ensure-DiskExpansionNativeHelper
        $live=[ClaudomeDiskExpandNativeV2]::InspectHandle($bound.path)
        if($live.FileLength -ne [long]$bi.fileLength -or $live.CreationUtcTicks -ne [long]$bi.creationUtcTicks -or
            $live.LastWriteUtcTicks -ne [long]$bi.lastWriteUtcTicks -or
            -not [string]::Equals($live.HeaderSha256,[string]$bi.headerSha256,[StringComparison]::OrdinalIgnoreCase) -or
            -not [string]::Equals($live.FsVolumeSerial,[string]$bi.fsVolumeSerial,[StringComparison]::OrdinalIgnoreCase) -or
            -not [string]::Equals($live.FsFileId,[string]$bi.fsFileId,[StringComparison]::OrdinalIgnoreCase)){
            return @{eligible=$false;fileLength=0L;reason='EXPAND_BACKUP_CLEANUP_MISMATCH';path=$bound.path}
        }
        return @{eligible=$true;fileLength=[long]$live.FileLength;reason='';path=$bound.path;identity=$bi}
    } catch {
        return @{eligible=$false;fileLength=0L;reason='EXPAND_BACKUP_CLEANUP_MISMATCH';path=$bound.path}
    }
}
function Assert-DiskExpansionBackup($Target,[string]$Path,[long]$From,[long]$To) {
    $volume=Get-ExpansionVolume $Target.disk
    if($volume.free -lt (($To-$From)+512MB)){throw 'EXPAND_HOST_SPACE'}
    try {
        $bound=Test-DiskExpansionBackupPathBoundary $Target $Path
        if(-not $bound){throw 'EXPAND_BACKUP'}
        $full=$bound.path
        $backup=Get-VHD -Path $full
        if($backup.Attached -or $backup.ParentPath -or $backup.VhdFormat -ne 'VHDX' -or $backup.VhdType -ne 'Dynamic' -or
            [string]$backup.DiskIdentifier -ne [string]$Target.vhd.DiskIdentifier -or $backup.Size -ne $From -or -not (Test-VHD -Path $full -ErrorAction Stop)){throw 'EXPAND_BACKUP'}
        return (Get-DiskExpansionBackupIdentity $Target $full $backup $bound.volume)
    }catch{throw 'EXPAND_BACKUP'}
}
function Assert-ExpansionDiskNotShared($Target) {
    foreach($other in @(Get-VM | Where-Object { $_.Id -ne $Target.vm.Id })) {
        $references=@(Get-VMHardDiskDrive -VM $other)
        foreach($snapshot in @(Get-VMSnapshot -VM $other)) { $references+=@(Get-VMHardDiskDrive -VMSnapshot $snapshot) }
        foreach($drive in $references) {
            if(-not $drive.Path){continue}
            $candidate=[IO.Path]::GetFullPath([string]$drive.Path)
            for($depth=0; $depth -lt 32; $depth++) {
                if($candidate -eq $Target.disk){throw 'EXPAND_SHARED_DISK'}
                if([IO.Path]::GetExtension($candidate) -notin @('.avhdx','.avhd','.vhdx','.vhd')){throw 'EXPAND_SHARED_DISK'}
                try { $meta=Get-VHD -Path $candidate } catch { throw 'EXPAND_SHARED_DISK' }
                if([string]$meta.DiskIdentifier -eq [string]$Target.vhd.DiskIdentifier){throw 'EXPAND_SHARED_DISK'}
                if(-not $meta.ParentPath){break}
                if($depth -eq 31){throw 'EXPAND_SHARED_DISK'}
                $candidate=[IO.Path]::GetFullPath([string]$meta.ParentPath,[IO.Path]::GetDirectoryName($candidate))
            }
        }
    }
}
function Save-DiskExpansionCheckpoint($Target) {
    $path=$Target.checkpointPath
    $temp=Assert-LocalPath ($path+'.'+[guid]::NewGuid().ToString('N')+'.tmp') $o.Root
    try {
        $bytes=[Text.Encoding]::UTF8.GetBytes(($Target.checkpoint | ConvertTo-Json -Depth 8))
        $stream=[IO.File]::Open($temp,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
        try { $stream.Write($bytes,0,$bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
        [IO.File]::Move($temp,$path,$true)
    } finally { [IO.File]::Delete($temp) }
}
function Stop-DiskExpansionVm($Vm) {
    if($Vm.State -eq 'Off'){return}
    if($Vm.State -ne 'Running'){throw 'EXPAND_POWER'}
    # Request guest shutdown with Force=false; never force power-off.
    try {
        $namespace='root/virtualization/v2'
        $id=([guid]$Vm.Id).ToString('D').ToUpperInvariant()
        $computer=Get-CimInstance -Namespace $namespace -ClassName Msvm_ComputerSystem -Filter "Name='$id'"
        if(-not $computer -or $computer.ElementName -ne $Vm.Name -or $computer.EnabledState -ne 2){throw 'EXPAND_POWER'}
        $component=@(Get-CimAssociatedInstance -InputObject $computer -Association Msvm_SystemDevice -ResultClassName Msvm_ShutdownComponent)
        if($component.Count -ne 1){throw 'EXPAND_POWER'}
        $result=Invoke-CimMethod -InputObject $component[0] -MethodName InitiateShutdown -Arguments @{Force=$false;Reason='Claudome: system disk expansion'}
        if($result.ReturnValue -notin @(0,4096)){throw 'EXPAND_POWER'}
        $clock=[Diagnostics.Stopwatch]::StartNew()
        do {
            if((Get-VM -Id $Vm.Id -ErrorAction Stop).State -eq 'Off'){return}
            Start-Sleep -Seconds 1
        } while($clock.Elapsed.TotalSeconds -lt 75)
        throw 'EXPAND_POWER'
    } catch {throw 'EXPAND_POWER'}
}
function Invoke-DiskExpansionGuest($Data,[long]$DiskSize,$Plan,[bool]$Apply,[int]$Attempts=1,[bool]$DecryptDefaultEncryption=$false) {
    $session=$null
    for($i=0;$i -lt $Attempts;$i++) {
        try {
            try { $session=Guest-Session $Data -Default } catch { $session=Guest-Session $Data }
            break
        }
        catch { if($i+1 -lt $Attempts){Start-Sleep -Seconds 3} }
    }
    if(-not $session){throw 'EXPAND_GUEST_CHANNEL'}
    try {
        Invoke-Command -Session $session -ArgumentList $DiskSize,$Plan,$Apply,$DecryptDefaultEncryption -ErrorAction Stop -ScriptBlock {
            param([long]$DiskSize,$Plan,[bool]$Apply,[bool]$DecryptDefaultEncryption)
            $ErrorActionPreference='Stop'
            if($env:SystemDrive -ne 'C:'){throw 'EXPAND_LAYOUT'}
            $part=Get-Partition -DriveLetter C
            $disk=Get-Disk -Number $part.DiskNumber
            $disks=@(Get-Disk)
            $vol=Get-Volume -DriveLetter C
            if($disks.Count -ne 1 -or $disk.Size -ne $DiskSize -or $disk.PartitionStyle -ne 'GPT' -or -not $disk.IsBoot -or -not $disk.IsSystem -or
                $disk.IsOffline -or $disk.IsReadOnly -or -not $part.IsBoot -or $part.IsReadOnly -or $vol.FileSystem -ne 'NTFS' -or $vol.HealthStatus -ne 'Healthy' -or
                [string]$disk.Guid -notmatch '^\{?[a-fA-F0-9-]{36}\}?$'){throw 'EXPAND_LAYOUT'}
            $parts=@(Get-Partition -DiskNumber $disk.Number | Sort-Object Offset)
            if($parts.Count -lt 3 -or $parts.Count -gt 4 -or $parts[-1].PartitionNumber -ne $part.PartitionNumber -or
                $part.GptType -ne '{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}'){throw 'EXPAND_LAYOUT'}
            $beforeC=@($parts[0..($parts.Count-2)])
            $efiCount=@($beforeC | Where-Object { $_.GptType -eq '{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}' }).Count
            $msrCount=@($beforeC | Where-Object { $_.GptType -eq '{e3c9e316-0b5c-4db8-817d-f92df00215ae}' }).Count
            if($efiCount -ne 1 -or ($efiCount+$msrCount) -ne $beforeC.Count){throw 'EXPAND_LAYOUT'}
            $supported=Get-PartitionSupportedSize -DiskNumber $disk.Number -PartitionNumber $part.PartitionNumber
            if($supported.SizeMax -lt $part.Size -or ($DiskSize-($part.Offset+$supported.SizeMax)) -gt 16MB){throw 'EXPAND_LAYOUT'}
            if($Plan) {
                if([string]$disk.Guid -ne $Plan.guestDiskId -or $part.PartitionNumber -ne [long]$Plan.partitionNumber -or $part.Offset -ne [long]$Plan.partitionOffset -or
                    $part.Size -lt [long]$Plan.partitionBytes){throw 'EXPAND_LAYOUT'}
                if(-not $Apply -and $DiskSize -eq [long]$Plan.from -and $part.Size -ne [long]$Plan.partitionBytes){throw 'EXPAND_LAYOUT'}
            } elseif($supported.SizeMax-$part.Size -gt 16MB) {throw 'EXPAND_LAYOUT'}
            $unprotectedDefaultEncryption=$false
            try {
                $bit=Get-CimInstance -Namespace 'root\CIMV2\Security\MicrosoftVolumeEncryption' -ClassName Win32_EncryptableVolume -Filter "DriveLetter='C:'"
                if(-not $bit){throw 'EXPAND_ENCRYPTED'}
                $encryption=Invoke-CimMethod -InputObject $bit -MethodName GetConversionStatus -Arguments @{PrecisionFactor=[uint32]0}
                if($encryption.ReturnValue -ne 0){throw 'EXPAND_ENCRYPTED'}
                if($encryption.ConversionStatus -ne 0) {
                    # Only Windows 11 default clear-key device encryption (ProtectionStatus=0, LockStatus=0, zero key protectors) may be auto-decrypted.
                    # Any real user-enabled BitLocker (protection on, locked, or any key protector present) is strictly blocked.
                    $prot=Invoke-CimMethod -InputObject $bit -MethodName GetProtectionStatus
                    $lock=Invoke-CimMethod -InputObject $bit -MethodName GetLockStatus
                    $keys=Invoke-CimMethod -InputObject $bit -MethodName GetKeyProtectors -Arguments @{KeyProtectorType=[uint32]0}
                    $keyCount=if($null -eq $keys.VolumeKeyProtectorID){0}else{@($keys.VolumeKeyProtectorID | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) }).Count}
                    if($prot.ReturnValue -ne 0 -or $prot.ProtectionStatus -ne 0 -or
                        $lock.ReturnValue -ne 0 -or $lock.LockStatus -ne 0 -or
                        $keys.ReturnValue -ne 0 -or $keyCount -ne 0 -or
                        $encryption.ConversionStatus -notin @(1,2,3,4,5)){throw 'EXPAND_ENCRYPTED'}
                    if($Apply){throw 'EXPAND_ENCRYPTED'}
                    $unprotectedDefaultEncryption=$true
                    if($DecryptDefaultEncryption) {
                        if($encryption.ConversionStatus -ne 3) {
                            $dec=Invoke-CimMethod -InputObject $bit -MethodName Decrypt
                            if($dec.ReturnValue -ne 0){throw 'EXPAND_ENCRYPTED'}
                        }
                        $clock=[Diagnostics.Stopwatch]::StartNew()
                        do {
                            Start-Sleep -Seconds 3
                            $encryption=Invoke-CimMethod -InputObject $bit -MethodName GetConversionStatus -Arguments @{PrecisionFactor=[uint32]0}
                            if($encryption.ReturnValue -ne 0){throw 'EXPAND_ENCRYPTED'}
                            if($encryption.ConversionStatus -eq 0){ $unprotectedDefaultEncryption=$false; break }
                        } while($clock.Elapsed.TotalSeconds -lt 600)
                        if($encryption.ConversionStatus -ne 0){throw 'EXPAND_ENCRYPTED'}
                    }
                }
            } catch {throw 'EXPAND_ENCRYPTED'}
            if($Apply) {
                $min=[long]$Plan.partitionBytes+([long]$Plan.to-[long]$Plan.from)-16MB
                if($supported.SizeMax -lt $min){throw 'EXPAND_LAYOUT'}
                $alreadyReached=($part.Size -ge $min -and $vol.Size -ge ($min-16MB))
                if(-not $alreadyReached -and $part.Size -lt $supported.SizeMax){Resize-Partition -DiskNumber $disk.Number -PartitionNumber $part.PartitionNumber -Size $supported.SizeMax -Confirm:$false}
                $part=Get-Partition -DriveLetter C
                $vol=Get-Volume -DriveLetter C
                if($part.DiskNumber -ne $disk.Number -or $part.PartitionNumber -ne [long]$Plan.partitionNumber -or $part.Offset -ne [long]$Plan.partitionOffset -or
                    $part.Size -lt $min -or $vol.Size -lt ($min-16MB) -or $vol.HealthStatus -ne 'Healthy'){throw 'EXPAND_GUEST_READBACK'}
            }
            @{guestDiskId=[string]$disk.Guid;partitionNumber=[int]$part.PartitionNumber;partitionBytes=[long]$part.Size;partitionOffset=[long]$part.Offset;volumeBytes=[long]$vol.Size;unprotectedDefaultEncryption=$unprotectedDefaultEncryption}
        }
    } catch {
        $msg=$_.Exception.Message
        if($msg -match '^EXPAND_(LAYOUT|ENCRYPTED|GUEST_READBACK)$'){throw $msg}
        if($Apply){throw 'EXPAND_GUEST_READBACK'}
        throw 'EXPAND_GUEST_CHANNEL'
    } finally { Remove-PSSession -Session $session -ErrorAction SilentlyContinue }
}
function Invoke-TaskDiskExpansion($Data) {
    $id=[guid]$Data.vmId
    $lock=[Threading.Mutex]::new($false,('Global\Claudome.DiskExpand.'+$id.ToString('N')))
    $locked=$false
    try {
        try { $locked=$lock.WaitOne(0) } catch [Threading.AbandonedMutexException] { $locked=$true }
        if(-not $locked){throw 'EXPAND_BUSY'}
        $initial=Get-DiskExpansionTarget $Data
        $r=$initial.pending
        $from=if($r){[long]$r.from}else{[long]$initial.vhd.Size}
        $to=[long]$Data.targetBytes
        if($from -ne [long]$Data.fromBytes -or [string]$initial.vhd.DiskIdentifier -ne $Data.diskId -or $initial.disk -ne $Data.diskPath -or
            $to -le $from -or $to -gt 64TB -or ($to % 1GB) -ne 0 -or ($r -and $to -ne [long]$r.to) -or ($r -and [bool]$r.leaveOff -ne [bool]$Data.leaveOff) -or
            (!$r -and $initial.vm.State -ne $Data.initialState) -or $initial.vm.State -notin @('Off','Running')){throw 'EXPAND_CHANGED'}
        if(-not $Data.password){throw 'EXPAND_GUEST_CHANNEL'}
        $leaveOff=[bool]$Data.leaveOff
        $autoBackup=[bool]$Data.autoBackup -and [string]::IsNullOrWhiteSpace([string]$Data.backupPath)
        $effectiveBackupPath=if($r -and $r.Contains('backupPath')){[string]$r.backupPath}else{[string]$Data.backupPath}
        $effectiveBackupIdentity=if($r -and $r.Contains('backupIdentity')){$r.backupIdentity}else{$null}
        $startedDuringOperation=$false
        try {
            if($initial.vhd.Size -eq $from){
                Send-DiskExpansionProgress 'preflight' '步骤 1/5：正在核对虚拟机、宿主空间与备份前提…' 5
                $backupInfo=$null
                if($autoBackup){
                    $backupInfo=Resolve-DiskExpansionAutoBackupDir $initial $Data
                    Assert-DiskExpansionAutoBackupSpace $initial $backupInfo $from $to
                } else {
                    $null=Assert-DiskExpansionBackup $initial ([string]$Data.backupPath) $from $to
                }
                Assert-ExpansionDiskNotShared $initial
                if($initial.vm.State -eq 'Off'){
                    Send-DiskExpansionProgress 'preflight-boot' '步骤 1/5：正在启动虚拟机以核验来宾 C 盘布局…' 10
                    Start-VM -VM $initial.vm | Out-Null
                    $startedDuringOperation=$true
                }
                Send-DiskExpansionProgress 'guest-preflight' '步骤 1/5：正在只读核验来宾 C 盘布局与加密状态…' 14
                $guest=Invoke-DiskExpansionGuest $Data $from $r $false $(if($startedDuringOperation){20}else{3}) $false
                Send-DiskExpansionProgress 'shutdown' '步骤 2/5：只读预检通过，正在正常关机准备备份…' 20
                Stop-DiskExpansionVm (Target-VM $Data)
                $target=Get-DiskExpansionTarget $Data
                if($target.vm.State -ne 'Off' -or $target.disk -ne $initial.disk -or [string]$target.vhd.DiskIdentifier -ne $Data.diskId -or $target.vhd.Size -ne $from -or
                    $target.vhd.Attached -or [bool]$target.pending -ne [bool]$r){throw 'EXPAND_CHANGED'}
                if($autoBackup){
                    $effectiveBackupIdentity=New-DiskExpansionAutoBackup $target $backupInfo $from $to
                    $effectiveBackupPath=[string]$effectiveBackupIdentity.path
                } else {
                    Send-DiskExpansionProgress 'verify-backup' '步骤 3/5：正在校验所选离线备份完整性（Test-VHD）…' 68
                    $effectiveBackupIdentity=Assert-DiskExpansionBackup $target ([string]$Data.backupPath) $from $to
                    $effectiveBackupPath=[string]$effectiveBackupIdentity.path
                }
                Assert-ExpansionDiskNotShared $target
                if([bool]$guest.unprotectedDefaultEncryption){
                    Send-DiskExpansionProgress 'decrypt-boot' '步骤 3/5：离线备份已验证通过，正在开机解除 Win11 默认未保护设备加密…' 72
                    Start-VM -VM $target.vm | Out-Null
                    $startedDuringOperation=$true
                    Send-DiskExpansionProgress 'decrypt' '步骤 3/5：正在重新核对无保护器状态并自动无损解密来宾 C 盘（约 1–3 分钟，已验证备份安全保留）…' 74
                    $decryptPlan=@{from=$from;to=$to;guestDiskId=[string]$guest.guestDiskId;partitionNumber=[long]$guest.partitionNumber;partitionOffset=[long]$guest.partitionOffset;partitionBytes=[long]$guest.partitionBytes}
                    $guest=Invoke-DiskExpansionGuest $Data $from $decryptPlan $false 20 $true
                    if([bool]$guest.unprotectedDefaultEncryption){throw 'EXPAND_ENCRYPTED'}
                    Send-DiskExpansionProgress 'shutdown-after-decrypt' '步骤 4/5：自动解密完成，正在正常关机准备扩大原 VHDX…' 77
                    Stop-DiskExpansionVm (Target-VM $Data)
                    $target=Get-DiskExpansionTarget $Data
                    if($target.vm.State -ne 'Off' -or $target.disk -ne $initial.disk -or [string]$target.vhd.DiskIdentifier -ne $Data.diskId -or $target.vhd.Size -ne $from -or
                        $target.vhd.Attached -or [bool]$target.pending -ne [bool]$r){throw 'EXPAND_CHANGED'}
                    Assert-ExpansionDiskNotShared $target
                }
                if(-not $r){
                    $r=@{schema=1; stage='prepared'; vmId=[string]$id; diskPath=$target.disk; diskId=[string]$target.vhd.DiskIdentifier; from=$from; to=$to;
                        leaveOff=$leaveOff; backupPath=$effectiveBackupPath; backupIdentity=$effectiveBackupIdentity; guestDiskId=[string]$guest.guestDiskId; partitionNumber=[long]$guest.partitionNumber;
                        partitionBytes=[long]$guest.partitionBytes; partitionOffset=[long]$guest.partitionOffset}
                    $target.checkpoint['diskExpansion']=$r
                    Save-DiskExpansionCheckpoint $target
                }
                $script:hypervSubstage='resize-vhd'
                Send-DiskExpansionProgress 'resize-vhd' ('步骤 4/5：正在原地扩大原 VHDX 至 '+[math]::Round($to/1GB,0)+' GiB…') 80
                try { Resize-VHD -Path $target.disk -SizeBytes $to -Confirm:$false -ErrorAction Stop } catch { throw 'EXPAND_VHD' }
            }
            $target=Get-DiskExpansionTarget $Data
            if(-not $target.pending -or $target.vhd.Size -ne $to){throw 'EXPAND_VHD'}
            $r=$target.pending
            $r.stage='disk-expanded'
            Save-DiskExpansionCheckpoint $target
            if($target.vm.State -eq 'Off'){
                Send-DiskExpansionProgress 'boot' '步骤 5/5：原 VHDX 已扩大，正在重新启动虚拟机…' 84
                Start-VM -VM $target.vm | Out-Null; $startedDuringOperation=$true
            }
            $script:hypervSubstage='expand-system-volume'
            Send-DiskExpansionProgress 'expand-guest' '步骤 5/5：正在扩展来宾 C 盘并回读核验容量…' 92
            $guest=Invoke-DiskExpansionGuest $Data $to $r $true 20
            if($leaveOff){
                Send-DiskExpansionProgress 'restore-off' '步骤 5/5：正在按原状态正常关机…' 96
                Stop-DiskExpansionVm (Target-VM $Data)
            }
            $verified=Get-DiskExpansionTarget $Data
            if($verified.vhd.Size -ne $to -or $verified.disk -ne $initial.disk -or [string]$verified.vhd.DiskIdentifier -ne $Data.diskId -or
                !$verified.pending -or [long]$verified.pending.to -ne $to -or [long]$verified.pending.from -ne $from){throw 'EXPAND_CHANGED'}
            Send-DiskExpansionProgress 'commit' '步骤 5/5：正在写入完成记录…' 99
            $finalBackupPath=if($verified.pending.Contains('backupPath')){[string]$verified.pending.backupPath}else{$effectiveBackupPath}
            $finalBackupIdentity=if($verified.pending.Contains('backupIdentity')){$verified.pending.backupIdentity}else{$effectiveBackupIdentity}
            $verified.checkpoint['confirmedDiskBytes']=$to
            $recordId=[guid]::NewGuid().ToString('N')
            $lastRecord=@{schema=1;recordId=$recordId;vmId=[string]$id;diskPath=$verified.disk;diskId=[string]$verified.vhd.DiskIdentifier;from=$from;to=$to;prePartitionBytes=[long]$verified.pending.partitionBytes;partitionBytes=[long]$guest.partitionBytes;volumeBytes=[long]$guest.volumeBytes;backupPath=$finalBackupPath;completedUtc=[datetime]::UtcNow.ToString('o')}
            if($null -ne $finalBackupIdentity){$lastRecord['backupIdentity']=$finalBackupIdentity}
            $verified.checkpoint['lastDiskExpansion']=$lastRecord
            $null=$verified.checkpoint.Remove('diskExpansion')
            Save-DiskExpansionCheckpoint $verified
            Send-DiskExpansionProgress 'done' '已完成系统盘扩容。' 100
            return @{vhdBytes=$to;volumeBytes=[long]$guest.volumeBytes;diskPath=$verified.disk;state=[string]$verified.vm.State;backupPath=$finalBackupPath}
        } catch {
            if($startedDuringOperation -and $leaveOff){try{Stop-DiskExpansionVm (Target-VM $Data)}catch{}}
            throw
        }
    } finally { if($locked){$lock.ReleaseMutex()};$lock.Dispose() }
}
function Invoke-TaskDiskExpansionDeleteBackup($Data) {
    $id=[guid]$Data.vmId
    $lock=[Threading.Mutex]::new($false,('Global\Claudome.DiskExpand.'+$id.ToString('N')))
    $locked=$false
    try {
        try { $locked=$lock.WaitOne(0) } catch [Threading.AbandonedMutexException] { $locked=$true }
        if(-not $locked){throw 'EXPAND_BUSY'}
        $target=Get-DiskExpansionTarget $Data
        if($target.pending){throw 'EXPAND_BACKUP_CLEANUP_BLOCKED'}
        $isInt={param($v) $v -is [long] -or $v -is [int]}
        $confirmed=if($target.checkpoint.Contains('confirmedDiskBytes') -and (& $isInt $target.checkpoint.confirmedDiskBytes)){[long]$target.checkpoint.confirmedDiskBytes}else{[long]$o.DiskGb*1GB}
        if(-not $target.checkpoint.Contains('lastDiskExpansion') -or -not ($target.checkpoint.lastDiskExpansion -is [System.Collections.IDictionary])){throw 'EXPAND_BACKUP_CLEANUP_BLOCKED'}
        $le=$target.checkpoint.lastDiskExpansion
        if(-not (& $isInt $le.to) -or [long]$le.to -ne [long]$target.vhd.Size -or $confirmed -ne [long]$target.vhd.Size){throw 'EXPAND_BACKUP_CLEANUP_BLOCKED'}
        $check=Test-DiskExpansionBackupCleanupEligible $target $le
        if(-not $check.eligible){throw $check.reason}
        $bi=$check.identity
        # Require explicit record + file identity binding from the confirmed UI request.
        $reqBackupPath=[string]$Data.backupPath
        $reqRecordId=[string]$Data.expectedRecordId
        $reqDiskId=[string]$Data.expectedDiskId
        $reqCompletedUtc=[string]$Data.expectedCompletedUtc
        $reqFsVol=[string]$Data.expectedFsVolumeSerial
        $reqFsId=[string]$Data.expectedFsFileId
        $reqSha=[string]$Data.expectedHeaderSha256
        $reqFrom=if($null -ne $Data.expectedFrom -and (& $isInt $Data.expectedFrom)){[long]$Data.expectedFrom}else{-1L}
        $reqTo=if($null -ne $Data.expectedTo -and (& $isInt $Data.expectedTo)){[long]$Data.expectedTo}else{-1L}
        if([string]::IsNullOrWhiteSpace($reqBackupPath) -or
            [string]::IsNullOrWhiteSpace($reqRecordId) -or
            [string]::IsNullOrWhiteSpace($reqDiskId) -or
            [string]::IsNullOrWhiteSpace($reqCompletedUtc) -or
            [string]::IsNullOrWhiteSpace($reqFsVol) -or
            [string]::IsNullOrWhiteSpace($reqFsId) -or
            [string]::IsNullOrWhiteSpace($reqSha) -or
            $reqFrom -le 0 -or $reqTo -le $reqFrom){
            throw 'EXPAND_BACKUP_CLEANUP_BLOCKED'
        }
        $reqPath=[IO.Path]::GetFullPath($reqBackupPath)
        if(-not $reqPath.Equals([string]$bi.path,[StringComparison]::OrdinalIgnoreCase) -or
            -not [string]::Equals($reqRecordId,[string]$le.recordId,[StringComparison]::OrdinalIgnoreCase) -or
            -not [string]::Equals($reqDiskId,[string]$le.diskId,[StringComparison]::OrdinalIgnoreCase) -or
            $reqFrom -ne [long]$le.from -or
            $reqTo -ne [long]$le.to -or
            -not [string]::Equals($reqCompletedUtc,[string]$le.completedUtc,[StringComparison]::Ordinal) -or
            -not [string]::Equals($reqFsVol,[string]$bi.fsVolumeSerial,[StringComparison]::OrdinalIgnoreCase) -or
            -not [string]::Equals($reqFsId,[string]$bi.fsFileId,[StringComparison]::OrdinalIgnoreCase) -or
            -not [string]::Equals($reqSha,[string]$bi.headerSha256,[StringComparison]::OrdinalIgnoreCase)){
            throw 'EXPAND_BACKUP_CLEANUP_MISMATCH'
        }
        Ensure-DiskExpansionNativeHelper
        $deleted=[ClaudomeDiskExpandNativeV2]::DeleteVerifiedHandle([string]$bi.path,[long]$bi.fileLength,[long]$bi.creationUtcTicks,[long]$bi.lastWriteUtcTicks,[string]$bi.headerSha256,[string]$bi.fsVolumeSerial,[string]$bi.fsFileId)
        if(-not $deleted){throw 'EXPAND_BACKUP_CLEANUP_MISMATCH'}
        try {
            $parentDir=Split-Path -Parent ([string]$bi.path)
            if(-not [string]::IsNullOrWhiteSpace($parentDir) -and [IO.Directory]::Exists($parentDir) -and @([IO.Directory]::EnumerateFileSystemEntries($parentDir)).Count -eq 0){
                [IO.Directory]::Delete($parentDir,$false)
            }
        } catch {}
        $null=$le.Remove('backupIdentity')
        $le['backupCleanedUtc']=[datetime]::UtcNow.ToString('o')
        Save-DiskExpansionCheckpoint $target
        return @{deletedPath=[string]$bi.path;freedBytes=[long]$bi.fileLength}
    } finally { if($locked){$lock.ReleaseMutex()};$lock.Dispose() }
}
function Read-TaskHyperVMemoryLayout($Mem) {
    if ($null -eq $Mem) { throw 'RESOURCES_READBACK_MISMATCH' }
    $startupProp = $Mem.PSObject.Properties['Startup']
    $minProp = $Mem.PSObject.Properties['Minimum']
    $maxProp = $Mem.PSObject.Properties['Maximum']
    $startupBytes = if ($null -ne $startupProp -and $null -ne $startupProp.Value) { [long]$startupProp.Value } else { 0L }
    $minBytes = if ($null -ne $minProp -and $null -ne $minProp.Value) { [long]$minProp.Value } else { 0L }
    $maxBytes = if ($null -ne $maxProp -and $null -ne $maxProp.Value) { [long]$maxProp.Value } else { 0L }
    if ($startupBytes -le 0) { throw 'RESOURCES_READBACK_MISMATCH' }
    return @{
        startupBytes = $startupBytes
        minimumBytes = $minBytes
        maximumBytes = $maxBytes
        dynamicMemoryEnabled = [bool]$Mem.DynamicMemoryEnabled
    }
}
function Get-TaskHyperVResources($Data) {
    $vm = Target-VM $Data
    $proc = Get-VMProcessor -VM $vm -ErrorAction Stop
    $mem = Read-TaskHyperVMemoryLayout (Get-VMMemory -VM $vm -ErrorAction Stop)
    $maxCpu = [Math]::Max(2, [int][Environment]::ProcessorCount)
    return @{
        vmId=[string]$vm.Id
        state=[string]$vm.State
        cpuCount=[int]$proc.Count
        memoryMb=[int][Math]::Floor($mem.startupBytes / 1MB)
        dynamicMemoryEnabled=[bool]$mem.dynamicMemoryEnabled
        minimumMemoryMb=[int][Math]::Ceiling($mem.minimumBytes / 1MB)
        maximumMemoryMb=[int][Math]::Floor($mem.maximumBytes / 1MB)
        minCpu=2
        maxCpu=$maxCpu
        minMemoryMb=4096
        maxMemoryMb=32768
    }
}
function Set-TaskHyperVResources($Data) {
    $id=[guid]$Data.vmId
    if($id -eq [guid]::Empty){throw 'VM_SCOPE'}
    $lock=[Threading.Mutex]::new($false,('Global\Claudome.DiskExpand.'+$id.ToString('N')))
    $locked=$false
    try {
        try { $locked=$lock.WaitOne(0) } catch [Threading.AbandonedMutexException] { $locked=$true }
        if(-not $locked){throw 'RESOURCES_BUSY'}
        $vm = Target-VM $Data
        if([string]$vm.Id -ne $id.ToString('D')){throw 'VM_SCOPE'}
        if([string]$vm.State -ne 'Off'){throw 'RESOURCES_VM_NOT_OFF'}
        $isInt={param($v) $v -is [long] -or $v -is [int]}
        if(-not (& $isInt $Data.cpuCount) -or -not (& $isInt $Data.memoryMb)){throw 'RESOURCES_INVALID_RANGE'}
        $targetCpu = [int]$Data.cpuCount
        $targetMemoryMb = [int]$Data.memoryMb
        $maxCpu = [Math]::Max(2, [int][Environment]::ProcessorCount)
        if($targetCpu -lt 2 -or $targetCpu -gt $maxCpu -or $targetMemoryMb -lt 4096 -or $targetMemoryMb -gt 32768){
            throw 'RESOURCES_INVALID_RANGE'
        }
        $oldProc = Get-VMProcessor -VM $vm -ErrorAction Stop
        $oldMem = Read-TaskHyperVMemoryLayout (Get-VMMemory -VM $vm -ErrorAction Stop)
        $oldCpu = [int]$oldProc.Count
        $oldStartupBytes = [long]$oldMem.startupBytes
        $oldMemoryMb = [int][Math]::Floor($oldStartupBytes / 1MB)
        $oldDyn = [bool]$oldMem.dynamicMemoryEnabled
        $oldMinBytes = [long]$oldMem.minimumBytes
        $oldMaxBytes = [long]$oldMem.maximumBytes
        $targetBytes = [long]$targetMemoryMb * 1MB
        if($oldDyn -and ($targetBytes -lt $oldMinBytes -or $targetBytes -gt $oldMaxBytes)){
            throw 'RESOURCES_DYNAMIC_RANGE'
        }
        $cpuWritten = $false
        $memWritten = $false
        try {
            if($oldCpu -ne $targetCpu){
                Set-VMProcessor -VM $vm -Count $targetCpu -ErrorAction Stop
                $cpuWritten = $true
            }
            if($oldStartupBytes -ne $targetBytes){
                Set-VMMemory -VM $vm -StartupBytes $targetBytes -ErrorAction Stop
                $memWritten = $true
            }
            $rbVm = Get-VM -Id $vm.Id -ErrorAction Stop
            $rbProc = Get-VMProcessor -VM $rbVm -ErrorAction Stop
            $rbMem = Read-TaskHyperVMemoryLayout (Get-VMMemory -VM $rbVm -ErrorAction Stop)
            if([int]$rbProc.Count -ne $targetCpu -or [long]$rbMem.startupBytes -ne $targetBytes -or [bool]$rbMem.dynamicMemoryEnabled -ne $oldDyn){
                throw 'RESOURCES_READBACK_MISMATCH'
            }
            return @{
                applied=$true
                rolledBack=$false
                errorCode=''
                vmId=[string]$rbVm.Id
                state=[string]$rbVm.State
                previousCpuCount=$oldCpu
                previousMemoryMb=$oldMemoryMb
                cpuCount=[int]$rbProc.Count
                memoryMb=[int][Math]::Floor($rbMem.startupBytes / 1MB)
                dynamicMemoryEnabled=[bool]$rbMem.dynamicMemoryEnabled
                minimumMemoryMb=[int][Math]::Ceiling($rbMem.minimumBytes / 1MB)
                maximumMemoryMb=[int][Math]::Floor($rbMem.maximumBytes / 1MB)
            }
        } catch {
            $errCode = if($_.Exception.Message -eq 'RESOURCES_READBACK_MISMATCH'){'RESOURCES_READBACK_MISMATCH'}else{'RESOURCES_WRITE_FAILED'}
            try { if($memWritten){ Set-VMMemory -VM $vm -StartupBytes $oldStartupBytes -ErrorAction Stop } } catch {}
            try { if($cpuWritten){ Set-VMProcessor -VM $vm -Count $oldCpu -ErrorAction Stop } } catch {}
            $actualCpu = $oldCpu
            $actualMemoryMb = $oldMemoryMb
            $actualDyn = $oldDyn
            $actualMinMb = [int][Math]::Ceiling($oldMinBytes / 1MB)
            $actualMaxMb = [int][Math]::Floor($oldMaxBytes / 1MB)
            $actualState = [string]$vm.State
            $rbOk = $false
            try {
                $rbVm = Get-VM -Id $vm.Id -ErrorAction Stop
                $actualState = [string]$rbVm.State
                $rbProc = Get-VMProcessor -VM $rbVm -ErrorAction Stop
                $rbMem = Read-TaskHyperVMemoryLayout (Get-VMMemory -VM $rbVm -ErrorAction Stop)
                $actualCpu = [int]$rbProc.Count
                $actualMemoryMb = [int][Math]::Floor($rbMem.startupBytes / 1MB)
                $actualDyn = [bool]$rbMem.dynamicMemoryEnabled
                $actualMinMb = [int][Math]::Ceiling($rbMem.minimumBytes / 1MB)
                $actualMaxMb = [int][Math]::Floor($rbMem.maximumBytes / 1MB)
                $rbOk = ($actualCpu -eq $oldCpu -and [long]$rbMem.startupBytes -eq $oldStartupBytes -and $actualDyn -eq $oldDyn)
            } catch {
                $rbOk = $false
            }
            return @{
                applied=$false
                rolledBack=$rbOk
                errorCode=if($rbOk){$errCode}else{'RESOURCES_ROLLBACK_FAILED'}
                vmId=[string]$vm.Id
                state=$actualState
                previousCpuCount=$oldCpu
                previousMemoryMb=$oldMemoryMb
                cpuCount=$actualCpu
                memoryMb=$actualMemoryMb
                dynamicMemoryEnabled=$actualDyn
                minimumMemoryMb=$actualMinMb
                maximumMemoryMb=$actualMaxMb
            }
        }
    } finally { if($locked){$lock.ReleaseMutex()};$lock.Dispose() }
}
function Reset-HyperVRequestDiagnostics {
    $script:windowsInstallStage = ''
    $script:windowsNativeCode = $null
    $script:hypervSubstage = ''
    $script:capturedErrorHResult = $null
    $script:capturedErrorNativeCode = $null
    $script:capturedErrorCategory = $null
    $script:capturedNativeExitCode = $null
    $script:tpmErrorHResult = $null
    $script:copyStage = ''
    $global:LASTEXITCODE = 0
}
function Save-HyperVErrorContext($ErrorRecord) {
    if ($null -eq $ErrorRecord) { return }
    $ex = if ($ErrorRecord.Exception) { $ErrorRecord.Exception.GetBaseException() } else { $null }
    if ($null -ne $ex -and $ex.HResult -ne 0) {
        $script:capturedErrorHResult = [int]$ex.HResult
    }
    if ($ex -is [ComponentModel.Win32Exception]) {
        $script:capturedErrorNativeCode = [int]$ex.NativeErrorCode
    }
    if ($ErrorRecord.CategoryInfo -and $ErrorRecord.CategoryInfo.Category) {
        $script:capturedErrorCategory = [string]$ErrorRecord.CategoryInfo.Category
    }
}
function Format-HyperVErrorResponse($Request, $ErrorRecord) {
    $code = $ErrorRecord.Exception.Message
    if ($code -notmatch '^(EXPAND_(OWNERSHIP|CHECKPOINT|ENCRYPTED|HOST_SPACE|BACKUP|BACKUP_CLEANUP_BLOCKED|BACKUP_CLEANUP_REFERENCED|BACKUP_CLEANUP_MISMATCH|SHARED_DISK|LAYOUT|GUEST_CHANNEL|GUEST_READBACK|VHD|POWER|BUSY|CHANGED)|RESOURCES_(BUSY|VM_NOT_OFF|INVALID_RANGE|DYNAMIC_RANGE|WRITE_FAILED|READBACK_MISMATCH|ROLLBACK_FAILED)|GUEST_BRIDGE_(2[0-9]|3[01])|GUEST_COPY_(INVALID|DIRECTORY|DISK_FULL|HASH|SOURCE)|GPU_(REPAIR_NOT_REQUIRED|REPAIR_FLAGS|CHANGE_IN_PROGRESS|MARKER_MISMATCH|VM_STATE|VM_SCOPE|VM_SHUTDOWN|UNSUPPORTED|MULTIPLE_CANDIDATES|NOT_MANAGED|GUEST_DRIVER_CONFLICT|GUEST_DISK_FULL|DRIVER_VERIFY_FAILED|DRIVER_PATH|DRIVER_PERMISSIONS)|HYPERV_(MODULE_UNAVAILABLE|VMMS_MISSING|VMMS_DISABLED|VMMS_STOPPED|FEATURE_NOT_FOUND|FEATURE_QUERY_FAILED))$' -and $code -notin @('HYPERV_RESTART','HYPERV_EDITION','HYPERV_SWITCH','HYPERV_NOT_READY','VM_SCOPE','VM_COLLISION','DISK_SCOPE','HYPERV_DISK_RECOVERY','HYPERV_DISK_MOUNTED','WINDOWS_MEDIA_UNSUPPORTED','WINDOWS_IMAGE_APPLY_FAILED','WINDOWS_BOOT_FILES_FAILED','GUEST_COMMAND_FAILED','GUEST_SHUTDOWN_PENDING','BOUNDARY_NICS','BOUNDARY_SERVICE','BOUNDARY_METADATA','HYPERV_CONSOLE_CONSENT','HYPERV_CONSOLE_SHUTDOWN','HYPERV_CONSOLE_POLICY','GUEST_LOGIN_REQUIRED','VM_SECURITY','VM_KEY_PROTECTOR_READ_FAILED','VM_KEY_PROTECTOR_SETUP_FAILED','VM_TPM_ENABLE_FAILED','UNSUPPORTED_OPERATION')) { $code = 'HYPERV_STEP_FAILED' }
    $resp = @{ ok = $false; value = ''; code = $code }
    $cause = $ErrorRecord.Exception.GetBaseException()
    $resp.errorOperation = [string]$Request.operation
    $substage = if ($script:windowsInstallStage) { $script:windowsInstallStage } elseif ($script:hypervSubstage) { $script:hypervSubstage } else { '' }
    if ($substage) { $resp.errorSubstage = [string]$substage }
    if ($null -ne $script:capturedErrorHResult) {
        $resp.errorHResult = [int]$script:capturedErrorHResult
    } elseif ($null -ne $cause -and -not ($cause -is [Management.Automation.RuntimeException] -and $cause.HResult -eq -2146233087)) {
        $resp.errorHResult = [int]$cause.HResult
    }
    if ($null -ne $script:capturedErrorNativeCode) {
        $resp.errorNativeCode = [int]$script:capturedErrorNativeCode
    } elseif ($cause -is [ComponentModel.Win32Exception]) {
        $resp.errorNativeCode = [int]$cause.NativeErrorCode
    } elseif ($null -ne $script:capturedNativeExitCode -and $script:capturedNativeExitCode -ne 0) {
        $resp.errorNativeCode = [int]$script:capturedNativeExitCode
    } elseif ($null -ne $script:windowsNativeCode -and $script:windowsNativeCode -ne 0) {
        $resp.errorNativeCode = [int]$script:windowsNativeCode
    }
    if ($script:capturedErrorCategory) {
        $resp.errorCategory = [string]$script:capturedErrorCategory
    } elseif ($ErrorRecord.CategoryInfo -and $ErrorRecord.CategoryInfo.Category) {
        $resp.errorCategory = [string]$ErrorRecord.CategoryInfo.Category
    }
    if ($code -eq 'HYPERV_STEP_FAILED' -and $Request.operation -in @('copy-to','copy-from','sync-validation-bundle','guest')) {
        $resp.copyErrorStage = $script:copyStage
        $resp.copyErrorCategory = [string]$ErrorRecord.CategoryInfo.Category
        $resp.copyErrorHResult = [int]$cause.HResult
    }
    if ($code -eq 'VM_TPM_ENABLE_FAILED' -and $null -ne $script:tpmErrorHResult) {
        $resp.tpmErrorHResult = $script:tpmErrorHResult
    }
    if ($Request.operation -eq 'windows' -and $script:windowsInstallStage) {
        $resp.windowsStage = $script:windowsInstallStage
        if ($null -ne $script:windowsNativeCode) {
            $resp.windowsNativeCode = [int]$script:windowsNativeCode
        } elseif ($code -eq 'HYPERV_STEP_FAILED') {
            if ($cause -is [ComponentModel.Win32Exception]) { $resp.windowsNativeCode = $cause.NativeErrorCode }
            elseif ($cause -isnot [Management.Automation.RuntimeException]) { $resp.windowsNativeCode = $cause.HResult }
        }
    }
    return $resp
}
function Resolve-AttachedVhdChain($Vm, [string]$AttachedPath, [int]$MaxDepth = 16) {
    $visited = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $current = Assert-LocalPath $AttachedPath $Vm.Path
    $depth = 0
    $baseVhd = $null
    while ($current) {
        if ($depth -ge $MaxDepth) { return @{ chainValid = $false; reason = 'chain-too-deep'; chainDepth = $depth; basePath = $current; baseVhd = $null } }
        if (-not $visited.Add($current)) { return @{ chainValid = $false; reason = 'chain-cycle'; chainDepth = $depth; basePath = $current; baseVhd = $null } }
        $vhd = Get-VHD -Path $current
        $resolved = Assert-LocalPath ([string]$vhd.Path) $Vm.Path
        if ($resolved -ne $current) { return @{ chainValid = $false; reason = 'path-mismatch'; chainDepth = $depth; basePath = $current; baseVhd = $null } }
        $parent = [string]$vhd.ParentPath
        if ([string]::IsNullOrWhiteSpace($parent)) {
            $baseVhd = $vhd
            return @{ chainValid = $true; reason = 'ok'; chainDepth = $depth; basePath = $resolved; baseVhd = $baseVhd }
        }
        $current = Assert-LocalPath $parent $Vm.Path
        $depth++
    }
    return @{ chainValid = $false; reason = 'empty-chain'; chainDepth = $depth; basePath = ''; baseVhd = $null }
}
function Get-WindowsInstallDiagnostics($Vm) {
    $snaps = @(Get-VMSnapshot -VM $Vm -ErrorAction SilentlyContinue)
    $path = Assert-LocalPath (Join-Path $Vm.Path '.windows-install.json') $Vm.Path
    if([IO.File]::Exists($path)) {
        try {
            if(([IO.FileInfo]::new($path)).Length -gt 65536){return @{state='needs-recovery';reason='invalid-log';snapshotCount=$snaps.Count;chainMatchesBase=$false;baseDiskPath=''}}
            $c=[IO.File]::ReadAllText($path) | ConvertFrom-Json -AsHashtable
            if($c.schema -ne 1 -or $c.vmId -ne [string]$Vm.Id -or $c.workspaceId -ne $o.WorkspaceId -or $c.isoSha256 -ne $o.IsoSha256 -or $c.imageIndex -ne $o.WindowsImageIndex -or $c.userName -ne $o.UserName -or $c.diskGb -ne $o.DiskGb -or $c.phase -notin @('planned','applying','image-ready','ready') -or @($c.preservedDisks).Count -gt 128){return @{state='needs-recovery';reason='identity-mismatch';snapshotCount=$snaps.Count;chainMatchesBase=$false;baseDiskPath=''}}
            $disk=Assert-InstallDiskPath ([string]$c.diskPath) $Vm
            foreach($old in @($c.preservedDisks)){$null=Assert-InstallDiskPath ([string]$old) $Vm}
            $allDrives = @(Get-VMHardDiskDrive -VM $Vm)
            if ($allDrives.Count -eq 1) {
                $attachedFull = [IO.Path]::GetFullPath([string]$allDrives[0].Path)
                if ($attachedFull -ne $disk) {
                    try {
                        $chain = Resolve-AttachedVhdChain $Vm $attachedFull
                        $matchesBase = $chain.chainValid -and ($chain.basePath -eq $disk) -and $chain.baseVhd -and
                            ([string]$chain.baseVhd.DiskIdentifier -eq $c.diskId) -and $c.diskId -and
                            (Test-WindowsDiskCapacity $c $chain.baseVhd.Size) -and ($chain.baseVhd.VhdFormat -eq 'VHDX') -and ($chain.baseVhd.VhdType -eq 'Dynamic')
                        $rs = if ($matchesBase) { 'checkpoint-chain-matched' } else { 'checkpoint-chain-invalid' }
                        return @{ state = 'needs-recovery'; reason = $rs; snapshotCount = $snaps.Count; chainMatchesBase = [bool]$matchesBase; baseDiskPath = $disk }
                    } catch {
                        return @{ state = 'needs-recovery'; reason = 'checkpoint-chain-invalid'; snapshotCount = $snaps.Count; chainMatchesBase = $false; baseDiskPath = $disk }
                    }
                }
            }
            $drives=@(Assert-InstallDrives $Vm $disk)
            if ($snaps.Count -gt 0) {
                return @{ state = 'needs-recovery'; reason = 'checkpoint-active'; snapshotCount = $snaps.Count; chainMatchesBase = $true; baseDiskPath = $disk }
            }
            if($c.phase -eq 'ready') {
                if($drives.Count -ne 1){return @{state='needs-recovery';reason='drive-missing';snapshotCount=$snaps.Count;chainMatchesBase=$false;baseDiskPath=$disk}}
                $null=Confirm-WindowsDisk $c $Vm -AllowAttached:$true
                return @{state='ready';reason='ok';snapshotCount=0;chainMatchesBase=$true;baseDiskPath=$disk}
            }
            if($c.phase -eq 'image-ready') {
                if($drives.Count -ne 0){return @{state='needs-recovery';reason='drive-unexpected';snapshotCount=$snaps.Count;chainMatchesBase=$false;baseDiskPath=$disk}}
                $null=Confirm-WindowsDisk $c $Vm
                return @{state='image-ready';reason='ok';snapshotCount=0;chainMatchesBase=$true;baseDiskPath=$disk}
            }
            if($c.phase -eq 'applying'){return @{state='needs-recovery';reason='incomplete-apply';snapshotCount=$snaps.Count;chainMatchesBase=$false;baseDiskPath=$disk}}
            if($drives.Count -gt 0 -or [IO.File]::Exists($disk)){return @{state='needs-recovery';reason='unexpected-disk';snapshotCount=$snaps.Count;chainMatchesBase=$false;baseDiskPath=$disk}}
            return @{state='empty';reason='ok';snapshotCount=0;chainMatchesBase=$true;baseDiskPath=$disk}
        } catch { return @{state='needs-recovery';reason='probe-error';snapshotCount=$snaps.Count;chainMatchesBase=$false;baseDiskPath=''} }
    }
    $defaultDisk=Assert-InstallDiskPath (Join-Path $Vm.Path 'Windows11.vhdx') $Vm
    try { $drives=@(Assert-InstallDrives $Vm $defaultDisk) } catch { return @{state='needs-recovery';reason='drive-mismatch';snapshotCount=$snaps.Count;chainMatchesBase=$false;baseDiskPath=$defaultDisk} }
    if ($snaps.Count -gt 0) {
        return @{ state = 'needs-recovery'; reason = 'checkpoint-active'; snapshotCount = $snaps.Count; chainMatchesBase = $false; baseDiskPath = $defaultDisk }
    }
    $ready=Assert-LocalPath (Join-Path $Vm.Path '.windows-applied') $Vm.Path
    $legacy=([IO.File]::Exists($ready)) -and ([IO.File]::ReadAllText($ready)).Trim() -eq 'applied'
    if($legacy) {
        try {
            if(-not [IO.File]::Exists($defaultDisk)){return @{state='needs-recovery';reason='missing-disk';snapshotCount=0;chainMatchesBase=$false;baseDiskPath=$defaultDisk}}
            $vhd=Get-VHD -Path $defaultDisk
            if($vhd.Size -ne ([long]$o.DiskGb*1GB) -or $vhd.VhdFormat -ne 'VHDX' -or $vhd.VhdType -ne 'Dynamic' -or $vhd.ParentPath){return @{state='needs-recovery';reason='vhd-mismatch';snapshotCount=0;chainMatchesBase=$false;baseDiskPath=$defaultDisk}}
            if($drives.Count -eq 1){return @{state='ready';reason='ok';snapshotCount=0;chainMatchesBase=$true;baseDiskPath=$defaultDisk}}
            if($drives.Count -eq 0 -and -not $vhd.Attached){return @{state='image-ready';reason='ok';snapshotCount=0;chainMatchesBase=$true;baseDiskPath=$defaultDisk}}
            return @{state='needs-recovery';reason='vhd-attached';snapshotCount=0;chainMatchesBase=$false;baseDiskPath=$defaultDisk}
        } catch { return @{state='needs-recovery';reason='legacy-error';snapshotCount=0;chainMatchesBase=$false;baseDiskPath=$defaultDisk} }
    }
    if($drives.Count -eq 0 -and -not [IO.File]::Exists($defaultDisk)){return @{state='empty';reason='ok';snapshotCount=0;chainMatchesBase=$true;baseDiskPath=$defaultDisk}}
    return @{state='needs-recovery';reason='orphan-disk';snapshotCount=0;chainMatchesBase=$false;baseDiskPath=$defaultDisk}
}
function Get-WindowsInstallProbe($Vm) {
    return (Get-WindowsInstallDiagnostics $Vm).state
}
function Disable-TaskVmAutomaticCheckpoints($Vm) {
    $current = Get-VM -Id $Vm.Id
    if (-not $current.AutomaticCheckpointsEnabled) { return 'already-disabled' }
    if ($current.State -ne 'Off') { throw 'HYPERV_CHECKPOINT_ACTIVE' }
    $snaps = @(Get-VMSnapshot -VM $current -ErrorAction SilentlyContinue)
    if ($snaps.Count -gt 0) { throw 'HYPERV_CHECKPOINT_ACTIVE' }
    $ownerMarker = Join-Path (Split-Path -Parent $current.Path) '.claude-hyperv-owner.json'
    $ownerAlt = Join-Path $current.Path '.claude-hyperv-owner.json'
    if ([IO.File]::Exists($ownerMarker)) {
        if (-not (Test-OwnedVmMarker $ownerMarker ([string]$o.WorkspaceId) ([string]$o.VmName))) { throw 'VM_SCOPE' }
    } elseif ([IO.File]::Exists($ownerAlt)) {
        if (-not (Test-OwnedVmMarker $ownerAlt ([string]$o.WorkspaceId) ([string]$o.VmName))) { throw 'VM_SCOPE' }
    }
    $probe = Get-WindowsInstallProbe $current
    if ($probe -notin @('empty','image-ready','ready')) { throw 'HYPERV_CHECKPOINT_ACTIVE' }
    Set-VM -VM $current -AutomaticCheckpointsEnabled $false
    $after = Get-VM -Id $current.Id
    if ($after.AutomaticCheckpointsEnabled) { throw 'VM_CHECKPOINT_POLICY' }
    return 'disabled'
}
function Complete-WindowsDisk($Vm,$Checkpoint) {
    $script:windowsInstallStage='attach-vhd'
    $path=Assert-InstallDiskPath ([string]$Checkpoint.diskPath) $Vm
    $null=Confirm-WindowsDisk $Checkpoint $Vm
    $drives=@(Assert-InstallDrives $Vm $path)
    if(-not $drives.Count){Add-VMHardDiskDrive -VM $Vm -Path $path}
    $boot=@(Assert-InstallDrives $Vm $path)
    if($boot.Count -ne 1){throw 'DISK_SCOPE'}
    Send-InstallProgress 'boot'
    $script:windowsInstallStage='boot-config'
    Set-VMFirmware -VM $Vm -FirstBootDevice $boot[0]
    $Checkpoint.phase='ready'
    Save-WindowsCheckpoint (Join-Path $Vm.Path '.windows-install.json') $Checkpoint
    # Retained for compatibility. The bound checkpoint, not this text flag,
    # determines whether the disk can be started on subsequent attempts.
    'applied' | Set-Content -LiteralPath (Assert-LocalPath (Join-Path $Vm.Path '.windows-applied') $Vm.Path) -Encoding utf8NoBOM
    if ((Get-VM -Id $Vm.Id).AutomaticCheckpointsEnabled) {
        Set-VM -VM $Vm -AutomaticCheckpointsEnabled $false
        if ((Get-VM -Id $Vm.Id).AutomaticCheckpointsEnabled) { throw 'VM_CHECKPOINT_POLICY' }
    }
    $script:windowsInstallStage='start-vm'
    Start-VM -VM $Vm | Out-Null
}

function Install-WindowsDisk($Data) {
    $script:windowsInstallStage='checkpoint'
    $vm=Target-VM $Data
    if($vm.State -ne 'Off'){throw 'VM_SCOPE'}
    Send-InstallProgress 'recovery'
    $checkpoint=Get-WindowsCheckpoint $vm
    if($checkpoint.phase -in @('image-ready','ready')){Complete-WindowsDisk $vm $checkpoint;return}
    Send-InstallProgress 'disk'
    Apply-WindowsImageToNewDisk $vm $checkpoint $Data
    $script:windowsInstallStage='checkpoint'
    $checkpoint.phase='image-ready';Save-WindowsCheckpoint (Join-Path $vm.Path '.windows-install.json') $checkpoint
    Complete-WindowsDisk $vm $checkpoint
}
function Resolve-WindowsInstallDisk($MountedVhd) {
    $disks=@($MountedVhd | Get-Disk)
    if($disks.Count -ne 1 -or $disks[0] -isnot [Microsoft.Management.Infrastructure.CimInstance]){throw 'DISK_SCOPE'}
    $disk=$disks[0]
    # The Storage module may format BusType as "File Backed Virtual".
    # Use the provider's UInt16 value, without converting display text.
    $bus=$disk.CimInstanceProperties['BusType'].Value
    if($disk.CimSystemProperties.ClassName -ne 'MSFT_Disk' -or $bus -isnot [uint16] -or $bus -ne 15 -or
       $disk.PartitionStyle -ne 'RAW' -or $disk.IsBoot -or $disk.IsSystem){throw 'DISK_SCOPE'}
    return $disk
}
function New-HyperVUnattendXml([string]$UserName, [string]$Password, [string]$NetworkSource, [string]$TimeZoneId, [string]$UiLanguage = '') {
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($Password + 'Password'))
    $name = [Security.SecurityElement]::Escape($UserName)
    $tz = if ($NetworkSource -ne '稍后配置' -and $TimeZoneId) { '<TimeZone>' + [Security.SecurityElement]::Escape($TimeZoneId) + '</TimeZone>' } else { '' }
    $langBlock = ''
    if ($UiLanguage -and $UiLanguage -match '^[a-zA-Z]{2,3}(-[a-zA-Z0-9]{2,8})+$') {
        $langEsc = [Security.SecurityElement]::Escape($UiLanguage)
        $langBlock = "<component name=`"Microsoft-Windows-International-Core`" processorArchitecture=`"amd64`" publicKeyToken=`"31bf3856ad364e35`" language=`"neutral`" versionScope=`"nonSxS`"><InputLocale>$langEsc</InputLocale><SystemLocale>$langEsc</SystemLocale><UILanguage>$langEsc</UILanguage><UserLocale>$langEsc</UserLocale></component>"
    }
    return @"
<?xml version="1.0" encoding="utf-8"?>
<unattend xmlns="urn:schemas-microsoft-com:unattend" xmlns:wcm="http://schemas.microsoft.com/WMIConfig/2002/State">
 <settings pass="specialize"><component name="Microsoft-Windows-Shell-Setup" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS"><ComputerName>ClaudeWorkspace</ComputerName>$tz</component></settings>
 <settings pass="oobeSystem">$langBlock<component name="Microsoft-Windows-Shell-Setup" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS">
  <OOBE><HideOnlineAccountScreens>true</HideOnlineAccountScreens><HideWirelessSetupInOOBE>true</HideWirelessSetupInOOBE></OOBE>
  <UserAccounts><LocalAccounts><LocalAccount wcm:action="add"><Password><Value>$encoded</Value><PlainText>false</PlainText></Password><Name>$name</Name><Group>Administrators</Group></LocalAccount></LocalAccounts></UserAccounts>
  <AutoLogon><Password><Value>$encoded</Value><PlainText>false</PlainText></Password><Enabled>true</Enabled><LogonCount>1</LogonCount><Username>$name</Username></AutoLogon>
  <FirstLogonCommands><SynchronousCommand wcm:action="add"><Order>1</Order><Description>Prepare local VM management</Description><CommandLine>C:\ProgramData\ClaudeBootstrap\pwsh\pwsh.exe -NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -File C:\ProgramData\ClaudeBootstrap\Initialize.ps1</CommandLine></SynchronousCommand></FirstLogonCommands>
 </component></settings>
</unattend>
"@
}
function Apply-WindowsImageToNewDisk($vm,$checkpoint,$Data) {
    $script:windowsInstallStage='new-vhd'
    $diskPath=Assert-InstallDiskPath ([string]$checkpoint.diskPath) $vm
    $iso=$null;$mounted=$null
    try {
        New-VHD -Path $diskPath -SizeBytes ([long]$o.DiskGb*1GB) -Dynamic | Out-Null
        $vhd=Get-VHD -Path $diskPath
        $checkpoint.diskId=[string]$vhd.DiskIdentifier
        $null=Confirm-WindowsDisk $checkpoint $vm
        $checkpoint.phase='applying';Save-WindowsCheckpoint (Join-Path $vm.Path '.windows-install.json') $checkpoint
        $script:windowsInstallStage='mount-vhd'
        $mounted=Mount-VHD -Path $diskPath -Passthru
        $disk=Resolve-WindowsInstallDisk $mounted
        $script:windowsInstallStage='partitions'
        $disk | Initialize-Disk -PartitionStyle GPT | Out-Null
        $efi=New-Partition -DiskNumber $disk.Number -Size 260MB -GptType '{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}' -AssignDriveLetter
        $efi | Format-Volume -FileSystem FAT32 -NewFileSystemLabel 'SYSTEM' -Confirm:$false | Out-Null
        New-Partition -DiskNumber $disk.Number -Size 16MB -GptType '{e3c9e316-0b5c-4db8-817d-f92df00215ae}' | Out-Null
        $windows=New-Partition -DiskNumber $disk.Number -UseMaximumSize -AssignDriveLetter
        $windows | Format-Volume -FileSystem NTFS -NewFileSystemLabel 'Windows' -Confirm:$false | Out-Null
        $target=([string]$windows.DriveLetter)+':\'
        $script:windowsInstallStage='mount-iso'
        $imageBefore=Get-DiskImage -ImagePath ([string]$o.IsoPath)
        if(-not $imageBefore.Attached){$iso=Mount-DiskImage -ImagePath ([string]$o.IsoPath) -PassThru}else{$iso=$imageBefore}
        $volume=$iso | Get-Volume
        $source=([string]$volume.DriveLetter)+':\sources\install.wim'
        if(-not(Test-Path -LiteralPath $source)){$source=([string]$volume.DriveLetter)+':\sources\install.esd'}
        if(-not(Test-Path -LiteralPath $source)){throw 'WINDOWS_MEDIA_UNSUPPORTED'}
        $script:windowsInstallStage='read-image'
        $images=@(Get-WindowsImage -ImagePath $source)
        $image=$images | Where-Object {$_.ImageIndex -eq [int]$o.WindowsImageIndex} | Select-Object -First 1
        if(-not $image){throw 'WINDOWS_MEDIA_UNSUPPORTED'}
        $uiLang = @($image.Languages | Where-Object { $_ -match '^[a-zA-Z]{2,3}(-[a-zA-Z0-9]{2,8})+$' }) | Select-Object -First 1
        if (-not $uiLang -and [string]$o.IsoPath -match '(?i)zh[-_]cn') { $uiLang = 'zh-CN' }
        $script:windowsInstallStage='apply-image'
        Apply-WindowsImageWithProgress $source $image.ImageIndex $target
        $script:windowsInstallStage='bootstrap'
        $bootstrap=Join-Path $target 'ProgramData\ClaudeBootstrap';New-Item -ItemType Directory -Path $bootstrap -Force | Out-Null
        $psArchive=Join-Path $o.Root ('downloads\'+[string]$Data.pwshFile)
        Expand-Archive -LiteralPath $psArchive -DestinationPath (Join-Path $bootstrap 'pwsh') -Force
        @{vmId=[string]$vm.Id;workspaceId=[string]$o.WorkspaceId} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $bootstrap 'identity.json') -Encoding utf8NoBOM
        Copy-Item -LiteralPath ([string]$Data.bootstrapScript) -Destination (Join-Path $bootstrap 'Initialize.ps1')
        $xml = New-HyperVUnattendXml ([string]$o.UserName) ([string]$Data.password) ([string]$o.NetworkSource) ([string]$o.TimeZoneId) ([string]$uiLang)
        $panther=Join-Path $target 'Windows\Panther';New-Item -ItemType Directory -Path $panther -Force | Out-Null
        [IO.File]::WriteAllText((Join-Path $panther 'unattend.xml'),$xml,[Text.UTF8Encoding]::new($false))
        $script:windowsInstallStage='bcdboot'
        & (Join-Path $env:WINDIR 'System32\bcdboot.exe') (Join-Path $target 'Windows') /s (([string]$efi.DriveLetter)+':') /f UEFI *> $null
        if($LASTEXITCODE -ne 0){
            $script:windowsNativeCode=$LASTEXITCODE
            throw 'WINDOWS_BOOT_FILES_FAILED'
        }
    } finally {
        if($mounted){Dismount-VHD -Path $diskPath -ErrorAction SilentlyContinue}
        if($iso -and -not $imageBefore.Attached){Dismount-DiskImage -ImagePath ([string]$o.IsoPath) -ErrorAction SilentlyContinue | Out-Null}
    }

}
function Ensure-HyperVAdministratorsMembership([string]$userSid) {
    if ([string]::IsNullOrWhiteSpace($userSid) -or $userSid -notmatch '^S-1-5-21-[0-9-]+$') { return 'skipped-invalid-sid' }
    $groupSid = 'S-1-5-32-578'
    try {
        $members = @(Get-LocalGroupMember -SID $groupSid -ErrorAction Stop)
        if ($members | Where-Object { $_.SID -and $_.SID.Value -eq $userSid }) {
            return 'already-member'
        }
    } catch {
        # Ignore Get-LocalGroupMember enumeration quirks (e.g. unresolved legacy SID); fall through to idempotent add.
    }
    try {
        Add-LocalGroupMember -SID $groupSid -Member $userSid -ErrorAction Stop
        return 'added'
    } catch {
        if ($_.FullyQualifiedErrorId -match 'MemberExists' -or $_.Exception.Message -match 'already a member|已经是.*成员') {
            return 'already-member'
        }
        return 'best-effort-skipped'
    }
}

if ($ProbeGuestStatus) {
    try {
        Import-Module Hyper-V -ErrorAction Stop
        $probeInput = [Console]::In.ReadLine() | ConvertFrom-Json
        $o = $probeInput.options
        $d = $probeInput.data
        if (-not $o -or -not $d) { Write-Output 'STATUS:StatusUnavailable'; exit 0 }
        $status = Invoke-GuestStatusProbeDirect $d
        Write-Output ('STATUS:' + [string]$status)
        exit 0
    } catch {
        Write-Output 'STATUS:SessionUnavailable'
        exit 0
    }
}
try {
    while($null -ne ($line=$reader.ReadLine())) {
        Reset-HyperVRequestDiagnostics
        $response=@{ok=$false;value='';code='HYPERV_STEP_FAILED'}
        try {
            $request=$line | ConvertFrom-Json;$d=$request.data
            if($request.operation -eq 'exit'){break}
            if($request.operation -eq 'init') {
                $script:hypervSubstage='init-options'
                $o=$d.options
                $verificationOnly=[bool]$d.verificationOnly
                $displayOnly=[bool]$d.displayOnly
                $spawnerOnly=[bool]$SpawnerOnly -or [bool]$d.spawnerOnly
                if(-not $o -or $o.PlatformId -ne 'hyperv' -or $o.VmName -notmatch '^[a-zA-Z0-9_-]{1,50}$' -or -not [IO.Path]::IsPathFullyQualified($o.Root) -or $o.Root.StartsWith('\\') -or ([IO.Path]::GetPathRoot($o.Root).TrimEnd('\') -eq $o.Root.TrimEnd('\'))){throw 'VM_SCOPE'}
                $null=Assert-LocalPath (Join-Path $o.Root 'machines') $o.Root
                $script:sharedState['root']=[string]$o.Root
                $value='initialized'
            } else {
                if(-not $o){throw 'VM_SCOPE'}
                if($verificationOnly -and $request.operation -ne 'boundary-verify'){throw 'UNSUPPORTED_OPERATION'}
                if($displayOnly -and $request.operation -notin @('sync-display','set-display-limit','gpu-login-display')){throw 'UNSUPPORTED_OPERATION'}
                if($spawnerOnly -and $request.operation -ne 'launch-verifier'){throw 'UNSUPPORTED_OPERATION'}
                if($request.operation -eq 'prepare') {
                    $script:hypervSubstage='edition-check'
                    $edition=(Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion').EditionID
                    if($edition -notmatch '^(Professional|Enterprise|Education)'){throw 'HYPERV_EDITION'}
                    $script:hypervSubstage='query-feature'
                    try {
                        $feature=Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop
                    } catch {
                        Save-HyperVErrorContext $_
                        $hr=[int]$_.Exception.GetBaseException().HResult
                        if($hr -eq -2146498548){throw 'HYPERV_FEATURE_NOT_FOUND'}
                        throw 'HYPERV_FEATURE_QUERY_FAILED'
                    }
                    if(-not $feature){throw 'HYPERV_FEATURE_NOT_FOUND'}
                    if($feature.State -in @('EnablePending','DisablePending')){throw 'HYPERV_RESTART'}
                    if($feature.State -ne 'Enabled') {
                        $script:hypervSubstage='enable-feature'
                        try {
                            Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -All -NoRestart -ErrorAction Stop | Out-Null
                        } catch {
                            Save-HyperVErrorContext $_
                            $hr=[int]$_.Exception.GetBaseException().HResult
                            if($hr -eq -2146498548){throw 'HYPERV_FEATURE_NOT_FOUND'}
                            throw
                        }
                        $null = Ensure-HyperVAdministratorsMembership ([string]$d.userSid)
                        throw 'HYPERV_RESTART'
                    }
                    $script:hypervSubstage='import-module'
                    try { Import-Module Hyper-V -ErrorAction Stop } catch { Save-HyperVErrorContext $_; throw 'HYPERV_MODULE_UNAVAILABLE' }
                    $script:hypervSubstage='check-vmms'
                    $service = Get-Service vmms -ErrorAction SilentlyContinue
                    if (!$service) { throw 'HYPERV_VMMS_MISSING' }
                    if ($service.StartType -eq 'Disabled') { throw 'HYPERV_VMMS_DISABLED' }
                    if ($service.Status -ne 'Running') { throw 'HYPERV_VMMS_STOPPED' }
                    $null = Ensure-HyperVAdministratorsMembership ([string]$d.userSid)
                    $value='ready'
                } else {
                    $script:hypervSubstage='import-module'
                    Import-Module Hyper-V -ErrorAction Stop
                    switch($request.operation) {
                        'ensure' {
                            $script:hypervSubstage='resolve-vm'
                            $value=Resolve-OrCreateTaskVm $d
                        }
                        'windows-install-state' {
                            $vm=Target-VM $d
                            $value=Get-WindowsInstallProbe $vm
                        }
                        'windows-install-diagnose' {
                            $vm=Target-VM $d
                            $value=(Get-WindowsInstallDiagnostics $vm) | ConvertTo-Json -Compress
                        }
                        'disk-expansion-inspect' { $value=(Get-DiskExpansionReport (Get-DiskExpansionTarget $d) $d) | ConvertTo-Json -Compress }
                        'disk-expansion-apply' { $value=(Invoke-TaskDiskExpansion $d) | ConvertTo-Json -Compress }
                        'disk-expansion-delete-backup' { $value=(Invoke-TaskDiskExpansionDeleteBackup $d) | ConvertTo-Json -Compress }
                        'hyperv-resources-inspect' { $value=(Get-TaskHyperVResources $d) | ConvertTo-Json -Compress }
                        'hyperv-resources-apply' { $value=(Set-TaskHyperVResources $d) | ConvertTo-Json -Compress }
                        'ensure-checkpoint-policy' {
                            $vm=Target-VM $d
                            $value=Disable-TaskVmAutomaticCheckpoints $vm
                        }
                        'configure' {
                            $script:hypervSubstage='target-vm'
                            $vm=Target-VM $d;if($vm.State -ne 'Off'){throw 'VM_SCOPE'}
                            $script:hypervSubstage='remove-nics'
                            Get-VMNetworkAdapter -VM $vm | Remove-VMNetworkAdapter
                            $script:hypervSubstage='guard-console'
                            Guard-Console $vm
                            $script:hypervSubstage='disable-metadata'
                            Disable-HostMetadata $vm
                            $script:hypervSubstage='set-processor'
                            Set-VMProcessor -VM $vm -Count ([int]$o.CpuCount)
                            $script:hypervSubstage='set-memory'
                            Set-VMMemory -VM $vm -DynamicMemoryEnabled $false -StartupBytes ([long]$o.MemoryMb*1MB)
                            $script:hypervSubstage='set-firmware'
                            Set-VMFirmware -VM $vm -EnableSecureBoot On -SecureBootTemplate MicrosoftWindows
                            $script:hypervSubstage='enable-vtpm'
                            Enable-TaskVirtualTpm $vm
                            $script:hypervSubstage='verify-security'
                            if(-not (Get-VMSecurity -VM $vm).TpmEnabled -or [string](Get-VMFirmware -VM $vm).SecureBoot -ne 'On'){throw 'VM_SECURITY'}
                            $script:hypervSubstage='set-vm-options'
                            Set-VM -VM $vm -AutomaticStartAction Nothing -AutomaticStopAction ShutDown -AutomaticCheckpointsEnabled $false
                            if((Get-VM -Id $vm.Id).AutomaticCheckpointsEnabled){throw 'VM_CHECKPOINT_POLICY'}
                            try{Set-VM -VM $vm -EnhancedSessionTransportType VMBus -ErrorAction SilentlyContinue}catch{}
                            $value='configured'
                        }
                        'launch-verifier' {
                            if(([string]$d.pipeName) -notmatch '^ClaudeSetup-[a-f0-9]{32}$'){throw 'VM_SCOPE'}
                            $scriptFile=Assert-LocalPath ([string]$d.scriptPath) (Join-Path $o.Root 'private')
                            if((Get-FileHash -LiteralPath $scriptFile -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $PSCommandPath -Algorithm SHA256).Hash){throw 'VM_SCOPE'}
                            $launchAsSpawner=(-not $spawnerOnly) -and [bool]$d.spawnerOnly
                            $start=[Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME 'pwsh.exe'));$start.UseShellExecute=$false;$start.CreateNoWindow=$true
                            $childArgs=@('-NoLogo','-NoProfile','-File',$scriptFile,'-PipeName',[string]$d.pipeName)
                            if($launchAsSpawner){$childArgs+='-SpawnerOnly'}
                            foreach($a in $childArgs){$start.ArgumentList.Add($a)}
                            $process=[Diagnostics.Process]::Start($start);if($process){Register-SupervisedChild $process};$value=[string]$process.Id
                        }
                        'boundary-prepare' {
                            $vm=Target-VM $d
                            if(@(Get-VMNetworkAdapter -VM $vm).Count){if($vm.State -ne 'Off'){throw 'BOUNDARY_NICS'};Get-VMNetworkAdapter -VM $vm | Remove-VMNetworkAdapter}
                            Guard-Console $vm
                            Disable-HostMetadata $vm
                            $path=Bus-ServicePath $d;$expected='Claudome '+[string]$vm.Id+' '+[string]$o.WorkspaceId
                            if(Test-Path -LiteralPath $path){if((Get-ItemPropertyValue -LiteralPath $path -Name ElementName) -ne $expected){throw 'BOUNDARY_SERVICE'}}
                            else{New-Item -Path $path -Force | Out-Null;New-ItemProperty -LiteralPath $path -Name ElementName -Value $expected -PropertyType String | Out-Null}
                            if($d.PSObject.Properties['clipboardServiceId'] -and -not [string]::IsNullOrWhiteSpace([string]$d.clipboardServiceId)) {
                                $clipPath=Clipboard-ServicePath $d;$clipExpected='ClaudomeClipboard '+[string]$vm.Id+' '+[string]$o.WorkspaceId
                                if(Test-Path -LiteralPath $clipPath){if((Get-ItemPropertyValue -LiteralPath $clipPath -Name ElementName) -ne $clipExpected){throw 'BOUNDARY_SERVICE'}}
                                else{New-Item -Path $clipPath -Force | Out-Null;New-ItemProperty -LiteralPath $clipPath -Name ElementName -Value $clipExpected -PropertyType String | Out-Null}
                            }
                            Verify-BusService $d $vm;$value='verified'
                        }
                        'gpu-status' { $value = Get-TaskGpuStatus (Target-VM $d) $d }
                        'gpu-login-display' { $value = Repair-TaskGpuLoginDisplay $d }
                        'gpu-enable' { $value = Set-TaskGpuPartition $d $true }
                        'gpu-disable' { $value = Set-TaskGpuPartition $d $false }
                        'gpu-repair' { $value = Set-TaskGpuPartition $d $false -Repair }
                        'shared-drive-register' {
                            $vm=Target-VM $d
                            $bytes=[Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes('ClaudomeSharedDriveV1:'+([guid]$vm.Id).ToString('D')))
                            $service=([guid]::new([byte[]]$bytes[0..15])).ToString('D')
                            if([string]$d.serviceId -ne $service){throw 'VM_SCOPE'}
                            $path='HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Virtualization\GuestCommunicationServices\'+$service
                            $label='ClaudomeSharedDrive '+([guid]$vm.Id).ToString('D')
                            if(Test-Path -LiteralPath $path){if((Get-ItemPropertyValue -LiteralPath $path -Name ElementName) -ne $label){throw 'VM_SCOPE'}}
                            else{New-Item -Path $path -Force|Out-Null;New-ItemProperty -LiteralPath $path -Name ElementName -Value $label -PropertyType String|Out-Null}
                            $value='registered'
                        }
                        'shared-drive-prepare-dir' {
                            $vm = Target-VM $d
                            if (([string]$o.WorkspaceId) -cnotmatch '^[a-f0-9]{32}$') { throw 'VM_SCOPE' }
                            $session = Guest-Session $d
                            try {
                                $value = Invoke-Command -Session $session -ArgumentList ([string]$vm.Id),([string]$o.WorkspaceId) -ScriptBlock {
                                    param($vmId, $workspaceId)
                                    $ErrorActionPreference = 'Stop'
                                    $identity = Get-Content -LiteralPath 'C:\ProgramData\ClaudeBootstrap\identity.json' -Raw | ConvertFrom-Json
                                    if ($identity.vmId -ne $vmId -or $identity.workspaceId -ne $workspaceId) { throw 'VM_SCOPE' }
                                    $baseDir = [IO.Path]::GetFullPath('C:\ProgramData\ClaudomeSharedDrive')
                                    $targetDir = [IO.Path]::GetFullPath((Join-Path $baseDir $workspaceId))
                                    for ($part = $targetDir; $part; $part = [IO.Path]::GetDirectoryName($part)) {
                                        if ((Test-Path -LiteralPath $part) -and ((Get-Item -LiteralPath $part -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'VM_SCOPE' }
                                    }
                                    $adminSid = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
                                    $systemSid = [Security.Principal.SecurityIdentifier]::new('S-1-5-18')
                                    foreach ($dir in @($baseDir, $targetDir)) {
                                        if (Test-Path -LiteralPath $dir -PathType Leaf) { throw 'VM_SCOPE' }
                                        New-Item -ItemType Directory -Path $dir -Force | Out-Null
                                        if ((Get-Item -LiteralPath $dir -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'VM_SCOPE' }
                                        $acl = [Security.AccessControl.DirectorySecurity]::new()
                                        $acl.SetOwner($adminSid)
                                        $acl.SetAccessRuleProtection($true, $false)
                                        foreach ($sid in @($systemSid, $adminSid)) {
                                            $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
                                        }
                                        Set-Acl -LiteralPath $dir -AclObject $acl
                                        $check = Get-Acl -LiteralPath $dir
                                        $ownerSid = $check.GetOwner([Security.Principal.SecurityIdentifier]).Value
                                        if ($ownerSid -notin @('S-1-5-18', 'S-1-5-32-544') -or -not $check.AreAccessRulesProtected) { throw 'VM_SCOPE' }
                                        foreach ($rule in $check.Access) {
                                            $sid = $rule.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value
                                            if ($sid -notin @('S-1-5-18', 'S-1-5-32-544')) { throw 'VM_SCOPE' }
                                        }
                                    }
                                    foreach ($child in Get-ChildItem -LiteralPath $targetDir -Force -ErrorAction SilentlyContinue) {
                                        if ($child.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'VM_SCOPE' }
                                    }
                                    return 'prepared'
                                }
                            } finally { Remove-PSSession $session }
                        }
                        'boundary-verify' {$vm=Target-VM $d;Verify-BusService $d $vm;$value='verified'}
                        'boundary-offline' {$vm=Target-VM $d;Guard-Console $vm;Disable-HostMetadata $vm;Assert-NoNetworkAdapter $vm;Verify-Console $vm;$value='verified'}
                        'console-restore' {$value=Restore-Console (Target-VM $d)}
                        'set-clipboard' {
                            $vm=Target-VM $d
                            $want=[bool]$d.enabled
                            if($null -eq $o.PSObject.Properties['SharedClipboardEnabled']){Add-Member -InputObject $o -MemberType NoteProperty -Name SharedClipboardEnabled -Value $want -Force}
                            else{$o.SharedClipboardEnabled=$want}
                            $audioNeeds=($null -ne $o.PSObject.Properties['AudioPlaybackEnabled'] -and [bool]$o.AudioPlaybackEnabled) -or ($null -ne $o.PSObject.Properties['MicrophoneEnabled'] -and [bool]$o.MicrophoneEnabled)
                            $o.HyperVBasicConsoleConfirmed=(-not $want -and -not $audioNeeds)
                            $value=Invoke-ConsolePolicyLock {
                                $root='HKLM:\SOFTWARE\Claudome\HyperVConsolePolicy';$current=[bool](Get-VMHost).EnableEnhancedSessionMode
                                if(-not(Test-Path -LiteralPath $root)){New-Item -Path $root -Force | Out-Null;New-ItemProperty -Path $root -Name OriginalEnabled -PropertyType DWord -Value ([int]$current) | Out-Null}
                                $owner=Console-Owner $vm
                                if(Test-Path -LiteralPath $owner){if((Get-ItemPropertyValue -LiteralPath $owner -Name WorkspaceId) -ne $o.WorkspaceId){throw 'VM_SCOPE'}}
                                else{New-Item -Path $owner -Force | Out-Null;New-ItemProperty -Path $owner -Name WorkspaceId -Value ([string]$o.WorkspaceId) -PropertyType String | Out-Null}
                                $vmNeedsEnhanced=($want -or $audioNeeds)
                                New-ItemProperty -LiteralPath $owner -Name NeedsEnhanced -PropertyType DWord -Value ([int]$vmNeedsEnhanced) -Force | Out-Null
                                $target=Get-ConsoleAggregatedEnhancedTarget $root ([string]$vm.Id) $vmNeedsEnhanced
                                if($vmNeedsEnhanced){Set-VM -VM $vm -EnhancedSessionTransportType VMBus}
                                $vmRead=Get-VM -Id $vm.Id
                                $hvSocket=([string]$vmRead.EnhancedSessionTransportType -eq 'VMBus')
                                if($vmNeedsEnhanced -and -not $hvSocket){throw 'HYPERV_CONSOLE_POLICY'}
                                if($current -ne $target){Set-VMHost -EnableEnhancedSessionMode $target}
                                $hostEnhanced=[bool](Get-VMHost).EnableEnhancedSessionMode
                                if($hostEnhanced -ne $target){throw 'HYPERV_CONSOLE_POLICY'}
                                @{hostEnhanced=$hostEnhanced;hvSocket=$hvSocket} | ConvertTo-Json -Compress
                            }
                        }
                        'set-audio-policy' {
                            $vm=Target-VM $d
                            $wantAudio=[bool]$d.audioPlayback
                            $wantMic=[bool]$d.microphone
                            $wantClip=if($null -ne $d.PSObject.Properties['sharedClipboard']){[bool]$d.sharedClipboard}elseif($null -ne $o.PSObject.Properties['SharedClipboardEnabled']){[bool]$o.SharedClipboardEnabled}else{$true}
                            foreach($pair in @(@('AudioPlaybackEnabled',$wantAudio),@('MicrophoneEnabled',$wantMic),@('SharedClipboardEnabled',$wantClip))){
                                if($null -eq $o.PSObject.Properties[$pair[0]]){Add-Member -InputObject $o -MemberType NoteProperty -Name $pair[0] -Value $pair[1] -Force}
                                else{$o.($pair[0])=$pair[1]}
                            }
                            $vmNeedsEnhanced=($wantAudio -or $wantMic -or $wantClip)
                            $o.HyperVBasicConsoleConfirmed=(-not $vmNeedsEnhanced)
                            $hostState=Invoke-ConsolePolicyLock {
                                $root='HKLM:\SOFTWARE\Claudome\HyperVConsolePolicy';$current=[bool](Get-VMHost).EnableEnhancedSessionMode
                                if(-not(Test-Path -LiteralPath $root)){New-Item -Path $root -Force | Out-Null;New-ItemProperty -Path $root -Name OriginalEnabled -PropertyType DWord -Value ([int]$current) | Out-Null}
                                $owner=Console-Owner $vm
                                if(Test-Path -LiteralPath $owner){if((Get-ItemPropertyValue -LiteralPath $owner -Name WorkspaceId) -ne $o.WorkspaceId){throw 'VM_SCOPE'}}
                                else{New-Item -Path $owner -Force | Out-Null;New-ItemProperty -Path $owner -Name WorkspaceId -Value ([string]$o.WorkspaceId) -PropertyType String | Out-Null}
                                New-ItemProperty -LiteralPath $owner -Name NeedsEnhanced -PropertyType DWord -Value ([int]$vmNeedsEnhanced) -Force | Out-Null
                                $target=Get-ConsoleAggregatedEnhancedTarget $root ([string]$vm.Id) $vmNeedsEnhanced
                                if($vmNeedsEnhanced){Set-VM -VM $vm -EnhancedSessionTransportType VMBus}
                                $vmRead=Get-VM -Id $vm.Id
                                $transportOk=([string]$vmRead.EnhancedSessionTransportType -eq 'VMBus')
                                if($vmNeedsEnhanced -and -not $transportOk){throw 'HYPERV_CONSOLE_POLICY'}
                                if($current -ne $target){Set-VMHost -EnableEnhancedSessionMode $target}
                                $hostEnhanced=[bool](Get-VMHost).EnableEnhancedSessionMode
                                if($hostEnhanced -ne $target){throw 'HYPERV_CONSOLE_POLICY'}
                                @{hostEnhanced=$hostEnhanced;hvSocket=$transportOk;transport=[string]$vmRead.EnhancedSessionTransportType}
                            }
                            $guestApplied=$false
                            $guestError=''
                            if($vm.State -eq 'Running' -and $d.PSObject.Properties['password'] -and -not [string]::IsNullOrEmpty([string]$d.password)){
                                $session=$null
                                try{
                                    $session=Guest-Session $d
                                    $guestApplied=[bool](Invoke-Command -Session $session -ScriptBlock {
                                        param($vmId,$workspaceId,$allowClip,$allowAudio,$allowMic)
                                        $ErrorActionPreference='Stop'
                                        $sys=Get-CimInstance Win32_ComputerSystem
                                        $id=Get-Content -LiteralPath 'C:\ProgramData\ClaudeBootstrap\identity.json' -Raw | ConvertFrom-Json
                                        if($sys.Manufacturer -ne 'Microsoft Corporation' -or $sys.Model -ne 'Virtual Machine' -or $id.vmId -ne $vmId -or $id.workspaceId -ne $workspaceId){throw 'VM_SCOPE'}
                                        $policy='HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services'
                                        if(-not(Test-Path -LiteralPath $policy)){New-Item -Path $policy -Force | Out-Null}
                                        $prevVals=Get-ItemProperty -LiteralPath $policy -ErrorAction SilentlyContinue
                                        $expected=@{
                                            fDisableClip=[int](-not $allowClip)
                                            fDisableCdm=1
                                            fDisableCpm=1
                                            fDisableLPT=1
                                            fDisableCam=[int](-not $allowAudio)
                                            fDisablePNPRedir=1
                                            fDisableAudio=[int](-not $allowAudio)
                                            fDisableAudioCapture=[int](-not $allowMic)
                                            fDisableCameraRedir=1
                                            fDisableCcm=1
                                        }
                                        $policyChanged=$false
                                        foreach($entry in $expected.GetEnumerator()){
                                            $prevProp=if($prevVals){$prevVals.PSObject.Properties[$entry.Key]}else{$null}
                                            if($null -eq $prevProp -or [int]$prevProp.Value -ne [int]$entry.Value){$policyChanged=$true}
                                            New-ItemProperty -Path $policy -Name $entry.Key -PropertyType DWord -Value ([int]$entry.Value) -Force | Out-Null
                                        }
                                        $vals=Get-ItemProperty -LiteralPath $policy
                                        foreach($entry in $expected.GetEnumerator()){
                                            $p=$vals.PSObject.Properties[$entry.Key]
                                            if($null -eq $p -or [int]$p.Value -ne [int]$entry.Value){return $false}
                                        }
                                        # termsrv.dll only reads HKLM Terminal Services Machine Group Policy (fDisableCam/fDisableClip)
                                        # inside CRemoteConnectionManager::Start(). Reload TermService whenever policy changed or no
                                        # active Enhanced Session is connected; skip restarting TermService during idempotent reconnect
                                        # reconciliation when policy is already identical and an Enhanced Session is live.
                                        $tsSvc=Get-Service -Name 'TermService' -ErrorAction SilentlyContinue
                                        $umSvc=Get-Service -Name 'UmRdpService' -ErrorAction SilentlyContinue
                                        $umWasRunning=($null -ne $umSvc -and $umSvc.Status -eq 'Running')
                                        $hasActiveEnhanced=$false
                                        try{$hasActiveEnhanced=(((& "$env:SystemRoot\System32\query.exe" session 2>$null) -join "`n") -match '31c5ce94259d4006a9e4#')}catch{$hasActiveEnhanced=$false}
                                        $needsTermServiceReload=($policyChanged -or (-not $hasActiveEnhanced))
                                        if($allowAudio -or $allowMic){
                                            if($null -eq $tsSvc){return $false}
                                            if($tsSvc.Status -ne 'Running'){Start-Service -Name 'TermService' -ErrorAction Stop}
                                            elseif($needsTermServiceReload){Restart-Service -Name 'TermService' -Force -ErrorAction Stop}
                                            foreach($svcName in @('UmRdpService','AudioEndpointBuilder','Audiosrv')){
                                                $svc=Get-Service -Name $svcName -ErrorAction SilentlyContinue
                                                if($svc -and $svc.Status -ne 'Running'){Start-Service -Name $svcName -ErrorAction SilentlyContinue}
                                            }
                                            if($needsTermServiceReload -or $tsSvc.Status -ne 'Running'){
                                                for($wait=0;$wait -lt 30;$wait++){
                                                    $tsNow=Get-Service -Name 'TermService' -ErrorAction SilentlyContinue
                                                    $qs=''
                                                    try{$qs=((& "$env:SystemRoot\System32\query.exe" session 2>$null) -join "`n")}catch{$qs=''}
                                                    if($tsNow -and $tsNow.Status -eq 'Running' -and $qs -match '31c5ce94259d4006a9e4'){break}
                                                    Start-Sleep -Milliseconds 200
                                                }
                                            }
                                            $tsFinal=Get-Service -Name 'TermService' -ErrorAction SilentlyContinue
                                            if(-not $tsFinal -or $tsFinal.Status -ne 'Running'){return $false}
                                        }elseif($tsSvc -and $tsSvc.Status -eq 'Running' -and $needsTermServiceReload){
                                            Restart-Service -Name 'TermService' -Force -ErrorAction Stop
                                            if($umWasRunning){Start-Service -Name 'UmRdpService' -ErrorAction SilentlyContinue}
                                            $tsFinal=Get-Service -Name 'TermService' -ErrorAction SilentlyContinue
                                            if(-not $tsFinal -or $tsFinal.Status -ne 'Running'){return $false}
                                        }
                                        return $true
                                    } -ArgumentList ([string]$vm.Id),([string]$o.WorkspaceId),$wantClip,$wantAudio,$wantMic)
                                    if(-not $guestApplied){$guestError='GUEST_POLICY_READBACK_MISMATCH'}
                                }catch{
                                    $guestApplied=$false
                                    $guestError=if($_.Exception.Message -eq 'VM_SCOPE'){'VM_SCOPE'}else{'GUEST_POLICY_APPLY_FAILED'}
                                }finally{if($session){Remove-PSSession $session}}
                            }else{
                                $guestError=if($vm.State -ne 'Running'){'VM_NOT_RUNNING'}else{'GUEST_PASSWORD_MISSING'}
                            }
                            $value=@{hostEnhanced=$hostState.hostEnhanced;hvSocket=$hostState.hvSocket;guestApplied=$guestApplied;guestError=$guestError;audioPlayback=$wantAudio;microphone=$wantMic} | ConvertTo-Json -Compress
                        }
                        'set-autologon' {
                            $vm=Target-VM $d
                            $enable=[bool]$d.enabled
                            $session=$null
                            try{
                                $session=Guest-Session $d
                                $value=[string](Invoke-Command -Session $session -ScriptBlock {
                                    param($vmId,$workspaceId,$userName,$secret,$enable)
                                    $ErrorActionPreference='Stop'
                                    $sys=Get-CimInstance Win32_ComputerSystem
                                    $id=Get-Content -LiteralPath 'C:\ProgramData\ClaudeBootstrap\identity.json' -Raw | ConvertFrom-Json
                                    if($sys.Manufacturer -ne 'Microsoft Corporation' -or $sys.Model -ne 'Virtual Machine' -or $id.vmId -ne $vmId -or $id.workspaceId -ne $workspaceId){throw 'VM_SCOPE'}
                                    if(-not ('ClaudomeGuestLsaAutoLogonV3' -as [type])){
                                        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class ClaudomeGuestLsaAutoLogonV3
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LSA_UNICODE_STRING { public ushort Length; public ushort MaximumLength; public IntPtr Buffer; }
    [StructLayout(LayoutKind.Sequential)]
    private struct LSA_OBJECT_ATTRIBUTES { public int Length; public IntPtr RootDirectory; public IntPtr ObjectName; public uint Attributes; public IntPtr SecurityDescriptor; public IntPtr SecurityQualityOfService; }
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint LsaOpenPolicy(IntPtr SystemName, ref LSA_OBJECT_ATTRIBUTES ObjectAttributes, uint DesiredAccess, out IntPtr PolicyHandle);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint LsaStorePrivateData(IntPtr PolicyHandle, ref LSA_UNICODE_STRING KeyName, IntPtr PrivateData);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint LsaRetrievePrivateData(IntPtr PolicyHandle, ref LSA_UNICODE_STRING KeyName, out IntPtr PrivateData);
    [DllImport("advapi32.dll")]
    private static extern uint LsaFreeMemory(IntPtr Buffer);
    [DllImport("advapi32.dll")]
    private static extern uint LsaClose(IntPtr ObjectHandle);

    private const uint POLICY_GET_PRIVATE_INFORMATION = 0x00000004;
    private const uint POLICY_CREATE_SECRET = 0x00000020;

    public static void ClearDefaultPassword() => SetDefaultPassword(null);

    public static void SetDefaultPassword(string passwordOrNull)
    {
        var oa = new LSA_OBJECT_ATTRIBUTES();
        oa.Length = Marshal.SizeOf<LSA_OBJECT_ATTRIBUTES>();
        uint st = LsaOpenPolicy(IntPtr.Zero, ref oa, POLICY_CREATE_SECRET, out var handle);
        if (st != 0) throw new InvalidOperationException("LSA_OPEN_FAILED:" + st.ToString("X8"));
        IntPtr keyBuf = IntPtr.Zero, dataBuf = IntPtr.Zero, dataStructPtr = IntPtr.Zero;
        bool deleting = string.IsNullOrEmpty(passwordOrNull);
        try
        {
            const string keyName = "DefaultPassword";
            keyBuf = Marshal.StringToHGlobalUni(keyName);
            var keyUs = new LSA_UNICODE_STRING
            {
                Length = (ushort)(keyName.Length * 2),
                MaximumLength = (ushort)((keyName.Length + 1) * 2),
                Buffer = keyBuf
            };
            if (!deleting)
            {
                dataBuf = Marshal.StringToHGlobalUni(passwordOrNull);
                var dataUs = new LSA_UNICODE_STRING
                {
                    Length = (ushort)(passwordOrNull.Length * 2),
                    MaximumLength = (ushort)((passwordOrNull.Length + 1) * 2),
                    Buffer = dataBuf
                };
                dataStructPtr = Marshal.AllocHGlobal(Marshal.SizeOf<LSA_UNICODE_STRING>());
                Marshal.StructureToPtr(dataUs, dataStructPtr, false);
            }
            st = LsaStorePrivateData(handle, ref keyUs, dataStructPtr);
            if (st != 0 && !(deleting && st == 0xC0000034))
                throw new InvalidOperationException("LSA_STORE_FAILED:" + st.ToString("X8"));
        }
        finally
        {
            if (dataStructPtr != IntPtr.Zero) Marshal.FreeHGlobal(dataStructPtr);
            if (dataBuf != IntPtr.Zero)
            {
                if (!deleting)
                {
                    for (int i = 0; i < passwordOrNull.Length * 2; i++) Marshal.WriteByte(dataBuf, i, 0);
                }
                Marshal.FreeHGlobal(dataBuf);
            }
            if (keyBuf != IntPtr.Zero) Marshal.FreeHGlobal(keyBuf);
            LsaClose(handle);
        }
    }

    public static bool HasDefaultPassword()
    {
        var oa = new LSA_OBJECT_ATTRIBUTES();
        oa.Length = Marshal.SizeOf<LSA_OBJECT_ATTRIBUTES>();
        uint st = LsaOpenPolicy(IntPtr.Zero, ref oa, POLICY_GET_PRIVATE_INFORMATION, out var handle);
        if (st != 0) throw new InvalidOperationException("LSA_READ_OPEN_FAILED:" + st.ToString("X8"));
        IntPtr keyBuf = IntPtr.Zero;
        try
        {
            const string keyName = "DefaultPassword";
            keyBuf = Marshal.StringToHGlobalUni(keyName);
            var keyUs = new LSA_UNICODE_STRING
            {
                Length = (ushort)(keyName.Length * 2),
                MaximumLength = (ushort)((keyName.Length + 1) * 2),
                Buffer = keyBuf
            };
            st = LsaRetrievePrivateData(handle, ref keyUs, out var dataPtr);
            if (st == 0xC0000034) return false;
            if (st != 0) throw new InvalidOperationException("LSA_READ_FAILED:" + st.ToString("X8"));
            if (dataPtr == IntPtr.Zero) return false;
            try
            {
                var res = Marshal.PtrToStructure<LSA_UNICODE_STRING>(dataPtr);
                return res.Length > 0;
            }
            finally
            {
                LsaFreeMemory(dataPtr);
            }
        }
        finally
        {
            if (keyBuf != IntPtr.Zero) Marshal.FreeHGlobal(keyBuf);
            LsaClose(handle);
        }
    }

    public static bool SecretObjectExists()
    {
        var oa = new LSA_OBJECT_ATTRIBUTES();
        oa.Length = Marshal.SizeOf<LSA_OBJECT_ATTRIBUTES>();
        uint st = LsaOpenPolicy(IntPtr.Zero, ref oa, POLICY_GET_PRIVATE_INFORMATION, out var handle);
        if (st != 0) throw new InvalidOperationException("LSA_READ_OPEN_FAILED:" + st.ToString("X8"));
        IntPtr keyBuf = IntPtr.Zero;
        try
        {
            const string keyName = "DefaultPassword";
            keyBuf = Marshal.StringToHGlobalUni(keyName);
            var keyUs = new LSA_UNICODE_STRING
            {
                Length = (ushort)(keyName.Length * 2),
                MaximumLength = (ushort)((keyName.Length + 1) * 2),
                Buffer = keyBuf
            };
            st = LsaRetrievePrivateData(handle, ref keyUs, out var dataPtr);
            if (st == 0xC0000034) return false;
            if (st != 0) throw new InvalidOperationException("LSA_READ_FAILED:" + st.ToString("X8"));
            if (dataPtr == IntPtr.Zero) return false;
            LsaFreeMemory(dataPtr);
            return true;
        }
        finally
        {
            if (keyBuf != IntPtr.Zero) Marshal.FreeHGlobal(keyBuf);
            LsaClose(handle);
        }
    }
}
'@
                                    }
                                    $winlogon='HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon'
                                    # Always delete any plaintext DefaultPassword and stale AutoLogonCount from registry.
                                    Remove-ItemProperty -Path $winlogon -Name DefaultPassword -ErrorAction SilentlyContinue
                                    Remove-ItemProperty -Path $winlogon -Name AutoLogonCount -ErrorAction SilentlyContinue
                                    if($enable){
                                        if([string]::IsNullOrEmpty($secret) -or [string]::IsNullOrWhiteSpace($userName)){throw 'AUTOLOGON_INPUT_INVALID'}
                                        [ClaudomeGuestLsaAutoLogonV3]::SetDefaultPassword($secret)
                                        New-ItemProperty -Path $winlogon -Name AutoAdminLogon -PropertyType String -Value '1' -Force | Out-Null
                                        New-ItemProperty -Path $winlogon -Name DefaultUserName -PropertyType String -Value $userName -Force | Out-Null
                                        New-ItemProperty -Path $winlogon -Name DefaultDomainName -PropertyType String -Value $env:COMPUTERNAME -Force | Out-Null
                                        Remove-ItemProperty -Path $winlogon -Name DefaultPassword -ErrorAction SilentlyContinue
                                        $check=Get-ItemProperty -Path $winlogon
                                        if([string]$check.AutoAdminLogon -ne '1' -or $null -ne $check.PSObject.Properties['DefaultPassword'] -or -not [ClaudomeGuestLsaAutoLogonV3]::HasDefaultPassword()){throw 'AUTOLOGON_VERIFY_FAILED'}
                                        return 'autologon-enabled'
                                    }else{
                                        [ClaudomeGuestLsaAutoLogonV3]::ClearDefaultPassword()
                                        New-ItemProperty -Path $winlogon -Name AutoAdminLogon -PropertyType String -Value '0' -Force | Out-Null
                                        Remove-ItemProperty -Path $winlogon -Name DefaultUserName -ErrorAction SilentlyContinue
                                        Remove-ItemProperty -Path $winlogon -Name DefaultDomainName -ErrorAction SilentlyContinue
                                        Remove-ItemProperty -Path $winlogon -Name DefaultPassword -ErrorAction SilentlyContinue
                                        $check=Get-ItemProperty -Path $winlogon
                                        if([string]$check.AutoAdminLogon -ne '0' -or $null -ne $check.PSObject.Properties['DefaultPassword'] -or [ClaudomeGuestLsaAutoLogonV3]::SecretObjectExists()){throw 'AUTOLOGON_VERIFY_FAILED'}
                                        return 'autologon-disabled'
                                    }
                                } -ArgumentList ([string]$vm.Id),([string]$o.WorkspaceId),([string]$o.UserName),([string]$d.password),$enable)
                            }finally{if($session){Remove-PSSession $session}}
                        }
                        'clipboard-status' {
                            $vm=Target-VM $d
                            $hostEnhanced=[bool](Get-VMHost).EnableEnhancedSessionMode
                            $hvSocket=([string]$vm.EnhancedSessionTransportType -in @('VMBus','HvSocket'))
                            $value=@{'hostEnhanced'=$hostEnhanced;'hvSocket'=$hvSocket} | ConvertTo-Json -Compress
                        }
                        'set-display-limit' {
                            $vm=Target-VM $d
                            $width=[int]$d.width
                            $height=[int]$d.height
                            if(('{0}x{1}' -f $width,$height) -notin @('1920x1080','2560x1440','3840x2160')){throw 'DISPLAY_TIER_INVALID'}
                            if($vm.State -ne 'Off'){
                                $value=@{status='POWER_OFF_REQUIRED'} | ConvertTo-Json -Compress
                                break
                            }
                            Set-VMVideo -VM $vm -HorizontalResolution $width -VerticalResolution $height -ResolutionType Maximum -ErrorAction Stop
                            $video=Get-VMVideo -VM $vm -ErrorAction Stop
                            $verified=([string]$video.ResolutionType -eq 'Maximum' -and [int]$video.HorizontalResolution -eq $width -and [int]$video.VerticalResolution -eq $height)
                            $status=if($verified){'APPLIED'}else{'VERIFY_FAILED'}
                            $value=@{status=$status;width=[int]$video.HorizontalResolution;height=[int]$video.VerticalResolution} | ConvertTo-Json -Compress
                        }
                        'sync-display' {
                            $vm=Target-VM $d
                            $targetW=[Math]::Clamp([int]$d.width,320,7680)
                            $targetH=[Math]::Clamp([int]$d.height,240,4320)
                            $fullscreen=[bool]$d.fullscreen
                            if($fullscreen){
                                if(('{0}x{1}' -f $targetW,$targetH) -notin @('2560x1440','3840x2160')){throw 'DISPLAY_TIER_INVALID'}
                                $video=Get-VMVideo -VM $vm -ErrorAction Stop
                                $maxW=[int]$video.HorizontalResolution
                                $maxH=[int]$video.VerticalResolution
                                if(([string]$video.ResolutionType -in @('Single','Maximum')) -and
                                    ($maxW -lt $targetW -or $maxH -lt $targetH)){
                                    $value=@{powerOffRequired=$true;maximumWidth=$maxW;maximumHeight=$maxH} | ConvertTo-Json -Compress
                                    break
                                }
                            }
                            $session=$null
                            try {
                                $session=Guest-Session $d
                                $value=[string](Invoke-Command -Session $session -ScriptBlock {
                                    param($user,$vmId,$workspaceId,$tw,$th,$fullscreen)
                                    $ErrorActionPreference='Stop'
                                    if($user -notmatch '^[a-zA-Z][a-zA-Z0-9_-]{0,19}$' -or $vmId -notmatch '^[a-fA-F0-9-]{36}$' -or $workspaceId -notmatch '^[a-fA-F0-9]{32}$'){throw 'VM_SCOPE'}
                                    $sys=Get-CimInstance Win32_ComputerSystem
                                    $idDoc=Get-Content -LiteralPath 'C:\ProgramData\ClaudeBootstrap\identity.json' -Raw | ConvertFrom-Json
                                    if($sys.Manufacturer -ne 'Microsoft Corporation' -or $sys.Model -ne 'Virtual Machine' -or $idDoc.vmId -ne $vmId -or $idDoc.workspaceId -ne $workspaceId){throw 'VM_SCOPE'}
                                    $pwshExe='C:\Users\'+$user+'\AppData\Local\ClaudeEnvironmentSetup\pwsh\pwsh.exe'
                                    if(-not [IO.File]::Exists($pwshExe)){$pwshExe=Join-Path $PSHOME 'pwsh.exe'}
                                    $runId=[guid]::NewGuid().ToString('N')
                                    $bundle='C:\ProgramData\ClaudeBootstrap\display-'+$runId
                                    $task='ClaudomeDisplay-'+$runId
                                    # Reclaim any stale display tasks/bundles from previously interrupted syncs.
                                    Get-ScheduledTask -TaskName 'ClaudomeDisplay-*' -ErrorAction SilentlyContinue | ForEach-Object {
                                        if($_.State -ne 'Running'){Unregister-ScheduledTask -TaskName $_.TaskName -Confirm:$false -ErrorAction SilentlyContinue}
                                    }
                                    Get-ChildItem -LiteralPath 'C:\ProgramData\ClaudeBootstrap' -Directory -Filter 'display-*' -ErrorAction SilentlyContinue | ForEach-Object {
                                        if($_.LastWriteTimeUtc -lt [datetime]::UtcNow.AddMinutes(-2)){Remove-Item -LiteralPath $_.FullName -Recurse -Force -ErrorAction SilentlyContinue}
                                    }
                                    New-Item -ItemType Directory -Path $bundle -Force | Out-Null
                                    $acl=[Security.AccessControl.DirectorySecurity]::new();$acl.SetAccessRuleProtection($true,$false)
                                    foreach($sid in @('S-1-5-18','S-1-5-32-544')){$acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]::new($sid),'FullControl','ContainerInherit,ObjectInherit','None','Allow'))}
                                    Set-Acl -LiteralPath $bundle -AclObject $acl
                                    $scriptFile=Join-Path $bundle 'sync.ps1'
                                    $resultFile=Join-Path $bundle 'result.json'
                                    $inFile=Join-Path $bundle 'req.json'
                                    @{width=$tw;height=$th;fullscreen=$fullscreen} | ConvertTo-Json -Compress | Set-Content -LiteralPath $inFile -Encoding utf8NoBOM
                                    @'
$ErrorActionPreference='Stop'
$req=Get-Content -LiteralPath (Join-Path $PSScriptRoot 'req.json') -Raw | ConvertFrom-Json
$cs = "using System; using System.Runtime.InteropServices; namespace Claudome { public static class GuestDisplaySync { [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] public struct DEVMODE { [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName; public ushort dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra; public uint dmFields; public int dmPositionX, dmPositionY; public uint dmDisplayOrientation, dmDisplayFixedOutput; public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName; public ushort dmLogPixels; public uint dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency; public uint dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight; } [DllImport(""user32.dll"", CharSet = CharSet.Unicode)] public static extern bool EnumDisplaySettingsW(IntPtr lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode); [DllImport(""user32.dll"", CharSet = CharSet.Unicode)] public static extern int ChangeDisplaySettingsExW(IntPtr lpszDeviceName, ref DEVMODE lpDevMode, IntPtr hwnd, uint dwflags, IntPtr lParam); } }"
$resultPath=Join-Path $PSScriptRoot 'result.json'
try {
    if (-not ('Claudome.GuestDisplaySync' -as [type])) { Add-Type -TypeDefinition $cs }
    $dm=[Claudome.GuestDisplaySync+DEVMODE]::new()
    $dm.dmSize=[uint16][Runtime.InteropServices.Marshal]::SizeOf([type][Claudome.GuestDisplaySync+DEVMODE])
    $before=''
    if([Claudome.GuestDisplaySync]::EnumDisplaySettingsW([IntPtr]::Zero,-1,[ref]$dm)){$before="$($dm.dmPelsWidth)x$($dm.dmPelsHeight)"}
    $modes=[Collections.Generic.List[object]]::new()
    $seen=[Collections.Generic.HashSet[string]]::new()
    for($i=0;$i -lt 512;$i++){
        $iter=[Claudome.GuestDisplaySync+DEVMODE]::new();$iter.dmSize=$dm.dmSize
        if(-not [Claudome.GuestDisplaySync]::EnumDisplaySettingsW([IntPtr]::Zero,$i,[ref]$iter)){break}
        if($iter.dmBitsPerPel -ne 32 -or $iter.dmPelsWidth -lt 800){continue}
        $k="$($iter.dmPelsWidth)x$($iter.dmPelsHeight)"
        if($seen.Add($k)){$modes.Add([pscustomobject]@{width=[int]$iter.dmPelsWidth;height=[int]$iter.dmPelsHeight})}
    }
    $best=$null;$bestScore=-1.0
    foreach($m in $modes){
        foreach($z in @(1.0,0.75,0.5,0.25)){
            $sw=[double]$m.width*$z;$sh=[double]$m.height*$z
            if($sw -le [double]$req.width -and $sh -le [double]$req.height){
                $fill=($sw*$sh)/([double]$req.width*[double]$req.height)
                $wide=if($m.width/[double]$m.height -ge 1.5){0.12}else{0.0}
                $score=$fill+$wide+($z*0.04)
                if($score -gt $bestScore){$bestScore=$score;$best=[pscustomobject]@{width=$m.width;height=$m.height;zoom=$z}}
            }
        }
    }
    if($req.fullscreen){
        $wide=@($modes | Where-Object {[Math]::Abs(($_.width/[double]$_.height)-(16.0/9.0)) -le 0.03 -and $_.width -le 3840 -and $_.height -le 2160})
        $matching=$wide | Where-Object {$_.width -ge $req.width -and $_.height -ge $req.height} | Sort-Object width,height | Select-Object -First 1
        if(-not $matching){$matching=$wide | Sort-Object width,height -Descending | Select-Object -First 1}
        $best=if($matching){[pscustomobject]@{width=$matching.width;height=$matching.height;zoom=1.0}}else{$null}
    }
    $applied='';$selectedZoom=if($best){[double]$best.zoom}else{0.5}
    if($best -and $before -ne "$($best.width)x$($best.height)"){
        for($i=0;$i -lt 512;$i++){
            $cand=[Claudome.GuestDisplaySync+DEVMODE]::new();$cand.dmSize=$dm.dmSize
            if(-not [Claudome.GuestDisplaySync]::EnumDisplaySettingsW([IntPtr]::Zero,$i,[ref]$cand)){break}
            if($cand.dmBitsPerPel -eq 32 -and $cand.dmPelsWidth -eq $best.width -and $cand.dmPelsHeight -eq $best.height){
                $cand.dmFields=0x180000
                if([Claudome.GuestDisplaySync]::ChangeDisplaySettingsExW([IntPtr]::Zero,[ref]$cand,[IntPtr]::Zero,2,[IntPtr]::Zero) -eq 0){
                    if([Claudome.GuestDisplaySync]::ChangeDisplaySettingsExW([IntPtr]::Zero,[ref]$cand,[IntPtr]::Zero,1,[IntPtr]::Zero) -eq 0){$applied="$($best.width)x$($best.height)"}
                }
                break
            }
        }
    }
    $after=$before;$adm=[Claudome.GuestDisplaySync+DEVMODE]::new();$adm.dmSize=$dm.dmSize
    if([Claudome.GuestDisplaySync]::EnumDisplaySettingsW([IntPtr]::Zero,-1,[ref]$adm)){$after="$($adm.dmPelsWidth)x$($adm.dmPelsHeight)"}
    $report=@{before=$before;after=$after;applied=$applied;selectedZoom=$selectedZoom;modes=@($modes | ForEach-Object {"$($_.width)x$($_.height)"})}
} catch {
    $report=@{workerError='display-helper-failed'}
}
$json=$report | ConvertTo-Json -Compress
[IO.File]::WriteAllText($resultPath+'.new',$json,[Text.UTF8Encoding]::new($false))
[IO.File]::Move($resultPath+'.new',$resultPath,$true)
'@ | Set-Content -LiteralPath $scriptFile -Encoding utf8NoBOM
                                    $registered=$false
                                    try {
                                        $action=New-ScheduledTaskAction -Execute $pwshExe -Argument ('-NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -File "'+$scriptFile+'"') -WorkingDirectory $bundle
                                        $principal=New-ScheduledTaskPrincipal -UserId ($env:COMPUTERNAME+'\'+$user) -LogonType Interactive -RunLevel Highest
                                        $settings=New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::FromSeconds(15)) -MultipleInstances IgnoreNew -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
                                        Register-ScheduledTask -TaskName $task -Action $action -Principal $principal -Settings $settings -Force | Out-Null;$registered=$true
                                        Start-ScheduledTask -TaskName $task
                                        $deadline=[datetime]::UtcNow.AddSeconds(12)
                                        while([datetime]::UtcNow -lt $deadline){
                                            if([IO.File]::Exists($resultFile)){return [IO.File]::ReadAllText($resultFile)}
                                            Start-Sleep -Milliseconds 200
                                        }
                                        $taskInfo=Get-ScheduledTaskInfo -TaskName $task -ErrorAction SilentlyContinue
                                        return (@{workerError='no-result';taskResult=$taskInfo.LastTaskResult} | ConvertTo-Json -Compress)
                                    } finally {
                                        if($registered){
                                            Stop-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue
                                            Unregister-ScheduledTask -TaskName $task -Confirm:$false -ErrorAction SilentlyContinue
                                        }
                                        Remove-Item -LiteralPath $bundle -Recurse -Force -ErrorAction SilentlyContinue
                                    }
                                } -ArgumentList ([string]$o.UserName),([string]$vm.Id),([string]$o.WorkspaceId),$targetW,$targetH,$fullscreen)
                            } finally { if($session){Remove-PSSession $session} }
                        }
                        'windows' {Install-WindowsDisk $d;$value='started'}
                        'shutdown' {
                            $vm=Target-VM $d
                            if($vm.State -eq 'Off'){$value='off';break}
                            if($vm.State -ne 'Running'){throw 'GUEST_SHUTDOWN_PENDING'}
                            $job=Stop-VM -VM $vm -AsJob -Confirm:$false
                            try{
                                $completed=Wait-Job -Job $job -Timeout 75
                                if(!$completed -or $job.State -ne 'Completed'){throw 'GUEST_SHUTDOWN_PENDING'}
                                Receive-Job -Job $job -ErrorAction Stop | Out-Null
                            }finally{
                                if($job.State -in @('Running','NotStarted','Blocked')){Stop-Job -Job $job -ErrorAction SilentlyContinue}
                                Remove-Job -Job $job -ErrorAction SilentlyContinue
                            }
                            if((Target-VM $d).State -ne 'Off'){throw 'GUEST_SHUTDOWN_PENDING'}
                            $value='off'
                        }
                        'running' {$value=[string]((Target-VM $d).State -eq 'Running')}
                        'open' {$vm=Target-VM $d;if($vm.State -eq 'Paused'){Resume-VM -VM $vm | Out-Null}elseif($vm.State -in @('Off','Saved')){Start-VM -VM $vm | Out-Null};if((Get-VM -Id $vm.Id).State -ne 'Running'){throw 'HYPERV_NOT_READY'};$value='opened'}
                        'cleanup-recovery' {
                            $vm=Target-VM $d;$session=$null
                            try {
                                $session=Guest-Session $d
                                $valid=Invoke-Command -Session $session -ScriptBlock {param($vmId,$workspaceId)
                                    $identity=Get-Content -LiteralPath 'C:\ProgramData\ClaudeBootstrap\identity.json' -Raw | ConvertFrom-Json
                                    $identity.vmId -eq $vmId -and $identity.workspaceId -eq $workspaceId -and (Get-ItemProperty 'HKLM:\SYSTEM\Setup').SystemSetupInProgress -eq 0
                                } -ArgumentList ([string]$vm.Id),([string]$o.WorkspaceId)
                                if(-not $valid){throw 'VM_SCOPE'}
                                $value=Clear-FailedWindowsDisks $vm | ConvertTo-Json -Compress
                            }finally{if($session){Remove-PSSession $session}}
                        }
                        'cleanup' {$null=Target-VM $d;$value='clean'}
                        'ready' { $value = Get-HyperVGuestStatus $d }
                        'sync-validation-bundle' {
                            $vm = Target-VM $d
                            $session = $null
                            $script:copyStage = 'session'
                            $script:hypervSubstage = 'guest-session'
                            try {
                                $session = Guest-Session $d
                                $script:copyStage = 'transfer'
                                $script:hypervSubstage = 'sync-bundle'
                                $value = [string](Invoke-Command -Session $session -ScriptBlock {
                                    param($user, $vmId, $workspaceId, $scripts, $inputBase64, $inputSha)
                                    $ErrorActionPreference = 'Stop'
                                    $identity = Get-Content -LiteralPath 'C:\ProgramData\ClaudeBootstrap\identity.json' -Raw | ConvertFrom-Json
                                    if ($identity.vmId -ne $vmId -or $identity.workspaceId -ne $workspaceId) { throw 'VM_SCOPE' }
                                    $root = [IO.Path]::GetFullPath("C:\Users\$user\AppData\Local\ClaudeEnvironmentSetup")
                                    if (!(Test-Path -LiteralPath $root -PathType Container)) { throw 'GUEST_COPY_DIRECTORY' }
                                    for ($part = $root; $part; $part = [IO.Path]::GetDirectoryName($part)) {
                                        if ((Get-Item -LiteralPath $part -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'VM_SCOPE' }
                                    }
                                    $allowed = @('Validate.ps1','Integrations.ps1','BrowserAudit.ps1','NetworkAudit.ps1')
                                    $cached = 0; $written = 0
                                    foreach ($item in $scripts) {
                                        $leaf = [string]$item.name
                                        if ($leaf -notin $allowed) { throw 'VM_SCOPE' }
                                        $expectedHash = ([string]$item.sha256).ToLowerInvariant()
                                        if ($expectedHash -notmatch '^[a-f0-9]{64}$') { throw 'GUEST_COPY_INVALID' }
                                        $dest = Join-Path $root $leaf
                                        if (Test-Path -LiteralPath $dest -PathType Leaf) {
                                            if ((Get-Item -LiteralPath $dest -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'VM_SCOPE' }
                                            if ((Get-FileHash -LiteralPath $dest -Algorithm SHA256).Hash.ToLowerInvariant() -eq $expectedHash) {
                                                $cached++
                                                continue
                                            }
                                        }
                                        $bytes = [Convert]::FromBase64String([string]$item.contentBase64)
                                        $tmp = $dest + '.tmp.' + [guid]::NewGuid().ToString('N')
                                        [IO.File]::WriteAllBytes($tmp, $bytes)
                                        if ((Get-FileHash -LiteralPath $tmp -Algorithm SHA256).Hash.ToLowerInvariant() -ne $expectedHash) {
                                            Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue
                                            throw 'GUEST_COPY_HASH'
                                        }
                                        [IO.File]::Move($tmp, $dest, $true)
                                        $written++
                                    }
                                    # Always rebuild and verify validation-input.json on every run (never cached).
                                    $expectedInputSha = ([string]$inputSha).ToLowerInvariant()
                                    if ($expectedInputSha -notmatch '^[a-f0-9]{64}$') { throw 'GUEST_COPY_INVALID' }
                                    $inputDest = Join-Path $root 'validation-input.json'
                                    if ((Test-Path -LiteralPath $inputDest) -and ((Get-Item -LiteralPath $inputDest -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'VM_SCOPE' }
                                    $inputBytes = [Convert]::FromBase64String([string]$inputBase64)
                                    $inputTmp = $inputDest + '.tmp.' + [guid]::NewGuid().ToString('N')
                                    [IO.File]::WriteAllBytes($inputTmp, $inputBytes)
                                    if ((Get-FileHash -LiteralPath $inputTmp -Algorithm SHA256).Hash.ToLowerInvariant() -ne $expectedInputSha) {
                                        Remove-Item -LiteralPath $inputTmp -Force -ErrorAction SilentlyContinue
                                        throw 'GUEST_COPY_HASH'
                                    }
                                    [IO.File]::Move($inputTmp, $inputDest, $true)
                                    "cached=$cached;written=$written;input=rebuilt"
                                } -ArgumentList ([string]$o.UserName), ([string]$vm.Id), ([string]$o.WorkspaceId), $d.scripts, ([string]$d.inputBase64), ([string]$d.inputSha256))
                            } finally { if ($session) { Remove-PSSession $session } }
                        }
                        'repair-guest-session' {
                            $vm = Target-VM $d
                            Assert-NoNetworkAdapter $vm
                            try { $session = Guest-Session $d -Default }
                            catch { $value = Get-GuestSessionFailure $_; break }
                            try {
                                $value = Read-GuestBootstrap $session ([string]$vm.Id) ([string]$o.WorkspaceId) $false
                                if ($value -ne 'EndpointUnavailable' -and $value -notlike 'Failed*') { break }
                                $value = [string](Invoke-Command -Session $session -ScriptBlock {
                                    param($bootstrap)
                                    $pwsh = 'C:\ProgramData\ClaudeBootstrap\pwsh\pwsh.exe'
                                    if (!(Test-Path -LiteralPath $pwsh -PathType Leaf)) { return 'BootstrapMissing' }
                                    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($bootstrap))
                                    & $pwsh -NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand $encoded *> $null
                                    if ($LASTEXITCODE -eq 0) { return 'EndpointUnavailable' }
                                    if ($LASTEXITCODE -eq 2) { return 'Initializing' }
                                    return 'RepairFailed'
                                } -ArgumentList ([string]$d.bootstrap))
                                if ($value -eq 'RepairFailed') {
                                    $status = Read-GuestBootstrap $session ([string]$vm.Id) ([string]$o.WorkspaceId) $false
                                    if ($status -like 'Failed*') { $value = $status }
                                }
                            } finally { Remove-PSSession $session }
                        }
                        {$_ -in @('guest','copy-to','copy-from','file-exists')} {
                            $session=$null
                            $script:copyStage = 'session'
                            $script:hypervSubstage = 'guest-session'
                            try {
                                if ($_ -eq 'copy-to' -and $d.sha256) {
                                    $script:copyStage = 'source'
                                    $source = Assert-LocalPath ([string]$d.source) $o.Root
                                    if (!(Test-Path -LiteralPath $source -PathType Leaf)) { throw 'GUEST_COPY_SOURCE' }
                                    Send-VerifiedGuestResource $d $source
                                    $value = 'copied'
                                    break
                                }
                                $session=Guest-Session $d
                                if($_ -eq 'file-exists'){
                                    $script:hypervSubstage = 'guest-file-exists'
                                    $value=[string](Invoke-Command -Session $session -ScriptBlock {
                                        param($path)
                                        Test-Path -LiteralPath $path -PathType Leaf
                                    } -ArgumentList ([string]$d.file))
                                }
                                elseif($_ -eq 'guest') {
                                    $script:copyStage = 'execute'
                                    $script:hypervSubstage = 'guest-exec'
                                    $result=Invoke-Command -Session $session -ScriptBlock {
                                        param($exe,$arguments,$interactiveScript,$user,$vmId,$workspaceId,$seconds)
                                        if($interactiveScript){& ([scriptblock]::Create($interactiveScript)) -Executable $exe -Arguments $arguments -UserName $user -VmId $vmId -WorkspaceId $workspaceId -TimeoutSeconds $seconds;return 'completed'}
                                        $output=& $exe @arguments 2>$null;if($LASTEXITCODE -ne 0){throw 'GUEST_COMMAND_FAILED'};return ($output | Out-String)
                                    } -ArgumentList ([string]$d.executable),@($d.arguments),([string]$d.interactiveScript),([string]$o.UserName),([string]$d.vmId),([string]$o.WorkspaceId),([int]$d.seconds)
                                    $value=[string]$result
                                }elseif($_ -eq 'copy-to') {
                                    $script:copyStage = 'source'
                                    $source=Assert-LocalPath ([string]$d.source) $o.Root
                                    if (!(Test-Path -LiteralPath $source -PathType Leaf)) { throw 'GUEST_COPY_SOURCE' }
                                    $script:copyStage = 'transfer'
                                    Copy-Item -LiteralPath $source -Destination ([string]$d.destination) -ToSession $session -Force
                                    $value='copied'
                                }else {
                                    $script:copyStage = 'destination'
                                    $dest=Assert-LocalPath ([string]$d.destination) $o.Root
                                    $script:copyStage = 'transfer'
                                    Copy-Item -LiteralPath ([string]$d.source) -Destination $dest -FromSession $session -Force
                                    $value='copied'
                                }
                            }finally{if($session){Remove-PSSession $session}}
                        }
                        default {throw 'UNSUPPORTED_OPERATION'}
                    }
                }
            }
            $response=@{ok=$true;value=[string]$value;code='OK'}
        }catch {
            $response = Format-HyperVErrorResponse $request $_
        }
        if($null -ne $request -and $null -ne $request.id -and [string]$request.id -ne ''){$response['id']=[string]$request.id}
        $writer.WriteLine(($response | ConvertTo-Json -Compress -Depth 4))
        $request=$null;$d=$null
    }
}finally{$script:recoveryStop.Value=$true;if($script:recoveryPs){try{$script:recoveryPs.Stop();$script:recoveryPs.Dispose()}catch{}};Stop-SupervisedChildren;if($writer){$writer.Dispose()};if($reader){$reader.Dispose()};if($pipe){$pipe.Dispose()}}
