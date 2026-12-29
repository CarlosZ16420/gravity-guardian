[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$sandbox = Join-Path (Split-Path $PSScriptRoot -Parent) ('.local/update-safety/' + [guid]::NewGuid().ToString('N'))
$plugin = Join-Path $sandbox 'plugin'
$backup = Join-Path $sandbox 'replaced-plugin'
$data = Join-Path $sandbox 'data'
$locked = Join-Path $plugin 'scripts/locked.dll'
New-Item -ItemType Directory -Path (Split-Path $locked -Parent) -Force | Out-Null
try {
    [IO.File]::WriteAllText($locked, 'old')
    $hash = (Get-FileHash -LiteralPath $locked).Hash
    # Exercise the real entry point without depending on the runner's open sessions.
    function Get-Process([string[]]$Name) {
        if ($Name -contains 'agy') { [pscustomobject]@{ Id = 12345; ProcessName = 'agy' } }
    }
    $failure = ''
    try {
        . (Join-Path $PSScriptRoot 'Apply-Update.ps1') -PluginDirectory $plugin -DataDirectory $data -PackageZip $locked -ExpectedSha256 $hash -ProcessWaitSeconds 0
    } catch { $failure = $_.Exception.Message }
    if ($failure -notlike '*agy*12345*') { throw "Expected agy to block extraction, got: $failure" }
    Remove-Item Function:Get-Process
    $failure = ''
    try { Wait-UpdateDirectoryIdle $PSHOME -SkipHosts -TimeoutSeconds 0 } catch { $failure = $_.Exception.Message }
    if ($failure -notlike "*($PID)*" -and $failure -notlike '*blocked by running processes*') { throw 'Missed running executable under target directory' }
    Wait-UpdateDirectoryIdle $plugin -SkipHosts -TimeoutSeconds 0

    $handle = [IO.File]::OpenRead($locked)
    try {
        $failure = ''
        try { Move-DirectoryWithRetry $plugin $backup 1 } catch { $failure = $_.Exception.Message }
        if (!$failure -or (Test-Path -LiteralPath $backup) -or !(Test-Path -LiteralPath $locked)) {
            throw 'Locked tree was partially moved'
        }
    } finally { $handle.Dispose() }
    Move-DirectoryWithRetry $plugin $backup 1
    New-Item -ItemType Directory -Path $plugin | Out-Null
    $failure = ''
    try { Move-DirectoryWithRetry $backup $plugin 1 } catch { $failure = $_.Exception.Message }
    if (!$failure -or !(Test-Path -LiteralPath $backup) -or (Test-Path -LiteralPath (Join-Path $plugin 'replaced-plugin'))) {
        throw 'Rollback nested the backup into an existing plugin'
    }
    [IO.Directory]::Delete($plugin)
    Move-DirectoryWithRetry $backup $plugin 1
    if ((Get-FileHash -LiteralPath $locked).Hash -ne $hash) { throw 'Rollback changed file contents' }
    Write-Host "PASS update host checks, locked tree and rollback destination ($($PSVersionTable.PSVersion))"
} finally {
    Remove-Item -LiteralPath $sandbox -Recurse -Force
}
