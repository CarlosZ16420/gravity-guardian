[CmdletBinding()]
param(
    [int]$WaitPid = 0,
    [string]$PackageZip,
    [string]$ExpectedSha256,
    [Parameter(Mandatory)][string]$PluginDirectory,
    [Parameter(Mandatory)][string]$DataDirectory,
    [switch]$RelaunchPanel,
    [switch]$SkipProcessCheck,
    [switch]$RecoverPortable,
    [string]$FromVersion = '',
    [string]$TargetVersion = '',
    [string]$StatusFile = '',
    [int]$ProcessWaitSeconds = 8
)
$ErrorActionPreference = 'Stop'

function Write-Utf8NoBom([string]$Path, [string]$Text) {
    $parent = Split-Path $Path -Parent
    if ($parent) { New-Item -ItemType Directory -Path $parent -Force | Out-Null }
    [IO.File]::WriteAllText($Path, $Text, [Text.UTF8Encoding]::new($false))
}

function ConvertTo-HashtableCompat($InputObject) {
    if ($null -eq $InputObject) { return $null }
    if ($InputObject -is [Collections.IDictionary]) {
        $t = @{}
        foreach ($k in $InputObject.Keys) { $t[$k] = ConvertTo-HashtableCompat $InputObject[$k] }
        return $t
    }
    if ($InputObject -is [PSCustomObject]) {
        $t = @{}
        foreach ($p in $InputObject.PSObject.Properties) { $t[$p.Name] = ConvertTo-HashtableCompat $p.Value }
        return $t
    }
    if ($InputObject -is [Collections.IEnumerable] -and $InputObject -isnot [string]) {
        $list = [Collections.Generic.List[object]]::new()
        foreach ($el in $InputObject) { $list.Add((ConvertTo-HashtableCompat $el)) }
        return , $list.ToArray()
    }
    return $InputObject
}

$taskPlugin = [IO.Path]::GetFullPath($PluginDirectory)
$taskData = [IO.Path]::GetFullPath($DataDirectory)
$taskUpdatesDir = Join-Path $taskData 'updates'
New-Item -ItemType Directory -Path $taskUpdatesDir -Force | Out-Null
$taskErrorLog = Join-Path $taskUpdatesDir 'last-update-error.log'
$taskUpdateLog = Join-Path $taskUpdatesDir 'last-update.log'
if (!$StatusFile) { $StatusFile = Join-Path $taskUpdatesDir 'update-status.json' }
$script:TaskRolledBack = $false

function Write-UpdateLog([string]$Message) {
    try {
        $line = '[' + [DateTime]::UtcNow.ToString('O') + '] ' + $Message + [Environment]::NewLine
        [IO.File]::AppendAllText($taskUpdateLog, $line, [Text.UTF8Encoding]::new($false))
    } catch {}
}

function Write-UpdateStatus([string]$State, [int]$StepIndex, [int]$Percent, [string]$Message, [string]$Detail = '') {
    Write-UpdateLog ("[$State $StepIndex/7 $Percent%] $Message" + $(if ($Detail) { " | $Detail" } else { '' }))
    if ([string]::IsNullOrWhiteSpace($StatusFile)) { return }
    try {
        $doc = @{}
        if (Test-Path -LiteralPath $StatusFile -PathType Leaf) {
            try {
                $existing = ConvertTo-HashtableCompat (Get-Content -Encoding UTF8 -LiteralPath $StatusFile -Raw | ConvertFrom-Json)
                if ($existing -is [Collections.IDictionary]) { $doc = $existing }
            } catch {}
        }
        $doc['state'] = $State
        if ($FromVersion) { $doc['fromVersion'] = $FromVersion }
        elseif (!$doc.ContainsKey('fromVersion')) { $doc['fromVersion'] = '' }
        if ($TargetVersion) { $doc['targetVersion'] = $TargetVersion }
        elseif (!$doc.ContainsKey('targetVersion')) { $doc['targetVersion'] = '' }
        $doc['stepIndex'] = $StepIndex
        $doc['totalSteps'] = 7
        $doc['percent'] = $Percent
        $doc['message'] = $Message
        $doc['detail'] = $Detail
        $doc['rolledBack'] = [bool]$script:TaskRolledBack
        $doc['workerPid'] = [int]$PID
        $doc['pluginDir'] = $taskPlugin
        $doc['dataDir'] = $taskData
        $doc['logPath'] = $taskUpdateLog
        $doc['acknowledged'] = $false
        $doc['updatedAt'] = [DateTime]::UtcNow.ToString('O')

        $tmp = $StatusFile + '.tmp'
        Write-Utf8NoBom $tmp ($doc | ConvertTo-Json -Depth 12)
        Move-Item -LiteralPath $tmp -Destination $StatusFile -Force
    } catch {
        Write-UpdateLog ("Status write error: $($_.Exception.Message)")
    }
}

