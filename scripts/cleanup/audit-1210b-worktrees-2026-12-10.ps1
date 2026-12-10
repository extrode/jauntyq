# Produced 2026-12-10 by audit round 2026-12-10b. Not run by the agent: the user runs it.
#   1. Removes the worktrees the round used: .worktrees/fix-audit-1210b-{each-names,cli,schema-diff}.
#      `git worktree remove` (never --force) refuses a dirty tree; the branches and their commits stay.
#   2. Deletes .worktrees/worker-aud1210b-fix-schema-diff, an unregistered copy a worker run left in
#      .worktrees/. Checked at run time: untracked, not a registered worktree, no .git of its own.
#      Nothing checks that its files exist elsewhere: read the listing the dry run prints first.
# Dry run by default; -Execute (or -e) acts; section 2 also needs -DeleteWorkerLeftover.
#   pwsh -NoProfile scripts/cleanup/audit-1210b-worktrees-2026-12-10.ps1
#   pwsh -NoProfile scripts/cleanup/audit-1210b-worktrees-2026-12-10.ps1 -e
#   pwsh -NoProfile scripts/cleanup/audit-1210b-worktrees-2026-12-10.ps1 -e -DeleteWorkerLeftover
param([Alias('e')][switch]$Execute, [switch]$DeleteWorkerLeftover)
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

function Test-RegisteredWorktree([string]$fullPath) {
    $want = 'worktree ' + ($fullPath -replace '\\', '/')
    foreach ($line in (git worktree list --porcelain)) {
        if ([string]::Equals($line, $want, [StringComparison]::OrdinalIgnoreCase)) { return $true }
    }
    return $false
}

Write-Host ''
Write-Host '1. Audit-round worktrees'
foreach ($name in @('fix-audit-1210b-each-names', 'fix-audit-1210b-cli', 'fix-audit-1210b-schema-diff')) {
    $path = Join-Path $repo ".worktrees/$name"
    if (-not (Test-Path -LiteralPath $path)) {
        Write-Host "skip:  $path no longer exists"
        continue
    }
    if (-not (Test-RegisteredWorktree $path) -or -not (Test-Path -LiteralPath (Join-Path $path '.git'))) {
        Write-Host "refuse: $path is not a registered worktree. Left alone."
        $failed = $true
        continue
    }
    $ignored = @(git -C $path status --porcelain --ignored | Where-Object { $_ -like '!! *' })
    Write-Host "       $path holds $($ignored.Count) ignored path(s), removed with it:"
    $ignored | Select-Object -First 10 | ForEach-Object { Write-Host "         $_" }
    if ($Execute) {
        git worktree remove $path
        if ($LASTEXITCODE -ne 0) { Write-Host "  refused by git (dirty or locked). Left alone."; $failed = $true; continue }
        Write-Host "removed: $path"
    } else {
        Write-Host "would remove (git worktree remove): $path"
    }
}

Write-Host ''
Write-Host '2. Landed worker leftover (needs -DeleteWorkerLeftover)'
$rel = '.worktrees/worker-aud1210b-fix-schema-diff'
$path = Join-Path $repo $rel
if (-not (Test-Path -LiteralPath $path)) {
    Write-Host "skip:  $path no longer exists"
} else {
    git ls-files --error-unmatch -- $rel > $null 2>&1
    if ($LASTEXITCODE -eq 0) {
        Write-Host "refuse: $rel is tracked by git. Propose it as a commit instead. Left alone."
        $failed = $true
    } elseif ((Test-RegisteredWorktree $path) -or (Test-Path -LiteralPath (Join-Path $path '.git'))) {
        Write-Host "refuse: $path is a worktree; use git worktree remove. Left alone."
        $failed = $true
    } else {
        $files = @(Get-ChildItem -LiteralPath $path -Recurse -File -Force)
        Write-Host "       $($files.Count) file(s); top level:"
        Get-ChildItem -LiteralPath $path -Force | ForEach-Object { Write-Host "         $($_.Name)" }
        if ($Execute -and $DeleteWorkerLeftover) {
            Remove-Item -LiteralPath $path -Recurse -Force
            Write-Host "deleted: $path"
        } else {
            Write-Host "would delete: $path"
        }
    }
}

Write-Host ''
if ($Execute) { git worktree prune }
Write-Host 'Remaining worktrees:'
git worktree list

if ($Execute -and $failed) { exit 1 }
exit 0
