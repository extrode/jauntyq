# Produced 2026-12-10 by the review fix of 6e7445b..5ba585f (fix/review-2026-12-10-1). Not run by
# the agent: the user runs it.
#   1. Deletes ../probe-results-review1210, a test-results folder a codegen worker wrote next to
#      the repo (outside any git repository) while probing; its own delete was blocked.
# Dry run by default; -Execute (or -e) acts; deleting the folder also needs -DeleteProbeResults.
#   pwsh -NoProfile scripts/cleanup/review-2026-12-10.ps1
#   pwsh -NoProfile scripts/cleanup/review-2026-12-10.ps1 -e -DeleteProbeResults
param([Alias('e')][switch]$Execute, [switch]$DeleteProbeResults)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$repo = (git rev-parse --show-toplevel).Trim()
Set-Location $repo

$current = (git rev-parse --abbrev-ref HEAD).Trim()
if ($current -ne 'dev') {
    Write-Host "refuse: run from dev (on '$current')."
    exit 1
}
$mode = if ($Execute) { 'EXECUTE' } else { 'DRY RUN' }
Write-Host "== $mode =="
$failed = $false

Write-Host ''
Write-Host '1. Probe results outside the repo (needs -DeleteProbeResults)'
$target = Join-Path (Split-Path $repo -Parent) 'probe-results-review1210'
if (-not (Test-Path -LiteralPath $target)) {
    Write-Host "skip:  $target no longer exists"
} else {
    git -C $target rev-parse --show-toplevel > $null 2>&1
    if ($LASTEXITCODE -eq 0) {
        Write-Host "refuse: $target is inside a git work tree. Left alone."
        $failed = $true
    } elseif (Get-ChildItem -LiteralPath $target -Recurse -File -Force | Where-Object { $_.Extension -ne '.trx' }) {
        Write-Host "refuse: $target holds files other than .trx test results. Left alone."
        $failed = $true
    } elseif ($Execute -and $DeleteProbeResults) {
        Remove-Item -LiteralPath $target -Recurse -Force
        Write-Host "deleted: $target"
    } else {
        Write-Host "would delete: $target"
        Get-ChildItem -LiteralPath $target -Recurse -File -Force | ForEach-Object { Write-Host "  $($_.FullName)" }
    }
}

Write-Host ''
Write-Host '== remaining =='
if (Test-Path -LiteralPath $target) { Write-Host "present: $target" } else { Write-Host "gone:    $target" }
if ($Execute -and $failed) { exit 1 }
