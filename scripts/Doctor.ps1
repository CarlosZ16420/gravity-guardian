[CmdletBinding()]
param([string]$DataDirectory=(Join-Path $env:USERPROFILE '.gemini/gravity-guardian-data'),[Alias('SkipCodexLoginCheck')][switch]$SkipGuardianAuthCheck)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'Review-Mode.ps1')
. (Join-Path $PSScriptRoot 'Portable.ps1')
$taskPortable = Get-PortableLayout
if ($taskPortable -and !$PSBoundParameters.ContainsKey('DataDirectory')) { $DataDirectory=$taskPortable.data }
$taskManifest=Get-Content -Encoding UTF8 -LiteralPath (Join-Path $DataDirectory 'installation.json') -Raw | ConvertFrom-Json
$taskPlugin=if ($taskPortable) { $taskPortable.app } else { $taskManifest.pluginDirectory }
$taskConfigPath=if ($taskPortable) { $taskPortable.config } else { Join-Path $taskPlugin 'approval.json' }
$taskConfig=Get-Content -Encoding UTF8 -LiteralPath $taskConfigPath -Raw | ConvertFrom-Json
if ($taskPortable) {
    Write-Host ('Portable application: '+$taskPortable.root)
    if ($null -eq $taskConfig.reviewTimeoutSeconds) { $taskConfig | Add-Member -NotePropertyName reviewTimeoutSeconds -NotePropertyValue 90 }
    if ($null -eq $taskConfig.hookTimeoutSeconds) { $taskConfig | Add-Member -NotePropertyName hookTimeoutSeconds -NotePropertyValue 100 }
}
. (Join-Path $PSScriptRoot 'Review-Mode.ps1')
function Test-NoReparseChain([string]$Path, [string]$StopAt = '') {
    $stopFull = if ([string]::IsNullOrWhiteSpace($StopAt)) { '' } else { [IO.Path]::GetFullPath($StopAt).TrimEnd('\', '/') }
    for ($cur = [IO.Path]::GetFullPath($Path); $cur; $cur = [IO.Path]::GetDirectoryName($cur)) {
        $item = Get-Item -LiteralPath $cur -Force -ErrorAction SilentlyContinue
        if (!$item -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { return $false }
        if ($stopFull -and $cur.TrimEnd('\', '/') -ieq $stopFull) { break }
    }
    return $true
}

function Get-TranscriptPatternMatchCount([string]$Pattern) {
    if ([string]::IsNullOrWhiteSpace($Pattern)) { return 0 }
    $root = [IO.Path]::GetPathRoot($Pattern)
    if ([string]::IsNullOrEmpty($root)) { return 0 }
    $rest = $Pattern.Substring($root.Length).TrimEnd('\', '/')
    if ([string]::IsNullOrEmpty($rest)) { return 0 }
    $segments = $rest -split '[\\/]'
    $starIndex = [Array]::IndexOf($segments, '*')
    if ($starIndex -lt 2) { return 0 }
    $prefixParts = @($root) + $segments[0..($starIndex - 1)]
    $prefix = [IO.Path]::GetFullPath([IO.Path]::Combine([string[]]$prefixParts))
    if (!(Test-Path -LiteralPath $prefix -PathType Container) -or !(Test-NoReparseChain $prefix)) { return 0 }
    $suffix = if ($starIndex + 1 -lt $segments.Length) { $segments[($starIndex + 1)..($segments.Length - 1)] } else { @() }
    $count = 0
    foreach ($dir in Get-ChildItem -LiteralPath $prefix -Directory -Force -ErrorAction SilentlyContinue) {
        if ($dir.Name -cnotmatch '^[A-Za-z0-9_-]{1,128}$') { continue }
        if ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
        $candidate = $dir.FullName
        $valid = $true
        foreach ($seg in $suffix) {
            $candidate = Join-Path $candidate $seg
            if (!(Test-Path -LiteralPath $candidate -PathType Container)) { $valid = $false; break }
            $subItem = Get-Item -LiteralPath $candidate -Force -ErrorAction SilentlyContinue
            if (!$subItem -or ($subItem.Attributes -band [IO.FileAttributes]::ReparsePoint)) { $valid = $false; break }
        }
        if ($valid) { $count++ }
    }
    return $count
}

$taskNative=Get-Content -Encoding UTF8 -LiteralPath (Join-Path $taskManifest.configRoot 'config.json') -Raw|ConvertFrom-JsonHashtable
$taskExpected=Get-CodexNativeSettings
$taskHasAutoPreset=$false
$taskUserSettings=$taskNative['userSettings']
if ($taskUserSettings -is [Collections.IDictionary]) {
    Write-Host ('Native permission preset: '+$taskUserSettings.permissionPreset)
    $taskHasAutoPreset=$taskUserSettings.permissionPreset -eq 'AGENT_PERMISSION_PRESET_AUTO'
    foreach($taskKey in $taskExpected.Keys){
        if($taskUserSettings[$taskKey] -cne $taskExpected[$taskKey]){Write-Warning ('Native review conflict: '+$taskKey+' should be '+$taskExpected[$taskKey]+' for Codex review mode. Reinstall with -ReviewMode Codex.')}
    }
} else {
    Write-Warning 'Native userSettings is absent in config.json (CLI-only layout); deterministic native routing is conservatively disabled and requests use Guardian model review.'
}
$taskProjects=Join-Path $taskManifest.configRoot 'projects'
if(Test-Path -LiteralPath $taskProjects){
    Get-ChildItem -LiteralPath $taskProjects -Filter '*.json' -File|ForEach-Object{
        try{$taskProject=Get-Content -Encoding UTF8 -LiteralPath $_.FullName -Raw|ConvertFrom-Json}
        catch{Write-Warning ('Cannot read project settings: '+$_.Name);return}
        if($taskProject.settings.permissionPreset -eq 'AGENT_PERMISSION_PRESET_AUTO'){$taskHasAutoPreset=$true;Write-Warning ('Project still enables native Auto review: '+$_.Name)}
    }
}
if($taskHasAutoPreset){Write-Warning 'Antigravity Auto mode is configured; duplicate checks alongside Gravity Guardian can increase review load. Switch to Default in Antigravity Settings.'}
Write-Host ('Reviewer: '+$taskConfig.model+' / '+$taskConfig.effort)
if ($taskPortable) {
    $taskEffectiveGemini = if ($taskManifest.geminiRoot) { [string]$taskManifest.geminiRoot } else { Join-Path $env:USERPROFILE '.gemini' }
    $taskStaticRoots = if ($null -ne $taskManifest.transcriptRoots) { @($taskManifest.transcriptRoots) } else { @((Join-Path $taskEffectiveGemini 'antigravity/brain'), (Join-Path $taskEffectiveGemini 'antigravity-cli/brain'), (Join-Path $taskEffectiveGemini 'antigravity-ide/brain')) }
    $taskRootPatterns = if ($null -ne $taskManifest.transcriptRootPatterns) { @($taskManifest.transcriptRootPatterns) } else { @(Get-DefaultTranscriptRootPatterns) }
} else {
    $taskStaticRoots = if ($null -ne $taskConfig.transcriptRoots) { @($taskConfig.transcriptRoots) } else { @() }
    $taskRootPatterns = if ($null -ne $taskConfig.transcriptRootPatterns) { @($taskConfig.transcriptRootPatterns) } else { @() }
}
Write-Host ('Static transcript roots: ' + $(if ($taskStaticRoots.Count) { $taskStaticRoots -join '; ' } else { '(none)' }))
if ($taskRootPatterns.Count -eq 0) {
    Write-Host 'Dynamic transcript root patterns: (none)'
} else {
    Write-Host ('Dynamic transcript root patterns (' + $taskRootPatterns.Count + '):')
    foreach ($taskPattern in $taskRootPatterns) {
        $taskMatches = Get-TranscriptPatternMatchCount $taskPattern
        Write-Host ('  - ' + $taskPattern + ' (' + $taskMatches + ' matching session directories)')
    }
}
Write-Host ('Reviewer backend: NativeGuardian; native state binding: '+$taskConfig.enableNativeState)
Write-Host ('Native ask after eligible technical failure: '+$taskConfig.enableNativeAskHandoff)
Write-Host ('Unattended mode: '+([bool]$taskConfig.unattendedMode).ToString().ToLowerInvariant())
$taskTakeoverAg = if ($null -eq $taskConfig.takeoverAntigravity) { $true } else { [bool]$taskConfig.takeoverAntigravity }
$taskTakeoverOrca = if ($null -eq $taskConfig.takeoverOrca) { $true } else { [bool]$taskConfig.takeoverOrca }
Write-Host ('Host takeover (Antigravity/Orca): ' + $taskTakeoverAg.ToString().ToLowerInvariant() + '/' + $taskTakeoverOrca.ToString().ToLowerInvariant())
$taskGuardian = if ($taskConfig.guardianPath) { $taskConfig.guardianPath } else { Join-Path $taskPlugin 'native/ag-guardian-host.exe' }
$taskGuardianManifest=Get-Content -Encoding UTF8 -LiteralPath (Join-Path (Split-Path $taskGuardian) 'SOURCE.json') -Raw|ConvertFrom-Json
if((Get-FileHash -LiteralPath $taskGuardian -Algorithm SHA256).Hash.ToLowerInvariant() -ne $taskGuardianManifest.binarySha256){throw 'Native Guardian binary integrity mismatch'}
$taskVersionRaw=& $taskGuardian --version
if($LASTEXITCODE -ne 0){throw 'Native Guardian executable failed its offline version check'}
$taskVersion=$taskVersionRaw|ConvertFrom-Json
if($taskVersion.protocol -cne $taskGuardianManifest.protocol -or $taskVersion.upstreamCommit -cne $taskGuardianManifest.upstreamCommit){throw 'Native runtime version differs from source manifest'}
Write-Host ('Native Guardian protocol/upstream/SHA256: '+$taskVersion.protocol+'/'+$taskVersion.upstreamCommit+'/'+$taskGuardianManifest.binarySha256)
Write-Host ('Native read-only routing: '+$taskConfig.enableNativeRouting)
$taskProtectedDelegation = if ($null -eq $taskConfig.delegateProtectedPaths) { $true } else { [bool]$taskConfig.delegateProtectedPaths }
Write-Host ('Protected-path delegation: '+$taskProtectedDelegation)
$taskLedgerPath = Join-Path $DataDirectory 'delegated-grants.json'
$taskOwnedCount = 0
if (Test-Path -LiteralPath $taskLedgerPath -PathType Leaf) {
    $taskLedger = Get-Content -Encoding UTF8 -LiteralPath $taskLedgerPath -Raw | ConvertFrom-Json
    if ($taskLedger.ownedGrants) { $taskOwnedCount = @($taskLedger.ownedGrants).Count }
}
Write-Host ('Active delegated protected grants: '+$taskOwnedCount)
$taskHooks=Get-Content -Encoding UTF8 -LiteralPath (Join-Path $taskManifest.pluginDirectory 'hooks.json') -Raw|ConvertFrom-Json
$taskOuterTimeout=$taskHooks.'gravity-guardian'.PreToolUse[0].hooks[0].timeout
Write-Host ('Deadlines (review/client/native hook): '+$taskConfig.reviewTimeoutSeconds+'/'+$taskConfig.hookTimeoutSeconds+'/'+$taskOuterTimeout+' seconds')
if($taskConfig.reviewTimeoutSeconds -ge $taskConfig.hookTimeoutSeconds -or $taskConfig.hookTimeoutSeconds -ge $taskOuterTimeout){Write-Warning 'Nested approval deadlines are out of order; the outer hook may discard the reviewer result.'}
$taskRuntime = Resolve-ApprovalRuntime $taskPlugin -Installed
Write-Host ('Distribution: ' + (Get-ApprovalDistribution $taskPlugin) + '; .NET: ' + $taskRuntime)
$taskAssembly = Join-Path $taskPlugin 'scripts/gravity-guardian.dll'
if(!$SkipGuardianAuthCheck){
    $taskDetectionRaw = & $taskRuntime $taskAssembly detect --config $taskConfigPath --gemini-root $taskManifest.geminiRoot --data-dir $DataDirectory
    if ($LASTEXITCODE -ne 0) { throw 'Native authentication probe failed' }
    $taskDetection = ($taskDetectionRaw -join [Environment]::NewLine) | ConvertFrom-Json
    Write-Host ('Native authentication: ' + ($taskDetection.nativeAuth | ConvertTo-Json -Depth 4 -Compress))
}
$taskRunningRaw=& $taskRuntime $taskAssembly status --config $taskConfigPath
if($LASTEXITCODE -ne 0){throw 'Approval service is not responding; installed files do not prove a running upgrade'}
$taskRunning=($taskRunningRaw -join [Environment]::NewLine).Trim()|ConvertFrom-Json
$taskTakeoverRaw=& $taskRuntime $taskAssembly takeover --config $taskConfigPath
$taskTakeoverEnabled=$LASTEXITCODE -eq 0 -and ($taskTakeoverRaw | ConvertFrom-Json).takeoverEnabled
if ($taskOwnedCount -gt 0 -and (!$taskTakeoverEnabled -or !$taskTakeoverAg -or !$taskTakeoverOrca -or $taskRunning.status -ne 'running')) {
    Write-Warning 'Delegated protected-path grants exist while takeover is paused or the service is not running.'
}
$taskInstalled=Get-Content -Encoding UTF8 -LiteralPath (Join-Path $taskPlugin 'plugin.json') -Raw|ConvertFrom-Json
Write-Host ('Installed/running version: '+$taskInstalled.version+'/'+$taskRunning.version)
if($taskRunning.version -ne $taskInstalled.version){Write-Warning 'The running service is older than the installed package. Completely exit Antigravity and restart.'}
$taskRunning|ConvertTo-Json -Depth 8
Write-Host 'Host limits: exact request replay protection only; native turn identity and effective runtime permissions are not fully observable.'
Write-Host ('Backup: '+$taskManifest.backupDirectory)
Write-Host ('Latest upgrade backup: '+$taskManifest.latestUpgradeBackup)
Write-Host ('Review logs: '+(Join-Path $DataDirectory 'logs'))