function Move-DirectoryWithRetry([string]$Source, [string]$Destination, [int]$MaxAttempts = 5) {
    $attempt = 0
    while ($true) {
        $attempt++
        try {
            Move-Item -LiteralPath $Source -Destination $Destination -ErrorAction Stop
            return
        } catch {
            if ($attempt -ge $MaxAttempts) { throw }
            Start-Sleep -Milliseconds 1000
        }
    }
}

Write-UpdateLog ("Apply-Update started (PID=$PID, WaitPid=$WaitPid, Plugin=$taskPlugin, Data=$taskData)")

try {
$taskHelpers = Join-Path $PSScriptRoot 'Review-Mode.ps1'
if (!(Test-Path -LiteralPath $taskHelpers -PathType Leaf)) {
    $taskHelpers = Join-Path $PluginDirectory 'scripts/Review-Mode.ps1'
}
. $taskHelpers
$taskPortableHelpers = Join-Path (Split-Path $taskHelpers -Parent) 'Portable.ps1'
if (!(Test-Path -LiteralPath $taskPortableHelpers)) { $taskPortableHelpers=Join-Path $PluginDirectory 'scripts/Portable.ps1' }
. $taskPortableHelpers
$taskPortable = Get-PortableLayout (Split-Path ([IO.Path]::GetFullPath($PluginDirectory)) -Parent)
if ($taskPortable) {
    New-Item -ItemType Directory -Path $taskPortable.data -Force | Out-Null
    $taskMaintenanceLock=[IO.File]::Open((Join-Path $taskPortable.data 'maintenance.lock'),[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
    try {
        if ($RecoverPortable) {
            if ($WaitPid -gt 0) {
                $waiting=Get-Process -Id $WaitPid -ErrorAction SilentlyContinue
                if ($waiting -and !$waiting.WaitForExit(15000)) { throw 'Panel did not exit before recovery' }
            }
            $taskSaved = Read-PortableJson $taskPortable.manifest
            Assert-PortableHostStopped $taskSaved.antigravityPath $taskSaved.configRoot
            Restore-PortableUpdate $taskPortable
            if ($RelaunchPanel) { Start-Process -FilePath (Join-Path $taskPortable.root 'GravityGuardian.exe') -WorkingDirectory $taskPortable.root }
        }
        else {
            $portableProgress = {
                param([string]$State, [int]$StepIndex, [int]$Percent, [string]$Message, [string]$Detail)
                if ($State -eq 'rolling_back') { $script:TaskRolledBack = $true }
                Write-UpdateStatus $State $StepIndex $Percent $Message $Detail
            }
            Update-Portable $taskPortable $PackageZip $ExpectedSha256 $WaitPid -RelaunchPanel:$RelaunchPanel -SkipProcessCheck:$SkipProcessCheck -OnProgress $portableProgress
        }
    } finally { $taskMaintenanceLock.Dispose() }
    return
}
if ($RecoverPortable) { throw 'Portable layout was not found' }
if (!$PackageZip -or !$ExpectedSha256) { throw 'PackageZip and ExpectedSha256 are required' }

function Get-RelPath([string]$BaseDir, [string]$TargetPath) {
    $prefix = [IO.Path]::GetFullPath($BaseDir).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
    $full = [IO.Path]::GetFullPath($TargetPath)
    if (!$full.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw ('Path escaped base directory: ' + $TargetPath)
    }
    return $full.Substring($prefix.Length)
}

function Read-GuardianUpdateIdentity([string]$Executable) {
    if (!(Test-ApprovalX64Executable $Executable)) { throw 'Updated Guardian executable could not start' }
    $start = [Diagnostics.ProcessStartInfo]::new($Executable, '--version')
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    try { $process = [Diagnostics.Process]::Start($start) }
    catch { throw "Updated Guardian executable could not start: $($_.Exception.Message)" }
    try {
        $output = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(10000)) {
            $process.Kill()
            throw 'Updated Guardian identity check timed out'
        }
        if ($process.ExitCode -ne 0) { throw 'Updated Guardian executable could not start' }
        $output.GetAwaiter().GetResult() | ConvertFrom-Json
    } finally { $process.Dispose() }
}

$taskZip = [IO.Path]::GetFullPath($PackageZip)

# 1. Wait for caller panel process to exit so executables are unlocked.
if ($WaitPid -gt 0) {
    Write-UpdateStatus 'waiting_panel' 1 10 'Waiting for previous panel to exit'
    $taskWaitProc = $null
    try { $taskWaitProc = [Diagnostics.Process]::GetProcessById($WaitPid) } catch [ArgumentException] {}
    if ($taskWaitProc) {
        try {
            if (!$taskWaitProc.WaitForExit(15000)) {
                throw 'Timed out waiting for GravityGuardian to exit before updating.'
            }
        } finally { $taskWaitProc.Dispose() }
    }
}

# 2. Verify package ZIP exists and matches expected SHA-256.
Write-UpdateStatus 'verifying' 3 30 'Verifying update package SHA-256'
if (!(Test-Path -LiteralPath $taskZip -PathType Leaf)) { throw ('Update package not found: ' + $taskZip) }
$taskActualZipHash = (Get-FileHash -LiteralPath $taskZip -Algorithm SHA256).Hash.ToLowerInvariant()
if ($taskActualZipHash -ne $ExpectedSha256.Trim().ToLowerInvariant()) {
    throw ('Update package SHA-256 mismatch. Expected ' + $ExpectedSha256 + ', got ' + $taskActualZipHash)
}

# 3. Never interrupt a running Antigravity session (give lingering Electron sub-processes a short grace window).
if (!$SkipProcessCheck) {
    Write-UpdateStatus 'waiting_antigravity' 2 20 'Waiting for Antigravity to exit'
    $taskAgDeadline = [DateTime]::UtcNow.AddSeconds([Math]::Max(0, $ProcessWaitSeconds))
    while ($true) {
        $taskAgProcs = @(Get-Process -Name 'Antigravity' -ErrorAction SilentlyContinue)
        if ($taskAgProcs.Count -eq 0) { break }
        if ([DateTime]::UtcNow -ge $taskAgDeadline) {
            $taskAgPids = ($taskAgProcs | Select-Object -First 6 | ForEach-Object { $_.Id }) -join ', '
            if ($taskAgProcs.Count -gt 6) { $taskAgPids += ', ...' }
            throw "Antigravity is currently running ($($taskAgProcs.Count) processes, PID: $taskAgPids); update deferred until Antigravity exits."
        }
        Start-Sleep -Milliseconds 500
    }
}

# 4. Extract ZIP and verify all files against package-manifest.json (use short temp folder names to avoid MAX_PATH).
Write-UpdateStatus 'extracting' 4 45 'Extracting and verifying update files'
$taskExtractId = [Guid]::NewGuid().ToString('N').Substring(0, 8)
$taskStageId = [Guid]::NewGuid().ToString('N').Substring(0, 8)
$taskExtractDir = Join-Path $taskUpdatesDir ('e-' + $taskExtractId)
$taskStageDir = Join-Path $taskUpdatesDir ('s-' + $taskStageId)
New-Item -ItemType Directory -Path $taskExtractDir -Force | Out-Null

try {
    Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory($taskZip, $taskExtractDir)

    $taskManifestItem = Get-ChildItem -LiteralPath $taskExtractDir -Filter 'package-manifest.json' -Recurse -File | Select-Object -First 1
    if (!$taskManifestItem) { throw 'package-manifest.json missing in update archive' }
    $taskReleaseRoot = $taskManifestItem.Directory.FullName
    $taskManifest = Get-Content -Encoding UTF8 -LiteralPath $taskManifestItem.FullName -Raw | ConvertFrom-Json
    if (!$TargetVersion -and $taskManifest.version) { $TargetVersion = [string]$taskManifest.version }
    foreach ($entry in $taskManifest.files) {
        $entryFull = [IO.Path]::GetFullPath((Join-Path $taskReleaseRoot $entry.path))
        $null = Get-RelPath $taskReleaseRoot $entryFull
        if (!(Test-Path -LiteralPath $entryFull -PathType Leaf)) {
            throw ('Missing file in extracted update archive: ' + $entry.path)
        }
        $actual = (Get-FileHash -LiteralPath $entryFull -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne ([string]$entry.sha256).ToLowerInvariant()) {
            throw ('Extracted file SHA-256 mismatch: ' + $entry.path)
        }
    }

    $taskNewBundle = Join-Path $taskReleaseRoot 'artifacts/gravity-guardian'
    foreach ($req in @('plugin.json', 'hooks.json', 'scripts/gravity-guardian.dll', 'app/GravityGuardian.exe', 'native/ag-guardian-host.exe', 'native/SOURCE.json')) {
        if (!(Test-Path -LiteralPath (Join-Path $taskNewBundle $req) -PathType Leaf)) {
            throw ('Incomplete update bundle, missing: ' + $req)
        }
    }

    if (!(Test-Path -LiteralPath $taskPlugin -PathType Container)) {
        throw ('Existing plugin installation not found at: ' + $taskPlugin)
    }
    $taskDistribution = Get-ApprovalDistribution $taskNewBundle
    if ($taskManifest.distribution -and $taskManifest.distribution -cne $taskDistribution) { throw 'Package distribution metadata disagrees' }
    $taskPluginIdentity = Get-Content -Encoding UTF8 -LiteralPath (Join-Path $taskNewBundle 'plugin.json') -Raw | ConvertFrom-Json
    if ($taskPluginIdentity.name -cne 'gravity-guardian' -or $taskPluginIdentity.version -cne $taskManifest.version) {
        throw 'Update plugin identity differs from the verified package manifest'
    }
    $taskNewBundleRuntime = Resolve-ApprovalRuntime $taskNewBundle
    $taskNewRuntime = if ($taskDistribution -eq 'lite') { $taskNewBundleRuntime } else { Join-Path $taskPlugin 'runtime/dotnet.exe' }
    $taskOldRuntime = Resolve-ApprovalRuntime $taskPlugin -Installed
    $taskNewGuardian = Join-Path $taskNewBundle 'native/ag-guardian-host.exe'
    $taskNativeSource = Get-Content -Encoding UTF8 -LiteralPath (Join-Path $taskNewBundle 'native/SOURCE.json') -Raw | ConvertFrom-Json
    if ((Get-FileHash -LiteralPath $taskNewGuardian -Algorithm SHA256).Hash -ine $taskNativeSource.binarySha256) {
        throw 'Updated Guardian SHA-256 differs from native/SOURCE.json'
    }

    # Read existing state to preserve user configuration and detect customized pricing.
    $taskOldApprovalPath = Join-Path $taskPlugin 'approval.json'
    if (!(Test-Path -LiteralPath $taskOldApprovalPath -PathType Leaf)) {
        throw ('Existing approval.json not found at: ' + $taskOldApprovalPath)
    }
    $taskOldApproval = ConvertTo-HashtableCompat (Get-Content -Encoding UTF8 -LiteralPath $taskOldApprovalPath -Raw | ConvertFrom-Json)

    $taskOldSidecarPath = Join-Path $taskPlugin 'sidecars/reviewer/sidecar.json'
    $taskSidecar = if (Test-Path -LiteralPath $taskOldSidecarPath -PathType Leaf) {
        Get-Content -Encoding UTF8 -LiteralPath $taskOldSidecarPath -Raw | ConvertFrom-JsonHashtable
    } else {
        @{ args = @((Join-Path $taskPlugin 'scripts/gravity-guardian.dll'), 'supervise', '--config', $taskOldApprovalPath); restart_policy = 'on-failure'; display_name = 'Gravity Guardian'; description = 'Native Guardian permission reviewer' }
    }
    $taskSidecar.command = $taskNewRuntime
    $taskSidecar.description = 'Native Guardian permission reviewer'

    $taskInstPath = Join-Path $taskData 'installation.json'
    $taskInst = if (Test-Path -LiteralPath $taskInstPath -PathType Leaf) {
        ConvertTo-HashtableCompat (Get-Content -Encoding UTF8 -LiteralPath $taskInstPath -Raw | ConvertFrom-Json)
    } else { $null }

    $taskPreservePricing = $false
    $taskOldPricingPath = Join-Path $taskPlugin 'pricing.json'
    $taskOldPricingText = ''
    if (Test-Path -LiteralPath $taskOldPricingPath -PathType Leaf) {
        $taskOldPricingText = [IO.File]::ReadAllText($taskOldPricingPath, [Text.Encoding]::UTF8)
        $taskOldPricingHash = (Get-FileHash -LiteralPath $taskOldPricingPath -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($taskInst -and $taskInst.ContainsKey('defaultPricingSha256') -and $taskInst.defaultPricingSha256) {
            if ($taskOldPricingHash -ne ([string]$taskInst.defaultPricingSha256).ToLowerInvariant()) {
                $taskPreservePricing = $true
            }
        } else {
            try {
                $pObj = $taskOldPricingText | ConvertFrom-Json
                if ($pObj.profileName -ne 'gpt-6-luna-low-2x-estimate' -or [decimal]$pObj.multiplier -ne 2.0 -or
                    [decimal]$pObj.inputPerMillionUsd -ne 0.10 -or [decimal]$pObj.cachedInputPerMillionUsd -ne 0.01 -or [decimal]$pObj.outputPerMillionUsd -ne 0.50) {
                    $taskPreservePricing = $true
                }
            } catch {}
        }
    }

    # Prepare clean staging directory with preserved config.
    Copy-Item -LiteralPath $taskNewBundle -Destination $taskStageDir -Recurse
    # Probe the verified binary from staging to avoid exceeding CreateProcess's path limit in the extracted ZIP tree.
    $taskNewIdentity = Read-GuardianUpdateIdentity (Join-Path $taskStageDir 'native/ag-guardian-host.exe')
    if ($taskNewIdentity.protocol -cne $taskNativeSource.protocol -or
        $taskNewIdentity.upstreamCommit -cne $taskNativeSource.upstreamCommit) { throw 'Updated Guardian identity preflight failed' }
    Set-ApprovalHookRuntime -Bundle $taskStageDir -Runtime $taskNewRuntime
    $taskNewPricingPath = Join-Path $taskStageDir 'pricing.json'
    $taskNewDefaultPricingSha = if (Test-Path -LiteralPath $taskNewPricingPath -PathType Leaf) {
        (Get-FileHash -LiteralPath $taskNewPricingPath -Algorithm SHA256).Hash.ToLowerInvariant()
    } else { '' }
    if ($taskPreservePricing -and $taskOldPricingText) {
        Write-Utf8NoBom $taskNewPricingPath $taskOldPricingText
    }

    # Ensure approval.json retains user settings and points to installed plugin paths.
    Update-ApprovalReviewerConfig -Config $taskOldApproval -PluginDirectory $taskPlugin
    Write-Utf8NoBom (Join-Path $taskStageDir 'approval.json') ($taskOldApproval | ConvertTo-Json -Depth 16)

    $taskStageSidecarDir = Join-Path $taskStageDir 'sidecars/reviewer'
    New-Item -ItemType Directory -Path $taskStageSidecarDir -Force | Out-Null
    Write-Utf8NoBom (Join-Path $taskStageSidecarDir 'sidecar.json') ($taskSidecar | ConvertTo-Json -Depth 8)

    $taskBackupRoot = Join-Path $taskData ('backups/upgrade-' + [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N').Substring(0,6))
    New-Item -ItemType Directory -Path $taskBackupRoot -Force | Out-Null
    $taskBackupPlugin = Join-Path $taskBackupRoot 'replaced-plugin'
    $taskBackupInst = Join-Path $taskBackupRoot 'installation.json.original'
    if ($taskInst) { Copy-Item -LiteralPath $taskInstPath -Destination $taskBackupInst }

    # Stop old host & sidecar cleanly.
    Write-UpdateStatus 'stopping_service' 5 65 'Stopping previous approval service and backing up'
    $taskOldAssembly = Join-Path $taskPlugin 'scripts/gravity-guardian.dll'
    $taskStopMarker = Join-Path $taskData 'uninstalled'
    $taskOldMoved = $false
    $taskNewStartAttempted = $false
    $taskInstTemp = Join-Path $taskBackupRoot 'installation.json.new'
    try {
        $taskMarker = [IO.File]::Open($taskStopMarker, [IO.FileMode]::CreateNew)
        $taskMarker.Dispose()
    } catch [IO.IOException] {
        throw 'Could not claim the service stop marker; another installation change may be in progress'
    }
    try {
        Start-Sleep -Milliseconds 2200

        $taskOldHostId = $null
        $taskPrevErr = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
        try {
            $taskOldStatus = & $taskOldRuntime $taskOldAssembly status --config $taskOldApprovalPath 2>$null
            if ($LASTEXITCODE -eq 0 -and $taskOldStatus) {
                $taskOldHostId = (($taskOldStatus -join [Environment]::NewLine) | ConvertFrom-Json).pid
            }
            & $taskOldRuntime $taskOldAssembly stop --config $taskOldApprovalPath 2>$null | Out-Null
        } catch {} finally { $ErrorActionPreference = $taskPrevErr }

        if ($taskOldHostId) {
            $taskOldProc = $null
            try { $taskOldProc = [Diagnostics.Process]::GetProcessById([int]$taskOldHostId) } catch [ArgumentException] {}
            if ($taskOldProc) {
                try {
                    if (!$taskOldProc.WaitForExit(10000)) { throw 'Old approval host did not exit in time' }
                } finally { $taskOldProc.Dispose() }
            }
        }

        Get-Process -Name 'GravityGuardian' -ErrorAction SilentlyContinue | Where-Object {
            $_.Path -and [IO.Path]::GetFullPath($_.Path).StartsWith($taskPlugin + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)
        } | ForEach-Object {
            try { $_.Kill(); $_.WaitForExit(5000) } catch {}
        }

        Write-UpdateStatus 'replacing' 6 80 'Installing updated files and verifying'
        Move-DirectoryWithRetry $taskPlugin $taskBackupPlugin
        $taskOldMoved = $true

        Copy-Item -LiteralPath $taskStageDir -Destination $taskPlugin -Recurse
        $taskStageFiles = @(Get-ChildItem -LiteralPath $taskStageDir -Recurse -File -Force)
        foreach ($f in $taskStageFiles) {
            $rel = Get-RelPath $taskStageDir $f.FullName
            $dst = [IO.Path]::GetFullPath((Join-Path $taskPlugin $rel))
            if (!(Test-Path -LiteralPath $dst -PathType Leaf) -or
                (Get-FileHash -LiteralPath $dst -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $f.FullName -Algorithm SHA256).Hash) {
                throw ('Updated file verification failed: ' + $rel)
            }
        }
        if (@(Get-ChildItem -LiteralPath $taskPlugin -Recurse -File -Force).Count -ne $taskStageFiles.Count) {
            throw 'Updated plugin directory contains unexpected files'
        }

        if (Test-Path -LiteralPath $taskStopMarker) { Remove-Item -LiteralPath $taskStopMarker -Force }

        # Start new host and verify status.
        Write-UpdateStatus 'starting_service' 7 92 'Starting updated approval service and checking health'
        $taskNewAssembly = Join-Path $taskPlugin 'scripts/gravity-guardian.dll'
        $taskNewConfig = Join-Path $taskPlugin 'approval.json'
        $taskServiceLogs = Join-Path $taskData 'service'
        New-Item -ItemType Directory -Path $taskServiceLogs -Force | Out-Null
        $taskStartupId = [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N').Substring(0,6)
        $taskStartupArgs = @(('"' + $taskNewAssembly + '"'), 'ensure', '--config', ('"' + $taskNewConfig + '"'))
        $taskNewStartAttempted = $true
        $taskStartup = Start-Process -FilePath $taskNewRuntime -ArgumentList $taskStartupArgs -WorkingDirectory $taskPlugin -WindowStyle Hidden -RedirectStandardOutput (Join-Path $taskServiceLogs ($taskStartupId + '.stdout.log')) -RedirectStandardError (Join-Path $taskServiceLogs ($taskStartupId + '.stderr.log')) -PassThru
        try {
            if (!$taskStartup.WaitForExit(30000)) {
                $taskStartup.Kill()
                throw 'Updated approval host startup timed out'
            }
            if ($null -ne $taskStartup.ExitCode -and $taskStartup.ExitCode -ne 0) { throw 'Updated approval host could not start' }
        } finally { $taskStartup.Dispose() }

        $taskPrevErr = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
        try {
            $taskStatusRaw = & $taskNewRuntime $taskNewAssembly status --config $taskNewConfig 2>$null
        } finally { $ErrorActionPreference = $taskPrevErr }
        if ($LASTEXITCODE -ne 0 -or !$taskStatusRaw) { throw 'Updated approval host failed health check' }
        $taskStatusJson = ($taskStatusRaw -join [Environment]::NewLine) | ConvertFrom-Json
        if ($taskStatusJson.status -ne 'running') { throw 'Updated approval host is not running' }
        if ($taskStatusJson.version -cne [string]$taskManifest.version) { throw 'Running approval host differs from the verified update version' }
        $taskHandshake = & $taskNewRuntime $taskNewAssembly check-guardian --config $taskNewConfig | ConvertFrom-Json
        if ($LASTEXITCODE -ne 0 -or !$taskHandshake.ok) { throw 'Updated native Guardian failed its handshake' }
        $taskDetection = & $taskNewRuntime $taskNewAssembly detect --config $taskNewConfig --data-dir $taskData | ConvertFrom-Json
        if ($LASTEXITCODE -ne 0 -or $taskDetection.nativeAuth.storeError -eq 'guardian_probe_unavailable' -or
            $taskDetection.nativeAuth.status -cnotin @('credentials_found','credentials_missing','store_unavailable')) {
            throw 'Updated native Guardian failed to report authentication status'
        }

        if ($taskInst) {
            $taskInst['latestUpgradeBackup'] = $taskBackupRoot
            $taskInst['updatedAt'] = [DateTime]::UtcNow.ToString('O')
            $taskInst['version'] = [string]$taskManifest.version
            $taskInst['distribution'] = $taskDistribution
            $taskInst['dotnetPath'] = $taskNewRuntime
            if ($taskNewDefaultPricingSha) { $taskInst['defaultPricingSha256'] = $taskNewDefaultPricingSha }
            Write-Utf8NoBom $taskInstTemp ($taskInst | ConvertTo-Json -Depth 20)
            [IO.File]::Replace($taskInstTemp, $taskInstPath, $taskBackupInst)
        }
    } catch {
        $errMsg = $_.Exception.Message
        Write-UpdateStatus 'rolling_back' 6 85 'Update failed validation; rolling back to previous version' $errMsg
        Write-Utf8NoBom $taskErrorLog ("[" + [DateTime]::UtcNow.ToString('O') + "] Update failed, rolling back: " + $errMsg + [Environment]::NewLine)
        try {
            if ($taskNewStartAttempted) {
                Write-Utf8NoBom $taskStopMarker 'rollback in progress'
                $prevPreference = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
                try {
                    $rollbackStatus = & $taskNewRuntime $taskNewAssembly status --config $taskNewConfig 2>$null
                    $rollbackPid = if ($LASTEXITCODE -eq 0 -and $rollbackStatus) { ($rollbackStatus | ConvertFrom-Json).pid }
                    & $taskNewRuntime $taskNewAssembly stop --config $taskNewConfig 2>$null | Out-Null
                    if ($rollbackPid) {
                        $rollbackProcess = Get-Process -Id $rollbackPid -ErrorAction SilentlyContinue
                        if ($rollbackProcess -and !$rollbackProcess.WaitForExit(10000)) { throw 'New service did not stop for rollback' }
                    }
                } finally { $ErrorActionPreference = $prevPreference }
            }
            if ($taskOldMoved -and (Test-Path -LiteralPath $taskPlugin)) {
                $failedDir = Join-Path $taskBackupRoot 'failed-new-plugin'
                Move-DirectoryWithRetry $taskPlugin $failedDir
            }
            if (Test-Path -LiteralPath $taskBackupPlugin) {
                Move-DirectoryWithRetry $taskBackupPlugin $taskPlugin
            }
            if (Test-Path -LiteralPath $taskBackupInst -PathType Leaf) { Copy-Item -LiteralPath $taskBackupInst -Destination $taskInstPath -Force }
            if (Test-Path -LiteralPath $taskStopMarker) { Remove-Item -LiteralPath $taskStopMarker -Force }
            $taskServiceLogs = Join-Path $taskData 'service'
            New-Item -ItemType Directory -Path $taskServiceLogs -Force | Out-Null
            $rbArgs = @(('"' + $taskOldAssembly + '"'), 'ensure', '--config', ('"' + $taskOldApprovalPath + '"'))
            $rbProc = Start-Process -FilePath $taskOldRuntime -ArgumentList $rbArgs -WorkingDirectory $taskPlugin -WindowStyle Hidden -RedirectStandardOutput (Join-Path $taskServiceLogs 'rollback.stdout.log') -RedirectStandardError (Join-Path $taskServiceLogs 'rollback.stderr.log') -PassThru
            try {
                if (!$rbProc.WaitForExit(30000)) {
                    try { $rbProc.Kill() } catch {}
                    throw 'Previous approval service startup timed out'
                }
                if ($null -ne $rbProc.ExitCode -and $rbProc.ExitCode -ne 0) { throw 'Previous approval service could not restart' }
            } finally { $rbProc.Dispose() }
            $rollbackHealth = & $taskOldRuntime $taskOldAssembly status --config $taskOldApprovalPath | ConvertFrom-Json
            if ($LASTEXITCODE -ne 0 -or $rollbackHealth.status -ne 'running') { throw 'Previous approval service failed its rollback health check' }
            $script:TaskRolledBack = $true
        } catch {
            Add-Content -LiteralPath $taskErrorLog -Value $_.Exception.Message
            throw "Update failed: $errMsg. Automatic rollback failed: $($_.Exception.Message). Backup: $taskBackupRoot"
        }
        throw
    }

    if (Test-Path -LiteralPath $taskErrorLog) { Remove-Item -LiteralPath $taskErrorLog -Force -ErrorAction SilentlyContinue }
    Write-UpdateStatus 'succeeded' 7 100 ("Updated successfully to v$($taskManifest.version)")

    if ($RelaunchPanel) {
        $panelExe = Join-Path $taskPlugin 'app/GravityGuardian.exe'
        if (Test-Path -LiteralPath $panelExe -PathType Leaf) {
            $panelArgs = @('--plugin-dir', ('"' + $taskPlugin + '"'), '--data-dir', ('"' + $taskData + '"'))
            if ($taskInst -and $taskInst.ContainsKey('geminiRoot') -and ![string]::IsNullOrWhiteSpace([string]$taskInst.geminiRoot)) {
                $panelArgs += @('--gemini-root', ('"' + [string]$taskInst.geminiRoot + '"'))
            }
            Start-Process -FilePath $panelExe -WorkingDirectory (Split-Path $panelExe -Parent) -ArgumentList $panelArgs | Out-Null
        }
    }

    @{ ok = $true; version = [string]$taskManifest.version; distribution = $taskDistribution; pluginDirectory = $taskPlugin } | ConvertTo-Json -Compress
} finally {
    Remove-Item -LiteralPath $taskExtractDir -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $taskStageDir -Recurse -Force -ErrorAction SilentlyContinue
}
} catch {
    $outerErr = $_.Exception.Message
    Write-UpdateLog ("FATAL: $outerErr")
    try {
        Write-Utf8NoBom $taskErrorLog ("[" + [DateTime]::UtcNow.ToString('O') + "] " + $outerErr + [Environment]::NewLine)
    } catch {}
    Write-UpdateStatus 'failed' 0 0 'Update did not complete' $outerErr
    if ($RelaunchPanel -and [string]::IsNullOrWhiteSpace($PSBoundParameters['StatusFile'])) {
        try {
            $fallbackPanel = Join-Path $taskPlugin 'app/GravityGuardian.exe'
            $portablePanel = Join-Path (Split-Path $taskPlugin -Parent) 'GravityGuardian.exe'
            if (Test-Path -LiteralPath $portablePanel -PathType Leaf) {
                Start-Process -FilePath $portablePanel -WorkingDirectory (Split-Path $portablePanel -Parent) | Out-Null
            } elseif (Test-Path -LiteralPath $fallbackPanel -PathType Leaf) {
                Start-Process -FilePath $fallbackPanel -WorkingDirectory (Split-Path $fallbackPanel -Parent) -ArgumentList @('--plugin-dir', ('"' + $taskPlugin + '"'), '--data-dir', ('"' + $taskData + '"')) | Out-Null
            }
        } catch {}
    }
    throw
}
