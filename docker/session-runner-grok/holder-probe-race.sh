#!/bin/sh
# CARD-2623 witness, run as root in holder-probe-race.Dockerfile with default caps (no CAP_SYS_PTRACE).
# H-1: thread churn never makes a scan incomplete. H-2: an unreadable live thread stays
# incomplete (fail closed) and names its site on one stderr line. H-3: a cwd holder is reported.
probe=/antiphon-workspace-holder-probe
helper=/holder-probe-race-helper
observer=$$
failed=0
mkdir -p /scan

pass() { echo "PASS $1"; }
fail() { echo "FAIL $*"; failed=1; }

# H-1 churn
"$helper" churn &
churn=$!
sleep 1
exit1=0
other=0
polluted=0
i=0
while [ "$i" -lt 300 ]; do
    out=$("$probe" /scan "$observer" 0 2>>/tmp/h1.err)
    rc=$?
    if [ "$rc" -eq 1 ]; then exit1=$((exit1 + 1)); elif [ "$rc" -ne 0 ]; then other=$((other + 1)); fi
    [ -n "$out" ] && polluted=$((polluted + 1))
    i=$((i + 1))
done
alive=no
kill -0 "$churn" 2>/dev/null && alive=yes
kill -TERM "$churn" 2>/dev/null
wait "$churn"
echo "exit1=$exit1 other=$other stdout=$polluted churnAlive=$alive"
# The probe stderr line is numbers only; show the first few so a red names its site.
head -n 5 /tmp/h1.err | sed "s/^/H-1 stderr: /"
if [ "$exit1" -eq 0 ] && [ "$other" -eq 0 ] && [ "$polluted" -eq 0 ] && [ "$alive" = yes ]; then
    pass H-1
else
    fail H-1 "exit1=$exit1 other=$other stdout=$polluted churnAlive=$alive"
fi

# H-2 unreadable live thread
ready=/tmp/holder-probe-race.ready
rm -f "$ready"
"$helper" nondumpable "$ready" &
held=$!
n=0
while [ ! -e "$ready" ] && [ "$n" -lt 50 ]; do sleep 0.1; n=$((n + 1)); done
if [ ! -e "$ready" ]; then
    fail H-2 "helper not ready within 5 s"
else
    "$probe" /scan "$observer" 0 >/tmp/h2.out 2>/tmp/h2.err
    rc=$?
    lines=$(wc -l </tmp/h2.err)
    matches=$(grep -cE "^holder-probe: incomplete site=cwd pid=$held tid=$held errno=13 failures=[1-9][0-9]*\$" /tmp/h2.err)
    echo "H-2 exit=$rc stdoutBytes=$(wc -c </tmp/h2.out) stderr=$(head -c 200 /tmp/h2.err | tr '\n' '|')"
    if [ "$rc" -eq 1 ] && [ ! -s /tmp/h2.out ] && [ "$lines" -eq 1 ] && [ "$matches" -eq 1 ]; then
        pass H-2
    else
        fail H-2 "exit=$rc stderrLines=$lines matches=$matches"
    fi
fi
kill "$held" 2>/dev/null
wait "$held"

# H-3 cwd holder
"$helper" cwd /scan &
holder=$!
n=0
while [ "$(readlink "/proc/$holder/cwd")" != /scan ] && [ "$n" -lt 50 ]; do sleep 0.1; n=$((n + 1)); done
"$probe" /scan "$observer" 0 >/tmp/h3.out 2>/tmp/h3.err
rc=$?
echo "H-3 exit=$rc stdout=$(tr '\n' '|' </tmp/h3.out) stderrBytes=$(wc -c </tmp/h3.err)"
if [ "$rc" -eq 0 ] && [ "$(cat /tmp/h3.out)" = "$holder c" ] && [ "$(wc -l </tmp/h3.out)" -eq 1 ] && [ ! -s /tmp/h3.err ]; then
    pass H-3
else
    fail H-3 "exit=$rc"
fi
kill "$holder" 2>/dev/null
wait "$holder"

exit "$failed"
