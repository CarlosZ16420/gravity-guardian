# Run in an isolated Windows session. Only signed-off release ZIPs are used as installation inputs.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PreviousDirectory,
    [Parameter(Mandatory)][string]$CandidateDirectory,
    [string[]]$Types = @('standalone','lite','portable'),
    [switch]$ExercisePanel,
    [switch]$Rehearse
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Review-Mode.ps1')
. (Join-Path $PSScriptRoot 'Portable.ps1')
$previous = (Resolve-Path $PreviousDirectory).Path
$feed = (Resolve-Path $CandidateDirectory).Path
$root = Join-Path (Split-Path $PSScriptRoot) ('.local/m-' + [guid]::NewGuid().ToString('N').Substring(0,8))
Write-Host "Upgrade evidence: $root"
function Get-Package($dir,$type) {
    $suffix = if ($type -eq 'standalone') { '' } else { '-'+$type }
    $files = @(Get-ChildItem -LiteralPath $dir -Filter '*.zip' | Where-Object Name -Match ("^gravity-guardian-\d+\.\d+\.\d+"+$suffix+'-windows-x64.zip$'))
    if ($files.Count -ne 1) { throw "Missing or ambiguous $type package" }
    $file = $files[0]
    $sha = (Get-FileHash -LiteralPath $file.FullName).Hash
    if (!(Select-String -LiteralPath (Join-Path $dir 'checksums.sha256') -Pattern ("^"+$sha+'\s+\*?'+[regex]::Escape($file.Name)+'$'))) { throw 'Release hash mismatch' }
    $null = $file.Name -match '(\d+\.\d+\.\d+)'
    @{zip=$file.FullName; sha=$sha; version=$Matches[1]}
}
function Expand-Release($package,$dir) {
    [IO.Compression.ZipFile]::ExtractToDirectory($package.zip,$dir)
    (Get-ChildItem -LiteralPath $dir -Directory | Select-Object -First 1).FullName
}
function Assert-Service($version) {
    $runtime = Resolve-ApprovalRuntime $plugin -Installed
    $status = & $runtime (Join-Path $plugin 'scripts/gravity-guardian.dll') status --config $config | ConvertFrom-Json
    if ($LASTEXITCODE -or $status.version -cne $version -or $status.status -cne 'running') { throw "Service mismatch, expected $version" }
    if ((Get-FileHash $sentinel).Hash -ne $logHash -or (Test-Path (Join-Path $data 'uninstalled')) -or
        (Test-Path (Join-Path $plugin 'replaced-plugin'))) { throw 'Damaged update state' }
    & (Join-Path $PSScriptRoot 'Test-Hooks.ps1') -PluginDirectory $registration | Out-Null
}
function Invoke-WorkerScript($scriptPath,[switch]$Crash) {
    $psi = [Diagnostics.ProcessStartInfo]::new('powershell.exe')
    $psi.UseShellExecute=$false
    $psi.CreateNoWindow=$true
    [void]$psi.Environment.Remove('PSModulePath')
    foreach ($arg in @('-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-File',$scriptPath,
        '-PackageZip',$new.zip,'-ExpectedSha256',$new.sha,'-PluginDirectory',$plugin,'-DataDirectory',$data)) { $psi.ArgumentList.Add($arg) }
    $p=[Diagnostics.Process]::Start($psi)
    if (!$p.WaitForExit(180000)) { $p.Kill(); throw 'Update timeout' }
    if ($Crash) {
        if ($p.ExitCode -ne 77) { throw "Missed interruption: $($p.ExitCode)" }
    } elseif ($p.ExitCode) { throw "Update failed: $([IO.File]::ReadAllText((Join-Path $data 'updates/last-update.log')))" }
}
function Close-TestPanels {
    Get-Process -Name GravityGuardian,updater-ui -ErrorAction SilentlyContinue | Where-Object {
        $_.Path -and $_.Path.StartsWith($case+'\',[StringComparison]::OrdinalIgnoreCase)
    } | ForEach-Object { $_.Kill(); [void]$_.WaitForExit(5000) }
}
if ($ExercisePanel -and ((Get-Process -Name GravityGuardian,Antigravity,Orca,agy -ErrorAction SilentlyContinue) -or
    (Get-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -ErrorAction SilentlyContinue).GravityGuardian)) {
    throw 'Use a session without active hosts, panel or autostart registration'
}
foreach ($type in $Types) {
    $old=Get-Package $previous $type
    $new=Get-Package $feed $type
    if ([version]$old.version -ge [version]$new.version) { throw 'Expected an older source package' }
    $case=Join-Path $root $type
    $gemini=Join-Path $case 'test profile/.gemini'
    $registration=Join-Path $gemini 'config/plugins/gravity-guardian'
    New-Item -ItemType Directory -Path (Join-Path $gemini 'config') -Force | Out-Null
    @{userSettings=@{permissionPreset='AGENT_PERMISSION_PRESET_DEFAULT';enableTerminalSandbox=$true};sidecars=@{}} |
        ConvertTo-Json -Depth 6 | Set-Utf8NoBom -LiteralPath (Join-Path $gemini 'config/config.json')
    $src=Expand-Release $old (Join-Path $case 'old')
    $candidate=Expand-Release $new (Join-Path $case 'new')
    $hostFixture=Join-Path $case 'inactive-host.exe'
    Copy-Item -LiteralPath $env:ComSpec -Destination $hostFixture
    $portable=$type -eq 'portable'
    if ($portable) {
        $layout=Get-PortableLayout $src
        $plugin=$layout.app
        $config=$layout.config
        $data=$layout.data
        $panel=Join-Path $src 'GravityGuardian.exe'
        $candidate=Join-Path $candidate 'app'
        & (Join-Path $plugin 'scripts/Install.ps1') -GeminiRoot $gemini -AntigravityPath $hostFixture | Out-Null
    } else {
        $plugin=$registration
        $config=Join-Path $plugin 'approval.json'
        $data=Join-Path $case 'data'
        $panel=Join-Path $plugin 'app/GravityGuardian.exe'
        & (Join-Path $src 'scripts/Install.ps1') -GeminiRoot $gemini -DataDirectory $data -AntigravityPath $hostFixture | Out-Null
    }
    try {
        $sentinel=Join-Path $data 'logs/preserve.txt'
        New-Item -ItemType Directory -Force -Path (Split-Path $sentinel) | Out-Null
        [IO.File]::WriteAllText($sentinel,'history')
        $logHash=(Get-FileHash $sentinel).Hash
        Assert-Service $old.version
        $workerScripts=Join-Path $candidate 'scripts'
        if ($Rehearse) { $workerScripts=$PSScriptRoot }
        $apply=Join-Path $workerScripts 'Apply-Update.ps1'
        $fault=Join-Path $case 'fault'
        New-Item -ItemType Directory -Path $fault | Out-Null
        foreach ($name in 'Review-Mode.ps1','Portable.ps1','Apply-Update.ps1') {
            Copy-Item -LiteralPath (Join-Path $workerScripts $name) -Destination $fault
        }
        $file=Join-Path $fault $(if ($portable) {'Portable.ps1'} else {'Apply-Update.ps1'})
        $source=[IO.File]::ReadAllText($file)
        $gate=if ($portable) { 'if ($status.version -cne $package.version' } else { 'if ($taskStatusJson.status -ne' }
        if (!$source.Contains($gate)) { throw 'Missing health gate' }
        $before=@(Get-FileHash -LiteralPath $panel,$config,(Join-Path $data 'installation.json') | ForEach-Object Hash)
        [IO.File]::WriteAllText($file,$source.Replace($gate,"throw 'forced health failure'"+[Environment]::NewLine+$gate))
        $failure=''
        try { & (Join-Path $fault 'Apply-Update.ps1') -PackageZip $new.zip -ExpectedSha256 $new.sha -PluginDirectory $plugin -DataDirectory $data | Out-Null }
        catch { $failure=$_.Exception.Message }
        if ($failure -ne 'forced health failure') { throw "Fault test: $failure" }
        Assert-Service $old.version
        if (Compare-Object $before @(Get-FileHash -LiteralPath $panel,$config,(Join-Path $data 'installation.json') | ForEach-Object Hash)) { throw 'Rollback changed panel/config/installation' }
        Write-Host "PASS $type $($old.version) health failure rollback"
        $gate=if ($portable) { 'Move-DirectoryWithRetry (Join-Path $stage' } else { 'Move-DirectoryWithRetry $taskStageDir $taskPlugin' }
        if (!$source.Contains($gate)) { throw 'Missing switch point' }
        [IO.File]::WriteAllText($file,$source.Replace($gate,'[Environment]::Exit(77)'+[Environment]::NewLine+$gate))
        Invoke-WorkerScript (Join-Path $fault 'Apply-Update.ps1') -Crash
        if (Test-Path $plugin) { throw 'Expected interruption between renames' }
        if ($portable) { & $apply -RecoverPortable -DataDirectory $data -PluginDirectory $plugin }
        else { & $apply -RecoverInstalled -DataDirectory $data -PluginDirectory $plugin }
        Assert-Service $old.version
        Write-Host "PASS $type $($old.version) interrupted rename recovery"
        if ($ExercisePanel) {
            if (!(Test-Path (Join-Path $feed 'release-manifest.json'))) { throw 'Local feed is missing' }
            Write-PortableJson (Join-Path $plugin 'update-config.json') @{localFeedDirectory=$feed;manifestAsset='release-manifest.json'}
            $statusPath=Join-Path $data 'updates/update-status.json'
            $start=Get-Date
            $p=Start-Process -FilePath $panel -WorkingDirectory (Split-Path $panel) -WindowStyle Hidden -PassThru -ArgumentList @('--minimized','--plugin-dir',('"' + $plugin + '"'),'--data-dir',('"' + $data + '"'),'--gemini-root',('"' + $gemini + '"'),'--local-feed',('"' + $feed + '"'))
            try {
                $deadline=$start.AddSeconds(150)
                do {
                    Start-Sleep -Milliseconds 500
                    $state=Read-PortableJson $statusPath
                } until (($state.targetVersion -eq $new.version -and (Get-Item $statusPath).LastWriteTime -gt $start -and $state.state -in 'failed','succeeded') -or (Get-Date) -gt $deadline)
                if ($state.targetVersion -ne $new.version -or $state.state -notin 'failed','succeeded' -or (Get-Item $statusPath).LastWriteTime -le $start) { throw 'Old panel never completed its update attempt' }
                if (!$p.WaitForExit(20000)) { throw 'Source panel did not exit' }
                Write-Host "OLD PANEL $type $($old.version) $($state.state) $($state.message) exit=$($p.ExitCode)"
                if ($state.state -eq 'succeeded') {
                    if ($p.ExitCode -ne 0) { throw 'Panel crashed during upgrade' }
                    $until=(Get-Date).AddSeconds(20)
                    do {
                        Start-Sleep -Milliseconds 500
                        $reopened=@(Get-Process -Name GravityGuardian -ErrorAction SilentlyContinue | Where-Object { $_.Path -ieq $panel -and $_.Id -ne $p.Id })
                    } until ($reopened.Count -or (Get-Date) -gt $until)
                    if (!$reopened.Count) { throw 'Updated panel was not relaunched' }
                    Write-Host 'PASS panel exit code zero and automatic relaunch'
                } elseif ($old.version -notin '0.6.12','0.6.13' -or $state.stepIndex -ne 0 -or $state.percent -ne 5) {
                    throw "Unexpected automatic update failure: $($state.detail)"
                }
            } finally { Close-TestPanels }
            if ($state.state -eq 'failed') { Assert-Service $old.version }
        }
        if (!$ExercisePanel -or $state.state -eq 'failed') { Invoke-WorkerScript $apply }
        Assert-Service $new.version
        Write-Host "PASS $type $($old.version) -> $($new.version) service, hooks and history"
    } finally {
        if ($ExercisePanel) { Close-TestPanels }
        if (Test-Path $config) {
            [IO.File]::WriteAllText((Join-Path $data 'uninstalled'),'test cleanup')
            & (Resolve-ApprovalRuntime $plugin -Installed) (Join-Path $plugin 'scripts/gravity-guardian.dll') stop --config $config | Out-Null
        }
    }
}
