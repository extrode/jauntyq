#!/usr/bin/env bash
# Removes the scratch left on mb1 by the 2026-12-10 work on scripts/mutation-weekly.sh: the
# --since probe worktree and its log, and the copies the tests ran from; and by the 0.8.1
# pre-tag test run: its worktree and the bundle it came from. Run on mb1, after dev is pushed
# (the release-check worktree is refused until its commit is in origin/dev).
#
#   scripts/cleanup/mb1-mutation-weekly-scratch-2026-12-10.sh                          dry run
#   scripts/cleanup/mb1-mutation-weekly-scratch-2026-12-10.sh -e --delete-scratch       acts
set -euo pipefail

execute=0; delete=0
for a in "$@"; do
  case "$a" in
    -e|--execute) execute=1 ;;
    --delete-scratch) delete=1 ;;
    *) echo "usage: $0 [-e|--execute --delete-scratch]" >&2; exit 2 ;;
  esac
done
act=0; [ $execute = 1 ] && [ $delete = 1 ] && act=1
[ $execute = 1 ] && [ $delete = 0 ] && echo "note: -e without --delete-scratch deletes nothing"
[ "$(uname)" = Darwin ] || { echo "refuse: run this on mb1 (macOS)" >&2; exit 1; }

repo=$HOME/Developer/extrode.com/jauntyq
failed=0
git -C "$repo" fetch -q origin dev || echo "note: fetch failed; origin/dev may be stale"

echo "1. probe worktrees"
for wt in "$repo/.worktrees/mw-since-probe" "$repo/.worktrees/rel-0.8.1-check"; do
  if ! git -C "$repo" worktree list --porcelain | grep -qx "worktree $wt"; then
    echo "skip:  $wt is not a worktree of $repo"
  elif [ ! -d "$wt" ]; then
    echo "  $wt is gone but still registered"
    if [ $act = 1 ]; then git -C "$repo" worktree prune && echo "  pruned" || failed=1; fi
  elif git -C "$wt" symbolic-ref -q HEAD >/dev/null \
       || ! git -C "$repo" merge-base --is-ancestor "$(git -C "$wt" rev-parse HEAD)" origin/dev; then
    echo "refuse: $wt is on a branch or holds commits not in origin/dev. Left alone."
    failed=1
  elif [ -n "$(git -C "$wt" status --porcelain)" ]; then
    echo "refuse: $wt has changes or untracked files git does not ignore:"
    git -C "$wt" status --porcelain | sed -n '1,20p'
    failed=1
  else
    echo "  detached at $(git -C "$wt" rev-parse --short HEAD), in origin/dev, clean; ignored entries go with it:"
    git -C "$wt" status --porcelain --ignored | sed -n '1,20p'
    if [ $act = 1 ]; then
      if git -C "$repo" worktree remove "$wt"; then echo "  removed"; else echo "  remove refused. Left alone."; failed=1; fi
    fi
  fi
done

echo "2. scratch outside the repo"
for p in "$HOME/tmp/mw-test" "$HOME/tmp/ccc-test" "$HOME/tmp/mw-since-probe.log" "$HOME/tmp/rel-0.8.1.bundle"; do
  if [ ! -e "$p" ]; then echo "skip:  $p is gone"; continue; fi
  d=$p; [ -d "$d" ] || d=$(dirname "$p")
  if [ -e "$p/.git" ] || git -C "$d" rev-parse --is-inside-work-tree >/dev/null 2>&1; then
    echo "refuse: $p is a git repository or inside one. Left alone."; failed=1; continue
  fi
  echo "  $p ($(find "$p" -type f | wc -l | tr -d ' ') files, $(du -sh "$p" | cut -f1))"
  if [ $act = 1 ]; then
    if rm -rf "$p"; then echo "  removed"; else echo "  remove failed"; failed=1; fi
  fi
done

echo "remaining:"
git -C "$repo" worktree list
ls -d "$HOME/tmp/mw-test" "$HOME/tmp/ccc-test" "$HOME/tmp/mw-since-probe.log" "$HOME/tmp/rel-0.8.1.bundle" 2>/dev/null || echo "  no scratch left in ~/tmp"
[ $act = 1 ] || echo "Dry run: nothing was changed."
if [ $act = 1 ] && [ $failed = 1 ]; then exit 1; fi
