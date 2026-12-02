param([string]$OutputDirectory = 'installer\artifacts\tests')
$ErrorActionPreference = 'Stop'
$worker = Join-Path $PSScriptRoot '..\ClaudeSetup\Guest\HyperVWorker.ps1'
$tokens = $null; $errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($worker, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw "HyperVWorker.ps1 parse errors: $($errors | Out-String)" }
$fnNames = @(
    'Assert-LocalPath', 'Target-VM', 'Get-TaskGpuEvaluation', 'Get-TaskGpuDevice',
    'Get-TaskGpuMarkerPath', 'Read-TaskGpuMarker', 'Get-TaskGpuStatus', 'Set-TaskGpuPartition',
    'Read-TaskHyperVMemoryLayout', 'Get-TaskHyperVResources', 'Set-TaskHyperVResources', 'Format-HyperVErrorResponse'
)
foreach ($fn in $ast.FindAll({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -in $fnNames }, $true)) {
    . ([scriptblock]::Create($fn.Extent.Text))
}

$rows = [Collections.Generic.List[object]]::new()
function Assert([bool]$Condition, [string]$Message = 'assertion failed') { if (-not $Condition) { throw $Message } }
function Reject([string]$Code, [scriptblock]$Body) {
    try { & $Body; throw "expected $Code" }
    catch { if ($_.Exception.Message -ne $Code) { throw "expected $Code, got $($_.Exception.Message)" } }
}

