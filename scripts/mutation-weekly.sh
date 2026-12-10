#!/usr/bin/env bash
# Weekly Stryker run on the Mac offload host (mb1), replacing the GitHub mutation jobs
# (nightly.yml `mutation`, mutation-emitter.yml), which are switched off with the repo variables
# CI_MUTATION_ENABLED=false and CI_MUTATION_EMITTER_ENABLED=false (2026-12-10): nightly hit its
# 4-hour cap Dec 6, 8 and 9, and the emitter shards' Blacksmith runner bills 16 vCPU at 8x.
#
#   scripts/mutation-weekly.sh --install     write and load the launchd agent (Sundays 02:00)
#   scripts/mutation-weekly.sh --uninstall   unload and remove it
#   scripts/mutation-weekly.sh --dry-run     print what a run would do; only fetches
#   scripts/mutation-weekly.sh               run now
#
# A run works in its own worktree (<repo>/.worktrees/mutation-weekly, detached at origin/dev), so
# it never moves the main checkout. Per target it keeps the commit it last mutated in
# <worktree>/tmp/mutation-weekly/last-<target>: a target with a marker runs with
# --since:<marker> (only mutants in code changed since), one without runs in full, and one whose
# marker is HEAD is skipped. A failed or timed-out run leaves its marker alone, so the next week
# retries the same range. Targets whose tests need database engines (Generator, Schema,
# Schema.Extraction, the emitter shards) are skipped while Docker is down, and say so in the log.
# Reports stay where Stryker writes them: tests/<dir>/StrykerOutput/<timestamp>/reports/.
#
# Env: MW_REPO (default: this script's repo), MW_CONCURRENCY (default 8),
#      MW_TIMEOUT (per target, gtimeout syntax, default 4h), MW_REMOTE (default origin),
#      MW_LAUNCH_DIR (default ~/Library/LaunchAgents).
set -euo pipefail

repo=${MW_REPO:-$(cd "$(dirname "$0")/.." && pwd)}
remote=${MW_REMOTE:-origin}
concurrency=${MW_CONCURRENCY:-8}
cap=${MW_TIMEOUT:-4h}
label=com.extrode.jauntyq.mutation-weekly
launch_dir=${MW_LAUNCH_DIR:-$HOME/Library/LaunchAgents}
plist=$launch_dir/$label.plist
wt=$repo/.worktrees/mutation-weekly

# label|test directory|config file ("" = stryker-config.json)|needs database engines
targets=(
  "sqlparser|Extrode.JauntyQ.SqlParser.Tests||no"
  "analysis|Extrode.JauntyQ.Analysis.Tests||no"
  "cli-core|Extrode.JauntyQ.Cli.Tests||no"
  "cli|Extrode.JauntyQ.Cli.Tests|stryker-config.cli.json|no"
  "generator|Extrode.JauntyQ.Generator.Tests||yes"
  "schema-extraction|Extrode.JauntyQ.Schema.Extraction.Tests||yes"
  "schema|Extrode.JauntyQ.Schema.Extraction.Tests|stryker-config.schema.json|yes"
  "emitter-1|Extrode.JauntyQ.Generator.Tests|stryker-config.emitter-1.json|yes"
  "emitter-2|Extrode.JauntyQ.Generator.Tests|stryker-config.emitter-2.json|yes"
  "emitter-3|Extrode.JauntyQ.Generator.Tests|stryker-config.emitter-3.json|yes"
  "emitter-4|Extrode.JauntyQ.Generator.Tests|stryker-config.emitter-4.json|yes"
)

