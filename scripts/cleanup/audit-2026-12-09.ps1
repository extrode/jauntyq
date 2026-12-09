# Produced 2026-12-10 by the core audit of 2026-12-09 (fix/audit-2026-12-09,
# fix/review-2026-12-10-1, docs/session-2026-12-09). Not run by the agent: the user runs it.
#   1. Removes the docs/session-2026-12-09 worktrees in jauntyq and jauntyq-premium.
#   2. With -DeleteUntracked: deletes leftover untracked directories and files (worker
#      worktree folders whose removal failed, a grep crash dump, a worker log).
#   3. Deletes the merged work branches with git branch -d (never -D; git refuses an
#      unmerged branch).
# Dry run by default; -Execute (or -e) acts; deleting untracked files also needs -DeleteUntracked.
#   pwsh -NoProfile scripts/cleanup/audit-2026-12-09.ps1
#   pwsh -NoProfile scripts/cleanup/audit-2026-12-09.ps1 -e -DeleteUntracked
param([Alias('e')][switch]$Execute, [switch]$DeleteUntracked)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$repo = (git rev-parse --show-toplevel).Trim()
Set-Location $repo
$premium = Join-Path (Split-Path $repo -Parent) 'jauntyq-premium'

$current = (git rev-parse --abbrev-ref HEAD).Trim()
if ($current -ne 'dev') {
    Write-Host "refuse: run from dev (on '$current')."
    exit 1
}
$mode = if ($Execute) { 'EXECUTE' } else { 'DRY RUN' }
Write-Host "== $mode =="
$failed = $false

function Remove-Worktree($root, $rel) {
    $path = Join-Path $root $rel
    $registered = (git -C $root worktree list --porcelain) -contains "worktree $($path -replace '\\', '/')"
    if (-not $registered) {
        Write-Host "skip:  $root/$rel is not a registered worktree"
        return
    }
    $head = (git -C $path rev-parse HEAD).Trim()
    git -C $root merge-base --is-ancestor $head dev 2>$null
    if ($LASTEXITCODE -ne 0) {
        Write-Host "keep:  $rel has commits not in dev. Left alone."
        $script:failed = $true
    } elseif (git -C $path status --porcelain) {
        Write-Host "keep:  $rel has uncommitted changes. Left alone."
        $script:failed = $true
    } elseif ($Execute) {
        git -C $root worktree remove $path
        if ($LASTEXITCODE -ne 0) { Write-Host '  refused by git. Left alone.'; $script:failed = $true }
        else { Write-Host "removed: $root/$rel" }
    } else {
        Write-Host "would remove: $root/$rel"
    }
}

Write-Host "`n1. Worktrees"
Remove-Worktree $repo '.worktrees/docs-session-2026-12-09'
if (Test-Path $premium) { Remove-Worktree $premium '.worktrees/docs-session-2026-12-09' }
else { Write-Host "skip:  $premium not found" }
if ($Execute) { git worktree prune; if (Test-Path $premium) { git -C $premium worktree prune } }

Write-Host "`n2. Untracked leftovers (needs -DeleteUntracked)"
$untracked = @(
    '.worktrees/fix-review-2026-12-09-1',
    '.worktrees/worker-jq-fix-1209-e1live',
    '.worktrees/e1live-revert.log',
    'src/Extrode.JauntyQ.SqlParser/grep.exe.stackdump'
)
$registeredPaths = (git worktree list --porcelain) | Where-Object { $_ -like 'worktree *' } | ForEach-Object { $_.Substring(9) }
foreach ($rel in $untracked) {
    $path = Join-Path $repo $rel
    if (-not (Test-Path -LiteralPath $path)) { Write-Host "skip:  $rel no longer exists"; continue }
    git ls-files --error-unmatch -- $rel > $null 2>&1
    if ($LASTEXITCODE -eq 0) {
        Write-Host "refuse: $rel is tracked by git. Propose it as a commit instead. Left alone."
        $failed = $true
        continue
    }
    if ($registeredPaths -contains ($path -replace '\\', '/')) {
        Write-Host "refuse: $rel is a registered worktree. Left alone."
        $failed = $true
        continue
    }
    if ($Execute -and $DeleteUntracked) {
        # \\?\ prefix: the e1live folder holds paths past MAX_PATH, which made the worker's own removal fail.
        cmd /c rmdir /s /q "\\?\$path" 2>$null
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath "\\?\$path" -Recurse -Force -ErrorAction SilentlyContinue }
        if (Test-Path -LiteralPath $path) { Write-Host "  failed to delete $rel. Left alone."; $failed = $true }
        else { Write-Host "deleted: $rel" }
    } else {
        Write-Host "would delete: $rel"
    }
}

Write-Host "`n3. Merged branches"
$branches = @(
    'fix/audit-2026-12-09', 'fix/review-2026-12-10-1', 'fix/review-2026-12-09-1',
    'fix/sqlite-extractor-fk-rowid', 'docs/session-2026-12-09',
    'chore/worker-jq-fix-1209-p1', 'chore/worker-jq-fix-1209-p2', 'chore/worker-jq-fix-1209-mig',
    'chore/worker-jq-fix-1209-val', 'chore/worker-jq-fix-1209-ext', 'chore/worker-jq-fix-1209-drv',
    'chore/worker-jq-fix-1209-emit', 'chore/worker-jq-fix-1209-bool', 'chore/worker-jq-fix-1209-result',
    'chore/worker-jq-fix-1209-e1live', 'chore/worker-jq-review-1210'
)
foreach ($b in $branches) {
    if (-not (git rev-parse --verify --quiet "refs/heads/$b")) { Write-Host "skip:  branch $b no longer exists"; continue }
    if ($Execute) {
        git branch -d $b
        if ($LASTEXITCODE -ne 0) { Write-Host "  refused: $b not merged. Left alone."; $failed = $true }
    } else { Write-Host "would delete branch: $b" }
}
if (Test-Path $premium) {
    $b = 'docs/session-2026-12-09'
    if (-not (git -C $premium rev-parse --verify --quiet "refs/heads/$b")) { Write-Host "skip:  premium branch $b no longer exists" }
    elseif ($Execute) {
        git -C $premium branch -d $b
        if ($LASTEXITCODE -ne 0) { Write-Host "  refused: premium $b not merged. Left alone."; $failed = $true }
    } else { Write-Host "would delete premium branch: $b" }
}

Write-Host "`n== remaining =="
git worktree list
git branch --list 'chore/worker-jq-*' 'fix/audit-2026-12-09' 'fix/review-2026-12-*' 'docs/session-2026-12-09'
if ($Execute -and $failed) { exit 1 }
