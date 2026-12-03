#requires -Version 7.0
param([Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'

$scriptPath = Join-Path $PSScriptRoot '..\ClaudeSetup\Guest\SharedDriveInstall.ps1'
$scriptRaw = [IO.File]::ReadAllText($scriptPath)

function Invoke-InstallFixture([string]$CaseName, [scriptblock]$SetupAndAssert) {
    $caseDir = Join-Path $OutputDirectory ('shared-drive-install-' + $CaseName + '-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    [IO.Directory]::CreateDirectory($caseDir) | Out-Null
    $progData = Join-Path $caseDir 'ProgramData\ClaudomeSharedDrive'
    $bootstrap = Join-Path $caseDir 'ProgramData\ClaudeBootstrap'
    $usersRoot = Join-Path $caseDir 'Users'
    $vmId = [guid]::NewGuid().ToString('D')
    $workspaceId = [guid]::NewGuid().ToString('N')
    $controlled = Join-Path $progData $workspaceId
    $userDir = Join-Path $usersRoot 'FixtureUser\AppData\Local\ClaudeEnvironmentSetup\shared-drive'
    [IO.Directory]::CreateDirectory($controlled) | Out-Null
    [IO.Directory]::CreateDirectory($bootstrap) | Out-Null
    [IO.Directory]::CreateDirectory($userDir) | Out-Null

    @{ vmId = $vmId; workspaceId = $workspaceId } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $bootstrap 'identity.json') -Encoding utf8

    $exePath = Join-Path $controlled 'ClaudomeGuestDrive.exe'
    $msiPath = Join-Path $controlled 'winfsp-2.1.25156.msi'
    $grantPath = Join-Path $controlled 'grant.json'
    [IO.File]::WriteAllText($exePath, 'guest-drive-binary-fixture')
    [IO.File]::WriteAllText($msiPath, 'winfsp-msi-fixture')
    $exeSha = (Get-FileHash -LiteralPath $exePath -Algorithm SHA256).Hash.ToLowerInvariant()
    $msiSha = (Get-FileHash -LiteralPath $msiPath -Algorithm SHA256).Hash.ToLowerInvariant()
    @(
        @{ name = 'ClaudomeGuestDrive.exe'; sha256 = $exeSha },
        @{ name = 'winfsp-2.1.25156.msi'; sha256 = $msiSha }
    ) | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $controlled 'resources.json') -Encoding utf8
    @{ VmId = $vmId; WorkspaceId = $workspaceId; ServiceId = [guid]::NewGuid().ToString('D'); Key = 'AAAA'; Generation = '1' } |
        ConvertTo-Json | Set-Content -LiteralPath $grantPath -Encoding utf8

    $rewritten = $scriptRaw.
        Replace("'C:\ProgramData\ClaudeBootstrap\identity.json'", ("'" + (Join-Path $bootstrap 'identity.json').Replace("'", "''") + "'")).
        Replace("'C:\ProgramData\ClaudomeSharedDrive'", ("'" + $progData.Replace("'", "''") + "'")).
        Replace("'C:\Users\'", ("'" + $usersRoot.Replace("'", "''") + "\'"))
    $testScript = Join-Path $caseDir 'SharedDriveInstall.Fixture.ps1'
    [IO.File]::WriteAllText($testScript, $rewritten, [Text.UTF8Encoding]::new($false))

    $state = [hashtable]::Synchronized(@{
        OwnerSid = 'S-1-5-32-544'
        Protected = $true
        RuleSids = @('S-1-5-18', 'S-1-5-32-544')
        LegacyRunning = $false
        TaskRunning = $false
        RegisteredTask = $null
        Started = $false
        UserSid = 'S-1-5-21-1000-2000-3000-1001'
    })

    function New-FakeAcl($owner, $protected, $sids) {
        $rules = @($sids | ForEach-Object {
            $sidVal = $_
            $idRef = [pscustomobject]@{ SidValue = $sidVal }
            $idRef | Add-Member ScriptMethod Translate { param($t) [Security.Principal.SecurityIdentifier]::new($this.SidValue) } -Force
            [pscustomobject]@{ IdentityReference = $idRef }
        })
        $obj = [pscustomobject]@{
            OwnerSid = $owner
            AreAccessRulesProtected = $protected
            Access = $rules
        }
        $obj | Add-Member ScriptMethod GetOwner { param($t) [Security.Principal.SecurityIdentifier]::new($this.OwnerSid) } -Force
        return $obj
    }

    function Get-Acl { param($LiteralPath)
        New-FakeAcl $state.OwnerSid $state.Protected $state.RuleSids
    }
    function Set-Acl { param($LiteralPath, $AclObject) }
    function Get-LocalUser { param($Name) [pscustomobject]@{ SID = [Security.Principal.SecurityIdentifier]::new($state.UserSid) } }
    function Get-AuthenticodeSignature { param($LiteralPath)
        [pscustomobject]@{ Status = 'Valid'; SignerCertificate = [pscustomobject]@{ Subject = 'CN="NAVIMATICS LLC"' } }
    }
    function Get-ItemPropertyValue { param($LiteralPath, $Name, $ErrorAction) 'C:\Program Files (x86)\WinFsp\' }
    function Test-Path {
        param($LiteralPath, $PathType)
        if ($LiteralPath -like '*winfsp-x64.dll') { return $true }
        if ($PathType) { Microsoft.PowerShell.Management\Test-Path -LiteralPath $LiteralPath -PathType $PathType }
        else { Microsoft.PowerShell.Management\Test-Path -LiteralPath $LiteralPath }
    }
    function Get-ScheduledTask { param($TaskName, $ErrorAction)
        if ($state.TaskRunning -or $state.RegisteredTask) { [pscustomobject]@{ TaskName = $TaskName; State = if ($state.TaskRunning) { 'Running' } else { 'Ready' } } }
    }
    function Stop-ScheduledTask { param([Parameter(ValueFromPipeline)]$InputObject)
        $state.TaskRunning = $false
        $state.LegacyRunning = $false
    }
    function Get-CimInstance { param($ClassName, $Filter)
        if ($state.LegacyRunning) {
            [pscustomobject]@{ ExecutablePath = (Join-Path $userDir 'ClaudomeGuestDrive.exe') }
        }
    }
    function New-ScheduledTaskAction { param($Execute, $Argument) [pscustomobject]@{ Execute = $Execute; Argument = $Argument } }
    function New-ScheduledTaskTrigger { param([switch]$AtStartup) [pscustomobject]@{ AtStartup = [bool]$AtStartup } }
    function New-ScheduledTaskPrincipal { param($UserId, $LogonType, $RunLevel) [pscustomobject]@{ UserId = $UserId; LogonType = $LogonType; RunLevel = $RunLevel } }
    function New-ScheduledTaskSettingsSet { param($ExecutionTimeLimit, $RestartCount, $RestartInterval, $MultipleInstances, [switch]$AllowStartIfOnBatteries, [switch]$DontStopIfGoingOnBatteries) 'settings' }
    function Register-ScheduledTask { param($TaskName, $Action, $Trigger, $Principal, $Settings, [switch]$Force)
        $state.RegisteredTask = [pscustomobject]@{ TaskName = $TaskName; Action = $Action; Trigger = $Trigger; Principal = $Principal }
    }
    function Start-ScheduledTask { param($TaskName) $state.Started = $true; $state.TaskRunning = $true }

    try {
        & $SetupAndAssert @{
            CaseDir = $caseDir; Controlled = $controlled; UserDir = $userDir; VmId = $vmId; WorkspaceId = $workspaceId
            ExeSha = $exeSha; MsiSha = $msiSha; Script = $testScript; State = $state; ExePath = $exePath; ProgData = $progData
        }
    } finally {
        Remove-Item -LiteralPath $caseDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

$rows = [Collections.Generic.List[object]]::new()
function Check($Name, [scriptblock]$Body) {
    try { & $Body; $rows.Add(@{ name = $Name; passed = $true }) }
    catch { $rows.Add(@{ name = $Name; passed = $false; detail = $_.Exception.Message }) }
}

Check 'rejects-user-owned-or-unprotected-controlled-directory-without-registering-task' {
    Invoke-InstallFixture 'untrusted-acl' {
        param($f)
        $f.State.RuleSids = @('S-1-5-18', 'S-1-5-32-544', $f.State.UserSid)
        $err = ''
        try { & $f.Script -Directory $f.Controlled -UserName 'FixtureUser' -ExpectedExeSha256 $f.ExeSha -ExpectedMsiSha256 $f.MsiSha | Out-Null }
        catch { $err = $_.Exception.Message }
        if ($err -ne 'SHARE_SCOPE') { throw "Expected SHARE_SCOPE, got $err" }
        if ($f.State.RegisteredTask -or $f.State.Started) { throw 'Registered task on untrusted directory' }
    }
}

Check 'rejects-reparse-point-in-controlled-directory' {
    Invoke-InstallFixture 'reparse' {
        param($f)
        $realTarget = Join-Path $f.CaseDir 'real-target'
        [IO.Directory]::CreateDirectory($realTarget) | Out-Null
        $junction = Join-Path $f.Controlled 'evil-link'
        $p = Start-Process 'cmd.exe' -ArgumentList @('/c', "mklink /J `"$junction`" `"$realTarget`"") -Wait -PassThru -WindowStyle Hidden
        if ($p.ExitCode -ne 0) { throw 'mklink failed' }
        $err = ''
        try { & $f.Script -Directory $f.Controlled -UserName 'FixtureUser' -ExpectedExeSha256 $f.ExeSha -ExpectedMsiSha256 $f.MsiSha | Out-Null }
        catch { $err = $_.Exception.Message }
        if ($err -ne 'SHARE_SCOPE') { throw "Expected SHARE_SCOPE on junction, got $err" }
    }
}

Check 'rejects-host-expected-hash-mismatch-safely' {
    Invoke-InstallFixture 'hash-mismatch' {
        param($f)
        $err = ''
        try { & $f.Script -Directory $f.Controlled -UserName 'FixtureUser' -ExpectedExeSha256 ('0' * 64) -ExpectedMsiSha256 $f.MsiSha | Out-Null }
        catch { $err = $_.Exception.Message }
        if ($err -ne 'SHARE_RESOURCE_HASH') { throw "Expected SHARE_RESOURCE_HASH, got $err" }
        if ($f.State.RegisteredTask) { throw 'Task registered on hash mismatch' }
    }
}

Check 'migrates-v053-legacy-task-cleans-user-secrets-and-schedules-SYSTEM-at-startup' {
    Invoke-InstallFixture 'migrate-v053' {
        param($f)
        $f.State.LegacyRunning = $true
        $f.State.TaskRunning = $true
        foreach ($legacyFile in @('ClaudomeGuestDrive.exe', 'grant.json', 'resources.json', 'SharedDriveInstall.ps1', 'winfsp-2.1.25156.msi')) {
            [IO.File]::WriteAllText((Join-Path $f.UserDir $legacyFile), 'old-v053')
        }
        & $f.Script -Directory $f.Controlled -UserName 'FixtureUser' -StopOnly -VmId $f.VmId -WorkspaceId $f.WorkspaceId | Out-Null
        if ($f.State.TaskRunning -or $f.State.LegacyRunning) { throw 'StopOnly did not stop legacy v0.5.3 agent' }
        $out = & $f.Script -Directory $f.Controlled -UserName 'FixtureUser' -ExpectedExeSha256 $f.ExeSha -ExpectedMsiSha256 $f.MsiSha
        if (-not ($out -match '^SHARE_PREPARED:')) { throw "Unexpected output: $out" }
        foreach ($legacyFile in @('ClaudomeGuestDrive.exe', 'grant.json', 'resources.json', 'SharedDriveInstall.ps1', 'winfsp-2.1.25156.msi')) {
            if (Microsoft.PowerShell.Management\Test-Path -LiteralPath (Join-Path $f.UserDir $legacyFile)) { throw "Legacy $legacyFile not cleaned" }
        }
        $reg = $f.State.RegisteredTask
        if (-not $reg -or $reg.Principal.UserId -ne 'NT AUTHORITY\SYSTEM' -or -not $reg.Trigger.AtStartup -or -not $f.State.Started) {
            throw 'SYSTEM AtStartup scheduled task not registered/started properly'
        }
        if ($reg.Action.Execute -ne $f.ExePath) { throw "Wrong execute path: $($reg.Action.Execute)" }
    }
}

[IO.Directory]::CreateDirectory($OutputDirectory) | Out-Null
$failed = @($rows | Where-Object { !$_.passed }).Count
@{ passed = $rows.Count - $failed; failed = $failed; tests = @($rows) } |
    ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'shared-drive-install-tests.json') -Encoding utf8
Write-Output ("SharedDriveInstall passed=" + ($rows.Count - $failed) + " failed=" + $failed)
if ($failed) { exit 1 }
