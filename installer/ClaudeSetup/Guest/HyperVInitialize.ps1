#requires -Version 7.0
$ErrorActionPreference='Stop'
if((Get-CimInstance Win32_ComputerSystem).Manufacturer -ne 'Microsoft Corporation' -or (Get-CimInstance Win32_ComputerSystem).Model -ne 'Virtual Machine'){exit 1}
if(-not(Test-Path -LiteralPath 'C:\ProgramData\ClaudeBootstrap\identity.json')){exit 1}
$root = 'C:\ProgramData\ClaudeBootstrap'
$statusPath = Join-Path $root 'initialize-status.json'
$identity = Get-Content -LiteralPath (Join-Path $root 'identity.json') -Raw | ConvertFrom-Json
if (-not $identity.vmId -or -not $identity.workspaceId) { exit 1 }
try { $initializeLock = [IO.File]::Open((Join-Path $root 'initialize.lock'), 'OpenOrCreate', 'ReadWrite', 'None') }
catch [IO.IOException] { exit 2 }

function Write-InitializeStatus([string]$State, [string]$Phase) {
    $status = @{
        vmId = $identity.vmId; workspaceId = $identity.workspaceId
        state = $State; phase = $Phase; timeUtc = [datetime]::UtcNow
    } | ConvertTo-Json -Compress
    [IO.File]::WriteAllText($statusPath + '.new', $status)
    [IO.File]::Move($statusPath + '.new', $statusPath, $true)
}

$guard = 'ClaudomeBootstrap-WinRM-Guard'
$listenerUri = 'winrm/config/listener'
$loopback = @('IP:127.0.0.1', 'IP:::1')
$created = [Collections.Generic.List[string]]::new()
try {
    $phase = 'prepare'
    Write-InitializeStatus 'running' $phase
    # Keep WinRM blocked while Enable-PSRemoting provisions the named endpoint.
    $rule = Get-NetFirewallRule -Name $guard -ErrorAction SilentlyContinue
    if ($rule) { $rule | Enable-NetFirewallRule }
    else {
        New-NetFirewallRule -Name $guard -DisplayName $guard -Direction Inbound -Action Block -Protocol TCP -LocalPort 5985,5986 | Out-Null
    }
    $parameters='HKLM:\SOFTWARE\Microsoft\Virtual Machine\Guest\Parameters'
    foreach($field in @('HostName','PhysicalHostName','PhysicalHostNameFullyQualified','VirtualMachineName')){Remove-ItemProperty -LiteralPath $parameters -Name $field -ErrorAction SilentlyContinue}
    Remove-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon' -Name DefaultPassword -ErrorAction SilentlyContinue
    @('C:\Windows\Panther\unattend.xml','C:\Windows\Panther\Unattend\unattend.xml') | ForEach-Object {if(Test-Path -LiteralPath $_){Remove-Item -LiteralPath $_ -Force}}
    Set-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon' -Name AutoAdminLogon -Value '0'
    $phase = 'remoting'
    Write-InitializeStatus 'running' $phase
    Enable-PSRemoting -Force -SkipNetworkProfileCheck *> $null
    # Avoid Windows 11's 120-second Automatic (Delayed Start) penalty on local loopback WinRM.
    Set-Service -Name WinRM -StartupType Automatic -ErrorAction SilentlyContinue
    Set-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Services\WinRM' -Name DelayedAutoStart -Value 0 -Type DWord -Force -ErrorAction SilentlyContinue
    & sc.exe config WinRM start= auto *> $null
    $phase = 'loopback'
    Write-InitializeStatus 'running' $phase
    Get-NetFirewallRule -Name 'WINRM*' -ErrorAction SilentlyContinue | Disable-NetFirewallRule
    Get-ChildItem WSMan:\localhost\Listener | Remove-Item -Recurse -Force
    # Named PowerShell Direct sessions use local WinRM inside the guest.
    foreach ($address in $loopback) {
        New-WSManInstance -ResourceURI $listenerUri -SelectorSet @{Address=$address;Transport='HTTP'} -ValueSet @{Port='5985';Enabled='true';URLPrefix='wsman'} | Out-Null
        $created.Add($address)
    }
    $listeners = @(Get-WSManInstance -ResourceURI $listenerUri -Enumerate)
    $invalid = @($listeners | Where-Object {
        $_.Address -notin $loopback -or $_.Transport -ne 'HTTP' -or $_.Enabled -ne 'true' -or
        @($_.ListeningOn | Where-Object { $_ -and $_ -notin '127.0.0.1','::1' }).Count -gt 0
    })
    $addresses = @($listeners | ForEach-Object { [string]$_.Address })
    if ($listeners.Count -ne $loopback.Count -or $invalid.Count -or
        $addresses -notcontains $loopback[0] -or $addresses -notcontains $loopback[1]) { throw 'GUEST_WINRM_SCOPE' }
    $phase = 'endpoint'
    Write-InitializeStatus 'running' $phase
    $endpoint = Get-PSSessionConfiguration -Name 'PowerShell.7' -ErrorAction SilentlyContinue
    if (!$endpoint -or [string]$endpoint.Enabled -eq 'False') { throw 'GUEST_PWSH_ENDPOINT' }
    $null = Test-WSMan -ComputerName localhost
    Remove-NetFirewallRule -Name $guard
    Write-InitializeStatus 'ready' $phase
} catch {
    try { Write-InitializeStatus 'failed' $phase } catch { }
    foreach ($address in $created) {
        Remove-WSManInstance -ResourceURI $listenerUri -SelectorSet @{Address=$address;Transport='HTTP'} -ErrorAction SilentlyContinue
    }
    Get-NetFirewallRule -Name 'WINRM*' -ErrorAction SilentlyContinue | Disable-NetFirewallRule -ErrorAction SilentlyContinue
    Get-ChildItem WSMan:\localhost\Listener -ErrorAction SilentlyContinue |
        Where-Object { $_.Keys -notcontains 'Address=IP:127.0.0.1' -and $_.Keys -notcontains 'Address=IP:::1' } |
        Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    exit 1
} finally {
    $initializeLock.Dispose()
}
