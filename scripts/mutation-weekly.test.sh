#!/usr/bin/env bash
# Runs mutation-weekly.sh against a throwaway repo and fake dotnet, dotnet-stryker, docker,
# gtimeout and launchctl on PATH.
here=$(cd "$(dirname "$0")" && pwd)
t=$(mktemp -d); trap 'rm -rf "$t"' EXIT
fail=0
ok() { if eval "$1"; then echo "ok   $2"; else echo "FAIL $2"; fail=1; fi; }
export GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0=core.hooksPath GIT_CONFIG_VALUE_0=/dev/null
export STRYKER_LOG="$t/stryker.log" LAUNCH_LOG="$t/launchctl.log" MW_LAUNCH_DIR="$t/agents"
export GTIMEOUT_LOG="$t/gtimeout.log" SLEEPER_PID="$t/sleeper.pid" MW_LOCK="$t/repo/tmp/mutation-weekly/run.lock"
export REAL_TIMEOUT=$(command -v gtimeout || command -v timeout)

mkdir -p "$t/bin"
fake() { printf '#!/usr/bin/env bash\n%s\n' "$2" > "$t/bin/$1"; chmod +x "$t/bin/$1"; }
fake dotnet '[ "${SLEEP_IN:-}" != restore ] || { echo $$ > "$SLEEPER_PID"; exec sleep 60; }'
fake dotnet-stryker 'echo "$(basename "$PWD") $*" >> "$STRYKER_LOG"; case "$PWD" in *"${SLEEP_IN:-none}"*) echo $$ > "$SLEEPER_PID"; trap "sleep 2; kill \$!; exit 143" TERM; sleep 60 & wait; exit;; esac; [ -z "${STRYKER_FAIL:-}" ] || ! grep -q -- "$STRYKER_FAIL" <<<"$PWD $*"'
fake docker '[ -n "${DOCKER_UP:-}" ]'
fake gtimeout 'echo "$*" >> "$GTIMEOUT_LOG"; exec "$REAL_TIMEOUT" "$@"'
fake launchctl 'echo "$*" >> "$LAUNCH_LOG"'
export PATH="$t/bin:$PATH"

git init -q --bare "$t/origin.git"
git init -q -b dev "$t/repo"
mkdir -p "$t/repo/scripts" "$t/repo/tests"
cp "$here/mutation-weekly.sh" "$t/repo/scripts/"
cat > "$t/repo/scripts/mutation-engines.sh" <<'EOF'
#!/usr/bin/env bash
if [ "$1" = --stop ]; then
  s=dead; [ -s "$SLEEPER_PID" ] && kill -0 "$(cat "$SLEEPER_PID")" 2>/dev/null && s=alive
  l=free; [ -d "$MW_LOCK" ] && l=held
  echo "stopped $s $l" >> "$STRYKER_LOG"; exit 0
fi
[ "${SLEEP_IN:-}" != engines ] || { echo $$ > "$SLEEPER_PID"; sh -c 'sleep 3; echo created >> "$STRYKER_LOG"'; exit 0; }
[ -z "${ENGINES_FAIL:-}" ] || exit 1
echo "export ENGINES=1"
EOF
chmod +x "$t/repo/scripts/mutation-engines.sh"
for d in SqlParser Analysis Cli Generator Schema.Extraction; do mkdir -p "$t/repo/tests/Extrode.JauntyQ.$d.Tests" && touch "$t/repo/tests/Extrode.JauntyQ.$d.Tests/.keep"; done
printf 'tmp/\n.worktrees/\n' > "$t/repo/.gitignore"
git -C "$t/repo" add -A && git -C "$t/repo" commit -q -m "chore: seed"
git -C "$t/repo" remote add origin "$t/origin.git" && git -C "$t/repo" push -q origin dev
mw() { MW_REPO="$t/repo" bash "$t/repo/scripts/mutation-weekly.sh" "$@" 2>&1; }
first=$(git -C "$t/repo" rev-parse dev)

out=$(mw --dry-run); rc=$?
ok '[ $rc = 0 ] && grep -q "sqlparser: would run dotnet-stryker --concurrency 8 in tests/Extrode.JauntyQ.SqlParser.Tests" <<<"$out"' "dry run: full run planned for a target with no marker"
ok 'grep -q "emitter-1: SKIPPED, Docker down" <<<"$out" && grep -q "generator: SKIPPED, Docker down" <<<"$out"' "dry run: engine targets skipped while Docker is down"
ok '[ ! -e "$STRYKER_LOG" ] && [ ! -d "$t/repo/.worktrees/mutation-weekly" ]' "dry run starts nothing and makes no worktree"

