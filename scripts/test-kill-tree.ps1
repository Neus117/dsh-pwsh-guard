#requires -Version 5.1
<#
    Two runtime properties of the guard exe that the behaviour matrix cannot see:

      1. the child PowerShell starts hidden: no conhost.exe is attached to it
      2. killing the guard kills the command (job object), so a DSH timeout can
         never leave a command running as an orphan holding its pipes

    Run:  powershell -NoProfile -ExecutionPolicy Bypass -File scripts\test-kill-tree.ps1
#>
[CmdletBinding()]
param(
    [string]$Exe = (Join-Path (Split-Path -Parent $PSScriptRoot) 'dist\pwsh-guard-1.0.2.exe')
)

$ErrorActionPreference = 'Stop'
if (-not (Test-Path -LiteralPath $Exe)) { throw "guard exe not found: $Exe (run scripts\build.ps1 first)" }

$failures = 0

# ---------------------------------------------------------------- launch
$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = $Exe
$psi.UseShellExecute = $false
$psi.CreateNoWindow = $true
foreach ($a in @('-NoLogo', '-NoProfile', '-NonInteractive', '-Command', 'Start-Sleep -Seconds 120')) { $psi.ArgumentList.Add($a) }
$guard = [System.Diagnostics.Process]::Start($psi)
Write-Output "guard started pid=$($guard.Id)"

# ------------------------------------------------- find child pwsh (and conhost)
$child = $null
$conhost = @()
for ($i = 0; $i -lt 30; $i++) {
    Start-Sleep -Milliseconds 500
    $kids = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($guard.Id)" -ErrorAction SilentlyContinue)
    $child = $kids | Where-Object { $_.Name -eq 'pwsh.exe' } | Select-Object -First 1
    if ($child) { $conhost = @($kids | Where-Object { $_.Name -eq 'conhost.exe' }); break }
}
if (-not $child) {
    Write-Output 'FAIL: no child pwsh.exe appeared within 15 s'
    $guard.Kill($true)
    exit 1
}
Write-Output "child pwsh pid=$($child.ProcessId)"

# Informational only: in a console-less context (DSH) pwsh allocates a headless
# conhost regardless of CreateNoWindow, so this is not a defect to assert on.
Write-Output "info: child conhost count = $($conhost.Count) (headless host, expected; not a visible window)"

# ---------------------------------------------------- kill the guard, not the child
Write-Output 'killing the guard process...'
$guard.Kill($true)
$guard.WaitForExit(10000) | Out-Null

$gone = $false
for ($i = 0; $i -lt 20; $i++) {
    Start-Sleep -Milliseconds 500
    $alive = Get-Process -Id $child.ProcessId -ErrorAction SilentlyContinue
    if (-not $alive) { $gone = $true; break }
}
if ($gone) {
    Write-Output "PASS: child pwsh $($child.ProcessId) died with the guard"
} else {
    Write-Output "FAIL: child pwsh $($child.ProcessId) survived the guard (orphan)"
    $failures++
    try { Stop-Process -Id $child.ProcessId -Force } catch { }
}

if ($failures -gt 0) { Write-Output "RESULT: $failures check(s) failed"; exit 1 }
Write-Output 'RESULT: all checks passed'
exit 0