install() {
  mkdir -p "$launch_dir" "$repo/tmp/mutation-weekly"
  # The agent reads the script from origin/dev at run time, so a merged change to the run takes
  # effect the next Sunday, whatever branch the main checkout is on; a change to this plist needs
  # --install again. The script is read through <(...), not piped into bash's stdin, where a child
  # reading stdin would swallow the rest of it, and exec'd so launchd's SIGTERM reaches its trap.
  # ExitTimeOut covers the trap's wait for Stryker (gtimeout -k 30s) and the engine stop before
  # launchd's SIGKILL. launchctl print on mb1 shows an exit timeout of 60 for this agent despite the
  # 120 here (2026-12-10), so the trap is sized to finish within 60.
  cat > "$plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key><string>$label</string>
  <key>ProgramArguments</key>
  <array>
    <string>/bin/bash</string>
    <string>-c</string>
    <string>git -C "\$MW_REPO" fetch -q $remote dev &amp;&amp; exec bash &lt;(git -C "\$MW_REPO" show $remote/dev:scripts/mutation-weekly.sh)</string>
  </array>
  <key>EnvironmentVariables</key>
  <dict>
    <key>MW_REPO</key><string>$repo</string>
    <key>PATH</key><string>$HOME/.dotnet/tools:/usr/local/share/dotnet:/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin</string>
  </dict>
  <key>ExitTimeOut</key><integer>120</integer>
  <key>StartCalendarInterval</key>
  <dict><key>Weekday</key><integer>0</integer><key>Hour</key><integer>2</integer><key>Minute</key><integer>0</integer></dict>
  <key>StandardOutPath</key><string>$repo/tmp/mutation-weekly/launchd.log</string>
  <key>StandardErrorPath</key><string>$repo/tmp/mutation-weekly/launchd.log</string>
</dict>
</plist>
EOF
  launchctl bootout "gui/$(id -u)/$label" 2>/dev/null || true
  launchctl bootstrap "gui/$(id -u)" "$plist"
  echo "installed: $plist (Sundays 02:00; log $repo/tmp/mutation-weekly/launchd.log)"
}

uninstall() {
  launchctl bootout "gui/$(id -u)/$label" 2>/dev/null || true
  rm -f "$plist"
  echo "removed: $plist"
}

dry=0
case "${1:-}" in
  --install) install; exit ;;
  --uninstall) uninstall; exit ;;
  --dry-run) dry=1 ;;
  "") ;;
  *) sed -n 2,25p "$0" | sed 's/^# \{0,1\}//' >&2; exit 2 ;;
esac

lock=$repo/tmp/mutation-weekly/run.lock
started_engines=0
# Order matters: the lock goes last, so a run that starts meanwhile cannot meet a Stryker still
# running or engines about to be removed. jobs -p, not a saved $!, so a signal that lands between
# starting a job and recording its pid still finds it. A job started as its own process group
# (the engine start) is killed as a group and waited out to the last member, so no orphaned
# `docker run` creates a container after --stop has run.
cleanup() {
  local pids p n
  pids=$(jobs -p)
  if [ -n "$pids" ]; then
    for p in $pids; do kill -- -"$p" 2>/dev/null || kill "$p" 2>/dev/null || true; done
    wait $pids 2>/dev/null || true
    for p in $pids; do
      n=0
      while kill -0 -- -"$p" 2>/dev/null && [ $n -lt 50 ]; do sleep 0.2; n=$((n + 1)); done
    done
  fi
  if [ $started_engines = 1 ]; then (cd "$wt" && ./scripts/mutation-engines.sh --stop) || true; fi
  rm -f "$lock/pid"; rmdir "$lock" 2>/dev/null || true
}
take_lock() { mkdir "$lock" 2>/dev/null && echo $$ > "$lock/pid"; }
# A lock without a pid belongs to a run that has made the directory and not yet written the pid,
# unless the directory is over a minute old. One over 3 days old is stale whatever its pid says:
# at the default cap a run ends within 11 x 4h, and a live pid that old was reused, as after a
# reboot that killed the run before its trap.
lock_held() {
  [ -d "$lock" ] || return 1
  if [ -n "$owner" ]; then
    kill -0 "$owner" 2>/dev/null && [ -z "$(find "$lock" -maxdepth 0 -mmin +4320)" ]
    return
  fi
  [ -z "$(find "$lock" -maxdepth 0 -mmin +1)" ]
}
if [ $dry = 0 ]; then
  mkdir -p "$repo/tmp/mutation-weekly"
  if ! take_lock; then
    owner=$(cat "$lock/pid" 2>/dev/null || true)
    if lock_held; then
      echo "another run (pid ${owner:-not yet written}) holds $lock" >&2
      exit 1
    fi
    echo "taking over $lock from a run that is gone (pid ${owner:-unknown})" >&2
    rm -f "$lock/pid"; rmdir "$lock" 2>/dev/null || true
    take_lock || { echo "could not take $lock" >&2; exit 1; }
  fi
  trap cleanup EXIT
  trap 'exit 143' TERM
  trap 'exit 130' INT
  trap 'exit 129' HUP