out=$(mw); rc=$?
ok '[ $rc = 0 ] && [ "$(wc -l < "$STRYKER_LOG")" -eq 4 ]' "Docker down: only the 4 engine-free targets run"
ok 'grep -q "^Extrode.JauntyQ.Cli.Tests --concurrency 8 --config-file stryker-config.cli.json$" "$STRYKER_LOG"' "a target's config file is passed"
ok 'grep -q "^-k 60s 4h dotnet-stryker --concurrency 8$" "$GTIMEOUT_LOG"' "gtimeout kills a Stryker that outlives its TERM"
ok '[ "$(git -C "$t/repo/.worktrees/mutation-weekly" rev-parse HEAD)" = "$first" ] && [ "$(git -C "$t/repo" branch --show-current)" = dev ]' "runs in its own detached worktree at origin/dev"
ok '[ "$(cat "$t/repo/.worktrees/mutation-weekly/tmp/mutation-weekly/last-sqlparser")" = "$first" ] && [ ! -e "$t/repo/.worktrees/mutation-weekly/tmp/mutation-weekly/last-generator" ]' "markers only for targets that ran"
ok 'ls "$t/repo/.worktrees/mutation-weekly/tmp/mutation-weekly/"*.log >/dev/null 2>&1' "run logged under the worktree's tmp"

: > "$STRYKER_LOG"
out=$(mw); rc=$?
ok '[ $rc = 0 ] && grep -q "sqlparser: unchanged since last run" <<<"$out" && ! grep -q SqlParser "$STRYKER_LOG"' "unchanged target skipped"

git -C "$t/repo" commit -q --allow-empty -m "fix: change" && git -C "$t/repo" push -q origin dev
: > "$STRYKER_LOG"
out=$(DOCKER_UP=1 STRYKER_FAIL=emitter-2 mw); rc=$?
ok 'grep -q "^Extrode.JauntyQ.SqlParser.Tests --concurrency 8 --since:$first$" "$STRYKER_LOG"' "changed target runs with --since its marker"
ok 'grep -q "^Extrode.JauntyQ.Generator.Tests --concurrency 8$" "$STRYKER_LOG" && grep -q "^stopped" "$STRYKER_LOG"' "Docker up: engine targets run in full, engines stopped after"
ok 'grep -q "emitter-2: FAILED rc=1" <<<"$out" && [ ! -e "$t/repo/.worktrees/mutation-weekly/tmp/mutation-weekly/last-emitter-2" ] && [ -e "$t/repo/.worktrees/mutation-weekly/tmp/mutation-weekly/last-emitter-3" ]' "a failed target keeps no marker; the rest go on"

state="$t/repo/.worktrees/mutation-weekly/tmp/mutation-weekly"
git -C "$t/repo" commit -q --allow-empty -m "fix: engines" && git -C "$t/repo" push -q origin dev
: > "$STRYKER_LOG"
out=$(DOCKER_UP=1 ENGINES_FAIL=1 mw); rc=$?
ok '[ $rc = 0 ] && grep -q "generator: SKIPPED, engines failed to start" <<<"$out" && grep -q "emitter-4: SKIPPED, engines failed to start" <<<"$out" && ! grep -q Generator "$STRYKER_LOG" && grep -q SqlParser "$STRYKER_LOG"' "engines that fail to start skip their targets; the rest run"

git -C "$t/repo" commit -q --allow-empty -m "fix: abort" && git -C "$t/repo" push -q origin dev
rm "$state/last-generator" && mkdir "$state/last-generator"
: > "$STRYKER_LOG"
out=$(DOCKER_UP=1 mw); rc=$?
ok '[ $rc != 0 ] && grep -q "^stopped" "$STRYKER_LOG" && [ ! -e "$t/repo/tmp/mutation-weekly/run.lock" ]' "an aborted run still stops the engines and frees the lock"
rmdir "$state/last-generator"

