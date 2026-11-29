#requires -Version 7.0
param([Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference='Stop'
$source=Join-Path $PSScriptRoot '..\ClaudeSetup\Guest\Integrations.ps1'
$tokens=$null;$errors=$null;$ast=[Management.Automation.Language.Parser]::ParseFile($source,[ref]$tokens,[ref]$errors)
if($errors.Count){throw 'REGION_SOURCE_PARSE'}
foreach($name in @('Test-GuestRegionCultureOnlyMismatch','Confirm-GuestRegionSettings')){
 $fn=$ast.FindAll({param($n)$n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name},$true)|Select-Object -First 1
 Invoke-Expression $fn.Extent.Text
}
$script:sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
function Snapshot([string]$culture='zh-CN',[string]$sid=$script:sid,[int]$exit=0,[string]$tz='Central Standard Time',[int]$geo=244){return @{culture=$culture;sid=$sid;childExit=$exit;timeZoneId=$tz;geoId=$geo;user='fixture';elapsedMs=1}}
function Read-GuestRegionSnapshot { $script:reads++;if($script:queue.Count){$script:last=$script:queue.Dequeue()};return $script:last }
function Start-Sleep {param([int]$Milliseconds)}
function Set-Culture {param($CultureInfo);$script:writes++}
function Set-GuestStep {param($Step);$script:steps++}
function Reset-Fixture($items){$script:queue=[Collections.Generic.Queue[object]]::new();foreach($v in $items){$script:queue.Enqueue($v)};$script:last=$items[-1];$script:reads=0;$script:writes=0;$script:steps=0;$script:report=@{}}
function Run-Region {Confirm-GuestRegionSettings 'Central Standard Time' 244 'en-US' -MaxAttempts 5 -IntervalMs 0 -AllowCultureRetry -ExpectedSid $script:sid -RetryDelayMs 0}
$rows=[Collections.Generic.List[object]]::new()
function Check($name,[scriptblock]$body){try{&$body;$rows.Add(@{name=$name;passed=$true})}catch{$rows.Add(@{name=$name;passed=$false;error=$_.Exception.Message})}}
function Assert($condition){if(-not $condition){throw 'ASSERTION_FAILED'}}
Check 'already-correct-does-not-reapply' {Reset-Fixture @((Snapshot 'en-US'));$r=Run-Region;Assert ($script:reads -eq 1 -and $script:writes -eq 0 -and -not $r.retried)}
Check 'late-value-recovers-before-reapply' {Reset-Fixture @((Snapshot),(Snapshot),(Snapshot),(Snapshot),(Snapshot),(Snapshot 'en-US'));$r=Run-Region;Assert ($r.retried -and $script:reads -eq 6 -and $script:writes -eq 0)}
Check 'five-old-values-reapply-once-then-continue' {Reset-Fixture @((Snapshot),(Snapshot),(Snapshot),(Snapshot),(Snapshot),(Snapshot),(Snapshot 'en-US'));$r=Run-Region;Assert ($r.retried -and $script:reads -eq 7 -and $script:writes -eq 1 -and $script:steps -eq 1)}
Check 'persistent-mismatch-stops-after-one-continuation' {Reset-Fixture @((Snapshot));try{Run-Region;throw 'unexpected-success'}catch{Assert ($_.Exception.Message -eq 'REGION_READBACK_FAILED')};Assert ($script:reads -eq 11 -and $script:writes -eq 1 -and $script:steps -eq 1)}
Check 'wrong-account-is-never-reapplied' {Reset-Fixture @((Snapshot 'zh-CN' 'S-1-0-0'));try{Run-Region;throw 'unexpected-success'}catch{Assert ($_.Exception.Message -eq 'TARGET_VM_IDENTITY_MISMATCH')};Assert ($script:writes -eq 0 -and $script:steps -eq 0)}
Check 'child-failure-is-not-culture-only' {Reset-Fixture @((Snapshot 'zh-CN' $script:sid -2));try{Run-Region;throw 'unexpected-success'}catch{Assert ($_.Exception.Message -eq 'REGION_READBACK_FAILED')};Assert ($script:reads -eq 5 -and $script:writes -eq 0 -and $script:steps -eq 0)}
Check 'timezone-mismatch-is-not-retried' {Reset-Fixture @((Snapshot 'zh-CN' $script:sid 0 'WrongZone'));try{Run-Region;throw 'unexpected-success'}catch{Assert ($_.Exception.Message -eq 'REGION_READBACK_FAILED')};Assert ($script:writes -eq 0 -and $script:steps -eq 0)}
Check 'identity-changing-during-delay-stops-reapply' {Reset-Fixture @((Snapshot),(Snapshot),(Snapshot),(Snapshot),(Snapshot),(Snapshot 'zh-CN' 'S-1-0-0'));try{Run-Region;throw 'unexpected-success'}catch{Assert ($_.Exception.Message -eq 'REGION_READBACK_FAILED')};Assert ($script:writes -eq 0 -and $script:steps -eq 1)}
New-Item -ItemType Directory -Path $OutputDirectory -Force|Out-Null
$failed=@($rows|Where-Object{-not $_.passed}).Count
@{passed=$rows.Count-$failed;failed=$failed;tests=@($rows.ToArray());type='production AST with isolated read/write fixtures'}|ConvertTo-Json -Depth 8|Set-Content -LiteralPath (Join-Path $OutputDirectory 'region-retry-tests.json') -Encoding utf8
Write-Output "Region retry tests passed=$($rows.Count-$failed) failed=$failed"
if($failed){exit 1}