fi

git -C "$repo" fetch -q "$remote" dev
head=$(git -C "$repo" rev-parse "refs/remotes/$remote/dev")
if [ $dry = 0 ]; then
  # .git, not the directory: in a leftover directory without it, git -C would find the main
  # checkout and detach that instead.
  if [ -e "$wt/.git" ]; then
    git -C "$wt" checkout -q --detach "$head"
  else
    git -C "$repo" worktree add -q --detach "$wt" "$head"
  fi
fi
state=$wt/tmp/mutation-weekly
log=$state/$(date +%Y-%m-%d).log
if [ $dry = 0 ]; then
  mkdir -p "$state"
  exec > >(tee -a "$log") 2>&1
fi
say() { printf '%s %s\n' "$(date +%H:%M:%S)" "$*"; }
say "mutation-weekly at ${head:0:10} (concurrency $concurrency, cap $cap per target)"

engines=no
why="Docker down"
if docker info > /dev/null 2>&1; then engines=yes; else say "Docker is down: targets that need database engines are skipped"; fi

restored=0
summary=()
for t in "${targets[@]}"; do
  IFS='|' read -r name dir config needs <<< "$t"
  marker=$state/last-$name
  last=$(cat "$marker" 2>/dev/null || true)
  if [ -n "$last" ] && [ "$last" = "$head" ]; then summary+=("$name: unchanged since last run"); continue; fi
  if [ "$needs" = yes ] && [ $engines = no ]; then summary+=("$name: SKIPPED, $why"); continue; fi
  since=
  if [ -n "$last" ] && git -C "$repo" merge-base --is-ancestor "$last" "$head" 2>/dev/null; then since="--since:$last"; fi
  args=(--concurrency "$concurrency")
  [ -z "$config" ] || args+=(--config-file "$config")
  [ -z "$since" ] || args+=("$since")
  if [ $dry = 1 ]; then summary+=("$name: would run dotnet-stryker ${args[*]} in tests/$dir"); continue; fi
  # Long steps run as background jobs and are waited for, so a trapped signal interrupts the
  # wait instead of waiting the step out; cleanup then kills them.
  if [ $restored = 0 ]; then
    (cd "$wt" && exec dotnet restore JauntyQ.slnx -v q < /dev/null) &
    wait $!
    restored=1
  fi
  if [ "$needs" = yes ] && [ $started_engines = 0 ]; then
    started_engines=1
    set -m
    (cd "$wt" && exec ./scripts/mutation-engines.sh --quiet < /dev/null > "$state/engines.env") &
    set +m
    if wait $!; then
      . "$state/engines.env"
    else
      engines=no
      why="engines failed to start"
      say "database engines failed to start: targets that need them are skipped"
      summary+=("$name: SKIPPED, $why")
      continue
    fi
  fi
  say "== $name: dotnet-stryker ${args[*]}"
  set +e
  # exec so cleanup's kill reaches gtimeout, which passes it on to Stryker and, -k, kills it
  # 30 seconds later if it is still running.
  (cd "$wt/tests/$dir" && exec gtimeout -k 30s "$cap" dotnet-stryker "${args[@]}" < /dev/null) &
  wait $!
  rc=$?
  set -e
  if [ $rc = 0 ]; then
    echo "$head" > "$marker"
    summary+=("$name: ok ${since:+(since ${last:0:10})}")
  elif [ $rc = 124 ]; then
    summary+=("$name: TIMED OUT after $cap; marker left at ${last:0:10}")
  else
    summary+=("$name: FAILED rc=$rc; marker left at ${last:0:10}")
  fi
done
say "summary:"
for s in "${summary[@]}"; do echo "  $s"; done