mkdir -p "$t/repo/tmp/mutation-weekly/run.lock" && echo $$ > "$t/repo/tmp/mutation-weekly/run.lock/pid"
: > "$STRYKER_LOG"
out=$(mw); rc=$?
ok '[ $rc = 1 ] && grep -q "another run (pid $$) holds" <<<"$out" && [ ! -s "$STRYKER_LOG" ]' "a second run refuses while a live run holds the lock"
sleep 0 & gone=$!; wait $gone
echo $gone > "$t/repo/tmp/mutation-weekly/run.lock/pid"
git -C "$t/repo" commit -q --allow-empty -m "fix: stale" && git -C "$t/repo" push -q origin dev
out=$(mw); rc=$?
ok '[ $rc = 0 ] && grep -q "taking over" <<<"$out" && grep -q SqlParser "$STRYKER_LOG" && [ ! -e "$t/repo/tmp/mutation-weekly/run.lock" ]' "a lock left by a run that is gone is taken over"
mkdir -p "$MW_LOCK"
git -C "$t/repo" commit -q --allow-empty -m "fix: no pid" && git -C "$t/repo" push -q origin dev
: > "$STRYKER_LOG"
out=$(mw); rc=$?
ok '[ $rc = 1 ] && grep -q "pid not yet written" <<<"$out" && [ ! -s "$STRYKER_LOG" ]' "a fresh lock with no pid yet is left to the run making it"
touch -t 202001010000 "$MW_LOCK"
out=$(mw); rc=$?
ok '[ $rc = 0 ] && grep -q "taking over" <<<"$out" && grep -q SqlParser "$STRYKER_LOG" && [ ! -e "$MW_LOCK" ]' "a lock with no pid older than a minute is taken over"
mkdir -p "$MW_LOCK" && echo $$ > "$MW_LOCK/pid" && touch -t 202001010000 "$MW_LOCK"
git -C "$t/repo" commit -q --allow-empty -m "fix: reused pid" && git -C "$t/repo" push -q origin dev
: > "$STRYKER_LOG"
out=$(mw); rc=$?
ok '[ $rc = 0 ] && grep -q "taking over" <<<"$out" && grep -q SqlParser "$STRYKER_LOG" && [ ! -e "$MW_LOCK" ]' "a lock over 3 days old is taken over even when its pid is live"

term_during() {
  git -C "$t/repo" commit -q --allow-empty -m "fix: signal $1" && git -C "$t/repo" push -q origin dev
  : > "$STRYKER_LOG"; rm -f "$SLEEPER_PID"
  DOCKER_UP=1 SLEEP_IN=$1 MW_REPO="$t/repo" bash "$t/repo/scripts/mutation-weekly.sh" > "$t/signal.out" 2>&1 &
  pid=$!
  for i in $(seq 1 100); do [ -s "$SLEEPER_PID" ] && break; sleep 0.2; done
  start=$(date +%s); kill -TERM $pid; wait $pid; rc=$?; took=$(( $(date +%s) - start ))
  sleeper=dead; kill -0 "$(cat "$SLEEPER_PID")" 2>/dev/null && sleeper=alive
}
term_during Generator
ok '[ $rc = 143 ] && [ $took -lt 15 ] && [ $sleeper = dead ] && [ ! -e "$MW_LOCK" ]' "SIGTERM mid-target stops at once, kills Stryker and frees the lock"
ok 'grep -q "^stopped dead held$" "$STRYKER_LOG"' "on SIGTERM the engines stop after Stryker is gone and before the lock is freed"
term_during restore
ok '[ $rc = 143 ] && [ $took -lt 15 ] && [ $sleeper = dead ] && [ ! -e "$MW_LOCK" ] && ! grep -q "^stopped" "$STRYKER_LOG"' "SIGTERM during restore stops at once"
term_during engines
sleep 4
ok '[ $rc = 143 ] && [ $took -lt 15 ] && [ $sleeper = dead ] && [ ! -e "$MW_LOCK" ] && grep -q "^stopped dead held$" "$STRYKER_LOG"' "SIGTERM while engines start stops at once and still stops them"
ok '! grep -q "^created$" "$STRYKER_LOG"' "SIGTERM while engines start leaves no engine started after the stop"

git -C "$t/repo" worktree remove --force "$t/repo/.worktrees/mutation-weekly"
mkdir -p "$t/repo/.worktrees/mutation-weekly/StrykerOutput"
out=$(mw); rc=$?
ok '[ $rc != 0 ] && [ "$(git -C "$t/repo" branch --show-current)" = dev ]' "a leftover worktree directory without .git never moves the main checkout"

out=$(mw --install); rc=$?
ok '[ $rc = 0 ] && grep -q "<string>$t/repo</string>" "$MW_LAUNCH_DIR/com.extrode.jauntyq.mutation-weekly.plist" && grep -q "^bootstrap gui/" "$LAUNCH_LOG"' "--install writes the plist and loads it"
ok 'grep -q "exec bash &lt;(git -C \"\$MW_REPO\" show origin/dev:scripts/mutation-weekly.sh)" "$MW_LAUNCH_DIR/com.extrode.jauntyq.mutation-weekly.plist"' "the agent execs the script from origin/dev, not through stdin"
ok 'grep -q "<key>ExitTimeOut</key><integer>120</integer>" "$MW_LAUNCH_DIR/com.extrode.jauntyq.mutation-weekly.plist"' "the agent gives the trap time before SIGKILL"
out=$(mw --uninstall); rc=$?
ok '[ $rc = 0 ] && [ ! -e "$MW_LAUNCH_DIR/com.extrode.jauntyq.mutation-weekly.plist" ] && grep -q "^bootout gui/" "$LAUNCH_LOG"' "--uninstall unloads and removes it"
out=$(mw --bogus); rc=$?
ok '[ $rc = 2 ]' "unknown flag is a usage error"
exit $fail
