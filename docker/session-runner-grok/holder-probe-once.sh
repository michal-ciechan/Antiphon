#!/bin/sh
# CARD-2695 witness. Compile the probe with the image flags. H-1 requires one fd-directory
# read for a shared table. H-2 requires a second read for the thread that has its own table.
# H-3 runs that private helper again with the probe under holder-probe-once-nokcmp.so, which
# makes syscall(SYS_kcmp) fail with EPERM. The holder must still be "<pid> f", exit 0, with
# empty stderr and every table read (fd-opens=9: leader, seven siblings, private opener).
# A per-thread scan fails the counts. Needs cc.
# Run in the race image. The helper's own kcmp is refused without the capability:
#   docker build -q -t antiphon-holder-probe-race -f docker/session-runner-grok/holder-probe-race.Dockerfile docker/session-runner-grok && docker run --rm --cap-add SYS_PTRACE -v "$PWD/docker/session-runner-grok:/witness:ro" antiphon-holder-probe-race sh /witness/holder-probe-once.sh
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
cc -shared -fPIC -O2 -Wall -Wextra -Werror \
    "$here/holder-probe-once-nokcmp.c" -o "$work/nokcmp.so" -ldl || exit 2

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
    preload="$work/count.so"
    if [ -n "${4-}" ]; then preload="$4:$preload"; fi
    out=$(LD_PRELOAD="$preload" HOLDER_WATCH="$holder" HOLDER_COUNT="$count" \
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
run_case H-3 private 9 "$work/nokcmp.so"
exit "$failed"