$script:tempRoot = Join-Path ([IO.Path]::GetTempPath()) ('claudome-gpu-res-' + [guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($script:tempRoot)

try {
    function Setup-Fixture {
        $script:caseRoot = Join-Path $script:tempRoot ([guid]::NewGuid().ToString('N'))
        $script:vmDir = Join-Path $script:caseRoot 'machines\FixtureVM\FixtureVM'
        $null = [IO.Directory]::CreateDirectory($script:vmDir)
        $script:vmId = [guid]::NewGuid()
        $script:o = [pscustomobject]@{
            Root = $script:caseRoot
            VmName = 'FixtureVM'
            WorkspaceId = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'
            UserName = 'claude'
        }
        $script:vm = [pscustomobject]@{
            Id = $script:vmId
            Name = 'FixtureVM'
            Path = $script:vmDir
            State = 'Running'
            Generation = 2
            Notes = 'Claudome WorkspaceId=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'
            LowMemoryMappedIoSpace = 128MB
            HighMemoryMappedIoSpace = 512MB
            GuestControlledCacheTypes = $false
        }
        $script:d = [pscustomobject]@{ vmId = $script:vmId.ToString('D'); password = 'secret' }
        $script:nics = @()
        $script:adapters = @()
        $script:partitions = @()
        $script:displayDrivers = @()
        $script:pnpServiceById = @{}
        $script:pnpThrowIds = @{}
        $script:sysDriverPath = ''
        $script:guestProblemCode = $null
        $script:hasGpuCommands = $true

        # Resource state
        $script:cpuCount = 4
        $script:startupBytes = 8192MB
        $script:dynEnabled = $false
        $script:minBytes = 4096MB
        $script:maxBytes = 16384MB
        $script:setCpuCalls = 0
        $script:setMemCalls = 0
        $script:boundaryTouchCalls = 0
        $script:failSetMemOnce = $false
        $script:failRollback = $false
        $script:readbackWrongMem = $false
        $script:clearWrongMemOnSecondSet = $false
    }

    # Mock cmdlets
    function Get-VM { param($Id, $Name) if ($Id -and [string]$Id -ne [string]$script:vm.Id) { return $null }; return $script:vm }
    function Get-VMNetworkAdapter { param($VM) return @($script:nics) }
    function Get-VMGpuPartitionAdapter { param($VM) return @($script:adapters) }
    function Get-VMHostPartitionableGpu { return @($script:partitions) }
    function Get-Command {
        param([string]$Name, $ErrorAction)
        if ($Name -in @('Get-VMHostPartitionableGpu', 'Get-VMGpuPartitionAdapter')) {
            if ($script:hasGpuCommands) { return [pscustomobject]@{ Name = $Name } }
            return $null
        }
        Microsoft.PowerShell.Core\Get-Command -Name $Name -ErrorAction $ErrorAction
    }
    function Get-CimInstance {
        param([string]$ClassName, [string]$Filter, $ErrorAction)
        if ($ClassName -eq 'Win32_PnPSignedDriver') { return @($script:displayDrivers) }
        if ($ClassName -eq 'Win32_SystemDriver') { return [pscustomobject]@{ Name = 'nvlddmkm'; PathName = $script:sysDriverPath } }
        return @()
    }
    function Get-PnpDeviceProperty {
        param([string]$InstanceId, [string]$KeyName, $ErrorAction)
        if ($script:pnpThrowIds.ContainsKey($InstanceId)) { throw 'PnP device query error' }
        return [pscustomobject]@{ Data = $script:pnpServiceById[$InstanceId] }
    }
    function Read-TaskGpuDeviceProblem { param($Vm, $Data, [string]$Model) return $script:guestProblemCode }
    function Get-VMProcessor {
        param($VM, $ErrorAction)
        return [pscustomobject]@{ Count = $script:cpuCount }
    }
    function Get-VMMemory {
        param($VM, $ErrorAction)
        # Match real Hyper-V VMMemory property names: Startup / Minimum / Maximum (NOT StartupBytes!).
        $bytes = if ($script:readbackWrongMem -and $script:setMemCalls -eq 1) { 12288MB } else { $script:startupBytes }
        return [pscustomobject]@{
            Startup = $bytes
            DynamicMemoryEnabled = $script:dynEnabled
            Minimum = $script:minBytes
            Maximum = $script:maxBytes
        }
    }
    function Set-VMProcessor {
        param($VM, [int]$Count, $ErrorAction)
        $script:setCpuCalls++
        if ($script:failRollback -and $script:setCpuCalls -ge 2) { throw 'rollback cpu failed' }
        $script:cpuCount = $Count
    }
    function Set-VMMemory {
        param($VM, [long]$StartupBytes, $ErrorAction)
        $script:setMemCalls++
        if ($script:failSetMemOnce) { $script:failSetMemOnce = $false; throw 'set memory failed' }
        if ($script:failRollback -and $script:setMemCalls -ge 2) { throw 'rollback mem failed' }
        if ($script:clearWrongMemOnSecondSet -and $script:setMemCalls -ge 2) { $script:readbackWrongMem = $false }
        $script:startupBytes = $StartupBytes
    }
    function Set-VMFirmware { $script:boundaryTouchCalls++; throw 'should not touch firmware' }
    function Enable-VMTPM { $script:boundaryTouchCalls++; throw 'should not touch vtpm' }
    function Remove-VMNetworkAdapter { $script:boundaryTouchCalls++; throw 'should not touch nic' }

    function Check([string]$Name, [scriptblock]$Body) {
        Setup-Fixture
        try { & $Body; $rows.Add([ordered]@{ name = $Name; passed = $true }) }
        catch { $rows.Add([ordered]@{ name = $Name; passed = $false; error = $_.Exception.Message }) }
    }

    # Create a real fake nvlddmkm.sys under a fake DriverStore-like path by overriding Test-Path? No — Assert-LocalPath checks $env:SystemRoot\System32\DriverStore\FileRepository!
    # So find any real nv*.inf_amd64_* folder if present, or mock Assert-LocalPath + Test-Path only when validating DriverStore path!
    # Even better: keep real Assert-LocalPath active for outside-DriverStore rejection, and for positive DriverStore tests pass a controlled path via a tiny wrapper only on the positive path?
    # Wait: let's test the REAL Assert-LocalPath for the outside-DriverStore test (it genuinely throws VM_SCOPE because C:\Temp\nvlddmkm.sys is outside DriverStore\FileRepository!),
    # and for positive valid-NVIDIA tests let's check if a real nv*.inf_amd64_*\nvlddmkm.sys exists or temporarily bind Test-Path for our synthetic DriverStore path.
    $driverStoreRoot = Join-Path $env:SystemRoot 'System32\DriverStore\FileRepository'
    $syntheticValidSys = Join-Path $driverStoreRoot 'nv_dispi.inf_amd64_0123456789abcdef\nvlddmkm.sys'
    function Test-Path {
        param([string]$LiteralPath, [string]$PathType = 'Any', $ErrorAction)
        if ($LiteralPath -eq $syntheticValidSys) { return $true }
        Microsoft.PowerShell.Management\Test-Path -LiteralPath $LiteralPath -PathType $PathType -ErrorAction SilentlyContinue
    }
    function Get-Item {
        param([string]$LiteralPath, [switch]$Force, [Management.Automation.ActionPreference]$ErrorAction = 'Stop')
        if ($LiteralPath -eq $syntheticValidSys) { return [pscustomobject]@{ Attributes = [IO.FileAttributes]::Archive } }
        Microsoft.PowerShell.Management\Get-Item -LiteralPath $LiteralPath -Force:$Force -ErrorAction $ErrorAction
    }

    # --- Shared GPU Tests (6 cases) ---
    Check 'gpu-zero-candidates-reports-specific-reason-and-blocks-enable' {
        $script:displayDrivers = @([pscustomobject]@{ DeviceID = 'PCI\VEN_8086&DEV_9A49'; DeviceName = 'Intel Iris Xe'; IsSigned = $true })
        $script:partitions = @()
        $status = (Get-TaskGpuStatus $script:vm $script:d) | ConvertFrom-Json
        Assert (-not $status.supported -and $status.reasonCode -eq 'GPU_NO_PARTITIONABLE' -and $status.reasonDetail -like '*可分区 0 个*' -and $status.enumeratedCount -eq 1 -and $status.eligibleCount -eq 0) '0 partitionable GPU did not report GPU_NO_PARTITIONABLE'
        Reject 'GPU_UNSUPPORTED' { Set-TaskGpuPartition $script:d $true }

        # Partitionable exists, but only non-NVIDIA display adapter
        $script:partitions = @([pscustomobject]@{ Name = '\\?\PCI#VEN_8086&DEV_9A49#0000' })
        $status2 = (Get-TaskGpuStatus $script:vm $script:d) | ConvertFrom-Json
        Assert (-not $status2.supported -and $status2.reasonCode -eq 'GPU_NO_NVIDIA' -and $status2.reasonDetail -like '*仅支持 NVIDIA*') 'non-NVIDIA host did not report GPU_NO_NVIDIA'
        Reject 'GPU_UNSUPPORTED' { Set-TaskGpuPartition $script:d $true }
    }

    Check 'gpu-two-eligible-nvidia-candidates-reports-multiple-and-blocks-enable' {
        $script:sysDriverPath = $syntheticValidSys
        $script:partitions = @(
            [pscustomobject]@{ Name = '\\?\PCI#VEN_10DE&DEV_2684#0001#{guid}' },
            [pscustomobject]@{ Name = '\\?\PCI#VEN_10DE&DEV_2782#0002#{guid}' }
        )
        $script:displayDrivers = @(
            [pscustomobject]@{ DeviceID = 'PCI\VEN_10DE&DEV_2684'; DeviceName = 'NVIDIA GeForce RTX 4090'; IsSigned = $true },
            [pscustomobject]@{ DeviceID = 'PCI\VEN_10DE&DEV_2782'; DeviceName = 'NVIDIA GeForce RTX 4070 Ti'; IsSigned = $true }
        )
        $script:pnpServiceById['PCI\VEN_10DE&DEV_2684'] = 'nvlddmkm'
        $script:pnpServiceById['PCI\VEN_10DE&DEV_2782'] = 'nvlddmkm'
        $status = (Get-TaskGpuStatus $script:vm $script:d) | ConvertFrom-Json
        Assert (-not $status.supported -and $status.eligibleCount -eq 2 -and $status.reasonCode -eq 'GPU_MULTIPLE_CANDIDATES' -and $status.reasonDetail -like '*RTX 4090*' -and $status.reasonDetail -like '*RTX 4070 Ti*') 'multiple eligible NVIDIA GPUs not reported distinctly'
        Reject 'GPU_MULTIPLE_CANDIDATES' { Set-TaskGpuPartition $script:d $true }
    }

    Check 'gpu-single-device-pnp-exception-does-not-abort-second-valid-card' {
        $script:sysDriverPath = $syntheticValidSys
        $script:partitions = @(
            [pscustomobject]@{ Name = '\\?\PCI#VEN_10DE&DEV_BAD1#0001#{guid}' },
            [pscustomobject]@{ Name = '\\?\PCI#VEN_10DE&DEV_2684#0002#{guid}' }
        )
        $script:displayDrivers = @(
            [pscustomobject]@{ DeviceID = 'PCI\VEN_10DE&DEV_BAD1'; DeviceName = 'NVIDIA Broken Device'; IsSigned = $true },
            [pscustomobject]@{ DeviceID = 'PCI\VEN_10DE&DEV_2684'; DeviceName = 'NVIDIA GeForce RTX 4090'; IsSigned = $true }
        )
        $script:pnpThrowIds['PCI\VEN_10DE&DEV_BAD1'] = $true
        $script:pnpServiceById['PCI\VEN_10DE&DEV_2684'] = 'nvlddmkm'
        $status = (Get-TaskGpuStatus $script:vm $script:d) | ConvertFrom-Json
        Assert ($status.supported -and $status.eligibleCount -eq 1 -and $status.model -eq 'NVIDIA GeForce RTX 4090') 'single-device PnP exception aborted valid second card'
        Assert (@($status.skippedDevices | Where-Object { $_.code -eq 'PNP_QUERY_FAILED' }).Count -eq 1) 'failed PnP device was not recorded in skippedDevices'
    }

    Check 'gpu-driver-path-outside-driverstore-maps-to-gpu-driver-path-never-vm-scope' {
        $script:sysDriverPath = 'C:\Temp\CustomDrivers\nvlddmkm.sys'
        $script:partitions = @([pscustomobject]@{ Name = '\\?\PCI#VEN_10DE&DEV_2684#0001#{guid}' })
        $script:displayDrivers = @([pscustomobject]@{ DeviceID = 'PCI\VEN_10DE&DEV_2684'; DeviceName = 'NVIDIA GeForce RTX 4090'; IsSigned = $true })
        $script:pnpServiceById['PCI\VEN_10DE&DEV_2684'] = 'nvlddmkm'
        $status = (Get-TaskGpuStatus $script:vm $script:d) | ConvertFrom-Json
        Assert (-not $status.supported -and $status.reasonCode -eq 'GPU_DRIVER_PATH' -and $status.reasonDetail -like '*DriverStore*') 'outside-DriverStore path did not map to GPU_DRIVER_PATH in status'
        # Enable must throw GPU_DRIVER_PATH, NEVER VM_SCOPE!
        Reject 'GPU_DRIVER_PATH' { Set-TaskGpuPartition $script:d $true }
    }

    Check 'gpu-and-resource-error-codes-pass-worker-error-allowlist' {
        $req = [pscustomobject]@{ operation = 'gpu-enable' }
        foreach ($code in @('GPU_DRIVER_PERMISSIONS', 'GPU_MULTIPLE_CANDIDATES', 'GPU_DRIVER_PATH', 'EXPAND_BACKUP_CLEANUP_BLOCKED', 'EXPAND_BACKUP_CLEANUP_REFERENCED', 'EXPAND_BACKUP_CLEANUP_MISMATCH', 'RESOURCES_VM_NOT_OFF', 'RESOURCES_INVALID_RANGE', 'RESOURCES_DYNAMIC_RANGE', 'RESOURCES_ROLLBACK_FAILED')) {
            $err = [Management.Automation.ErrorRecord]::new([Exception]::new($code), $code, [Management.Automation.ErrorCategory]::InvalidOperation, $null)
            $resp = Format-HyperVErrorResponse $req $err
            Assert ($resp.code -eq $code -and $resp.code -ne 'HYPERV_STEP_FAILED') ("allowlist rewrote $code to $($resp.code)")
        }
    }

    Check 'gpu-guest-code-43-stays-distinct-from-host-no-candidate' {
        $markerPath = Join-Path $script:vmDir '.claudome-gpu.json'
        @{ schema = 1; vmId = [string]$script:vm.Id; workspaceId = $script:o.WorkspaceId; model = 'NVIDIA GeForce RTX 4090'; low = 128MB; high = 512MB; cache = $false; adapterId = 'adapter-1' } | ConvertTo-Json | Set-Content -LiteralPath $markerPath
        $script:adapters = @([pscustomobject]@{ Id = 'adapter-1'; InstancePath = '\\?\PCI#VEN_10DE&DEV_2684#0001#{guid}' })
        $script:guestProblemCode = 43
        $status = (Get-TaskGpuStatus $script:vm $script:d) | ConvertFrom-Json
        Assert ($status.mode -eq 'enabled' -and $status.problemCode -eq 43 -and $status.model -eq 'NVIDIA GeForce RTX 4090' -and $status.reasonCode -eq '') 'guest Code 43 was conflated with host screening failure'
    }

    # --- Hyper-V Powered-Off CPU & Memory Adjustment Tests (6 cases) ---
    Check 'resources-inspect-reads-actual-hyperv-cpu-memory-and-dynamic-bounds' {
        $script:vm.State = 'Off'; $script:cpuCount = 4; $script:startupBytes = 8192MB; $script:dynEnabled = $true; $script:minBytes = 4096MB; $script:maxBytes = 16384MB
        $res = Get-TaskHyperVResources $script:d
        Assert ($res.vmId -eq [string]$script:vm.Id -and $res.state -eq 'Off' -and $res.cpuCount -eq 4 -and $res.memoryMb -eq 8192 -and $res.dynamicMemoryEnabled -and $res.minimumMemoryMb -eq 4096 -and $res.maximumMemoryMb -eq 16384 -and $res.minCpu -eq 2 -and $res.minMemoryMb -eq 4096 -and $res.maxMemoryMb -eq 32768) 'inspect returned mismatched Hyper-V resources'
        # Missing/zero Startup property must reject with RESOURCES_READBACK_MISMATCH (never silently return 0 MB!).
        $script:startupBytes = 0L
        Reject 'RESOURCES_READBACK_MISMATCH' { Get-TaskHyperVResources $script:d }
    }

    Check 'resources-non-off-blocks-write-for-running-and-saved' {
        foreach ($st in @('Running', 'Saved', 'Paused')) {
            $script:vm.State = $st
            Reject 'RESOURCES_VM_NOT_OFF' { Set-TaskHyperVResources ([pscustomobject]@{ vmId = $script:d.vmId; cpuCount = 2; memoryMb = 4096 }) }
        }
        Assert ($script:setCpuCalls -eq 0 -and $script:setMemCalls -eq 0) 'non-Off state attempted resource write'
    }

    Check 'resources-off-applies-and-reads-back-without-touching-boundary' {
        $script:vm.State = 'Off'; $script:cpuCount = 2; $script:startupBytes = 4096MB; $script:dynEnabled = $false
        $targetCpu = [Math]::Min(4, [Math]::Max(2, [int][Environment]::ProcessorCount))
        $out = Set-TaskHyperVResources ([pscustomobject]@{ vmId = $script:d.vmId; cpuCount = $targetCpu; memoryMb = 8192 })
        Assert ($out.applied -and -not $out.rolledBack -and $out.cpuCount -eq $targetCpu -and $out.memoryMb -eq 8192 -and $out.previousCpuCount -eq 2 -and $out.previousMemoryMb -eq 4096 -and -not $out.dynamicMemoryEnabled) 'Off resource apply failed'
        Assert ($script:boundaryTouchCalls -eq 0) 'resource apply touched NIC/firmware/TPM'
        # Bounds checks
        Reject 'RESOURCES_INVALID_RANGE' { Set-TaskHyperVResources ([pscustomobject]@{ vmId = $script:d.vmId; cpuCount = 1; memoryMb = 8192 }) }
        Reject 'RESOURCES_INVALID_RANGE' { Set-TaskHyperVResources ([pscustomobject]@{ vmId = $script:d.vmId; cpuCount = ([Environment]::ProcessorCount + 1); memoryMb = 8192 }) }
        Reject 'RESOURCES_INVALID_RANGE' { Set-TaskHyperVResources ([pscustomobject]@{ vmId = $script:d.vmId; cpuCount = 2; memoryMb = 2048 }) }
        Reject 'RESOURCES_INVALID_RANGE' { Set-TaskHyperVResources ([pscustomobject]@{ vmId = $script:d.vmId; cpuCount = 2; memoryMb = 65536 }) }
        # Dynamic memory bounds preserved
        $script:dynEnabled = $true; $script:minBytes = 4096MB; $script:maxBytes = 12288MB
        Reject 'RESOURCES_DYNAMIC_RANGE' { Set-TaskHyperVResources ([pscustomobject]@{ vmId = $script:d.vmId; cpuCount = 2; memoryMb = 16384 }) }
    }

    Check 'resources-midway-memory-failure-rolls-back-cpu-and-confirms' {
        $script:vm.State = 'Off'; $script:cpuCount = 2; $script:startupBytes = 4096MB
        $script:failSetMemOnce = $true
        $targetCpu = [Math]::Min(4, [Math]::Max(2, [int][Environment]::ProcessorCount))
        $out = Set-TaskHyperVResources ([pscustomobject]@{ vmId = $script:d.vmId; cpuCount = $targetCpu; memoryMb = 8192 })
        Assert (-not $out.applied -and $out.rolledBack -and $out.errorCode -eq 'RESOURCES_WRITE_FAILED' -and $out.cpuCount -eq 2 -and $out.memoryMb -eq 4096 -and $script:cpuCount -eq 2 -and $script:startupBytes -eq 4096MB) 'midway failure did not roll back CPU and confirm old values'
    }

    Check 'resources-readback-mismatch-rolls-back-both-and-confirms' {
        $script:vm.State = 'Off'; $script:cpuCount = 2; $script:startupBytes = 4096MB
        $script:readbackWrongMem = $true
        $script:clearWrongMemOnSecondSet = $true
        $targetCpu = [Math]::Min(4, [Math]::Max(2, [int][Environment]::ProcessorCount))
        $out = Set-TaskHyperVResources ([pscustomobject]@{ vmId = $script:d.vmId; cpuCount = $targetCpu; memoryMb = 8192 })
        Assert (-not $out.applied -and $out.rolledBack -and $out.errorCode -eq 'RESOURCES_READBACK_MISMATCH' -and $out.cpuCount -eq 2 -and $out.memoryMb -eq 4096) 'readback mismatch did not roll back both values'
    }

    Check 'resources-rollback-failure-returns-actual-readback-values' {
        $script:vm.State = 'Off'; $script:cpuCount = 2; $script:startupBytes = 4096MB
        $script:failSetMemOnce = $true
        $script:failRollback = $true
        $targetCpu = [Math]::Min(4, [Math]::Max(2, [int][Environment]::ProcessorCount))
        $out = Set-TaskHyperVResources ([pscustomobject]@{ vmId = $script:d.vmId; cpuCount = $targetCpu; memoryMb = 8192 })
        Assert (-not $out.applied -and -not $out.rolledBack -and $out.errorCode -eq 'RESOURCES_ROLLBACK_FAILED' -and $out.cpuCount -eq $targetCpu -and $out.memoryMb -eq 4096) 'rollback failure did not return actual readback CPU/memory values'
    }
} finally {
    try { [IO.Directory]::Delete($script:tempRoot, $true) } catch {}
}

[IO.Directory]::CreateDirectory($OutputDirectory) | Out-Null
@{ passed = @($rows | Where-Object passed).Count; failed = @($rows | Where-Object { -not $_.passed }).Count; checks = $rows } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'hyperv-gpu-and-resources-tests.json') -Encoding utf8NoBOM
Write-Output ("Hyper-V GPU & resources passed={0} failed={1}" -f @($rows | Where-Object passed).Count, @($rows | Where-Object { -not $_.passed }).Count)
$rows | Where-Object { -not $_.passed } | Format-List
if (@($rows | Where-Object { -not $_.passed }).Count) { exit 1 }
