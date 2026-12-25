#!/bin/sh
# CARD-2695 witness. Compile the probe with the image flags and require one fd-directory
# read for a shared table, and a second read only for a thread that unshared its table.
# A per-thread scan fails the counts. Run as root where this probe can kcmp the helper
# (CAP_SYS_PTRACE, or yama scope 1 with the helper's PR_SET_PTRACER_ANY). Needs cc.
set -u
if ! command -v cc >/dev/null 2>&1; then
    if command -v gcc >/dev/null 2>&1; then cc() { gcc "$@"; }; else
        echo "FAIL setup cc-missing" >&2
        exit 2
    fi
fi
here=$(CDPATH= cd -- "$(dirname "$0")" && pwd) || exit 2
work=$(mktemp -d) || exit 2
cleanup() { rm -rf "$work"; }
trap cleanup EXIT
cd / || exit 2

cc -std=c11 -O2 -Wall -Wextra -Werror -D_FORTIFY_SOURCE=2 \
    -fstack-protector-strong -fPIE -pie -Wl,-z,relro,-z,now \
    "$here/antiphon-workspace-holder-probe.c" -o "$work/probe" || exit 2
cc -O2 -Wall -Wextra -Werror -pthread \
    "$here/holder-probe-once-helper.c" -o "$work/helper" || exit 2
cc -shared -fPIC -O2 -Wall -Wextra -Werror \
    "$here/holder-probe-once-count.c" -o "$work/count.so" -ldl || exit 2

failed=0
pass() { echo "PASS $1"; }
fail() { echo "FAIL $*"; failed=1; }

wait_ready() {
    n=0
    while [ ! -e "$1" ] && [ "$n" -lt 50 ]; do
        sleep 0.1
        n=$((n + 1))
    done
    [ -e "$1" ]
}

run_case() {
    name=$1
    mode=$2
    expect=$3
    dir=$work/$name
    ready=$work/$name.ready
    count=$work/$name.count
    mkdir -p "$dir" || return 2
    "$work/helper" "$mode" "$dir" "$ready" >"$work/$name.out" 2>"$work/$name.herr" &
    holder=$!
    if ! wait_ready "$ready"; then
        fail "$name" "helper not ready within 5 s stderr=$(tr '\n' ' ' <"$work/$name.herr")"
        kill "$holder" 2>/dev/null || true
        wait "$holder" 2>/dev/null || true
        return
    fi
    rc=0
    out=$(LD_PRELOAD="$work/count.so" HOLDER_WATCH="$holder" HOLDER_COUNT="$count" \
        "$work/probe" "$dir" "$$" 0 2>"$work/$name.err") || rc=$?
    opens=$(cat "$count" 2>/dev/null || echo missing)
    err=$(tr '\n' '|' <"$work/$name.err")
    echo "$name exit=$rc stdout=$(printf '%s' "$out" | tr '\n' '|') fd-opens=$opens expected=$expect ready=$(tr '\n' ' ' <"$ready") stderr=$err"
    if [ "$rc" -eq 0 ] && [ "$out" = "$holder f" ] && [ "$opens" = "$expect" ] && [ ! -s "$work/$name.err" ]; then
        pass "$name"
    else
        fail "$name" "exit=$rc fd-opens=$opens expected=$expect stdout=$out"
    fi
    kill "$holder" 2>/dev/null || true
    wait "$holder" 2>/dev/null || true
}

run_case H-1 shared 1
run_case H-2 private 2
exit "$failed"
