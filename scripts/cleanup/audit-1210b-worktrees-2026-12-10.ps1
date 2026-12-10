# Produced 2026-12-10 by audit round 2026-12-10b. Not run by the agent: the user runs it.
#   1. Removes the four worktrees the round used, once each branch is merged into dev and its
#      tree is clean: .worktrees/fix-audit-1210b-{each-names,cli,schema-diff} and
#      .worktrees/worker-aud1210b-fix-schema-diff (a worker worktree whose own removal failed).
#      Branches are kept; deleting them is the user's call.
# Dry run by default; -Execute (or -e) acts.
#   pwsh -NoProfile scripts/cleanup/audit-1210b-worktrees-2026-12-10.ps1
#   pwsh -NoProfile scripts/cleanup/audit-1210b-worktrees-2026-12-10.ps1 -e
param([Alias('e')][switch]$Execute)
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
Write-Host '1. Audit-round worktrees'
$names = @('fix-audit-1210b-each-names', 'fix-audit-1210b-cli', 'fix-audit-1210b-schema-diff', 'worker-aud1210b-fix-schema-diff')
foreach ($name in $names) {
    $path = Join-Path $repo ".worktrees/$name"
    if (-not (Test-Path -LiteralPath $path)) {
        Write-Host "skip:  $path no longer exists"
        continue
    }
    $registered = (git worktree list --porcelain) -match [regex]::Escape(($path -replace '\\', '/'))
    $head = (git -C $path rev-parse HEAD 2>$null)
    if ($registered -and $head) {
        git merge-base --is-ancestor $head dev
        if ($LASTEXITCODE -ne 0) {
            Write-Host "refuse: $path HEAD $head is not merged into dev. Left alone."
            $failed = $true
            continue
        }
        if (git -C $path status --porcelain) {
            Write-Host "refuse: $path has uncommitted changes. Left alone."
            $failed = $true
            continue
        }
        if ($Execute) {
            git worktree remove $path
            if ($LASTEXITCODE -ne 0) { Write-Host "failed: git worktree remove $path"; $failed = $true; continue }
            Write-Host "removed: $path"
        } else {
            Write-Host "would remove (git worktree remove): $path"
        }
    } else {
        if (Get-ChildItem -LiteralPath $path -Force | Where-Object { $_.Name -ne '.git' } | Select-Object -First 1) {
            Write-Host "refuse: $path is not a registered worktree and is not empty. Left alone."
            $failed = $true
            continue
        }
        if ($Execute) {
            Remove-Item -LiteralPath $path -Recurse -Force
            git worktree prune
            Write-Host "deleted leftover dir: $path"
        } else {
            Write-Host "would delete leftover dir and prune: $path"
        }
    }
}

if ($failed) { exit 1 }
exit 0
