#!/bin/bash
# CARD-0590 live cases on server2, re-aimed by CARD-0604. ASCII only. No secrets in stdout.
#
# Two lanes (CARD-0604 D-5, S3):
#   host   - runs on server2's own shell over SSH, against the HOST daemon. It deploys and
#            inspects the persistent `antiphon-runner` project and never builds or runs a test.
#   nested - runs inside a session in the persistent runner, against the runner's own NESTED
#            daemon. It has no sudo and no python3, its compose project is run-scoped, and every
#            container it creates lives and dies on the nested daemon.
# A case declares its lane; running it in the other one is `WrongLane`, refused before any command.
set -euo pipefail

CASE="${C590_CASE:?}"
SHA="${C590_SHA:?}"
RUN="${C590_RUN:?}"
CHECKOUT="${C590_CHECKOUT:-/work/repos/antiphon}"
BRANCH="${C604_BRANCH:-master}"
EVIDENCE_ROOT="/work/test-evidence/${RUN}"
CASE_DIR="${EVIDENCE_ROOT}/${CASE}"
ROOT="/home/mc/antiphon-c590"
SERVER2_ROOT="/home/mc/antiphon-server2"
BASELINE_SHA="723ac9534fc3fce49b378e287da08b7b11095716"
HOST_PROJECT="antiphon-runner"
CHILD_PROJECT="c604${RUN}"
WROTE=0
C849_SEED_STAGE=''

# --- lane -------------------------------------------------------------------------------------
# A daemon whose Name is NOT this process's hostname is a SIBLING: its containers live in another
# network namespace, which is the shape CARD-0604 retires. That check alone cannot separate the two
# lanes, though, because a bare host's daemon reports the host's own hostname too - so "Name equals
# hostname" is true on server2's shell AND inside the runner. What separates them is whether this
# process is itself in a container, and /.dockerenv is the one marker Docker writes into every one.
LANE="unknown"
detect_lane() {
    local daemon_name own
    daemon_name="$(docker info --format '{{.Name}}' 2>/dev/null || true)"
    own="$(hostname 2>/dev/null || true)"
    if [ -z "$daemon_name" ]; then
        LANE="none"
    elif [ "$daemon_name" != "$own" ]; then
        LANE="sibling"
    elif [ -f /.dockerenv ]; then
        LANE="nested"
    else
        LANE="host"
    fi
    printf '%s\n' "$LANE"
}

require_lane() {
    local want="$1"
    if [ "$LANE" != "$want" ]; then
        write_result false "WrongLane want=$want lane=$LANE" 2
    fi
}

tag() { printf 'antiphon-c590-%s-%s' "$RUN" "$1"; }

scrub_file() {
    [ -f "$1" ] || return 0
    # Every GitHub token prefix, not just gho_: ghp_ (classic PAT), gho_ (OAuth), ghu_ (user-to-
    # server), ghs_ (server-to-server), ghr_ (refresh) and the fine-grained github_pat_ form.
    sed -i -E 's/gh[pousr]_[A-Za-z0-9_]+/gh_REDACTED/g; s/github_pat_[A-Za-z0-9_]+/github_pat_REDACTED/g; s/POSTGRES_PASSWORD=[^[:space:]]+/POSTGRES_PASSWORD=REDACTED/g; s/-----BEGIN [A-Z ]*PRIVATE KEY-----/PRIVATE_KEY_REDACTED/g' "$1" || true
}

json_escape() {
    printf '%s' "$1" | sed -e 's/\\/\\\\/g' -e 's/"/\\"/g' -e 's/\t/\\t/g'
}

# Shell replacement for the old python3 context sentinel check (D-6).
context_check() {
    local root="$1" required="$2"
    if [ ! -f "$root/$required" ] && [ -d "$root/context" ]; then
        root="$root/context"
    fi
    local missing=0
    if [ ! -f "$root/$required" ]; then
        printf 'missing %s\n' "$required"
        missing=1
    fi
    local rel
    for rel in .git .antiphon/case.json client/.env.local scratch/auth.json .grok/config.toml \
        scratch/key.pfx scratch/key.pem server/bin/x.dll server/bin-pc/x.dll server/obj/x \
        client/node_modules/x workspace/owned.txt logs/test.log nested-git/.git/HEAD git-pointer/.git; do
        if [ -e "$root/$rel" ] || [ -L "$root/$rel" ]; then
            printf 'present %s\n' "$rel"
            missing=1
        fi
    done
    if [ "$missing" -ne 0 ]; then
        return 1
    fi
    printf 'context-ok %s\n' "$root"
}

write_result() {
    local accepted="$1" diagnosis="$2" code="$3"
    if [ "$WROTE" = 1 ]; then
        exit "$code"
    fi
    if [ "$accepted" != true ] && declare -F c1609_invalidate_ready_receipt >/dev/null; then
        c1609_invalidate_ready_receipt || { diagnosis=RecycleReceiptUnavailable; code=2; }
    fi
    if [ -n "${C1609_PHASE_ROOT:-}" ] && [ "$BASHPID" = "${C1609_PHASE_PID:-}" ] && ! c1609_phase_end; then
        accepted=false; diagnosis=RecycleReceiptUnavailable; code=2
        c1609_invalidate_ready_receipt || true
    fi
    WROTE=1
    mkdir -p "$CASE_DIR"
    scrub_file "$CASE_DIR/build.log" || true
    scrub_file "$CASE_DIR/command.log" || true
    # Written in shell: the nested lane's image has no python3 (D-6, S3).
    printf '{"accepted":%s,"diagnosis":"%s","exit":%s}' \
        "$([ "$accepted" = "true" ] && printf 'true' || printf 'false')" \
        "$(json_escape "$diagnosis")" \
        "$code" > "$CASE_DIR/c590-result.json"
    printf 'DIAGNOSIS=%s\n' "$diagnosis" >&"${C1008_DIAG_FD:-1}"
    exit "$code"
}

ensure_dirs() {
    # The nested lane runs as uid 1654 inside the runner, which owns /work already and has no
    # sudo at all. Only the host lane's own shell may elevate.
    if [ "$LANE" = "host" ]; then
        sudo -n mkdir -p "$CASE_DIR" /work/repos "$ROOT/secrets" "$ROOT/baseline" "$SERVER2_ROOT/secrets"
        sudo -n chown -R mc:mc /work "$ROOT"
        # CARD-0660 (amended): the Codex home under the server2 root belongs to uid 1654 and holds
        # the runner's live sign-in. Handing it to mc would lock the runner out of it (0700), and
        # walking it would read its entries, so the reset prunes it: ensure_runner_codex_home owns it.
        # The GitHub token directory has the same custody: never traverse or re-own its token.
        sudo -n find "$SERVER2_ROOT" \( -path "$CODEX_HOME_PATH" -o -path "$GITHUB_TOKEN_DIR_PATH" -o -path "$SERVER2_ROOT/cache" \) -prune -o -exec chown -h mc:mc {} +
    fi
    mkdir -p "$CASE_DIR" "$EVIDENCE_ROOT"
    cat > /work/test-evidence/current.env <<EOF
C590_SHA=$SHA
C590_RUN=$RUN
C590_REEXEC=1
C590_CHECKOUT=$CHECKOUT
C604_BRANCH=$BRANCH
EOF
}

ensure_checkout() {
    if [ ! -d "$CHECKOUT/.git" ]; then
        git clone --filter=blob:none --branch "$BRANCH" https://github.com/michal-ciechan/Antiphon.git "$CHECKOUT"
    fi
    local current
    current="$(git -C "$CHECKOUT" rev-parse HEAD)"
    if [ "$current" != "$SHA" ]; then
        git -C "$CHECKOUT" fetch --filter=blob:none origin "$SHA"
        git -C "$CHECKOUT" checkout --detach "$SHA"
        git -C "$CHECKOUT" reset --hard "$SHA"
    fi
    if [ "$(git -C "$CHECKOUT" rev-parse HEAD)" != "$SHA" ]; then
        write_result false CheckoutShaMismatch 2
    fi
}

ensure_secrets() {
    if [ ! -s "$ROOT/secrets/stack.env" ]; then
        umask 077
        local password
        password="$(openssl rand -hex 24)"
        cat > "$ROOT/secrets/stack.env" <<EOF
POSTGRES_PASSWORD=$password
SOURCE_REVISION=$SHA
ANTIPHON_BIND_ADDRESS=127.0.0.1
ANTIPHON_BIND_PORT=5000
EOF
        unset password
    fi
    # Shell, not python3: the nested lane has no interpreter (D-6).
    if grep -q '^SOURCE_REVISION=' "$ROOT/secrets/stack.env"; then
        sed -i -E "s|^SOURCE_REVISION=.*|SOURCE_REVISION=$SHA|" "$ROOT/secrets/stack.env"
    else
        printf 'SOURCE_REVISION=%s\n' "$SHA" >> "$ROOT/secrets/stack.env"
    fi
    sed -i '/^DOCKER_SOCKET_GID=/d' "$ROOT/secrets/stack.env"
}

# CARD-0604 D-7: the throwaway stack is the NESTED child - the unmodified base compose file with
# sha-tagged child images, on the nested daemon, in a run-scoped project. The child runner is the
# socket-free `runtime` target: no engine, no SDK, no custody helpers.
write_child_override() {
    local server runner
    server="$(tag child-server)"
    runner="$(tag child-runner)"
    cat > "$ROOT/compose.child.yml" <<EOF
services:
  state-init:
    image: ${server}
    labels:
      c604-run: "${RUN}"
      c604-owner: child
  antiphon:
    image: ${server}
    labels:
      c604-run: "${RUN}"
      c604-owner: child
    environment:
      GIT_CONFIG_GLOBAL: /work/gitconfig
    healthcheck:
      start_period: 90s
      interval: 5s
      timeout: 5s
      retries: 40
  session-runner:
    image: ${runner}
    labels:
      c604-run: "${RUN}"
      c604-owner: child
    environment:
      GIT_CONFIG_GLOBAL: /work/gitconfig
  postgres:
    labels:
      c604-run: "${RUN}"
      c604-owner: child
EOF
}

# The child project is run-scoped and can never collide with the persistent host project.
compose_child() {
    COMPOSE_PROJECT_NAME="$CHILD_PROJECT" \
    ANTIPHON_BIND_PORT="${CHILD_BIND_PORT:-5000}" \
    ANTIPHON_BIND_ADDRESS=127.0.0.1 \
    docker compose \
        --env-file "$ROOT/secrets/stack.env" \
        -f "$CHECKOUT/docker-compose.yml" \
        -f "$ROOT/compose.child.yml" \
        "$@"
}

build_image() {
    local name="$1" dockerfile="$2" context="$3" target="${4:-}"
    local image logfile
    image="$(tag "$name")"
    logfile="$CASE_DIR/build.log"
    if docker image inspect "$image" >/dev/null 2>&1; then
        local have
        have="$(docker image inspect -f '{{index .Config.Labels "org.opencontainers.image.revision"}}' "$image" 2>/dev/null || true)"
        if [ "$have" = "$SHA" ]; then
            echo "reused $image" >> "$logfile"
            return 0
        fi
        local envrev
        envrev="$(docker image inspect -f '{{range .Config.Env}}{{println .}}{{end}}' "$image" | sed -n 's/^SOURCE_REVISION=//p' | head -n 1)"
        if [ "$envrev" = "$SHA" ]; then
            echo "reused $image" >> "$logfile"
            return 0
        fi
    fi
    local -a args
    args=(build -f "$dockerfile" --build-arg "SOURCE_REVISION=$SHA" -t "$image")
    if [ -n "$target" ]; then
        args+=(--target "$target")
    fi
    args+=("$context")
    if ! docker "${args[@]}" >> "$logfile" 2>&1; then
        return 1
    fi
}

require_image_sha() {
    local image="$1"
    local have envrev
    have="$(docker image inspect -f '{{index .Config.Labels "org.opencontainers.image.revision"}}' "$image" 2>/dev/null || true)"
    envrev="$(docker image inspect -f '{{range .Config.Env}}{{println .}}{{end}}' "$image" | sed -n 's/^SOURCE_REVISION=//p' | head -n 1)"
    if [ "$have" != "$SHA" ] && [ "$envrev" != "$SHA" ]; then
        write_result false RevisionMismatch 2
    fi
}

run_sh() {
    local image="$1"
    local script="$2"
    docker run --rm -i --user 0 --network none --entrypoint /bin/sh "$image" -s <<EOF
set -eu
$script
EOF
}

copy_checkout_into_volume() {
    local vol="${CHILD_PROJECT}_work"
    local marker
    marker="$(docker run --rm --user 0 --entrypoint /bin/sh -v "${vol}:/work" "$(tag child-server)" -c 'cat /work/repos/antiphon/.c590-sha 2>/dev/null || true')"
    if [ "$marker" = "$SHA" ]; then
        return 0
    fi
    docker run --rm --user 0 --entrypoint /bin/sh \
        -v "$CHECKOUT:/from:ro" \
        -v "${vol}:/work" \
        "$(tag child-server)" -c "
            set -eu
            mkdir -p /work/repos
            rm -rf /work/repos/antiphon
            cp -a /from /work/repos/antiphon
            printf '%s\n' '$SHA' > /work/repos/antiphon/.c590-sha
            chown -R 1654:1654 /work/repos/antiphon
            printf '[safe]\n\tdirectory = *\n' > /work/gitconfig
            chown 1654:1654 /work/gitconfig
            chmod 644 /work/gitconfig
        "
}

wait_url() {
    local url="$1" tries="${2:-80}"
    local i
    for i in $(seq 1 "$tries"); do
        if curl -fsS "$url" >/dev/null 2>&1; then
            return 0
        fi
        sleep 5
    done
    return 1
}

# CARD-0604 D-7: the child stack is depth one, on the NESTED daemon, in the run-scoped project.
# Its bind port lives on the runner's own loopback, so nothing it publishes leaves the container.
CHILD_BIND_PORT="${C604_CHILD_PORT:-5000}"
CHILD_BASE="http://127.0.0.1:${CHILD_BIND_PORT}"

ensure_child() {
    require_lane nested
    ensure_secrets
    build_image child-server "$CHECKOUT/Dockerfile" "$CHECKOUT" || write_result false ChildServerBuildFailed 2
    build_image child-runner "$CHECKOUT/docker/session-runner-grok/Dockerfile" "$CHECKOUT" runtime || write_result false ChildRunnerBuildFailed 2
    write_child_override
    compose_child up -d --no-build >> "$CASE_DIR/command.log" 2>&1 || {
        compose_child logs --no-color --tail 80 >> "$CASE_DIR/command.log" 2>&1 || true
        write_result false ChildComposeFailed 2
    }
    if ! wait_url "$CHILD_BASE/health"; then
        compose_child logs --no-color --tail 120 >> "$CASE_DIR/command.log" 2>&1 || true
        write_result false ChildUnhealthy 2
    fi
    copy_checkout_into_volume
}

# Shell, not python3 (D-6): the nested lane has no interpreter.
version_sha() {
    curl -fsS "${1:-$CHILD_BASE}/api/version" \
        | tr ',' '\n' | sed -n 's/.*"version"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' | head -n 1
}

case_baseline() {
    ensure_checkout
    if [ ! -f "$ROOT/baseline/Dockerfile" ]; then
        git -C "$CHECKOUT" fetch --depth 1 origin "$BASELINE_SHA"
        rm -rf "$ROOT/baseline"
        mkdir -p "$ROOT/baseline"
        git -C "$CHECKOUT" archive FETCH_HEAD | tar -x -C "$ROOT/baseline"
    fi
    local image code
    image="$(tag baseline-old)"
    set +e
    docker build -f "$ROOT/baseline/Dockerfile" -t "$image" "$ROOT/baseline" > "$CASE_DIR/build.log" 2>&1
    code=$?
    set -e
    if [ "$code" -eq 0 ]; then
        docker image rm "$image" >/dev/null 2>&1 || true
        write_result false BaselineUnexpectedlySucceeded 2
    fi
    if [ ! -s "$CASE_DIR/build.log" ]; then
        write_result false BaselineLogMissing 2
    fi
    if docker image inspect "$image" >/dev/null 2>&1; then
        write_result false BaselineImageTagged 2
    fi
    local step
    step="$(grep -E 'ERROR|error CS|error MSB|npm ERR|failed to' "$CASE_DIR/build.log" | tail -n 1 || true)"
    if [ -z "$step" ]; then
        step="$(grep -E '.' "$CASE_DIR/build.log" | tail -n 1 || true)"
    fi
    if [ -z "$step" ]; then
        write_result false BaselineStepMissing 2
    fi
    printf '%s\n' "$step" > "$CASE_DIR/failing-step.txt"
    write_result true "$step" 0
}

case_server_payload() {
    build_image server "$CHECKOUT/Dockerfile" "$CHECKOUT" || write_result false ServerBuildFailed 2
    local image
    image="$(tag server)"
    require_image_sha "$image"
    run_sh "$image" '
        test -f /app/Antiphon.Server.dll
        test -f /app/wwwroot/index.html
        test ! -e /app/Antiphon.DockerStack.Fixture.dll
        grep -a -q delegate-basics /app/Antiphon.Server.dll
        test ! -d /src/tests
    ' >> "$CASE_DIR/command.log" 2>&1 || write_result false ServerPayloadMissing 2
    docker run --rm --user 1654:1654 --network none --entrypoint /bin/sh "$image" -c 'test -r /app/Antiphon.Server.dll' \
        >> "$CASE_DIR/command.log" 2>&1 || write_result false ServerNotReadable 2
    write_result true '' 0
}

case_runner_payload() {
    build_image runner "$CHECKOUT/docker/session-runner-grok/Dockerfile" "$CHECKOUT" runtime || write_result false RunnerBuildFailed 2
    local image
    image="$(tag runner)"
    require_image_sha "$image"
    run_sh "$image" '
        test -x /app/Antiphon.PtyHost
        test -f /app/libporta_pty.so
        test -f /app/Antiphon.PtyHost.runtimeconfig.json
        test -f /app/Antiphon.PtyHost.deps.json
        test ! -e /usr/local/bin/docker
        test ! -e /opt/antiphon-tests/fakegrok/fakegrok
        test ! -e /app/Antiphon.DockerStack.Fixture.dll
    ' >> "$CASE_DIR/command.log" 2>&1 || write_result false RunnerPayloadMissing 2
    write_result true '' 0
}

case_testing_payload() {
    build_image session-testing "$CHECKOUT/docker/session-runner-grok/Dockerfile" "$CHECKOUT" session-testing || write_result false TestingBuildFailed 2
    local image
    image="$(tag session-testing)"
    require_image_sha "$image"
    # CARD-0604 V-1 (live) and R-5/G-40. Every payload the persistent runner needs is present,
    # INCLUDING Cut B's custody mechanism -- this image is now a supported producer. What must
    # never appear in it is the Windows backend: a session-testing image whose advertisement
    # mentions windows-job-v1 would be claiming a job object it has no kernel for.
    run_sh "$image" '
        test -x /usr/local/bin/docker
        test -x /usr/local/lib/docker/cli-plugins/docker-compose
        test -x /usr/local/bin/dockerd
        test -x /usr/local/bin/containerd
        test -x /usr/local/bin/containerd-shim-runc-v2
        test -x /usr/local/bin/runc
        test -x /usr/local/bin/docker-init
        test -x /usr/local/bin/docker-proxy
        test -x /usr/local/bin/ctr
        test -x /usr/local/bin/pwsh
        test -x /usr/local/bin/antiphon-dind-entrypoint.sh
        test -x /usr/local/bin/antiphon-custody-enter
        test -x /usr/local/bin/antiphon-custody-kill
        test -f /etc/sudoers.d/antiphon-custody
        test "$(stat -c %U:%G:%a /usr/local/bin/antiphon-custody-enter)" = "root:root:755"
        test "$(stat -c %U:%G:%a /usr/local/bin/antiphon-custody-kill)" = "root:root:755"
        test "$(stat -c %U:%G:%a /etc/sudoers.d/antiphon-custody)" = "root:root:440"
        test -f /etc/docker/daemon.json
        test -f /etc/antiphon/ssh_config
        test -f /etc/antiphon/github_known_hosts
        test -f /etc/gitconfig
        test -x /opt/antiphon-tests/fakegrok/fakegrok
        test -x /opt/antiphon-tests/fakegrok-linux.sh
        getent group docker-nested
        iptables --version | grep -q legacy
        dotnet --list-sdks | grep -q "^10\."
        dotnet --list-runtimes | grep -q "Microsoft.AspNetCore.App 9\."
        dotnet --list-runtimes | grep -q "Microsoft.AspNetCore.App 10\."
        node --version
        ssh -V
        grep -q linux-cgroup-v1 /usr/local/bin/antiphon-custody-enter || true
        ! grep -a -q windows-job-v1 /etc/sudoers.d/antiphon-custody
    ' >> "$CASE_DIR/command.log" 2>&1 || write_result false TestingPayloadMissing 2
    # The stage ends USER 0:0 so the entrypoint can start dockerd, and drops to 1654 itself; a
    # session still runs as 1654, which is what this asserts.
    docker run --rm --user 1654:1654 --network none --entrypoint /bin/sh "$image" -c 'id -u' > "$CASE_DIR/uid.txt"
    if [ "$(tr -d "[:space:]" < "$CASE_DIR/uid.txt")" != "1654" ]; then
        write_result false TestingNotNonRoot 2
    fi
    # R-5/G-40: the runtime and receipt-probe targets gain none of it -- no engine, no sudo,
    # and no custody helpers. A sudo grant in an image with no custody root to constrain
    # anything is a grant with everything to lose and nothing to gain.
    build_image runner "$CHECKOUT/docker/session-runner-grok/Dockerfile" "$CHECKOUT" runtime || write_result false RunnerBuildFailed 2
    run_sh "$(tag runner)" '
        test ! -e /usr/local/bin/docker
        test ! -e /usr/local/bin/dockerd
        test ! -e /usr/local/bin/antiphon-dind-entrypoint.sh
        test ! -e /etc/docker/daemon.json
        test ! -e /usr/bin/sudo
    ' >> "$CASE_DIR/command.log" 2>&1 || write_result false RuntimeGainedTestPayload 2
    write_result true '' 0
}

case_child_server() {
    build_image child-server "$CHECKOUT/Dockerfile" "$CHECKOUT" || write_result false ChildServerBuildFailed 2
    local image
    image="$(tag child-server)"
    require_image_sha "$image"
    docker image inspect -f '{{.Id}}' "$image" > "$CASE_DIR/image-id.txt"
    printf '%s\n' "$SHA" > "$CASE_DIR/source-sha.txt"
    run_sh "$image" 'test -f /app/Antiphon.Server.dll && test -f /app/wwwroot/index.html' \
        >> "$CASE_DIR/command.log" 2>&1 || write_result false ChildServerPayloadMissing 2
    write_result true '' 0
}

case_child_runner() {
    build_image child-runner "$CHECKOUT/docker/session-runner-grok/Dockerfile" "$CHECKOUT" runtime || write_result false ChildRunnerBuildFailed 2
    local image
    image="$(tag child-runner)"
    require_image_sha "$image"
    run_sh "$image" '
        test -x /app/Antiphon.PtyHost
        test ! -e /usr/local/bin/docker
    ' >> "$CASE_DIR/command.log" 2>&1 || write_result false ChildRunnerPayloadMissing 2
    write_result true '' 0
}

case_test_image() {
    build_image test-runner "$CHECKOUT/docker/tests/Dockerfile" "$CHECKOUT" test-runner || write_result false TestImageBuildFailed 2
    local image
    image="$(tag test-runner)"
    require_image_sha "$image"
    run_sh "$image" '
        test -f /src/Antiphon.sln
        test -f /src/tests/Shared/TestClassificationMetadata.cs
        test -f /src/scripts/test-client.ps1
        test ! -e /src/.git
        test ! -d /src/client/node_modules
        command -v pwsh
        command -v git
        command -v node
        command -v npm
    ' >> "$CASE_DIR/command.log" 2>&1 || write_result false TestImagePayloadMissing 2
    write_result true '' 0
}

case_receipt_runner() {
    build_image receipt-probe "$CHECKOUT/docker/session-runner-grok/Dockerfile" "$CHECKOUT" receipt-probe || write_result false ReceiptRunnerBuildFailed 2
    local image
    image="$(tag receipt-probe)"
    require_image_sha "$image"
    run_sh "$image" '
        test -x /opt/antiphon-tests/fakegrok/fakegrok
        test -x /opt/antiphon-tests/fakegrok-linux.sh
        test ! -e /usr/local/bin/docker
        test ! -e /usr/local/lib/docker/cli-plugins/docker-compose
    ' >> "$CASE_DIR/command.log" 2>&1 || write_result false ReceiptRunnerPayloadMissing 2
    write_result true '' 0
}

case_fixture_image() {
    build_image delivery-fixture "$CHECKOUT/docker/tests/Dockerfile" "$CHECKOUT" delivery-fixture || write_result false FixtureBuildFailed 2
    local image
    image="$(tag delivery-fixture)"
    require_image_sha "$image"
    run_sh "$image" '
        test -f /fixture/Antiphon.DockerStack.Fixture.dll
        test -f /fixture/Antiphon.Server.dll
        test -f /fixture/wwwroot/index.html
        test ! -e /usr/local/bin/docker
    ' >> "$CASE_DIR/command.log" 2>&1 || write_result false FixturePayloadMissing 2
    write_result true '' 0
}

case_deployment_state() {
    require_lane nested
    ensure_child
    local live
    live="$(version_sha)"
    printf '%s\n' "$live" > "$CASE_DIR/version.txt"
    if [ "$live" != "$SHA" ]; then
        write_result false RevisionMismatch 2
    fi
    curl -fsS "$CHILD_BASE/" | head -c 400 > "$CASE_DIR/index-head.txt" || write_result false UiMissing 2
    if ! grep -q -E 'html|script|Antiphon' "$CASE_DIR/index-head.txt"; then
        write_result false UiMissing 2
    fi
    compose_child exec -T postgres psql -U antiphon -d antiphon -c 'CREATE TABLE IF NOT EXISTS c590_marker(id int primary key); INSERT INTO c590_marker VALUES (1) ON CONFLICT DO NOTHING;' \
        >> "$CASE_DIR/command.log" 2>&1 || write_result false MarkerInsertFailed 2
    docker run --rm --user 0 --entrypoint /bin/sh -v "${CHILD_PROJECT}_work:/work" "$(tag child-server)" -c 'echo marker > /work/c590-workspace-marker && chown 1654:1654 /work/c590-workspace-marker'
    compose_child stop >> "$CASE_DIR/command.log" 2>&1
    compose_child up -d --no-build >> "$CASE_DIR/command.log" 2>&1
    if ! wait_url "$CHILD_BASE/health"; then
        write_result false RestartUnhealthy 2
    fi
    local marker_count workspace
    marker_count="$(compose_child exec -T postgres psql -U antiphon -d antiphon -tAc 'SELECT count(*) FROM c590_marker;')"
    workspace="$(docker run --rm --user 0 --entrypoint /bin/sh -v "${CHILD_PROJECT}_work:/work" "$(tag child-server)" -c 'cat /work/c590-workspace-marker')"
    if [ "$(echo "$marker_count" | tr -d '[:space:]')" != "1" ] || [ "$workspace" != "marker" ]; then
        write_result false RetentionFailed 2
    fi
    docker volume inspect "${CHILD_PROJECT}_pgdata" >/dev/null
    # The child is torn down with its own volumes: it is the throwaway stack, not a deployment.
    compose_child down -v --remove-orphans >> "$CASE_DIR/command.log" 2>&1 || true
    write_result true '' 0
}

case_client_lint() {
    case_test_image
    # case_test_image exits on success. Reached only if write_result did not exit.
}

# CARD-0604 D-6: the session's own shell runs the roster. The runner image carries SDK 10,
# runtimes 9 and 10, Node 22 and pwsh, so there is no test container and no sibling socket; the
# sibling test lane is retired. Testcontainers reaches the nested daemon on the default endpoint
# and maps its ports onto this very process's loopback (D-5), unmodified.
run_client() {
    local script="$1"
    ( cd "$CHECKOUT" && bash -lc "$script" ) > "$CASE_DIR/command.log" 2>&1
}

case_client_lint_body() {
    require_lane nested
    if ! run_client 'npm --prefix client ci && npm --prefix client run build && npm --prefix client run lint'; then
        write_result false ClientLintFailed 2
    fi
    write_result true '' 0
}

case_client_tests_body() {
    require_lane nested
    if ! run_client "npm --prefix client ci && pwsh -NoProfile -File scripts/test-client.ps1 -JsonResultPath '$CASE_DIR/client.json'"; then
        write_result false ClientTestsFailed 2
    fi
    if [ ! -s "$CASE_DIR/client.json" ]; then
        write_result false ClientJsonMissing 2
    fi
    # Shell, not python3 (D-6). The frozen Vitest floor is 102 files with zero failures.
    local total failed
    total="$(tr ',' '\n' < "$CASE_DIR/client.json" | sed -n 's/.*"numTotalTests"[[:space:]]*:[[:space:]]*\([0-9]*\).*/\1/p' | head -n 1)"
    failed="$(tr ',' '\n' < "$CASE_DIR/client.json" | sed -n 's/.*"numFailedTests"[[:space:]]*:[[:space:]]*\([0-9]*\).*/\1/p' | head -n 1)"
    printf 'total=%s failed=%s\n' "${total:-0}" "${failed:-0}" > "$CASE_DIR/client-counts.txt"
    if [ -z "$total" ] || [ "$total" -lt 102 ] || [ "${failed:-1}" -ne 0 ]; then
        write_result false ClientTestsShort 2
    fi
    write_result true '' 0
}

run_dotnet() {
    local project="$1" filter="$2" no_build="$3" min="$4" name="$5" broker="$6"
    local broker_env="0"
    if [ "$broker" = "1" ]; then broker_env="1"; fi
    local build_args=()
    if [ "$no_build" = "1" ]; then
        build_args+=(-NoBuild)
    fi
    (
        cd "$CHECKOUT"
        SessionRunner__BaseUrl=http://127.0.0.1:1 \
        SessionRunner__Enabled=false \
        MSBUILDDISABLENODEREUSE=1 \
        DOTNET_CLI_TELEMETRY_OPTOUT=1 \
        NUGET_PACKAGES=/work/.nuget \
        ANTIPHON_BROKER_TESTS="$broker_env" \
        pwsh -NoProfile -File scripts/run-checkpoint.ps1 \
            -Name "$name" \
            -Project "$project" \
            -OutputPath bin-c604/ \
            -Filter "$filter" \
            -ResultsRoot "$CASE_DIR/trx" \
            -MinExecuted "$min" \
            "${build_args[@]}"
    ) > "$CASE_DIR/command.log" 2>&1
}

case_dotnet() {
    local filter=""
    if [ -n "${C590_FILTER_FILE:-}" ] && [ -f "$C590_FILTER_FILE" ]; then
        filter="$(tr -d '\r' < "$C590_FILTER_FILE")"
    fi
    if [ -z "$filter" ]; then
        write_result false FilterMissing 2
    fi
    require_lane nested
    local code=0
    run_dotnet "${C590_PROJECT:?}" "$filter" "${C590_NOBUILD:-0}" "${C590_MIN:-1}" "${C590_CP:-dotnet}" "${C590_BROKER:-0}" || code=$?
    if [ "$code" -ne 0 ]; then
        write_result false "DotnetFilterFailed exit=$code" "$code"
    fi
    write_result true '' 0
}

case_messaging() {
    export C590_PROJECT="tests/Antiphon.Messaging.Tests"
    export C590_NOBUILD=0
    export C590_BROKER=1
    export C590_CP="${C590_CP:-CP-19}"
    if [ ! -f "${C590_FILTER_FILE:-}" ]; then
        printf '%s\n' '/*/*/*/*' > "$CASE_DIR/messaging-filter.txt"
        export C590_FILTER_FILE="$CASE_DIR/messaging-filter.txt"
    fi
    case_dotnet
}

case_denied_socket() {
    build_image test-runner "$CHECKOUT/docker/tests/Dockerfile" "$CHECKOUT" test-runner || write_result false TestImageBuildFailed 2
    set +e
    docker run --rm --network none --entrypoint /bin/sh "$(tag test-runner)" -c 'command -v docker || ls /var/run/docker.sock' \
        > "$CASE_DIR/command.log" 2>&1
    local code=$?
    set -e
    if [ "$code" -eq 0 ] && grep -q /var/run/docker.sock "$CASE_DIR/command.log"; then
        write_result false SocketStillVisible 2
    fi
    write_result true '' 0
}

case_cleanup() {
    require_lane nested
    local name="c604-${RUN}-child"
    docker run -d --name "$name" --label "c604-run=$RUN" --label "c604-owner=child" alpine:3.20 sleep 600 \
        >> "$CASE_DIR/command.log" 2>&1 || write_result false ChildCreateFailed 2
    local id
    id="$(docker inspect -f '{{.Id}}' "$name")"
    printf '%s\n' "$id" > "$CASE_DIR/child-id.txt"
    # Export the run's evidence index before the child goes, so an interrupted copy is visible.
    find "$EVIDENCE_ROOT" -maxdepth 2 -type d > "$CASE_DIR/evidence-index.txt"
    docker rm -f "$name" >> "$CASE_DIR/command.log" 2>&1
    if docker inspect "$id" >/dev/null 2>&1; then
        write_result false ChildSurvived 2
    fi
    # The runner that owns this nested daemon must be untouched by its child's removal.
    if ! docker info >/dev/null 2>&1; then
        write_result false NestedDaemonLost 2
    fi
    write_result true '' 0
}

case_interrupted() {
    local name="c604-${RUN}-residue"
    docker run -d --name "$name" --label "c604-run=$RUN" --label "c604-owner=child" alpine:3.20 sleep 600 \
        >> "$CASE_DIR/command.log" 2>&1 || write_result false ResidueCreateFailed 2
    local id
    id="$(docker inspect -f '{{.Id}}' "$name")"
    printf '%s\n' "$id" > "$CASE_DIR/owned-id.txt"
    printf 'incomplete\n' > "$CASE_DIR/export-state.txt"
    if ! docker inspect "$id" >/dev/null 2>&1; then
        write_result false ResidueMissing 2
    fi
    local label
    label="$(docker inspect -f '{{index .Config.Labels "c604-owner"}}' "$id")"
    if [ "$label" != "child" ]; then
        write_result false IdentityChanged 2
    fi
    docker rm -f "$name" >> "$CASE_DIR/command.log" 2>&1
    if docker inspect "$id" >/dev/null 2>&1; then
        write_result false ResidueSurvived 2
    fi
    write_result true '' 0
}

context_probe() {
    local ignore_source="$1" name="$2" required="$3"
    local image ctx
    image="$(tag "$name")"
    ctx="$ROOT/context-$name"
    rm -rf "$ctx"
    mkdir -p "$ctx"
    cp "$ignore_source" "$ctx/probe.Dockerfile.dockerignore"
    cat > "$ctx/probe.Dockerfile" <<'EOF'
FROM busybox:1.36
COPY . /context
EOF
    # Sentinels live beside a copy of the ignore rules. The real checkout is the context
    # so Docker applies the ignore file to the files the engine actually sees.
    local sentinels=(
        ".antiphon/case.json"
        "client/.env.local"
        "scratch/auth.json"
        ".grok/config.toml"
        "scratch/key.pfx"
        "scratch/key.pem"
        "server/bin/x.dll"
        "server/bin-pc/x.dll"
        "server/obj/x"
        "client/node_modules/x"
        "workspace/owned.txt"
        "logs/test.log"
        "nested-git/.git/HEAD"
        "git-pointer/.git"
    )
    local rel
    for rel in "${sentinels[@]}"; do
        mkdir -p "$CHECKOUT/$(dirname "$rel")"
        printf 'sentinel\n' > "$CHECKOUT/$rel"
    done
    cp "$ctx/probe.Dockerfile" "$CHECKOUT/probe.Dockerfile"
    cp "$ctx/probe.Dockerfile.dockerignore" "$CHECKOUT/probe.Dockerfile.dockerignore"
    cleanup_sentinels() {
        local rel
        rm -f "$CHECKOUT/probe.Dockerfile" "$CHECKOUT/probe.Dockerfile.dockerignore"
        for rel in "${sentinels[@]}"; do
            rm -rf "$CHECKOUT/$rel"
        done
        rm -rf "$CHECKOUT/git-pointer" "$CHECKOUT/nested-git" "$CHECKOUT/scratch" \
            "$CHECKOUT/.grok" "$CHECKOUT/.antiphon" "$CHECKOUT/workspace" \
            "$CHECKOUT/logs" "$CHECKOUT/server/bin-pc" "$CHECKOUT/client/node_modules"
    }
    set +e
    docker build -f "$CHECKOUT/probe.Dockerfile" -t "$image" "$CHECKOUT" > "$CASE_DIR/build.log" 2>&1
    local code=$?
    set -e
    cleanup_sentinels
    if [ "$code" -ne 0 ]; then
        write_result false ContextProbeBuildFailed 2
    fi
    local cid
    cid="$(docker create "$image")"
    rm -rf "$CASE_DIR/context"
    mkdir -p "$CASE_DIR/context"
    docker cp "$cid:/context" "$CASE_DIR/context-copy" >> "$CASE_DIR/command.log" 2>&1
    docker rm "$cid" >/dev/null
    # Shell, not python3 (D-6): the nested lane's image has no interpreter.
    if ! context_check "$CASE_DIR/context-copy" "$required" > "$CASE_DIR/context-check.txt"
    then
        docker image rm "$image" >/dev/null 2>&1 || true
        write_result false ContextSentinelLeak 2
    fi
    rm -rf "$CASE_DIR/context" "$CASE_DIR/context-copy"
    docker image rm "$image" >/dev/null 2>&1 || true
    write_result true '' 0
}

case_git_smoke() {
    # CARD-0604 D-8. The push credential is the repo-scoped deploy key that lives only on server2,
    # materialised by the entrypoint at /run/antiphon/deploy-key (0400, uid 1654) on a tmpfs, and
    # wired through the baked /etc/gitconfig and /etc/antiphon/ssh_config. The smoke runs in the
    # session's own shell: there is no desktop-sourced token and no per-run secret bind any more.
    require_lane nested
    if [ ! -r /run/antiphon/deploy-key ]; then
        write_result false DeployKeyUnavailable 2
    fi
    local perms
    perms="$(stat -c '%u %a' /run/antiphon/deploy-key)"
    printf '%s\n' "$perms" > "$CASE_DIR/deploy-key-mode.txt"
    if [ "$perms" != "1654 400" ]; then
        write_result false DeployKeyMode 2
    fi
    ssh -F /etc/antiphon/ssh_config -T git@github.com > "$CASE_DIR/ssh-banner.txt" 2>&1 || true
    scrub_file "$CASE_DIR/ssh-banner.txt"
    if ! grep -q 'successfully authenticated' "$CASE_DIR/ssh-banner.txt"; then
        write_result false DeployKeyNotAuthenticated 2
    fi

    local branch="throwaway/c604-credential-smoke-$RUN"
    local work="/tmp/c604-smoke-$RUN"
    rm -rf "$work"
    # Fetches stay anonymous HTTPS; only the push goes over SSH (gitconfig pushInsteadOf).
    if ! git clone --depth 1 --branch "$BRANCH" https://github.com/michal-ciechan/Antiphon.git "$work" \
        >> "$CASE_DIR/command.log" 2>&1; then
        scrub_file "$CASE_DIR/command.log"
        write_result false GitCloneFailed 2
    fi
    if ! (
        set -eu
        cd "$work"
        git checkout -b "$branch"
        printf 'c604 credential smoke %s\n' "$RUN" > c604-credential-smoke.txt
        git add c604-credential-smoke.txt
        git -c user.name=c604-smoke -c user.email=c604-smoke@localhost commit -m "test(CARD-0604): credential smoke $RUN"
        git push origin "HEAD:$branch"
        git rev-parse HEAD
    ) > "$CASE_DIR/push.txt" 2>> "$CASE_DIR/command.log"; then
        scrub_file "$CASE_DIR/command.log"
        write_result false GitPushFailed 2
    fi
    scrub_file "$CASE_DIR/command.log"
    local pushed
    pushed="$(tail -n 1 "$CASE_DIR/push.txt" | tr -d '[:space:]')"
    printf '%s\n' "$pushed" > "$CASE_DIR/pushed-sha.txt"
    printf '%s\n' "$branch" > "$CASE_DIR/branch.txt"
    if [ "${#pushed}" -ne 40 ]; then
        write_result false GitPushShaMissing 2
    fi

    # The smoke owns its branch and deletes it: a throwaway/ branch left on origin is residue.
    if ! git -C "$work" push origin --delete "$branch" >> "$CASE_DIR/command.log" 2>&1; then
        scrub_file "$CASE_DIR/command.log"
        write_result false SmokeBranchNotDeleted 2
    fi
    if git -C "$work" ls-remote --exit-code --heads origin "$branch" >/dev/null 2>&1; then
        write_result false SmokeBranchSurvived 2
    fi
    printf 'true\n' > "$CASE_DIR/deleted.txt"
    rm -rf "$work"
    write_result true '' 0
}

case_handoff() {
    # CARD-0604 V-23: after the desktop CLI disconnects, the persistent runner is still up, still
    # registered with production, and the run's evidence index is complete. Host lane: this is
    # about the standing deployment, not about any stack this run created.
    require_lane host
    docker ps --filter "name=${HOST_PROJECT}-session-runner" --format '{{.Names}} {{.Status}}' > "$CASE_DIR/ps.txt"
    if ! grep -q "$HOST_PROJECT" "$CASE_DIR/ps.txt"; then
        write_result false RunnerNotRunning 2
    fi
    if ! grep -qi 'up' "$CASE_DIR/ps.txt"; then
        write_result false RunnerNotUp 2
    fi
    if ! curl -fsS "${C604_SERVER_ORIGIN:?}/api/session-runners/server2/status" > "$CASE_DIR/status.json"; then
        write_result false RunnerStatusUnavailable 2
    fi
    if ! grep -q '"available"[[:space:]]*:[[:space:]]*true' "$CASE_DIR/status.json"; then
        write_result false RunnerNotRegistered 2
    fi
    find "$EVIDENCE_ROOT" -maxdepth 2 -type d > "$CASE_DIR/evidence-index.txt"
    if [ ! -s "$CASE_DIR/evidence-index.txt" ]; then
        write_result false EvidenceIndexEmpty 2
    fi
    write_result true '' 0
}

# =============================================================================================
# CARD-0604 S4: the host lane. These run on server2's own shell against the HOST daemon and are
# the only cases allowed to change standing state. They never build or run a test, never touch a
# foreign project, and never prune the host daemon (D-9).
# =============================================================================================

SERVER2_COMPOSE="$CHECKOUT/docker-compose.server2-runner.yml"
SERVER2_TEMP_COMPOSE="$CHECKOUT/docker-compose.server2-runner.temp.yml"
SERVER2_ENV="$SERVER2_ROOT/secrets/stack.env"
SERVER2_TEMP_ENV="$SERVER2_ROOT/secrets/stack.temp.env"
TEMP_PROJECT="antiphon-runner-temp"
DEPLOY_KEY="$SERVER2_ROOT/secrets/deploy_key"
PHONE_HOME_SECRET="$SERVER2_ROOT/secrets/phone-home"
# CARD-0628 D-1: the Claude setup-token file. The desktop bridge streams it from the vault over SSH
# stdin before this script runs; nothing here ever reads its contents.
CLAUDE_OAUTH_TOKEN_PATH="$SERVER2_ROOT/secrets/claude_oauth_token"
# CARD-0631 D-9 (amended): the runner's git identity, a non-secret file beside the secrets it boots
# with. Created from stack.env's RUNNER_GIT_USER_NAME/EMAIL (or these defaults) only when missing.
GIT_IDENTITY_PATH="$SERVER2_ROOT/secrets/gitconfig"
GIT_IDENTITY_DEFAULT_NAME="antiphon-server2-runner"
GIT_IDENTITY_DEFAULT_EMAIL="antiphon-server2-runner@users.noreply.github.com"
GIT_IDENTITY_MOUNT="/run/antiphon/gitconfig"
# CARD-0660 (amended): the runner's Codex home, a DIRECTORY beside the secrets it boots with and
# bind-mounted read-write at CODEX_HOME. It holds the operator's ChatGPT sign-in, so it belongs to
# the runner uid at 0700 and nothing here ever reads, lists or copies what is inside it.
CODEX_HOME_PATH="$SERVER2_ROOT/secrets/codex"
CODEX_HOME_OWNER="1654:1654"
# CARD-0817: one operator-provisioned token directory shared by both runners, read-only in each.
GITHUB_TOKEN_DIR_PATH="$SERVER2_ROOT/secrets/github-token"
GITHUB_TOKEN_DIR_OWNER="1654:1654"
# CARD-0631 D-10: the anonymous origin RunnerWorkspaceService clones from.
RUNNER_CHECKOUT_ORIGIN="https://github.com/michal-ciechan/Antiphon.git"
RUNNER_CHECKOUT_DEFAULT="/work/repos/antiphon"

# The tag the project is DEPLOYED at, which is not this run's sha: a case that only restarts or
# inspects the standing runner must compose the image that is actually there. Deriving it from $SHA
# made `up -d --no-build` look for a tag that was never built, try to PULL it, and leave the runner
# stopped. deploy-parent is the one case that writes this file, and the only one that may change it.
deployed_sha12() {
    # CARD-1105. Set only while a resume re-renders the journal digest. Cleared before seed and up.
    if [ "${C1008_RESUME:-0}" = 1 ] && [[ "${C1008_RESUME_DIGEST_SHA12:-}" =~ ^[0-9a-f]{12}$ ]]; then
        printf '%s' "$C1008_RESUME_DIGEST_SHA12"
        return 0
    fi
    local from_env=""
    if [ -f "$SERVER2_ENV" ]; then
        from_env="$(sed -n 's/^SOURCE_SHA12=//p' "$SERVER2_ENV" | head -n 1 | tr -d '[:space:]')"
    fi
    if [ -n "$from_env" ]; then
        printf '%s' "$from_env"
    else
        printf '%s' "${SHA:0:12}"
    fi
}

compose_host() {
    local sha12 PhoneHome__WorkspaceSlots__Enabled PhoneHome__WorkspaceSlots__ScheduledExecute
    PhoneHome__WorkspaceSlots__Enabled="$(runner_workspace_slots_setting "$SERVER2_ENV")" \
        || write_result false RunnerWorkspaceSlotsSettingInvalid 2
    PhoneHome__WorkspaceSlots__ScheduledExecute="$(runner_workspace_slots_setting "$SERVER2_ENV" PhoneHome__WorkspaceSlots__ScheduledExecute)" \
        || write_result false RunnerWorkspaceSlotsSettingInvalid 2
    local PhoneHome__WorkspaceSlots__PoolDiskBudgetGiB
    PhoneHome__WorkspaceSlots__PoolDiskBudgetGiB="$(runner_workspace_slots_setting "$SERVER2_ENV" PhoneHome__WorkspaceSlots__PoolDiskBudgetGiB)" \
        || write_result false RunnerWorkspaceSlotsSettingInvalid 2
    local ANTIPHON_LINUX_COMPILER_POLICY
    ANTIPHON_LINUX_COMPILER_POLICY="$(runner_linux_compiler_policy "$SERVER2_ENV")" \
        || write_result false RunnerLinuxCompilerPolicySettingInvalid 2
    sha12="$(deployed_sha12)"
    ANTIPHON_DEPLOY_KEY_FILE="$DEPLOY_KEY" \
    PHONE_HOME_SECRET_FILE="$PHONE_HOME_SECRET" \
    CLAUDE_OAUTH_TOKEN_FILE="$CLAUDE_OAUTH_TOKEN_PATH" \
    RUNNER_GIT_IDENTITY_FILE="$GIT_IDENTITY_PATH" \
    RUNNER_CODEX_HOME_DIR="$CODEX_HOME_PATH" \
    RUNNER_GITHUB_TOKEN_DIR="$GITHUB_TOKEN_DIR_PATH" \
    PHONE_HOME_SERVER_ORIGIN="${C604_SERVER_ORIGIN:?}" \
    PhoneHome__WorkspaceSlots__Enabled="$PhoneHome__WorkspaceSlots__Enabled" \
    PhoneHome__WorkspaceSlots__ScheduledExecute="$PhoneHome__WorkspaceSlots__ScheduledExecute" \
    PhoneHome__WorkspaceSlots__PoolDiskBudgetGiB="$PhoneHome__WorkspaceSlots__PoolDiskBudgetGiB" \
    ANTIPHON_LINUX_COMPILER_POLICY="$ANTIPHON_LINUX_COMPILER_POLICY" \
    SOURCE_SHA12="$sha12" \
    BUILD_SLOTS_SHA12="$(broker_sha12)" \
    SOURCE_REVISION="$SHA" \
    COMPOSE_PROJECT_NAME="$HOST_PROJECT" \
    docker compose -p "$HOST_PROJECT" \
        -f "${C1008_COMPOSE_DIR:-$CHECKOUT}/docker-compose.server2-runner.yml" \
        --project-directory "$CHECKOUT" "$@"
}

broker_sha12() {
    local pinned
    pinned="$(stack_env_value BUILD_SLOTS_SHA12)"
    printf '%s' "${pinned:-${SHA:0:12}}"
}

compose_temp() {
    local PhoneHome__WorkspaceSlots__Enabled PhoneHome__WorkspaceSlots__ScheduledExecute
    PhoneHome__WorkspaceSlots__Enabled="$(runner_workspace_slots_setting "$SERVER2_TEMP_ENV")" \
        || write_result false RunnerWorkspaceSlotsSettingInvalid 2
    PhoneHome__WorkspaceSlots__ScheduledExecute="$(runner_workspace_slots_setting "$SERVER2_TEMP_ENV" PhoneHome__WorkspaceSlots__ScheduledExecute)" \
        || write_result false RunnerWorkspaceSlotsSettingInvalid 2
    local PhoneHome__WorkspaceSlots__PoolDiskBudgetGiB
    PhoneHome__WorkspaceSlots__PoolDiskBudgetGiB="$(runner_workspace_slots_setting "$SERVER2_TEMP_ENV" PhoneHome__WorkspaceSlots__PoolDiskBudgetGiB)" \
        || write_result false RunnerWorkspaceSlotsSettingInvalid 2
    local ANTIPHON_LINUX_COMPILER_POLICY
    ANTIPHON_LINUX_COMPILER_POLICY="$(runner_linux_compiler_policy "$SERVER2_TEMP_ENV")" \
        || write_result false RunnerLinuxCompilerPolicySettingInvalid 2
    ANTIPHON_DEPLOY_KEY_FILE="$DEPLOY_KEY" \
    PHONE_HOME_SECRET_FILE="$PHONE_HOME_SECRET" \
    CLAUDE_OAUTH_TOKEN_FILE="$CLAUDE_OAUTH_TOKEN_PATH" \
    RUNNER_GIT_IDENTITY_FILE="$GIT_IDENTITY_PATH" \
    RUNNER_CODEX_HOME_DIR="$CODEX_HOME_PATH" \
    RUNNER_GITHUB_TOKEN_DIR="$GITHUB_TOKEN_DIR_PATH" \
    PHONE_HOME_SERVER_ORIGIN="${C604_SERVER_ORIGIN:?}" \
    PhoneHome__WorkspaceSlots__Enabled="$PhoneHome__WorkspaceSlots__Enabled" \
    PhoneHome__WorkspaceSlots__ScheduledExecute="$PhoneHome__WorkspaceSlots__ScheduledExecute" \
    PhoneHome__WorkspaceSlots__PoolDiskBudgetGiB="$PhoneHome__WorkspaceSlots__PoolDiskBudgetGiB" \
    ANTIPHON_LINUX_COMPILER_POLICY="$ANTIPHON_LINUX_COMPILER_POLICY" \
    SOURCE_SHA12="${SHA:0:12}" \
    SOURCE_REVISION="$SHA" \
    BUILD_SLOTS_SHA12="$(broker_sha12)" \
    RUNNER_GROK_STORE_DIR="${RUNNER_GROK_STORE_DIR:-}" \
    docker compose -p "$TEMP_PROJECT" \
        -f "${C1008_COMPOSE_DIR:-$CHECKOUT}/docker-compose.server2-runner.yml" \
        -f "${C1008_COMPOSE_DIR:-$CHECKOUT}/docker-compose.server2-runner.temp.yml" \
        --project-directory "$CHECKOUT" \
        --env-file "$SERVER2_TEMP_ENV" "$@"
}

ensure_build_slots_broker() {
    if ! docker network inspect antiphon-build-slots >/dev/null 2>&1; then
        docker network create antiphon-build-slots >> "$CASE_DIR/command.log" 2>&1 \
            || write_result false BuildSlotsNetworkFailed 2
    fi
    if [ -z "$(stack_env_value BUILD_SLOTS_SHA12)" ]; then
        printf 'BUILD_SLOTS_SHA12=%s\n' "${SHA:0:12}" >> "$SERVER2_ENV"
    fi
    compose_host --profile broker up -d --no-build build-slots >> "$CASE_DIR/command.log" 2>&1 \
        || write_result false BuildSlotsBrokerFailed 2
    local broker i
    broker="$(compose_host --profile broker ps -q build-slots)"
    if [ -z "$broker" ]; then write_result false BuildSlotsBrokerFailed 2; fi
    for i in $(seq 1 30); do
        if docker inspect -f '{{.State.Health.Status}}' "$broker" 2>/dev/null | grep -qx healthy; then return; fi
        sleep 5
    done
    write_result false BuildSlotsBrokerUnhealthy 2
}

runner_container() {
    docker ps --filter "name=${HOST_PROJECT}-session-runner" --format '{{.Names}}' | head -n 1
}

# D-9: retire the CARD-0590 leftovers AFTER writing the inventory, and touch nothing else. The
# host daemon is shared with am-service, traefik, windmill and schoolrevision-*; `prune` on it is
# forbidden, here and everywhere.
retire_c590_leftovers() {
    docker ps -a --format '{{.Names}}\t{{.Image}}\t{{.Status}}' > "$CASE_DIR/inventory-containers.txt"
    docker volume ls --format '{{.Name}}' > "$CASE_DIR/inventory-volumes.txt"
    docker images --format '{{.Repository}}:{{.Tag}}\t{{.ID}}\t{{.Size}}' > "$CASE_DIR/inventory-images.txt"

    local project
    for project in $(docker ps -a --format '{{.Label "com.docker.compose.project"}}' | sort -u); do
        case "$project" in
            c590[0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f])
                printf 'retiring project %s\n' "$project" >> "$CASE_DIR/retired.txt"
                docker compose -p "$project" down -v --remove-orphans >> "$CASE_DIR/command.log" 2>&1 || true
                ;;
        esac
    done
    local image
    for image in $(docker images --format '{{.Repository}}:{{.Tag}}' | grep -E '^antiphon-c590-' || true); do
        printf 'retiring image %s\n' "$image" >> "$CASE_DIR/retired.txt"
        docker image rm "$image" >> "$CASE_DIR/command.log" 2>&1 || true
    done
    # Volumes a c590 run created OUTSIDE its compose project (the node_modules and bin/obj caches
    # the old sibling test lane made with `docker volume create`) are not removed by `down -v`.
    # The pattern is anchored on the run-scoped project prefix, so it can never reach a foreign
    # volume: am-service, gym-stat, schoolrevision and the rest share this daemon.
    local volume
    for volume in $(docker volume ls -q | grep -E '^c590[0-9a-f]{12}_' || true); do
        printf 'retiring volume %s\n' "$volume" >> "$CASE_DIR/retired.txt"
        docker volume rm "$volume" >> "$CASE_DIR/command.log" 2>&1 || true
    done
    touch "$CASE_DIR/retired.txt"
}

# D-5: deploy-parent builds antiphon-server2/{server,session-testing}:<sha12> on every run and
# never removed the pair it superseded, so each round left ~2.2 GB behind on a shared host daemon
# (the CARD-0604 rounds alone accumulated several). Retire the superseded tags once the new
# deployment is proven, keeping the sha12 that is now running. The pattern is anchored on this
# project's own repository names, so it can never reach am-service, windmill, gym-stat or any
# other neighbour, and `prune` stays forbidden here as everywhere.
retire_superseded_server2_images() {
    local keep="$1" image temp_keep broker_keep live_temp_image live_broker_image
    temp_keep="$(sed -n 's/^SOURCE_SHA12=//p' "$SERVER2_TEMP_ENV" 2>/dev/null | head -n 1)"
    broker_keep="$(broker_sha12)"
    live_temp_image="$(docker ps --filter "label=com.docker.compose.project=$TEMP_PROJECT" --filter 'label=com.docker.compose.service=session-runner' --format '{{.Image}}' | head -n 1)"
    live_broker_image="$(docker ps --filter "label=com.docker.compose.project=$HOST_PROJECT" --filter 'label=com.docker.compose.service=build-slots' --format '{{.Image}}' | head -n 1)"
    for image in $(docker images --format '{{.Repository}}:{{.Tag}}' \
        | grep -E '^antiphon-server2/(server|session-testing):' || true); do
        if [ "$image" = "antiphon-server2/server:$keep" ] \
            || [ "$image" = "antiphon-server2/session-testing:$keep" ] \
            || [ "$image" = "antiphon-server2/server:$temp_keep" ] \
            || [ "$image" = "antiphon-server2/session-testing:$temp_keep" ] \
            || [ "$image" = "antiphon-server2/session-testing:$broker_keep" ] \
            || [ "$image" = "$live_temp_image" ] \
            || [ "$image" = "$live_broker_image" ]; then
            continue
        fi
        printf 'retiring image %s\n' "$image" >> "$CASE_DIR/retired.txt"
        docker image rm "$image" >> "$CASE_DIR/command.log" 2>&1 || true
    done
}

# One KEY=value line of the deployed stack.env, read BEFORE deploy-parent rewrites the file.
stack_env_value() {
    if [ -f "$SERVER2_ENV" ]; then
        sed -n "s/^$1=//p" "$SERVER2_ENV" | head -n 1
    fi
}

# Read one non-secret workspace-slot setting without sourcing the stack file.
# Normalize only to recognize malformed attempts; accept only the exact documented assignment.
runner_workspace_slots_setting() {
    local key="${2:-PhoneHome__WorkspaceSlots__Enabled}"
    local default_value=false
    local pattern='^(true|false)$'
    if [ "$key" = PhoneHome__WorkspaceSlots__PoolDiskBudgetGiB ]; then
        default_value=64
        pattern='^[1-9][0-9]*$'
    fi
    if [ ! -e "$1" ]; then printf '%s\n' "$default_value"; return 0; fi
    # Git for Windows awk otherwise translates CRLF before validating the saved assignment.
    awk -v BINMODE=3 -v key="$key" -v default_value="$default_value" -v pattern="$pattern" '
        {
            candidate=$0
            sub(/^[[:space:]]*/, "", candidate)
            if (candidate ~ /^#/) next
            sub(/^export[[:space:]]+/, "", candidate)
            lhs=candidate
            sub(/=.*/, "", lhs)
            gsub(/[[:space:]]/, "", lhs)
            if (tolower(lhs) != tolower(key)) next
            count++
            value=substr($0, length(key) + 2)
            if ($0 != key "=" value || value !~ pattern || value + 0 > 2147483647) invalid=1
        }
        END {
            if (invalid || count > 1) exit 2
            print count == 0 ? default_value : value
        }
    ' "$1"
}

# CARD-1906: exact opt-in for future Linux builds; missing saved intent uses one named default.
runner_linux_compiler_policy() {
    local -r RUNNER_LINUX_COMPILER_POLICY_DEFAULT=0
    if [ ! -e "$1" ]; then printf '%s\n' "$RUNNER_LINUX_COMPILER_POLICY_DEFAULT"; return 0; fi
    awk -v default_value="$RUNNER_LINUX_COMPILER_POLICY_DEFAULT" '
        BEGIN { key="ANTIPHON_LINUX_COMPILER_POLICY" }
        {
            candidate=$0
            sub(/^[[:space:]]*/, "", candidate)
            if (candidate ~ /^#/) next
            sub(/^export[[:space:]]+/, "", candidate)
            lhs=candidate
            sub(/=.*/, "", lhs)
            gsub(/[[:space:]]/, "", lhs)
            if (tolower(lhs) != tolower(key)) next
            count++
            if ($0 != key "=1" && $0 != key "=0") invalid=1
            else value=substr($0, length(key) + 2)
        }
        END {
            if (invalid || count > 1) exit 2
            print count == 0 ? default_value : value
        }
    ' "$1"
}

# CARD-0631 D-9 (amended). The runner's git identity is a FILE on server2, mounted read-only at
# $GIT_IDENTITY_MOUNT and named by GIT_CONFIG_GLOBAL; nothing is baked into the image. It is
# created only when missing, from stack.env's RUNNER_GIT_USER_NAME/EMAIL or the defaults. An
# existing file is the operator's and is never rewritten. It must exist before compose, or the
# bind mount would create a directory in its place; an EMPTY directory such a mount left behind is
# removed, anything else refuses. Non-secret, so its values are evidence. A symlink at the path
# refuses before anything touches it: a write or chmod through it would land on its target, which
# may be an adjacent 0600 secret. Only a file created here is made world-readable; an operator's
# existing file keeps the mode they gave it.
ensure_runner_git_identity() {
    local name email
    if [ -L "$GIT_IDENTITY_PATH" ]; then
        write_result false GitIdentityPathIsSymlink 2
    fi
    if [ -d "$GIT_IDENTITY_PATH" ]; then
        rmdir "$GIT_IDENTITY_PATH" 2>> "$CASE_DIR/command.log" || write_result false GitIdentityPathIsDirectory 2
    fi
    name="$(stack_env_value RUNNER_GIT_USER_NAME)"
    email="$(stack_env_value RUNNER_GIT_USER_EMAIL)"
    RUNNER_GIT_USER_NAME="${name:-$GIT_IDENTITY_DEFAULT_NAME}"
    RUNNER_GIT_USER_EMAIL="${email:-$GIT_IDENTITY_DEFAULT_EMAIL}"
    if [ ! -e "$GIT_IDENTITY_PATH" ]; then
        rm -f "$GIT_IDENTITY_PATH.tmp"
        # uid 1654 reads the bind mount itself, so the NEW file is world-readable (it holds no
        # secret). The mode goes on the regular temporary file this branch just wrote, never on
        # the destination path.
        { git config --file "$GIT_IDENTITY_PATH.tmp" user.name "$RUNNER_GIT_USER_NAME" \
            && git config --file "$GIT_IDENTITY_PATH.tmp" user.email "$RUNNER_GIT_USER_EMAIL" \
            && chmod 0644 "$GIT_IDENTITY_PATH.tmp" \
            && mv -n "$GIT_IDENTITY_PATH.tmp" "$GIT_IDENTITY_PATH"; } 2>> "$CASE_DIR/command.log" \
            || write_result false GitIdentityCreateFailed 2
        rm -f "$GIT_IDENTITY_PATH.tmp"
        printf 'created\n' > "$CASE_DIR/git-identity-state.txt"
    else
        printf 'kept\n' > "$CASE_DIR/git-identity-state.txt"
    fi
    if [ -L "$GIT_IDENTITY_PATH" ]; then
        write_result false GitIdentityPathIsSymlink 2
    fi
    git config --file "$GIT_IDENTITY_PATH" --get user.name > "$CASE_DIR/git-identity.txt" 2>> "$CASE_DIR/command.log" \
        || write_result false GitIdentityIncomplete 2
    git config --file "$GIT_IDENTITY_PATH" --get user.email >> "$CASE_DIR/git-identity.txt" 2>> "$CASE_DIR/command.log" \
        || write_result false GitIdentityIncomplete 2
}

# CARD-0660 (amended). The runner's Codex home is a DIRECTORY on server2, bind-mounted read-write
# at CODEX_HOME in the runner and at /codex-home in state-init. A directory and never a single
# file: Codex rewrites its credential file by rename on every token refresh, which a file bind
# mount cannot survive. It must exist before compose, or Docker would create it root-owned. The
# host user mc cannot chown to the runner uid, so this is host-lane sudo, like ensure_dirs. A
# symlink refuses before anything touches the path (a chown or chmod through it would land on its
# target), and so does anything that is not a directory. Owner and mode are (re)asserted on the
# directory itself only; its contents are the operator's sign-in and are never read, listed,
# copied or re-moded. Only presence is evidence.
ensure_runner_codex_home() {
    if [ "$LANE" != "host" ]; then
        write_result false CodexHomeHostLaneOnly 2
    fi
    if [ -L "$CODEX_HOME_PATH" ]; then
        write_result false CodexHomePathIsSymlink 2
    fi
    if [ -e "$CODEX_HOME_PATH" ] && [ ! -d "$CODEX_HOME_PATH" ]; then
        write_result false CodexHomePathIsNotDirectory 2
    fi
    if [ ! -e "$CODEX_HOME_PATH" ]; then
        sudo -n install -d -o "${CODEX_HOME_OWNER%:*}" -g "${CODEX_HOME_OWNER#*:}" -m 0700 "$CODEX_HOME_PATH" 2>> "$CASE_DIR/command.log" || write_result false CodexHomeCreateFailed 2
        printf 'created\n' > "$CASE_DIR/codex-home-state.txt"
    else
        printf 'kept\n' > "$CASE_DIR/codex-home-state.txt"
    fi
    # Again after the create: chmod follows a link, so nothing may have swapped the path meanwhile.
    if [ -L "$CODEX_HOME_PATH" ]; then
        write_result false CodexHomePathIsSymlink 2
    fi
    if [ ! -d "$CODEX_HOME_PATH" ]; then
        write_result false CodexHomePathIsNotDirectory 2
    fi
    { sudo -n chown -h "$CODEX_HOME_OWNER" "$CODEX_HOME_PATH" \
        && sudo -n chmod 0700 "$CODEX_HOME_PATH"; } 2>> "$CASE_DIR/command.log" \
        || write_result false CodexHomeOwnershipFailed 2
    printf 'true\n' > "$CASE_DIR/codex-home-present.txt"
    if sudo -n test -e "$CODEX_HOME_PATH/auth.json"; then
        printf 'true\n' > "$CASE_DIR/codex-auth-present.txt"
    else
        printf 'false\n' > "$CASE_DIR/codex-auth-present.txt"
        printf 'WARN CodexAuthAbsent: the runner reports Codex signed out until the operator signs in or migrates the sign-in (docs/docker-stack.md)\n' \
            | tee -a "$CASE_DIR/command.log" >&2
    fi
}

# CARD-0817: create only the directory. The operator owns provisioning/rotation of the token.
ensure_runner_github_token_dir() {
    if [ "$LANE" != "host" ]; then
        write_result false GithubTokenDirHostLaneOnly 2
    fi
    if [ -L "$GITHUB_TOKEN_DIR_PATH" ]; then
        write_result false GithubTokenDirPathIsSymlink 2
    fi
    if [ -e "$GITHUB_TOKEN_DIR_PATH" ] && [ ! -d "$GITHUB_TOKEN_DIR_PATH" ]; then
        write_result false GithubTokenDirPathIsNotDirectory 2
    fi
    if [ ! -e "$GITHUB_TOKEN_DIR_PATH" ]; then
        sudo -n install -d -o "${GITHUB_TOKEN_DIR_OWNER%:*}" -g "${GITHUB_TOKEN_DIR_OWNER#*:}" -m 0700 "$GITHUB_TOKEN_DIR_PATH" 2>> "$CASE_DIR/command.log" || write_result false GithubTokenDirCreateFailed 2
    fi
    if [ -L "$GITHUB_TOKEN_DIR_PATH" ]; then
        write_result false GithubTokenDirPathIsSymlink 2
    fi
    if [ ! -d "$GITHUB_TOKEN_DIR_PATH" ]; then
        write_result false GithubTokenDirPathIsNotDirectory 2
    fi
    { sudo -n chown -h "$GITHUB_TOKEN_DIR_OWNER" "$GITHUB_TOKEN_DIR_PATH" \
        && sudo -n chmod 0700 "$GITHUB_TOKEN_DIR_PATH"; } 2>> "$CASE_DIR/command.log" \
        || write_result false GithubTokenDirOwnershipFailed 2
    if sudo -n test -s "$GITHUB_TOKEN_DIR_PATH/token"; then
        printf 'true\n' > "$CASE_DIR/github-token-present.txt"
    else
        printf 'false\n' > "$CASE_DIR/github-token-present.txt"
        printf 'WARN GithubTokenAbsent: secondary repositories will refuse the push probe until the operator provisions the token (docs/agent-credentials.md)\n' \
            | tee -a "$CASE_DIR/command.log" >&2
    fi
}

# CARD-0631 D-9 (amended). The mounted file must be the identity uid 1654 actually commits with:
# its origin must be the mount, so no system file or leftover stopgap is what git resolved.
verify_runner_git_identity() {
    local container="$1" where="$2" expected
    expected="$(printf 'file:%s\t%s' "$GIT_IDENTITY_MOUNT" "$(sed -n 2p "$CASE_DIR/git-identity.txt")")"
    docker exec -u 1654:1654 "$container" git -C "$where" config --show-origin --get user.email \
        > "$CASE_DIR/runner-git-identity.txt" 2>> "$CASE_DIR/command.log" \
        || write_result false GitIdentityNotEffective 2
    if [ "$(cat "$CASE_DIR/runner-git-identity.txt")" != "$expected" ]; then
        write_result false GitIdentityNotEffective 2
    fi
}

# CARD-0631 D-10 (amended by Review 012e6357). A first deploy on an empty work volume cannot wait
# for the runner's lazy clone: phone-home may still be disabled on the server at this gate, so no
# mirror would ever arrive and every fresh deploy refused Missing. deploy-parent therefore seeds
# the checkout BEFORE it starts the runner, so no lazy mirror can be in flight: state-init owns the
# fresh volume for uid 1654, then a one-off container of the runner image clones anonymously as
# uid 1654 with RunnerWorkspaceService's exact command, at the repository the runner is configured
# with. Only an absent or empty destination is cloned into (git itself refuses a non-empty one);
# anything else is left untouched for verify_runner_checkout to judge by name.
seed_runner_checkout() {
    local project="${1:-$HOST_PROJECT}"
    local compose=compose_host
    if [ "$project" = "$TEMP_PROJECT" ]; then compose=compose_temp; fi
    local seed_code=0
    "$compose" run --rm --no-deps -T state-init >> "$CASE_DIR/command.log" 2>&1 || seed_code=$?
    [ "${C1008_ACTIVE:-0}" != 1 ] || c1008_record_recreated
    [ "$seed_code" = 0 ] || write_result false StateInitFailed 2
    seed_code=0
    "$compose" run --rm --no-deps -T --user 1654:1654 -e GIT_TERMINAL_PROMPT=0 \
        --entrypoint /bin/sh session-runner -c '
            repo="${PhoneHome__RunnerRepository:-$1}"
            if [ -e "$repo/.git" ]; then echo "present path=$repo"; exit 0; fi
            if [ -d "$repo" ] && [ -n "$(ls -A "$repo")" ]; then echo "occupied path=$repo"; exit 0; fi
            mkdir -p "$(dirname "$repo")" || exit 1
            timeout --kill-after=5s 300s git clone --filter=blob:none --no-checkout "$2" "$repo" 1>&2 || exit 1
            echo "seeded path=$repo"' \
        antiphon-seed "$RUNNER_CHECKOUT_DEFAULT" "$RUNNER_CHECKOUT_ORIGIN" \
        > "$CASE_DIR/runner-checkout-seed.txt" 2>> "$CASE_DIR/command.log" \
        || seed_code=$?
    [ "${C1008_ACTIVE:-0}" != 1 ] || c1008_record_recreated
    [ "$seed_code" = 0 ] || write_result false RunnerCheckoutSeedFailed 2
}

# CARD-0631 D-10. Everything runs INSIDE the runner as uid 1654 against the repository the runner
# is configured with -- never the host's identically named checkout and never a child volume. The
# seed above never replaces what is there, so a foreign, broken or occupied checkout still refuses
# here by name.
verify_runner_checkout() {
    local container="$1" repo top origin fetched
    repo="$(docker exec "$container" sh -c 'printf "%s" "${PhoneHome__RunnerRepository:-}"' 2>> "$CASE_DIR/command.log")" \
        || write_result false RunnerCheckoutInvalid 2
    repo="${repo:-$RUNNER_CHECKOUT_DEFAULT}"
    printf '%s\n' "$repo" > "$CASE_DIR/runner-checkout-path.txt"
    if ! docker exec -u 1654:1654 "$container" test -e "$repo/.git"; then
        write_result false RunnerCheckoutMissing 2
    fi
    top="$(docker exec -u 1654:1654 "$container" git -C "$repo" rev-parse --show-toplevel 2>> "$CASE_DIR/command.log")" \
        || write_result false RunnerCheckoutInvalid 2
    if [ "$top" != "$repo" ]; then
        write_result false RunnerCheckoutInvalid 2
    fi
    origin="$(docker exec -u 1654:1654 "$container" git -C "$repo" remote get-url origin 2>> "$CASE_DIR/command.log")" \
        || write_result false RunnerCheckoutOriginMismatch 2
    if [ "$origin" != "$RUNNER_CHECKOUT_ORIGIN" ]; then
        write_result false RunnerCheckoutOriginMismatch 2
    fi
    docker exec -u 1654:1654 -e GIT_TERMINAL_PROMPT=0 "$container" \
        timeout --kill-after=5s 120s git -C "$repo" fetch --no-tags origin "$BRANCH" \
        >> "$CASE_DIR/command.log" 2>&1 \
        || write_result false RunnerCheckoutFetchFailed 2
    fetched="$(docker exec -u 1654:1654 "$container" git -C "$repo" rev-parse FETCH_HEAD 2>> "$CASE_DIR/command.log")" \
        || write_result false RunnerCheckoutFetchFailed 2

    # A repository-local identity outranks the mounted file for this checkout and every task
    # worktree of it: that is where a stopgap identity would win. Remove it, record that it was
    # there, and prove the mount is what git now resolves inside the checkout.
    if docker exec -u 1654:1654 "$container" git -C "$repo" config --local --get-regexp '^user\.(name|email)$' \
        > "$CASE_DIR/runner-checkout-local-identity.txt" 2>/dev/null; then
        docker exec -u 1654:1654 "$container" sh -c \
            'for k in user.name user.email; do if git -C "$1" config --local --get "$k" >/dev/null; then git -C "$1" config --local --unset-all "$k" || exit 1; fi; done' \
            antiphon-identity "$repo" 2>> "$CASE_DIR/command.log" \
            || write_result false GitIdentityOverrideNotRemoved 2
        printf 'removed\n' > "$CASE_DIR/runner-checkout-local-identity-state.txt"
    fi
    verify_runner_git_identity "$container" "$repo"

    printf 'path=%s\norigin=%s\nbranch=%s\nfetch_head=%s\n' "$repo" "$origin" "$BRANCH" "$fetched" \
        > "$CASE_DIR/runner-checkout.txt"
}

ensure_runner_boot_files() {
    # --- D-8: both secrets are generated on server2 and never leave it. ---
    umask 077
    mkdir -p "$SERVER2_ROOT/secrets"
    if [ ! -s "$DEPLOY_KEY" ]; then
        ssh-keygen -t ed25519 -N '' -C antiphon-server2-runner -f "$DEPLOY_KEY" >> "$CASE_DIR/command.log" 2>&1 \
            || write_result false DeployKeyGenerationFailed 2
    fi
    chmod 0600 "$DEPLOY_KEY"
    if [ ! -s "$PHONE_HOME_SECRET" ]; then
        openssl rand -hex 32 > "$PHONE_HOME_SECRET" || write_result false PhoneHomeSecretGenerationFailed 2
    fi
    chmod 0600 "$PHONE_HOME_SECRET"
    # The PUBLIC half only. The private half is never copied, printed or hashed.
    cp "$DEPLOY_KEY.pub" "$CASE_DIR/deploy_key.pub"
    stat -c '%a' "$PHONE_HOME_SECRET" > "$CASE_DIR/phone-home-mode.txt"
    printf 'true\n' > "$CASE_DIR/deploy-key-present.txt"
    printf 'true\n' > "$CASE_DIR/phone-home-secret-present.txt"
    # CARD-0628 D-1 / CARD-0737: the token file must EXIST before compose, or the bind mount
    # would create a directory in its place. The desktop deploy leaves an existing file alone
    # unless -RefreshClaudeToken was asked. A missing or empty file is a warning, not a failed
    # deploy: the runner reports claudeAuth=logged-out. Only its presence is recorded.
    if [ -d "$CLAUDE_OAUTH_TOKEN_PATH" ]; then
        write_result false ClaudeOAuthTokenPathIsDirectory 2
    fi
    if [ ! -e "$CLAUDE_OAUTH_TOKEN_PATH" ]; then
        : > "$CLAUDE_OAUTH_TOKEN_PATH"
    fi
    chmod 0600 "$CLAUDE_OAUTH_TOKEN_PATH"
    if [ -s "$CLAUDE_OAUTH_TOKEN_PATH" ]; then
        printf 'true\n' > "$CASE_DIR/claude-oauth-token-present.txt"
    else
        printf 'false\n' > "$CASE_DIR/claude-oauth-token-present.txt"
        printf 'WARN ClaudeOAuthTokenAbsent: the remote token file is missing or empty; the runner will report claudeAuth=logged-out. Pass -RefreshClaudeToken to refresh it from the vault.\n' \
            | tee -a "$CASE_DIR/command.log" >&2
    fi
    # CARD-0631: before compose binds it, and before stack.env is rewritten below.
    ensure_runner_git_identity
    # CARD-0660: before state-init runs (checkout seed, below) or the runner binds it.
    ensure_runner_codex_home
    ensure_runner_github_token_dir
}

build_server2_images() {
    docker build -f "$CHECKOUT/docker/session-runner-grok/Dockerfile" --target session-testing \
        --build-arg "SOURCE_REVISION=$SHA" \
        -t "antiphon-server2/session-testing:${SHA:0:12}" "$CHECKOUT" >> "$CASE_DIR/build.log" 2>&1 \
        || write_result false RunnerBuildFailed 2
    docker build -f "$CHECKOUT/Dockerfile" --build-arg "SOURCE_REVISION=$SHA" \
        -t "antiphon-server2/server:${SHA:0:12}" "$CHECKOUT" >> "$CASE_DIR/build.log" 2>&1 \
        || write_result false StateInitBuildFailed 2
    c1609_load_retirement
    declare -F c1609_publish_current_audit >/dev/null || write_result false CurrentAuditToolingMissing 2
    c1609_publish_current_audit "antiphon-server2/session-testing:${SHA:0:12}" \
        || write_result false CurrentAuditToolingUnavailable 2
}

# CARD-0849: these names are deliberately fixed. The project names never prefix them.
C849_PACKAGES=antiphon-runner-cache-nuget-packages
C849_SCRATCH=antiphon-runner-cache-nuget-scratch
C849_NPM=antiphon-runner-cache-npm-content
C849_READY="$SERVER2_ROOT/cache/seed-accepted"
c849_lock() {
    require_lane host
    [ "${C849_LOCK_HELD:-0}" = 1 ] && return 0
    sudo -n install -d -o mc -g mc -m 0700 "$SERVER2_ROOT/locks"
    exec 9>"$SERVER2_ROOT/locks/cache-maintenance.lock"
    flock -w 60 9 || write_result false CacheMaintenanceBusy 2
    C849_LOCK_HELD=1
}

c849_evidence_dir() {
    require_lane host
    sudo -n install -d -o mc -g mc -m 0700 "$CASE_DIR"
    [ "$CASE" != runner-cache-fixture ] || c849_fixture_case_bind
}

# Return 10 for a missing helper, 11 for donor lookup failure. Callers write the
# receipt in their own shell; write_result here would run inside a substitution.
c849_image() {
    local image="antiphon-server2/session-testing:${SHA:0:12}"
    if ! docker image inspect "$image" >/dev/null 2>&1; then
        case "$CASE" in
            runner-cache-seed|runner-cache-inventory|runner-cache-fixture|runner-cache-prune-preview|runner-cache-reset)
                local donor marker_image
                if [ -f "$C849_READY" ] && grep -Fxq kind=cold "$C849_READY"; then
                    marker_image="$(sed -n 's/^image=//p' "$C849_READY")"
                    [[ "$marker_image" =~ ^sha256:[0-9a-f]{64}$ ]] \
                        || return 10
                    # Cold provenance survives normal superseded-image cleanup.
                    # Use the marker image if retained, otherwise the identified main.
                    donor=''
                else
                    donor="$(c849_optional_donor)" || return 11
                fi
                if [ -n "$donor" ]; then
                    image="$(docker inspect -f '{{.Image}}' "$donor")" \
                        || return 10
                else
                    marker_image="$(sed -n 's/^image=//p' "$C849_READY" 2>/dev/null | head -n 1)"
                    if [[ ! "$marker_image" =~ ^sha256:[0-9a-f]{64}$ ]] \
                        || ! docker image inspect "$marker_image" >/dev/null 2>&1; then
                        local main
                        main="$(compose_host ps -q session-runner)" || return 10
                        [ -n "$main" ] || return 10
                        [ "$(docker inspect -f '{{index .Config.Labels "com.docker.compose.project"}}' "$main")" = "$HOST_PROJECT" ] \
                            || return 10
                        marker_image="$(docker inspect -f '{{.Image}}' "$main")" || return 10
                        [[ "$marker_image" =~ ^sha256:[0-9a-f]{64}$ ]] \
                            && docker image inspect "$marker_image" >/dev/null 2>&1 \
                            || return 10
                    fi
                    image="$marker_image"
                fi ;;
            *) return 10 ;;
        esac
    fi
    printf '%s' "$image"
}

c849_volume() {
    local name="$1" role="$2" create="$3" image="$4" fresh=0 fixture=0
    local -a fixture_labels=()
    if [ -f "$CASE_DIR/.fixture-volumes" ] && grep -Fxq -- "$name" "$CASE_DIR/.fixture-volumes"; then
        fixture=1
        fixture_labels=(--label "io.antiphon.fixture-run=$RUN")
    fi
    case "$name:$role" in
        "$C849_PACKAGES:nuget-packages"|"$C849_SCRATCH:nuget-scratch"|"$C849_NPM:npm-content") ;;
        *) write_result false CacheTargetInvalid 2 ;;
    esac
    if ! docker volume inspect "$name" >/dev/null 2>&1; then
        if [ "$create" != yes ]; then write_result false CacheVolumeMissing 2; fi
        docker volume create --driver local \
            --label io.antiphon.owner=server2-runner \
            --label io.antiphon.cache-schema=1 \
            --label "io.antiphon.cache-role=$role" "${fixture_labels[@]}" "$name" >/dev/null \
            || write_result false CacheVolumeCreateFailed 2
        fresh=1
    fi
    local driver options owner schema actual_role
    driver="$(docker volume inspect -f '{{.Driver}}' "$name")" || {
        [ "$fixture" != 1 ] || c849_fixture_cleanup_unknown volume "$name"
        write_result false CacheVolumeLookupUnknown 2; }
    options="$(docker volume inspect -f '{{json .Options}}' "$name")" || {
        [ "$fixture" != 1 ] || c849_fixture_cleanup_unknown volume "$name"
        write_result false CacheVolumeLookupUnknown 2; }
    owner="$(docker volume inspect -f '{{index .Labels "io.antiphon.owner"}}' "$name")" || {
        [ "$fixture" != 1 ] || c849_fixture_cleanup_unknown volume "$name"
        write_result false CacheVolumeLookupUnknown 2; }
    schema="$(docker volume inspect -f '{{index .Labels "io.antiphon.cache-schema"}}' "$name")" || {
        [ "$fixture" != 1 ] || c849_fixture_cleanup_unknown volume "$name"
        write_result false CacheVolumeLookupUnknown 2; }
    actual_role="$(docker volume inspect -f '{{index .Labels "io.antiphon.cache-role"}}' "$name")" || {
        [ "$fixture" != 1 ] || c849_fixture_cleanup_unknown volume "$name"
        write_result false CacheVolumeLookupUnknown 2; }
    if [ "$driver" != local ] || [[ "$options" != null && "$options" != '{}' ]] \
        || [ "$owner" != server2-runner ] || [ "$schema" != 1 ] || [ "$actual_role" != "$role" ]; then
        if [ "$fixture" = 1 ] && { [ "$owner" != server2-runner ] || [ "$schema" != 1 ] || [ "$actual_role" != "$role" ]; }; then
            c849_fixture_foreign_volume "$name"
        fi
        write_result false CacheVolumeForeign 2
    fi
    if [ "$fixture" = 1 ]; then
        local identity_state=0
        c849_fixture_cache_identity "$name" "$role" || identity_state=$?
        case "$identity_state" in
            0) ;;
            3) c849_fixture_foreign_volume "$name"; write_result false CacheVolumeForeign 2 ;;
            *) c849_fixture_cleanup_unknown volume "$name"; write_result false CacheVolumeLookupUnknown 2 ;;
        esac
    fi
    if [ "$fresh" = 1 ]; then
        docker run --rm --network none --user 0:0 --entrypoint /bin/sh \
            --mount "type=volume,source=$name,target=/cache,volume-nocopy" "$image" \
            -c 'chown 1654:1654 /cache && chmod 0700 /cache' >/dev/null \
            || write_result false CacheVolumeInitFailed 2
    fi
    local stat_line
    stat_line="$(docker run --rm --network none --user 0:0 --entrypoint /bin/sh \
        --mount "type=volume,source=$name,target=/cache,volume-nocopy" "$image" \
        -c 'test ! -L /cache && test -d /cache && stat -c %u:%g:%a /cache' 2>/dev/null)" \
        || write_result false CacheRootInvalid 2
    if [ "$stat_line" != 1654:1654:700 ]; then write_result false CacheRootOwnershipInvalid 2; fi
    if [ "$fresh" = 0 ] && [ "$create" = yes ] && [ ! -s "$C849_READY" ]; then
        local consumers
        consumers="$(docker ps -aq --filter "volume=$name")" \
            || write_result false CacheUnmarkedUseUnknown 2
        [ -z "$consumers" ] \
            || write_result false CacheUnmarkedInUse 2
        c849_empty_volume "$name" "$image" || write_result false CacheUnmarkedContent 2
    fi
    docker run --rm --network none --user 1654:1654 --entrypoint /bin/sh \
        --mount "type=volume,source=$name,target=/cache,volume-nocopy" "$image" \
        -c 'set -eu; p="/cache/.c849-probe-$1"; (umask 077; : > "$p"); mv "$p" "$p.moved"; rm "$p.moved"' sh "$RUN" >/dev/null \
        || write_result false CacheRootNotWritable 2
    printf '%s %s %s\n' "$name" "$role" "$stat_line" >> "$CASE_DIR/cache-roots.txt"
}

c849_prepare() {
    local create="$1" image
    image="$(c849_image)" || {
        if [ "$?" = 11 ]; then write_result false CacheDonorLookupFailed 2; fi
        write_result false CacheHelperImageMissing 2
    }
    c849_lock
    c849_volume "$C849_PACKAGES" nuget-packages "$create" "$image"
    c849_volume "$C849_SCRATCH" nuget-scratch "$create" "$image"
    c849_volume "$C849_NPM" npm-content "$create" "$image"
}

c849_assert_mounts() {
    local container="$1" mounted expected destination project
    project="$(docker inspect -f '{{index .Config.Labels "com.docker.compose.project"}}' "$container")"
    case "$project" in "$HOST_PROJECT"|"$TEMP_PROJECT") ;; *) write_result false CacheRunnerIdentityInvalid 2 ;; esac
    for expected in "$C849_PACKAGES:/home/app/.nuget/packages" \
        "$C849_SCRATCH:/var/cache/antiphon/nuget-scratch" \
        "$C849_NPM:/home/app/.npm/_cacache"; do
        mounted="${expected%%:*}"; destination="${expected#*:}"
        if ! docker inspect -f '{{range .Mounts}}{{println .Type .Name .Destination .RW}}{{end}}' "$container" \
            | grep -Fxq "volume $mounted $destination true"; then
            write_result false CacheMountMismatch 2
        fi
    done
    for expected in "$project"'_runner-tmp:/tmp' "$project"'_work:/work' \
        "$project"'_runner-state:/state' "$project"'_dind-data:/var/lib/docker'; do
        mounted="${expected%%:*}"; destination="${expected#*:}"
        if ! docker inspect -f '{{range .Mounts}}{{println .Type .Name .Destination .RW}}{{end}}' "$container" \
            | grep -Fxq "volume $mounted $destination true"; then
            write_result false RunnerPrivateMountMissing 2
        fi
    done
    [ "$(docker exec "$container" stat -c %a /tmp)" = 1777 ] \
        || write_result false RunnerTmpModeInvalid 2
    docker inspect -f '{{range .Mounts}}{{if eq .Type "volume"}}{{println .Type .Name .Destination .RW}}{{end}}{{end}}' \
        "$container" > "$CASE_DIR/runner-mounts.txt"
}

# Unit 68 of docs/superpowers/plans/2026-11-22-remaining-ps1-to-csharp.md: a container step runs Antiphon code (build-slot, the
# saved-donor import) from the host-published CLI, mounted read-only and started with dotnet exec from sh; no pwsh. Nothing builds
# or restores the CLI inside a container: the C849 cases measure the NuGet caches those containers use. $CHECKOUT's scripts/antiphon
# publishes the build of the checkout's CLI inputs on this host on its first call and names it in bin-launcher/antiphon-scripts/current
# (docs/testing-and-build.md, "The CLI entry (cached launcher)"); the image's .NET 9 runtime runs it (framework-dependent net9.0).
# Every container sees it at /opt/antiphon-cli.
C849_CLI_DIR=''

# c849_cli: the host-published CLI's folder in C849_CLI_DIR (resolved once; a harness may preset it); 1 when there is none. Any CLI
# call checks the checkout's inputs first and publishes when they changed (no arguments is the usage, exit 2; 9 is a CLI that could
# not be built). The publish runs with umask 022 so uid 1654 can read it in a container; a folder another umask left unreadable is
# refused, not changed. Its output goes to the case's cli.log.
c849_cli() {
    [ -z "${C849_CLI_DIR:-}" ] || return 0
    local cache="$CHECKOUT/bin-launcher/antiphon-scripts" id='' code=0
    [ -f "$CHECKOUT/scripts/antiphon" ] || return 1
    ( umask 022; sh "$CHECKOUT/scripts/antiphon" ) >> "$CASE_DIR/cli.log" 2>&1 || code=$?
    [ "$code" != 9 ] || return 1
    { IFS= read -r id < "$cache/current" || [ -n "$id" ]; } 2>/dev/null || return 1
    case "$id" in ''|*[!0-9a-f]*) return 1 ;; esac
    [ -f "$cache/$id/Antiphon.Scripts.dll" ] && [ ! -L "$cache/$id" ] || return 1
    [ -z "$(find "$cache/$id" \( \( -type f ! -perm -004 \) -o \( -type d ! -perm -005 \) \) -print -quit 2>/dev/null)" ] || return 1
    C849_CLI_DIR="$cache/$id"
}

# c849_cli_enter <container>: the CLI's DLL inside a running container. A helper this script starts mounts the host build at
# /opt/antiphon-cli; a runner, which cannot take a new mount, gets a root-owned copy for this run under its /tmp (docker cp) that
# uid 1654 can read and not change, and c849_cli_leave removes it.
c849_cli_enter() {
    local container="$1" mounted copy="/tmp/c849-cli-$RUN"
    c849_cli || return 1
    mounted="$(docker inspect -f '{{range .Mounts}}{{if eq .Destination "/opt/antiphon-cli"}}{{.Destination}}{{end}}{{end}}' "$container")" \
        || return 1
    if [ "$mounted" = /opt/antiphon-cli ]; then printf '%s\n' /opt/antiphon-cli/Antiphon.Scripts.dll; return 0; fi
    docker exec -u 0:0 "$container" rm -rf -- "$copy" >/dev/null 2>&1 || return 1
    docker cp "$C849_CLI_DIR/." "$container:$copy" >/dev/null 2>&1 || return 1
    docker exec -u 0:0 "$container" chmod -R a+rX,go-w -- "$copy" >/dev/null 2>&1 || return 1
    printf '%s/Antiphon.Scripts.dll\n' "$copy"
}

c849_cli_leave() {
    local container="$1" dll="$2"
    if [ "$dll" = "/tmp/c849-cli-$RUN/Antiphon.Scripts.dll" ]; then
        docker exec -u 0:0 "$container" rm -rf -- "/tmp/c849-cli-$RUN" >/dev/null 2>&1 || true
    fi
}

c849_smoke() {
    local container="$1" runner_id="$2" pack cli=/opt/antiphon-cli/Antiphon.Scripts.dll code=0
    # A third argument "unmounted" (the masked-pack control) enters no CLI: that smoke refuses before build-slot runs.
    if [ "${3:-}" != unmounted ]; then
        c849_cli || write_result false CacheSmokeFailed 2
        cli="$(c849_cli_enter "$container")" || write_result false CacheSmokeFailed 2
    fi
    docker exec -u 1654:1654 -e HOME=/home/app -e "C849_CLI=$cli" -i "$container" /bin/sh -s > "$CASE_DIR/smoke.txt" <<'C849_SMOKE_SCRIPT' \
        || code=$?
set -eu
test "$(id -u)" = 1654
test "$NUGET_PACKAGES" = /home/app/.nuget/packages
test "$NUGET_SCRATCH" = /var/cache/antiphon/nuget-scratch
test "$NPM_CONFIG_CACHE" = /home/app/.npm
for pack in Microsoft.NETCore.App.Host.linux-x64 Microsoft.NETCore.App.Ref Microsoft.AspNetCore.App.Ref; do
    path="/usr/share/dotnet/packs/$pack/9.0.20"
    if [ "$pack" = Microsoft.NETCore.App.Host.linux-x64 ]; then test -x "$path/runtimes/linux-x64/native/apphost"; else test -s "$path/data/FrameworkList.xml"; fi || { printf 'ImagePackMissing:%s\n' "$pack"; exit 1; }
    printf 'C849_PACK %s\n' "$path"
done
curl -fsS http://build-slots:8080/build-slots >/dev/null
root="$(mktemp -d /tmp/c849-smoke-XXXXXXXX)"
trap 'rm -rf "$root"' EXIT
mkdir -p "$root/home/.nuget" "$root/packages" "$root/scratch"
export HOME="$root/home" DOTNET_CLI_HOME="$root/home" NUGET_PACKAGES="$root/packages" NUGET_SCRATCH="$root/scratch"
export DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 DOTNET_CLI_TELEMETRY_OPTOUT=1
# CARD-0913: match NET9_PACK_VERSION in docker/session-runner-grok/Dockerfile; the runtime pin does not select reference packs.
cat > "$root/Smoke.csproj" <<'EOF'
<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net9.0</TargetFramework><UseAppHost>true</UseAppHost><RuntimeIdentifier>linux-x64</RuntimeIdentifier><RuntimeFrameworkVersion>9.0.20</RuntimeFrameworkVersion><TargetLatestRuntimePatch>false</TargetLatestRuntimePatch><SelfContained>false</SelfContained><NuGetAudit>false</NuGetAudit></PropertyGroup><ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App" /><FrameworkReference Update="Microsoft.NETCore.App" TargetingPackVersion="9.0.20" /><FrameworkReference Update="Microsoft.AspNetCore.App" TargetingPackVersion="9.0.20" /></ItemGroup></Project>
EOF
printf 'var context = new Microsoft.AspNetCore.Http.DefaultHttpContext(); System.Console.WriteLine(context.Response.StatusCode == 200 ? "CARD0849_APPHOST_OK" : "bad-context");\n' > "$root/Program.cs"
printf '%s\n' '<configuration><packageSources><clear/></packageSources><fallbackPackageFolders><clear/></fallbackPackageFolders></configuration>' > "$root/NuGet.Config"
cat > "$root/driver.sh" <<'EOF'
#!/bin/sh
set -eu
cd "$1"
dotnet restore Smoke.csproj --configfile NuGet.Config --no-http-cache -p:NuGetAudit=false -nodeReuse:false -maxcpucount:1 >/dev/null
dotnet build Smoke.csproj --no-restore -p:UseAppHost=true -p:NuGetAudit=false -nodeReuse:false -maxcpucount:1 >/dev/null
output=$(./bin/Debug/net9.0/linux-x64/Smoke)
test "$output" = CARD0849_APPHOST_OK
test -z "$(find "$NUGET_PACKAGES" -mindepth 1 -maxdepth 1 -iname 'microsoft.*.app.*' -print -quit)"
EOF
export DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE=true
dotnet exec "$C849_CLI" build-slot --label c849-smoke -- /bin/sh "$root/driver.sh" "$root" >/dev/null
printf 'C849_SMOKE uid=1654 restore=0 build=0 run=0 stdout=CARD0849_APPHOST_OK\n'
C849_SMOKE_SCRIPT
    c849_cli_leave "$container" "$cli"
    [ "$code" = 0 ] || write_result false CacheSmokeFailed 2
    if ! grep -q '^C849_SMOKE uid=1654 restore=0 build=0 run=0 stdout=CARD0849_APPHOST_OK$' "$CASE_DIR/smoke.txt"; then
        write_result false CacheSmokeReceiptMissing 2
    fi
    printf 'C849_SMOKE runner=%s uid=1654 restore=0 build=0 run=0 stdout=CARD0849_APPHOST_OK\n' "$runner_id" >> "$CASE_DIR/smoke-summary.txt"
}

c849_status_body() {
    local runner="$1" response code
    response="$(curl -sS --max-time 15 -w '\n%{http_code}' \
        "${C604_SERVER_ORIGIN:?}/api/session-runners/$runner/status")" || return 1
    code="${response##*$'\n'}"
    [ "$code" = 200 ] || return 1
    printf '%s' "${response%$'\n'*}"
}

c849_status_zero() {
    local runner="$1" phase="${2:-pre}" body
    command -v jq >/dev/null || return 1
    body="$(c849_status_body "$runner")" || return 1
    printf '%s' "$body" | jq -e '
      (.sessions | type) == "number" and (.runnerSessions | type) == "number" and
      (.queuedTasks | type) == "number" and
      .sessions == 0 and .runnerSessions == 0 and .queuedTasks == 0 and
      .draining == true and .acceptingNewWork == false and .redirectTo == "server2" and
      .retireWhenIdle == true' >/dev/null || return 1
    if [ "$phase" = reconnected ]; then
        printf '%s' "$body" | jq -e '.dispatchEligible == true' >/dev/null || return 1
    fi
    return 0
}

c849_donor() {
    local -a ids=()
    local listed
    listed="$(docker ps -aq \
        --filter "label=com.docker.compose.project=$TEMP_PROJECT" \
        --filter 'label=com.docker.compose.service=session-runner')" \
        || write_result false CacheDonorLookupFailed 2
    if [ -n "$listed" ]; then mapfile -t ids <<< "$listed"; fi
    if [ "${#ids[@]}" -ne 1 ]; then write_result false CacheDonorIdentityInvalid 2; fi
    local service project image
    service="$(docker inspect -f '{{index .Config.Labels "com.docker.compose.service"}}' "${ids[0]}")"
    project="$(docker inspect -f '{{index .Config.Labels "com.docker.compose.project"}}' "${ids[0]}")"
    image="$(docker inspect -f '{{.Image}}' "${ids[0]}")"
    if [ "$service" != session-runner ] || [ "$project" != "$TEMP_PROJECT" ] \
        || [[ ! "$image" =~ ^sha256:[0-9a-f]{64}$ ]]; then
        write_result false CacheDonorIdentityInvalid 2
    fi
    docker inspect -f '{{.Id}}' "${ids[0]}"
}

c849_optional_donor() {
    local -a ids=()
    local listed
    listed="$(docker ps -aq \
        --filter "label=com.docker.compose.project=$TEMP_PROJECT" \
        --filter 'label=com.docker.compose.service=session-runner')" \
        || write_result false CacheDonorLookupFailed 2
    if [ -n "$listed" ]; then mapfile -t ids <<< "$listed"; fi
    [ "${#ids[@]}" -le 1 ] || write_result false CacheDonorIdentityInvalid 2
    if [ "${#ids[@]}" -eq 1 ]; then c849_donor || return 1; fi
    return 0
}

c849_no_temp_containers() {
    local listed
    listed="$(docker ps -aq --filter "label=com.docker.compose.project=$TEMP_PROJECT")" \
        || write_result false CacheDonorLookupFailed 2
    [ -z "$listed" ] || write_result false CacheTempContainerExists 2
}

c849_no_cache_attachments() {
    local name attached
    for name in "$C849_PACKAGES" "$C849_SCRATCH" "$C849_NPM"; do
        attached="$(docker ps -aq --filter "volume=$name")" \
            || write_result false CacheConsumerUnknown 2
        [ -z "$attached" ] || write_result false CacheConsumersBusy 2
    done
}

c849_empty_volume() {
    local name="$1" image="$2" listing
    listing="$(docker run --rm --network none --user 0:0 --entrypoint /bin/sh \
        --mount "type=volume,source=$name,target=/cache,volume-nocopy" "$image" \
        -c 'find /cache -mindepth 1 -print -quit' 2>/dev/null)" || return 1
    [ -z "$listing" ]
}

# Host filesystem unless this run's initialized fixture controller recorded volume.
# C849_PAYLOAD_BACKEND is not a selector. Only initialized fixture seed records volume.
c849_payload_controller() {
    printf '%s\n' "$CASE_DIR/fixture-controller"
}

c849_payload_fixture_ready() {
    local controller work
    controller="$(c849_payload_controller)"
    [ -d "$controller" ] && [ ! -L "$controller" ] || return 1
    [ -f "$CASE_DIR/.fixture-volumes" ] && [ ! -L "$CASE_DIR/.fixture-volumes" ] || return 1
    work="c849${RUN}-work"
    grep -Fxq -- "$work" "$CASE_DIR/.fixture-volumes" || return 1
}

c849_payload_select() {
    local controller record=host
    controller="$(c849_payload_controller)"
    if c849_payload_fixture_ready \
        && [ -f "$controller/payload-backend" ] \
        && [ ! -L "$controller/payload-backend" ]; then
        record="$(cat -- "$controller/payload-backend")" || record=host
    fi
    case "$record" in
        volume) printf 'volume\n' ;;
        *) printf 'host\n' ;;
    esac
}

# Record host or volume only after workspace init. A symlink record is refused.
c849_payload_own() {
    local want="$1" controller
    case "$want" in
        host|volume) ;;
        *) return 2 ;;
    esac
    c849_payload_fixture_ready || return 2
    controller="$(c849_payload_controller)"
    if [ -L "$controller/payload-backend" ]; then
        return 2
    fi
    printf '%s\n' "$want" > "$controller/payload-backend" || return 2
}

# First decision of seed, saved copy, cold seed, preview and prune.
# The diagnostic note-only boundary returns 86 for volume before any payload operation.
# .payload-note-only returns 85 after the host decision so the contract can
# observe the entry point without Seed's donor loop. Production cases do not
# create that file; a present file fails the entry closed instead of seeding.
c849_payload_note() {
    local entry="$1" backend root status=0
    backend="$(c849_payload_select)"
    if [ "$backend" = volume ]; then
        root=/fixture/cache
        if [ -f "$CASE_DIR/.payload-note-only" ] && [ ! -L "$CASE_DIR/.payload-note-only" ]; then status=86; fi
    else
        backend=host
        root="$SERVER2_ROOT/cache"
        if [ -f "$CASE_DIR/.payload-note-only" ] && [ ! -L "$CASE_DIR/.payload-note-only" ]; then
            status=85
        fi
    fi
    mkdir -p -- "$CASE_DIR"
    printf '%s %s %s\n' "$entry" "$backend" "$root" >> "$CASE_DIR/payload-entries.txt"
    return "$status"
}

# Filesystem operations run at the selected payload recipient. Arguments remain positional.
c849_payload_root() {
    if [ "$(c849_payload_select)" = volume ]; then printf '/fixture/cache\n'; else printf '%s/cache\n' "$SERVER2_ROOT"; fi
}

c849_payload_fs() {
    local role="$1"
    shift
    if [ "$(c849_payload_select)" = volume ]; then
        c849_fixture_work_mount >/dev/null || return 2
        c849_fixture_helper_exec "$role" /bin/bash -c "$@"
    else
        /bin/bash -c "$@"
    fi
}

c849_payload_call() {
    local role="$1"
    shift
    if [ "$(c849_payload_select)" = volume ]; then
        c849_fixture_work_mount >/dev/null || return 2
        {
            declare -f c849_validate_seed_relative c849_validate_seed_tree c849_manifest_write c849_manifest_validate c849_manifest_compare c849_recovery_validate c849_fixture_tree_mutate
            printf '%s\n' '"$@"'
        } | c849_fixture_helper_exec "$role" /bin/bash -s -- "$@"
    else
        "$@"
    fi
}

# Stream src_dir/. into dest_dir on dest_container. Both pipeline ends count.
# The source spec is the dot directory, not a glob, so dotfiles and modes survive.
c849_payload_transfer() {
    local src_container="$1" src_dir="$2" dest_container="$3" dest_dir="$4" status=0
    case "$src_dir" in
        /fixture/*) ;;
        *) return 2 ;;
    esac
    case "$dest_dir" in
        /fixture/*) ;;
        *) return 2 ;;
    esac
    set -o pipefail
    docker cp "${src_container}:${src_dir}/." - \
        | docker exec -i --user 0:0 "$dest_container" tar -x -p -C "$dest_dir" \
        || status=$?
    return "$status"
}

# Transfer, validate with the real tree validator, then import and mark.
# Either failed copy end returns before import and before the marker.
c849_payload_accept_transfer() {
    local src_container="$1" src_dir="$2" dest_container="$3" dest_dir="$4" marker="$5" image="$6"
    if ! c849_payload_transfer "$src_container" "$src_dir" "$dest_container" "$dest_dir"; then
        return 1
    fi
    {
        declare -f c849_validate_seed_relative c849_validate_seed_tree
        printf '%s\n' 'c849_validate_seed_tree "$1"'
    } | c849_fixture_helper_exec writer /bin/bash -s -- "$dest_dir" || return 2
    docker run --rm --network none --user 0:0 --entrypoint /bin/sh \
        --mount "type=volume,source=c849${RUN}-work,target=/fixture,volume-nocopy" \
        "$image" \
        -c 'cp -a /fixture/cache/stage/. /fixture/cache/imported/' \
        || return 3
    printf 'accepted\n' > "$marker" || return 4
}

c849_seed_cleanup() {
    [ -n "${C849_SEED_STAGE:-}" ] || return 0
    c849_payload_fs writer 'rm -rf -- "$1"' bash "$C849_SEED_STAGE" \
        || printf 'WARN CacheStageCleanupFailed\n' >&2
}

c849_seed_failure() {
    local donor="$1" diagnosis="$2"
    if [ -n "$donor" ] && [ "$(docker inspect -f '{{.State.Running}}' "$donor" 2>/dev/null || true)" = false ]; then
        docker start "$donor" >/dev/null 2>&1 || true
    fi
    write_result false "$diagnosis" 2
}

c849_validate_seed_relative() {
    local path="$1"
    case "$path" in
        ''|/*|.|..|./*|../*|*/../*|*/..|*/./*|*/.|*//*|*/)
            printf 'CacheDonorUnsafePath\n'; return 2 ;;
    esac
    if [[ "$path" == *$'\n'* || "$path" == *$'\r'* ]]; then
        printf 'CacheDonorUnsafePath\n'; return 2
    fi
}

c849_validate_seed_tree() {
    local stage="$1" package version entry relative complete=0 unsafe
    [ -d "$stage/packages" ] && [ -d "$stage/npm" ] || { printf 'CacheDonorVersionInvalid\n'; return 2; }
    unsafe="$(find "$stage" \( -type l -o -type b -o -type c -o -type p -o -type s -o -type f -links +1 \) -print -quit)" || return 2
    [ -z "$unsafe" ] || { printf 'CacheDonorUnsafeEntry\n'; return 2; }
    while IFS= read -r -d '' entry; do
        relative="${entry#"$stage"/}"
        c849_validate_seed_relative "$relative" || return 2
    done < <(find "$stage" -mindepth 1 -print0)
    for package in "$stage/packages"/* "$stage/packages"/.[!.]* "$stage/packages"/..?*; do
        [ -e "$package" ] || continue
        [ -d "$package" ] || { printf 'CacheDonorVersionInvalid\n'; return 2; }
        for version in "$package"/* "$package"/.[!.]* "$package"/..?*; do
            [ -e "$version" ] || continue
            [ -d "$version" ] || { printf 'CacheDonorVersionInvalid\n'; return 2; }
            if [ ! -s "$version/.nupkg.metadata" ]; then
                rm -rf -- "$version" || { printf 'CacheDonorVersionIncomplete\n'; return 2; }
            elif [ ! -f "$version/.nupkg.metadata" ]; then
                printf 'CacheDonorVersionInvalid\n'; return 2
            else complete=$((complete + 1)); fi
        done
    done
    [ "$complete" -gt 0 ] || { printf 'CacheDonorPackagesEmpty\n'; return 2; }
}

# Versioned canonical recovery evidence. Paths remain private to the host; callers
# export only the digest. Every scan fails closed before any ready publication.
c849_manifest_write() {
    local root="$1" output="$2" list path relative kind size mode digest unsafe
    local LC_ALL=C
    export LC_ALL
    [ -d "$root/packages" ] && [ ! -L "$root/packages" ] && [ -d "$root/npm" ] && [ ! -L "$root/npm" ] || return 2
    unsafe="$(find "$root/packages" "$root/npm" \( -type l -o -type b -o -type c -o -type p -o -type s -o -type f -links +1 \) -print -quit)" || return 2
    [ -z "$unsafe" ] || return 2
    list="$(mktemp)" || return 2
    if ! find "$root/packages" "$root/npm" -print0 > "$list"; then rm -f -- "$list"; return 2; fi
    if ! sort -z -o "$list" "$list"; then rm -f -- "$list"; return 2; fi
    printf 'c849-manifest-v1\0' > "$output" || { rm -f -- "$list"; return 2; }
    while IFS= read -r -d '' path; do
        relative="${path#"$root"/}"
        c849_validate_seed_relative "$relative" >/dev/null || { rm -f -- "$list"; return 2; }
        if [ -d "$path" ] && [ ! -L "$path" ]; then
            kind=D; size=0; mode=-; digest=-
        elif [ -f "$path" ] && [ ! -L "$path" ] && [ "$(stat -c %h -- "$path")" = 1 ]; then
            kind=F
            size="$(stat -c %s -- "$path")" || { rm -f -- "$list"; return 2; }
            mode="$(stat -c %a -- "$path")" || { rm -f -- "$list"; return 2; }
            mode="$(printf '%03o' "$((8#$mode & 8#111))")"
            digest="$(sha256sum -- "$path")" || { rm -f -- "$list"; return 2; }
            digest="${digest%% *}"
            [[ "$size" =~ ^[0-9]+$ && "$digest" =~ ^[0-9a-f]{64}$ ]] || { rm -f -- "$list"; return 2; }
        else rm -f -- "$list"; return 2; fi
        printf '%s\0%s\0%s\0%s\0%s\0' "$kind" "$relative" "$size" "$mode" "$digest" >> "$output" || { rm -f -- "$list"; return 2; }
    done < "$list"
    rm -f -- "$list"
}

c849_manifest_validate() {
    local manifest="$1" header kind path size mode digest previous='' packages=0 npm=0
    local LC_ALL=C
    export LC_ALL
    [ -f "$manifest" ] && [ ! -L "$manifest" ] && [ -s "$manifest" ] || return 2
    {
        IFS= read -r -d '' header && [ "$header" = c849-manifest-v1 ] || return 2
        while :; do
            kind=''
            if ! IFS= read -r -d '' kind; then [ -z "$kind" ] || return 2; break; fi
            IFS= read -r -d '' path && IFS= read -r -d '' size && IFS= read -r -d '' mode && IFS= read -r -d '' digest || return 2
            c849_validate_seed_relative "$path" >/dev/null || return 2
            case "$path" in packages|npm|packages/*|npm/*) ;; *) return 2 ;; esac
            [ -z "$previous" ] || [[ "$path" > "$previous" ]] || return 2
            previous="$path"
            case "$kind" in
                D) [ "$size:$mode:$digest" = '0:-:-' ] || return 2 ;;
                F) [[ "$size" =~ ^(0|[1-9][0-9]*)$ && "$mode" =~ ^[01]{3}$ && "$digest" =~ ^[0-9a-f]{64}$ ]] || return 2 ;;
                *) return 2 ;;
            esac
            if [ "$path" = packages ]; then [ "$kind" = D ] || return 2; packages=1; fi
            if [ "$path" = npm ]; then [ "$kind" = D ] || return 2; npm=1; fi
        done
    } < "$manifest"
    [ "$packages:$npm" = 1:1 ]
}

c849_manifest_compare() {
    local root="$1" manifest="$2" actual status=0
    c849_manifest_validate "$manifest" || return 2
    actual="$(mktemp)" || return 2
    c849_manifest_write "$root" "$actual" && cmp -s "$actual" "$manifest" || status=2
    rm -f -- "$actual"
    return "$status"
}

c849_compare_import() {
    local stage="$1" image="$2"
    local snapshot="type=bind,source=$stage,target=/snapshot,readonly"
    local manifest=/snapshot/recovery.manifest
    if [ "$(c849_payload_select)" = volume ]; then
        snapshot="$(c849_fixture_work_mount),readonly" || return 2
        manifest="$stage/recovery.manifest"
    fi
    # The helper sees only the two imported trees and the staged manifest, all read-only.
    {
        declare -f c849_validate_seed_relative c849_manifest_write c849_manifest_validate c849_manifest_compare
        printf '\nc849_manifest_compare /import "$1"\n'
    } | docker run --rm -i --network none --user 0:0 --entrypoint /bin/bash \
        --mount "$snapshot" \
        --mount "type=volume,source=$C849_PACKAGES,target=/import/packages,readonly,volume-nocopy" \
        --mount "type=volume,source=$C849_NPM,target=/import/npm,readonly,volume-nocopy" \
        "$image" -s -- "$manifest"
}

c849_recovery_validate() {
    local recovery="$1" expected="$2" parent="$3" actual
    [ "${recovery%/*}" = "$parent" ] && [[ "${recovery##*/}" =~ ^recovery-[a-z0-9-]+$ ]] \
        || { printf 'CacheRecoveryInvalid\n'; return 2; }
    [ -d "$recovery" ] && [ ! -L "$recovery" ] && [ "$(realpath -e -- "$recovery")" = "$recovery" ] \
        || { printf 'CacheRecoveryMissing\n'; return 2; }
    [ -d "$recovery/packages" ] && [ -d "$recovery/npm" ] && [ -f "$recovery/recovery.manifest" ] && [ ! -L "$recovery/recovery.manifest" ] \
        || { printf 'CacheRecoveryMissing\n'; return 2; }
    actual="$(sha256sum -- "$recovery/recovery.manifest")" || { printf 'CacheRecoveryChanged\n'; return 2; }
    [ "${actual%% *}" = "$expected" ] && c849_manifest_compare "$recovery" "$recovery/recovery.manifest" \
        || { printf 'CacheRecoveryChanged\n'; return 2; }
}

c849_recovery_check() {
    local diagnosis
    diagnosis="$(c849_payload_call reader c849_recovery_validate "$1" "$2" "$(c849_payload_root)")" \
        || write_result false "${diagnosis:-CacheRecoveryChanged}" 2
}

c849_contract_receipt() {
    local smoke="$1"
    case "$C849_SCHEMA:$C849_KIND:$C849_DIGEST_TYPE:$smoke" in
        legacy:full:payload-sha256:passed|legacy:full:payload-sha256:not-run|3:full:manifest-sha256:passed|3:full:manifest-sha256:not-run|2:cold:none:not-run) ;;
        *) write_result false CacheSeedMarkerInvalid 2 ;;
    esac
    printf 'schema=%s\nkind=%s\ndigest-type=%s\ndigest=%s\nsmoke=%s\n' \
        "$C849_SCHEMA" "$C849_KIND" "$C849_DIGEST_TYPE" "$C849_DIGEST" "$smoke" > "$CASE_DIR/seed-contract.txt"
    printf '%s\n' "$C849_KIND" > "$CASE_DIR/seed-kind.txt"
    if [ "$C849_KIND" = full ]; then printf '%s\n' "$C849_DIGEST" > "$CASE_DIR/seed-hash.txt"; fi
}

# The source is an operator-selected host path. Accept only cache payload paths and
# materialize ordinary files/directories; tarfile.extractall would also create links.
c849_saved_copy() {
    if declare -F c849_payload_note >/dev/null 2>&1; then
        c849_payload_note saved || return $?
    fi
    local source="$1" stage="$2" image="$3" diagnosis
    source="${source%/}"
    [ -n "$source" ] && [ "${source#/}" != "$source" ] && [ ! -L "$source" ] \
        && [ "$(realpath -e -- "$source" 2>/dev/null)" = "$source" ] \
        && { [ -f "$source" ] || [ -d "$source" ]; } \
        || { printf 'CacheSavedDonorInvalid\n'; return 2; }
    # Unit 68: the import is the host-published CLI's c849-import-saved-donor (C849SavedDonorImport), mounted read-only; the
    # bridge no longer copies scripts/c849-import-saved-donor.ps1 here. Its stdout is the diagnosis, as the script's was.
    c849_cli || { printf 'CacheSavedDonorReadFailed\n'; return 2; }
    diagnosis="$(docker run --rm --network none --user "$(id -u):$(id -g)" --entrypoint dotnet \
        --mount "type=bind,source=$source,target=/saved,readonly" \
        --mount "type=bind,source=$stage,target=/stage" \
        --mount "type=bind,source=$C849_CLI_DIR,target=/opt/antiphon-cli,readonly" \
        "$image" exec /opt/antiphon-cli/Antiphon.Scripts.dll c849-import-saved-donor --source /saved --stage /stage)" \
        || { printf '%s\n' "${diagnosis:-CacheSavedDonorReadFailed}"; return 2; }
}

# Cold creation is deliberately separate from c849_prepare: that legacy helper can
# create and probe one root before it knows whether another root is safe.
c849_cold_volume_facts() {
    local name="$1" role="$2" require_empty="$3" allow_uninitialized="${4:-}" names facts path mode entry
    names="$(docker volume ls -q)" || write_result false CacheFirstSeedPreconditionUnknown 2
    if ! printf '%s\n' "$names" | grep -Fxq "$name"; then
        C849_COLD_PRESENT=0
        return 0
    fi
    C849_COLD_PRESENT=1
    facts="$(docker volume inspect "$name")" || write_result false CacheFirstSeedPreconditionUnknown 2
    printf '%s' "$facts" | jq -e --arg n "$name" --arg r "$role" '
      length == 1 and .[0].Name == $n and .[0].Driver == "local" and
      (.[0].Options == null or .[0].Options == {}) and
      .[0].Labels["io.antiphon.owner"] == "server2-runner" and
      .[0].Labels["io.antiphon.cache-schema"] == "1" and
      .[0].Labels["io.antiphon.cache-role"] == $r' >/dev/null \
        || write_result false CacheVolumeForeign 2
    path="$(printf '%s' "$facts" | jq -r '.[0].Mountpoint')" \
        || write_result false CacheFirstSeedPreconditionUnknown 2
    [ "$path" = "$C849_COLD_DOCKER_ROOT/volumes/$name/_data" ] \
        || write_result false CacheRootInvalid 2
    sudo -n test -d "$path" && ! sudo -n test -L "$path" \
        && [ "$(sudo -n realpath -e -- "$path" 2>/dev/null)" = "$path" ] \
        || write_result false CacheRootInvalid 2
    mode="$(sudo -n stat -c '%u:%g:%a' -- "$path")" \
        || write_result false CacheRootInvalid 2
    if [ "$name" != "$allow_uninitialized" ]; then
        [ "$mode" = 1654:1654:700 ] || write_result false CacheRootOwnershipInvalid 2
    fi
    if [ "$require_empty" = yes ]; then
        entry="$(sudo -n find "$path" -mindepth 1 -print -quit)" \
            || write_result false CacheFirstSeedPreconditionUnknown 2
        [ -z "$entry" ] || write_result false CacheUnmarkedContent 2
    fi
}

c849_write_cold_status_receipts() {
    local status="$1" temp="$2"
    printf '%s' "$temp" | jq -c '{sessions,runnerSessions,queuedTasks,retiredAt,available,dispatchEligible,acceptingNewWork,draining,retireWhenIdle,redirectTo}' \
        > "$CASE_DIR/status.json" || write_result false CacheFirstSeedPreconditionUnknown 2
    printf '%s' "$status" | jq -c '{sessions,runnerSessions,queuedTasks,dispatchEligible,acceptingNewWork,draining}' \
        > "$CASE_DIR/main-status.json" || write_result false CacheFirstSeedPreconditionUnknown 2
}

c849_cold_reuse_receipts() {
    local status temp
    command -v jq >/dev/null || write_result false CacheFirstSeedPreconditionUnknown 2
    status="$(c849_status_body server2)" || write_result false CacheFirstSeedPreconditionUnknown 2
    printf '%s' "$status" | jq -e '
      (.sessions | type) == "number" and .sessions >= 0 and .sessions == (.sessions | floor) and
      (.queuedTasks | type) == "number" and .queuedTasks >= 0 and .queuedTasks == (.queuedTasks | floor) and
      ((.runnerSessions | type) == "number" and .runnerSessions >= 0 and .runnerSessions == (.runnerSessions | floor)) and
      (.acceptingNewWork | type) == "boolean" and (.draining | type) == "boolean" and
      (.dispatchEligible | type) == "boolean"' >/dev/null \
        || write_result false CacheFirstSeedPreconditionUnknown 2
    temp="$(c849_status_body server2-temp)" || write_result false CacheFirstSeedPreconditionUnknown 2
    printf '%s' "$temp" | jq -e '
      has("retiredAt") and has("available") and has("dispatchEligible") and
      has("acceptingNewWork") and has("draining") and has("retireWhenIdle") and
      has("redirectTo") and has("sessions") and has("queuedTasks") and
      has("runnerSessions") and
      (.sessions | type) == "number" and (.queuedTasks | type) == "number" and
      (.runnerSessions == null or (.runnerSessions | type) == "number")' >/dev/null \
        || write_result false CacheFirstSeedPreconditionUnknown 2
    printf '%s' "$temp" | jq -e '
      has("runnerSessions") and .available == false and
      .dispatchEligible == false and .acceptingNewWork == false and
      .draining == true and .redirectTo == "server2" and
      (.sessions | type) == "number" and .sessions == 0 and
      (.queuedTasks | type) == "number" and .queuedTasks == 0 and
      (.runnerSessions == null or ((.runnerSessions | type) == "number" and .runnerSessions == 0)) and
      ((.retiredAt != null and .retireWhenIdle == true) or
       (.retiredAt == null and .retireWhenIdle == false))' >/dev/null \
        || write_result false CacheFirstSeedTempNotRetired 2
    c849_no_temp_containers
    c849_write_cold_status_receipts "$status" "$temp"
}

c849_cold_proof() {
    local phase="$1" require_empty="$2" allowed_helper="${3:-}" allow_uninitialized="${4:-}" main_list main facts status temp containers container id mounts source destination canonical name target
    command -v jq >/dev/null || write_result false CacheFirstSeedPreconditionUnknown 2
    C849_COLD_DOCKER_ROOT="$(docker info -f '{{.DockerRootDir}}')" \
        || write_result false CacheFirstSeedPreconditionUnknown 2
    [ -n "$C849_COLD_DOCKER_ROOT" ] && ! sudo -n test -L "$C849_COLD_DOCKER_ROOT" \
        && [ "$(sudo -n realpath -e -- "$C849_COLD_DOCKER_ROOT")" = "$C849_COLD_DOCKER_ROOT" ] \
        || write_result false CacheFirstSeedPreconditionUnknown 2
    main_list="$(docker ps -q --no-trunc --filter "label=com.docker.compose.project=$HOST_PROJECT" \
        --filter 'label=com.docker.compose.service=session-runner')" \
        || write_result false CacheFirstSeedPreconditionUnknown 2
    [ "$(printf '%s\n' "$main_list" | sed '/^$/d' | wc -l)" -eq 1 ] \
        || write_result false CacheFirstSeedPreconditionUnknown 2
    main="$main_list"
    facts="$(docker inspect "$main")" || write_result false CacheFirstSeedPreconditionUnknown 2
    printf '%s' "$facts" | jq -e --arg p "$HOST_PROJECT" '
      length == 1 and .[0].State.Running == true and
      .[0].Config.Labels["com.docker.compose.project"] == $p and
      .[0].Config.Labels["com.docker.compose.service"] == "session-runner" and
      (.[0].Id | type == "string" and length >= 12) and
      (.[0].Image | test("^sha256:[0-9a-f]{64}$"))' >/dev/null \
        || write_result false CacheFirstSeedPreconditionUnknown 2
    id="$(printf '%s' "$facts" | jq -r '.[0].Id')"
    mounts="$(printf '%s' "$facts" | jq -c '.[0].Mounts | map({Type,Name,Source,Destination,RW}) | sort_by(.Destination)')" \
        || write_result false CacheFirstSeedPreconditionUnknown 2
    printf '%s' "$facts" | jq -e '
      [.[0].Mounts[] | select(.Destination as $d |
        ["/home/app/.nuget/packages","/var/cache/antiphon/nuget-scratch","/home/app/.npm/_cacache"] |
        any(. as $p | $d == $p or ($d | startswith($p+"/")) or ($p | startswith($d+"/"))))] | length == 0' >/dev/null \
        || write_result false CacheFirstSeedVolumeInUse 2
    if [ -n "${C849_COLD_MAIN_ID:-}" ]; then
        [ "$id" = "$C849_COLD_MAIN_ID" ] \
            && [ "$(printf '%s' "$facts" | jq -r '.[0].Image')" = "$C849_COLD_MAIN_IMAGE" ] \
            && [ "$mounts" = "$C849_COLD_MAIN_MOUNTS" ] \
            || write_result false CacheFirstSeedMainMountChanged 2
    else
        C849_COLD_MAIN_ID="$id"
        C849_COLD_MAIN_IMAGE="$(printf '%s' "$facts" | jq -r '.[0].Image')"
        C849_COLD_MAIN_MOUNTS="$mounts"
        docker image inspect "$C849_COLD_MAIN_IMAGE" >/dev/null 2>&1 \
            || write_result false CacheHelperImageMissing 2
    fi
    status="$(c849_status_body server2)" || write_result false CacheFirstSeedPreconditionUnknown 2
    printf '%s' "$status" | jq -e '
      (.sessions | type) == "number" and .sessions >= 0 and .sessions == (.sessions | floor) and
      (.queuedTasks | type) == "number" and .queuedTasks >= 0 and .queuedTasks == (.queuedTasks | floor) and
      ((.runnerSessions | type) == "number" and .runnerSessions >= 0 and .runnerSessions == (.runnerSessions | floor)) and
      (.acceptingNewWork | type) == "boolean" and (.draining | type) == "boolean" and
      (.dispatchEligible | type) == "boolean"' >/dev/null \
        || write_result false CacheFirstSeedPreconditionUnknown 2
    temp="$(c849_status_body server2-temp)" || write_result false CacheFirstSeedPreconditionUnknown 2
    printf '%s' "$temp" | jq -e '
      has("retiredAt") and has("available") and has("dispatchEligible") and
      has("acceptingNewWork") and has("draining") and has("retireWhenIdle") and
      has("redirectTo") and has("sessions") and has("queuedTasks") and
      has("runnerSessions") and
      (.sessions | type) == "number" and (.queuedTasks | type) == "number" and
      (.runnerSessions == null or (.runnerSessions | type) == "number")' >/dev/null \
        || write_result false CacheFirstSeedPreconditionUnknown 2
    printf '%s' "$temp" | jq -e '
      has("runnerSessions") and .retiredAt != null and .available == false and
      .dispatchEligible == false and .acceptingNewWork == false and
      .draining == true and .retireWhenIdle == true and .redirectTo == "server2" and
      (.sessions | type) == "number" and .sessions == 0 and
      (.queuedTasks | type) == "number" and .queuedTasks == 0 and
      (.runnerSessions == null or ((.runnerSessions | type) == "number" and .runnerSessions == 0))' >/dev/null \
        || write_result false CacheFirstSeedTempNotRetired 2
    c849_no_temp_containers
    if [ "$phase" = P6 ]; then
        c849_write_cold_status_receipts "$status" "$temp"
    fi
    c849_cold_volume_facts "$C849_PACKAGES" nuget-packages "$require_empty" "$allow_uninitialized"
    c849_cold_volume_facts "$C849_SCRATCH" nuget-scratch "$require_empty" "$allow_uninitialized"
    c849_cold_volume_facts "$C849_NPM" npm-content "$require_empty" "$allow_uninitialized"
    containers="$(docker ps -aq --no-trunc)" || write_result false CacheFirstSeedPreconditionUnknown 2
    while IFS= read -r container; do
        [ -n "$container" ] || continue
        facts="$(docker inspect "$container")" || write_result false CacheFirstSeedPreconditionUnknown 2
        printf '%s' "$facts" | jq -e --arg root "$C849_COLD_DOCKER_ROOT" \
          --arg a "$C849_PACKAGES" --arg b "$C849_SCRATCH" --arg c "$C849_NPM" \
          --arg helper "$allowed_helper" --arg requested "$container" '
          def overlaps($s;$p): $s == $p or ($s | startswith($p+"/")) or ($p | startswith($s+"/"));
          length == 1 and (.[0].Id | type == "string") and .[0].Id == $requested and
          ((.[0].Id == $helper and $helper != "") or
           ([.[0].Mounts[] | select(
             (.Type == "volume" and (.Name == $a or .Name == $b or .Name == $c)) or
             (.Type == "bind" and (.Source as $s | [$a,$b,$c] | any(. as $n |
               overlaps($s;$root+"/volumes/"+$n+"/_data"))))) ] | length == 0))' >/dev/null \
            || write_result false CacheFirstSeedVolumeInUse 2
        while IFS=$'\t' read -r source destination; do
            [ -n "$source" ] || continue
            canonical="$(sudo -n realpath -m -- "$source")" \
                || write_result false CacheFirstSeedPreconditionUnknown 2
            for name in "$C849_PACKAGES" "$C849_SCRATCH" "$C849_NPM"; do
                target="$C849_COLD_DOCKER_ROOT/volumes/$name/_data"
                case "$canonical/" in "$target/"* ) write_result false CacheFirstSeedVolumeInUse 2 ;; esac
                case "$target/" in "$canonical/"* ) write_result false CacheFirstSeedVolumeInUse 2 ;; esac
            done
        done < <(printf '%s' "$facts" | jq -r '.[0].Mounts[] | select(.Type == "bind") | [.Source,.Destination] | @tsv')
    done <<< "$containers"
    printf 'phase=%s main=%s containers=%s\n' "$phase" "$id" "$(printf '%s\n' "$containers" | sed '/^$/d' | wc -l)" \
        >> "$CASE_DIR/cold-proof.txt"
}

c849_cold_probe() {
    local name="$1" phase="$2" helper code=0 timed_out=0 role path canary
    helper="c849-cold-${RUN}-${phase}"
    c849_cold_proof "pre-$phase" yes
    timeout --kill-after=2s 10s docker run --name "$helper" --network none --user 1654:1654 \
        --entrypoint /bin/sh --mount "type=volume,source=$name,target=/cache,volume-nocopy" \
        "$C849_COLD_MAIN_IMAGE" -c 'set -eu; p="/cache/.c849-cold-$1"; (umask 077; : > "$p"); mv "$p" "$p.moved"; rm "$p.moved"' sh "$RUN" \
        >/dev/null 2>> "$CASE_DIR/command.log" || code=$?
    if [ "$code" -eq 124 ] || [ "$code" -eq 137 ]; then timed_out=1; fi
    docker rm -f "$helper" >/dev/null 2>&1 || write_result false CacheSeedProbeCleanupFailed 2
    [ -z "$(docker ps -aq --filter "name=^/${helper}$")" ] \
        || write_result false CacheSeedProbeCleanupFailed 2
    role=nuget-packages
    [ "$name" = "$C849_SCRATCH" ] && role=nuget-scratch
    [ "$name" = "$C849_NPM" ] && role=npm-content
    c849_cold_volume_facts "$name" "$role" no
    path="$C849_COLD_DOCKER_ROOT/volumes/$name/_data"
    canary="$path/.c849-cold-$RUN"
    if sudo -n test -e "$canary" || sudo -n test -L "$canary" \
        || sudo -n test -e "$canary.moved" || sudo -n test -L "$canary.moved"; then
        sudo -n rm -f -- "$canary" "$canary.moved" \
            || write_result false CacheSeedProbeCleanupFailed 2
        ! sudo -n test -e "$canary" && ! sudo -n test -L "$canary" \
            && ! sudo -n test -e "$canary.moved" && ! sudo -n test -L "$canary.moved" \
            || write_result false CacheSeedProbeCleanupFailed 2
        code=1
    fi
    if [ "$timed_out" -eq 1 ]; then
        write_result false CacheColdProbeTimeout 2
    fi
    [ "$code" -eq 0 ] || write_result false CacheRootNotWritable 2
    c849_cold_proof "$phase" yes
}

c849_cold_seed() {
    local item name role names
    require_lane host
    if declare -F c849_payload_note >/dev/null 2>&1; then
        c849_payload_note cold || return $?
    fi
    c849_lock
    [ ! -e "$C849_READY" ] && [ ! -L "$C849_READY" ] \
        || write_result false CacheSeedMarkerInvalid 2
    c849_cold_proof P0 yes
    for item in "$C849_PACKAGES:nuget-packages" "$C849_SCRATCH:nuget-scratch" "$C849_NPM:npm-content"; do
        name="${item%%:*}"; role="${item#*:}"
        names="$(docker volume ls -q)" || write_result false CacheFirstSeedPreconditionUnknown 2
        if ! printf '%s\n' "$names" | grep -Fxq "$name"; then
            if docker volume inspect "$name" >/dev/null 2>&1; then
                write_result false CacheFirstSeedPreconditionUnknown 2
            fi
            docker volume create --driver local --label io.antiphon.owner=server2-runner \
                --label io.antiphon.cache-schema=1 --label "io.antiphon.cache-role=$role" "$name" >/dev/null \
                || write_result false CacheVolumeCreateFailed 2
            c849_cold_proof "before-init-$role" yes '' "$name"
            # Do not give docker run an absent source: Docker would create it without labels.
            c849_cold_volume_facts "$name" "$role" yes "$name"
            [ "$C849_COLD_PRESENT" = 1 ] || write_result false CacheFirstSeedPreconditionUnknown 2
            docker run --rm --network none --user 0:0 --entrypoint /bin/sh \
                --mount "type=volume,source=$name,target=/cache,volume-nocopy" "$C849_COLD_MAIN_IMAGE" \
                -c 'chown 1654:1654 /cache && chmod 0700 /cache' >/dev/null \
                || write_result false CacheVolumeInitFailed 2
        fi
        c849_cold_proof "init-$role" yes
    done
    c849_cold_proof P1 yes
    c849_cold_probe "$C849_PACKAGES" P2
    c849_cold_probe "$C849_SCRATCH" P3
    c849_cold_probe "$C849_NPM" P4
    c849_cold_proof P5 yes
    sudo -n install -d -o mc -g mc -m 0700 "$SERVER2_ROOT/cache"
    [ ! -e "$C849_READY" ] && [ ! -L "$C849_READY" ] || write_result false CacheSeedMarkerInvalid 2
    printf 'schema=2\nkind=cold\ncold=true\nsource-sha=%s\nimage=%s\npackages=%s\nscratch=%s\nnpm=%s\n' \
        "$SHA" "$C849_COLD_MAIN_IMAGE" "$C849_PACKAGES" "$C849_SCRATCH" "$C849_NPM" \
        > "$C849_READY.tmp-$RUN"
    chmod 0600 "$C849_READY.tmp-$RUN"
    c849_cold_proof P6 yes
    mv -T -- "$C849_READY.tmp-$RUN" "$C849_READY" || write_result false CacheSeedMarkerInvalid 2
    printf 'schema=2\nkind=cold\ndigest-type=none\ndigest=none\nsmoke=not-run\n' > "$CASE_DIR/seed-contract.txt"
    printf 'ready=true kind=cold writable=3\n' > "$CASE_DIR/seed.txt"
    write_result true '' 0
}

c849_seed() {
    require_lane host
    if declare -F c849_payload_note >/dev/null 2>&1; then
        c849_payload_note seed || return $?
    fi
    if [ "${C590_COLD_SEED:-0}" = 1 ]; then
        [ -z "${C590_SAVED_DONOR:-}" ] || write_result false CacheDonorSourceConflict 2
        [ ! -e "$C849_READY" ] && [ ! -L "$C849_READY" ] \
            || write_result false CacheSeedMarkerInvalid 2
        c849_cold_seed
    fi
    c849_prepare yes
    local image donor donor_image stage recovery helper manifest_hash manifest_line donor_type package_bytes package_line npm_bytes npm_line now i saved name item source backend mount seed_path
    backend="$(c849_payload_select)"
    image="$(c849_image)" || {
        if [ "$?" = 11 ]; then write_result false CacheDonorLookupFailed 2; fi
        write_result false CacheHelperImageMissing 2
    }
    if [ -f "$C849_READY" ] && grep -Fxq kind=cold "$C849_READY"; then
        donor=''
    else
        donor="$(c849_optional_donor)" || write_result false CacheDonorLookupFailed 2
    fi
    saved="${C590_SAVED_DONOR:-}"
    if [ "$backend" = volume ] && [ -n "$saved" ]; then write_result false CacheDonorSourceConflict 2; fi
    if [ -e "$C849_READY" ] || [ -L "$C849_READY" ]; then
        if [ -n "$saved" ]; then
            c849_require_ready
        else
            c849_require_ready allow-cold
        fi
        c849_contract_receipt not-run
        if [ "$C849_KIND" = cold ]; then
            c849_no_temp_containers
            c849_cold_reuse_receipts
            printf 'ready=true kind=cold writable=3\n' > "$CASE_DIR/seed.txt"
            write_result true '' 0
        fi
        if [ -n "$donor" ]; then
            c849_status_zero server2-temp reconnected || write_result false CacheDonorNotReady 2
            c849_status_body server2-temp | jq -c '{sessions,runnerSessions,queuedTasks,draining,retireWhenIdle,redirectTo,dispatchEligible,acceptingNewWork}' \
                > "$CASE_DIR/status.json" || write_result false CacheDonorReconnectReceiptMissing 2
        else
            c849_no_temp_containers
        fi
        printf 'ready=true donor=%s reused=true\n' "$donor" > "$CASE_DIR/seed.txt"
        write_result true '' 0
    fi
    if [ -z "$donor" ] && [ -z "$saved" ]; then
        write_result false 'CacheSeedRequired: run scripts/antiphon verify-card0849-caches --case Seed --saved-donor /home/mc/runner-cache-donor/temp-runner-cache.tar' 2
    fi
    if [ -n "$saved" ]; then
        [ -z "$donor" ] || write_result false CacheDonorSourceConflict 2
        c849_no_temp_containers
        c849_prune_idle
        c849_no_cache_attachments
        donor_image="$(docker image inspect -f '{{.Id}}' "$image")" \
            || write_result false CacheHelperImageMissing 2
        [[ "$donor_image" =~ ^sha256:[0-9a-f]{64}$ ]] || write_result false CacheHelperImageMissing 2
    else
        donor_image="$(docker image inspect -f '{{.Id}}' "$image")" || write_result false CacheHelperImageMissing 2
        [[ "$donor_image" =~ ^sha256:[0-9a-f]{64}$ ]] || write_result false CacheHelperImageMissing 2
        c849_status_zero server2-temp || c849_seed_failure "$donor" CacheDonorNotIdleDrained
    fi
    for name in "$C849_PACKAGES" "$C849_SCRATCH" "$C849_NPM"; do
        c849_empty_volume "$name" "$image" || write_result false CacheUnmarkedContent 2
    done
    # A tracked session count alone cannot see a separate cache writer. Refuse a donor with
    # any app-uid restore/build/npm process after its drain has reached zero.
    local active ps_out
    if [ -n "$donor" ]; then
        ps_out="$(docker exec "$donor" ps -eo uid,comm)" \
            || write_result false CacheDonorConsumerUnknown 2
        active="$(printf '%s\n' "$ps_out" | awk '$1==1654 && $2 ~ /^(dotnet|nuget|npm|node)$/ {n++} END {print n+0}')" \
            || write_result false CacheDonorConsumerUnknown 2
        [ "$active" = 0 ] || write_result false CacheDonorConsumerBusy 2
    fi
    if [ "$backend" = host ]; then
        sudo -n install -d -o mc -g mc -m 0700 "$SERVER2_ROOT/cache"
    fi
    # Keep ownership in the shell running the EXIT trap, including on a direct refusal.
    trap 'exit 129' HUP
    trap 'exit 130' INT
    trap 'exit 143' TERM
    C849_SEED_STAGE="$(c849_payload_fs writer 'mktemp -d "$1/stage-$2-XXXXXXXX"' bash "$(c849_payload_root)" "$RUN")" \
        || c849_seed_failure "$donor" CacheStageCreateFailed
    stage="$C849_SEED_STAGE"
    c849_payload_fs writer 'mkdir -m 0700 "$1/packages" "$1/npm"' bash "$stage" || c849_seed_failure "$donor" CacheStageCreateFailed
    if [ -n "$saved" ]; then
        local copy_diagnosis
        copy_diagnosis="$(c849_saved_copy "$saved" "$stage" "$image")" \
            || c849_seed_failure '' "$copy_diagnosis"
        c849_prune_idle
        c849_no_cache_attachments
    else
        c849_status_zero server2-temp || write_result false CacheDonorNotIdleDrained 2
        docker stop "$donor" >/dev/null || c849_seed_failure "$donor" CacheDonorStopFailed
        if [ "$backend" = volume ]; then
            set -o pipefail
            docker cp "$donor:/home/app/.nuget/packages/." - | c849_fixture_helper_exec writer tar -x -p -C "$stage/packages" \
                || c849_seed_failure "$donor" CacheDonorPackageCopyFailed
            docker cp "$donor:/home/app/.npm/_cacache/." - | c849_fixture_helper_exec writer tar -x -p -C "$stage/npm" \
                || c849_seed_failure "$donor" CacheDonorNpmCopyFailed
        else
            docker cp "$donor:/home/app/.nuget/packages/." "$stage/packages" >/dev/null 2>&1 \
                || c849_seed_failure "$donor" CacheDonorPackageCopyFailed
            docker cp "$donor:/home/app/.npm/_cacache/." "$stage/npm" >/dev/null 2>&1 \
                || c849_seed_failure "$donor" CacheDonorNpmCopyFailed
        fi
    fi
    # Validate the stopped donor's staged copy before the first import. The same
    # function is exercised by the isolated fixture's malformed-tree controls.
    local tree_diagnosis
    tree_diagnosis="$(c849_payload_call writer c849_validate_seed_tree "$stage")" \
        || c849_seed_failure "$donor" "$tree_diagnosis"
    mount="type=bind,source=$stage/npm,target=/npm/_cacache"
    seed_path=/npm
    if [ "$backend" = volume ]; then
        mount="$(c849_fixture_work_mount)" || c849_seed_failure "$donor" CacheStageCreateFailed
        seed_path="$stage/npm-cache"
        c849_payload_fs writer 'mkdir "$1"; ln -s ../npm "$1/_cacache"' bash "$seed_path" || c849_seed_failure "$donor" CacheStageCreateFailed
        # npm creates _logs here; use the writer that must remove them afterward.
        c849_fixture_helper_exec writer npm cache verify --cache "$seed_path" >/dev/null 2>&1 \
            || c849_seed_failure "$donor" NpmStagedIntegrityFailed
    else
        docker run --rm --network none --user 0:0 --entrypoint npm \
            --mount "$mount" "$image" \
            cache verify --cache "$seed_path" >/dev/null 2>&1 \
            || c849_seed_failure "$donor" NpmStagedIntegrityFailed
    fi
    if [ "$backend" = volume ]; then c849_payload_fs writer 'rm -rf -- "$1/npm-cache"' bash "$stage" || c849_seed_failure "$donor" NpmStagedIntegrityFailed; fi
    printf 'npm-integrity=passed\n' > "$CASE_DIR/npm-integrity.txt"
    c849_payload_call writer c849_manifest_write "$stage" "$stage/recovery.manifest" || c849_seed_failure "$donor" CacheManifestFailed
    # A failed reader or a partial line is not a seed measurement. Capture the
    # status before parsing so the phase names CacheSeedMetadataFailed.
    manifest_line="$(c849_payload_fs reader 'sha256sum "$1"' bash "$stage/recovery.manifest")" \
        || c849_seed_failure "$donor" CacheSeedMetadataFailed
    manifest_hash="${manifest_line%% *}"
    [[ "$manifest_hash" =~ ^[0-9a-f]{64}$ ]] || c849_seed_failure "$donor" CacheSeedMetadataFailed
    donor_type=live
    if [ -n "$saved" ]; then
        if [ -d "$saved" ]; then donor_type=saved-directory; else donor_type=saved-tar; fi
    fi
    package_line="$(c849_payload_fs reader 'du -s -B1 "$1"' bash "$stage/packages")" \
        || c849_seed_failure "$donor" CacheSeedMetadataFailed
    package_bytes="${package_line%%$'\t'*}"
    [[ "$package_bytes" =~ ^[0-9]+$ ]] || c849_seed_failure "$donor" CacheSeedMetadataFailed
    npm_line="$(c849_payload_fs reader 'du -s -B1 "$1"' bash "$stage/npm")" \
        || c849_seed_failure "$donor" CacheSeedMetadataFailed
    npm_bytes="${npm_line%%$'\t'*}"
    [[ "$npm_bytes" =~ ^[0-9]+$ ]] || c849_seed_failure "$donor" CacheSeedMetadataFailed
    for item in "$C849_PACKAGES:packages" "$C849_NPM:npm"; do
        if [ -n "$saved" ]; then c849_no_cache_attachments; fi
        name="${item%%:*}"; source="${item#*:}"
        mount="type=bind,source=$stage/$source,target=/seed,readonly"
        seed_path=/seed
        if [ "$backend" = volume ]; then mount="$(c849_fixture_work_mount),readonly" || c849_seed_failure "$donor" CacheSeedImportFailed; seed_path="$stage/$source"; fi
        docker run --rm --network none --user 0:0 --entrypoint /bin/sh \
            --mount "$mount" \
            --mount "type=volume,source=$name,target=/cache,volume-nocopy" "$image" \
            -c 'set -eu; cp -a "$1/." /cache/; chown -R 1654:1654 /cache; find /cache -type d -exec chmod u+rwx {} +; find /cache -type f -exec chmod u+rw {} +; chmod 0700 /cache' sh "$seed_path" \
            >/dev/null || c849_seed_failure "$donor" CacheSeedImportFailed
    done
    c849_compare_import "$stage" "$image" || c849_seed_failure "$donor" CacheSeedImportChanged
    helper="c849-seed-$RUN"
    local -a helper_launch=(docker run) helper_release=(docker rm -f)
    if [ "$backend" = volume ]; then helper_launch=(c849_fixture_launch run); helper_release=(c849_fixture_consumer_release); fi
    c849_cli || c849_seed_failure "$donor" CacheSeedProbeStartFailed
    "${helper_launch[@]}" -d --name "$helper" --network antiphon-build-slots --user 1654:1654 \
        --entrypoint sleep -e HOME=/home/app \
        -e NUGET_PACKAGES=/home/app/.nuget/packages \
        -e NUGET_SCRATCH=/var/cache/antiphon/nuget-scratch \
        -e NPM_CONFIG_CACHE=/home/app/.npm \
        -e ANTIPHON_BUILD_SLOTS_URL=http://build-slots:8080/build-slots \
        --mount "type=volume,source=$C849_PACKAGES,target=/home/app/.nuget/packages,volume-nocopy" \
        --mount "type=volume,source=$C849_SCRATCH,target=/var/cache/antiphon/nuget-scratch,volume-nocopy" \
        --mount "type=volume,source=$C849_NPM,target=/home/app/.npm/_cacache,volume-nocopy" \
        --mount "type=bind,source=$C849_CLI_DIR,target=/opt/antiphon-cli,readonly" \
        "$image" infinity >/dev/null || c849_seed_failure "$donor" CacheSeedProbeStartFailed
    if ! (c849_smoke "$helper" seed); then
        "${helper_release[@]}" "$helper" >/dev/null 2>&1 || true
        c849_seed_failure "$donor" CacheSeedSmokeFailed
    fi
    "${helper_release[@]}" "$helper" >/dev/null 2>&1 \
        || c849_seed_failure "$donor" CacheSeedHelperRemovalFailed
    recovery="$(c849_payload_root)/recovery-$RUN"
    c849_payload_fs reader '[ ! -e "$1" ] && [ ! -L "$1" ]' bash "$recovery" || c849_seed_failure "$donor" CacheRecoveryExists
    c849_payload_fs writer 'mv "$1" "$2"' bash "$stage" "$recovery" || c849_seed_failure "$donor" CacheRecoverySaveFailed
    C849_SEED_STAGE=''
    if [ -n "$donor" ]; then
        docker start "$donor" >/dev/null || c849_seed_failure "$donor" CacheDonorRestartFailed
        [ "$(docker inspect -f '{{.Id}}' "$donor")" = "$donor" ] \
            || c849_seed_failure "$donor" CacheDonorIdentityChanged
        for i in $(seq 1 30); do
            if c849_status_zero server2-temp reconnected; then break; fi
            sleep 2
        done
        c849_status_zero server2-temp reconnected || c849_seed_failure "$donor" CacheDonorReconnectFailed
    else
        c849_prune_idle
        c849_no_cache_attachments
    fi
    c849_status_body server2-temp | jq -c '{sessions,runnerSessions,queuedTasks,draining,retireWhenIdle,redirectTo,dispatchEligible,acceptingNewWork}' \
        > "$CASE_DIR/status.json" || write_result false CacheDonorReconnectReceiptMissing 2
    now="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
    printf 'schema=3\nkind=full\nsource-sha=%s\nimage=%s\ndonor-type=%s\ndonor=%s\ntime=%s\npackages=%s\nscratch=%s\nnpm=%s\npackage-bytes=%s\nnpm-bytes=%s\nrecovery=%s\nmanifest-sha256=%s\n' \
        "$SHA" "$donor_image" "$donor_type" "${donor:-saved}" "$now" "$C849_PACKAGES" "$C849_SCRATCH" "$C849_NPM" "$package_bytes" "$npm_bytes" "$recovery" "$manifest_hash" > "$C849_READY.tmp-$RUN" \
        || c849_seed_failure "$donor" CacheSeedMarkerInvalid
    chmod 0600 "$C849_READY.tmp-$RUN" || c849_seed_failure "$donor" CacheSeedMarkerInvalid
    mv -T -- "$C849_READY.tmp-$RUN" "$C849_READY" || c849_seed_failure "$donor" CacheSeedMarkerInvalid
    C849_KIND=full; C849_SCHEMA=3; C849_DIGEST_TYPE=manifest-sha256; C849_DIGEST="$manifest_hash"
    c849_contract_receipt passed
    printf 'ready=true donor=%s\n' "${donor:-saved}" > "$CASE_DIR/seed.txt"
    write_result true '' 0
}

c849_require_ready() {
    local context="${1:-full-required}" marker image name role item
    C849_KIND=full
    [ -e "$C849_READY" ] || [ -L "$C849_READY" ] \
        || write_result false 'CacheSeedRequired: run scripts/antiphon verify-card0849-caches --case Seed --saved-donor /home/mc/runner-cache-donor/temp-runner-cache.tar' 2
    [ -f "$C849_READY" ] && [ ! -L "$C849_READY" ] && [ -s "$C849_READY" ] \
        || write_result false CacheSeedMarkerInvalid 2
    C849_SCHEMA=legacy; C849_DIGEST_TYPE=payload-sha256; C849_DIGEST=''
    if grep -Fxq schema=3 "$C849_READY"; then
        [ "$(wc -l < "$C849_READY")" -eq 14 ] \
            && [ "$(cut -d= -f1 "$C849_READY" | sort -u | wc -l)" -eq 14 ] \
            && [ "$(grep -Ec '^(schema|kind|source-sha|image|donor-type|donor|time|packages|scratch|npm|package-bytes|npm-bytes|recovery|manifest-sha256)=' "$C849_READY")" -eq 14 ] \
            && grep -Fxq kind=full "$C849_READY" \
            && grep -Eq '^source-sha=[0-9a-f]{40}$' "$C849_READY" \
            && grep -Eq '^image=sha256:[0-9a-f]{64}$' "$C849_READY" \
            && grep -Eq '^time=[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z$' "$C849_READY" \
            && grep -Eq '^package-bytes=(0|[1-9][0-9]*)$' "$C849_READY" \
            && grep -Eq '^npm-bytes=(0|[1-9][0-9]*)$' "$C849_READY" \
            && grep -Eq '^manifest-sha256=[0-9a-f]{64}$' "$C849_READY" \
            && grep -Fxq "packages=$C849_PACKAGES" "$C849_READY" \
            && grep -Fxq "scratch=$C849_SCRATCH" "$C849_READY" \
            && grep -Fxq "npm=$C849_NPM" "$C849_READY" \
            || write_result false CacheSeedMarkerInvalid 2
        local donor_type donor stamp recovery expected
        donor_type="$(sed -n 's/^donor-type=//p' "$C849_READY")"
        donor="$(sed -n 's/^donor=//p' "$C849_READY")"
        case "$donor_type:$donor" in
            saved-tar:saved|saved-directory:saved) ;;
            live:*) [[ "$donor" =~ ^[0-9a-f]{64}$ ]] || write_result false CacheSeedMarkerInvalid 2 ;;
            *) write_result false CacheSeedMarkerInvalid 2 ;;
        esac
        stamp="$(sed -n 's/^time=//p' "$C849_READY")"
        [ "$(date -u -d "$stamp" +%Y-%m-%dT%H:%M:%SZ 2>/dev/null)" = "$stamp" ] || write_result false CacheSeedMarkerInvalid 2
        image="$(sed -n 's/^image=//p' "$C849_READY")"
        docker image inspect "$image" >/dev/null 2>&1 || write_result false CacheRecoveryImageMissing 2
        recovery="$(sed -n 's/^recovery=//p' "$C849_READY")"
        expected="$(sed -n 's/^manifest-sha256=//p' "$C849_READY")"
        c849_recovery_check "$recovery" "$expected"
        c849_observe_volume "$C849_PACKAGES" nuget-packages 10737418240 >/dev/null
        c849_observe_volume "$C849_SCRATCH" nuget-scratch 268435456 >/dev/null
        c849_observe_volume "$C849_NPM" npm-content 4294967296 >/dev/null
        C849_SCHEMA=3; C849_DIGEST_TYPE=manifest-sha256; C849_DIGEST="$expected"
        return 0
    fi
    if [ "$(c849_payload_select)" = volume ]; then write_result false CacheSeedMarkerInvalid 2; fi
    if grep -Eq '^(schema|kind|cold)=' "$C849_READY"; then
        [ "$(wc -l < "$C849_READY")" -eq 8 ] \
            && [ "$(cut -d= -f1 "$C849_READY" | sort -u | wc -l)" -eq 8 ] \
            && grep -Fxq schema=2 "$C849_READY" \
            && grep -Fxq kind=cold "$C849_READY" \
            && grep -Fxq cold=true "$C849_READY" \
            && grep -Eq '^source-sha=[0-9a-f]{40}$' "$C849_READY" \
            && grep -Fxq "packages=$C849_PACKAGES" "$C849_READY" \
            && grep -Fxq "scratch=$C849_SCRATCH" "$C849_READY" \
            && grep -Fxq "npm=$C849_NPM" "$C849_READY" \
            || write_result false CacheSeedMarkerInvalid 2
        image="$(sed -n 's/^image=//p' "$C849_READY")"
        # This is seed-time provenance, not a retained recovery image. Ordinary
        # redeploys may retire it; cold acceptance checks format across deploy SHAs.
        [[ "$image" =~ ^sha256:[0-9a-f]{64}$ ]] \
            || write_result false CacheSeedMarkerInvalid 2
        [ "$context" = allow-cold ] || write_result false CacheFullSeedRequired 2
        C849_COLD_DOCKER_ROOT="$(docker info -f '{{.DockerRootDir}}')" \
            || write_result false CacheSeedMarkerInvalid 2
        [ -n "$C849_COLD_DOCKER_ROOT" ] && ! sudo -n test -L "$C849_COLD_DOCKER_ROOT" \
            && [ "$(sudo -n realpath -e -- "$C849_COLD_DOCKER_ROOT" 2>/dev/null)" = "$C849_COLD_DOCKER_ROOT" ] \
            || write_result false CacheSeedMarkerInvalid 2
        for item in "$C849_PACKAGES:nuget-packages" "$C849_SCRATCH:nuget-scratch" "$C849_NPM:npm-content"; do
            name="${item%%:*}"; role="${item#*:}"
            c849_cold_volume_facts "$name" "$role" no
            [ "$C849_COLD_PRESENT" = 1 ] || write_result false CacheSeedMarkerInvalid 2
        done
        C849_KIND=cold; C849_SCHEMA=2; C849_DIGEST_TYPE=none; C849_DIGEST=none
        return 0
    fi
    [ "$(wc -l < "$C849_READY")" -eq 8 ] \
        && [ "$(cut -d= -f1 "$C849_READY" | sort -u | wc -l)" -eq 8 ] \
        && [ "$(grep -Ec '^(donor|image|time|payload-sha256|reference-sha256|package-bytes|npm-bytes|recovery)=' "$C849_READY")" -eq 8 ] \
        && grep -Eq '^image=sha256:[0-9a-f]{64}$' "$C849_READY" \
        && grep -Eq '^donor=(saved|[0-9a-f]{64})$' "$C849_READY" \
        && grep -Eq '^time=[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z$' "$C849_READY" \
        && grep -Eq '^reference-sha256=[0-9a-f]{64}$' "$C849_READY" \
        && grep -Eq '^package-bytes=[0-9]+$' "$C849_READY" \
        && grep -Eq '^npm-bytes=[0-9]+$' "$C849_READY" \
        || write_result false CacheSeedMarkerInvalid 2
    local recovery
    recovery="$(sed -n 's/^recovery=//p' "$C849_READY" | head -n 1)"
    [ "${recovery%/*}" = "$SERVER2_ROOT/cache" ] && [[ "${recovery##*/}" =~ ^recovery-[a-z0-9-]+$ ]] \
        && [ ! -L "$recovery" ] && [ "$(realpath -e -- "$recovery" 2>/dev/null)" = "$recovery" ] \
        || write_result false CacheRecoveryInvalid 2
    [ -d "$recovery/packages" ] && [ -d "$recovery/npm" ] \
        || write_result false CacheRecoveryMissing 2
    local expected actual image
    expected="$(sed -n 's/^payload-sha256=//p' "$C849_READY" | head -n 1)"
    [[ "$expected" =~ ^[0-9a-f]{64}$ ]] || write_result false CacheSeedMarkerInvalid 2
    image="$(c849_image)" || {
        if [ "$?" = 11 ]; then write_result false CacheDonorLookupFailed 2; fi
        write_result false CacheHelperImageMissing 2
    }
    actual="$(docker run --rm --network none --user 1654:1654 --entrypoint sha256sum \
        --mount "type=volume,source=$C849_PACKAGES,target=/home/app/.nuget/packages,volume-nocopy" \
        "$image" /home/app/.nuget/packages/microsoft.netcore.app.host.linux-x64/9.0.20/runtimes/linux-x64/native/apphost \
        2>/dev/null | cut -d' ' -f1)"
    [ "$actual" = "$expected" ] || write_result false CacheSeedPayloadChanged 2
    C849_DIGEST="$expected"
}

# Read-only observation for preview. Do not call c849_prepare here: it can create
# volumes and its uid probe writes to each mount.
c849_observe_volume() {
    local name="$1" role="$2" budget="$3" driver options owner schema actual_role mountpoint docker_root resolved bytes mode
    case "$name:$role" in
        "$C849_PACKAGES:nuget-packages"|"$C849_SCRATCH:nuget-scratch"|"$C849_NPM:npm-content") ;;
        *) write_result false CacheTargetInvalid 2 ;;
    esac
    docker volume inspect "$name" >/dev/null 2>&1 || write_result false CacheVolumeMissing 2
    driver="$(docker volume inspect -f '{{.Driver}}' "$name")"
    options="$(docker volume inspect -f '{{json .Options}}' "$name")"
    owner="$(docker volume inspect -f '{{index .Labels "io.antiphon.owner"}}' "$name")"
    schema="$(docker volume inspect -f '{{index .Labels "io.antiphon.cache-schema"}}' "$name")"
    actual_role="$(docker volume inspect -f '{{index .Labels "io.antiphon.cache-role"}}' "$name")"
    if [ "$driver" != local ] || [[ "$options" != null && "$options" != '{}' ]] \
        || [ "$owner" != server2-runner ] || [ "$schema" != 1 ] || [ "$actual_role" != "$role" ]; then
        write_result false CacheVolumeForeign 2
    fi
    docker_root="$(docker info -f '{{.DockerRootDir}}')"
    mountpoint="$(docker volume inspect -f '{{.Mountpoint}}' "$name")"
    [ -n "$docker_root" ] && [ -n "$mountpoint" ] || write_result false CacheTargetInvalid 2
    resolved="$(sudo -n realpath -e -- "$mountpoint" 2>/dev/null)" || write_result false CacheTargetInvalid 2
    [ "$mountpoint" = "$docker_root/volumes/$name/_data" ] && [ "$resolved" = "$mountpoint" ] \
        || write_result false CacheTargetInvalid 2
    local symlink_status=0
    sudo -n test -L "$mountpoint" || symlink_status=$?
    [ "$symlink_status" = 1 ] || write_result false CacheTargetInvalid 2
    mode="$(sudo -n stat -c '%u:%g:%a' -- "$resolved")" || write_result false CacheRootInvalid 2
    [ "$mode" = 1654:1654:700 ] || write_result false CacheRootOwnershipInvalid 2
    bytes="$(sudo -n du -s -B1 -- "$resolved" | cut -f1)" || write_result false CacheSizeUnavailable 2
    [[ "$bytes" =~ ^[0-9]+$ ]] || write_result false CacheSizeInvalid 2
    if [ "$CASE" = runner-cache-fixture ]; then
        case "$role" in
            nuget-packages) budget="${C849_FIXTURE_PACKAGES_BUDGET:-$budget}" ;;
            nuget-scratch) budget="${C849_FIXTURE_SCRATCH_BUDGET:-$budget}" ;;
            npm-content) budget="${C849_FIXTURE_NPM_BUDGET:-$budget}" ;;
        esac
        [[ "$budget" =~ ^[0-9]+$ ]] && [ "$budget" -gt 0 ] \
            || write_result false CacheBudgetInvalid 2
    fi
    printf '%s %s %s %s %s %s\n' "$name" "$role" "$resolved" "$mode" "$bytes" "$budget"
}

c849_budget_state() {
    local bytes="$1" budget="$2"
    [[ "$bytes" =~ ^[0-9]+$ && "$budget" =~ ^[0-9]+$ ]] && [ "$budget" -gt 0 ] \
        || { printf 'CacheBudgetInvalid\n'; return 2; }
    if [ "$bytes" -ge "$budget" ]; then printf 'OVER\n'
    elif [ $((bytes * 5)) -ge $((budget * 4)) ]; then printf 'WARN\n'
    else printf 'OK\n'; fi
}

c849_headroom_state() {
    local free="$1"
    [[ "$free" =~ ^[0-9]+$ ]] || { printf 'CacheDiskUnavailable\n'; return 2; }
    if [ "$free" -lt 21474836480 ]; then printf 'LOW\n'; else printf 'OK\n'; fi
}

c849_preview() {
    require_lane host
    if declare -F c849_payload_note >/dev/null 2>&1; then
        c849_payload_note preview || return $?
    fi
    c849_lock
    # A cold marker has no recovery payload. Apply the same full-seed gate as prune.
    if [ -f "$C849_READY" ] && grep -Fxq kind=cold "$C849_READY"; then
        c849_require_ready
    fi
    local roots="$CASE_DIR/volumes.txt" recovery recovery_bytes free_bytes available_kb sha now runner status_code status_file project container active broker occupancy
    : > "$roots"
    c849_observe_volume "$C849_PACKAGES" nuget-packages 10737418240 >> "$roots"
    c849_observe_volume "$C849_SCRATCH" nuget-scratch 268435456 >> "$roots"
    c849_observe_volume "$C849_NPM" npm-content 4294967296 >> "$roots"
    recovery_bytes=0
    if [ -s "$C849_READY" ]; then
        recovery="$(sed -n 's/^recovery=//p' "$C849_READY" | head -n 1)"
        [ "${recovery%/*}" = "$(c849_payload_root)" ] && [[ "${recovery##*/}" =~ ^recovery-[a-z0-9-]+$ ]] \
            || write_result false CacheRecoveryInvalid 2
        c849_payload_fs reader '[ -d "$1" ] && [ ! -L "$1" ] && [ "$(realpath -e -- "$1")" = "$1" ]' bash "$recovery" \
            || write_result false CacheRecoveryMissing 2
        # Check du itself before parsing its output: a partial size is not an observation.
        if [ "$(c849_payload_select)" = volume ]; then
            recovery_bytes="$(c849_payload_fs reader 'du -s -B1 -- "$1"' bash "$recovery")" \
                || write_result false CacheRecoverySizeUnavailable 2
        else
            recovery_bytes="$(sudo -n du -s -B1 -- "$recovery")" \
                || write_result false CacheRecoverySizeUnavailable 2
        fi
        recovery_bytes="${recovery_bytes%%$'\t'*}"
        [[ "$recovery_bytes" =~ ^[0-9]+$ ]] || write_result false CacheRecoverySizeUnavailable 2
    fi
    available_kb="$(df -Pk "$(docker info -f '{{.DockerRootDir}}')" | awk 'NR==2 {print $4}')"
    [[ "$available_kb" =~ ^[0-9]+$ ]] || write_result false CacheDiskUnavailable 2
    free_bytes=$((available_kb * 1024))
    sha="$(sha256sum "$roots" | cut -d' ' -f1)"
    now="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
    printf 'schema=1\nrun=%s\nsource-sha=%s\nvolume-sha256=%s\nrecovery-bytes=%s\nfree-bytes=%s\ncreated-at=%s\n' \
        "$RUN" "$SHA" "$sha" "$recovery_bytes" "$free_bytes" "$now" > "$CASE_DIR/preview.txt"
    : > "$CASE_DIR/budgets.txt"
    while read -r name role path mode bytes budget; do
        printf 'role=%s bytes=%s budget=%s state=%s\n' "$role" "$bytes" "$budget" \
            "$(c849_budget_state "$bytes" "$budget")" >> "$CASE_DIR/budgets.txt"
    done < "$roots"
    printf 'headroom=%s\n' "$(c849_headroom_state "$free_bytes")" >> "$CASE_DIR/preview.txt"
    : > "$CASE_DIR/consumers.txt"
    if [ "$CASE" = runner-cache-fixture ]; then
        [ -s "$SERVER2_ROOT/fixture-consumers.txt" ] \
            || write_result false CacheConsumerUnknown 2
        cp "$SERVER2_ROOT/fixture-consumers.txt" "$CASE_DIR/consumers.txt"
    else
    for runner in server2 server2-temp; do
        status_file="$CASE_DIR/.status-$runner"
        status_code="$(curl -sS --max-time 15 -o "$status_file" -w '%{http_code}' \
            "${C604_SERVER_ORIGIN:?}/api/session-runners/$runner/status" 2>/dev/null || true)"
        if [ "$status_code" = 200 ]; then
            jq -r --arg r "$runner" '["runner="+$r,"sessions="+(.sessions|tostring),"runnerSessions="+(.runnerSessions|tostring),"queuedTasks="+(.queuedTasks|tostring),"draining="+(.draining|tostring),"accepting="+(.acceptingNewWork|tostring)]|join(" ")' \
                "$status_file" >> "$CASE_DIR/consumers.txt" || printf 'runner=%s status=unknown\n' "$runner" >> "$CASE_DIR/consumers.txt"
        else
            printf 'runner=%s status=unknown\n' "$runner" >> "$CASE_DIR/consumers.txt"
        fi
        rm -f -- "$status_file"
        project="$HOST_PROJECT"; [ "$runner" = server2-temp ] && project="$TEMP_PROJECT"
        container="$(docker ps -q --filter "label=com.docker.compose.project=$project" --filter 'label=com.docker.compose.service=session-runner')"
        active=unknown
        if [ -n "$container" ]; then
            active="$(docker exec "$container" /bin/sh -c \
                "ps -eo uid,args | awk '\$1==1654 && \$0 !~ /Antiphon.SessionRunner/ {n++} END {print n+0}'" 2>/dev/null || true)"
        fi
        printf 'runner=%s cache-processes=%s\n' "$runner" "$active" >> "$CASE_DIR/consumers.txt"
    done
    broker="$(compose_host --profile broker ps -q build-slots 2>/dev/null || true)"
    occupancy=unknown
    if [ -n "$broker" ]; then
        occupancy="$(docker exec "$broker" curl -fsS --max-time 10 http://127.0.0.1:8080/build-slots \
            2>/dev/null | jq -r '.occupied // "unknown"' 2>/dev/null || true)"
    fi
    printf 'build-slots-occupied=%s\n' "$occupancy" >> "$CASE_DIR/consumers.txt"
    fi
    local durable="$SERVER2_ROOT/cache/previews/$RUN"
    [ ! -e "$durable" ] || write_result false CachePreviewAlreadyExists 2
    sudo -n install -d -o mc -g mc -m 0700 "$SERVER2_ROOT/cache/previews" "$durable"
    install -m 0600 "$CASE_DIR/volumes.txt" "$durable/volumes.txt"
    install -m 0600 "$CASE_DIR/consumers.txt" "$durable/consumers.txt"
    install -m 0600 "$CASE_DIR/preview.txt" "$durable/preview.txt"
    write_result true '' 0
}

# Review budgets (docs/docker-stack.md): 10 GiB packages, 256 MiB scratch, 4 GiB npm
# content (was 2 GiB; the shared npm cache passed it at 2,359,095,296 bytes on 2026-12-15).
c849_budget_gate() {
    local free_kb name role path mode bytes budget
    : > "$CASE_DIR/cache-budget.txt"
    c849_observe_volume "$C849_PACKAGES" nuget-packages 10737418240 >> "$CASE_DIR/cache-budget.txt"
    c849_observe_volume "$C849_SCRATCH" nuget-scratch 268435456 >> "$CASE_DIR/cache-budget.txt"
    c849_observe_volume "$C849_NPM" npm-content 4294967296 >> "$CASE_DIR/cache-budget.txt"
    while read -r name role path mode bytes budget; do
        if [ "$bytes" -gt "$budget" ]; then write_result false CacheBudgetExceeded 2; fi
        if [ $((bytes * 5)) -ge $((budget * 4)) ]; then
            printf 'WARN CacheBudget80 role=%s bytes=%s budget=%s\n' "$role" "$bytes" "$budget" \
                >> "$CASE_DIR/cache-warnings.txt"
        fi
    done < "$CASE_DIR/cache-budget.txt"
    free_kb="$(df -Pk "$(docker info -f '{{.DockerRootDir}}')" | awk 'NR==2 {print $4}')"
    [[ "$free_kb" =~ ^[0-9]+$ ]] || write_result false CacheDiskUnavailable 2
    [ "$free_kb" -ge 20971520 ] || write_result false CacheDiskLow 2
    printf 'free-bytes=%s\n' "$((free_kb * 1024))" >> "$CASE_DIR/cache-budget.txt"
}

c849_prune_idle() {
    local runner project container body broker mounted expected other active attached temp_ids
    if [ "$CASE" = runner-cache-fixture ]; then
        grep -Fxq 'runners=idle processes=0 leases=0' "$SERVER2_ROOT/fixture-consumers.txt" \
            || write_result false CacheConsumersBusy 2
        for mounted in "$C849_PACKAGES" "$C849_SCRATCH" "$C849_NPM"; do
            attached="$(docker ps -q --filter "volume=$mounted")" \
                || write_result false CacheConsumerUnknown 2
            [ -z "$attached" ] \
                || write_result false CacheConsumersBusy 2
        done
        return 0
    fi
    for runner in server2 server2-temp; do
        body="$(c849_status_body "$runner")" \
            || write_result false CacheStatusUnavailable 2
        project="$HOST_PROJECT"; [ "$runner" = server2-temp ] && project="$TEMP_PROJECT"
        container="$(docker ps -q --filter "label=com.docker.compose.project=$project" \
            --filter 'label=com.docker.compose.service=session-runner')" \
            || write_result false CacheConsumerUnknown 2
        if [ -z "$container" ]; then
            [ "$runner" = server2-temp ] || write_result false CacheConsumerUnknown 2
            temp_ids="$(docker ps -aq --filter "label=com.docker.compose.project=$TEMP_PROJECT")" \
                || write_result false CacheConsumerUnknown 2
            printf '%s' "$body" | jq -e '
                .retiredAt != null and .sessions == 0 and .queuedTasks == 0 and
                (.runnerSessions == null or .runnerSessions == 0) and
                .draining == true and .acceptingNewWork == false and
                .dispatchEligible == false and .available == false and
                .redirectTo == "server2" and .retireWhenIdle == true' >/dev/null \
                && [ -z "$temp_ids" ] \
                || write_result false CacheConsumersBusy 2
            continue
        fi
        printf '%s' "$body" | jq -e '
            .sessions != null and .runnerSessions != null and .queuedTasks != null and
            .sessions == 0 and .runnerSessions == 0 and .queuedTasks == 0 and
            .draining == true and .acceptingNewWork == false' >/dev/null \
            || write_result false CacheConsumersBusy 2
        active="$(docker exec "$container" /bin/sh -c \
            "ps -eo uid,args | awk '\$1==1654 && \$0 !~ /Antiphon.SessionRunner/ {n++} END {print n+0}'")" \
            || write_result false CacheConsumerUnknown 2
        [ "$active" = 0 ] || write_result false CacheConsumersBusy 2
    done
    # A third container attached to any cache is a consumer even if the two named
    # runners report zero. Compare IDs, not container names supplied by a task.
    for mounted in "$C849_PACKAGES" "$C849_SCRATCH" "$C849_NPM"; do
        attached="$(docker ps -q --filter "volume=$mounted")" \
            || write_result false CacheConsumerUnknown 2
        while read -r other; do
            [ -n "$other" ] || continue
            expected="$(docker inspect -f '{{index .Config.Labels "com.docker.compose.project"}}:{{index .Config.Labels "com.docker.compose.service"}}' "$other")"
            case "$expected" in "$HOST_PROJECT:session-runner"|"$TEMP_PROJECT:session-runner") ;; *) write_result false CacheConsumersBusy 2 ;; esac
        done <<< "$attached"
    done
    broker="$(compose_host --profile broker ps -q build-slots 2>/dev/null || true)"
    [ -n "$broker" ] || write_result false CacheBuildSlotsUnavailable 2
    docker exec "$broker" curl -fsS --max-time 10 http://127.0.0.1:8080/build-slots \
        | jq -e '(.occupied | type) == "number" and .occupied == 0 and (.leases | type) == "array" and (.leases | length) == 0' >/dev/null \
        || write_result false CacheBuildSlotsBusy 2
}

c849_reset() {
    require_lane host
    c849_lock
    if [ -e "$C849_READY" ] || [ -L "$C849_READY" ]; then
        if [ -L "$C849_READY" ] || { [ -f "$C849_READY" ] && grep -Eq '^(schema|kind|cold)=' "$C849_READY"; }; then
            c849_require_ready
        fi
        write_result false CacheSeedAlreadyReady 2
    fi
    # A reset is only for an interrupted, unmarked seed. The common idle check
    # proves both runners drained and the build broker empty under this lock.
    c849_prune_idle
    local image name role attached
    image="$(c849_image)" || {
        if [ "$?" = 11 ]; then write_result false CacheDonorLookupFailed 2; fi
        write_result false CacheHelperImageMissing 2
    }
    for name in "$C849_PACKAGES" "$C849_SCRATCH" "$C849_NPM"; do
        case "$name" in
            "$C849_PACKAGES") role=nuget-packages ;;
            "$C849_SCRATCH") role=nuget-scratch ;;
            "$C849_NPM") role=npm-content ;;
        esac
        c849_volume "$name" "$role" no "$image" || write_result false CacheVolumeInvalid 2
        # Include stopped containers; Docker refuses volume removal for them too.
        attached="$(docker ps -aq --filter "volume=$name")" \
            || write_result false CacheResetUseUnknown 2
        [ -z "$attached" ] \
            || write_result false CacheResetInUse 2
    done
    for name in "$C849_PACKAGES" "$C849_SCRATCH" "$C849_NPM"; do
        attached="$(docker ps -aq --filter "volume=$name")" \
            || write_result false CacheResetUseUnknown 2
        [ -z "$attached" ] \
            || write_result false CacheResetInUse 2
        docker run --rm --network none --user 0:0 --entrypoint /bin/sh \
            --mount "type=volume,source=$name,target=/cache,volume-nocopy" "$image" \
            -c 'set -eu; test ! -L /cache; test "$(stat -c %u:%g:%a /cache)" = 1654:1654:700; find /cache -mindepth 1 -maxdepth 1 -exec rm -rf -- {} +' >/dev/null \
            || write_result false CacheResetFailed 2
        c849_empty_volume "$name" "$image" || write_result false CacheResetFailed 2
    done
    printf 'reset=true volumes=3 marker=absent\n' > "$CASE_DIR/reset.txt"
    write_result true '' 0
}

c849_prune_validate_tree() {
    local path="$1" canonical="$2" resolved unsafe mounts
    [ -n "$path" ] && [ "$path" = "$canonical" ] && sudo -n test -d "$path" \
        || write_result false CacheTargetInvalid 2
    local symlink_status=0
    sudo -n test -L "$path" || symlink_status=$?
    [ "$symlink_status" = 1 ] || write_result false CacheTargetInvalid 2
    resolved="$(sudo -n realpath -e -- "$path")" || write_result false CacheTargetInvalid 2
    [ "$resolved" = "$canonical" ] || write_result false CacheTargetInvalid 2
    unsafe="$(sudo -n find "$path" -xdev -mindepth 1 \( -type l -o -type b -o -type c -o -type p -o -type s -o -type f -links +1 \) -print -quit)" \
        || write_result false CacheTargetInvalid 2
    [ -z "$unsafe" ] || write_result false CacheTargetInvalid 2
    mounts="$(findmnt -rn -o TARGET)" || write_result false CacheTargetInvalid 2
    if printf '%s\n' "$mounts" | awk -v p="$path/" 'index($0,p)==1 {found=1} END {exit !found}'; then
        write_result false CacheTargetInvalid 2
    fi
}

c849_prune() {
    require_lane host
    if declare -F c849_payload_note >/dev/null 2>&1; then
        c849_payload_note prune || return $?
    fi
    [[ "${C590_PREVIEW_RUN:-}" =~ ^c849[0-9a-f]{16}0$ ]] || write_result false CachePreviewInvalid 2
    c849_lock
    c849_require_ready
    local receipt="$SERVER2_ROOT/cache/previews/$C590_PREVIEW_RUN" age created previous_sha actual_sha
    [ -d "$receipt" ] && [ ! -L "$receipt" ] \
        && [ -f "$receipt/preview.txt" ] && [ -f "$receipt/volumes.txt" ] \
        || write_result false CachePreviewMissing 2
    grep -Fxq "run=$C590_PREVIEW_RUN" "$receipt/preview.txt" \
        && grep -Fxq "source-sha=$SHA" "$receipt/preview.txt" \
        || write_result false CachePreviewStale 2
    created="$(sed -n 's/^created-at=//p' "$receipt/preview.txt" | head -n 1)"
    age=$(( $(date -u +%s) - $(date -u -d "$created" +%s 2>/dev/null || echo 0) ))
    [ "$age" -ge 0 ] && [ "$age" -le 3600 ] || write_result false CachePreviewStale 2
    previous_sha="$(sed -n 's/^volume-sha256=//p' "$receipt/preview.txt" | head -n 1)"
    actual_sha="$(sha256sum "$receipt/volumes.txt" | cut -d' ' -f1)"
    [ "$actual_sha" = "$previous_sha" ] || write_result false CachePreviewStale 2
    : > "$CASE_DIR/volumes-now.txt"
    c849_observe_volume "$C849_PACKAGES" nuget-packages 10737418240 >> "$CASE_DIR/volumes-now.txt"
    c849_observe_volume "$C849_SCRATCH" nuget-scratch 268435456 >> "$CASE_DIR/volumes-now.txt"
    c849_observe_volume "$C849_NPM" npm-content 4294967296 >> "$CASE_DIR/volumes-now.txt"
    cmp -s "$receipt/volumes.txt" "$CASE_DIR/volumes-now.txt" \
        || write_result false CachePreviewStale 2
    c849_prune_idle
    c849_require_ready
    local name role path mode bytes budget selected=0 image recovery main_container temp_container expected_hash actual_hash donor_image required_bytes
    image="$(c849_image)" || {
        if [ "$?" = 11 ]; then write_result false CacheDonorLookupFailed 2; fi
        write_result false CacheHelperImageMissing 2
    }
    recovery="$(sed -n 's/^recovery=//p' "$C849_READY" | head -n 1)"
    if [ "$C849_SCHEMA" = 3 ]; then
        c849_recovery_check "$recovery" "$C849_DIGEST"
    else
    [ -d "$recovery/packages" ] && [ ! -L "$recovery" ] \
        && [ -s "$recovery/packages/microsoft.netcore.app.host.linux-x64/9.0.20/.nupkg.metadata" ] \
        || write_result false CacheRecoveryMissing 2
    expected_hash="$(sed -n 's/^payload-sha256=//p' "$C849_READY" | head -n 1)"
    actual_hash="$(sha256sum "$recovery/packages/microsoft.netcore.app.host.linux-x64/9.0.20/runtimes/linux-x64/native/apphost" 2>/dev/null | cut -d' ' -f1)"
    [ "$actual_hash" = "$expected_hash" ] || write_result false CacheRecoveryChanged 2
    fi
    donor_image="$(sed -n 's/^image=//p' "$C849_READY" | head -n 1)"
    [[ "$donor_image" =~ ^sha256:[0-9a-f]{64}$ ]] \
        && docker image inspect "$donor_image" >/dev/null 2>&1 \
        || write_result false CacheRecoveryImageMissing 2
    # Complete the authority and target preflight before the first destructive
    # operation. A later invalid root must not leave an earlier root half-cleared.
    while read -r name role path mode bytes budget; do
        c849_prune_validate_tree "$path" "$path"
        case "$role" in nuget-packages|nuget-scratch|npm-content) ;; *) write_result false CacheTargetInvalid 2 ;; esac
        required_bytes=0
        if [ "$role" = nuget-packages ] && [ "$C849_SCHEMA" = legacy ]; then
            required_bytes="$(du -s -B1 "$recovery/packages/microsoft.netcore.app.host.linux-x64/9.0.20" "$recovery/packages/microsoft.netcore.app.ref/9.0.20" | awk '{s+=$1} END {print s+0}')" \
                || write_result false CacheRecoveryMissing 2
        fi
        [ "$required_bytes" -le "$budget" ] || write_result false CacheBudgetExceeded 2
        if [ $((bytes * 5)) -ge $((budget * 4)) ]; then selected=$((selected + 1)); fi
    done < "$CASE_DIR/volumes-now.txt"
    [ "$selected" -gt 0 ] || write_result false CacheNoPruneCandidate 2
    while read -r name role path mode bytes budget; do
        if [ $((bytes * 5)) -lt $((budget * 4)) ]; then continue; fi
        case "$role" in
            nuget-packages)
                docker run --rm --network none --user 1654:1654 --entrypoint /bin/sh \
                    --mount "type=volume,source=$name,target=/cache,volume-nocopy" "$image" -c '
                    set -eu
                    find /cache -mindepth 2 -maxdepth 2 -type d -exec sh -c '\''for v do rm -f -- "$v/.nupkg.metadata"; rm -rf -- "$v"; done'\'' sh {} +
                    find /cache -mindepth 1 -maxdepth 1 -type d -empty -delete
                    ' >/dev/null || write_result false CachePruneFailed 2
                if [ "$C849_SCHEMA" = legacy ]; then
                docker run --rm --network none --user 0:0 --entrypoint /bin/sh \
                    --mount "type=bind,source=$recovery/packages,target=/seed,readonly" \
                    --mount "type=volume,source=$name,target=/cache,volume-nocopy" "$image" -c '
                    set -eu
                    for p in microsoft.netcore.app.host.linux-x64 microsoft.netcore.app.ref; do
                        mkdir -p "/cache/$p"
                        cp -a "/seed/$p/9.0.20" "/cache/$p/"
                        chown -R 1654:1654 "/cache/$p/9.0.20"
                    done' >/dev/null || write_result false CacheRefillFailed 2
                fi
                ;;
            nuget-scratch|npm-content)
                docker run --rm --network none --user 1654:1654 --entrypoint /bin/sh \
                    --mount "type=volume,source=$name,target=/cache,volume-nocopy" "$image" \
                    -c 'set -eu; find /cache -mindepth 1 -maxdepth 1 -exec rm -rf -- {} +' >/dev/null \
                    || write_result false CachePruneFailed 2 ;;
            *) write_result false CacheTargetInvalid 2 ;;
        esac
    done < "$CASE_DIR/volumes-now.txt"
    if [ "$CASE" = runner-cache-fixture ]; then
        c849_fixture_refill "$image"
        c849_budget_gate
        printf 'pruned=%s receipt=%s refill=passed smokes=1 admission=held\n' \
            "$selected" "$C590_PREVIEW_RUN" > "$CASE_DIR/prune.txt"
        write_result true '' 0
    fi
    main_container="$(docker ps -q --filter "label=com.docker.compose.project=$HOST_PROJECT" --filter 'label=com.docker.compose.service=session-runner')"
    temp_container="$(docker ps -q --filter "label=com.docker.compose.project=$TEMP_PROJECT" --filter 'label=com.docker.compose.service=session-runner')"
    [ -n "$main_container" ] || write_result false CacheConsumerUnknown 2
    [ "$(docker exec -u 1654:1654 "$main_container" git -C /work/repos/antiphon rev-parse HEAD)" = "$SHA" ] \
        || write_result false CacheSourceMismatch 2
    local refill_cli refill_code=0
    c849_cli || write_result false CacheRefillFailed 2
    refill_cli="$(c849_cli_enter "$main_container")" || write_result false CacheRefillFailed 2
    docker exec -u 1654:1654 -e HOME=/home/app -e "C849_CLI=$refill_cli" -i "$main_container" /bin/sh -s > "$CASE_DIR/refill-summary.txt" <<'C849_REFILL' \
        || refill_code=$?
set -eu
root="$(mktemp -d /tmp/c849-refill-XXXXXXXX)"
trap 'rm -rf "$root"' EXIT
git -C /work/repos/antiphon archive HEAD | tar -x -C "$root"
cat > "$root/driver.sh" <<'DRIVER'
#!/bin/sh
set -eu
cd "$1"
dotnet restore Antiphon.sln -maxcpucount:1 -nodeReuse:false -p:NuGetAudit=false >/dev/null
cd client
npm ci --ignore-scripts --no-audit --no-fund >/dev/null
DRIVER
dotnet exec "$C849_CLI" build-slot --label c849-refill -- /bin/sh "$root/driver.sh" "$root" >/dev/null
printf 'C849_REFILL restore=0 npm=0\n'
C849_REFILL
    c849_cli_leave "$main_container" "$refill_cli"
    [ "$refill_code" = 0 ] || write_result false CacheRefillFailed 2
    grep -Fxq 'C849_REFILL restore=0 npm=0' "$CASE_DIR/refill-summary.txt" \
        || write_result false CacheRefillReceiptMissing 2
    c849_smoke "$main_container" server2
    if [ -n "$temp_container" ]; then c849_smoke "$temp_container" server2-temp; fi
    c849_budget_gate
    printf 'pruned=%s receipt=%s refill=passed smokes=%s admission=held\n' \
        "$selected" "$C590_PREVIEW_RUN" "$([ -n "$temp_container" ] && printf 2 || printf 1)" > "$CASE_DIR/prune.txt"
    write_result true '' 0
}

# The Fixture case uses only run-scoped Docker resources. A failed group is a
# refusal; it never falls through to a passing summary or touches the live names.
c849_fixture_model() {
    local model="$1" key name target env expected item
    for item in \
        'runner-nuget-packages:antiphon-runner-cache-nuget-packages:/home/app/.nuget/packages:NUGET_PACKAGES:/home/app/.nuget/packages' \
        'runner-nuget-scratch:antiphon-runner-cache-nuget-scratch:/var/cache/antiphon/nuget-scratch:NUGET_SCRATCH:/var/cache/antiphon/nuget-scratch' \
        'runner-npm-content:antiphon-runner-cache-npm-content:/home/app/.npm/_cacache:NPM_CONFIG_CACHE:/home/app/.npm'; do
        IFS=: read -r key name target env expected <<< "$item"
        jq -e --arg k "$key" '.volumes[$k].external == true' "$model" >/dev/null \
            || { printf 'ExternalRequired\n'; return 2; }
        jq -e --arg k "$key" --arg n "$name" '.volumes[$k].name == $n' "$model" >/dev/null \
            || { printf 'CacheIdentityMismatch\n'; return 2; }
        jq -e --arg k "$key" --arg t "$target" \
            '[.services["session-runner"].volumes[] | select(.source == $k and .target == $t and .type == "volume" and .volume.nocopy == true)] | length == 1' \
            "$model" >/dev/null || { printf 'CacheMountTooBroad\n'; return 2; }
        jq -e --arg k "$env" --arg v "$expected" \
            '.services["session-runner"].environment[$k] == $v' "$model" >/dev/null \
            || { printf 'ScratchPathMismatch\n'; return 2; }
    done
    jq -e '.services["session-runner"].environment.TMPDIR == "/tmp"' "$model" >/dev/null \
        || { printf 'PrivateVolumeCollision\n'; return 2; }
    for item in 'runner-tmp:/tmp' 'work:/work' 'runner-state:/state' 'dind-data:/var/lib/docker'; do
        IFS=: read -r key target <<< "$item"
        jq -e --arg k "$key" --arg t "$target" \
            '[.services["session-runner"].volumes[] | select(.source == $k and .target == $t and .type == "volume")] | length == 1' \
            "$model" >/dev/null || { printf 'PrivateVolumeCollision\n'; return 2; }
        jq -e --arg k "$key" '.volumes[$k].external != true' "$model" >/dev/null \
            || { printf 'PrivateVolumeCollision\n'; return 2; }
    done
}

c849_fixture_control_output() {
    local control_code=0
    ( C849_FIXTURE_CONTROL=1; write_result() { printf '%s\n' "$2"; exit "$3"; }; "$@" ) 2>&1 || control_code=$?
    [ "$control_code" != 0 ]
}

# Preserve inner verdicts without exporting arbitrary command output or payloads.
# The atomic case publisher retains its directory/identity/link protections.
c849_fixture_inner() {
    local inner_phase="$1"
    shift
    case "$inner_phase" in seed|seed-rerun|prune-preview|prune-apply|inventory) ;; *) return 2 ;; esac
    (
        inner_recorded=0
        trap 'inner_exit=$?; c849_seed_cleanup; if [ "$inner_recorded" = 0 ]; then c849_fixture_write "$CASE_DIR/fixture-$inner_phase.txt" replace printf "diagnosis=UnhandledExit\nexit=%s\n" "$inner_exit" || exit 2; fi' EXIT
        write_result() {
            local inner_diagnosis="${2%% *}"
            if [ "$1" = true ] && [ "$3" = 0 ]; then inner_diagnosis=OK; fi
            [[ "$inner_diagnosis" =~ ^[A-Za-z][A-Za-z0-9]{0,95}$ ]] || inner_diagnosis=InnerFailure
            c849_fixture_write "$CASE_DIR/fixture-$inner_phase.txt" replace printf 'diagnosis=%s\nexit=%s\n' "$inner_diagnosis" "$3" || exit 2
            inner_recorded=1
            printf '%s\n' "$inner_diagnosis"
            exit "$3"
        }
        "$@"
    )
}

c849_fixture_control() {
    local id="$1" diagnosis="$2" actual code=0
    actual="$CASE_DIR/.control-$id"
    shift 2
    c849_fixture_write "$actual" replace c849_fixture_control_output "$@" || return 2
    code=2
    [ "$code" -ne 0 ] && grep -Fxq "$diagnosis" "$actual" \
        || write_result false "ControlNotSensitive $id" 2
    local ordinal
    ordinal="$(grep -c "^$id\." "$CASE_DIR/fixture-control-variants.txt" || true)"
    printf '%s.%02d expected-red observed=%s\n' "$id" "$((ordinal + 1))" "$diagnosis" >> "$CASE_DIR/fixture-control-variants.txt"
    if ! grep -q "^CONTROL $id " "$CASE_DIR/fixture-controls.txt"; then
        printf 'CONTROL %s expected-red observed=%s\n' "$id" "$diagnosis" >> "$CASE_DIR/fixture-controls.txt"
    fi
}

c849_fixture_model_fault() {
    local model="$1" filter="$2" altered="$SERVER2_ROOT/model-fault.json"
    jq "$filter" "$model" > "$altered" || return 1
    c849_fixture_model "$altered"
}

c849_fixture_compose() {
    local dir="$SERVER2_ROOT/compose" env="$SERVER2_ROOT/compose/fixture.env" project file model
    mkdir -p "$dir"
    mkdir -p "$dir/github-token"
    for file in token gitconfig codex-home deploy-key phone-home grok-home; do
        : > "$dir/$file"
    done
    cat > "$env" <<EOF
SOURCE_SHA12=${SHA:0:12}
BUILD_SLOTS_SHA12=${SHA:0:12}
PHONE_HOME_SERVER_ORIGIN=http://127.0.0.1:9
CLAUDE_OAUTH_TOKEN_FILE=$dir/token
RUNNER_GIT_IDENTITY_FILE=$dir/gitconfig
RUNNER_CODEX_HOME_DIR=$dir/codex-home
RUNNER_GITHUB_TOKEN_DIR=$dir/github-token
ANTIPHON_DEPLOY_KEY_FILE=$dir/deploy-key
PHONE_HOME_SECRET_FILE=$dir/phone-home
RUNNER_GROK_STORE_DIR=$dir/grok-home
EOF
    docker compose --env-file "$env" -p "c849${RUN}main" -f "$CHECKOUT/docker-compose.server2-runner.yml" config --format json > "$dir/main.json" \
        || write_result false FixtureComposeRenderFailed 2
    docker compose --env-file "$env" -p "c849${RUN}temp" -f "$CHECKOUT/docker-compose.server2-runner.yml" \
        -f "$CHECKOUT/docker-compose.server2-runner.temp.yml" config --format json > "$dir/temp.json" \
        || write_result false FixtureComposeRenderFailed 2
    for model in "$dir/main.json" "$dir/temp.json"; do
        c849_fixture_model "$model" || write_result false FixtureComposeInvalid 2
    done
    c849_fixture_control PC-01 ExternalRequired c849_fixture_model_fault "$dir/main.json" '.volumes["runner-nuget-packages"].external = false'
    c849_fixture_control PC-02 CacheIdentityMismatch c849_fixture_model_fault "$dir/temp.json" '.volumes["runner-nuget-packages"].name = "foreign"'
    c849_fixture_control PC-03 ScratchPathMismatch c849_fixture_model_fault "$dir/main.json" 'del(.services["session-runner"].environment.NUGET_SCRATCH)'
    c849_fixture_control PC-04 PrivateVolumeCollision c849_fixture_model_fault "$dir/temp.json" '.volumes["runner-tmp"].external = true'
    c849_fixture_control PC-05 CacheMountTooBroad c849_fixture_model_fault "$dir/main.json" '(.services["session-runner"].volumes[] | select(.source == "runner-nuget-packages")).target = "/home/app/.nuget"'
    printf 'PASS F-1\n' >> "$CASE_DIR/fixture-groups.txt"
}

# Exact current-run cache names plus the two workspace volumes. A forged ledger
# entry that is only a prefix, another run, or a production cache is not a member.

# Named acquisitions use Docker's cidfile, written at creation even for a running
# foreground --rm consumer. C1208_Unacquired_roster_is_untouched guards absence
# of this record; C1208_Recorded_container_id_does_not_delete_replacement guards ID use.
# Metadata publication through c849_fixture_write holds the admitted directory and only writes a
# private exclusive temporary file. Existing records are read, never opened for writing.
c849_fixture_case_bind() {
    [ -d "$CASE_DIR" ] && [ ! -L "$CASE_DIR" ] \
        && [ "$(realpath -e -- "$CASE_DIR")" = "$CASE_DIR" ] \
        && [ "$(stat -c %u -- "$CASE_DIR")" = "$(id -u)" ] || {
        printf 'FixtureMetadataWriteRefused: case directory %s\n' "$CASE_DIR" >&2; return 2; }
    C849_CASE_ID=$(stat -c '%d:%i:%u' -- "$CASE_DIR") || return 2
}

c849_fixture_metadata_refuse() {
    printf 'FixtureMetadataWriteRefused: %s\n' "$1" >&2
    return 2
}

c849_fixture_metadata_regular() {
    [ -f "$1" ] && [ ! -L "$1" ] \
        && [ "$(stat -c '%h:%u' -- "$1")" = "1:${C849_CASE_ID##*:}" ]
}

c849_fixture_write() {
    local metadata_target="$1" metadata_mode="$2" metadata_leaf metadata_before=absent metadata_temp metadata_stamp metadata_current metadata_command_code=0
    shift 2
    case "$metadata_target" in "$CASE_DIR/"*) metadata_leaf="${metadata_target#"$CASE_DIR/"}" ;; *) c849_fixture_metadata_refuse "$metadata_target"; return 2 ;; esac
    case "$metadata_leaf" in ''|*/*|.|..) c849_fixture_metadata_refuse "$metadata_target"; return 2 ;; esac
    [ -n "${C849_CASE_ID:-}" ] || { c849_fixture_metadata_refuse "$metadata_target"; return 2; }
    # Hold the admitted directory so an ancestor replacement cannot redirect I/O.
    (
        cd -P -- "$CASE_DIR" || exit 2
        [ "$(pwd -P)" = "$CASE_DIR" ] && [ ! -L "$CASE_DIR" ] \
            && [ "$(stat -c '%d:%i:%u' -- .)" = "$C849_CASE_ID" ] \
            && [ "$(stat -c '%d:%i:%u' -- "$CASE_DIR")" = "$C849_CASE_ID" ] || exit 2
        if [ -e "$metadata_leaf" ] || [ -L "$metadata_leaf" ]; then
            [ "$metadata_mode" != create ] && c849_fixture_metadata_regular "$metadata_leaf" || exit 2
            metadata_before=$(stat -c '%d:%i:%u:%h' -- "$metadata_leaf") || exit 2
        fi
        metadata_temp=$(umask 077; mktemp .fixture-write.XXXXXXXX) || exit 2
        trap 'rm -f -- "$metadata_temp"' EXIT
        c849_fixture_metadata_regular "$metadata_temp" || exit 2
        metadata_stamp=$(stat -c '%d:%i:%u:%h' -- "$metadata_temp") || exit 2
        if [ "$metadata_mode" = append ] && [ "$metadata_before" != absent ]; then cat -- "$metadata_leaf" > "$metadata_temp" || exit 2; fi
        if [ "$metadata_mode" = append ]; then "$@" >> "$metadata_temp" || metadata_command_code=$?
        elif [ "$metadata_mode" = ensure ] && [ "$metadata_before" != absent ]; then cat -- "$metadata_leaf" > "$metadata_temp" || exit 2
        else "$@" > "$metadata_temp" || metadata_command_code=$?; fi
        [ "$metadata_command_code" = 0 ] || exit 2
        c849_fixture_metadata_regular "$metadata_temp" && [ "$(stat -c '%d:%i:%u:%h' -- "$metadata_temp")" = "$metadata_stamp" ] || exit 2
        metadata_current=absent
        if [ -e "$metadata_leaf" ] || [ -L "$metadata_leaf" ]; then
            c849_fixture_metadata_regular "$metadata_leaf" || exit 2
            metadata_current=$(stat -c '%d:%i:%u:%h' -- "$metadata_leaf") || exit 2
        fi
        [ "$metadata_current" = "$metadata_before" ] && [ ! -L "$CASE_DIR" ] \
            && [ "$(stat -c '%d:%i:%u' -- "$CASE_DIR")" = "$C849_CASE_ID" ] || exit 2
        if [ "$metadata_mode" = create ]; then
            # A new record must not replace a name introduced after inspection.
            mv -T -n -- "$metadata_temp" "$metadata_leaf" || exit 2
            [ ! -e "$metadata_temp" ] && [ ! -L "$metadata_temp" ] || exit 2
        else
            # Update modes replace the owned file atomically; a link swapped in
            # at publication time inside the owned directory is replaced, never
            # followed; out-of-case files are never written. The destination
            # guard above rechecks the expected regular owned file before rename.
            mv -T -- "$metadata_temp" "$metadata_leaf" || exit 2
        fi
        c849_fixture_metadata_regular "$metadata_leaf" && [ "$(stat -c '%d:%i:%u:%h' -- "$metadata_leaf")" = "$metadata_stamp" ] \
            && [ "$(stat -c '%d:%i:%u' -- "$CASE_DIR")" = "$C849_CASE_ID" ] || exit 2
        trap - EXIT
    ) || { c849_fixture_metadata_refuse "$metadata_target"; return 2; }
}

c849_fixture_escape_record() {
    c849_fixture_write "$CASE_DIR/.fixture-escape-identity" create stat -c '%d:%i:%u' -- "$CASE_DIR/.fixture-escape"
}

c849_fixture_launch() {
    (
    cd -P -- "$CASE_DIR" || { c849_fixture_metadata_refuse "$CASE_DIR"; return 2; }
    [ -n "${C849_CASE_ID:-}" ] && [ "$(pwd -P)" = "$CASE_DIR" ] && [ ! -L "$CASE_DIR" ] \
        && [ "$(stat -c '%d:%i:%u' -- .)" = "$C849_CASE_ID" ] \
        && [ "$(stat -c '%d:%i:%u' -- "$CASE_DIR")" = "$C849_CASE_ID" ] || { c849_fixture_metadata_refuse "$CASE_DIR"; return 2; }
    local verb="$1" name='' previous='' arg file fingerprint_file state=0 identity role=consumer code=0 cid_dir
    shift
    for arg in "$@"; do
        [ "$previous" != --name ] || name="$arg"
        previous="$arg"
    done
    case "$name" in "c849-${RUN}-"*|"c849-seed-${RUN}") ;; *) return 2 ;; esac
    file="$CASE_DIR/.fixture-id-$name"
    fingerprint_file="$CASE_DIR/.fixture-fingerprint-$name"
    # A CID's absence (or an absent old container) does not grant ownership of
    # an existing fingerprint path. Never replace or write through that path.
    if [ -e "$fingerprint_file" ] || [ -L "$fingerprint_file" ]; then
        c849_fixture_fingerprint_refuse "$name"
        return 2
    fi
    if [ -e "$file" ] || [ -L "$file" ]; then
        c849_fixture_metadata_regular "$file" || { c849_fixture_metadata_refuse "$file"; return 2; }
        identity="$(cat -- "$file")" || return 2
        [[ "$identity" =~ ^[0-9a-f]{64}$ ]] || return 2
        c849_fixture_resource_state container "$identity" || state=$?
        [ "$state" = 1 ] || return 2
        rm -f -- "$file" || return 2
    fi
    state=0
    c849_fixture_helper_lookup "$name" || state=$?
    if [ "$state" != 0 ]; then
        # The name is already taken. A probe must not record it for deletion.
        if [ "$state" = 1 ] && [ "${C849_PROBE_TRACK:-}" = 1 ]; then
            c849_fixture_note_unproven_probe "$name" || return 2
        fi
        return 2
    fi
    [ "$name" != "c849-${RUN}-donor" ] || role=donor
    cid_dir=$(umask 077; mktemp -d .fixture-cid.XXXXXXXX) || return 2
    # Publish the cidfile while docker is still running so a refusal can release
    # this container by the recorded id. A name collision never reaches here.
    docker "$verb" --cidfile "$cid_dir/id" --label io.antiphon.owner=c849-fixture \
        --label "io.antiphon.fixture-run=$RUN" --label "io.antiphon.fixture-role=$role" "$@" &
    local docker_pid=$! identity=""
    # Poll until the cidfile is complete or docker exits. A fixed spin cap
    # left a slow create unpublished for the whole container lifetime.
    while true; do
        if [ -f "$cid_dir/id" ] && [ ! -L "$cid_dir/id" ]; then
            identity="$(cat -- "$cid_dir/id" 2>/dev/null || true)"
            if [[ "$identity" =~ ^[0-9a-f]{64}$ ]]; then
                break
            fi
            identity=""
        fi
        if ! kill -0 "$docker_pid" 2>/dev/null; then
            break
        fi
        sleep 0.05
    done
    # A path that appears while docker is running, including a link swapped in
    # before the id is recorded, is still the metadata writer's refusal. Skipping
    # it would report success and leave the link in place.
    if [[ "$identity" =~ ^[0-9a-f]{64}$ ]]; then
        c849_fixture_write "$file" create printf '%s\n' "$identity" || {
            kill "$docker_pid" 2>/dev/null || true
            wait "$docker_pid" 2>/dev/null || true
            rm -f -- "$cid_dir/id" || true; rmdir -- "$cid_dir" || true
            return 2
        }
        if [ "${C849_PROBE_TRACK:-}" = 1 ]; then
            c849_fixture_publish_live_probe "$name" "$identity" || true
        fi
    fi
    wait "$docker_pid" || code=$?
    if [[ ! "$identity" =~ ^[0-9a-f]{64}$ ]] && c849_fixture_metadata_regular "$cid_dir/id"; then
        identity="$(cat -- "$cid_dir/id" 2>/dev/null || true)"
        if [[ "$identity" =~ ^[0-9a-f]{64}$ ]]; then
            c849_fixture_write "$file" create printf '%s\n' "$identity" || {
                rm -f -- "$cid_dir/id" || true; rmdir -- "$cid_dir" || true
                return 2
            }
            if [ "${C849_PROBE_TRACK:-}" = 1 ]; then
                c849_fixture_publish_live_probe "$name" "$identity" || true
            fi
        fi
    fi
    # set -e would abort a finished launch when only rmdir was protected.
    rm -f -- "$cid_dir/id" || true; rmdir -- "$cid_dir" || true
    if [[ "$identity" =~ ^[0-9a-f]{64}$ ]]; then
        state=0
        c849_fixture_resource_state container "$identity" || state=$?
        case "$state" in
            0) local fingerprint
                fingerprint="$(c849_fixture_container_fingerprint "$identity")" || {
                    c849_fixture_cleanup_unknown container "$name"; return 2; }
                c849_fixture_write "$fingerprint_file" create printf '%s\n' "$fingerprint" || {
                    c849_fixture_fingerprint_refuse "$name"; return 2; } ;;
            1) ;;
            *) c849_fixture_cleanup_unknown container "$name"; return 2 ;;
        esac
        return "$code"
    fi
    c849_fixture_cleanup_unknown container "$name"
    [ "$code" != 0 ] || code=2
    return "$code"
    )
}

c849_fixture_fingerprint_refuse() {
    local name="$1"
    c849_fixture_write "$CASE_DIR/fixture-cleanup-ledger.txt" append printf 'FixtureFingerprintAcquisitionRefused container %s\n' "$name" || return 2
    printf 'FixtureFingerprintAcquisitionRefused: %s\n' "$name" >&2
    c849_fixture_cleanup_unknown container "$name"
}

c849_fixture_foreign_volume() {
    # PC-09/10 supply synthetic Docker facts; their ledger edits are not acquisition facts.
    # C1208_Owned_packages_registration_survives_production_controls covers this boundary.
    [ "${C849_FIXTURE_CONTROL:-0}" != 1 ] || return 0
    c849_fixture_workspace_drop_name "$1" || return 2
    c849_fixture_write "$CASE_DIR/fixture-cleanup-ledger.txt" append printf 'foreign: left untouched volume %s\n' "$1" || return 2
}

# C1208_Recorded_creation_fingerprint_is_reverified checks name/image/Created equality.
c849_fixture_container_fingerprint() {
    local identity="$1" name image created
    name="$(docker inspect -f '{{.Name}}' "$identity")" || return 2
    image="$(docker inspect -f '{{.Image}}' "$identity")" || return 2
    created="$(docker inspect -f '{{.Created}}' "$identity")" || return 2
    [ -n "$name" ] && [ -n "$image" ] && [ -n "$created" ] || return 2
    printf '%s|%s|%s\n' "$name" "$image" "$created"
}

# C1208_Wrong_cidfile_preserves_foreign_container and the changed-labels row check full IDs.
# C1208_Legacy_owned_markers_are_migrated also checks legacy name resolution.
c849_fixture_container_identity() {
    local name="$1" identity="$2" role="$3" state=0 owner run actual cid_record="$CASE_DIR/.fixture-id-$1" cid_stamp=absent
    if [ -e "$cid_record" ] || [ -L "$cid_record" ]; then
        c849_fixture_metadata_regular "$cid_record" || { c849_fixture_metadata_refuse "$cid_record"; return 2; }
        cid_stamp=$(stat -c '%d:%i:%u:%h' -- "$cid_record") || return 2
    fi
    c849_fixture_resource_state container "$identity" || state=$?
    [ "$state" = 0 ] || return "$state"
    if [[ ! "$identity" =~ ^[0-9a-f]{64}$ ]]; then
        [ "$identity" = "$name" ] || return 2
        identity="$(docker inspect -f '{{.Id}}' "$identity")" || return 2
    fi
    [[ "$identity" =~ ^[0-9a-f]{64}$ ]] || return 2
    owner="$(docker inspect -f '{{index .Config.Labels "io.antiphon.owner"}}' "$identity")" || return 2
    run="$(docker inspect -f '{{index .Config.Labels "io.antiphon.fixture-run"}}' "$identity")" || return 2
    actual="$(docker inspect -f '{{index .Config.Labels "io.antiphon.fixture-role"}}' "$identity")" || return 2
    [ "$owner" = c849-fixture ] && [ "$run" = "$RUN" ] && [ "$actual" = "$role" ] || return 3
    # The acquisition's name is recorded in the cidfile path/legacy marker.
    actual="$(docker inspect -f '{{.Name}}' "$identity")" || return 2
    [ "$actual" = "/$name" ] || return 3
    local fingerprint="$CASE_DIR/.fixture-fingerprint-$name" recorded
    if [ -e "$fingerprint" ] || [ -L "$fingerprint" ]; then
        [ -f "$fingerprint" ] && [ ! -L "$fingerprint" ] || return 2
        recorded="$(cat -- "$fingerprint")" || return 2
        [ -n "$recorded" ] || return 2
        actual="$(c849_fixture_container_fingerprint "$identity")" || return 2
        [ "$actual" = "$recorded" ] || return 3
    fi
    if [ "$cid_stamp" = absent ]; then
        c849_fixture_write "$cid_record" create printf '%s\n' "$identity" || return 2
    else
        c849_fixture_metadata_regular "$cid_record" \
            && [ "$(stat -c '%d:%i:%u:%h' -- "$cid_record")" = "$cid_stamp" ] \
            && [ "$(cat -- "$cid_record")" = "$identity" ] || { c849_fixture_metadata_refuse "$cid_record"; return 2; }
    fi
    printf '%s\n' "$identity"
}

c849_fixture_cache_identity() {
    local name="$1" role="$2" state=0 driver options owner schema actual run
    c849_fixture_resource_state volume "$name" || state=$?
    [ "$state" = 0 ] || return "$state"
    driver="$(docker volume inspect -f '{{.Driver}}' "$name")" || return 2
    options="$(docker volume inspect -f '{{json .Options}}' "$name")" || return 2
    owner="$(docker volume inspect -f '{{index .Labels "io.antiphon.owner"}}' "$name")" || return 2
    schema="$(docker volume inspect -f '{{index .Labels "io.antiphon.cache-schema"}}' "$name")" || return 2
    actual="$(docker volume inspect -f '{{index .Labels "io.antiphon.cache-role"}}' "$name")" || return 2
    run="$(docker volume inspect -f '{{index .Labels "io.antiphon.fixture-run"}}' "$name")" || return 2
    [ "$owner" = server2-runner ] && [ "$schema" = 1 ] && [ "$actual" = "$role" ] && [ "$run" = "$RUN" ] || return 3
    [ "$driver" = local ] && [[ "$options" == null || "$options" == '{}' ]] || return 2
}

# Labels on the resolved ID authorize disposal; a full ID has the same checks as a name.
# C1208_Wrong_network_id_is_untouched and Recorded_network_inspect_failure_refuses_cleanup.
c849_fixture_network_identity() {
    local name="$1" identity="$2" state=0 owner run role actual
    c849_fixture_resource_state network "$identity" || state=$?
    [ "$state" = 0 ] || return "$state"
    if [[ ! "$identity" =~ ^[0-9a-f]{64}$ ]]; then
        [ "$identity" = "$name" ] || return 2
        identity="$(docker network inspect -f '{{.Id}}' "$identity")" || return 2
    fi
    [[ "$identity" =~ ^[0-9a-f]{64}$ ]] || return 2
    owner="$(docker network inspect -f '{{index .Labels "io.antiphon.owner"}}' "$identity")" || return 2
    run="$(docker network inspect -f '{{index .Labels "io.antiphon.fixture-run"}}' "$identity")" || return 2
    role="$(docker network inspect -f '{{index .Labels "io.antiphon.fixture-role"}}' "$identity")" || return 2
    [ "$owner" = c849-fixture ] && [ "$run" = "$RUN" ] && [ "$role" = npm-network ] || return 3
    actual="$(docker network inspect -f '{{.Name}}' "$identity")" || return 2
    [ "$actual" = "$name" ] || return 3
    printf '%s\n' "$identity"
}

c849_fixture_network_record() {
    [[ "$1" =~ ^[0-9a-f]{64}$ ]] || return 2
    c849_fixture_write "$CASE_DIR/.fixture-network" create printf '%s\n' "$1"
}

c849_fixture_network_release() {
    local name="c849-${RUN}-npm" identity resolved state=0 record="$CASE_DIR/.fixture-network"
    [ -e "$record" ] || [ -L "$record" ] || return 0
    c849_fixture_metadata_regular "$record" || {
        c849_fixture_metadata_refuse "$record" || true
        identity="record:$record"
        [ ! -L "$record" ] || identity="$identity -> $(readlink -- "$record")"
        c849_fixture_cleanup_unknown network "$identity" "$name"; return 2; }
    identity="$(cat -- "$record")" || identity=''
    if [ "$identity" != "$name" ] && [[ ! "$identity" =~ ^[0-9a-f]{64}$ ]]; then
        c849_fixture_cleanup_unknown network "record:$identity" "$name"; return 0
    fi
    resolved="$(c849_fixture_network_identity "$name" "$identity")" || state=$?
    case "$state" in
        1) c849_fixture_write "$CASE_DIR/fixture-cleanup-ledger.txt" append printf 'confirmed-absent network %s\n' "$identity" || return 2
            rm -f -- "$record" || c849_fixture_cleanup_unknown network "$identity" "$name"
            return 0 ;;
        0) c849_fixture_write "$record" replace printf '%s\n' "$resolved" || { c849_fixture_cleanup_unknown network "$name"; return 2; } ;;
        3) c849_fixture_write "$CASE_DIR/fixture-cleanup-residue.txt" append printf '%s\n' "$name" || return 2
            c849_fixture_write "$CASE_DIR/fixture-cleanup-ledger.txt" append printf 'foreign: left untouched network %s\n' "$name" || return 2
            rm -f -- "$record"; return 0 ;;
        *) c849_fixture_cleanup_unknown network "$identity" "$name"; return 0 ;;
    esac
    c849_fixture_resource_remove network "$resolved" "$name"
    state=0
    c849_fixture_resource_state network "$resolved" || state=$?
    if [ "$state" = 1 ]; then
        c849_fixture_write "$CASE_DIR/fixture-cleanup-ledger.txt" append printf 'confirmed-absent network %s\n' "$resolved" || return 2
        rm -f -- "$record" || c849_fixture_cleanup_unknown network "$resolved" "$name"
    fi
}

c849_fixture_owned_name() {
    case "$1" in
        "c849${RUN}-packages"|"c849${RUN}-scratch"|"c849${RUN}-npm"|\
        "c849${RUN}seed-packages"|"c849${RUN}seed-scratch"|"c849${RUN}seed-npm"|\
        "c849${RUN}busy-packages"|\
        "c849${RUN}race-packages"|"c849${RUN}race-scratch"|"c849${RUN}private-scratch"|\
        "c849${RUN}smoke-packages"|"c849${RUN}smoke-scratch"|\
        "c849${RUN}npmcache-npm"|"c849${RUN}npmempty-npm"|\
        "c849${RUN}warm-packages"|"c849${RUN}warm-scratch"|\
        "c849${RUN}-work"|"c849${RUN}-mask") return 0 ;;
        *) return 1 ;;
    esac
}

# 0 present, 1 positively absent, 2 unknown. Docker also returns 1 for an
# unavailable daemon. Only an exact daemon missing-resource response is absence;
# an empty nonzero result, socket error, timeout or other output is unknown.
c849_fixture_resource_state() {
    local kind="$1" identity="$2" raw code=0 line missing=0
    raw="$(docker "$kind" inspect "$identity" 2>&1)" || code=$?
    [ "$code" != 0 ] || return 0
    [ "$code" = 1 ] || return 2
    while IFS= read -r line || [ -n "$line" ]; do
        case "$line" in
            ''|'[]') ;;
            "Error response from daemon: No such $kind: $identity"|"Error: No such $kind: $identity"|"No such $kind: $identity") missing=1 ;;
            "Error response from daemon: get $identity: no such volume")
                [ "$kind" = volume ] || return 2; missing=1 ;;
            "Error response from daemon: network $identity not found")
                [ "$kind" = network ] || return 2; missing=1 ;;
            "Error: No such object: $identity")
                [ "$kind" = container ] || return 2; missing=1 ;;
            *) return 2 ;;
        esac
    done <<< "$raw"
    [ "$missing" = 1 ] || return 2
    return 1
}

c849_fixture_cleanup_unknown() {
    local kind="$1" identity="$2" name="${3:-$2}"
    c849_fixture_write "$CASE_DIR/fixture-cleanup-residue.txt" append printf '%s\n' "$name" || return 2
    [ "$name" = "$identity" ] || c849_fixture_write "$CASE_DIR/fixture-cleanup-residue.txt" append printf '%s\n' "$identity" || return 2
    c849_fixture_write "$CASE_DIR/fixture-cleanup-ledger.txt" append printf 'unknown-cleanup-outcome %s %s\n' "$kind" "$identity" || return 2
    [ "$name" = "$identity" ] || c849_fixture_write "$CASE_DIR/fixture-cleanup-ledger.txt" append printf 'unknown-cleanup-outcome %s %s\n' "$kind" "$name" || return 2
    printf 'Fixture cleanup outcome unknown: %s %s; identity retained in cleanup residue\n' "$kind" "$identity" >&2
}

# This helper probes the exact resource after removal, including a zero removal exit.
# Present or unknown outcomes are recorded in residue/ledger; finalization refuses
# success while residue remains. Compose resources
# use their recorded project names and the separate positive-absence check.
c849_fixture_resource_remove() {
    local kind="$1" identity="$2" name="${3:-$2}" state=0 resolved role
    case "$kind" in
        container)
            role=consumer
            case "$name" in
                "c849-${RUN}-donor") role=donor ;;
                "c849-${RUN}-writer") role=writer ;;
                "c849-${RUN}-reader") role=reader ;;
                "c849-${RUN}-masked") role=masked ;;
                "c849-${RUN}-apphost") role=apphost ;;
            esac
            resolved="$(c849_fixture_container_identity "$name" "$identity" "$role")" || state=$?
            [ "$state" != 0 ] || identity="$resolved" ;;
        network) resolved="$(c849_fixture_network_identity "$name" "$identity")" || state=$?
            [ "$state" != 0 ] || identity="$resolved" ;;
        volume)
            if [ ! -f "$CASE_DIR/.fixture-volumes" ] || ! grep -Fxq -- "$name" "$CASE_DIR/.fixture-volumes" || ! c849_fixture_owned_name "$name"; then
                state=2
            else
                case "$name" in
                    "c849${RUN}-work"|"c849${RUN}-mask")
                        c849_fixture_workspace_labels_ok "$name" "${name##*-}" || state=$?
                        if [ "$state" = 0 ]; then
                            local driver options
                            driver="$(docker volume inspect -f '{{.Driver}}' "$identity")" || state=2
                            options="$(docker volume inspect -f '{{json .Options}}' "$identity")" || state=2
                            [ "$driver" = local ] && [[ "$options" == null || "$options" == '{}' ]] || state=2
                        fi ;;
                    *) case "$name" in *-packages) role=nuget-packages ;; *-scratch) role=nuget-scratch ;; *-npm) role=npm-content ;; *) state=2 ;; esac
                        [ "$state" != 0 ] || c849_fixture_cache_identity "$name" "$role" || state=$? ;;
                esac
            fi ;;
        *) state=2 ;;
    esac
    case "$state" in
        0) ;;
        1) c849_fixture_write "$CASE_DIR/fixture-cleanup-ledger.txt" append printf 'confirmed-absent %s %s\n' "$kind" "$identity" || return 2; return 0 ;;
        3) [ "$kind" != volume ] || c849_fixture_foreign_volume "$name"
            c849_fixture_write "$CASE_DIR/fixture-cleanup-residue.txt" append printf '%s\n' "$name" || return 2
            c849_fixture_write "$CASE_DIR/fixture-cleanup-ledger.txt" append printf 'foreign: left untouched %s %s\n' "$kind" "$identity" || return 2; return 0 ;;
        *) c849_fixture_cleanup_unknown "$kind" "$identity" "$name"; return 0 ;;
    esac
    case "$kind" in
        container) docker rm -f "$identity" >/dev/null 2>&1 || true ;;
        volume|network) docker "$kind" rm "$identity" >/dev/null 2>&1 || true ;;
    esac
    c849_fixture_resource_state "$kind" "$identity" || state=$?
    case "$state" in
        1) ;;
        0) c849_fixture_write "$CASE_DIR/fixture-cleanup-residue.txt" append printf '%s\n' "$name" || return 2
            [ "$name" = "$identity" ] || c849_fixture_write "$CASE_DIR/fixture-cleanup-residue.txt" append printf '%s\n' "$identity" || return 2
            c849_fixture_write "$CASE_DIR/fixture-cleanup-ledger.txt" append printf 'cleanup-object-present %s %s\n' "$kind" "$identity" || return 2 ;;
        *) c849_fixture_cleanup_unknown "$kind" "$identity" "$name" ;;
    esac
    return 0
}

# 0 absent, 1 occupied, 2 unknown. A failed census or inspect is not absence.
c849_fixture_workspace_lookup() {
    local name="$1" listed code=0
    listed="$(docker volume ls -q)" || return 2
    c849_fixture_resource_state volume "$name" || code=$?
    if [ "$code" = 0 ]; then return 1; fi
    if [ "$code" != 1 ]; then return 2; fi
    if printf '%s\n' "$listed" | grep -Fxq -- "$name"; then return 1; fi
    return 0
}

c849_fixture_helper_lookup() {
    local name="$1" code=0
    c849_fixture_resource_state container "$name" || code=$?
    if [ "$code" = 0 ]; then return 1; fi
    if [ "$code" != 1 ]; then return 2; fi
    return 0
}

c849_fixture_controller_init() {
    local dir="$CASE_DIR/fixture-controller" mode owner
    if [ -e "$dir" ] || [ -L "$dir" ]; then
        write_result false FixtureControllerOccupied 2
    fi
    mkdir -m 0700 "$dir" || write_result false FixtureControllerCreateFailed 2
    if [ -L "$dir" ] || [ ! -d "$dir" ]; then
        write_result false FixtureControllerOccupied 2
    fi
    mode="$(stat -c %a "$dir")" || write_result false FixtureControllerMode 2
    [ "$mode" = 700 ] || write_result false FixtureControllerMode 2
    owner="$(stat -c %u "$dir")" || write_result false FixtureControllerOwner 2
    [ "$owner" = "$(id -u)" ] || write_result false FixtureControllerOwner 2
    stat -c '%d:%i:%u' -- "$dir" > "$CASE_DIR/.fixture-controller-identity" \
        || write_result false FixtureControllerOwner 2
}

# Drop a name from the cleanup ledger. Does not remove the volume.
c849_fixture_filter_name() {
    local line file="$1" name="$2"
    [ -e "$file" ] || [ -L "$file" ] || return 0
    c849_fixture_metadata_regular "$file" || return 2
    while IFS= read -r line || [ -n "$line" ]; do
        [ "$line" = "$name" ] || printf '%s\n' "$line"
    done < "$file"
}

c849_fixture_workspace_drop_name() {
    c849_fixture_write "$CASE_DIR/.fixture-volumes" replace c849_fixture_filter_name "$CASE_DIR/.fixture-volumes" "$1"
}

c849_fixture_workspace_create_volume() {
    local name="$1" role="$2" lookup=0 driver options owned=0
    c849_fixture_workspace_lookup "$name" || lookup=$?
    case "$lookup" in
        0) ;;
        1) write_result false FixtureNamespaceOccupied 2 ;;
        *) write_result false FixtureNamespaceUnknown 2 ;;
    esac
    # Register work/mask before create and verification. Confirmed foreign work/mask
    # labels drop this name; an unknown probe keeps it for finalization without a mount.
    printf '%s\n' "$name" >> "$CASE_DIR/.fixture-volumes"
    docker volume create --driver local \
        --label io.antiphon.owner=c849-fixture \
        --label "io.antiphon.fixture-run=$RUN" \
        --label "io.antiphon.fixture-role=$role" \
        "$name" >/dev/null || write_result false FixtureWorkspaceCreateFailed 2
    # docker volume create is idempotent: an existing foreign work/mask volume returns
    # success and keeps its own labels. Refuse this work/mask before any mount or other use.
    c849_fixture_workspace_labels_ok "$name" "$role" || owned=$?
    case "$owned" in
        0) ;;
        3) c849_fixture_foreign_volume "$name"
            write_result false FixtureWorkspaceForeign 2 ;;
        1) write_result false FixtureWorkspaceMissing 2 ;;
        *) c849_fixture_cleanup_unknown volume "$name"
            write_result false FixtureNamespaceUnknown 2 ;;
    esac
    driver="$(docker volume inspect -f '{{.Driver}}' "$name")" || {
        c849_fixture_cleanup_unknown volume "$name"
        write_result false FixtureNamespaceUnknown 2; }
    options="$(docker volume inspect -f '{{json .Options}}' "$name")" || {
        c849_fixture_cleanup_unknown volume "$name"
        write_result false FixtureNamespaceUnknown 2; }
    [ "$driver" = local ] || write_result false FixtureWorkspaceDriver 2
    [[ "$options" == null || "$options" == '{}' ]] || write_result false FixtureWorkspaceOptions 2
}

c849_fixture_workspace_init_root() {
    local work="$1" image="$2"
    docker run --rm --network none --user 0:0 --entrypoint /bin/sh \
        --mount "type=volume,source=$work,target=/fixture,volume-nocopy" \
        "$image" \
        -c 'chown 1654:1654 /fixture && chmod 0700 /fixture && mkdir -p /fixture/race /fixture/npm-work /fixture/npm-offline /fixture/donor /fixture/apphost /fixture/cache /fixture/probes && chown -R 1654:1654 /fixture && chmod 0700 /fixture/probes'
}

c849_fixture_helper_acquire() {
    local role="$1" image="$2" work="$3" mount lookup=0
    local name="c849-${RUN}-${role}"
    case "$role" in
        writer|reader) ;;
        *) write_result false FixtureHelperRole 2 ;;
    esac
    c849_fixture_helper_lookup "$name" || lookup=$?
    case "$lookup" in
        0) ;;
        1) write_result false FixtureNamespaceOccupied 2 ;;
        *) write_result false FixtureNamespaceUnknown 2 ;;
    esac
    printf '%s\n' "$name" >> "$CASE_DIR/.fixture-helpers"
    mount="type=volume,source=${work},target=/fixture,volume-nocopy"
    if [ "$role" = reader ]; then mount="${mount},readonly"; fi
    c849_fixture_launch create --name "$name" --network none --user 1654:1654 \
        --label io.antiphon.owner=c849-fixture \
        --label "io.antiphon.fixture-run=${RUN}" \
        --label "io.antiphon.fixture-role=${role}" \
        --mount "$mount" \
        --entrypoint sleep \
        "$image" infinity >/dev/null || write_result false FixtureHelperCreateFailed 2
    docker start "$name" >/dev/null || write_result false FixtureHelperStartFailed 2
}

# Positional argv only. The payload path is never interpolated into the script text.
c849_fixture_helper_exec() {
    local role="$1" name
    shift
    case "$role" in
        writer|reader) name="c849-${RUN}-${role}" ;;
        *) return 2 ;;
    esac
    docker exec -i "$name" "$@"
}

c849_fixture_volume_receipt() {
    local input="$1" output="$2"
    {
        declare -f c849_fixture_receipt
        printf '%s\n' 'c849_fixture_receipt "$1" "$2"'
    } | c849_fixture_helper_exec writer /bin/bash -s -- "$input" "$output"
}

c849_fixture_workspace_init() {
    local image work="c849${RUN}-work" mask="c849${RUN}-mask"
    image="$(c849_image)" || {
        if [ "$?" = 11 ]; then write_result false CacheDonorLookupFailed 2; fi
        write_result false CacheHelperImageMissing 2
    }
    c849_fixture_controller_init
    c849_fixture_workspace_create_volume "$work" work
    c849_fixture_workspace_create_volume "$mask" mask
    c849_fixture_workspace_init_root "$work" "$image" || write_result false FixtureWorkspaceInitFailed 2
    c849_fixture_helper_acquire writer "$image" "$work"
    c849_fixture_helper_acquire reader "$image" "$work"
    printf '%s\n' host > "$CASE_DIR/fixture-controller/payload-backend" \
        || write_result false FixturePayloadBackend 2
}

# 0 labels match, 1 confirmed absent, 2 unknown lookup, 3 wrong label.
c849_fixture_workspace_labels_ok() {
    local name="$1" role="$2" code=0 owner run actual
    c849_fixture_resource_state volume "$name" || code=$?
    case "$code" in
        0) ;;
        1) return 1 ;;
        *) return 2 ;;
    esac
    owner="$(docker volume inspect -f '{{index .Labels "io.antiphon.owner"}}' "$name")" || return 2
    run="$(docker volume inspect -f '{{index .Labels "io.antiphon.fixture-run"}}' "$name")" || return 2
    actual="$(docker volume inspect -f '{{index .Labels "io.antiphon.fixture-role"}}' "$name")" || return 2
    [ "$owner" = c849-fixture ] || return 3
    [ "$run" = "$RUN" ] || return 3
    [ "$actual" = "$role" ] || return 3
    return 0
}

c849_fixture_helper_release() {
    local name="$1" role code=0 owner run actual identity file
    file="$CASE_DIR/.fixture-id-$name"
    if [ -e "$CASE_DIR/.fixture-helpers" ] || [ -L "$CASE_DIR/.fixture-helpers" ]; then
        c849_fixture_metadata_regular "$CASE_DIR/.fixture-helpers" || { c849_fixture_metadata_refuse "$CASE_DIR/.fixture-helpers"; return 2; }
    fi
    [ -f "$CASE_DIR/.fixture-helpers" ] && grep -Fxq -- "$name" "$CASE_DIR/.fixture-helpers" || return 0
    identity="$name"
    if [ -e "$file" ] || [ -L "$file" ]; then
        [ -f "$file" ] && [ ! -L "$file" ] || { c849_fixture_cleanup_unknown container "$name"; return 0; }
        identity="$(cat -- "$file")" || identity=''
        [[ "$identity" =~ ^[0-9a-f]{64}$ ]] || { c849_fixture_cleanup_unknown container "$name"; return 0; }
    fi
    case "$name" in
        "c849-${RUN}-writer") role=writer ;;
        "c849-${RUN}-reader") role=reader ;;
        "c849-${RUN}-masked") role=masked ;;
        "c849-${RUN}-apphost") role=apphost ;;
        *) return 0 ;;
    esac
    c849_fixture_resource_state container "$identity" || code=$?
    case "$code" in
        0) ;;
        1) return 0 ;;
        *) c849_fixture_cleanup_unknown container "$name"; return 0 ;;
    esac
    owner="$(docker inspect -f '{{index .Config.Labels "io.antiphon.owner"}}' "$identity")" || {
        c849_fixture_cleanup_unknown container "$name"; return 0; }
    run="$(docker inspect -f '{{index .Config.Labels "io.antiphon.fixture-run"}}' "$identity")" || {
        c849_fixture_cleanup_unknown container "$name"; return 0; }
    actual="$(docker inspect -f '{{index .Config.Labels "io.antiphon.fixture-role"}}' "$identity")" || {
        c849_fixture_cleanup_unknown container "$name"; return 0; }
    if [ "$owner" != c849-fixture ] || [ "$run" != "$RUN" ] || [ "$actual" != "$role" ]; then
        c849_fixture_write "$CASE_DIR/fixture-cleanup-residue.txt" append printf '%s\n' "$name" || return 2
        c849_fixture_write "$CASE_DIR/fixture-cleanup-ledger.txt" append printf 'foreign: left untouched container %s\n' "$name" || return 2
        c849_fixture_write "$CASE_DIR/.fixture-helpers" replace c849_fixture_filter_name "$CASE_DIR/.fixture-helpers" "$name" || return 2
        rm -f -- "$file"
        return 0
    fi
    identity="$(c849_fixture_container_identity "$name" "$identity" "$role")" || { c849_fixture_cleanup_unknown container "$name"; return 0; }
    c849_fixture_resource_remove container "$identity" "$name"
    return 0
}

c849_fixture_cleanup() {
    local name code=0 role
    if [ "${1:-}" != keep ]; then
        c849_fixture_write "$CASE_DIR/fixture-cleanup-residue.txt" replace true || return 2
        c849_fixture_write "$CASE_DIR/fixture-cleanup-ledger.txt" replace true || return 2
    fi
    for name in "c849-${RUN}-restore-p1" "c849-${RUN}-restore-p2" "c849-${RUN}-restore-p3" \
        "c849-${RUN}-lock-holder-shared" "c849-${RUN}-lock-waiter-shared" \
        "c849-${RUN}-lock-holder-private" "c849-${RUN}-lock-waiter-private" \
        "c849-${RUN}-apphost-miss" "c849-${RUN}-npm-fill" \
        "c849-${RUN}-npm-b" "c849-${RUN}-npm-b-empty"; do
        c849_fixture_consumer_release "$name" || return 2
    done
    # S6 consumers can remain after a failed start; release them before the
    # standing workspace reader/writer, still using exact labeled identities.
    for name in "c849-${RUN}-masked" "c849-${RUN}-apphost"; do
        c849_fixture_helper_release "$name" || true
    done
    if [ -f "$CASE_DIR/.fixture-helpers" ]; then
        while IFS= read -r name; do
            [ -n "$name" ] || continue
            c849_fixture_helper_release "$name" || true
        done < "$CASE_DIR/.fixture-helpers"
    fi
    [ -f "$CASE_DIR/.fixture-volumes" ] || return 0
    while IFS= read -r name; do
        [ -n "$name" ] || continue
        c849_fixture_owned_name "$name" || continue
        case "$name" in
            "c849${RUN}-work"|"c849${RUN}-mask")
                c849_fixture_workspace_labels_ok "$name" "${name##*-}" || code=$?
                case "$code" in
                    0) c849_fixture_resource_remove volume "$name" ;;
                    1) ;;
                    2) c849_fixture_cleanup_unknown volume "$name" ;;
                    3) c849_fixture_foreign_volume "$name"; c849_fixture_write "$CASE_DIR/fixture-cleanup-residue.txt" append printf '%s\n' "$name" || return 2 ;;
                    *) c849_fixture_cleanup_unknown volume "$name" ;;
                esac
                code=0
                ;;
            *)
                case "$name" in *-packages) role=nuget-packages ;; *-scratch) role=nuget-scratch ;; *-npm) role=npm-content ;; *) continue ;; esac
                code=0
                c849_fixture_cache_identity "$name" "$role" || code=$?
                case "$code" in
                    0) c849_fixture_resource_remove volume "$name" ;;
                    1) ;;
                    3) c849_fixture_foreign_volume "$name"; c849_fixture_write "$CASE_DIR/fixture-cleanup-residue.txt" append printf '%s\n' "$name" || return 2 ;;
                    *) c849_fixture_cleanup_unknown volume "$name" ;;
                esac
                ;;
        esac
    done < "$CASE_DIR/.fixture-volumes"
    return 0
}

c849_fixture_volume_fault() {
    local kind="$1" name="$2" role="$3" image="$4"
    write_result() { printf '%s\n' "$2"; exit "$3"; }
    if [ "$kind" = label ] || [ "$kind" = options ]; then
        docker() {
            if [ "$1" = volume ] && [ "$2" = inspect ] && [ "${3:-}" = -f ]; then
                case "$kind:$4" in
                    label:*io.antiphon.owner*) printf 'foreign\n'; return 0 ;;
                    options:*'.Options'*) printf '{"device":"foreign"}\n'; return 0 ;;
                esac
            fi
            command docker "$@"
        }
    fi
    c849_volume "$name" "$role" no "$image"
}

c849_fixture_prepare() {
    local image name original_mode state
    C849_PACKAGES="c849${RUN}-packages"
    C849_SCRATCH="c849${RUN}-scratch"
    C849_NPM="c849${RUN}-npm"
    C849_READY="$SERVER2_ROOT/cache/fixture-seed-accepted"
    # Workspace registration happens before prepare. Keep those names; do not truncate them.
    local kept="$CASE_DIR/.fixture-volumes.workspace"
    : > "$kept"
    if [ -f "$CASE_DIR/.fixture-volumes" ]; then
        while IFS= read -r name; do
            case "$name" in
                "c849${RUN}-work"|"c849${RUN}-mask") printf '%s\n' "$name" >> "$kept" ;;
            esac
        done < "$CASE_DIR/.fixture-volumes"
    fi
    cat "$kept" > "$CASE_DIR/.fixture-volumes"
    rm -f -- "$kept"
    for name in "$C849_PACKAGES" "$C849_SCRATCH" "$C849_NPM"; do
        [[ "$name" =~ ^c849[a-z0-9]{1,64}-(packages|scratch|npm)$ ]] \
            || write_result false FixtureNamespaceInvalid 2
        state=0
        c849_fixture_resource_state volume "$name" || state=$?
        case "$state" in
            0) write_result false FixtureNamespaceOccupied 2 ;;
            1) ;;
            *) write_result false FixtureVolumeInspectFailed 2 ;;
        esac
        printf '%s\n' "$name" >> "$CASE_DIR/.fixture-volumes"
    done
    image="$(c849_image)" || {
        if [ "$?" = 11 ]; then write_result false CacheDonorLookupFailed 2; fi
        write_result false CacheHelperImageMissing 2
    }
    c849_prepare yes
    for name in "$C849_PACKAGES" "$C849_SCRATCH" "$C849_NPM"; do
        docker run --rm --network none --user 1654:1654 --entrypoint /bin/sh \
            --mount "type=volume,source=$name,target=/cache,volume-nocopy" "$image" \
            -c 'printf "fixture-payload\n" > /cache/fixture-sentinel; chmod 0700 /cache/fixture-sentinel' \
            || write_result false FixtureRootNotWritable 2
    done
    printf 'accepted\n' > "$C849_READY"
    c849_prepare yes
    for name in "$C849_PACKAGES" "$C849_SCRATCH" "$C849_NPM"; do
        docker run --rm --network none --user 1654:1654 --entrypoint /bin/sh \
            --mount "type=volume,source=$name,target=/cache,volume-nocopy" "$image" \
            -c 'test "$(cat /cache/fixture-sentinel)" = fixture-payload && test "$(stat -c %a /cache)" = 700 && test "$(stat -c %a /cache/fixture-sentinel)" = 700' \
            || write_result false FixturePrepareNotIdempotent 2
    done
    docker run --rm --network none --user 0:0 --entrypoint /bin/sh \
        --mount "type=volume,source=$C849_PACKAGES,target=/cache,volume-nocopy" "$image" \
        -c 'chown 0:0 /cache' || write_result false FixtureControlSetupFailed 2
    c849_fixture_control PC-06 CacheRootOwnershipInvalid c849_fixture_volume_fault owner "$C849_PACKAGES" nuget-packages "$image"
    docker run --rm --network none --user 0:0 --entrypoint /bin/sh \
        --mount "type=volume,source=$C849_PACKAGES,target=/cache,volume-nocopy" "$image" \
        -c 'chown 1654:1654 /cache; chmod 0755 /cache' || write_result false FixtureControlSetupFailed 2
    c849_fixture_control PC-07 CacheRootOwnershipInvalid c849_fixture_volume_fault mode "$C849_PACKAGES" nuget-packages "$image"
    docker run --rm --network none --user 0:0 --entrypoint /bin/sh \
        --mount "type=volume,source=$C849_PACKAGES,target=/cache,volume-nocopy" "$image" \
        -c 'chmod 0700 /cache' || write_result false FixtureControlSetupFailed 2
    ln -s "$CASE_DIR" "$CASE_DIR/.fixture-escape"
    c849_fixture_escape_record \
        || write_result false FixtureEscapeIdentityUnknown 2
    c849_fixture_control PC-08 CacheTargetInvalid c849_prune_validate_tree "$CASE_DIR/.fixture-escape" "$CASE_DIR/.fixture-escape"
    # The self-link is only the PC-08 probe. Leave it and scp -r walks CASE_DIR forever.
    if [ -L "$CASE_DIR/.fixture-escape" ] && [ -f "$CASE_DIR/.fixture-escape-identity" ] \
        && [ "$(stat -c '%d:%i:%u' -- "$CASE_DIR/.fixture-escape")" = "$(cat -- "$CASE_DIR/.fixture-escape-identity")" ]; then
        rm -f -- "$CASE_DIR/.fixture-escape"
    else
        write_result false FixtureEscapeIdentityUnknown 2
    fi
    c849_fixture_control PC-09 CacheVolumeForeign c849_fixture_volume_fault label "$C849_PACKAGES" nuget-packages "$image"
    c849_fixture_control PC-10 CacheVolumeForeign c849_fixture_volume_fault options "$C849_PACKAGES" nuget-packages "$image"
    docker run --rm --network none --user 1654:1654 --entrypoint /bin/sh \
        --mount "type=volume,source=$C849_PACKAGES,target=/cache,volume-nocopy" "$image" \
        -c 'test "$(cat /cache/fixture-sentinel)" = fixture-payload && test "$(stat -c %a /cache)" = 700' \
        || write_result false FixtureControlMutatedSibling 2
    printf 'PASS F-2\n' >> "$CASE_DIR/fixture-groups.txt"
}

c849_fixture_tree_mutate() {
    local fault="$1" tree="$2" donor_tree="$3" escape="$4"
    cp -a "$donor_tree" "$tree" || return 1
    case "$fault" in
        host) find "$tree/packages" -name .nupkg.metadata -delete ;;
        metadata) rm -rf "$tree/packages/c913.probe"; rm "$tree/packages/c913.tools/2.0.0/.nupkg.metadata" ;;
        reference) rm -rf "$tree/packages/c913.probe"; : > "$tree/packages/c913.tools/2.0.0/.nupkg.metadata" ;;
        symlink) ln -s "$escape" "$tree/packages/escape" ;;
        hardlink) ln "$tree/packages/c913.tools/2.0.0/.nupkg.metadata" "$tree/packages/escape" ;;
        special) mkfifo "$tree/packages/escape" ;;
    esac
    c849_validate_seed_tree "$tree"
}

c849_fixture_tree_fault() {
    local fault="$1" tree="$SERVER2_ROOT/.tree-$1" donor_tree="$SERVER2_ROOT/.donor-tree"
    if [ "$(c849_payload_select)" = volume ]; then tree="/fixture/donor/tree-$fault"; donor_tree=/fixture/donor/tree; fi
    c849_payload_call writer c849_fixture_tree_mutate "$fault" "$tree" "$donor_tree" "$CASE_DIR"
}

c849_fixture_seed() {
    local image donor tree name before after recovery npm_status=0 state
    image="$(c849_image)" || {
        if [ "$?" = 11 ]; then write_result false CacheDonorLookupFailed 2; fi
        write_result false CacheHelperImageMissing 2
    }
    TEMP_PROJECT="c849${RUN}temp"
    C849_PACKAGES="c849${RUN}seed-packages"
    C849_SCRATCH="c849${RUN}seed-scratch"
    C849_NPM="c849${RUN}seed-npm"
    C849_READY="$SERVER2_ROOT/cache/fixture-seed-ready"
    for name in "$C849_PACKAGES" "$C849_SCRATCH" "$C849_NPM"; do
        state=0
        c849_fixture_resource_state volume "$name" || state=$?
        case "$state" in
            0) write_result false FixtureNamespaceOccupied 2 ;;
            1) ;;
            *) write_result false FixtureVolumeInspectFailed 2 ;;
        esac
        printf '%s\n' "$name" >> "$CASE_DIR/.fixture-volumes"
    done
    c849_payload_own volume || write_result false FixtureWorkspaceUnknown 2
    tree=/fixture/donor/tree
    c849_payload_fs writer '
        set -eu
        tree="$1"
        mkdir -p "$tree/packages/c913.tools/2.0.0" "$tree/packages/c913.probe/1.0.0" "$tree/npm"
        printf "fixture-native-host\n" > "$tree/packages/c913.tools/2.0.0/tool"
        chmod 0755 "$tree/packages/c913.tools/2.0.0/tool"
        printf "fixture-metadata\n" > "$tree/packages/c913.tools/2.0.0/.nupkg.metadata"
        printf "fixture-metadata\n" > "$tree/packages/c913.probe/1.0.0/.nupkg.metadata"
    ' bash "$tree" || write_result false FixtureDonorTreeInvalid 2
    c849_payload_call writer c849_validate_seed_tree "$tree" || write_result false FixtureDonorTreeInvalid 2
    c849_fixture_control PC-12 CacheDonorPackagesEmpty c849_fixture_tree_fault host
    c849_fixture_control PC-13 CacheDonorPackagesEmpty c849_fixture_tree_fault metadata
    c849_fixture_control PC-13 CacheDonorPackagesEmpty c849_fixture_tree_fault reference
    c849_fixture_control PC-14 CacheDonorUnsafePath c849_validate_seed_relative '../escape'
    c849_fixture_control PC-14 CacheDonorUnsafePath c849_validate_seed_relative '/tmp/escape'
    c849_fixture_control PC-15 CacheDonorUnsafeEntry c849_fixture_tree_fault symlink
    c849_fixture_control PC-15 CacheDonorUnsafeEntry c849_fixture_tree_fault hardlink
    c849_fixture_control PC-15 CacheDonorUnsafeEntry c849_fixture_tree_fault special
    donor="$(c849_fixture_launch create --name "c849-${RUN}-donor" \
        --label "com.docker.compose.project=$TEMP_PROJECT" \
        --label com.docker.compose.service=session-runner \
        --entrypoint sleep "$image" infinity)" || write_result false FixtureDonorCreateFailed 2
    printf '%s\n' "$donor" > "$CASE_DIR/.fixture-donor"
    docker start "$donor" >/dev/null || write_result false FixtureDonorStartFailed 2
    docker exec "$donor" mkdir -p /home/app/.nuget/packages /home/app/.npm/_cacache \
        || write_result false FixtureDonorSetupFailed 2
    set -o pipefail
    docker cp "c849-${RUN}-writer:$tree/packages/." - \
        | docker exec -i "$donor" tar -x -p -C /home/app/.nuget/packages \
        || write_result false FixtureDonorCopyFailed 2
    c849_fixture_npm_work "$image" "$donor" || npm_status=$?
    case "$npm_status" in
        0) ;;
        3) write_result false FixtureDonorNpmCopyFailed 2 ;;
        *) write_result false FixtureNpmCacheCreateFailed 2 ;;
    esac
    c849_fixture_control PC-11 CacheDonorIdentityInvalid c849_fixture_wrong_donor
    # c849_seed's success calls write_result, which would publish the case receipt from this
    # subshell and leave the parent WROTE flag at 0. Print and exit the subshell only.
    ( c849_status_zero() {
          [ "$1" = server2-temp ] || return 1
          [ "$(docker inspect -f '{{.State.Running}}' "$donor")" = true ]
      }
      c849_fixture_inner seed c849_seed ) || write_result false FixtureSeedFailed 2
    [ -s "$CASE_DIR/smoke-summary.txt" ] && [ -s "$C849_READY" ] \
        || write_result false FixtureSeedMarkerOrderInvalid 2
    recovery="$(sed -n 's/^recovery=//p' "$C849_READY" | head -n 1)"
    c849_payload_fs reader '[ -s "$1/packages/c913.tools/2.0.0/.nupkg.metadata" ] && [ -n "$(find "$1/npm" -type f -print -quit)" ]' bash "$recovery" \
        && [ -s "$CASE_DIR/npm-integrity.txt" ] \
        || write_result false FixtureRecoveryMissing 2
    before="$(c849_payload_fs reader 'sha256sum "$1"' bash "$tree/packages/c913.tools/2.0.0/tool")" \
        || write_result false FixtureSeedPayloadChanged 2
    before="${before%% *}"
    after="$(c849_payload_fs reader 'sha256sum "$1"' bash "$recovery/packages/c913.tools/2.0.0/tool")" \
        || write_result false FixtureSeedPayloadChanged 2
    after="${after%% *}"
    [[ "$before" =~ ^[0-9a-f]{64}$ ]] && [[ "$after" =~ ^[0-9a-f]{64}$ ]] \
        && [ "$before" = "$after" ] \
        && [ "$(c849_payload_fs reader 'stat -c %a "$1"' bash "$recovery/packages/c913.tools/2.0.0/tool")" = 755 ] \
        || write_result false FixtureSeedPayloadChanged 2
    [ "$(docker inspect -f '{{.State.Running}}' "$donor")" = true ] \
        || write_result false FixtureDonorNotRestarted 2
    docker run --rm --network none --user 1654:1654 --entrypoint /bin/sh \
        --mount "type=volume,source=$C849_PACKAGES,target=/cache,volume-nocopy" "$image" \
        -c 'printf "keep-after-rerun\n" > /cache/rerun-sentinel' \
        || write_result false FixtureSeedRerunSetupFailed 2
    ( c849_status_zero() { [ "$1" = server2-temp ] && [ "$(docker inspect -f '{{.State.Running}}' "$donor")" = true ]; }
      c849_fixture_inner seed-rerun c849_seed ) || write_result false FixtureSeedRerunFailed 2
    docker run --rm --network none --user 1654:1654 --entrypoint /bin/sh \
        --mount "type=volume,source=$C849_PACKAGES,target=/cache,volume-nocopy" "$image" \
        -c 'test "$(cat /cache/rerun-sentinel)" = keep-after-rerun' \
        || write_result false FixtureSeedRerunOverwrote 2
    printf '%s\n' "c849${RUN}busy-packages" >> "$CASE_DIR/.fixture-volumes"
    c849_fixture_control PC-16 CacheUnmarkedInUse c849_fixture_unmarked_consumer "$image"
    c849_fixture_consumer_release "c849-${RUN}-consumer" "$(cat "$CASE_DIR/.fixture-busy")" >/dev/null \
        || write_result false FixtureConsumerCleanupFailed 2
    rm -f "$CASE_DIR/.fixture-busy"
    printf 'PASS F-3\n' >> "$CASE_DIR/fixture-groups.txt"
}

c849_fixture_wrong_donor() {
    TEMP_PROJECT="c849${RUN}wrong"
    c849_donor
}

c849_fixture_unmarked_consumer() {
    local image="$1" name="c849${RUN}busy-packages" helper
    C849_PACKAGES="$name"
    C849_READY="$SERVER2_ROOT/cache/unmarked-ready"
    c849_volume "$name" nuget-packages yes "$image"
    docker run --rm --network none --user 1654:1654 --entrypoint /bin/sh \
        --mount "type=volume,source=$name,target=/cache,volume-nocopy" "$image" \
        -c 'printf "unmarked\n" > /cache/sentinel' || return 1
    helper="$(c849_fixture_launch run -d --name "c849-${RUN}-consumer" --network none --entrypoint sleep \
        --mount "type=volume,source=$name,target=/cache,volume-nocopy" "$image" infinity)" || return 1
    printf '%s\n' "$helper" > "$CASE_DIR/.fixture-busy"
    c849_volume "$name" nuget-packages yes "$image"
}

# Cache volumes are mounted only when this run's name and admission labels still match.
c849_fixture_cache_mount_ok() {
    local name="$1" role="$2" state=0
    c849_fixture_owned_name "$name" || return 1
    [ -f "$CASE_DIR/.fixture-volumes" ] && grep -Fxq -- "$name" "$CASE_DIR/.fixture-volumes" || return 1
    c849_fixture_cache_identity "$name" "$role" || state=$?
    case "$state" in
        0) return 0 ;;
        3) c849_fixture_foreign_volume "$name" ;;
        *) c849_fixture_cleanup_unknown volume "$name" ;;
    esac
    return 1
}

# Work mount is the labeled current-run volume. A failed lookup is not a mount string.
c849_fixture_work_mount() {
    local work="c849${RUN}-work" code=0
    c849_fixture_workspace_labels_ok "$work" work || code=$?
    [ "$code" = 0 ] || return 1
    printf 'type=volume,source=%s,target=/fixture,volume-nocopy' "$work"
}

c849_fixture_volume_mkdir() {
    local path
    [ "$#" -ge 1 ] || return 2
    for path in "$@"; do
        case "$path" in
            /fixture/*) ;;
            *) return 2 ;;
        esac
    done
    docker exec -u 0:0 "c849-${RUN}-writer" /bin/sh -c 'mkdir -p -- "$@"' sh "$@"
}

# Stdin is the file body. The path stays an argument so it is never pasted into the script.
c849_fixture_volume_write() {
    local path="$1"
    case "$path" in
        /fixture/*) ;;
        *) return 2 ;;
    esac
    docker exec -i -u 0:0 "c849-${RUN}-writer" /bin/sh -c 'cat > "$1"' sh "$path"
}

# Programs are written as root. The chown runs after the probe exists so the ownership change covers it.
c849_fixture_volume_chown_race() {
    docker exec -u 0:0 "c849-${RUN}-writer" /bin/sh -c 'chown -R 1654:1654 -- "$1"' sh /fixture/race
}

c849_fixture_volume_touch() {
    local path="$1"
    case "$path" in
        /fixture/*) ;;
        *) return 2 ;;
    esac
    c849_fixture_helper_exec writer /bin/sh -c 'touch -- "$1"' sh "$path"
}

c849_fixture_volume_test_file() {
    local path="$1"
    case "$path" in
        /fixture/*) ;;
        *) return 1 ;;
    esac
    c849_fixture_helper_exec reader /bin/sh -c 'test -f "$1"' sh "$path"
}

c849_fixture_volume_test_exists() {
    local path="$1"
    case "$path" in
        /fixture/*) ;;
        *) return 1 ;;
    esac
    c849_fixture_helper_exec reader /bin/sh -c 'test -e "$1"' sh "$path"
}

# Reader stdout is the file body. The path stays an argument.
c849_fixture_volume_read() {
    local path="$1"
    case "$path" in
        /fixture/*) ;;
        *) return 2 ;;
    esac
    c849_fixture_helper_exec reader /bin/sh -c 'cat -- "$1"' sh "$path"
}

c849_fixture_restore_container() {
    local image="$1" project="$2" packages="$3" scratch="$4" driver="$5" work_mount
    if [ "${C849_PROBE_TRACK:-}" = 1 ]; then
        C849_PROBE_PID=$BASHPID
    fi
    c849_fixture_cache_mount_ok "$packages" nuget-packages || write_result false CacheVolumeForeign 2
    c849_fixture_cache_mount_ok "$scratch" nuget-scratch || write_result false CacheVolumeForeign 2
    work_mount="$(c849_fixture_work_mount)" || write_result false FixtureWorkspaceForeign 2
    # The epoch is the parent's slot deadline, counted from container start so
    # the wait inside build-slot is included. driver.sh exits at that epoch.
    local go_deadline=$(( $(date +%s) + $(c849_fixture_slot_deadline_seconds) ))
    c849_cli || return 1
    c849_fixture_launch run --rm --name "c849-${RUN}-restore-$project" --network antiphon-build-slots --user 1654:1654 --entrypoint /bin/sh \
        -e HOME=/home/app -e NUGET_PACKAGES=/home/app/.nuget/packages \
        -e NUGET_SCRATCH=/var/cache/antiphon/nuget-scratch \
        -e ANTIPHON_BUILD_SLOTS_URL=http://build-slots:8080/build-slots \
        -e "C589_SLOT_WAIT_SECONDS=$(c849_fixture_slot_deadline_seconds)" \
        --mount "type=volume,source=$packages,target=/home/app/.nuget/packages,volume-nocopy" \
        --mount "type=volume,source=$scratch,target=/var/cache/antiphon/nuget-scratch,volume-nocopy" \
        --mount "$work_mount" \
        --mount "type=bind,source=$C849_CLI_DIR,target=/opt/antiphon-cli,readonly" \
        "$image" -c 'dotnet exec /opt/antiphon-cli/Antiphon.Scripts.dll build-slot --label c849-fixture-restore -- /bin/sh "/fixture/race/$1" "/fixture/race/$2" "$3"' \
        sh "$driver" "$project" "$go_deadline"
}

c849_fixture_lock_container() {
    local image="$1" scratch="$2" mode="$3" generation="$4" work_mount
    if [ "${C849_PROBE_TRACK:-}" = 1 ]; then
        C849_PROBE_PID=$BASHPID
    fi
    # NuGet locks $NUGET_SCRATCH/lock/<hash>. The same HOME and NUGET_SCRATCH as the restore
    # containers; without them the holder and waiter each lock a private /tmp.
    c849_fixture_cache_mount_ok "$scratch" nuget-scratch || write_result false CacheVolumeForeign 2
    work_mount="$(c849_fixture_work_mount)" || write_result false FixtureWorkspaceForeign 2
    c849_fixture_launch run --rm --name "c849-${RUN}-lock-$mode-$generation" --network none --user 1654:1654 --entrypoint pwsh \
        -e HOME=/home/app -e NUGET_SCRATCH=/var/cache/antiphon/nuget-scratch \
        --mount "type=volume,source=$scratch,target=/var/cache/antiphon/nuget-scratch,volume-nocopy" \
        --mount "$work_mount" \
        "$image" -NoProfile -File /fixture/race/lock-probe.ps1 -Mode "$mode" -Generation "$generation"
}

# 150 iterations of 0.2s is the 30-second marker bound. Observation is the volume reader,
# so a host file at the same logical path cannot satisfy it.
c849_fixture_wait_file() {
    local path="$1" i
    for i in $(seq 1 150); do
        c849_fixture_volume_test_file "$path" && return 0
        sleep 0.2
    done
    return 1
}

c849_fixture_lock_assert() {
    c849_fixture_volume_test_exists "$1" && { printf 'NuGetLockNotShared\n'; return 2; }
    return 0
}

c849_fixture_race_materialize() {
    local image="$1" name work_mount
    c849_fixture_volume_mkdir /fixture/race/package/lib/net10.0 /fixture/race/package/content \
        /fixture/race/feed /fixture/race/empty /fixture/race/p1 /fixture/race/p2 /fixture/race/p3 \
        || write_result false FixtureRaceWriteFailed 2
    printf '%s\n' '<?xml version="1.0"?><package><metadata><id>C849.Probe</id><version>1.0.0</version><authors>Antiphon</authors><description>Offline fixture</description></metadata></package>' \
        | c849_fixture_volume_write /fixture/race/package/C849.Probe.nuspec \
        || write_result false FixtureRaceWriteFailed 2
    printf '' | c849_fixture_volume_write /fixture/race/package/lib/net10.0/_._ \
        || write_result false FixtureRaceWriteFailed 2
    printf 'C849_PACKAGE_SENTINEL\n' | c849_fixture_volume_write /fixture/race/package/content/probe.txt \
        || write_result false FixtureRaceWriteFailed 2
    c849_fixture_volume_write /fixture/race/make-zip.ps1 <<'PS' || write_result false FixtureRaceWriteFailed 2
param([string]$Source, [string]$Target)
[System.IO.Compression.ZipFile]::CreateFromDirectory($Source, $Target)
PS
    for name in p1 p2 p3; do
        printf '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><NuGetAudit>false</NuGetAudit></PropertyGroup><ItemGroup><PackageReference Include="C849.Probe" Version="1.0.0" /></ItemGroup></Project>\n' \
            | c849_fixture_volume_write "/fixture/race/$name/$name.csproj" \
            || write_result false FixtureRaceWriteFailed 2
    done
    printf '<configuration><packageSources><clear/><add key="fixture" value="/fixture/race/feed"/></packageSources></configuration>\n' \
        | c849_fixture_volume_write /fixture/race/NuGet.Config \
        || write_result false FixtureRaceWriteFailed 2
    printf '<configuration><packageSources><clear/><add key="empty" value="/fixture/race/empty"/></packageSources></configuration>\n' \
        | c849_fixture_volume_write /fixture/race/Offline.Config \
        || write_result false FixtureRaceWriteFailed 2
    c849_fixture_volume_write /fixture/race/driver.sh <<'SH' || write_result false FixtureRaceWriteFailed 2
#!/bin/sh
set -eu
cd "$1"
# $2 is the absolute epoch at which the go file must exist. Exiting makes
# the build-slot command release the lease (unit 68: no pwsh). A missing deadline
# still ends; the probe must not wait forever while it holds a slot.
if [ -n "${2:-}" ]; then
    deadline=$2
else
    deadline=$(( $(date +%s) + 2700 ))
fi
case "$deadline" in
    ''|*[!0-9]*) deadline=$(( $(date +%s) + 2700 )) ;;
esac
: > slot-held
while [ ! -e /fixture/race/go ]; do
    if [ "$(date +%s)" -ge "$deadline" ]; then
        exit 4
    fi
    sleep 0.1
done
: > ready
dotnet restore "$(basename "$1").csproj" --configfile /fixture/race/NuGet.Config --no-http-cache -p:NuGetAudit=false -nodeReuse:false -maxcpucount:1 >/dev/null
SH
    c849_fixture_volume_write /fixture/race/offline.sh <<'SH' || write_result false FixtureRaceWriteFailed 2
#!/bin/sh
set -eu
cd "$1"
dotnet restore p3.csproj --configfile /fixture/race/Offline.Config --no-http-cache -p:NuGetAudit=false -nodeReuse:false -maxcpucount:1 >/dev/null
SH
    # The probe is created before the uid handoff so that ownership change covers it.
    # A root-owned 0644 file remains readable by uid 1654.
    c849_fixture_volume_write /fixture/race/lock-probe.ps1 <<'PS' || write_result false FixtureRaceWriteFailed 2
param([ValidateSet('holder','waiter')][string]$Mode, [string]$Generation)
$assembly = Get-ChildItem /usr/share/dotnet/sdk/*/NuGet.Common.dll | Select-Object -Last 1
if (-not $assembly) { throw 'NuGetLockPrimitiveMissing' }
[void][System.Reflection.Assembly]::LoadFrom($assembly.FullName)
$path = '/var/cache/antiphon/nuget-scratch/' + $Generation + '.lock'
$root = '/fixture/race'
[NuGet.Common.ConcurrencyUtilities]::ExecuteWithFileLocked($path, [Action]{
    [System.IO.File]::WriteAllText("$root/$Generation-$Mode-entered", '1')
    if ($Mode -eq 'holder') {
        $until = [DateTime]::UtcNow.AddSeconds(30)
        while (-not [System.IO.File]::Exists("$root/$Generation-release")) {
            if ([DateTime]::UtcNow -gt $until) { throw 'FixtureLockReleaseTimeout' }
            Start-Sleep -Milliseconds 100
        }
    }
})
PS
    # The deployment host has no pwsh. The admitted image does, and it is the same ZipFile call.
    work_mount="$(c849_fixture_work_mount)" || write_result false FixtureWorkspaceForeign 2
    docker run --rm --network none --user 0:0 --entrypoint pwsh \
        --mount "$work_mount" \
        "$image" -NoProfile -File /fixture/race/make-zip.ps1 /fixture/race/package /fixture/race/feed/C849.Probe.1.0.0.nupkg \
        || write_result false FixturePackageZipFailed 2
    c849_fixture_volume_chown_race || write_result false FixtureRaceWriteFailed 2
}

# 45 minutes matches the build-slot command's --slot-wait-minutes default. A digit-only
# C589_SLOT_WAIT_SECONDS is that gate's own seconds override, so the probe's
# exit 4 and this deadline describe the same wait. The first granted slot stays
# held until the second grant or this deadline. Releasing it to retry would
# drop the grant and reopen the 30-second arrival window, so there is no retry.
c849_fixture_slot_deadline_seconds() {
    case "${C589_SLOT_WAIT_SECONDS:-}" in
        ''|*[!0-9]*) printf '2700' ;;
        *) printf '%s' "$C589_SLOT_WAIT_SECONDS" ;;
    esac
}

c849_fixture_probe_role() {
    case "$1" in
        "c849-${RUN}-restore-p1"|"c849-${RUN}-restore-p2"|"c849-${RUN}-restore-p3"|\
        "c849-${RUN}-lock-holder-shared"|"c849-${RUN}-lock-waiter-shared"|\
        "c849-${RUN}-lock-holder-private"|"c849-${RUN}-lock-waiter-private")
            printf 'consumer' ;;
        *) return 1 ;;
    esac
}

# 0 when this run recorded the id and the live container still carries this
# run's owner, fixture-run and role, and the name matches. Anything else is
# not ours to kill.
c849_fixture_probe_proven() {
    local name="$1" cid="$2" expect owner run role actual
    c849_fixture_probe_name_ok "$name" || return 1
    [[ "$cid" =~ ^[0-9a-f]{64}$ ]] || return 1
    expect="$(c849_fixture_probe_role "$name")" || return 1
    owner="$(docker inspect -f '{{index .Config.Labels "io.antiphon.owner"}}' "$cid" 2>/dev/null)" || return 1
    run="$(docker inspect -f '{{index .Config.Labels "io.antiphon.fixture-run"}}' "$cid" 2>/dev/null)" || return 1
    role="$(docker inspect -f '{{index .Config.Labels "io.antiphon.fixture-role"}}' "$cid" 2>/dev/null)" || return 1
    actual="$(docker inspect -f '{{.Name}}' "$cid" 2>/dev/null)" || return 1
    [ "$owner" = c849-fixture ] && [ "$run" = "$RUN" ] && [ "$role" = "$expect" ] && [ "$actual" = "/$name" ]
}

c849_fixture_note_unproven_probe() {
    local name="$1"
    c849_fixture_probe_name_ok "$name" || return 0
    c849_fixture_write "$CASE_DIR/fixture-cleanup-residue.txt" append printf '%s\n' "$name" || return 2
    c849_fixture_write "$CASE_DIR/fixture-cleanup-ledger.txt" append printf 'foreign: left untouched container %s\n' "$name" || return 2
}

# One line is "pid cid name" or "pid pending name". The lock keeps a publish
# from losing a line that a rewrite is replacing.
c849_fixture_live_lock_file() {
    printf '%s\n' "$CASE_DIR/.fixture-live-probes.lock"
}

c849_fixture_track_probe() {
    local pid="$1" name="$2" file="$CASE_DIR/.fixture-live-probes" line have=0
    case "$pid" in ''|*[!0-9]*) return 0 ;; esac
    c849_fixture_probe_name_ok "$name" || return 0
    [ -L "$file" ] && return 0
    (
        flock -w 60 7 || exit 0
        if [ -f "$file" ] && [ ! -L "$file" ]; then
            while IFS= read -r line || [ -n "${line:-}" ]; do
                case "$line" in
                    "$pid "*) have=1 ;;
                esac
            done < "$file"
        fi
        [ "$have" = 1 ] || printf '%s pending %s\n' "$pid" "$name" >> "$file"
    ) 7>>"$(c849_fixture_live_lock_file)"
}

# Record pid, cid and name only after launch has stored the cid and the labels match.
c849_fixture_publish_live_probe() {
    local name="$1" cid="$2" pid="${C849_PROBE_PID:-}" file="$CASE_DIR/.fixture-live-probes"
    [ -n "$pid" ] || return 0
    case "$pid" in
        ''|*[!0-9]*) return 0 ;;
    esac
    c849_fixture_probe_proven "$name" "$cid" || return 1
    [ -L "$file" ] && return 1
    (
        flock -w 60 7 || exit 1
        local tmp line found=0
        tmp=$(mktemp "$CASE_DIR/.fixture-live.XXXXXX") || exit 1
        if [ -f "$file" ] && [ ! -L "$file" ]; then
            while IFS= read -r line || [ -n "${line:-}" ]; do
                case "$line" in
                    "$pid "*) printf '%s %s %s\n' "$pid" "$cid" "$name" >> "$tmp"; found=1 ;;
                    *) printf '%s\n' "$line" >> "$tmp" ;;
                esac
            done < "$file"
        fi
        [ "$found" = 1 ] || printf '%s %s %s\n' "$pid" "$cid" "$name" >> "$tmp"
        if [ -L "$file" ]; then
            rm -f -- "$tmp"
            exit 1
        fi
        mv -f -- "$tmp" "$file"
    ) 7>>"$(c849_fixture_live_lock_file)"
}

c849_fixture_drop_live_probe() {
    local pid="$1" file="$CASE_DIR/.fixture-live-probes" line kept=0
    case "$pid" in ''|*[!0-9]*) return 0 ;; esac
    [ -f "$file" ] && [ ! -L "$file" ] || return 0
    (
        flock -w 60 7 || exit 0
        [ -f "$file" ] && [ ! -L "$file" ] || exit 0
        local tmp
        tmp=$(mktemp "$CASE_DIR/.fixture-live.XXXXXX") || exit 0
        while IFS= read -r line || [ -n "${line:-}" ]; do
            case "$line" in
                "$pid "*) ;;
                '') ;;
                *) printf '%s\n' "$line" >> "$tmp"; kept=1 ;;
            esac
        done < "$file"
        if [ "$kept" = 1 ]; then
            mv -f -- "$tmp" "$file"
        else
            rm -f -- "$tmp" "$file"
        fi
    ) 7>>"$(c849_fixture_live_lock_file)"
}

c849_fixture_live_line() {
    local pid="$1" file="$CASE_DIR/.fixture-live-probes" line
    [ -f "$file" ] && [ ! -L "$file" ] || return 1
    while IFS= read -r line || [ -n "${line:-}" ]; do
        case "$line" in
            "$pid "*)
                printf '%s\n' "$line"
                return 0
                ;;
        esac
    done < "$file"
    return 1
}

c849_fixture_clear_live_probes() {
    [ -L "$CASE_DIR/.fixture-live-probes" ] && return 0
    rm -f -- "$CASE_DIR/.fixture-live-probes"
}

c849_fixture_probe_name_ok() {
    case "$1" in
        "c849-${RUN}-restore-p1"|"c849-${RUN}-restore-p2"|"c849-${RUN}-restore-p3"|\
        "c849-${RUN}-lock-holder-shared"|"c849-${RUN}-lock-waiter-shared"|\
        "c849-${RUN}-lock-holder-private"|"c849-${RUN}-lock-waiter-private") return 0 ;;
        *) return 1 ;;
    esac
}

# 0 when the pid is gone or is a zombie. A running probe returns 1.
# /proc state is required because kill -0 is true for a zombie and would hide exit 4.
c849_fixture_probe_exited() {
    local pid="$1" line state
    case "$pid" in
        ''|*[!0-9]*) return 0 ;;
    esac
    [ -r "/proc/$pid/stat" ] || return 0
    if ! line=$(cat -- "/proc/$pid/stat" 2>/dev/null); then
        # Gone between the readability test and the read. Any other read error
        # still means the probe has not been shown to have exited.
        [ -e "/proc/$pid" ] || return 0
        return 1
    fi
    state=${line##*) }
    state=${state%% *}
    [ "$state" = Z ]
}

# Signal the probe only while it is still this shell's job, then wait only
# after it has exited. A reused pid is not a job of this shell, so it gets
# neither TERM nor KILL. A live wait is the hang.
c849_fixture_reap_probe() {
    local pid="$1" i
    case "$pid" in
        ''|*[!0-9]*) return 0 ;;
    esac
    if ! c849_fixture_probe_exited "$pid" && c849_fixture_job_pid "$pid"; then
        kill "$pid" 2>/dev/null || true
        if c849_fixture_job_pid "$pid"; then
            kill -9 "$pid" 2>/dev/null || true
        fi
    fi
    if c849_fixture_job_pid "$pid"; then
        i=0
        while [ "$i" -lt 50 ]; do
            c849_fixture_probe_exited "$pid" && break
            i=$((i + 1))
            sleep 0.05
        done
        if c849_fixture_probe_exited "$pid"; then
            wait "$pid" 2>/dev/null || true
        fi
    fi
    c849_fixture_drop_live_probe "$pid"
}

c849_fixture_release_slot_leases() {
    local log lease broker="" url
    # compose_host requires the deploy origin. Tests have no broker and release through the URL.
    if [ -n "${C604_SERVER_ORIGIN:-}" ]; then
        broker="$(compose_host --profile broker ps -q build-slots 2>/dev/null || true)" || broker=""
    fi
    for log in "$SERVER2_ROOT/race-p1.log" "$SERVER2_ROOT/race-p2.log" "$SERVER2_ROOT/race-p3.log" \
        "$SERVER2_ROOT/lock-holder.log" "$SERVER2_ROOT/lock-waiter.log" \
        "$SERVER2_ROOT/private-holder.log" "$SERVER2_ROOT/private-waiter.log"; do
        [ -f "$log" ] && [ ! -L "$log" ] || continue
        while IFS= read -r lease || [ -n "${lease:-}" ]; do
            case "$lease" in
                [0-9a-fA-F][0-9a-fA-F][0-9a-fA-F][0-9a-fA-F][0-9a-fA-F][0-9a-fA-F][0-9a-fA-F][0-9a-fA-F]-[0-9a-fA-F][0-9a-fA-F][0-9a-fA-F][0-9a-fA-F]-[0-9a-fA-F][0-9a-fA-F][0-9a-fA-F][0-9a-fA-F]-[0-9a-fA-F][0-9a-fA-F][0-9a-fA-F][0-9a-fA-F]-[0-9a-fA-F][0-9a-fA-F][0-9a-fA-F][0-9a-fA-F][0-9a-fA-F][0-9a-fA-F][0-9a-fA-F][0-9a-fA-F][0-9a-fA-F][0-9a-fA-F][0-9a-fA-F][0-9a-fA-F]) ;;
                *) continue ;;
            esac
            if [ -n "$broker" ]; then
                docker exec "$broker" curl -fsS -X DELETE --max-time 10 "http://127.0.0.1:8080/build-slots/$lease" >/dev/null 2>&1 || true
            elif [ -n "${ANTIPHON_BUILD_SLOTS_URL:-}" ]; then
                url="${ANTIPHON_BUILD_SLOTS_URL%/}"
                curl -fsS -X DELETE --max-time 10 "$url/$lease" >/dev/null 2>&1 || true
            fi
        done < <(sed -n 's/.*BUILD SLOT granted lease=\([0-9a-fA-F-]\{36\}\).*/\1/p' "$log")
    done
}

c849_fixture_job_pid() {
    local pid="$1" listed
    while IFS= read -r listed || [ -n "${listed:-}" ]; do
        [ "$listed" = "$pid" ] && return 0
    done < <(jobs -pr 2>/dev/null || true)
    return 1
}

# 0 when the line's cid is 64 hex, or the job has exited. Otherwise wait up to
# the bound for publish. Wall clock, same shape as the slot deadline.
c849_fixture_await_live_probe() {
    local pid="$1" seconds="${2:-60}" deadline line cid=""
    deadline=$(( $(date +%s) + seconds ))
    while true; do
        line=$(c849_fixture_live_line "$pid" || true)
        cid=${line#* }
        cid=${cid%% *}
        if [[ "$cid" =~ ^[0-9a-f]{64}$ ]]; then
            return 0
        fi
        if ! c849_fixture_job_pid "$pid" || c849_fixture_probe_exited "$pid"; then
            return 0
        fi
        [ "$(date +%s)" -lt "$deadline" ] || return 0
        sleep 0.05
    done
}

c849_fixture_note_inflight_probe() {
    local name="$1"
    c849_fixture_probe_name_ok "$name" || return 0
    c849_fixture_write "$CASE_DIR/fixture-cleanup-residue.txt" append printf 'unproven in-flight probe %s\n' "$name" || return 2
    c849_fixture_write "$CASE_DIR/fixture-cleanup-ledger.txt" append printf 'unproven in-flight probe %s\n' "$name" || return 2
}

c849_fixture_release_live_probes() {
    local file="$CASE_DIR/.fixture-live-probes" pid cid name line state
    local -a pids=()
    [ -f "$file" ] && [ ! -L "$file" ] || return 0
    while read -r pid cid name || [ -n "${pid:-}" ]; do
        case "${pid:-}" in
            ''|*[!0-9]*) continue ;;
        esac
        pids+=("$pid")
    done < "$file"
    for pid in "${pids[@]}"; do
        c849_fixture_await_live_probe "$pid" 60
        line=$(c849_fixture_live_line "$pid" || true)
        [ -n "$line" ] || continue
        cid=${line#* }
        cid=${cid%% *}
        name=${line##* }
        c849_fixture_probe_name_ok "$name" || continue
        if [[ "$cid" =~ ^[0-9a-f]{64}$ ]] && c849_fixture_probe_proven "$name" "$cid"; then
            docker kill -- "$cid" >/dev/null 2>&1 || true
            docker rm -f -- "$cid" >/dev/null 2>&1 || true
        elif [[ "$cid" =~ ^[0-9a-f]{64}$ ]]; then
            # An exited --rm probe is already absent. That is gone, not foreign.
            state=0
            c849_fixture_resource_state container "$cid" || state=$?
            if [ "$state" != 1 ]; then
                c849_fixture_note_unproven_probe "$name" || true
            fi
        elif c849_fixture_job_pid "$pid" && ! c849_fixture_probe_exited "$pid"; then
            c849_fixture_note_inflight_probe "$name" || true
        fi
        c849_fixture_reap_probe "$pid"
    done
    c849_fixture_release_slot_leases || true
    c849_fixture_clear_live_probes
}

# 0 when both slot-held markers exist. 4 is a slot deadline or probe exit 4.
# 1 is any other probe death. The 30s ready window has not started.
# The bound is wall-clock seconds from date, not loop iterations.
c849_fixture_wait_slot_markers() {
    local left="$1" right="$2" a="$3" b="$4" deadline_at status pid
    deadline_at=$(( $(date +%s) + $(c849_fixture_slot_deadline_seconds) ))
    while [ "$(date +%s)" -lt "$deadline_at" ]; do
        if c849_fixture_volume_test_file "/fixture/race/$left/slot-held" \
            && c849_fixture_volume_test_file "/fixture/race/$right/slot-held"; then
            return 0
        fi
        for pid in "$a" "$b"; do
            if c849_fixture_probe_exited "$pid"; then
                status=0
                wait "$pid" || status=$?
                c849_fixture_drop_live_probe "$pid"
                [ "$status" = 4 ] && return 4
                return 1
            fi
        done
        sleep 0.2
    done
    for pid in "$a" "$b"; do
        if c849_fixture_probe_exited "$pid"; then
            status=0
            wait "$pid" || status=$?
            c849_fixture_drop_live_probe "$pid"
            [ "$status" = 4 ] && return 4
            return 1
        fi
    done
    return 4
}

c849_fixture_on_signal() {
    local sig="${1:-TERM}"
    trap '' INT TERM
    c849_fixture_release_live_probes || true
    # EXIT cannot run again if this signal interrupted its active finalizer.
    # Finalization is idempotent for the ordinary signal -> EXIT path too.
    c849_fixture_finalize || true
    case "$sig" in
        INT) exit 130 ;;
        *) exit 143 ;;
    esac
}

c849_fixture_race_restore_barrier() {
    local image="$1" packages="$2" scratch="$3" a b slot=0
    c849_cli || write_result false FixtureRestoreBarrierFailed 2
    C849_PROBE_TRACK=1 c849_fixture_restore_container "$image" p1 "$packages" "$scratch" driver.sh > "$SERVER2_ROOT/race-p1.log" 2>&1 & a=$!
    c849_fixture_track_probe "$a" "c849-${RUN}-restore-p1"
    C849_PROBE_TRACK=1 c849_fixture_restore_container "$image" p2 "$packages" "$scratch" driver.sh > "$SERVER2_ROOT/race-p2.log" 2>&1 & b=$!
    c849_fixture_track_probe "$b" "c849-${RUN}-restore-p2"
    c849_fixture_wait_slot_markers p1 p2 "$a" "$b" || slot=$?
    if [ "$slot" != 0 ]; then
        c849_fixture_release_live_probes || true
        if [ "$slot" = 4 ]; then
            write_result false FixtureBuildSlotTimeout 2
        fi
        write_result false FixtureRestoreBarrierFailed 2
    fi
    c849_fixture_volume_touch /fixture/race/go || {
        c849_fixture_release_live_probes || true
        write_result false FixtureRestoreBarrierFailed 2
    }
    c849_fixture_wait_file /fixture/race/p1/ready && c849_fixture_wait_file /fixture/race/p2/ready || {
        c849_fixture_release_live_probes || true
        write_result false FixtureRestoreBarrierFailed 2
    }
    local probe_status=0
    wait "$a" || probe_status=$?
    c849_fixture_drop_live_probe "$a"
    if [ "$probe_status" != 0 ]; then
        c849_fixture_release_live_probes || true
        write_result false FixtureConcurrentRestoreFailed 2
    fi
    probe_status=0
    wait "$b" || probe_status=$?
    c849_fixture_drop_live_probe "$b"
    if [ "$probe_status" != 0 ]; then
        c849_fixture_release_live_probes || true
        write_result false FixtureConcurrentRestoreFailed 2
    fi
    c849_fixture_clear_live_probes
}

c849_fixture_race_lock_probe() {
    local image="$1" scratch="$2" private_scratch="$3" holder waiter
    C849_PROBE_TRACK=1 c849_fixture_lock_container "$image" "$scratch" holder shared > "$SERVER2_ROOT/lock-holder.log" 2>&1 & holder=$!
    c849_fixture_track_probe "$holder" "c849-${RUN}-lock-holder-shared"
    c849_fixture_wait_file /fixture/race/shared-holder-entered || write_result false FixtureNuGetLockHolderFailed 2
    C849_PROBE_TRACK=1 c849_fixture_lock_container "$image" "$scratch" waiter shared > "$SERVER2_ROOT/lock-waiter.log" 2>&1 & waiter=$!
    c849_fixture_track_probe "$waiter" "c849-${RUN}-lock-waiter-shared"
    sleep 2
    c849_fixture_lock_assert /fixture/race/shared-waiter-entered || write_result false NuGetLockNotShared 2
    c849_fixture_volume_touch /fixture/race/shared-release || write_result false FixtureNuGetLockProbeFailed 2
    local hold_status=0 wait_status=0
    wait "$holder" || hold_status=$?
    wait "$waiter" || wait_status=$?
    c849_fixture_drop_live_probe "$holder"
    c849_fixture_drop_live_probe "$waiter"
    [ "$hold_status" = 0 ] && [ "$wait_status" = 0 ] && c849_fixture_volume_test_exists /fixture/race/shared-waiter-entered \
        || write_result false FixtureNuGetLockProbeFailed 2
    C849_PROBE_TRACK=1 c849_fixture_lock_container "$image" "$scratch" holder private > "$SERVER2_ROOT/private-holder.log" 2>&1 & holder=$!
    c849_fixture_track_probe "$holder" "c849-${RUN}-lock-holder-private"
    c849_fixture_wait_file /fixture/race/private-holder-entered || write_result false FixtureNuGetLockHolderFailed 2
    C849_PROBE_TRACK=1 c849_fixture_lock_container "$image" "$private_scratch" waiter private > "$SERVER2_ROOT/private-waiter.log" 2>&1 & waiter=$!
    c849_fixture_track_probe "$waiter" "c849-${RUN}-lock-waiter-private"
    c849_fixture_wait_file /fixture/race/private-waiter-entered || write_result false ControlNotSensitive 2
    c849_fixture_control PC-17 NuGetLockNotShared c849_fixture_lock_assert /fixture/race/private-waiter-entered
    c849_fixture_volume_touch /fixture/race/private-release || write_result false FixtureNuGetLockProbeFailed 2
    hold_status=0
    wait_status=0
    wait "$holder" || hold_status=$?
    wait "$waiter" || wait_status=$?
    c849_fixture_drop_live_probe "$holder"
    c849_fixture_drop_live_probe "$waiter"
    [ "$hold_status" = 0 ] && [ "$wait_status" = 0 ] || write_result false FixtureNuGetLockProbeFailed 2
    c849_fixture_clear_live_probes
}

# Exit 4 is the build-slot gate. Any other failure stays the offline diagnosis.
c849_fixture_offline_restore() {
    local image="$1" packages="$2" scratch="$3" code=0
    c849_cli || write_result false FixtureOfflineRestoreFailed 2
    c849_fixture_restore_container "$image" p3 "$packages" "$scratch" offline.sh \
        > "$SERVER2_ROOT/race-offline.log" 2>&1 || code=$?
    if [ "$code" = 4 ]; then
        write_result false FixtureBuildSlotTimeout 2
    fi
    [ "$code" = 0 ] || write_result false FixtureOfflineRestoreFailed 2
}

c849_fixture_nuget_race() {
    local image packages scratch private_scratch name state
    image="$(c849_image)" || {
        if [ "$?" = 11 ]; then write_result false CacheDonorLookupFailed 2; fi
        write_result false CacheHelperImageMissing 2
    }
    packages="c849${RUN}race-packages"
    scratch="c849${RUN}race-scratch"
    private_scratch="c849${RUN}private-scratch"
    for name in "$packages" "$scratch" "$private_scratch"; do
        state=0
        c849_fixture_resource_state volume "$name" || state=$?
        case "$state" in
            0) write_result false FixtureNamespaceOccupied 2 ;;
            1) ;;
            *) write_result false FixtureVolumeInspectFailed 2 ;;
        esac
        printf '%s\n' "$name" >> "$CASE_DIR/.fixture-volumes"
    done
    C849_PACKAGES="$packages"; C849_SCRATCH="$scratch"
    c849_volume "$packages" nuget-packages yes "$image"
    c849_volume "$scratch" nuget-scratch yes "$image"
    C849_SCRATCH="$private_scratch"
    c849_volume "$private_scratch" nuget-scratch yes "$image"
    C849_SCRATCH="$scratch"
    c849_fixture_race_materialize "$image"
    c849_fixture_race_restore_barrier "$image" "$packages" "$scratch"
    c849_fixture_offline_restore "$image" "$packages" "$scratch"
    docker run --rm --network none --user 1654:1654 --entrypoint /bin/sh \
        --mount "type=volume,source=$packages,target=/cache,volume-nocopy" "$image" \
        -c 'test -s /cache/c849.probe/1.0.0/.nupkg.metadata && grep -Fxq C849_PACKAGE_SENTINEL /cache/c849.probe/1.0.0/content/probe.txt' \
        || write_result false FixturePackageIncomplete 2
    c849_fixture_race_lock_probe "$image" "$scratch" "$private_scratch"
    printf 'PASS F-4\n' >> "$CASE_DIR/fixture-groups.txt"
}

c849_fixture_masked_pack() {
    local image="$1" pack="$2" helper="c849-${RUN}-masked" mask="c849${RUN}-mask" code=0 lookup=0
    case "$pack" in
        Microsoft.NETCore.App.Host.linux-x64|Microsoft.NETCore.App.Ref|Microsoft.AspNetCore.App.Ref) ;;
        *) printf 'FixtureMaskTargetInvalid\n'; return 2 ;;
    esac
    c849_fixture_workspace_labels_ok "$mask" mask || { printf 'FixtureWorkspaceForeign\n'; return 2; }
    docker run --rm --network none --user 1654:1654 --entrypoint /bin/sh \
        --mount "type=volume,source=$mask,target=/mask,readonly,volume-nocopy" "$image" \
        -c 'test -z "$(find /mask -mindepth 1 -print -quit)"' || { printf 'FixtureMaskNotEmpty\n'; return 2; }
    c849_fixture_helper_lookup "$helper" || lookup=$?
    [ "$lookup" = 0 ] || { printf 'FixtureNamespaceOccupied\n'; return 2; }
    printf '%s\n' "$helper" >> "$CASE_DIR/.fixture-helpers"
    c849_fixture_launch create --name "$helper" --network antiphon-build-slots --user 1654:1654 --entrypoint sleep \
        --label io.antiphon.owner=c849-fixture --label "io.antiphon.fixture-run=$RUN" --label io.antiphon.fixture-role=masked \
        -e HOME=/home/app -e NUGET_PACKAGES=/home/app/.nuget/packages \
        -e NUGET_SCRATCH=/var/cache/antiphon/nuget-scratch -e NPM_CONFIG_CACHE=/home/app/.npm \
        --mount "type=volume,source=$mask,target=/usr/share/dotnet/packs/$pack/9.0.20,readonly,volume-nocopy" \
        "$image" infinity >/dev/null || return 1
    docker start "$helper" >/dev/null || return 1
    # The masked helper mounts only the mask and gets no CLI: its smoke refuses at the pack check, before build-slot.
    (c849_smoke "$helper" fixture-masked unmounted) >/dev/null 2>&1 || code=$?
    c849_fixture_consumer_release "$helper" >/dev/null || return 1
    [ "$code" -ne 0 ] && grep -Fxq "ImagePackMissing:$pack" "$CASE_DIR/smoke.txt" \
        || { printf 'ControlNotSensitive\n'; return 2; }
    printf 'ImagePackMissing:%s\n' "$pack"; return 2
}

c849_fixture_apphost() {
    local image packages scratch name root helper pack work_mount lookup=0 state
    image="$(c849_image)" || write_result false CacheHelperImageMissing 2
    work_mount="$(c849_fixture_work_mount)" || write_result false FixtureWorkspaceForeign 2
    c849_fixture_cache_mount_ok "$C849_NPM" npm-content || write_result false CacheVolumeForeign 2
    root=/fixture/apphost
    c849_fixture_helper_exec writer /bin/sh -c '
        set -eu
        root="$1"
        mkdir -p "$root/packages/c913.probe/1.0.0" "$root/packages/c913.tools/2.0.0"
        printf "{}\n" > "$root/packages/c913.probe/1.0.0/.nupkg.metadata"
        printf "ordinary-payload\n" > "$root/packages/c913.probe/1.0.0/data"
        printf "{}\n" > "$root/packages/c913.tools/2.0.0/.nupkg.metadata"
        printf "#!/bin/sh\nexit 0\n" > "$root/packages/c913.tools/2.0.0/tool"
        chmod 0751 "$root/packages/c913.tools/2.0.0/tool"
    ' sh "$root" || write_result false FixtureOrdinarySetupFailed 2
    packages="c849${RUN}smoke-packages"; scratch="c849${RUN}smoke-scratch"
    for name in "$packages" "$scratch"; do
        state=0
        c849_fixture_resource_state volume "$name" || state=$?
        case "$state" in
            0) write_result false FixtureNamespaceOccupied 2 ;;
            1) ;;
            *) write_result false FixtureVolumeInspectFailed 2 ;;
        esac
        printf '%s\n' "$name" >> "$CASE_DIR/.fixture-volumes"
    done
    C849_PACKAGES="$packages"; C849_SCRATCH="$scratch"
    c849_volume "$packages" nuget-packages yes "$image"
    c849_volume "$scratch" nuget-scratch yes "$image"
    c849_empty_volume "$packages" "$image" && c849_empty_volume "$scratch" "$image" \
        || write_result false FixtureEmptyPairRequired 2
    helper="c849-${RUN}-apphost"
    c849_fixture_helper_lookup "$helper" || lookup=$?
    [ "$lookup" = 0 ] || write_result false FixtureNamespaceOccupied 2
    printf '%s\n' "$helper" >> "$CASE_DIR/.fixture-helpers"
    c849_cli || write_result false FixtureAppHostStartFailed 2
    c849_fixture_launch create --name "$helper" --network antiphon-build-slots --user 1654:1654 --entrypoint sleep \
        --label io.antiphon.owner=c849-fixture --label "io.antiphon.fixture-run=$RUN" --label io.antiphon.fixture-role=apphost \
        -e HOME=/home/app -e NUGET_PACKAGES=/home/app/.nuget/packages \
        -e NUGET_SCRATCH=/var/cache/antiphon/nuget-scratch -e NPM_CONFIG_CACHE=/home/app/.npm \
        -e ANTIPHON_BUILD_SLOTS_URL=http://build-slots:8080/build-slots \
        --mount "type=volume,source=$packages,target=/home/app/.nuget/packages,volume-nocopy" \
        --mount "type=volume,source=$scratch,target=/var/cache/antiphon/nuget-scratch,volume-nocopy" \
        --mount "type=volume,source=$C849_NPM,target=/home/app/.npm/_cacache,volume-nocopy" \
        --mount "type=bind,source=$C849_CLI_DIR,target=/opt/antiphon-cli,readonly" \
        "$image" infinity >/dev/null || write_result false FixtureAppHostStartFailed 2
    docker start "$helper" >/dev/null || write_result false FixtureAppHostStartFailed 2
    printf '%s\n' "$helper" > "$CASE_DIR/.fixture-apphost"
    c849_smoke "$helper" fixture || write_result false FixtureAppHostSmokeFailed 2
    c849_fixture_consumer_release "$helper" >/dev/null || write_result false FixtureAppHostCleanupFailed 2
    rm -f "$CASE_DIR/.fixture-apphost"
    c849_empty_volume "$packages" "$image" && c849_empty_volume "$scratch" "$image" \
        || write_result false FixtureEmptyPairChanged 2
    for pack in Microsoft.NETCore.App.Host.linux-x64 Microsoft.NETCore.App.Ref Microsoft.AspNetCore.App.Ref; do
        c849_fixture_control PC-18 "ImagePackMissing:$pack" c849_fixture_masked_pack "$image" "$pack"
    done
    # Ordinary bytes, independent of framework availability, feed the retention/prune cases.
    docker run --rm --network none --user 0:0 --entrypoint /bin/sh \
        --mount "${work_mount},readonly" \
        --mount "type=volume,source=$packages,target=/cache,volume-nocopy" "$image" \
        -c 'set -eu; cp -a "$1/." /cache/; chown -R 1654:1654 /cache; chmod 0700 /cache' sh "$root/packages" \
        || write_result false FixtureOrdinaryImportFailed 2
    printf 'PASS F-5\n' >> "$CASE_DIR/fixture-groups.txt"
}

# Seed cache is built on the work volume, then streamed to the donor. Return 3
# is a donor-copy failure. Any earlier failure is cache creation.
c849_fixture_npm_work() {
    local image="$1" donor="$2" work_mount
    work_mount="$(c849_fixture_work_mount)" || return 1
    c849_fixture_volume_mkdir /fixture/npm-work/package /fixture/npm-work/cache || return 1
    printf '{"name":"c849-fixture","version":"1.0.0"}\n' \
        | c849_fixture_volume_write /fixture/npm-work/package/package.json || return 1
    printf 'C849_NPM_SEED\n' \
        | c849_fixture_volume_write /fixture/npm-work/package/sentinel || return 1
    docker exec -u 0:0 "c849-${RUN}-writer" /bin/sh -c \
        'tar -czf "$1" -C "$2" package' sh /fixture/npm-work/package.tgz /fixture/npm-work \
        || return 1
    docker run --rm --network none --user 0:0 --entrypoint npm \
        --mount "$work_mount" "$image" \
        cache add /fixture/npm-work/package.tgz --cache /fixture/npm-work/cache >/dev/null \
        || return 2
    c849_fixture_copy_npm_cache_to_donor "$donor" || return 3
}

# Name and compose project are checked before the cache stream is written.
c849_fixture_copy_npm_cache_to_donor() {
    local donor="$1" name project
    name="$(docker inspect -f '{{.Name}}' "$donor")" || return 1
    [ "$name" = "/c849-${RUN}-donor" ] || return 1
    project="$(docker inspect -f '{{index .Config.Labels "com.docker.compose.project"}}' "$donor")" || return 1
    [ "$project" = "c849${RUN}temp" ] || return 1
    docker exec -u 0:0 "c849-${RUN}-writer" /bin/sh -c 'tar -C "$1" -cf - .' sh /fixture/npm-work/cache/_cacache \
        | docker exec -i -u 0:0 "$donor" /bin/sh -c 'tar -C "$1" -xf -' sh /home/app/.npm/_cacache \
        || return 1
}

c849_fixture_npm_install() {
    local image="$1"
    local cache="$2"
    local project="$3"
    # The log path is assigned after project is local. One local statement would
    # expand project while it is still unset under set -u.
    local output="$SERVER2_ROOT/npm-$project.log"
    local code=0
    local path="/fixture/npm-offline/$project/node_modules/c849-cache-probe/sentinel"
    local work_mount bytes
    work_mount="$(c849_fixture_work_mount)" || return 1
    c849_fixture_cache_mount_ok "$cache" npm-content || return 1
    c849_fixture_launch run --rm --name "c849-${RUN}-npm-$project" --network none --user 1654:1654 \
        --entrypoint /bin/sh -e HOME=/home/app -e NPM_CONFIG_CACHE=/home/app/.npm \
        --mount "$work_mount" \
        --mount "type=volume,source=$cache,target=/home/app/.npm/_cacache,volume-nocopy" \
        "$image" \
        -c 'cd "/fixture/npm-offline/$1"; npm ci --offline --ignore-scripts --no-audit --no-fund' sh "$project" \
        > "$output" 2>&1 || code=$?
    [ "$code" -eq 0 ] || { grep -Fq ENOTCACHED "$output" && { printf 'NpmOfflineCacheMiss\n'; return 2; }; return 1; }
    # Missing is test -f. Exact bytes are a second check. ENOTCACHED is the only
    # stdout that becomes NpmOfflineCacheMiss.
    c849_fixture_volume_test_file "$path" || return 1
    bytes="$(c849_fixture_volume_read "$path")" || return 1
    [ "$bytes" = C849_NPM_OFFLINE ] || return 1
}

c849_fixture_npm() {
    local identity image cache empty_cache network integrity name work_mount state
    image="$(c849_image)" || {
        if [ "$?" = 11 ]; then write_result false CacheDonorLookupFailed 2; fi
        write_result false CacheHelperImageMissing 2
    }
    cache="c849${RUN}npmcache-npm"; empty_cache="c849${RUN}npmempty-npm"
    network="c849-${RUN}-npm"
    for name in "$cache" "$empty_cache"; do
        state=0
        c849_fixture_resource_state volume "$name" || state=$?
        case "$state" in
            0) write_result false FixtureNamespaceOccupied 2 ;;
            1) ;;
            *) write_result false FixtureVolumeInspectFailed 2 ;;
        esac
        printf '%s\n' "$name" >> "$CASE_DIR/.fixture-volumes"
    done
    C849_NPM="$cache"; c849_volume "$cache" npm-content yes "$image"
    C849_NPM="$empty_cache"; c849_volume "$empty_cache" npm-content yes "$image"
    C849_NPM="$cache"
    work_mount="$(c849_fixture_work_mount)" || write_result false FixtureWorkspaceForeign 2
    c849_fixture_volume_mkdir /fixture/npm-offline/package /fixture/npm-offline/b /fixture/npm-offline/b-empty \
        || write_result false FixtureNpmOfflineSetupFailed 2
    printf '{"name":"c849-cache-probe","version":"1.0.0"}\n' \
        | c849_fixture_volume_write /fixture/npm-offline/package/package.json \
        || write_result false FixtureNpmOfflineSetupFailed 2
    printf 'C849_NPM_OFFLINE\n' \
        | c849_fixture_volume_write /fixture/npm-offline/package/sentinel \
        || write_result false FixtureNpmOfflineSetupFailed 2
    docker exec -u 0:0 "c849-${RUN}-writer" /bin/sh -c \
        'tar -czf "$1" -C "$2" package' sh /fixture/npm-offline/pkg.tgz /fixture/npm-offline \
        || write_result false FixtureNpmOfflineSetupFailed 2
    c849_fixture_volume_write /fixture/npm-offline/hash-tarball.ps1 <<'PS' || write_result false FixtureNpmOfflineSetupFailed 2
param([Parameter(Mandatory)][string]$Path)
$bytes = [System.Security.Cryptography.SHA512]::HashData([System.IO.File]::ReadAllBytes($Path))
[Console]::Out.Write([Convert]::ToBase64String($bytes))
PS
    # -File passes the tarball path. -Command would swallow it.
    integrity="$(docker run --rm --network none --user 0:0 --entrypoint pwsh \
        --mount "${work_mount},readonly" \
        "$image" -NoProfile -File /fixture/npm-offline/hash-tarball.ps1 -Path /fixture/npm-offline/pkg.tgz)" \
        || write_result false FixtureNpmIntegrityFailed 2
    c849_fixture_volume_write /fixture/npm-offline/server.js <<'JS' || write_result false FixtureNpmOfflineSetupFailed 2
const http = require('http'); const fs = require('fs');
http.createServer((req, res) => {
  if (req.url !== '/pkg.tgz') { res.writeHead(404); res.end(); return; }
  res.writeHead(200, {'Content-Type': 'application/octet-stream'});
  fs.createReadStream('/fixture/npm-offline/pkg.tgz').pipe(res);
}).listen(8080, '0.0.0.0');
JS
    printf '{"name":"c849-consumer","version":"1.0.0","dependencies":{"c849-cache-probe":"1.0.0"}}\n' \
        | c849_fixture_volume_write /fixture/npm-offline/b/package.json \
        || write_result false FixtureNpmOfflineSetupFailed 2
    printf '{"name":"c849-consumer","version":"1.0.0","lockfileVersion":3,"requires":true,"packages":{"":{"name":"c849-consumer","version":"1.0.0","dependencies":{"c849-cache-probe":"1.0.0"}},"node_modules/c849-cache-probe":{"version":"1.0.0","resolved":"http://c849-npm-http:8080/pkg.tgz","integrity":"sha512-%s"}}}\n' \
        "$integrity" | c849_fixture_volume_write /fixture/npm-offline/b/package-lock.json \
        || write_result false FixtureNpmOfflineSetupFailed 2
    docker exec -u 0:0 "c849-${RUN}-writer" /bin/sh -c 'cp -- "$1" "$2" "$3/"' sh \
        /fixture/npm-offline/b/package.json /fixture/npm-offline/b/package-lock.json /fixture/npm-offline/b-empty \
        || write_result false FixtureNpmOfflineSetupFailed 2
    # Files just written above are root-owned. npm ci and the server run as 1654.
    docker exec -u 0:0 "c849-${RUN}-writer" /bin/sh -c 'chown -R 1654:1654 -- "$1"' sh /fixture/npm-offline \
        || write_result false FixtureNpmOfflineSetupFailed 2
    identity="$(docker network create --label io.antiphon.owner=c849-fixture \
        --label "io.antiphon.fixture-run=$RUN" --label io.antiphon.fixture-role=npm-network "$network")" \
        || write_result false FixtureNpmNetworkFailed 2
    [[ "$identity" =~ ^[0-9a-f]{64}$ ]] || write_result false FixtureNpmNetworkFailed 2
    c849_fixture_network_record "$identity" || write_result false FixtureMetadataWriteRefused 2
    c849_fixture_launch run -d --name "c849-${RUN}-npm-http" --network "$network" --network-alias c849-npm-http \
        --user 1654:1654 --entrypoint node \
        --mount "${work_mount},readonly" "$image" /fixture/npm-offline/server.js >/dev/null \
        || write_result false FixtureNpmServerFailed 2
    printf 'c849-%s-npm-http\n' "$RUN" > "$CASE_DIR/.fixture-npm-server"
    docker run --rm --network "$network" --entrypoint /bin/sh "$image" \
        -c 'for i in $(seq 1 30); do curl -fsS http://c849-npm-http:8080/pkg.tgz -o /dev/null && exit 0; sleep 0.2; done; exit 1' \
        || write_result false FixtureNpmServerNotReady 2
    c849_fixture_launch run --rm --name "c849-${RUN}-npm-fill" --network "$network" --user 1654:1654 \
        --entrypoint npm -e HOME=/home/app -e NPM_CONFIG_CACHE=/home/app/.npm \
        --mount "type=volume,source=$cache,target=/home/app/.npm/_cacache,volume-nocopy" \
        "$image" cache add http://c849-npm-http:8080/pkg.tgz >/dev/null \
        || write_result false FixtureNpmFillFailed 2
    c849_fixture_consumer_release "c849-${RUN}-npm-http" >/dev/null || write_result false FixtureNpmServerCleanupFailed 2
    rm -f "$CASE_DIR/.fixture-npm-server"
    c849_fixture_npm_install "$image" "$cache" b \
        || write_result false FixtureNpmOfflineFailed 2
    c849_fixture_control PC-19 NpmOfflineCacheMiss c849_fixture_npm_install "$image" "$empty_cache" b-empty
    printf 'PASS F-6\n' >> "$CASE_DIR/fixture-groups.txt"
}

# Record project-label volume/network/container names and supplied private volume
# names before teardown; retain earlier producer records even when a later census
# is empty. This helper publishes its metadata through the shared publisher.
c849_fixture_compose_record() {
    local project="$1" record="$CASE_DIR/.fixture-compose-$1" kind listed name rows='' prior
    shift
    C849_COMPOSE_EMPTY_PROJECT=''
    case "$project" in "c849${RUN}main"|"c849${RUN}temp"|"c849${RUN}negative") ;; *) return 2 ;; esac
    prior=''
    if [ -e "$record" ] || [ -L "$record" ]; then
        c849_fixture_metadata_regular "$record" || { c849_fixture_cleanup_unknown compose "$project"; return 2; }
        prior="$(cat -- "$record")" || { c849_fixture_cleanup_unknown compose "$project"; return 2; }
    fi
    for kind in volume network container; do
        case "$kind" in
            volume) listed="$(docker volume ls --filter "label=com.docker.compose.project=$project" --format '{{.Name}}')" ;;
            network) listed="$(docker network ls --filter "label=com.docker.compose.project=$project" --format '{{.Name}}')" ;;
            container) listed="$(docker ps -a --filter "label=com.docker.compose.project=$project" --format '{{.Names}}')" ;;
        esac || { c849_fixture_cleanup_unknown compose "$project"; return 2; }
        while IFS= read -r name; do
            [ -n "$name" ] || continue
            [[ "$name" =~ ^[a-zA-Z0-9][a-zA-Z0-9_.-]*$ ]] || { c849_fixture_cleanup_unknown compose "$project"; return 2; }
            rows+="$kind $name"$'\n'
        done <<< "$listed"
    done
    # Private volume names are known by the producer even if already absent.
    for name in "$@"; do rows+="volume $name"$'\n'; done
    if [ -n "$prior" ]; then rows="$prior"$'\n'"$rows"; fi
    if [ -z "$rows" ]; then C849_COMPOSE_EMPTY_PROJECT="$project"; return 0; fi
    rows="$(printf '%s' "$rows" | sort -u)" || return 2
    c849_fixture_write "$record" reset printf '%s\n' "$rows" || { c849_fixture_cleanup_unknown compose "$project"; return 2; }
}

# A successful list omission or the exact S7 missing-resource response confirms
# absence. Failed/ambiguous observations retain each name independently.
c849_fixture_compose_confirm() {
    local project="$1" record="$CASE_DIR/.fixture-compose-$1" kind name extra listed state list_code rows resource_kind
    [ "${C849_COMPOSE_EMPTY_PROJECT:-}" != "$project" ] || return 0
    c849_fixture_metadata_regular "$record" || { c849_fixture_cleanup_unknown compose "$project"; return 2; }
    rows="$(cat -- "$record")" || return 2
    while read -r resource_kind name extra; do
        [ -n "$resource_kind" ] || continue
        case "$resource_kind" in volume|network|container) ;; *) c849_fixture_cleanup_unknown compose "$project"; return 2 ;; esac
        [ -z "$extra" ] && [[ "$name" =~ ^[a-zA-Z0-9][a-zA-Z0-9_.-]*$ ]] || { c849_fixture_cleanup_unknown compose "$project"; return 2; }
    done <<< "$rows"
    for kind in volume network container; do
        list_code=0
        case "$kind" in
            volume) listed="$(docker volume ls --format '{{.Name}}' 2>/dev/null)" || list_code=$? ;;
            network) listed="$(docker network ls --format '{{.Name}}' 2>/dev/null)" || list_code=$? ;;
            container) listed="$(docker ps -a --format '{{.Names}}' 2>/dev/null)" || list_code=$? ;;
        esac
        while read -r resource_kind name extra; do
            [ "$resource_kind" = "$kind" ] || continue
            [ -z "$extra" ] && [[ "$name" =~ ^[a-zA-Z0-9][a-zA-Z0-9_.-]*$ ]] || { c849_fixture_cleanup_unknown compose "$project"; return 2; }
            state=0
            if [ "$list_code" = 0 ] && ! grep -Fxq -- "$name" <<< "$listed"; then
                state=1
            else
                c849_fixture_resource_state "$kind" "$name" || state=$?
            fi
            case "$state" in
                1) c849_fixture_write "$CASE_DIR/fixture-cleanup-ledger.txt" append printf 'confirmed-absent %s %s\n' "$kind" "$name" || return 2 ;;
                *) c849_fixture_cleanup_unknown "$kind" "$name" || return 2 ;;
            esac
        done <<< "$rows"
    done
}

c849_fixture_nonexternal_loss() {
    local root="$SERVER2_ROOT/compose-retention" project="c849${RUN}negative" volume state=0
    docker compose -p "$project" -f "$root/negative.yml" up -d >/dev/null || return 1
    volume="${project}_cache"
    c849_fixture_compose_record "$project" "${project}_cache" || return 2
    docker compose -p "$project" -f "$root/negative.yml" down >/dev/null || return 1
    docker compose -p "$project" -f "$root/negative.yml" down -v >/dev/null || return 1
    c849_fixture_resource_state volume "$volume" || state=$?
    case "$state" in
        0) return 1 ;;
        1) printf 'ExternalCacheLost\n'; return 2 ;;
        *) printf 'FixtureVolumeInspectFailed\n'; return 2 ;;
    esac
}

c849_fixture_retention() {
    local image root main temp name volume target state
    image="$(c849_image)" || {
        if [ "$?" = 11 ]; then write_result false CacheDonorLookupFailed 2; fi
        write_result false CacheHelperImageMissing 2
    }
    root="$SERVER2_ROOT/compose-retention"
    main="c849${RUN}main"; temp="c849${RUN}temp"
    mkdir -p "$root"
    cat > "$root/shared.yml" <<EOF
services:
  probe:
    image: $image
    user: "1654:1654"
    entrypoint: ["sleep", "infinity"]
    volumes:
      - type: volume
        source: packages
        target: /home/app/.nuget/packages
        volume:
          nocopy: true
      - type: volume
        source: scratch
        target: /var/cache/antiphon/nuget-scratch
        volume:
          nocopy: true
      - type: volume
        source: npm
        target: /home/app/.npm/_cacache
        volume:
          nocopy: true
      - runner-tmp:/tmp
      - work:/work
      - runner-state:/state
      - dind-data:/var/lib/docker
volumes:
  packages: {external: true, name: $C849_PACKAGES}
  scratch: {external: true, name: $C849_SCRATCH}
  npm: {external: true, name: $C849_NPM}
  runner-tmp: {}
  work: {}
  runner-state: {}
  dind-data: {}
EOF
    # A separate project has its own non-external cache and no surviving
    # consumer. The negative control must observe its deletion on down -v.
    cat > "$root/negative.yml" <<EOF
services:
  probe:
    image: $image
    entrypoint: ["sleep", "infinity"]
    volumes:
      - cache:/cache
volumes:
  cache: {}
EOF
    docker compose -p "$main" -f "$root/shared.yml" up -d >/dev/null \
        || write_result false FixtureMainComposeFailed 2
    docker compose -p "$temp" -f "$root/shared.yml" up -d >/dev/null \
        || write_result false FixtureTempComposeFailed 2
    for name in "$main" "$temp"; do
        docker compose -p "$name" -f "$root/shared.yml" exec -T probe /bin/sh -c \
            'test "$(stat -c %a /tmp)" = 1777' \
            || write_result false FixtureTmpModeInvalid 2
    done
    for volume in "$C849_PACKAGES" "$C849_SCRATCH" "$C849_NPM"; do
        case "$volume" in
            "$C849_PACKAGES") target=/home/app/.nuget/packages ;;
            "$C849_SCRATCH") target=/var/cache/antiphon/nuget-scratch ;;
            "$C849_NPM") target=/home/app/.npm/_cacache ;;
        esac
        docker compose -p "$temp" -f "$root/shared.yml" exec -T probe /bin/sh -c \
            'printf "retained\n" > "$1/retention-sentinel"' sh "$target" \
            || write_result false FixtureRetentionWriteFailed 2
    done
    docker compose -p "$temp" -f "$root/shared.yml" up -d --force-recreate >/dev/null \
        || write_result false FixtureTempRecreateFailed 2
    c849_fixture_compose_record "$temp" "${temp}_runner-tmp" "${temp}_work" "${temp}_runner-state" "${temp}_dind-data" \
        || write_result false FixtureComposeIdentityUnknown 2
    docker compose -p "$temp" -f "$root/shared.yml" down -v >/dev/null \
        || write_result false FixtureTempDownFailed 2
    for volume in "$C849_PACKAGES" "$C849_SCRATCH" "$C849_NPM"; do
        state=0
        c849_fixture_resource_state volume "$volume" || state=$?
        case "$state" in
            0) ;;
            1) write_result false FixtureExternalCacheLost 2 ;;
            *) write_result false FixtureVolumeInspectFailed 2 ;;
        esac
    done
    docker compose -p "$main" -f "$root/shared.yml" exec -T probe /bin/sh -c \
        'test "$(cat /home/app/.nuget/packages/retention-sentinel)" = retained && test "$(cat /var/cache/antiphon/nuget-scratch/retention-sentinel)" = retained && test "$(cat /home/app/.npm/_cacache/retention-sentinel)" = retained && test "$(stat -c %a /tmp)" = 1777' \
        || write_result false FixtureRetentionReadFailed 2
    for volume in runner-tmp work runner-state dind-data; do
        state=0
        c849_fixture_resource_state volume "${temp}_$volume" || state=$?
        case "$state" in
            1) ;;
            0) write_result false FixtureTempPrivateVolumeRetained 2 ;;
            *) write_result false FixtureVolumeInspectFailed 2 ;;
        esac
        state=0
        c849_fixture_resource_state volume "${main}_$volume" || state=$?
        case "$state" in
            0) ;;
            1) write_result false FixtureMainPrivateVolumeLost 2 ;;
            *) write_result false FixtureVolumeInspectFailed 2 ;;
        esac
    done
    c849_fixture_control PC-20 ExternalCacheLost c849_fixture_nonexternal_loss
    c849_fixture_compose_record "$main" "${main}_runner-tmp" "${main}_work" "${main}_runner-state" "${main}_dind-data" \
        || write_result false FixtureComposeIdentityUnknown 2
    docker compose -p "$main" -f "$root/shared.yml" down -v >/dev/null \
        || write_result false FixtureMainDownFailed 2
    printf 'PASS F-7\n' >> "$CASE_DIR/fixture-groups.txt"
}

# Refill reads the offline tarball from the work volume. Checkout script binds stay below.
c849_fixture_refill_tarball() {
    local image="$1" work_mount
    c849_fixture_cache_mount_ok "$C849_NPM" npm-content || return 1
    work_mount="$(c849_fixture_work_mount)" || return 1
    docker run --rm --network none --user 1654:1654 --entrypoint npm \
        -e HOME=/home/app -e NPM_CONFIG_CACHE=/home/app/.npm \
        --mount "${work_mount},readonly" \
        --mount "type=volume,source=$C849_NPM,target=/home/app/.npm/_cacache,volume-nocopy" \
        "$image" cache add /fixture/npm-offline/pkg.tgz
}

c849_fixture_refill() {
    local image="$1" helper="c849-${RUN}-prune-smoke"
    c849_fixture_refill_tarball "$image" >/dev/null \
        || write_result false CacheRefillFailed 2
    c849_cli || write_result false CacheRefillProbeStartFailed 2
    c849_fixture_launch run -d --name "$helper" --network antiphon-build-slots --user 1654:1654 --entrypoint sleep \
        -e HOME=/home/app -e NUGET_PACKAGES=/home/app/.nuget/packages \
        -e NUGET_SCRATCH=/var/cache/antiphon/nuget-scratch -e NPM_CONFIG_CACHE=/home/app/.npm \
        -e ANTIPHON_BUILD_SLOTS_URL=http://build-slots:8080/build-slots \
        --mount "type=volume,source=$C849_PACKAGES,target=/home/app/.nuget/packages,volume-nocopy" \
        --mount "type=volume,source=$C849_SCRATCH,target=/var/cache/antiphon/nuget-scratch,volume-nocopy" \
        --mount "type=volume,source=$C849_NPM,target=/home/app/.npm/_cacache,volume-nocopy" \
        --mount "type=bind,source=$C849_CLI_DIR,target=/opt/antiphon-cli,readonly" \
        "$image" infinity >/dev/null || write_result false CacheRefillProbeStartFailed 2
    printf '%s\n' "$helper" > "$CASE_DIR/.fixture-prune-smoke"
    c849_smoke "$helper" fixture-prune
    c849_fixture_consumer_release "$helper" >/dev/null || write_result false CacheRefillProbeCleanupFailed 2
    rm -f "$CASE_DIR/.fixture-prune-smoke"
}

c849_fixture_prune_case() {
    local output="$CASE_DIR/.fixture-prune-control" code=0
    ( write_result() { printf '%s\n' "$2"; exit "$3"; }; c849_prune ) > "$output" 2>&1 || code=$?
    [ "$code" -eq 0 ] || { cat "$output"; return "$code"; }
}

# CARD-1194. Field 5 of one observe line is measured bytes. Scale by 5/4 for the
# fixture budget in base 10, so a leading zero is decimal (010 -> 12, 08 -> 10).
# An empty, non-integer, negative, or diagnosis field is a refusal. A digit field
# longer than 15 digits is refused before the multiply as a conservative bound, so
# 10#$bytes * 5 stays far below the signed 64-bit maximum. A 15-digit value times
# 5 is below 5 x 10^15, well under 9.2 x 10^18. Values of 16 to 18 digits would
# still fit and are refused anyway, because a measured volume size that large
# indicates a bad observation.
c849_fixture_scale_budget() {
    local name="$1" role="$2" line="$3" bytes
    bytes="$(printf '%s\n' "$line" | awk 'NR==1 { print $5 }')"
    if [[ ! "$bytes" =~ ^[0-9]+$ ]]; then
        printf 'FixtureBudgetObservationInvalid name=%s role=%s bytes=%s line=%s\n' \
            "$name" "$role" "${bytes:-empty}" "${line:-empty}"
        return 2
    fi
    if [ "${#bytes}" -gt 15 ]; then
        printf 'FixtureBudgetObservationTooLong name=%s role=%s bytes=%s line=%s\n' \
            "$name" "$role" "$bytes" "${line:-empty}"
        return 2
    fi
    printf '%s\n' "$((10#$bytes * 5 / 4))"
}

# Observe in this shell. A command substitution swallows write_result's exit, awk
# then sees an empty field, and the fixture trap reports UnhandledExit.
c849_fixture_assign_budget() {
    local dest="$1" name="$2" role="$3" fallback="$4" outfile line scaled status=0
    outfile="$CASE_DIR/.fixture-budget-$role"
    c1008_capture_json "$outfile" c849_observe_volume "$name" "$role" "$fallback"
    line="$(cat "$outfile")"
    scaled="$(c849_fixture_scale_budget "$name" "$role" "$line")" || status=$?
    [ "$status" -eq 0 ] || write_result false "${scaled:-FixtureBudgetObservationInvalid name=$name role=$role line=${line:-empty}}" 2
    printf -v "$dest" '%s' "$scaled"
}

c849_fixture_recovery_copy() {
    local image="$1" recovery="$2" work_mount
    c849_fixture_cache_mount_ok "$C849_PACKAGES" nuget-packages || return 2
    work_mount="$(c849_fixture_work_mount)" || return 2
    docker run --rm --network none --user 0:0 --entrypoint /bin/sh \
        --mount "$work_mount" \
        --mount "type=volume,source=$C849_PACKAGES,target=/source,readonly,volume-nocopy" "$image" \
        -c 'cp -a /source/. "$1/packages/"' sh "$recovery"
}

c849_fixture_prune() {
    local image recovery payload image_id name path mode bytes budget source_root
    image="$(c849_image)" || {
        if [ "$?" = 11 ]; then write_result false CacheDonorLookupFailed 2; fi
        write_result false CacheHelperImageMissing 2
    }
    C849_PACKAGES="c849${RUN}smoke-packages"
    C849_SCRATCH="c849${RUN}smoke-scratch"
    C849_NPM="c849${RUN}npmcache-npm"
    C849_READY="$SERVER2_ROOT/cache/fixture-prune-ready"
    recovery="$(c849_payload_root)/recovery-$RUN-prune"
    c849_payload_fs writer '[ ! -e "$1" ] && [ ! -L "$1" ] && mkdir -p "$1/packages" "$1/npm"' bash "$recovery" \
        || write_result false CacheRecoveryExists 2
    c849_fixture_recovery_copy "$image" "$recovery" || write_result false CacheRecoveryMissing 2
    c849_payload_fs writer 'printf npm-content > "$1/npm/fixture-content"' bash "$recovery" || write_result false CacheRecoveryMissing 2
    c849_payload_call writer c849_manifest_write "$recovery" "$recovery/recovery.manifest" || write_result false CacheManifestFailed 2
    payload="$(c849_payload_fs reader 'sha256sum "$1"' bash "$recovery/recovery.manifest")" \
        || write_result false CacheSeedMarkerInvalid 2
    payload="${payload%% *}"
    [[ "$payload" =~ ^[0-9a-f]{64}$ ]] || write_result false CacheSeedMarkerInvalid 2
    image_id="$(docker image inspect -f '{{.Id}}' "$image")" || write_result false CacheRecoveryImageMissing 2
    printf 'schema=3\nkind=full\nsource-sha=%s\nimage=%s\ndonor-type=saved-directory\ndonor=saved\ntime=%s\npackages=%s\nscratch=%s\nnpm=%s\npackage-bytes=0\nnpm-bytes=0\nrecovery=%s\nmanifest-sha256=%s\n' \
        "$SHA" "$image_id" "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$C849_PACKAGES" "$C849_SCRATCH" "$C849_NPM" "$recovery" "$payload" > "$C849_READY"
    printf 'runners=idle processes=0 leases=0\n' > "$SERVER2_ROOT/fixture-consumers.txt"
    c849_fixture_assign_budget C849_FIXTURE_PACKAGES_BUDGET "$C849_PACKAGES" nuget-packages 10737418240
    c849_fixture_assign_budget C849_FIXTURE_SCRATCH_BUDGET "$C849_SCRATCH" nuget-scratch 268435456
    c849_fixture_assign_budget C849_FIXTURE_NPM_BUDGET "$C849_NPM" npm-content 4294967296
    [ "$C849_FIXTURE_PACKAGES_BUDGET" -gt 0 ] && [ "$C849_FIXTURE_NPM_BUDGET" -gt 0 ] \
        || write_result false FixtureBudgetInvalid 2
    c849_fixture_inner prune-preview c849_preview \
        || write_result false FixturePrunePreviewFailed 2
    C590_PREVIEW_RUN="$RUN"
    printf 'runners=busy processes=0 leases=0\n' > "$SERVER2_ROOT/fixture-consumers.txt"
    c849_fixture_control PC-21 CacheConsumersBusy c849_fixture_prune_case
    printf 'runners=idle processes=0 leases=0\n' > "$SERVER2_ROOT/fixture-consumers.txt"
    source_root="$SERVER2_ROOT/cache/previews/$RUN/preview.txt"
    cp "$source_root" "$SERVER2_ROOT/preview-backup.txt"
    sed -i 's/^source-sha=.*/source-sha=0000000000000000000000000000000000000000/' "$source_root"
    c849_fixture_control PC-22 CachePreviewStale c849_fixture_prune_case
    cp "$SERVER2_ROOT/preview-backup.txt" "$source_root"
    c849_fixture_control PC-23 CacheTargetInvalid c849_prune_validate_tree '' ''
    cp "$SERVER2_ROOT/cache/previews/$RUN/volumes.txt" "$SERVER2_ROOT/volumes-backup.txt"
    C849_FIXTURE_PACKAGES_BUDGET=1
    c849_fixture_control PC-24 CacheBudgetExceeded c849_budget_gate
    C849_FIXTURE_PACKAGES_BUDGET="$(awk '$2=="nuget-packages" {print $6}' "$SERVER2_ROOT/volumes-backup.txt")"
    c849_payload_fs writer 'mv "$1" "$2"' bash "$recovery" "$recovery.missing" || write_result false FixtureControlSetupFailed 2
    c849_fixture_control PC-25 CacheRecoveryMissing c849_fixture_prune_case
    c849_payload_fs writer 'mv "$1" "$2"' bash "$recovery.missing" "$recovery" || write_result false FixtureControlSetupFailed 2
    c849_fixture_inner prune-apply c849_prune \
        || write_result false FixturePruneApplyFailed 2
    [ -s "$CASE_DIR/prune.txt" ] && [ -s "$CASE_DIR/smoke-summary.txt" ] \
        || write_result false FixturePruneReceiptMissing 2
    printf 'PASS F-8\n' >> "$CASE_DIR/fixture-groups.txt"
}

c849_fixture_warm_probe() {
    local image="$1"
    local packages="$2"
    local scratch="$3"
    local kind="$4"
    local code=0
    local output="$SERVER2_ROOT/warm-$kind.txt"
    c849_cli || { printf 'ControlNotSensitive\n'; return 2; }
    docker run --rm --network antiphon-build-slots --user 1654:1654 --entrypoint /bin/bash \
        -e ANTIPHON_BUILD_SLOTS_URL=http://build-slots:8080/build-slots \
        --tmpfs /c660-home:exec,uid=1654,gid=1654,mode=0700 \
        --mount "type=volume,source=$packages,target=/home/app/.nuget/packages,volume-nocopy" \
        --mount "type=volume,source=$scratch,target=/var/cache/antiphon/nuget-scratch,volume-nocopy" \
        --mount "type=bind,source=$CHECKOUT/docker/session-runner-grok/verify-codex-image.sh,target=/probe.sh,readonly" \
        --mount "type=bind,source=$C849_CLI_DIR,target=/opt/antiphon-cli,readonly" \
        "$image" -c 'set -u; case "$1" in packages) p=/home/app/.nuget/packages;; scratch) p=/var/cache/antiphon/nuget-scratch;; home) p=/c660-home;; *) exit 2;; esac; printf warm > "$p/.warm"; code=0; dotnet exec /opt/antiphon-cli/Antiphon.Scripts.dll build-slot --label c913-warm-control -- /bin/bash /probe.sh net9-offline || code=$?; rm -f "$p/.warm"; exit "$code"' bash "$kind" \
        > "$output" 2>&1 || code=$?
    [ "$code" = 1 ] && grep -Eq "^C660_ROW net9-offline fail NuGet $kind( cache)? is not empty$" "$output" \
        || { printf 'ControlNotSensitive\n'; return 2; }
    printf 'WarmCacheRefused:%s\n' "$kind"; return 2
}

c849_fixture_inventory_fault() (
    local fault="$1"
    TEMP_PROJECT=antiphon-runner-temp
    docker() {
        case "$1:${2:-}" in
            ps:*) [ "$fault" != census ] || return 1
                if [[ "$*" == *"project=$TEMP_PROJECT"* ]]; then
                    if [[ "$*" != *'service=session-runner'* ]]; then
                        case "$fault" in
                            hold-census) return 1 ;;
                            hold-partial-census) printf '%064d\n' 2; return 1 ;;
                            hold-stopped-container) printf '%064d\n' 2 ;;
                        esac
                    fi
                else printf '%064d\n' 1; fi ;;
            inspect:*) [ "$fault" != inspect ] || return 1
                case "$3" in *'.Image'*) printf 'sha256:%064d\n' 1;; *'.State.Running'*) echo false;; *'.Mounts'*) :;; *) return 1;; esac ;;
            *) return 1 ;;
        esac
    }
    c849_status_body() {
        local change='.'
        if [ "$1" = server2-temp ] && [[ "$fault" == hold* ]]; then
            case "$fault" in
                hold) change='.runnerSessions=0' ;;
                hold-live) change='.available=true' ;;
                hold-eligible) change='.dispatchEligible=true' ;;
                hold-accepting) change='.acceptingNewWork=true' ;;
                hold-sessions) change='.sessions=1' ;;
                hold-queued) change='.queuedTasks=1' ;;
                hold-runner) change='.runnerSessions=1' ;;
                hold-unknown) change='.sessions=null' ;;
                hold-routing) change='.redirectTo="other"' ;;
                hold-drain) change='.draining=false' ;;
                hold-retirement) change='.retireWhenIdle=true' ;;
            esac
            printf '%s' '{"sessions":0,"queuedTasks":0,"runnerSessions":null,"available":false,"dispatchEligible":false,"acceptingNewWork":false,"draining":true,"redirectTo":"server2","retireWhenIdle":false,"retiredAt":null}' | jq "$change"
            return
        fi
        printf '{"sessions":0,"queuedTasks":0,"runnerSessions":0,"available":false,"dispatchEligible":false,"acceptingNewWork":false,"draining":true,"redirectTo":"server2","retireWhenIdle":true'
        if [ "$fault" != status ]; then printf ',"retiredAt":"2026-10-04T00:00:00Z"'; fi
        printf '}\n'
    }
    write_result() { printf '%s\n' "$2"; exit "$3"; }
    case_runner_cache_inventory
)

c849_fixture_inventory_controls() {
    local kind
    c849_fixture_control PC-31 CacheInventoryLookupFailed c849_fixture_inventory_fault census
    c849_fixture_control PC-31 CacheInventoryLookupFailed c849_fixture_inventory_fault inspect
    c849_fixture_control PC-31 CacheInventoryStatusInvalid c849_fixture_inventory_fault status
    ( c849_fixture_inventory_fault hold ) >/dev/null || write_result false FixtureInventoryHoldFailed 2
    ( c849_fixture_inventory_fault hold-null ) >/dev/null || write_result false FixtureInventoryHoldFailed 2
    for kind in live eligible accepting sessions queued runner routing drain retirement stopped-container; do
        c849_fixture_control PC-31 CacheInventoryRunnerMissing c849_fixture_inventory_fault "hold-$kind"
    done
    c849_fixture_control PC-31 CacheInventoryStatusInvalid c849_fixture_inventory_fault hold-unknown
    c849_fixture_control PC-31 CacheInventoryLookupFailed c849_fixture_inventory_fault hold-census
    c849_fixture_control PC-31 CacheInventoryLookupFailed c849_fixture_inventory_fault hold-partial-census
}

c849_fixture_cleanup_scope() (
    local acquired_case="$CASE_DIR" trace="$SERVER2_ROOT/cleanup-trace"
    CASE_DIR="$SERVER2_ROOT/cleanup-control"
    mkdir -m 0700 -- "$CASE_DIR" || return 1
    c849_fixture_case_bind || return 2
    c849_fixture_write "$CASE_DIR/.fixture-volumes" create cat -- "$acquired_case/.fixture-volumes" || return 2
    c849_fixture_write "$CASE_DIR/.fixture-volumes" append printf 'c849foreign-packages\n' || return 2
    : > "$trace"
    docker() { printf '%s\n' "$*" >> "$trace"; }
    c849_fixture_cleanup
    if grep -Fq c849foreign-packages "$trace"; then printf 'ControlNotSensitive\n'; return 2; fi
    printf 'FixtureCleanupScopeHeld\n'; return 2
)

c849_fixture_contract_controls() {
    local image old_packages="$C849_PACKAGES" old_scratch="$C849_SCRATCH" recovery expected file saved kind name state
    image="$(c849_image)" || write_result false CacheHelperImageMissing 2
    C849_PACKAGES="c849${RUN}warm-packages"; C849_SCRATCH="c849${RUN}warm-scratch"
    for name in "$C849_PACKAGES" "$C849_SCRATCH"; do
        state=0
        c849_fixture_resource_state volume "$name" || state=$?
        case "$state" in
            0) write_result false FixtureNamespaceOccupied 2 ;;
            1) ;;
            *) write_result false FixtureVolumeInspectFailed 2 ;;
        esac
        printf '%s\n' "$name" >> "$CASE_DIR/.fixture-volumes"
    done
    c849_volume "$C849_PACKAGES" nuget-packages yes "$image"
    c849_volume "$C849_SCRATCH" nuget-scratch yes "$image"
    for kind in packages scratch home; do
        c849_fixture_control PC-27 "WarmCacheRefused:$kind" c849_fixture_warm_probe "$image" "$C849_PACKAGES" "$C849_SCRATCH" "$kind"
    done
    C849_PACKAGES="$old_packages"; C849_SCRATCH="$old_scratch"
    recovery="$(sed -n 's/^recovery=//p' "$C849_READY")"
    expected="$(sed -n 's/^manifest-sha256=//p' "$C849_READY")"
    # The retained private fixture tree is restored byte-for-byte after each bad input.
    for kind in package npm executable manifest; do
        case "$kind" in
            package) file="$recovery/packages/c913.probe/1.0.0/data" ;;
            npm) file="$recovery/npm/fixture-content" ;;
            executable) file="$recovery/packages/c913.tools/2.0.0/tool" ;;
            manifest) file="$recovery/recovery.manifest" ;;
        esac
        saved="$(c849_payload_root)/control-backup"
        c849_payload_fs writer 'cp -p "$1" "$2"' bash "$file" "$saved" || write_result false FixtureControlSetupFailed 2
        c849_payload_fs writer 'if [ "$1" = executable ]; then chmod 0600 "$2"; else printf changed >> "$2"; fi' bash "$kind" "$file" || write_result false FixtureControlSetupFailed 2
        c849_fixture_control PC-28 CacheRecoveryChanged c849_recovery_check "$recovery" "$expected"
        c849_payload_fs writer 'cp -p "$1" "$2"' bash "$saved" "$file" || write_result false FixtureControlSetupFailed 2
    done
    c849_payload_fs writer 'mv "$1" "$2"' bash "$recovery" "$recovery.missing" || write_result false FixtureControlSetupFailed 2
    c849_fixture_control PC-29 CacheRecoveryMissing c849_recovery_check "$recovery" "$expected"
    c849_payload_fs writer 'mv "$1" "$2"' bash "$recovery.missing" "$recovery" || write_result false FixtureControlSetupFailed 2
    c849_payload_fs writer 'mv "$1" "$2"' bash "$recovery/recovery.manifest" "$recovery/manifest.missing" || write_result false FixtureControlSetupFailed 2
    c849_fixture_control PC-29 CacheRecoveryMissing c849_recovery_check "$recovery" "$expected"
    c849_payload_fs writer 'mv "$1" "$2"' bash "$recovery/manifest.missing" "$recovery/recovery.manifest" || write_result false FixtureControlSetupFailed 2
    cp "$C849_READY" "$SERVER2_ROOT/marker-backup"
    printf 'payload-sha256=%064d\n' 0 >> "$C849_READY"
    c849_fixture_control PC-30 CacheSeedMarkerInvalid c849_require_ready allow-cold
    printf 'schema=2\nkind=cold\ncold=true\nsource-sha=%s\nimage=%s\npackages=%s\nscratch=%s\nnpm=%s\nmanifest-sha256=%064d\n' \
        "$SHA" "$image" "$C849_PACKAGES" "$C849_SCRATCH" "$C849_NPM" 0 > "$C849_READY"
    c849_fixture_control PC-30 CacheSeedMarkerInvalid c849_require_ready allow-cold
    cp "$SERVER2_ROOT/marker-backup" "$C849_READY"
    c849_fixture_inventory_controls
    c849_fixture_control PC-32 FixtureCleanupScopeHeld c849_fixture_cleanup_scope
}

c849_fixture_roster() {
    local family count ordinal expected="$SERVER2_ROOT/expected-variants.txt"
    : > "$expected"
    for family in $(seq -w 1 32); do
        count=1
        case "$family" in 13|14|29|30) count=2 ;; 15|18|27) count=3 ;; 28) count=4 ;; 31) count=16 ;; esac
        for ordinal in $(seq 1 "$count"); do printf 'PC-%s.%02d\n' "$family" "$ordinal" >> "$expected"; done
    done
    cmp -s <(sort "$expected") <(cut -d' ' -f1 "$CASE_DIR/fixture-control-variants.txt" | sort) \
        || write_result false FixtureRosterIncomplete 2
    cmp -s <(seq -w 1 32 | sed 's/^/PC-/') <(awk '{print $2}' "$CASE_DIR/fixture-controls.txt" | sort) \
        || write_result false FixtureRosterIncomplete 2
    cmp -s <(seq 1 9 | sed 's/^/PASS F-/') <(sort "$CASE_DIR/fixture-groups.txt") \
        || write_result false FixtureRosterIncomplete 2
}

c849_fixture_receipt() {
    local line key value source="$1" output="$2"
    : > "$output"
    while IFS= read -r line; do
        key="${line%%=*}"; value="${line#*=}"
        case "$key" in
            source-sha) [[ "$value" =~ ^[0-9a-f]{40}$ ]] || { printf 'EvidenceNotAllowListed\n'; return 2; } ;;
            image-id) [[ "$value" =~ ^sha256:[0-9a-f]{64}$ ]] || { printf 'EvidenceNotAllowListed\n'; return 2; } ;;
            inventories|groups|controls|expected-red|variants|expected-red-variants|production-mutations)
                [[ "$value" =~ ^[0-9]+$ ]] || { printf 'EvidenceNotAllowListed\n'; return 2; } ;;
            *) printf 'EvidenceNotAllowListed\n'; return 2 ;;
        esac
        printf '%s=%s\n' "$key" "$value" >> "$output"
    done < "$source"
}

# Legal aggregate and the toxic probe both stay in the work volume. The allowlisted
# summary is the only bytes copied back to the case directory.
c849_fixture_evidence_payloads() {
    local image_id groups=9 controls=32
    local legal=/fixture/probes/summary-input.txt legal_out=/fixture/probes/summary-output.txt
    local toxic=/fixture/probes/toxic-input.txt toxic_out=/fixture/probes/toxic-output.txt
    local receipt="$CASE_DIR/fixture-summary.txt"
    image_id="$(docker image inspect -f '{{.Id}}' "$(c849_image)")" \
        || write_result false FixtureImageMissing 2
    printf 'source-sha=%s\nimage-id=%s\ninventories=2\ngroups=%s\ncontrols=%s\nexpected-red=%s\nvariants=60\nexpected-red-variants=60\nproduction-mutations=0\n' \
        "$SHA" "$image_id" "$groups" "$controls" "$controls" \
        | c849_fixture_helper_exec writer /bin/sh -c 'cat > "$1"' sh "$legal" \
        || write_result false FixtureEvidenceWriteFailed 2
    c849_fixture_volume_receipt "$legal" "$legal_out" || write_result false EvidenceNotAllowListed 2
    c849_fixture_helper_exec reader /bin/sh -c 'cat -- "$1"' sh "$legal_out" > "$receipt" \
        || write_result false EvidenceNotAllowListed 2
    printf 'credential=TOKEN_SENTINEL_C849_CONTENT\n' \
        | c849_fixture_helper_exec writer /bin/sh -c 'cat > "$1"' sh "$toxic" \
        || write_result false FixtureToxicWriteFailed 2
    c849_fixture_control PC-26 EvidenceNotAllowListed c849_fixture_volume_receipt "$toxic" "$toxic_out"
    c849_fixture_helper_exec reader /bin/sh -c 'test -s "$1" && grep -Fq -- "$2" "$1"' sh "$toxic" TOKEN_SENTINEL_C849_CONTENT \
        || write_result false FixtureToxicUnread 2
    c849_fixture_helper_exec reader /bin/sh -c 'test ! -s "$1"' sh "$toxic_out" \
        || write_result false EvidenceNotAllowListed 2
    if grep -Rq -- 'TOKEN_SENTINEL_C849_CONTENT' "$CASE_DIR"; then
        write_result false EvidenceNotAllowListed 2
    fi
}

c849_fixture_evidence() {
    ( TEMP_PROJECT=antiphon-runner-temp
      c849_fixture_inner inventory case_runner_cache_inventory ) >/dev/null \
        || write_result false FixtureInventoryFailed 2
    [ -s "$CASE_DIR/server2-status.json" ] && [ -s "$CASE_DIR/server2-temp-status.json" ] \
        || write_result false FixtureInventoriesMissing 2
    c849_fixture_evidence_payloads
    printf 'PASS F-9\n' >> "$CASE_DIR/fixture-groups.txt"
    c849_fixture_roster
    cat "$CASE_DIR/fixture-groups.txt" "$CASE_DIR/fixture-controls.txt"
}

# Safe export is bounded to the existing five regular diagnostic files. Admission
# and destination recheck refuse unsafe paths before publication. Bytes are written
# to a private temporary file and published by the shared atomic update rename. A link swapped in at the rename
# boundary inside the owned directory is replaced, never followed; out-of-case files
# are never written.
c849_fixture_export_logs() {
    local name failed=0
    if [ -d "$CASE_DIR" ] && [ ! -L "$CASE_DIR" ]; then
        for name in race-p1.log race-p2.log race-offline.log lock-holder.log lock-waiter.log; do
            if [ -f "$SERVER2_ROOT/$name" ] && [ ! -L "$SERVER2_ROOT/$name" ]; then
                c849_fixture_write "$CASE_DIR/$name" replace cat -- "$SERVER2_ROOT/$name" || failed=1
            fi
        done
    else
        return 2
    fi
    [ "$failed" = 0 ]
}

c849_fixture_controller_owned() {
    local dir="$CASE_DIR/fixture-controller" identity actual
    [ -d "$CASE_DIR" ] && [ ! -L "$CASE_DIR" ] || return 1
    [ -d "$dir" ] && [ ! -L "$dir" ] || return 1
    [ -f "$CASE_DIR/.fixture-controller-identity" ] && [ ! -L "$CASE_DIR/.fixture-controller-identity" ] || return 1
    identity="$(cat -- "$CASE_DIR/.fixture-controller-identity")" || return 1
    actual="$(stat -c '%d:%i:%u' -- "$dir")" || return 1
    [ "$actual" = "$identity" ] && [ "${actual##*:}" = "$(id -u)" ]
}

# C1192_Finalization_precedes_success_and_preserves_primary_failure checks
# replacement-controller retention; disposal checks its recorded directory identity.
c849_fixture_controller_remove() {
    (
        local dir="$CASE_DIR/fixture-controller" identity actual
        c849_fixture_controller_owned || return 2
        identity="$(cat -- "$CASE_DIR/.fixture-controller-identity")" || return 2
        cd -P -- "$dir" || return 2
        actual="$(stat -c '%d:%i:%u' -- .)" || return 2
        [ "$actual" = "$identity" ] || return 2
        [ "$(pwd -P)" = "$dir" ] || return 2
        find . -mindepth 1 -maxdepth 1 -exec rm -rf -- {} + || return 2
        # Revalidate the path before removing the now-empty acquired directory.
        [ "$(stat -c '%d:%i:%u' -- "$dir")" = "$identity" ] || return 2
        rmdir -- "$dir" || return 2
        rm -f -- "$CASE_DIR/.fixture-controller-identity"
    )
}

# Consumer release accepts positive absence of the acquired ID or recorded legacy name.
# Unknown probes (including daemon loss with exit 1) retain identities and refuse
# success. Native Docker acceptance remains rollout-owned W-1, pending.
c849_fixture_consumer_release() {
    local name="$1" identity="${2:-}" resolved code=0 role=consumer file="$CASE_DIR/.fixture-id-$1"
    if [ -e "$file" ] || [ -L "$file" ]; then
        [ -f "$file" ] && [ ! -L "$file" ] || { c849_fixture_cleanup_unknown container "$name"; return 0; }
        identity="$(cat -- "$file")" || identity=''
        [[ "$identity" =~ ^[0-9a-f]{64}$ ]] || { c849_fixture_cleanup_unknown container "$name"; return 0; }
    elif [ -z "$identity" ]; then
        # An unacquired roster entry is not cleanup authority.
        return 0
    fi
    case "$name" in
        "c849-${RUN}-donor") role=donor ;;
        "c849-${RUN}-writer") role=writer ;;
        "c849-${RUN}-reader") role=reader ;;
        "c849-${RUN}-npm-http") role=consumer ;;
        "c849-${RUN}-prune-smoke") role=consumer ;;
        "c849-${RUN}-masked") role=masked ;;
        "c849-${RUN}-apphost") role=apphost ;;
    esac
    resolved="$(c849_fixture_container_identity "$name" "$identity" "$role")" || code=$?
    case "$code" in
        0) c849_fixture_resource_remove container "$resolved" "$name"
            # Identity (including any fingerprint) was authorized before removal.
            # Retire its records only after positive absence, so a later genuine
            # acquisition can use exclusive creation without replacing a record.
            local released=0
            c849_fixture_resource_state container "$resolved" || released=$?
            if [ "$released" = 1 ]; then
                rm -f -- "$file" "$CASE_DIR/.fixture-fingerprint-$name" || c849_fixture_cleanup_unknown container "$name"
            fi ;;
        1) ;;
        3) c849_fixture_write "$CASE_DIR/fixture-cleanup-residue.txt" append printf '%s\n' "$name" || return 2
            c849_fixture_write "$CASE_DIR/fixture-cleanup-ledger.txt" append printf 'foreign: left untouched container %s\n' "$name" || return 2
            rm -f -- "$file"
            local marker
            for marker in prune-smoke npm-server busy donor; do
                [ -f "$CASE_DIR/.fixture-$marker" ] && [ ! -L "$CASE_DIR/.fixture-$marker" ] || continue
                [ "$(cat -- "$CASE_DIR/.fixture-$marker")" = "$identity" ] || continue
                rm -f -- "$CASE_DIR/.fixture-$marker"
            done ;;
        *) c849_fixture_cleanup_unknown container "$identity" "$name" ;;
    esac
}

# CP-45..52 cover registered finalizer resources after Compose; CP-53 covers
# work/mask post-create unknown probes, including a one-probe outage.
# C1192_Foreign_volume_is_refused_after_create checks foreign work/mask volumes.
# C1208_Foreign_cache_is_dropped_and_untouched checks foreign cache refusal, ledger removal and untouched volume; C1208_Legacy_container_replacement_is_untouched and C1208_Legacy_network_replacement_is_untouched check legacy replacement retention/refusal; C1208_Unacquired_roster_is_untouched checks unacquired consumer/helper retention; C1208_Acquired_objects_are_removed and C1208_Recorded_container_id_does_not_delete_replacement check acquired disposal and ID-only removal; C1208_Legacy_owned_markers_are_migrated checks verified legacy migration, and C1208_Unknown_identity_retains_residue checks unknown refusal/residue. CP-45..53 retain positive-absence checks. CARD-1207 records Compose project resources before teardown, probes each recorded name afterward, and refuses success unless absence is confirmed; live Docker W-1 is pending.
c849_fixture_finalize() {
    local project file name marker identity network="c849-${RUN}-npm" code=0 owned=0
    local -a compose_audits=()
    [ "${C849_FIXTURE_FINALIZED:-0}" != 1 ] || return "${C849_FIXTURE_FINALIZATION_STATUS:-0}"
    # Refusal and signal paths leave probe names here. Release them before any wait.
    c849_fixture_release_live_probes || true
    # Preserve acquisition uncertainty even if finalization can later remove it.
    c849_fixture_write "$CASE_DIR/fixture-cleanup-residue.txt" ensure true || return 2
    c849_fixture_write "$CASE_DIR/fixture-cleanup-ledger.txt" ensure true || return 2
    if [ -e "$CASE_DIR/.fixture-escape" ] || [ -L "$CASE_DIR/.fixture-escape" ]; then
        if [ -L "$CASE_DIR/.fixture-escape" ] && [ -f "$CASE_DIR/.fixture-escape-identity" ] \
            && [ ! -L "$CASE_DIR/.fixture-escape-identity" ] \
            && [ "$(stat -c '%d:%i:%u' -- "$CASE_DIR/.fixture-escape")" = "$(cat -- "$CASE_DIR/.fixture-escape-identity")" ]; then
            rm -f -- "$CASE_DIR/.fixture-escape" || c849_fixture_write "$CASE_DIR/fixture-cleanup-residue.txt" append printf 'escape-link\n' || return 2
        else
            c849_fixture_write "$CASE_DIR/fixture-cleanup-residue.txt" append printf 'escape-link\n' || return 2
        fi
    fi
    if c849_fixture_controller_owned; then
        owned=1
        for project in temp main negative; do
            file="$SERVER2_ROOT/compose-retention/shared.yml"
            [ "$project" != negative ] || file="$SERVER2_ROOT/compose-retention/negative.yml"
            if [ -f "$file" ] && [ ! -L "$file" ]; then
                if c849_fixture_compose_record "c849${RUN}${project}"; then
                    docker compose -p "c849${RUN}${project}" -f "$file" down -v >/dev/null 2>&1 \
                        || c849_fixture_write "$CASE_DIR/fixture-cleanup-residue.txt" append printf 'compose:%s\n' "$project" || return 2
                    if [ "${C849_COMPOSE_EMPTY_PROJECT:-}" != "c849${RUN}${project}" ]; then
                        compose_audits+=("c849${RUN}${project}")
                    fi
                else
                    c849_fixture_cleanup_unknown compose "c849${RUN}${project}" || return 2
                    if c849_fixture_metadata_regular "$CASE_DIR/.fixture-compose-c849${RUN}${project}"; then
                        compose_audits+=("c849${RUN}${project}")
                    fi
                fi
            fi
        done
    elif [ -e "$CASE_DIR/fixture-controller" ] || [ -L "$CASE_DIR/fixture-controller" ]; then
        c849_fixture_write "$CASE_DIR/fixture-cleanup-residue.txt" append printf 'fixture-controller\n' || return 2
    fi
    # Attempt release of the listed consumers before reading logs or releasing helpers.
    for name in "c849-${RUN}-restore-p1" "c849-${RUN}-restore-p2" "c849-${RUN}-restore-p3" \
        "c849-${RUN}-lock-holder-shared" "c849-${RUN}-lock-waiter-shared" \
        "c849-${RUN}-lock-holder-private" "c849-${RUN}-lock-waiter-private" \
        "c849-${RUN}-apphost-miss" "c849-${RUN}-npm-fill" "c849-${RUN}-npm-b" \
        "c849-${RUN}-npm-b-empty"; do
        c849_fixture_consumer_release "$name"
    done
    # Include successfully acquired named consumers outside the old fixed roster.
    for file in "$CASE_DIR"/.fixture-id-*; do
        # C1208_Unknown_identity_retains_residue covers malformed standalone records:
        # admitted names reach consumer_release even when the record is not a file.
        name="${file##*/.fixture-id-}"
        case "$name" in
            "c849-${RUN}-writer"|"c849-${RUN}-reader"|"c849-${RUN}-masked"|"c849-${RUN}-apphost") continue ;;
            "c849-${RUN}-"*|"c849-seed-${RUN}") c849_fixture_consumer_release "$name" || return 2 ;;
        esac
    done
    # These legacy consumers carry the acquired ID/name in their existing marker.
    # Release by the marker value when it is the expected name or a container ID.
    for marker in prune-smoke npm-server busy donor; do
        [ -e "$CASE_DIR/.fixture-$marker" ] || [ -L "$CASE_DIR/.fixture-$marker" ] || continue
        [ -f "$CASE_DIR/.fixture-$marker" ] && [ ! -L "$CASE_DIR/.fixture-$marker" ] || {
            c849_fixture_cleanup_unknown container "record:$CASE_DIR/.fixture-$marker"; continue; }
        case "$marker" in
            prune-smoke) name="c849-${RUN}-prune-smoke" ;;
            npm-server) name="c849-${RUN}-npm-http" ;;
            busy) name="c849-${RUN}-consumer" ;;
            donor) name="c849-${RUN}-donor" ;;
        esac
        identity="$(cat -- "$CASE_DIR/.fixture-$marker")" || identity=''
        if [ "$identity" = "$name" ] || [[ "$identity" =~ ^[0-9a-f]{12,64}$ ]]; then
            c849_fixture_consumer_release "$name" "$identity" || return 2
        else
            c849_fixture_write "$CASE_DIR/fixture-cleanup-residue.txt" append printf '%s\n' "$name" || return 2
        fi
    done
    # The separately acquired donor shares temp's project but is not the probe
    # service in shared.yml. Audit its recorded absence only after identity-safe
    # release; a failed/foreign/unknown release still leaves refusal evidence.
    C849_COMPOSE_EMPTY_PROJECT=''
    for project in "${compose_audits[@]}"; do
        c849_fixture_compose_confirm "$project" || return 2
    done
    c849_fixture_helper_release "c849-${RUN}-masked" || return 2
    c849_fixture_helper_release "c849-${RUN}-apphost" || return 2
    local child
    for child in $(jobs -pr); do
        if c849_fixture_probe_exited "$child"; then
            wait "$child" || true
        else
            c849_fixture_reap_probe "$child" || true
        fi
    done
    if [ "$owned" = 1 ]; then
        c849_fixture_export_logs || c849_fixture_write "$CASE_DIR/fixture-cleanup-residue.txt" append printf 'diagnostic-export\n' || return 2
    fi
    c849_fixture_cleanup keep || return 2
    c849_fixture_network_release || return 2
    if [ "$owned" = 1 ]; then
        c849_fixture_controller_remove || c849_fixture_write "$CASE_DIR/fixture-cleanup-residue.txt" append printf 'fixture-controller\n' || return 2
    fi
    C849_FIXTURE_FINALIZED=1
    C849_FIXTURE_FINALIZATION_STATUS=2
    [ ! -s "$CASE_DIR/fixture-cleanup-residue.txt" ] || return 2
    C849_FIXTURE_FINALIZATION_STATUS=0
}

c849_fixture_exit() {
    local ec="$1" cleanup=0 finished="${C849_FIXTURE_FINALIZED:-0}"
    c849_fixture_finalize || cleanup=$?
    if [ "$ec" != 0 ]; then
        if [ "$WROTE" != 1 ]; then write_result false "UnhandledExit $ec" "$ec"; fi
        return "$ec"
    fi
    if [ "$finished" != 1 ] && [ "$WROTE" = 1 ]; then
        WROTE=0
        write_result false FixtureEarlyReceipt 2
    fi
    if [ "$cleanup" != 0 ]; then
        WROTE=0
        write_result false FixtureFinalizationFailed 2
    fi
    return 0
}

c849_fixture() {
    require_lane host
    # The maintenance lock belongs to the original live root, before switching to
    # the fresh host-owned controller. No payload or working bind lives here.
    c849_lock
    SERVER2_ROOT="$CASE_DIR/fixture-controller"
    C849_FIXTURE_FINALIZED=0
    c849_fixture_write "$CASE_DIR/fixture-cleanup-residue.txt" replace true || return 2
    c849_fixture_write "$CASE_DIR/fixture-cleanup-ledger.txt" replace true || return 2
    trap 'c849_fixture_on_signal INT' INT
    trap 'c849_fixture_on_signal TERM' TERM
    trap 'ec=$?; trap - EXIT; c849_fixture_exit "$ec"; exit "$ec"' EXIT
    c849_fixture_workspace_init
    mkdir -m 0700 "$SERVER2_ROOT/cache" || write_result false FixtureControllerCreateFailed 2
    : > "$CASE_DIR/fixture-controls.txt"
    : > "$CASE_DIR/fixture-control-variants.txt"
    : > "$CASE_DIR/fixture-groups.txt"
    c849_fixture_compose
    c849_fixture_prepare
    c849_fixture_seed
    c849_fixture_nuget_race
    c849_fixture_apphost
    c849_fixture_npm
    c849_fixture_retention
    c849_fixture_prune
    c849_fixture_contract_controls
    c849_fixture_evidence
    if [ "$WROTE" = 1 ]; then
        WROTE=0
        write_result false FixtureEarlyReceipt 2
    fi
    c849_fixture_finalize || write_result false FixtureFinalizationFailed 2
    printf 'C849_FIXTURE groups=9 controls=32 expectedRed=32 variants=60 expectedRedVariants=60 inventories=2 failures=0 productionMutations=0\n'
    write_result true '' 0
}

case_verify_runner_caches() {
    require_lane host
    case "${C590_RUNNER_ID:-}" in server2|server2-temp) ;; *) write_result false CacheRunnerInvalid 2 ;; esac
    c849_prepare no
    c849_require_ready allow-cold
    local status
    status="$(c849_status_body "$C590_RUNNER_ID")" || write_result false CacheRunnerStatusUnavailable 2
    printf '%s' "$status" | jq -e --arg sha "$SHA" '.buildVersion == $sha and .dispatchEligible == true' >/dev/null \
        || write_result false CacheRunnerVersionMismatch 2
    if [ "${C590_EXPECT_ACCEPTING:-0}" = 1 ]; then
        printf '%s' "$status" | jq -e '.acceptingNewWork == true and .draining == false' >/dev/null \
            || write_result false CacheRunnerNotAccepting 2
    fi
    printf '%s' "$status" | jq -c '{buildVersion,dispatchEligible,acceptingNewWork,draining,sessions,runnerSessions,queuedTasks}' \
        > "$CASE_DIR/status.json" || write_result false CacheRunnerStatusInvalid 2
    printf '%s\n' "$C849_KIND" > "$CASE_DIR/seed-kind.txt"

    local project container
    project="$HOST_PROJECT"
    [ "$C590_RUNNER_ID" = server2-temp ] && project="$TEMP_PROJECT"
    container="$(docker ps -q --filter "label=com.docker.compose.project=$project" \
        --filter 'label=com.docker.compose.service=session-runner')"
    [ -n "$container" ] || write_result false CacheRunnerUnavailable 2
    c849_assert_mounts "$container"
    if [ "$C849_KIND" = full ]; then c849_smoke "$container" "$C590_RUNNER_ID"; c849_contract_receipt passed; else c849_contract_receipt not-run; fi
    write_result true '' 0
}

case_runner_cache_inventory() {
    require_lane host
    command -v jq >/dev/null || write_result false CacheInventoryToolMissing 2
    local runner project container image status running temp_census previous=''
    : > "$CASE_DIR/identities.txt"
    rm -f -- "$CASE_DIR/server2-temp-container-census.txt" || write_result false CacheInventoryLookupFailed 2
    for runner in server2 server2-temp; do
        project="$HOST_PROJECT"
        [ "$runner" = server2-temp ] && project="$TEMP_PROJECT"
        container="$(docker ps -aq --no-trunc --filter "label=com.docker.compose.project=$project" \
            --filter 'label=com.docker.compose.service=session-runner')" \
            || write_result false CacheInventoryLookupFailed 2
        status="$(c849_status_body "$runner")" || write_result false CacheInventoryStatusUnavailable 2
        printf '%s' "$status" | jq -e '
            has("retiredAt") and has("runnerSessions") and
            (.sessions | type) == "number" and .sessions >= 0 and
            (.queuedTasks | type) == "number" and .queuedTasks >= 0 and
            (.runnerSessions == null or ((.runnerSessions | type) == "number" and .runnerSessions >= 0)) and
            (.available | type) == "boolean" and (.dispatchEligible | type) == "boolean" and
            (.acceptingNewWork | type) == "boolean" and (.draining | type) == "boolean"' >/dev/null \
            || write_result false CacheInventoryStatusInvalid 2
        printf '%s' "$status" | jq -c '{sessions,runnerSessions,queuedTasks,draining,redirectTo,retireWhenIdle,retiredAt,available,dispatchEligible,acceptingNewWork,buildVersion}' \
            > "$CASE_DIR/$runner-status.json" || write_result false CacheInventoryStatusInvalid 2
        if [ -z "$container" ]; then
            [ "$runner" = server2-temp ] && printf '%s' "$status" | jq -e '
                .sessions == 0 and .queuedTasks == 0 and (.runnerSessions == null or .runnerSessions == 0) and
                .available == false and .dispatchEligible == false and .acceptingNewWork == false and
                .draining == true and .redirectTo == "server2" and
                (((.retiredAt | type) == "string" and (.retiredAt | length) > 0 and .retireWhenIdle == true) or
                 (.retiredAt == null and .retireWhenIdle == false))' >/dev/null \
                || write_result false CacheInventoryRunnerMissing 2
            # Include stopped containers and every service before admitting a placeholder.
            temp_census="$(docker ps -aq --filter "label=com.docker.compose.project=$TEMP_PROJECT")" \
                || write_result false CacheInventoryLookupFailed 2
            printf '%s' "$temp_census" > "$CASE_DIR/server2-temp-container-census.txt"
            [ -z "$temp_census" ] || write_result false CacheInventoryRunnerMissing 2
            printf 'runner=%s container=absent image=none\n' "$runner" >> "$CASE_DIR/identities.txt"
            printf 'absent\n' > "$CASE_DIR/$runner-mounts.txt"
            printf 'absent\n' > "$CASE_DIR/$runner-cache-paths.txt"
            continue
        fi
        [[ "$container" =~ ^[0-9a-f]{64}$ ]] && [ "$container" != "$previous" ] || write_result false CacheInventoryIdentityInvalid 2
        previous="$container"
        image="$(docker inspect -f '{{.Image}}' "$container")" || write_result false CacheInventoryLookupFailed 2
        [[ "$image" =~ ^sha256:[0-9a-f]{64}$ ]] || write_result false CacheInventoryIdentityInvalid 2
        running="$(docker inspect -f '{{.State.Running}}' "$container")" || write_result false CacheInventoryLookupFailed 2
        case "$running" in true|false) ;; *) write_result false CacheInventoryLookupFailed 2 ;; esac
        if [ "$running" = true ] && printf '%s' "$status" | jq -e '.retiredAt != null' >/dev/null; then
            write_result false CacheInventoryIdentityInvalid 2
        fi
        printf 'runner=%s container=%s image=%s\n' "$runner" "$container" "$image" >> "$CASE_DIR/identities.txt"
        docker inspect -f '{{range .Mounts}}{{if eq .Type "volume"}}{{println .Type .Name .Destination .RW}}{{end}}{{end}}' \
            "$container" > "$CASE_DIR/$runner-mounts.txt" || write_result false CacheInventoryMountsUnavailable 2
        if [ "$running" = true ]; then
            docker exec -u 1654:1654 -e HOME=/home/app "$container" /bin/sh -c '
                dotnet nuget locals all --list || exit $?
                npm config get cache || exit $?
                for p in /home/app/.nuget/packages /home/app/.npm/_cacache /home/app/.local/share/NuGet/http-cache /tmp/NuGetScratchapp; do
                    if [ -d "$p" ]; then du -s -B1 "$p" || exit $?; else printf "absent %s\n" "$p"; fi
                done
                stat -c "%u:%g %a %n" /tmp /home/app/.nuget/packages || exit $?
            ' > "$CASE_DIR/$runner-cache-paths.txt" || write_result false CacheInventoryPathsUnavailable 2
        else printf 'stopped\n' > "$CASE_DIR/$runner-cache-paths.txt"; fi
    done
    write_result true '' 0
}

case_verify_runner_caches_retired() {
    require_lane host
    c849_prepare no
    c849_require_ready allow-cold
    local rollback_image
    if [ "$C849_KIND" = cold ]; then
        # Record a usable image for cold caches, rather than their retired seed image.
        rollback_image="$(docker image inspect -f '{{.Id}}' "$(c849_image)")" \
            || write_result false CacheRollbackImageMissing 2
    else
        rollback_image="$(sed -n 's/^image=//p' "$C849_READY" | head -n 1)"
    fi
    [[ "$rollback_image" =~ ^sha256:[0-9a-f]{64}$ ]] \
        && docker image inspect "$rollback_image" >/dev/null 2>&1 \
        || write_result false CacheRollbackImageMissing 2
    printf 'rollback-image=%s\n' "$rollback_image" > "$CASE_DIR/rollback.txt"
    local status
    status="$(c849_status_body server2)" || write_result false MainRunnerStatusUnavailable 2
    printf '%s' "$status" | jq -e --arg sha "$SHA" '.buildVersion == $sha and .dispatchEligible == true and .acceptingNewWork == true and .draining == false' >/dev/null \
        || write_result false MainRunnerNotAccepting 2
    printf '%s' "$status" | jq -c '{buildVersion,dispatchEligible,acceptingNewWork,draining,sessions,runnerSessions,queuedTasks}' \
        > "$CASE_DIR/status.json" || write_result false MainRunnerStatusInvalid 2
    printf '%s\n' "$C849_KIND" > "$CASE_DIR/seed-kind.txt"

    local listed ps_status=0 volume_state=0 volume
    listed="$(docker ps -aq --filter "label=com.docker.compose.project=$TEMP_PROJECT")" || ps_status=$?
    if [ "$ps_status" != 0 ]; then
        write_result false CacheDonorLookupFailed 2
    fi
    if [ -n "$listed" ]; then
        write_result false TempContainersRemain 2
    fi
    for volume in runner-tmp work runner-state dind-data; do
        volume_state=0
        c849_fixture_resource_state volume "${TEMP_PROJECT}_$volume" || volume_state=$?
        case "$volume_state" in
            0) write_result false TempPrivateVolumeRemains 2 ;;
            1) ;;
            *) write_result false CacheVolumeInspectFailed 2 ;;
        esac
    done
    volume_state=0
    c849_fixture_resource_state volume "${HOST_PROJECT}_runner-tmp" || volume_state=$?
    case "$volume_state" in
        0) ;;
        1) write_result false MainTmpMissing 2 ;;
        *) write_result false CacheVolumeInspectFailed 2 ;;
    esac
    local container tmp_mode
    container="$(docker ps -q --filter "label=com.docker.compose.project=$HOST_PROJECT" \
        --filter 'label=com.docker.compose.service=session-runner')"
    [ -n "$container" ] || write_result false MainRunnerUnavailable 2
    c849_assert_mounts "$container"
    tmp_mode="$(docker exec "$container" stat -c %a /tmp)" || write_result false MainTmpUnavailable 2
    [ "$tmp_mode" = 1777 ] || write_result false MainTmpModeInvalid 2
    if [ "$C849_KIND" = full ]; then c849_smoke "$container" server2; c849_contract_receipt passed; else c849_contract_receipt not-run; fi
    write_result true '' 0
}

# CARD-1008. Destructive work is admitted only by the typed rolling context.
# Keep the legacy deploy-parent entry nondestructive when no context was supplied.
c1008_rollout_lock() {
    require_lane host
    [ "${C1008_LOCK_HELD:-0}" = 1 ] && return 0
    sudo -n install -d -o mc -g mc -m 0700 "$SERVER2_ROOT/locks" || write_result false RecycleReceiptUnavailable 2
    exec 8>"$SERVER2_ROOT/locks/rollout.lock"
    flock -w 60 8 || write_result false RecycleRolloutBusy 2
    C1008_LOCK_HELD=1
}

c1008_lock() {
    c1008_rollout_lock
    c849_lock
}

# CARD-1105. A git-audit receipt grows with repository tips and exceeds
# MAX_ARG_STRLEN (131072) as one jq argument. Create the file at mode 0600
# before the body is written so a permissive umask cannot publish it.
c1008_write_private() {
    local path="$1" body="$2" tmp
    tmp="${path}.new.$$"
    rm -f -- "$tmp" || return 1
    ( umask 077; : > "$tmp" ) || return 1
    printf '%s' "$body" > "$tmp" || return 1
    chmod 0600 "$tmp" || return 1
    mv -f -- "$tmp" "$path" || return 1
}

c1008_spill_record() {
    c1008_write_private "$CASE_DIR/saved-record.json" "$C1008_RECORD"
}

c1008_save() {
    if [ "${C1008_PROJECT:-}" = "$TEMP_PROJECT" ] && declare -F c1609_persist >/dev/null; then
        printf '%s\n' "$C1008_RECORD" | c1609_persist "$C1008_JOURNAL" || return 1
        cat -- "$C1008_JOURNAL" | c1609_persist "$CASE_DIR/recycle.json"
        return $?
    fi
    local tmp="$C1008_JOURNAL.new.$$"
    printf '%s\n' "$C1008_RECORD" > "$tmp" && chmod 0600 "$tmp" && mv -f -- "$tmp" "$C1008_JOURNAL" || return 1
    cp -- "$C1008_JOURNAL" "$CASE_DIR/recycle.json" || return 1
}

c1008_summary() {
    [ "${C1008_SUMMARY_WRITTEN:-0}" = 0 ] || return 0
    C1008_SUMMARY_WRITTEN=1
    local removed absent before after delta outcome
    removed="$(printf '%s' "$C1008_RECORD" | jq '[.volumes[] | select(.outcome == "removed")] | length')"
    absent="$(printf '%s' "$C1008_RECORD" | jq '[.volumes[] | select(.outcome == "alreadyAbsent")] | length')"
    before="$(printf '%s' "$C1008_RECORD" | jq -r '.diskBefore.bytes // "unknown"')"
    after="$(printf '%s' "$C1008_RECORD" | jq -r '.diskAfter.bytes // "unknown"')"
    delta=unknown
    if [[ "$before" =~ ^[0-9]+$ && "$after" =~ ^[0-9]+$ ]]; then delta=$((after - before)); fi
    outcome="$(printf '%s' "$C1008_RECORD" | jq -r '.outcome')"
    printf 'C1008_RECYCLE project=%s operation=%s removed=%s alreadyAbsent=%s freeBeforeBytes=%s freeAfterBytes=%s deltaBytes=%s outcome=%s receipt=%s\n' \
        "$C1008_PROJECT" "$C1008_OPERATION" "$removed" "$absent" "$before" "$after" "$delta" "$outcome" "$C1008_JOURNAL"
}

# Only a nonce-bound refusal can supply a proof limit. Never forward free-form bridge text.
c1609_proof_refused() {
    local pattern='^RecycleGitAuditUnknown reason=(GitHub changed during every attempt: 5 attempts|deadline: (1 attempt|[2-5] attempts)), [0-9]{1,6} seconds$'
    [[ "$1" =~ $pattern ]] || return 1
    c1008_refuse "$1"
}

c1008_refuse() {
    local reason="$1" count
    if [ "${C1609_APPLY_ACTIVE:-0}" = 1 ]; then
        c1609_mark_partial_refused || reason=RecycleReceiptUnavailable
    fi
    if [ "${C994_READY:-0}" = 1 ]; then c994_refuse "$reason"; fi
    if [ "${C1008_ACTIVE:-0}" = 1 ]; then
        count="$(printf '%s' "$C1008_RECORD" | jq '[.volumes[] | select(.outcome == "removed")] | length')"
        C1008_RECORD="$(printf '%s' "$C1008_RECORD" | jq --arg reason "$reason" --argjson count "$count" \
            '.diagnosis=$reason | .outcome=(if $count>0 then "partial" else "refused" end)')"
        c1008_save || reason=RecycleReceiptUnavailable
        c1008_summary
    fi
    write_result false "$reason" 2
}

c1008_volume() {
    local name="$1" names raw code
    names="$(docker volume ls -q 2>/dev/null)" || return 2
    code=0
    raw="$(docker volume inspect "$name" 2>&1)" || code=$?
    if [ "$code" != 0 ]; then
        if [ "$code" = 1 ] && ! printf '%s\n' "$names" | grep -Fxq -- "$name" && \
            [[ "${raw,,}" == *'no such volume'* ]]; then printf 'null'; return 0; fi
        return 2
    fi
    printf '%s' "$raw" | jq -ce --arg name "$name" '
      if type=="array" and length==1 and .[0].Name==$name and .[0].Driver=="local" and
         (.[0] | has("Options")) and (.[0].Options==null or
           ((.[0].Options | type)=="object" and (.[0].Options | length)==0)) and
         (.[0].Labels | type)=="object" and (.[0].CreatedAt | type)=="string" and
         (.[0].Mountpoint | type)=="string" then .[0] |
           {Name,Driver,Options,CreatedAt,Mountpoint,Labels:(.Labels|with_entries(select(
             .key=="com.docker.compose.project" or .key=="com.docker.compose.volume" or
             .key=="io.antiphon.owner" or .key=="io.antiphon.cache-schema" or .key=="io.antiphon.cache-role")))}
         else error("identity") end' || return 2
}

# Temp runner-state only. A credential-shaped name refuses before any volume delete.
# Return 1 for a hit, 2 when the mount cannot be read or sudo is unavailable, 0 when clean or absent.
# The mount walk lives in c1609_scan_state and uses sudo -n. A missing loader refuses closed.
c1609_state_credential_scan() {
    local status=0
    c1609_scan_reason=''
    [ "$C1008_PROJECT" = "$TEMP_PROJECT" ] || return 0
    c1609_load_volume_metadata
    if ! declare -F c1609_scan_state >/dev/null 2>&1; then
        return 2
    fi
    c1609_scan_state >/dev/null || status=$?
    if [ "$status" = 0 ]; then return 0; fi
    if [ "$status" = 1 ]; then return 1; fi
    c1609_scan_reason="${c1609_meta_reason:-}"
    return 2
}

# CARD-1105 D-3: every bind target this script has shipped. A removed mount keeps its row.
C1008_BIND_KINDS='/run/antiphon/claude-oauth-token true
/run/antiphon/gitconfig true
/run/antiphon/github-token false
/state/codex false
/codex-home false
/state/grok false
'

c1008_bind_kind() {
    local target="$1" path kind
    while read -r path kind; do
        [ "$path" = "$target" ] || continue
        printf '%s\n' "$kind"
        return 0
    done <<< "$C1008_BIND_KINDS"
    return 2
}

# Materialise both Compose files from Git objects. Callers choose the refusal token.
c1008_compose_source() {
    local sha="$1" dir="$2" name tmp fetched=0
    [[ "$sha" =~ ^[0-9a-f]{40}$ ]] || return 2
    if [ -L "$dir" ]; then return 2; fi
    mkdir -p -- "$dir" || return 2
    if [ ! -d "$dir" ] || [ -L "$dir" ]; then return 2; fi
    for name in docker-compose.server2-runner.yml docker-compose.server2-runner.temp.yml; do
        tmp="$dir/$name.tmp.$$"
        if ! GIT_TERMINAL_PROMPT=0 git -C "$CHECKOUT" show "$sha:$name" >"$tmp" 2>/dev/null; then
            rm -f -- "$tmp"
            if [ "$fetched" != 0 ]; then return 2; fi
            fetched=1
            GIT_TERMINAL_PROMPT=0 git -C "$CHECKOUT" fetch --filter=blob:none origin "$sha" >/dev/null 2>&1 || true
            if ! GIT_TERMINAL_PROMPT=0 git -C "$CHECKOUT" show "$sha:$name" >"$tmp" 2>/dev/null; then
                rm -f -- "$tmp"
                return 2
            fi
        fi
        if [ ! -s "$tmp" ]; then rm -f -- "$tmp"; return 2; fi
        mv -f -- "$tmp" "$dir/$name" || return 2
    done
}

# Previous generation is the deployed stack SHA when it agrees with registration and the image.
c1008_previous_generation() {
    local project="$1" owned="$2" envfile sha status_sha tag image_id container_image owned_count image_count
    if [ "$project" = "$TEMP_PROJECT" ]; then
        # Retirement never reconstructs a build. Keep this legacy reader harmless
        # for temp callers; actual topology and content provide its admission.
        C1008_PREVIOUS_SHA=''
        printf '%s\n' '{"statusBuildVersion":null,"imageTag":null,"imageId":null}'
        return 0
    fi
    owned_count="$(printf '%s' "$owned" | jq -e 'if type!="array" then error("owned") else
        [.[] | select(.Config.Labels["com.docker.compose.service"]=="session-runner" or
          .Config.Labels["com.docker.compose.service"]=="state-init")] | length end')" \
        || c1008_refuse RecycleGenerationUnknown
    if [ "$owned_count" = 0 ]; then
        C1008_PREVIOUS_SHA=''
        printf '%s\n' '{"statusBuildVersion":null,"imageTag":null,"imageId":null}'
        return 0
    fi
    if [ "$project" = "$TEMP_PROJECT" ]; then envfile="$SERVER2_TEMP_ENV"; else envfile="$SERVER2_ENV"; fi
    if [ -L "$envfile" ] || [ ! -f "$envfile" ]; then c1008_refuse RecycleGenerationUnknown; fi
    sha="$(sed -n 's/^SOURCE_REVISION=//p' "$envfile" | head -n 1 | tr -d '[:space:]')" \
        || c1008_refuse RecycleGenerationUnknown
    [[ "$sha" =~ ^[0-9a-f]{40}$ ]] || c1008_refuse RecycleGenerationUnknown
    if ! status_sha="$(printf '%s' "${C1008_STATUS:-null}" | jq -r \
        'if type=="object" and (.buildVersion|type)=="string" then .buildVersion else "" end')"; then
        c1008_refuse RecycleGenerationUnknown
    fi
    [ "$status_sha" = "$sha" ] || c1008_refuse RecycleGenerationMismatch
    image_count="$(printf '%s' "$owned" | jq -er '[.[] | select(.Config.Labels["com.docker.compose.service"]=="session-runner") | .Image] | unique | length')" \
        || c1008_refuse RecycleGenerationUnknown
    # Temp cleanup can own a state-init and no session-runner. There is no runner image to bind.
    # Main still requires the session-runner image leg.
    if [ "$image_count" = 0 ] && [ "$project" = "$TEMP_PROJECT" ]; then
        C1008_PREVIOUS_SHA="$sha"
        jq -nc --arg sha "$sha" '{statusBuildVersion:$sha,imageTag:null,imageId:null}'
        return 0
    fi
    [ "$image_count" = 1 ] || c1008_refuse RecycleGenerationUnknown
    container_image="$(printf '%s' "$owned" | jq -er '[.[] | select(.Config.Labels["com.docker.compose.service"]=="session-runner") | .Image] | unique | .[0]')" \
        || c1008_refuse RecycleGenerationUnknown
    [[ "$container_image" =~ ^sha256:[0-9a-f]{64}$ ]] || c1008_refuse RecycleGenerationUnknown
    tag="antiphon-server2/session-testing:${sha:0:12}"
    image_id="$(docker image inspect -f '{{.Id}}' "$tag" 2>/dev/null)" || c1008_refuse RecycleGenerationUnknown
    image_id="${image_id//[[:space:]]/}"
    [[ "$image_id" =~ ^sha256:[0-9a-f]{64}$ ]] || c1008_refuse RecycleGenerationUnknown
    [ "$image_id" = "$container_image" ] || c1008_refuse RecycleGenerationMismatch
    C1008_PREVIOUS_SHA="$sha"
    jq -nc --arg sha "$sha" --arg tag "$tag" --arg id "$image_id" \
        '{statusBuildVersion:$sha,imageTag:$tag,imageId:$id}'
}

# Previous roster is this render, not the shipped target contract.
c1008_previous_model() {
    local sha="${1:-}" model source_dir role key expected kinds
    [[ "$sha" =~ ^[0-9a-f]{40}$ ]] || c1008_refuse RecycleGenerationUnknown
    source_dir="$CASE_DIR/compose/${sha:0:12}"
    c1008_compose_source "$sha" "$source_dir" || c1008_refuse RecycleGenerationUnknown
    if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then
        model="$(C1008_COMPOSE_DIR="$source_dir" compose_temp config --format json 2>/dev/null)" || c1008_refuse RecycleGenerationUnknown
    else
        model="$(C1008_COMPOSE_DIR="$source_dir" compose_host config --format json 2>/dev/null)" || c1008_refuse RecycleGenerationUnknown
    fi
    [ -n "$model" ] || c1008_refuse RecycleGenerationUnknown
    kinds="$(printf '%s\n' "$C1008_BIND_KINDS" | jq -Rsc 'split("\n") | map(select(length>0) | split(" ") | {(.[0]): (.[1]=="true")}) | add')" \
        || c1008_refuse RecycleGenerationUnknown
    model="$(printf '%s' "$model" | jq -ce --argjson kinds "$kinds" '
      def boolfield($k): (has($k)|not) or (.[$k]|type)=="boolean";
      def allowed($approved): (keys - $approved | length)==0;
      # Absent target defaults to the source name. A present relative target is kept.
      def secret_dest:
        (if type!="object" then ""
         elif (has("target")|not) then
           if (.source|type)!="string" or .source=="" then error("secret") else .source end
         elif (.target|type)!="string" or .target=="" then error("secret")
         else .target end) as $named
        | if ($named|startswith("/")) then $named else "/run/secrets/"+$named end;
      . as $model |
      if (($model.services["state-init"]|type)!="object") or (($model.services["session-runner"]|type)!="object") or
         ((($model.configs // {})|length)!=0) then error("services") else . end |
      (reduce ["state-init","session-runner"][] as $service ({};
        ($model.services[$service]) as $svc |
        if ($svc.volumes|type)!="array" or
           (($svc.volumes|map(.target)|unique|length)!=($svc.volumes|length)) or
           (($svc.configs // [])|length)!=0 then error("mount set") else . end |
        [ $svc.volumes[] | . as $m |
          if ($m|type)!="object" or (($m|allowed(["type","source","target","read_only","volume","bind"]))|not) or
             (($m|boolfield("read_only"))|not) or ($m.target|type)!="string" or ($m.source|type)!="string"
          then error("mount contract")
          elif $m.type=="volume" then
            if (($model.volumes[$m.source]|type)!="object") or (($model.volumes[$m.source].name|type)!="string") or
               (($m.volume // {})|type)!="object" or ((($m.volume // {})|allowed(["nocopy"]))|not) or
               ((($m.volume // {})|boolfield("nocopy"))|not) or ($m|has("bind"))
            then error("undeclared volume")
            else {kind:"volume",role:$m.source,source:$model.volumes[$m.source].name,target:$m.target,
              rw:(($m.read_only // false)|not),nocopy:($m.volume.nocopy // false)} end
          elif $m.type=="bind" then
            if (($m.source|startswith("/"))|not) then error("relative bind")
            elif ($kinds|has($m.target)|not) then error("unknown bind")
            elif (($m.bind // {})|type)!="object" or ((($m.bind // {})|allowed(["create_host_path"]))|not) or
                 ((($m.bind // {})|boolfield("create_host_path"))|not) or ($m|has("volume"))
            then error("mount contract")
            else {kind:"bind",source:$m.source,target:$m.target,rw:(($m.read_only // false)|not),file:$kinds[$m.target]} end
          else error("mount contract") end ] as $mounts |
        (if $service=="session-runner" then
           if ($svc.tmpfs|type)!="array" or ($svc.secrets|type)!="array" or
              any($svc.tmpfs[]; (type!="string") or (startswith("/")|not)) then error("ephemeral") else . end |
           [$svc.secrets[] | . as $secret |
             (secret_dest) as $target |
             if ($secret|type)!="object" or (($secret|allowed(["source","target"]))|not) or
                ($secret.source|type)!="string" or ($model.secrets[$secret.source]|type)!="object" or
                (($model.secrets[$secret.source]|allowed(["file","name","external"]))|not) or
                ((($model.secrets[$secret.source].external // false)==false)|not) or
                ($model.secrets[$secret.source].file|type)!="string" or
                (($model.secrets[$secret.source].file|startswith("/"))|not) or
                $target!=("/run/secrets/"+$secret.source) then error("secret")
             else {kind:"secret",source:$model.secrets[$secret.source].file,target:$target,rw:false,file:true} end] +
           [$svc.tmpfs[] | {kind:"tmpfs",source:"",target:.,rw:true}]
         else if (($svc.secrets // [])|length)!=0 or (($svc.tmpfs // [])|length)!=0 then error("init ephemeral")
              else [] end end) as $extra |
        if ([($mounts+$extra)[].target]|unique|length)!=(($mounts+$extra)|length) then error("duplicate target") else . end |
        .[$service]=(($mounts+$extra)|sort_by(.target)))) as $topology |
      $model + {c994Topology:{version:1,services:$topology}}')" || c1008_refuse RecycleGenerationUnknown
    for role in work runner-tmp dind-data runner-state; do
        expected="${C1008_PROJECT}_$role"
        printf '%s' "$model" | jq -e --arg role "$role" --arg name "$expected" \
            '.volumes[$role].name==$name and ((.volumes[$role].external // false)==false)' >/dev/null \
            || c1008_refuse RecycleGenerationUnknown
    done
    for role in nuget-packages nuget-scratch npm-content; do
        key="runner-$role"; expected="antiphon-runner-cache-$role"
        printf '%s' "$model" | jq -e --arg key "$key" --arg name "$expected" \
            '.volumes[$key].name==$name and .volumes[$key].external==true' >/dev/null \
            || c1008_refuse RecycleGenerationUnknown
    done
    printf '%s' "$model" | jq -Sc . || c1008_refuse RecycleGenerationUnknown
}

# CARD-1609 D-9. A shipped, versioned topology catalog, independent of source
# history. Inspect chooses only between the two complete supported rosters;
# c1008_owned_mounts still validates every source/type/destination/RW bit.
c1609_temp_topology_model() {
    local owned="${1:-[]}" token=false
    token="$(printf '%s' "$owned" | jq -r '[.[] | select(.Config.Labels["com.docker.compose.service"]=="session-runner") |
        .Mounts[] | select(.Destination=="/run/antiphon/github-token")] | length>0')" || return 2
    jq -ncS --arg project "$TEMP_PROJECT" --argjson owned "$owned" --argjson token "$token" \
        --arg claude "$CLAUDE_OAUTH_TOKEN_PATH" --arg git "$GIT_IDENTITY_PATH" --arg codex "$CODEX_HOME_PATH" \
        --arg github "$GITHUB_TOKEN_DIR_PATH" --arg grok "${RUNNER_GROK_STORE_DIR:-}" \
        --arg key "$DEPLOY_KEY" --arg phone "$PHONE_HOME_SECRET" '
      def volume($role;$target;$copy): {kind:"volume",role:$role,source:(
          if $role|startswith("runner-") and ($role!="runner-state" and $role!="runner-tmp")
          then "antiphon-runner-cache-"+($role|ltrimstr("runner-")) else $project+"_"+$role end),target:$target,rw:true,nocopy:$copy};
      def bind($source;$target;$rw;$file): {kind:"bind",source:$source,target:$target,rw:$rw,file:$file};
      {volumes:(reduce ["work","runner-state","runner-tmp","dind-data","runner-nuget-packages","runner-nuget-scratch","runner-npm-content"][] as $r
          ({}; .[$r]={name:(if $r|startswith("runner-") and ($r!="runner-state" and $r!="runner-tmp")
              then "antiphon-runner-cache-"+($r|ltrimstr("runner-")) else $project+"_"+$r end)})),
       c994Topology:{version:1,services:(if ($owned|length)==0 then {} else
         {"state-init":[volume("work";"/work";false),volume("runner-state";"/runner-state";false),bind($codex;"/codex-home";true;false)],
          "session-runner":([volume("work";"/work";false),volume("runner-state";"/state";false),
            volume("dind-data";"/var/lib/docker";false),volume("runner-tmp";"/tmp";false),
            volume("runner-nuget-packages";"/home/app/.nuget/packages";true),
            volume("runner-nuget-scratch";"/var/cache/antiphon/nuget-scratch";true),
            volume("runner-npm-content";"/home/app/.npm/_cacache";true),
            bind($claude;"/run/antiphon/claude-oauth-token";false;true),
            bind($git;"/run/antiphon/gitconfig";false;true),bind($codex;"/state/codex";true;false),bind($grok;"/state/grok";true;false),
            {kind:"secret",source:$key,target:"/run/secrets/antiphon-deploy-key",rw:false,file:true},
            {kind:"secret",source:$phone,target:"/run/secrets/phone-home",rw:false,file:true},
            {kind:"tmpfs",source:"",target:"/run/antiphon",rw:true}] +
            if $token then [bind($github;"/run/antiphon/github-token";false;false)] else [] end)}
         | with_entries(select(.key as $s | any($owned[]; .Config.Labels["com.docker.compose.service"]==$s)) | .value |= sort_by(.target)) end)}}'
}

# Main recreation retains the source-bound Compose contract.
c1008_compose_model() {
    local model role key expected grok="${RUNNER_GROK_STORE_DIR:-}" sha="${1:-$SHA}" source_dir
    if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then
        c1609_temp_topology_model
        return $?
    fi
    source_dir="$CASE_DIR/compose/${sha:0:12}"
    c1008_compose_source "$sha" "$source_dir" || c1008_refuse RecycleComposeMismatch
    if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then
        model="$(C1008_COMPOSE_DIR="$source_dir" compose_temp config --format json 2>/dev/null)" || c1008_refuse RecycleComposeMismatch
    else
        model="$(C1008_COMPOSE_DIR="$source_dir" compose_host config --format json 2>/dev/null)" || c1008_refuse RecycleComposeMismatch
    fi
    model="$(printf '%s' "$model" | jq -ce --arg claude "$CLAUDE_OAUTH_TOKEN_PATH" --arg git "$GIT_IDENTITY_PATH" \
        --arg codex "$CODEX_HOME_PATH" --arg token "$GITHUB_TOKEN_DIR_PATH" --arg grok "$grok" --arg key "$DEPLOY_KEY" --arg phone "$PHONE_HOME_SECRET" \
        --argjson temp "$([ "$C1008_PROJECT" = "$TEMP_PROJECT" ] && echo true || echo false)" '
      def boolfield($k): (has($k)|not) or (.[$k]|type)=="boolean";
      def allowed($approved): (keys - $approved | length)==0;
      # Absent target defaults to the source name. A present relative target is kept.
      def secret_dest:
        (if type!="object" then ""
         elif (has("target")|not) then
           if (.source|type)!="string" or .source=="" then error("secret") else .source end
         elif (.target|type)!="string" or .target=="" then error("secret")
         else .target end) as $named
        | if ($named|startswith("/")) then $named else "/run/secrets/"+$named end;
      def volume($role;$target;$copy): {kind:"volume",role:$role,target:$target,rw:true,nocopy:$copy};
      def bind($source;$target;$rw;$file): {kind:"bind",source:$source,target:$target,rw:$rw,file:$file};
      . as $model |
      if ($model.volumes|keys)!=(["work","runner-state","runner-tmp","dind-data","runner-nuget-packages","runner-nuget-scratch","runner-npm-content"]|sort) or
         ($model.secrets|keys)!=["antiphon-deploy-key","phone-home"] or (($model.configs // {})|length)!=0
      then error("declaration roster") else . end |
      {"state-init":[volume("work";"/work";false),volume("runner-state";"/runner-state";false),bind($codex;"/codex-home";true;false)],
       "session-runner":([volume("work";"/work";false),volume("runner-state";"/state";false),
         volume("dind-data";"/var/lib/docker";false),volume("runner-tmp";"/tmp";false),
         volume("runner-nuget-packages";"/home/app/.nuget/packages";true),
         volume("runner-nuget-scratch";"/var/cache/antiphon/nuget-scratch";true),
         volume("runner-npm-content";"/home/app/.npm/_cacache";true),
         bind($claude;"/run/antiphon/claude-oauth-token";false;true),
         bind($token;"/run/antiphon/github-token";false;false),
         bind($git;"/run/antiphon/gitconfig";false;true),bind($codex;"/state/codex";true;false)] +
         if $temp then [bind($grok;"/state/grok";true;false)] else [] end)} as $expected |
      (reduce ["state-init","session-runner"][] as $service ({};
        ($model.services[$service]) as $svc |
        if ($svc.volumes|type)!="array" or ($svc.volumes|length)!=($expected[$service]|length) or
          (($svc.volumes|map(.target)|unique|length)!=($svc.volumes|length)) or
          (($svc.configs // [])|length)!=0 then error("mount set") else . end |
        [ $svc.volumes[] | . as $m | ($expected[$service][] | select(.target==$m.target)) as $e |
          if ($m|allowed(["type","source","target","read_only","volume","bind"])) and ($m|boolfield("read_only")) and
            (($m.read_only // false)|not)==$e.rw and
            (if $e.kind=="volume" then $m.type=="volume" and $m.source==$e.role and
              (($m.volume // {})|type)=="object" and (($m.volume // {})|allowed(["nocopy"])) and
              (($m.volume // {})|boolfield("nocopy")) and ($m.volume.nocopy // false)==$e.nocopy and
              ($m|has("bind")|not)
             else $m.type=="bind" and $m.source==$e.source and ($m.source|startswith("/")) and
              (($m.bind // {})|type)=="object" and (($m.bind // {})|allowed(["create_host_path"])) and
              (($m.bind // {})|boolfield("create_host_path")) and ($m|has("volume")|not) end)
          then $e + (if $e.kind=="volume" then {source:$model.volumes[$e.role].name} else {} end)
          else error("mount contract") end ] as $mounts |
        if ($mounts|length)!=($expected[$service]|length) then error("destination") else . end |
        (if $service=="session-runner" then
          if ($svc.tmpfs|type)!="array" or $svc.tmpfs!=["/run/antiphon"] or
            ($svc.secrets|type)!="array" or ($svc.secrets|length)!=2 or
            ($svc.secrets|map(.source)|sort)!=["antiphon-deploy-key","phone-home"] then error("ephemeral") else . end |
          [$svc.secrets[] | . as $secret |
            (if .source=="antiphon-deploy-key" then $key else $phone end) as $source |
            (secret_dest) as $target |
            if (allowed(["source","target"])) and $target==("/run/secrets/"+.source) and
              ($model.secrets[.source]|allowed(["file","name","external"])) and
              (($model.secrets[.source].external // false)==false) and
              $model.secrets[.source].file==$source and
              ($source|startswith("/")) then {kind:"secret",source:$source,target:$target,rw:false,file:true}
            else error("secret") end] + [{kind:"tmpfs",source:"",target:"/run/antiphon",rw:true}]
         else if (($svc.secrets // [])|length)!=0 or (($svc.tmpfs // [])|length)!=0 then error("init ephemeral") else [] end end) as $extra |
        .[$service]=(($mounts+$extra)|sort_by(.target)))) as $topology |
      $model + {c994Topology:{version:1,services:$topology}}')" || c1008_refuse RecycleComposeMismatch
    for role in work runner-tmp dind-data runner-state; do
        expected="${C1008_PROJECT}_$role"
        printf '%s' "$model" | jq -e --arg role "$role" --arg name "$expected" \
            '.volumes[$role].name==$name and ((.volumes[$role].external // false)==false)' >/dev/null \
            || c1008_refuse RecycleComposeMismatch
    done
    for role in nuget-packages nuget-scratch npm-content; do
        key="runner-$role"; expected="antiphon-runner-cache-$role"
        printf '%s' "$model" | jq -e --arg key "$key" --arg name "$expected" \
            '.volumes[$key].name==$name and .volumes[$key].external==true' >/dev/null \
            || c1008_refuse RecycleComposeMismatch
    done
    printf '%s' "$model" | jq -Sc .
}

c1008_container_census() {
    local ids id raw result='[]' seen=''
    ids="$(docker ps -aq --no-trunc 2>/dev/null)" || return 2
    while IFS= read -r id; do
        [ -n "$id" ] || continue
        [[ "$id" =~ ^[0-9a-f]{64}$ ]] || return 2
        [[ " $seen " != *" $id "* ]] || return 2
        seen="$seen $id"
        raw="$(docker inspect "$id" 2>/dev/null)" || return 2
        raw="$(printf '%s' "$raw" | jq -ce --arg id "$id" '
          if type=="array" and length==1 and .[0].Id==$id and
             (.[0].Mounts|type)=="array" and (.[0].State.Running|type)=="boolean" and
             (.[0].Config.Labels|type)=="object" and (.[0].Image|type)=="string" and
             (.[0].Image|test("^sha256:[0-9a-f]{64}$")) and (.[0].State.Status|type)=="string" and
             (.[0].HostConfig.Tmpfs==null or (.[0].HostConfig.Tmpfs|type)=="object") and
             (.[0].HostConfig.Mounts==null or (.[0].HostConfig.Mounts|type)=="array")
          then .[0] | {Id,Image,State:{Running:.State.Running,Status:.State.Status},
            Config:{Labels:{"com.docker.compose.project":.Config.Labels["com.docker.compose.project"],
              "com.docker.compose.service":.Config.Labels["com.docker.compose.service"]}},
            Mounts:[.Mounts[]|{Type,Name,Source,Destination,RW}],
            HostConfig:{Tmpfs:.HostConfig.Tmpfs,Mounts:[.HostConfig.Mounts[]? | select(.Type=="tmpfs") | {Type,Target,ReadOnly,TmpfsOptions}]}}
          else error("container") end')" || return 2
        result="$(printf '%s' "$result" | jq -c --argjson c "$raw" '. + [$c]')" || return 2
    done <<< "$ids"
    printf '%s' "$result"
}

c1008_zero() {
    local body="$1" field value
    for field in sessions runnerSessions queuedTasks; do
        printf '%s' "$body" | jq -e --arg field "$field" \
            'has($field) and (.[$field]|type)=="number" and .[$field]>=0 and (.[$field]|floor)==.[$field]' >/dev/null \
            || c1008_refuse RunnerCounterUnknown
        value="$(printf '%s' "$body" | jq -r --arg field "$field" '.[$field]')"
        [ "$value" = 0 ] || c1008_refuse RunnerBusy
    done
}

c1008_http() {
    # Only task GETs use this reader. Retry that GET, never the census or a phase.
    local path="$1" attempt response code curl_code started elapsed outcome status items excluded retryable http_cap remaining
    for attempt in 1 2 3; do
        http_cap=60
        if [ "${C1609_CENSUS_V2:-0}" = 1 ] && [ -n "${C1609_CENSUS_DEADLINE_MS:-}" ]; then
            remaining=$((C1609_CENSUS_DEADLINE_MS - $(c1609_monotonic_ms)))
            if [ "$remaining" -le 0 ]; then C1008_TASK_ERROR='RecycleTaskCensusUnknown cause=Deadline'; return 2; fi
            if [ "$remaining" -lt 60000 ]; then
                http_cap="$(awk -v ms="$remaining" 'BEGIN { printf "%.3f", ms/1000 }')"
            fi
        fi
        response=''; code=''; curl_code=0; outcome=ok; status=null; items=null; excluded=null; retryable=0
        C1008_HTTP_BODY=''; C1008_TASK_ERROR=''
        started="$(date +%s%3N)"
        response="$(curl -sS --max-time "$http_cap" -w '\n%{http_code}' "${C604_SERVER_ORIGIN:?}$path" 2>/dev/null)" || curl_code=$?
        elapsed=$(( $(date +%s%3N) - started ))
        if [ "$curl_code" != 0 ]; then
            if [ "$curl_code" = 28 ]; then outcome=Timeout; else outcome=Transport; fi
            case "$curl_code" in 28|55|56) retryable=1 ;; esac
        else
            code="${response##*$'\n'}"
            if [[ "$code" =~ ^[0-9]{3}$ ]]; then status="$((10#$code))"; else outcome=Transport; fi
            if [ "$outcome" = ok ]; then
                if [ "$status" -lt 200 ] || [ "$status" -ge 300 ]; then
                    outcome=Http
                    case "$status" in 502|503|504) retryable=1 ;; esac
                else
                    response="${response%$'\n'*}"
                    if [[ "$response" =~ ^[[:space:]]*$ ]]; then outcome=Empty
                    elif ! C1008_HTTP_BODY="$(printf '%s' "$response" | jq -cs 'if length==1 then .[0] else error("body") end' 2>/dev/null)"; then outcome=Malformed
                    else
                        items="$(printf '%s' "$C1008_HTTP_BODY" | jq -c 'if type=="object" and (.items|type)=="array" then .items|length else null end')"
                        excluded="$(printf '%s' "$C1008_HTTP_BODY" | jq -c 'if type=="object" and (.excluded.total|type)=="number" then .excluded.total else null end')"
                    fi
                fi
            fi
        fi
        C1008_CENSUS_READS="$(printf '%s' "$C1008_CENSUS_READS" | jq -c --arg path "$path" --arg outcome "$outcome" \
            --argjson attempt "$attempt" --argjson elapsed "$elapsed" --argjson status "$status" --argjson items "$items" --argjson excluded "$excluded" \
            '. + [{path:$path,attempt:$attempt,elapsedMs:$elapsed,outcome:$outcome,items:$items,excludedTotal:$excluded} + (if $status==null then {} else {status:$status} end)]')" || return 2
        [ "$outcome" != ok ] || return 0
        C1008_HTTP_BODY=''
        if [ "$retryable" = 1 ] && [ "$attempt" -lt 3 ]; then
            if [ "${C1609_CENSUS_V2:-0}" = 1 ] && [ -n "${C1609_CENSUS_DEADLINE_MS:-}" ] &&
                [ "$((C1609_CENSUS_DEADLINE_MS - $(c1609_monotonic_ms)))" -le 1000 ]; then
                C1008_TASK_ERROR='RecycleTaskCensusUnknown cause=Deadline'; return 2
            fi
            sleep 1; continue
        fi
        if [ "$retryable" = 1 ]; then
            C1008_TASK_ERROR="RecycleTaskCensusUnknown cause=Http attempts=$attempt failure=$outcome"
        else C1008_TASK_ERROR="RecycleTaskCensusUnknown cause=$outcome"; fi
        [ "$status" = null ] || C1008_TASK_ERROR+=" status=$status"
        [ "$outcome" != Malformed ] || C1008_TASK_ERROR+=' field=body'
        C1008_TASK_ERROR+=" path=$path elapsedMs=$elapsed"
        return 2
    done
}

c1008_tasks() {
    local code=0 receipt
    C1008_TASK_ERROR=''; C1008_CENSUS_READS='[]'; C1008_TASKS='{}'; C1008_CENSUS_TASKS='{}'
    c1008_tasks_collect || code=$?
    # Approved census facts only, including reads/rows obtained before a refusal.
    receipt="${CASE_DIR:?}/census-${CASE:?}-${C1008_RUNNER}.json"
    if ! jq -n --arg runner "$C1008_RUNNER" --arg phase "$CASE" --arg refusal "$C1008_TASK_ERROR" \
        --argjson reads "$C1008_CENSUS_READS" --argjson tasks "$C1008_CENSUS_TASKS" --argjson snapshot "$C1008_TASKS" \
        --argjson polls "${C1008_LAND_WAIT_POLLS:-0}" \
        '{schema:1,phase:$phase,runnerId:$runner,reads:$reads,tasks:$tasks,snapshot:$snapshot,refusal:$refusal,landWaitPolls:$polls}' > "$receipt"; then
        C1008_TASK_ERROR='RecycleTaskCensusUnknown cause=Transport field=receipt'; return 2
    fi
    [ "$code" != 0 ] || printf '%s' "$C1008_TASKS"
    return "$code"
}

# CARD-1353 D-3/D-4. A land bound to the recycled runner makes the census wait, bounded, instead
# of refusing on the first read: only RecycleLandInFlight (3) is retried, every other refusal is
# immediate. C1008_LAND_WAIT_SECONDS (default 1800) and C1008_LAND_POLL_SECONDS (default 30) take
# the audit-cap digit pattern; anything else refuses RecycleContextInvalid before any read.
# Polls = ceil(wait / poll); the loop counts polls and sleeps poll seconds between them. On expiry
# the refusal keeps its first token: RecycleLandInFlight <id> runner=<runner> waited=<n>polls.
c1008_tasks_wait() {
    local code=0 polls=0 max wait="${C1008_LAND_WAIT_SECONDS:-1800}" poll="${C1008_LAND_POLL_SECONDS:-30}"
    C1008_TASK_ERROR=''
    if ! [[ "$wait" =~ ^[1-9][0-9]{0,6}$ ]] || ! [[ "$poll" =~ ^[1-9][0-9]{0,6}$ ]]; then
        C1008_TASK_ERROR=RecycleContextInvalid; return 2
    fi
    max=$(( (wait + poll - 1) / poll ))
    while :; do
        C1008_LAND_WAIT_POLLS="$polls"
        code=0; c1008_tasks >/dev/null || code=$?
        [ "$code" = 3 ] || break
        if [ "$polls" -ge "$max" ]; then
            C1008_TASK_ERROR="$C1008_TASK_ERROR runner=$C1008_RUNNER waited=${polls}polls"; break
        fi
        printf 'C1008_LAND_WAIT runner=%s reason=%s polls=%s\n' "$C1008_RUNNER" "$C1008_TASK_ERROR" "$polls"
        sleep "$poll"; polls=$((polls + 1))
    done
    C1008_LAND_WAIT_POLLS=''
    return "$code"
}

# CARD-1371. Removal is journaled once ownedRemoved is true or the phase is past the
# container rm. The last census attempt then keeps the walked rows. Earlier attempts
# still retry. An empty or unreadable journal, and every earlier phase, still refuse.
c1008_tasks_containers_removed() {
    [ -n "${C1008_RECORD:-}" ] || return 1
    printf '%s' "$C1008_RECORD" | jq -e '(.ownedRemoved==true) or (.phase=="containersRemoved") or (.phase=="removing") or (.phase=="volumesRemoved") or (.phase=="recreating") or (.phase=="verified")' >/dev/null 2>&1
}

c1008_tasks_collect() {
    # CARD-1371: bounded retries restart both passes; only cross-read Drift is retryable.
    # Keep the attempt inside this function so extracted offline census probes use the real policy.
    local attempt code
    c1008_tasks_collect_attempt() {
    local pass kind path scope envelope excluded id row detail previous='' snapshot scopes rows pending counts land closures status field
    local settled_pass0='' settled_now='' forgiven='' drifts drift
    for pass in 1 2; do
        settled_now=''
        closures='{}'
        for kind in open land; do
        scopes='[]'; rows='{}'; pending="$C1008_PROJECT_ID"; snapshot='{}'; counts='{}'; land='{}'; drifts='{}'
        while [ -n "$pending" ]; do
            scope="${pending%%$'\n'*}"; pending="${pending#"$scope"}"; pending="${pending#$'\n'}"
            printf '%s' "$scopes" | jq -e --arg scope "$scope" 'index($scope)!=null' >/dev/null && continue
            [[ "$scope" =~ ^[0-9a-f-]{36}$ ]] || return 2
            scopes="$(printf '%s' "$scopes" | jq -c --arg scope "$scope" '. + [$scope]')"
            [ "$(printf '%s' "$scopes" | jq length)" -le 1000 ] || {
                C1008_TASK_ERROR="RecycleTaskCensusUnknown cause=ScopeLimit scopes=$(printf '%s' "$scopes" | jq length)"; return 2;
            }
            path="/api/agent-tasks?projectId=$scope&unscoped=include&includeChecks=true"
            if [ "$kind" = open ]; then path+='&status=Queued,Dispatched,Working,Blocked'; else path+='&landPending=true'; fi
            c1008_http "$path" || return 2
            envelope="$C1008_HTTP_BODY"
            field="$(printf '%s' "$envelope" | jq -r --arg scope "$scope" '
                def guid: if type=="string" then test("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$") else false end;
                def count: if type=="number" then .>=0 and floor==. else false end;
                if type!="object" then "envelope"
                elif (.items|type)!="array" then "items"
                elif (.scope|type)!="object" then "scope"
                elif (.excluded|type)!="object" then "excluded"
                elif (.excluded.byProject|type)!="array" then "excluded.byProject"
                elif .scope.projectId!=$scope then "scope.projectId"
                elif .scope.unscoped!="include" then "scope.unscoped"
                elif (.excluded.total|count|not) then "excluded.total"
                elif .excluded.unscoped!=0 or (.excluded.unscoped|type)!="number" then "excluded.unscoped"
                else
                    ([.excluded.byProject[] |
                        if type!="object" then "excluded.byProject.projectId"
                        elif (.projectId|guid|not) or .projectId==$scope then "excluded.byProject.projectId"
                        elif (.count|count|not) or .count==0 then "excluded.byProject.count"
                        else empty end] | first) as $bad |
                    if $bad!=null then $bad
                    elif ([.excluded.byProject[].projectId]|length)!=([.excluded.byProject[].projectId]|unique|length) then "excluded.byProject.projectId"
                    elif ([.excluded.byProject[].count]|add // 0)!=.excluded.total then "excluded.total"
                    else "" end
                end' 2>/dev/null)" || field=envelope
            C1008_TASK_ERROR="RecycleTaskCensusUnknown cause=Malformed field=$field path=$path"
            [ -z "$field" ] || return 2
            while IFS= read -r row; do
                id="$(printf '%s' "$row" | jq -r .projectId)"
                drifts="$(printf '%s' "$drifts" | jq -c --arg id "$id" --arg path "$path" --argjson counts "$counts" --argjson row "$row" '
                    if ($counts|has($id)) and $counts[$id]!=$row.count and (has($id)|not)
                    then .[$id]={expected:$counts[$id],observed:$row.count,path:$path} else . end')" || return 2
                counts="$(printf '%s' "$counts" | jq -c --arg id "$id" --argjson row "$row" 'if has($id) then . else .[$id]=$row.count end')" || return 2
            done < <(printf '%s' "$envelope" | jq -c '.excluded.byProject[]')
            snapshot="$(printf '%s' "$snapshot" | jq -c --arg scope "$scope" --argjson envelope "$envelope" \
                '.[$scope]={ids:($envelope.items|map(.id)|sort),excluded:($envelope.excluded|{total,unscoped,byProject:(.byProject|map({projectId,count}))})}')"
            excluded="$(printf '%s' "$envelope" | jq -r '.excluded.byProject[] | .projectId')" || return 2
            if [ -n "$excluded" ]; then pending="${pending:+$pending$'\n'}$excluded"; fi
            while IFS= read -r row; do
                [ -n "$row" ] || continue
                field="$(printf '%s' "$row" | jq -r --arg scope "$scope" '
                    def guid: if type=="string" then test("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$") else false end;
                    def stamp: .==null or (type=="string" and test("^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\\.[0-9]{1,7})?(Z|[+-][0-9]{2}:[0-9]{2})$"));
                    if type!="object" then "task"
                    else (["id","status","runnerId","projectId","scopeSource","landRequestedAt","landStartedAt"] - keys_unsorted | first) as $missing |
                        if $missing!=null then $missing
                        elif (.id|guid|not) then "id"
                        elif (.status as $s | ["Queued","Dispatched","Working","Blocked","Succeeded","Failed","Canceled"]|index($s)==null) then "status"
                        elif .runnerId!=null and (.runnerId|type)!="string" then "runnerId"
                        elif (.scopeSource as $s | ["Task","Card","None"]|index($s)==null) then "scopeSource"
                        elif (if .scopeSource=="None" then .projectId!=null else .projectId!=$scope end) then "projectId"
                        elif (.landRequestedAt|stamp|not) then "landRequestedAt"
                        elif (.landStartedAt|stamp|not) then "landStartedAt"
                        else "" end
                    end' 2>/dev/null)" || field=task
                C1008_TASK_ERROR="RecycleTaskCensusUnknown cause=Malformed field=$field path=$path"
                [ -z "$field" ] || return 2
                id="$(printf '%s' "$row" | jq -r .id)"
                row="$(printf '%s' "$row" | jq -c '{id,status,runnerId,projectId,scopeSource,landRequestedAt,landStartedAt}')"
                C1008_TASK_ERROR="RecycleTaskCensusUnknown cause=Malformed field=id path=$path"
                printf '%s' "$rows" | jq -e --arg id "$id" --argjson row "$row" \
                    'has($id) and .[$id]!=$row' >/dev/null && return 2
                rows="$(printf '%s' "$rows" | jq -c --arg id "$id" --argjson row "$row" '.[$id]=$row')"
                C1008_CENSUS_TASKS="$(printf '%s' "$C1008_CENSUS_TASKS" | jq -c --arg id "$id" --argjson row "$row" '.[$id]=$row')" || return 2
                status="$(printf '%s' "$row" | jq -r .status)"
                if ! printf '%s' "$row" | jq -e --arg kind "$kind" '
                    if $kind=="open" then (.status as $s | ["Queued","Dispatched","Working","Blocked"]|index($s)!=null)
                    else .landRequestedAt!=null or .landStartedAt!=null end' >/dev/null; then
                    C1008_TASK_ERROR="RecycleTaskCensusUnknown cause=UnfilteredRow id=$id status=$status path=$path"; return 2
                fi
                # CARD-1353 D-1: a pending land is bound work only for a row on the recycled runner, the
                # RecycleBoundTasks predicate. An off-runner land is read and recorded, never refused.
                if printf '%s' "$row" | jq -e --arg runner "$C1008_RUNNER" \
                    '(.landRequestedAt!=null or .landStartedAt!=null) and .runnerId==$runner' >/dev/null; then
                    C1008_TASK_ERROR="RecycleLandInFlight $id"; return 3
                fi
                if printf '%s' "$row" | jq -e --arg runner "$C1008_RUNNER" \
                    '.runnerId==$runner and (.status as $s | ["Queued","Dispatched","Working","Blocked"] | index($s)!=null)' >/dev/null; then
                    C1008_TASK_ERROR="RecycleBoundTasks $id status=$status runner=$C1008_RUNNER"; return 4
                fi
                [ "$kind" = open ] || continue
                c1008_http "/api/agent-tasks/$id" || return 2
                detail="$C1008_HTTP_BODY"
                C1008_TASK_ERROR=RecycleLandUnknown
                # Terminal detail with landRequest null settled after the open list. Status may move.
                printf '%s' "$detail" | jq -e --argjson row "$row" --arg runner "$C1008_RUNNER" '
# C1361 predicate begin
def open_status_move($before;$after;$detail;$runner):
    def open: . as $s | ["Queued","Dispatched","Working","Blocked"] | index($s)!=null;
    def complete: . as $r | ["id","status","runnerId","projectId","scopeSource","landRequestedAt","landStartedAt"] | all(.[]; . as $k | $r|has($k));
    def facts: {id,runnerId,projectId,scopeSource,landRequestedAt,landStartedAt};
    ($before|complete) and ($after|complete) and
    ($before.status|open) and ($after.status|open) and
    $before.runnerId!=$runner and $after.runnerId!=$runner and
    ($before|facts)==($after|facts) and ($detail|has("landRequest")) and
    ($detail.landRequest==null or
        (($detail.landRequest.state as $s | ["Completed","Superseded","Canceled"] | index($s)!=null) and
        ($detail.landRequest.terminalEventId|type)=="string" and
        ($detail.landRequest.terminalEventId|test("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$"))));
# C1361 predicate end
                  has("landRequest") and
                  (.summary|has("id") and has("status") and has("runnerId") and has("projectId") and
                    has("scopeSource") and has("landRequestedAt") and has("landStartedAt")) and
                  (
                    ((.summary|{id,status,runnerId,projectId,scopeSource,landRequestedAt,landStartedAt})==$row)
                    or open_status_move($row;.summary;.;$runner)
                    or (
                      .landRequest==null and
                      ((.summary.status=="Succeeded") or (.summary.status=="Failed") or (.summary.status=="Canceled")) and
                      ((.summary|{id,runnerId,projectId,scopeSource,landRequestedAt,landStartedAt})
                        ==($row|{id,runnerId,projectId,scopeSource,landRequestedAt,landStartedAt}))
                    )
                  )' >/dev/null || return 2
                # Proven no-land: terminal detail and landRequest null. Remember it for the pass compare.
                if printf '%s' "$detail" | jq -e --argjson row "$row" '
                    .landRequest==null and
                    ((.summary.status=="Succeeded") or (.summary.status=="Failed") or (.summary.status=="Canceled"))
                  ' >/dev/null; then
                    settled_now="${settled_now:+$settled_now$'\n'}$id"
                fi
                if printf '%s' "$detail" | jq -e --argjson row "$row" --arg runner "$C1008_RUNNER" '.landRequest!=null and $row.runnerId==$runner and
                    (.landRequest.state as $s | ["Queued","Held","Running","NeedsResolution"] | index($s)!=null)' >/dev/null; then
                    C1008_TASK_ERROR="RecycleLandInFlight $id"; return 3
                fi
                # D-5: an off-runner in-flight state is a valid proof {state, terminalEventId} (the event may be
                # null); a terminal state still needs its GUID event; anything else stays RecycleLandUnknown.
                printf '%s' "$detail" | jq -e '.landRequest==null or
                  (.landRequest.state as $s | ["Queued","Held","Running","NeedsResolution"]|index($s)!=null) or
                  ((.landRequest.state as $s | ["Completed","Superseded","Canceled"]|index($s)!=null) and
                    (.landRequest.terminalEventId|type)=="string" and
                    (.landRequest.terminalEventId|test("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$")))' >/dev/null || return 2
                detail="$(printf '%s' "$detail" | jq -c 'if .landRequest==null then null else .landRequest|{state,terminalEventId} end')" || return 2
                printf '%s' "$land" | jq -e --arg id "$id" --argjson detail "$detail" 'has($id) and .[$id]!=$detail' >/dev/null && return 2
                land="$(printf '%s' "$land" | jq -c --arg id "$id" --argjson detail "$detail" '.[$id]=$detail')" || return 2
                C1008_CENSUS_TASKS="$(printf '%s' "$C1008_CENSUS_TASKS" | jq -c --arg id "$id" --argjson detail "$detail" '.[$id].landRequest=$detail')" || return 2
            done < <(printf '%s' "$envelope" | jq -c '.items[]')
        done
        # Local shapes and every binding/land guard take precedence over cross-read drift.
        drifts="$(printf '%s' "$drifts" | jq -c --argjson counts "$counts" --argjson rows "$rows" --arg path "$path" '
            reduce ($counts|keys[]) as $id (.;
                ([$rows[]|select(.projectId==$id)]|length) as $actual |
                if $counts[$id]!=$actual and (has($id)|not)
                then .[$id]={expected:$counts[$id],observed:$actual,path:$path} else . end)')" || return 2
        drift="$(printf '%s' "$drifts" | jq -r 'to_entries|sort_by(.key)|first // empty | "project=\(.key) expected=\(.value.expected) observed=\(.value.observed) path=\(.value.path)"')" || return 2
        if [ -n "$drift" ]; then
            C1008_TASK_ERROR="RecycleTaskCensusUnknown cause=Drift field=excluded.byProject.count $drift"
            # Attempts 1 and 2 always retry. Attempt 3 refuses until the journal says
            # the containers are gone, then keeps these rows. Binding and land already ran.
            # v2 volume-delete census never treats removed containers as permission to continue.
            if [ "${C1609_CENSUS_V2:-}" = 1 ] || [ "$attempt" -lt 3 ] || ! c1008_tasks_containers_removed; then return 2; fi
            C1008_TASK_ERROR=''
        fi
        # CARD-1353 D-2: the compared land closure keeps bound rows only and no scopes entry, so an
        # off-runner land requested between the passes or between the proofs cannot end Unstable.
        # C1008_CENSUS_TASKS (the receipt) and the per-scope count reconciliation above stay complete.
        # CARD-1693 / CARD-1697: for either runner the compared open closure keeps bound rows only and no
        # scopes entry, like the land closure, so off-runner work moving between the passes cannot end
        # Unstable. Every row is still read and receipted; a bound open row or land refuses above.
        snapshot="$(printf '%s' "$snapshot" | jq -Sc --arg kind "$kind" --arg runner "$C1008_RUNNER" --argjson rows "$rows" --argjson land "$land" \
            'if $kind=="open" then
                 {scopes:{},tasks:($rows | with_entries(select(.value.runnerId==$runner))),
                  land:($land | with_entries(select(.key as $id | $rows[$id].runnerId==$runner)))}
             else {tasks:($rows | with_entries(select(.value.runnerId==$runner)))} end')" || return 2
        closures="$(printf '%s' "$closures" | jq -Sc --arg kind "$kind" --argjson snapshot "$snapshot" '.[$kind]=$snapshot')" || return 2
        C1008_TASKS="$closures"
        done
        snapshot="$closures"
        if [ "$pass" = 1 ]; then settled_pass0="$settled_now"; fi
        # A pass-0 settled-without-land task may be absent from the pass-1 open list.
        # A pass-1 task with landRequest null, outside landPending, and no land timestamp may appear.
        # Status-only changes are reconciled below; every residual difference still refuses.
        if [ "$pass" = 2 ] && [ "$snapshot" != "$previous" ] && [ -n "$settled_pass0" ]; then
            if forgiven="$(printf '%s' "$previous" | jq -Sc --argjson current "$snapshot" --arg ids "$settled_pass0" '
                . as $prev
                | ($ids | split("\n") | map(select(length>0)) | unique) as $settled
                | [ $settled[] | select(. as $id | (($current.open.tasks | has($id)) | not) and ($prev.open.tasks | has($id))) ] as $gone
                | if ($gone | length) == 0 then $prev
                  else
                    $prev
                    | .open.tasks |= delpaths([$gone[] | [.]])
                    | .open.land |= delpaths([$gone[] | [.]])
                    | .open.scopes |= with_entries(.value.ids |= map(select(. as $id | ($gone | index($id)) == null)))
                  end
            ')"; then
                previous="$forgiven"
            fi
        fi
        if [ "$pass" = 2 ] && [ "$snapshot" != "$previous" ]; then
            if forgiven="$(printf '%s' "$previous" | jq -Sc --argjson current "$snapshot" '
                . as $prev
                | [ $current.open.tasks | keys[] | select(. as $id | ($prev.open.tasks | has($id) | not)) ] as $appeared
                | [ $appeared[] | select(. as $id |
                    ($current.open.land | has($id)) and ($current.open.land[$id] == null)
                    and (($current.land.tasks | has($id)) | not)
                    and ($current.open.tasks[$id].landRequestedAt == null)
                    and ($current.open.tasks[$id].landStartedAt == null)
                  ) ] as $fresh
                | if ($fresh | length) == 0 then $prev
                  else
                    $prev
                    | .open.tasks += ($current.open.tasks | with_entries(select(.key as $k | ($fresh | index($k)) != null)))
                    | .open.land += ($current.open.land | with_entries(select(.key as $k | ($fresh | index($k)) != null)))
                    | .open.scopes |= with_entries(
                        .key as $scope
                        | .value.ids = (
                            (.value.ids + [ ($current.open.scopes[$scope].ids // [])[] | select(. as $id | ($fresh | index($id)) != null) ])
                            | unique | sort
                          )
                      )
                  end
            ')"; then
                previous="$forgiven"
            fi
        fi
        if [ "$pass" = 2 ] && [ "$snapshot" != "$previous" ]; then
            previous="$(printf '%s' "$previous" | jq -Sc --argjson current "$snapshot" --arg runner "$C1008_RUNNER" '
# C1361 predicate begin
def open_status_move($before;$after;$detail;$runner):
    def open: . as $s | ["Queued","Dispatched","Working","Blocked"] | index($s)!=null;
    def complete: . as $r | ["id","status","runnerId","projectId","scopeSource","landRequestedAt","landStartedAt"] | all(.[]; . as $k | $r|has($k));
    def facts: {id,runnerId,projectId,scopeSource,landRequestedAt,landStartedAt};
    ($before|complete) and ($after|complete) and
    ($before.status|open) and ($after.status|open) and
    $before.runnerId!=$runner and $after.runnerId!=$runner and
    ($before|facts)==($after|facts) and ($detail|has("landRequest")) and
    ($detail.landRequest==null or
        (($detail.landRequest.state as $s | ["Completed","Superseded","Canceled"] | index($s)!=null) and
        ($detail.landRequest.terminalEventId|type)=="string" and
        ($detail.landRequest.terminalEventId|test("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$"))));
# C1361 predicate end
# C1361 reconciliation begin
                reduce (.open.tasks|keys[]) as $id (.;
                    if ($current.open.tasks|has($id)) and (.open.land|has($id)) and ($current.open.land|has($id)) and
                        .open.land[$id]==$current.open.land[$id] and
                        open_status_move(.open.tasks[$id];$current.open.tasks[$id];{landRequest:$current.open.land[$id]};$runner)
                    then .open.tasks[$id].status=$current.open.tasks[$id].status else . end)
# C1361 reconciliation end
            ')" || { C1008_TASK_ERROR=RecycleLandUnknown; return 2; }
        fi
        if [ "$pass" = 2 ] && [ "$snapshot" != "$previous" ]; then C1008_TASK_ERROR='RecycleTaskCensusUnknown cause=Unstable'; return 2; fi
        previous="$snapshot"
    done
    C1008_TASK_ERROR=''
    }
    if [ "${C1609_CENSUS_V2:-}" = 1 ]; then
        c1609_census_v2_loop || return $?
        return 0
    fi
    for attempt in 1 2 3; do
        code=0; c1008_tasks_collect_attempt || code=$?
        if [ "$code" = 0 ] || [[ "$C1008_TASK_ERROR" != 'RecycleTaskCensusUnknown cause=Drift '* ]] || [ "$attempt" = 3 ]; then return "$code"; fi
        sleep 30 || return 2
    done
}

# CARD-1105 / CARD-1197 / CARD-1399. Once removal has been journaled, other runners may finish
# or open tasks. containersRemoved, removing, volumesRemoved, recreating and verified share
# that compare, the same post-removal phases as c1008_tasks_containers_removed. A journal
# task that is still open must still match, including its runner. stopped and every earlier
# phase keep the byte compare. A missing phase, or tasks that are not an object, refuses.
c1008_tasks_match_record() {
    local tasks="$1" phase="" saved="" live_norm="" saved_norm=""
    saved="$(printf '%s' "$C1008_RECORD" | jq -c '.tasks' 2>/dev/null)" || return 1
    phase="$(printf '%s' "$C1008_RECORD" | jq -r 'if (.phase|type)=="string" then .phase else "" end' 2>/dev/null)" || return 1
    printf '%s' "$saved" | jq -e 'type=="object"' >/dev/null 2>&1 || return 1
    printf '%s' "$tasks" | jq -e 'type=="object"' >/dev/null 2>&1 || return 1
    [ -n "$phase" ] || return 1
    if [ "$phase" != "containersRemoved" ] && [ "$phase" != "removing" ] && [ "$phase" != "volumesRemoved" ] && [ "$phase" != "recreating" ] && [ "$phase" != "verified" ]; then
        live_norm="$(printf '%s' "$tasks" | jq -Sc . 2>/dev/null)" || return 1
        saved_norm="$(printf '%s' "$saved" | jq -Sc . 2>/dev/null)" || return 1
        [ "$live_norm" = "$saved_norm" ]
        return
    fi
    printf '%s' "$tasks" | jq -e --argjson saved "$saved" --arg runner "$C1008_RUNNER" '
        def row: {id,status,runnerId,projectId,scopeSource,landRequestedAt,landStartedAt};
        . as $live | $saved as $old |
        ($old.open.tasks|type)=="object" and ($old.open.land|type)=="object" and ($old.land.tasks|type)=="object" and
        ($live.open.tasks|type)=="object" and ($live.open.land|type)=="object" and ($live.land.tasks|type)=="object" and
        ([$live.open.tasks|to_entries[]|select(.value.runnerId==$runner)|.key]
            | all(. as $id | $old.open.tasks|has($id))) and
        ([$old.open.tasks|keys[]] | all(. as $id |
            ($live.open.tasks|has($id)|not) or
            ((($old.open.tasks[$id]|row)==($live.open.tasks[$id]|row)) and
             ($old.open.land|has($id)) and ($live.open.land|has($id)) and
             ($old.open.land[$id]==$live.open.land[$id])))) and
        ([$live.land.tasks|keys[]] | all(. as $id |
            ($old.land.tasks|has($id)) and ($old.land.tasks[$id]==$live.land.tasks[$id]))) and
        ([$old.land.tasks|keys[]] | all(. as $id |
            ($live.land.tasks|has($id)|not) or ($old.land.tasks[$id]==$live.land.tasks[$id])))
    ' >/dev/null 2>&1
}

c1008_status_proof() {
    local body counterpart census ids stamp saved code tasks normalized expected_stamp
    body="$(c849_status_body "$C1008_RUNNER")" || c1008_refuse RunnerStatusMissing
    census="$(c1008_container_census)" || c1008_refuse RecycleVolumeCensusUnknown
    ids="$(printf '%s' "$census" | jq -c --arg project "$C1008_PROJECT" \
        '[.[]|select(.Config.Labels["com.docker.compose.project"]==$project)]')"
    if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then
        stamp="$(printf '%s' "$body" | jq -r '.retiredAt // empty')"
        [[ "$stamp" =~ ^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]{1,9})?(Z|[+-][0-9]{2}:[0-9]{2})$ ]] || c1008_refuse TempRunnerNotRetired
        [ -n "${C590_TEMP_RETIRED_AT:-}" ] || c1008_refuse TempRunnerNotRetired
        normalized="$(date -u -d "$stamp" +%Y-%m-%dT%H:%M:%S.%NZ 2>/dev/null)" || c1008_refuse TempRunnerNotRetired
        expected_stamp="$(date -u -d "$C590_TEMP_RETIRED_AT" +%Y-%m-%dT%H:%M:%S.%NZ 2>/dev/null)" || c1008_refuse TempRunnerNotRetired
        [ "$normalized" = "$expected_stamp" ] || c1008_refuse TempRunnerRetirementChanged
        if [ "${C1008_RESUME:-0}" = 1 ]; then
            [ "$normalized" = "$(printf '%s' "$C1008_RECORD" | jq -r .retiredAt)" ] || c1008_refuse RecycleResumeMismatch
        fi
        printf '%s' "$body" | jq -e '.draining==true and .retireWhenIdle==true and .redirectTo=="server2" and .acceptingNewWork==false' >/dev/null \
            || c1008_refuse TempRunnerDrainConflict
        if printf '%s' "$body" | jq -e 'has("runnerSessions") and .runnerSessions==null' >/dev/null; then
            [ "$(printf '%s' "$ids" | jq length)" = 0 ] || c1008_refuse RunnerCounterUnknown
            printf '%s' "$body" | jq -e '.available==false and .dispatchEligible==false and .acceptingNewWork==false' >/dev/null \
                || c1008_refuse RunnerCounterUnknown
            body="$(printf '%s' "$body" | jq '.runnerSessions=0')"
        fi
        c1008_zero "$body"
        counterpart="$(c849_status_body server2)" || c1008_refuse RunnerStatusMissing
    else
        printf '%s' "$body" | jq -e '.draining==true and .retireWhenIdle==false and .redirectTo=="server2-temp" and .acceptingNewWork==false and .retiredAt==null' >/dev/null \
            || c1008_refuse RecycleRoutingActive
        printf '%s' "$body" | jq -e '(.runnerStoreId|type)=="string" and
            (.runnerStoreId|test("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$"))' >/dev/null \
            || c1008_refuse RecycleContainerStateUnknown
        if [ "${C1008_RESUME:-0}" = 1 ] || [ "${C1008_ACTIVE:-0}" = 1 ]; then
            [ "$(printf '%s' "$body" | jq -r .runnerStoreId)" = "$(printf '%s' "$C1008_RECORD" | jq -r .liveZero.runnerStoreId)" ] \
                || c1008_refuse RecycleResumeMismatch
        fi
        if printf '%s' "$body" | jq -e 'has("runnerSessions") and .runnerSessions==null' >/dev/null; then
            saved="$(printf '%s' "$C1008_RECORD" | jq -r '.phase')"
            printf '%s' "$body" | jq -e '.available==false and .dispatchEligible==false' >/dev/null \
                || c1008_refuse RunnerCounterUnknown
            case "$saved" in stopped|containersRemoved|removing|volumesRemoved|recreating|verified) ;; *) c1008_refuse RunnerCounterUnknown ;; esac
            printf '%s' "$C1008_RECORD" | jq -e '.liveZero.runnerSessions==0 and .liveZero.sessions==0 and .liveZero.queuedTasks==0' >/dev/null \
                || c1008_refuse RecycleResumeMismatch
            printf '%s' "$C1008_RECORD" | jq -e --arg phase "$saved" '. as $saved | all(.owned[]; .Id as $id |
                any($saved.stopReceipts[]; .==$id) and ($phase=="stopped" or any($saved.removeReceipts[]; .==$id)))' >/dev/null 2>&1 \
                || c1008_refuse RecycleResumeMismatch
            if [ "$saved" = recreating ] || [ "$saved" = verified ]; then
                [ "$(printf '%s' "$ids" | jq -Sc '[.[]|select(.Config.Labels["com.docker.compose.service"]!="build-slots")|{Id,Image,Mounts:(.Mounts|sort_by(.Destination)),HostConfig}]|sort_by(.Id)')" = \
                  "$(printf '%s' "$C1008_RECORD" | jq -Sc '[.recreated.owned[]|{Id,Image,Mounts:(.Mounts|sort_by(.Destination)),HostConfig}]|sort_by(.Id)')" ] || c1008_refuse RecycleResumeMismatch
            elif [ "$saved" = stopped ]; then
                c1008_spill_record || c1008_refuse RecycleReceiptUnavailable
                printf '%s' "$ids" | jq -e --slurpfile saved "$CASE_DIR/saved-record.json" 'all(.[];
                    .Config.Labels["com.docker.compose.service"]=="build-slots" or
                    (. as $c | .State.Running==false and .State.Status=="exited" and
                     any($saved[0].owned[]; .Id==$c.Id and .Image==$c.Image and .Mounts==$c.Mounts and .Topology.version==1 and .HostConfig==$c.HostConfig)))' >/dev/null || c1008_refuse RecycleResumeMismatch
            else
                printf '%s' "$C1008_RECORD" | jq -e '.ownedRemoved==true' >/dev/null || c1008_refuse RecycleResumeMismatch
                [ "$(printf '%s' "$ids" | jq '[.[]|select(.Config.Labels["com.docker.compose.service"]!="build-slots")]|length')" = 0 ] || c1008_refuse RecycleResumeMismatch
            fi
            body="$(printf '%s' "$body" | jq '.runnerSessions=0')"
        fi
        c1008_zero "$body"
        counterpart="$(c849_status_body server2-temp)" || c1008_refuse RunnerStatusMissing
    fi
    printf '%s' "$counterpart" | jq -e '.acceptingNewWork==true and .available==true and .dispatchEligible==true and .draining==false and .retiredAt==null' >/dev/null \
        || c1008_refuse RecycleRoutingActive
    code=0; c1008_tasks_wait || code=$?
    [ "$code" = 0 ] || c1008_refuse "$C1008_TASK_ERROR"
    tasks="$C1008_TASKS"
    if [ "${C1008_ACTIVE:-0}" = 1 ] || [ "${C1008_RESUME:-0}" = 1 ]; then
        c1008_tasks_match_record "$tasks" || c1008_refuse "RecycleTaskCensusUnknown cause=Unstable"
    fi
    C1008_STATUS="$(printf '%s' "$body" | jq -c '{runnerId,runnerStoreId,epoch,available,dispatchEligible,acceptingNewWork,
        draining,redirectTo,retireWhenIdle,retiredAt,sessions,runnerSessions,queuedTasks,buildVersion}')"
    C1008_CENSUS="$census"; C1008_TASKS="$tasks"; C1008_RETIRED_AT="${normalized:-}"
}

# CARD-1316. A clean standing server2 volume (800 repositories) measured 5225 s.
# The old 3000 s cap returned status 124 on that volume. Default 10800 s. Override
# with C1008_AUDIT_TIMEOUT_SECONDS: a positive integer of at most 7 digits. Anything
# else refuses RecycleGitAuditUnknown before timeout runs.
c1008_resolve_audit_cap() {
    local cap="${C1008_AUDIT_TIMEOUT_SECONDS:-10800}"
    case "$cap" in
        [1-9]|[1-9][0-9]|[1-9][0-9][0-9]|[1-9][0-9][0-9][0-9]|[1-9][0-9][0-9][0-9][0-9]|[1-9][0-9][0-9][0-9][0-9][0-9]|[1-9][0-9][0-9][0-9][0-9][0-9][0-9])
            printf '%s\n' "$cap"
            ;;
        *)
            printf 'audit check=audit-timeout status=2 repo=.\nRecycleGitAuditUnknown\n'
            return 2
            ;;
    esac
}

c1008_git_program() {
    local LC_ALL=C program insert file stub prefix suffix
    program="$(cat <<'C1008_GIT'
# CARD-1105 / CARD-1316. One overall budget for the whole audit. A clean standing
# server2 volume (800 repositories) measured 5225 s, so the default is 10800 s
# (C1008_AUDIT_TIMEOUT_SECONDS, resolved by c1008_resolve_audit_cap on the host).
# The read-only OLD-volume replay took 1404 s at load 17. The deploy-server2 command does
# not wrap redeploy-old's deploy-parent in a wall deadline. The live bridge's ssh (C590Bridge) waits
# until ssh exits: ConnectTimeout only bounds the handshake, and ServerAlive
# disconnects only when the server stops answering. docker start -a waits until
# this helper exits. Status 124 or 137 is RecycleGitAuditUnknown, never a pass.
set -u
c1008_audit_body=''
IFS= read -r -d '' c1008_audit_body <<'C1008_AUDIT_BODY' || :
set -euo pipefail
export GIT_OPTIONAL_LOCKS=0 GIT_NO_LAZY_FETCH=1 GIT_TERMINAL_PROMPT=0 LC_ALL=C
export GIT_CONFIG_SYSTEM=/dev/null GIT_CONFIG_GLOBAL=/dev/null
export GIT_CONFIG_NOSYSTEM=1 GIT_ATTR_NOSYSTEM=1 GIT_NO_REPLACE_OBJECTS=1
unset GIT_CONFIG_PARAMETERS GIT_EXTERNAL_DIFF
# A commit-graph can answer parent/tree lookups for a commit whose object is gone.
# Every Git call reads the objects themselves.
export GIT_CONFIG_COUNT=7 GIT_CONFIG_KEY_0=core.commitGraph GIT_CONFIG_VALUE_0=false
export GIT_CONFIG_KEY_1=gc.writeCommitGraph GIT_CONFIG_VALUE_1=false
export GIT_CONFIG_KEY_2=core.hooksPath GIT_CONFIG_VALUE_2=/dev/null
export GIT_CONFIG_KEY_3=core.fsmonitor GIT_CONFIG_VALUE_3=false
export GIT_CONFIG_KEY_4=core.attributesFile GIT_CONFIG_VALUE_4=/dev/null
export GIT_CONFIG_KEY_5=diff.external GIT_CONFIG_VALUE_5=
export GIT_CONFIG_KEY_6=submodule.recurse GIT_CONFIG_VALUE_6=false
root=''
# The session runner mounts its runner-tmp volume at /tmp. c1008_audit mounts that
# volume read-only at C1008_TMP_MOUNT (only when the volume exists); a linked
# checkout the runner registered under runner_tmp is read there.
runner_tmp=/tmp
tmp_root=''
scratch=''
audit_check=unclassified
audit_repo=''
repos=0
partial_repos=0
top=''
top_bare=''
declare -A dirty_seen=() common_seen=() common_repo=() work_trees=() git_dirs=() tmp_registered=()
declare -A selector_parents=() audited_checkouts=()
tmp_nested=()
path_out=''
commons=()
commons_fetched=0
# Every origin proof fetch together may take this many milliseconds (each one also
# stops at 300 s); once spent, the remaining common directories compare only their
# present heads, which can only refuse more.
fetch_left_ms=600000
proof_dir=''
fetched=()
present=()
comparisons=()
cmp=()
dirty_pids=()
dirty_paths=()
dirty_next=0
# Receipt paths are relative to the work volume. A credential-shaped component is
# replaced. A path outside the volume is "?".
rel_repo() {
    local path="$1" rest part lower out
    case "$path" in
        *[[:cntrl:]]*) printf '?'; return 0 ;;
    esac
    [ -n "$root" ] || { printf '?'; return 0; }
    out=''
    case "$path" in
        "$root") printf '.'; return 0 ;;
        "$root"/*) rest="${path#"$root"/}" ;;
        *)
            # A checkout in the runner's tmp volume is named by its runner path.
            if [ -n "$tmp_root" ] && [[ "$path/" == "$tmp_root/"* ]]; then
                rest="${path#"$tmp_root"}"; rest="${rest#/}"; out='/tmp'
                [ -n "$rest" ] || { printf '/tmp'; return 0; }
            else
                printf '?'; return 0
            fi
            ;;
    esac
    local IFS=/
    local -a parts=()
    read -r -a parts <<< "$rest"
    for part in "${parts[@]}"; do
        lower="${part,,}"
        case "$lower" in
            *credential*|*token*|*secret*|*password*|ghp_*|gho_*|ghu_*|ghs_*|ghr_*|github_pat_*) part=REDACTED ;;
        esac
        if [ -z "$out" ]; then out="$part"; else out="$out/$part"; fi
    done
    printf '%s' "$out"
}
# Proof keys must be relative. A physical /work path never starts with a
# literal ./ component, so ./tmp cannot alias a work-volume repository.
proof_repo() {
    local rel
    rel="$(rel_repo "$1")" || return 1
    case "$rel" in /tmp|/tmp/*) rel=".$rel" ;; esac
    printf '%s' "$rel"
}
audit_git_status() {
    local filters="$1" status=0 key
    shift
    local -a overrides=()
    # Attributes in the repo can still select a filter, including one defined
    # by an include or config.worktree. Override its commands at the same Git
    # config scope used for status. An unrepresentable key refuses the audit.
    "$@" config --includes --null --name-only --get-regexp '^filter\..*\.(clean|smudge|process|required)$' > "$filters" || status=$?
    case "$status" in 0|1) ;; *) return "$status" ;; esac
    while IFS= read -r -d '' key; do
        [[ "$key" =~ ^filter\.[A-Za-z0-9._-]+\.(clean|smudge|process|required)$ ]] || return 2
        case "$key" in
            *.required) overrides+=(-c "$key=false") ;;
            *) overrides+=(-c "$key=") ;;
        esac
    done < "$filters"
    # Gitlinks are already refused by the index-mode check. Keep staged
    # gitlink changes visible, without probing the submodule's working files.
    "$@" "${overrides[@]}" status --porcelain --untracked-files=all --ignore-submodules=dirty
}
audit_status_stderr() {
    local file="$1" line='' name lower
    local shell_missing='^([^[:cntrl:]]{1,80}: (line )?[0-9]+: )?([A-Za-z0-9_.+/-]{1,160}): (command not found|not found|No such file or directory)$'
    local git_missing='^(error|fatal): cannot (run|exec) ([A-Za-z0-9_.+/-]{1,160}): No such file or directory$'
    local env_missing="^(.*[/])?env: '([A-Za-z0-9_.+/-]{1,160})': No such file or directory$"
    [ -s "$file" ] || return 0
    # Stderr can contain paths, URLs or arbitrary repository text. Retain
    # only a recognized missing-executable basename from a complete line.
    while IFS= read -r line; do
        if [[ "$line" =~ $shell_missing ]]; then
            name="${BASH_REMATCH[3]##*/}"
        elif [[ "$line" =~ $git_missing ]]; then
            name="${BASH_REMATCH[3]##*/}"
        elif [[ "$line" =~ $env_missing ]]; then
            name="${BASH_REMATCH[2]##*/}"
        else
            name=''
        fi
        lower="${name,,}"
        case "$lower" in
            *credential*|*token*|*secret*|*password*|gh[pousr]_*|github_pat_*|glpat-*|xox*|sk-*|akia*|eyj*) name='' ;;
        esac
        if [[ "$name" =~ ^[A-Za-z0-9_][A-Za-z0-9_.+-]{0,63}$ ]]; then
            printf 'missing-executable:%s' "$name"
            return 0
        fi
    done < "$file"
    printf redacted
}
fail() {
    trap - ERR
    printf 'audit check=%s status=%s repo=%s%s\n' "${audit_check:-unclassified}" "${1:-}" "$(rel_repo "${audit_repo:-}")" "${2:-}"
    printf 'RecycleGitAuditUnknown\n'
    exit 2
}
# The same component names as rel_repo. Used after the safe-character reduction,
# which can expose a token that punctuation had hidden from the first pass.
redact_audit_path() {
    local rest="$1" part lower out=''
    local IFS=/
    local -a parts=()
    read -r -a parts <<< "$rest"
    for part in "${parts[@]}"; do
        lower="${part,,}"
        case "$lower" in
            *credential*|*token*|*secret*|*password*|ghp_*|gho_*|ghu_*|ghs_*|ghr_*|github_pat_*) part=REDACTED ;;
        esac
        if [ -z "$out" ]; then out="$part"; else out="$out/$part"; fi
    done
    printf '%s' "$out"
}
# Find still refuses when it cannot read a directory. Name the first one in the
# allow-listed diagnosis and how many there are. Do not skip them.
refuse_unreadable() {
    local status="$1" line path safe count=0 first=''
    while IFS= read -r line || [ -n "$line" ]; do
        [[ "$line" =~ ^find:\ \'(.+)\':\ Permission\ denied$ ]] || continue
        path="${BASH_REMATCH[1]}"
        [ -d "$path" ] || continue
        count=$((count + 1))
        if [ -z "$first" ]; then first="$path"; fi
    done < "$scratch/find-err"
    if [ "$count" -eq 0 ]; then
        fail "$status"
    fi
    safe="$(rel_repo "$first")"
    if [[ ! "$safe" =~ ^[A-Za-z0-9._/-]+$ ]]; then
        safe="$(printf '%s' "$safe" | tr -cd 'A-Za-z0-9._/-')"
        [ -n "$safe" ] || safe='.'
    fi
    safe="$(redact_audit_path "$safe")"
    trap - ERR
    printf 'audit check=find-repositories status=1 repo=%s reason=unreadable-%s\n' "$safe" "$count"
    printf 'RecycleGitAuditUnknown\n'
    exit 2
}
find_repositories() {
    local status=0
    : > "$scratch/find-err" || fail 2
    find -P "$@" 2>"$scratch/find-err" || status=$?
    [ "$status" -eq 0 ] || refuse_unreadable "$status"
}
refuse_unknown() {
    trap - ERR
    printf 'audit check=%s status=%s repo=%s%s\n' "$1" "$2" "$(rel_repo "$3")" "${4:+ $4}"
    printf 'RecycleGitAuditUnknown\n'
    exit 2
}
# consider_gitdir classifies a linked admin without changing audit_repo, which
# consider_common set to the checkout. Name that admin (relative, redacted).
refuse_gitdir_entry() {
    refuse_unknown gitdir-entry 0 "$audit_repo" "admin=$(rel_repo "$1")"
}
refuse_dirty() {
    trap - ERR
    printf 'audit check=%s status=0 repo=%s\n' "$1" "$(rel_repo "$2")"
    printf 'RecycleWorktreeDirty\n'
    exit 2
}
refuse_unpublished() {
    trap - ERR
    local detail="${3:-}" recovery=''
    case "$detail" in
        *gone-tracking=[1-9]*|*unadvertised-local=[1-9]*)
            recovery=' recovery=publish-the-original-commit-to-an-origin-archive-branch-then-preview-again'
            ;;
    esac
    printf 'audit check=%s status=0 repo=%s%s%s\n' "${2:-rev-list}" "$(rel_repo "$1")" "${detail:+ $detail}" "$recovery"
    printf 'RecycleUnpublishedWork\n'
    exit 2
}
digest() { printf '%s' "$1" | sha256sum | cut -d' ' -f1; }
# CARD-1105 repair 8. A path printed by a command, byte for byte: command substitution
# drops trailing newlines, so a sentinel follows the output and the command's own
# status is kept (a failed read never becomes an empty or different path). The command
# ends its path with one newline. Sets path_out. A path holding a control character
# (newline, CR, tab, ...) is unsupported and returns 3: refused, never normalized.
path_of() {
    path_out="$("$@" && printf x)" || { path_out=''; return 1; }
    [[ "$path_out" == *$'\n'x ]] || { path_out=''; return 1; }
    path_out="${path_out%$'\n'x}"
    case "$path_out" in ''|*[[:cntrl:]]*) path_out=''; return 3 ;; esac
}
# A path recorded in a file (a worktree's gitdir, a .git pointer), byte for byte:
# command substitution would also drop NUL bytes, so the text must be as long as the
# file. Git ends the record with one newline. Sets path_out; a NUL, an empty record or
# any other control character returns 1, a failed read 2.
read_record() {
    local size
    path_out=''
    size="$(stat -c %s -- "$1")" && [[ "$size" =~ ^[0-9]+$ ]] || return 2
    path_out="$(cat -- "$1" && printf x)" || { path_out=''; return 2; }
    path_out="${path_out%x}"
    [ "${#path_out}" = "$size" ] || { path_out=''; return 1; }
    path_out="${path_out%$'\n'}"
    case "$path_out" in ''|*[[:cntrl:]]*) path_out=''; return 1 ;; esac
}
# Selector test repositories are disposable only inside their enclosing checkout's
# own ignored scratch root, with no remote of any name. The enclosing checkout must
# remain in the ordinary audit roster: its content and every recovery tip still
# have to pass before retirement can become Ready. Inventory uses this same roster;
# it does not grant publication or bypass the later full read-only audit.
selector_fixture() {
    local rep="$1" parent rel remote_status=0
    selector_parent=''
    [ "${C1609_CONTENT_V2:-}" = 1 ] || return 1
    [ "$gitdir" = "$top" ] && [ "$gitdir" = "$rep/.git" ] &&
        [ -d "$gitdir" ] && [ ! -L "$gitdir" ] || return 1
    path_of git -C "$rep" rev-parse --show-toplevel 2>/dev/null || return 1
    [ "$path_out" = "$rep" ] || return 1
    path_of git -C "${rep%/*}" rev-parse --show-toplevel 2>/dev/null || return 1
    parent="$path_out"
    [[ "$parent/" == "$root/"* ]] || return 1
    case "$rep" in "$parent"/.antiphon/selector-evidence/*) ;; *) return 1 ;; esac
    rel="${rep#"$parent"/}"
    git -C "$parent" check-ignore -q -- .antiphon/selector-evidence/ || return 1
    # Check each path separately: check-ignore with multiple arguments succeeds
    # when only one is ignored (a negated fixture path must stay protected).
    git -C "$parent" check-ignore -q -- "$rel/" || return 1
    # Existing disposable seed exceptions are not publication proof. A parent
    # without origin must not authorize discarding another independent repo.
    git -C "$parent" config --get remote.origin.url >/dev/null 2>&1 || return 1
    git -C "$rep" config --get-regexp '^remote\.' >/dev/null 2>&1 || remote_status=$?
    [ "$remote_status" = 1 ] || return 1
    selector_parent="$parent"
}
# The Windows launcher may differ from its index only by the exact CRLF
# expansion of the blob. The exception is scoped to its tracked path.
consider_crlf() {
    local where="$1" path="$2" oid="$3"
    local file_size blob_size
    local -r max_crlf_bytes=16777216
    shift 3
    [ "$path" = scripts/antiphon.cmd ] || refuse_dirty index-content "$where"
    # sed buffers one line. The size caps bound that buffer and the comparison.
    file_size="$(stat -c %s -- "$where/$path" 2>/dev/null)" || fail $?
    [ "$file_size" -le "$max_crlf_bytes" ] || refuse_dirty index-content "$where"
    blob_size="$("$@" cat-file -s "$oid")" || fail $?
    [ "$blob_size" -le "$max_crlf_bytes" ] || refuse_dirty index-content "$where"
    # The trailing dot makes every newline precede the final sed record.
    # Remove it after expanding bare LF, preserving any unterminated last line.
    { "$@" cat-file blob "$oid" && printf '.'; } |
        sed -e '$!{ /\r$/! s/$/\r/; }' | head -c -1 | cmp -s -- "$where/$path" - ||
        refuse_dirty index-content "$where"
}
# Worktree content. Protected: tracked files (raw hash or exact launcher CRLF checkout), staged
# entries and untracked files that are not ignored. Ignored files (build output,
# caches, local config) are not work: status omits them, under the ignore rules the
# audited repository itself carries. An absent index is safe only with the deploy
# seed's empty worktree shape; there any file refuses, ignored or not. Symlinks are
# never followed: a tracked one compares by its link text, an untracked one that is
# not ignored is untracked content, an ignored one is ignored.
# An orphaned checkout (its .git pointer missing or naming another directory) is
# read with its admin directory as the Git directory (fourth argument).
consider_dirty() {
    local where="$1" kind="$2" work="$3" admin="${4:-}" clean index index_path line seed extra index_existed=0 entry metadata rest path mode oid stage actual flags
    local status=0 error
    local -a g=(git -C "$where")
    [ -z "$admin" ] || g=(git -C "$where" --git-dir="$admin" --work-tree="$where")
    audit_repo="$where"
    audit_check=index
    index="$("${g[@]}" rev-parse --git-path index 2>/dev/null)" || fail $?
    case "$index" in
        /*) index_path="$index" ;;
        *) index_path="$where/$index" ;;
    esac
    if [ -e "$index_path" ]; then index_existed=1; fi
    audit_check="$kind"
    { audit_git_status "$work.filters" "${g[@]}" > "$work.status"; } 2>&1 |
        { head -c 256 > "$work.stderr" && cat >/dev/null; } || status=$?
    if [ "$status" != 0 ]; then
        error="$(audit_status_stderr "$work.stderr")"
        fail "$status" "${error:+ stderr=$error}"
    fi
    clean="$(< "$work.status")"
    # A nested repository is classified on its own pass. Leaving it as the
    # parent's untracked content exits here and omits no-remote-unclassified.
    if [ "${C1609_CONTENT_V2:-}" = 1 ] && [ -n "$clean" ]; then
        local kept='' nested_path
        while IFS= read -r line || [ -n "$line" ]; do
            [ -n "$line" ] || continue
            case "$line" in
                '?? '*)
                    nested_path="${line#?? }"
                    nested_path="${nested_path%/}"
                    if [ -d "$where/$nested_path/.git" ] || [ -f "$where/$nested_path/.git" ]; then
                        continue
                    fi
                    ;;
            esac
            kept="${kept}${line}"$'\n'
        done <<< "$clean"
        clean="${kept%$'\n'}"
    fi
    seed=0
    if [ "$index_existed" = 0 ]; then
        seed=1
        while IFS= read -r line || [ -n "$line" ]; do
            [ -n "$line" ] || continue
            case "$line" in
                'D '*) ;;
                *) seed=0 ;;
            esac
        done <<< "$clean"
        if [ "$seed" = 1 ]; then
            audit_check=worktree-files
            extra="$(find "$where" -mindepth 1 -path "$where/.git" -prune -o -print -quit 2>/dev/null)" || fail $?
            if [ -z "$extra" ]; then
                audit_check=seed-stash
                "${g[@]}" for-each-ref --format='%(objectname)' refs/stash > "$work.stash" 2>/dev/null || fail $?
                [ ! -s "$work.stash" ] || refuse_dirty "$kind" "$where"
                return 0
            fi
        fi
        refuse_dirty "$kind" "$where"
    fi
    [ -z "$clean" ] || refuse_dirty "$kind" "$where"
    # Status trusts index flags and stat data. Refuse shortcut/sparse entries and
    # hash every regular file or symlink without filters, regardless of timestamps.
    audit_check=index-flags
    "${g[@]}" ls-files -v -z > "$work.flags" 2>/dev/null || fail $?
    while IFS= read -r -d '' flags; do
        [[ "$flags" == 'H '* ]] || refuse_dirty index-flags "$where"
    done < "$work.flags"
    audit_check=index-content
    "${g[@]}" ls-files --stage -z > "$work.index" 2>/dev/null || fail $?
    {
        while IFS= read -r -d '' entry; do
            [[ "$entry" == *$'\t'* ]] || fail 2
            metadata="${entry%%$'\t'*}"; path="${entry#*$'\t'}"
            mode="${metadata%% *}"; rest="${metadata#* }"; oid="${rest%% *}"; stage="${rest#* }"
            [[ "$mode" =~ ^[0-7]{6}$ && "$oid" =~ ^[0-9a-f]{40}$ && "$stage" = 0 && -n "$path" ]] || fail 2
            case "$path" in /*|../*|*/../*|*/..) fail 2 ;; esac
            case "$mode" in
                100644|100755)
                    [ -f "$where/$path" ] && [ ! -L "$where/$path" ] || refuse_dirty index-content "$where"
                    case "$path" in
                        *$'\n'*|*$'\r'*)
                            # --stdin-paths reads lines; such a name is hashed alone.
                            actual="$("${g[@]}" hash-object --no-filters -- "$where/$path" 2>/dev/null)" || fail $?
                            [ "$actual" = "$oid" ] || refuse_dirty index-content "$where"
                            ;;
                        *) printf '%s\n' "$where/$path" >&3; printf '%s\n' "$oid" >&4 ;;
                    esac
                    ;;
                120000)
                    [ -L "$where/$path" ] || refuse_dirty index-content "$where"
                    actual="$(readlink -n -- "$where/$path" | "${g[@]}" hash-object --stdin 2>/dev/null)" || fail $?
                    [ "$actual" = "$oid" ] || refuse_dirty index-content "$where"
                    ;;
                *) refuse_unknown index-mode 2 "$where" ;;
            esac
        done < "$work.index"
    } 3> "$work.paths" 4> "$work.expected"
    # One hash-object process per worktree; absolute paths never start with a quote.
    "${g[@]}" hash-object --no-filters --stdin-paths < "$work.paths" > "$work.actual" 2>/dev/null || fail $?
    cmp -s -- "$work.actual" "$work.expected" && return 0
    {
        while IFS= read -r path; do
            IFS= read -r oid <&3 && IFS= read -r actual <&4 || fail 2
            [ "$actual" = "$oid" ] && continue
            consider_crlf "$where" "${path#"$where/"}" "$oid" "${g[@]}"
        done < "$work.paths"
        if IFS= read -r actual <&4 || [ -n "$actual" ]; then fail 2; fi
    } 3< "$work.expected" 4< "$work.actual"
}
# Each worktree path is checked once, in parallel. Results are read in queue order,
# so the first refusal reported does not depend on scheduling.
queue_dirty() {
    local where="$1" kind="$2" admin="${3:-}" key="$1" n
    [ -z "$admin" ] || key="$admin|$where"
    work_trees[$where]=1
    [ -z "${dirty_seen[$key]+x}" ] || return 0
    dirty_seen[$key]=1
    while [ $((${#dirty_pids[@]} - dirty_next)) -ge "$dirty_parallel" ]; do reap_dirty; done
    n="${#dirty_pids[@]}"
    ( consider_dirty "$where" "$kind" "$scratch/dirty-$n" "$admin" ) > "$scratch/dirty-$n.out" 2>/dev/null &
    dirty_pids+=("$!")
    dirty_paths+=("$where")
}
reap_dirty() {
    local status=0 output n
    wait "${dirty_pids[$dirty_next]}" || status=$?
    n="$dirty_next"
    dirty_next=$((dirty_next + 1))
    output="$(< "$scratch/dirty-$n.out")" || output=''
    rm -f -- "$scratch/dirty-$n.out" "$scratch/dirty-$n.flags" "$scratch/dirty-$n.index" \
        "$scratch/dirty-$n.paths" "$scratch/dirty-$n.expected" "$scratch/dirty-$n.actual" \
        "$scratch/dirty-$n.stash" "$scratch/dirty-$n.filters" \
        "$scratch/dirty-$n.status" "$scratch/dirty-$n.stderr"
    [ "$status" != 0 ] || return 0
    trap - ERR
    case "$output" in
        *'audit check='*) printf '%s\n' "$output" ;;
        *) printf 'audit check=worktree-status status=%s repo=%s\nRecycleGitAuditUnknown\n' "$status" "$(rel_repo "${dirty_paths[$n]}")" ;;
    esac
    exit 2
}
drain_dirty() {
    while [ "$dirty_next" -lt "${#dirty_pids[@]}" ]; do reap_dirty; done
}
# Index without a proven checkout: its staged entries must equal its HEAD tree, so
# it holds nothing beyond a commit that the tip proof covers.
consider_stale_index() {
    local directory="$1" status=0
    [ -e "$directory/index" ] || [ -L "$directory/index" ] || return 0
    audit_repo="$directory"
    audit_check=stale-index
    git --git-dir="$directory" diff-index --cached --quiet --no-ext-diff --no-textconv --ignore-submodules=none HEAD -- 2>/dev/null || status=$?
    case "$status" in
        0) ;;
        1) refuse_dirty stale-index "$directory" ;;
        *) fail "$status" ;;
    esac
}
# CARD-1105 closed list. Each Git directory (the common directory and every
# worktrees/<id>) is classified entry by entry; an entry outside this list refuses
# RecycleGitAuditUnknown. Locations that can name an object, and their treatment:
#   HEAD, loose refs/**, packed-refs, logs/** (both sides): publication tips
#   ORIG_HEAD FETCH_HEAD REBASE_HEAD BISECT_HEAD MERGE_AUTOSTASH: tips
#     (a missing object fails the complete-graph traversal: unknown)
#   AUTO_MERGE (a tree): ignored after the operation; unknown while one is in progress
#   MERGE_HEAD CHERRY_PICK_HEAD REVERT_HEAD rebase-merge rebase-apply sequencer
#     BISECT_* NOTES_MERGE_* and *.lock: interrupted operation, unknown.
#     antiphon-build-output.lock is the checkpoint tool's build lock. A regular
#     empty file that no process holds is idle and passes. A link, any bytes, a
#     held file, and every other *.lock stay unknown. refs/*.lock stays unknown.
#   refs/replace (loose or packed), info/grafts, reftable, modules: unknown
#   index: the proven checkout's content (consider_dirty) or, with no proven
#     checkout, equal to HEAD (consider_stale_index); in a bare directory: unknown
#   stash: refs/stash and logs/refs/stash; notes: refs/notes tips
#   worktrees/<id>: every admin directory, whether or not its checkout exists. Its
#     recorded checkout, when that directory exists, is inspected against this
#     admin directory even with its .git pointer missing or naming another
#     directory; only an absent checkout falls back to the index-equals-HEAD check.
#     A per-worktree core.worktree (config.worktree) refuses.
#   A tip that is not a commit (annotated tag, tag of a tag, tree, blob) is
#     published only when origin advertises that very object (a tree also when a
#     present origin head reaches it); an advertised tag's commit is still counted.
#   objects is the store: an object no location names is outside the audit, as
#   for gc. info/refs is repack's copy of refs that are read directly here.
# Outside Git directories: a .git directory Git does not open as that checkout's
# Git directory refuses (Git never shows .git entries as content); a file named
# HEAD is a repository only in a Git-shaped directory; a symlink inside a checkout
# belongs to that checkout's content audit (never followed), any other symlink must
# resolve inside the volume.
# Common directory only: antiphon/ (product state; a pending children/ journal is
# unknown), review-evidence/ and antiphon-evidence/ (agent files, walked so neither
# can hide a repository; plain files and directories stay allowed, file content is
# never read, there is no depth, count or size cap, and an executable bit is
# allowed). The walk refuses .git (any type), HEAD, ORIG_HEAD, FETCH_HEAD,
# MERGE_HEAD, CHERRY_PICK_HEAD, REVERT_HEAD, REBASE_HEAD, BISECT_HEAD,
# AUTO_MERGE, MERGE_AUTOSTASH, commondir, gitdir, objects, refs, packed-refs,
# reftable, shallow, and any name containing a control character. A symlink,
# another file type, a second hard link or an unreadable entry also refuses,
# and that line names the entry. An empty common/ and an empty
# git-daemon-export-ok pass. Editor swap/backup files: unknown.
# Linked worktree admin only: antiphon-mirror-owner.json (RunnerWorkspaceBindingStore
# WriteOwnerStamp). A regular file, not a symlink or directory, one link, at most
# 4096 bytes, owned by the uid running this audit. The same name in the common
# directory, any other shape, and every other unknown name refuse gitdir-entry.
# That refusal names the admin, relative to the work volume.
# Configuration, hooks, descriptions and message files name no object.
consider_pseudoref() {
    local file="$1" name="$2" line
    audit_check=pseudoref
    [ -f "$file" ] && [ ! -L "$file" ] || fail 2
    while IFS= read -r line || [ -n "$line" ]; do
        [ -n "$line" ] || continue
        if [ "$name" = HEAD ] && [[ "$line" =~ ^ref:\ refs/[^[:space:]]+$ ]]; then continue; fi
        [[ "$line" =~ ^([0-9a-f]{40})($|[[:space:]]) ]] || fail 2
        printf '%s\n' "${BASH_REMATCH[1]}" >> "$scratch/tips"
    done < "$file"
}
# Git leaves AUTO_MERGE, the conflicted merge result tree, after a conflicted merge
# or rebase. After the operation it names no work: the worktree and index are
# audited themselves. While an operation is in progress it refuses.
consider_auto_merge() {
    local directory="$1" file="$2" marker line type bisect
    audit_check=auto-merge
    for marker in MERGE_HEAD CHERRY_PICK_HEAD REVERT_HEAD rebase-merge rebase-apply sequencer; do
        [ ! -e "$directory/$marker" ] && [ ! -L "$directory/$marker" ] || refuse_unknown lock-AUTO_MERGE 0 "$audit_repo"
    done
    bisect="$(find "$directory" -mindepth 1 -maxdepth 1 -name 'BISECT_*' -print -quit 2>/dev/null)" || fail $?
    [ -z "$bisect" ] || refuse_unknown lock-AUTO_MERGE 0 "$audit_repo"
    [ -f "$file" ] && [ ! -L "$file" ] || fail 2
    line="$(< "$file")" || fail $?
    [[ "$line" =~ ^[0-9a-f]{40}$ ]] || fail 2
    type="$(printf '%s\n' "$line" | git --git-dir="$directory" cat-file --batch-check='%(objecttype)' 2>/dev/null)" || fail $?
    case "$type" in
        tree|"$line missing") ;;
        *) refuse_unknown auto-merge-type 0 "$audit_repo" ;;
    esac
}
consider_refs() {
    local directory="$1" file content unsupported
    audit_check=ref-files
    [ -d "$directory" ] && [ ! -L "$directory" ] || fail 2
    unsupported="$(find "$directory" ! -type d ! -type f -print -quit 2>/dev/null)" || fail $?
    [ -z "$unsupported" ] || fail 2
    find "$directory" -type f -print0 > "$scratch/ref-files" 2>/dev/null || fail $?
    while IFS= read -r -d '' file; do
        case "${file#"$directory"/}" in
            replace/*) refuse_unknown replace-ref 0 "$audit_repo" ;;
            *.lock) refuse_unknown lock-ref 0 "$audit_repo" ;;
        esac
        audit_check=ref-read
        content="$(< "$file")" || fail $?
        if [[ "$content" =~ ^[0-9a-f]{40}$ ]]; then
            printf '%s\n' "$content" >> "$scratch/tips"
        else
            [[ "$content" =~ ^ref:\ refs/[^[:space:]]+$ ]] || fail 2
        fi
    done < "$scratch/ref-files"
}
consider_packed() {
    local file="$1" line oid
    audit_check=packed-refs
    [ -f "$file" ] && [ ! -L "$file" ] || fail 2
    while IFS= read -r line || [ -n "$line" ]; do
        case "$line" in '#'*) continue ;; esac
        if [[ "$line" =~ ^([0-9a-f]{40})\ (refs/[^[:space:]]+)$ ]]; then
            oid="${BASH_REMATCH[1]}"
            case "${BASH_REMATCH[2]}" in refs/replace/*) refuse_unknown replace-ref 0 "$audit_repo" ;; esac
        elif [[ "$line" =~ ^\^([0-9a-f]{40})$ ]]; then
            oid="${BASH_REMATCH[1]}"
        else
            fail 2
        fi
        printf '%s\n' "$oid" >> "$scratch/tips"
    done < "$file"
}
# Read both sides of every reflog entry, including the oldest old tip. Git's
# reflog presentation can omit unreachable/missing entries; malformed logs refuse.
consider_logs() {
    local directory="$1" log old new rest oid unsupported
    audit_check=reflog-directory
    [ -d "$directory" ] && [ ! -L "$directory" ] || fail 2
    audit_check=reflog-list
    unsupported="$(find "$directory" ! -type d ! -type f -print -quit 2>/dev/null)" || fail $?
    [ -z "$unsupported" ] || fail 2
    find "$directory" -type f -print0 > "$scratch/logs" 2>/dev/null || fail $?
    while IFS= read -r -d '' log; do
        audit_check=reflog-read
        while IFS=' ' read -r old new rest || [ -n "$old$new$rest" ]; do
            [[ "$old" =~ ^[0-9a-f]{40}$ && "$new" =~ ^[0-9a-f]{40}$ && -n "$rest" ]] || fail 2
            for oid in "$old" "$new"; do
                [ "$oid" = 0000000000000000000000000000000000000000 ] || printf '%s\n' "$oid" >> "$scratch/tips"
            done
        done < "$log"
    done < "$scratch/logs"
}
consider_info() {
    local directory="$1" entry
    audit_check=gitdir-info
    [ -d "$directory" ] && [ ! -L "$directory" ] || fail 2
    find "$directory" -mindepth 1 -print0 > "$scratch/info" 2>/dev/null || fail $?
    while IFS= read -r -d '' entry; do
        [ -f "$entry" ] && [ ! -L "$entry" ] || refuse_unknown gitdir-info 0 "$audit_repo"
        case "${entry#"$directory"/}" in
            exclude|attributes|sparse-checkout|refs) ;;
            grafts) [ ! -s "$entry" ] || refuse_unknown grafts 0 "$audit_repo" ;;
            *) refuse_unknown gitdir-info 0 "$audit_repo" ;;
        esac
    done < "$scratch/info"
}
# Product state under the common directory (RepositoryMutationLease and
# RunnerWorkspaceParkService). landing.lock is never unlinked: its open handle, not
# its existence, is the lease, and no container holds the volume when the audit
# repeats after the runner stops. A pending children/ journal means a repository
# mutation may still be running.
consider_antiphon() {
    local directory="$1" pending
    audit_check=antiphon
    [ -d "$directory" ] && [ ! -L "$directory" ] || refuse_unknown antiphon 0 "$audit_repo"
    if [ -e "$directory/children" ] || [ -L "$directory/children" ]; then
        [ -d "$directory/children" ] && [ ! -L "$directory/children" ] || refuse_unknown antiphon-children 0 "$audit_repo"
        pending="$(find "$directory/children" -mindepth 1 -print -quit 2>/dev/null)" || fail $?
        [ -z "$pending" ] || refuse_unknown antiphon-children 0 "$audit_repo"
    fi
}
# CARD-1335. The runner writes this file into every linked worktree admin. It
# names no object. Anything other than the allowed shape refuses gitdir-entry.
consider_mirror_owner() {
    local entry="$1" level="$2" directory="$3" meta
    [ "$level" = linked ] || refuse_gitdir_entry "$directory"
    [ -f "$entry" ] && [ ! -L "$entry" ] || refuse_gitdir_entry "$directory"
    meta="$(stat -c '%h %u %s' -- "$entry")" || fail $?
    [[ "$meta" =~ ^([0-9]+)\ ([0-9]+)\ ([0-9]+)$ ]] || fail 2
    [ "${BASH_REMATCH[1]}" = 1 ] && [ "${BASH_REMATCH[2]}" = "$(id -u)" ] && [ "${BASH_REMATCH[3]}" -le 4096 ] \
        || refuse_gitdir_entry "$directory"
}
# The checkpoint tool's build lock (WorktreeOutputLock) lives in the worktree git
# directory under this exact name. .NET FileShare.None takes an exclusive flock.
# An idle lock is a regular empty file that exclusive flock can take. The probe
# opens read-only, so a read-only volume mount still sees a free file.
consider_checkpoint_output_lock() {
    local entry="$1" status=0
    audit_check=lock-antiphon-build-output.lock
    [ ! -L "$entry" ] && [ -f "$entry" ] || refuse_unknown lock-antiphon-build-output.lock 0 "$audit_repo"
    [ ! -s "$entry" ] || refuse_unknown lock-antiphon-build-output.lock 0 "$audit_repo"
    flock -n -x -- "$entry" true || status=$?
    [ "$status" = 0 ] || refuse_unknown lock-antiphon-build-output.lock 0 "$audit_repo"
}
# A name that makes a directory openable by Git. Other names stay, including
# other dot-names, config, index, hooks, info, description, modules, lock
# files and editor backups. logs is not here: a directory of build logs is
# the evidence this entry exists for.
antiphon_evidence_git_name() {
    case "$1" in
        *[[:cntrl:]]*|.git) return 0 ;;
        HEAD|ORIG_HEAD|FETCH_HEAD|MERGE_HEAD|CHERRY_PICK_HEAD|REVERT_HEAD|REBASE_HEAD|BISECT_HEAD)
            return 0 ;;
        AUTO_MERGE|MERGE_AUTOSTASH) return 0 ;;
        commondir|gitdir|objects|refs|packed-refs|reftable|shallow) return 0 ;;
        *) return 1 ;;
    esac
}
# Entry path relative to the admin directory. Credential-shaped components are
# redacted the same way as rel_repo. A control character cannot sit on the line.
evidence_entry_rel() {
    local admin="$1" child="$2" full admin_rel prefix
    case "$child" in
        *[[:cntrl:]]*) printf '?'; return 0 ;;
    esac
    full="$(rel_repo "$child")"
    [ "$full" != '?' ] || { printf '?'; return 0; }
    admin_rel="$(rel_repo "$admin")"
    prefix="$admin_rel/"
    if [ "${full#"$prefix"}" != "$full" ]; then
        printf '%s' "${full#"$prefix"}"
    else
        printf '?'
    fi
}
refuse_evidence_entry() {
    refuse_unknown gitdir-entry 0 "$audit_repo" "admin=$(rel_repo "$1") entry=$(evidence_entry_rel "$1" "$2")"
}
# CARD-1594. Common directory only. Agent files beside the repository.
# antiphon-evidence/ and review-evidence/ share this walk so neither can hide a
# repository. Plain files and plain directories stay allowed. File content is
# never read, so a patch or notes are deleted with the volume. There is no depth,
# count or size cap, and an executable bit is allowed. A second hard link refuses:
# the other name can sit outside this tree, and the audit does not search the
# volume for it. The refusal keeps check=gitdir-entry and names the entry.
consider_antiphon_evidence() {
    # Do not local-shadow root: rel_repo reads that global, and bash locals are
    # visible to the functions this walk calls.
    local tree="$1" admin="$2" child base nlink
    audit_check="${tree##*/}"
    [ -d "$tree" ] && [ ! -L "$tree" ] || refuse_evidence_entry "$admin" "$tree"
    # -P: do not follow a symlink into a repository. A walk that cannot list an
    # entry refuses, so an unreadable directory cannot hide one. Byte order makes
    # the named entry stable when several names would refuse.
    find -P "$tree" -mindepth 1 -print0 > "$scratch/antiphon-evidence" 2>/dev/null || refuse_evidence_entry "$admin" "$tree"
    sort -z "$scratch/antiphon-evidence" > "$scratch/antiphon-evidence-sorted" || refuse_evidence_entry "$admin" "$tree"
    while IFS= read -r -d '' child; do
        base="${child##*/}"
        if antiphon_evidence_git_name "$base"; then refuse_evidence_entry "$admin" "$child"; fi
        if [ -L "$child" ]; then
            refuse_evidence_entry "$admin" "$child"
        elif [ -d "$child" ]; then
            [ -r "$child" ] && [ -x "$child" ] || refuse_evidence_entry "$admin" "$child"
        elif [ -f "$child" ]; then
            [ -r "$child" ] || refuse_evidence_entry "$admin" "$child"
            nlink="$(stat -c '%h' -- "$child" 2>/dev/null)" || refuse_evidence_entry "$admin" "$child"
            [ "$nlink" = 1 ] || refuse_evidence_entry "$admin" "$child"
        else
            refuse_evidence_entry "$admin" "$child"
        fi
    done < "$scratch/antiphon-evidence-sorted"
    audit_check=gitdir-list
}
consider_gitdir() {
    local directory="$1" level="$2" entry name linked held
    audit_check=gitdir-list
    [ -d "$directory" ] && [ ! -L "$directory" ] || fail 2
    [ ! -e "$directory/reftable" ] && [ ! -L "$directory/reftable" ] || refuse_unknown ref-storage 0 "$audit_repo"
    find "$directory" -mindepth 1 -maxdepth 1 -print0 > "$scratch/entries-$level" 2>/dev/null || fail $?
    sort -z "$scratch/entries-$level" > "$scratch/sorted-$level" || fail $?
    while IFS= read -r -d '' entry; do
        name="${entry##*/}"
        case "$name" in
            FETCH_HEAD) c1609_consider_fetch_head "$entry" ;;
            HEAD|ORIG_HEAD|REBASE_HEAD|BISECT_HEAD|MERGE_AUTOSTASH) consider_pseudoref "$entry" "$name" ;;
            AUTO_MERGE) consider_auto_merge "$directory" "$entry" ;;
            refs) consider_refs "$entry" ;;
            packed-refs) consider_packed "$entry" ;;
            logs) consider_logs "$entry" ;;
            info) consider_info "$entry" ;;
            worktrees)
                [ "$level" = common ] && [ -d "$entry" ] && [ ! -L "$entry" ] || refuse_gitdir_entry "$directory"
                find "$entry" -mindepth 1 -maxdepth 1 -print0 > "$scratch/linked" 2>/dev/null || fail $?
                while IFS= read -r -d '' linked; do
                    consider_gitdir "$linked" linked
                done < "$scratch/linked"
                ;;
            index) [ "$level" = linked ] || [ "$top_bare" = false ] || refuse_unknown bare-index 0 "$audit_repo" ;;
            antiphon)
                [ "$level" = common ] || refuse_gitdir_entry "$directory"
                consider_antiphon "$entry"
                ;;
            review-evidence|antiphon-evidence)
                [ "$level" = common ] || refuse_gitdir_entry "$directory"
                consider_antiphon_evidence "$entry" "$directory"
                ;;
            common)
                [ "$level" = common ] && [ -d "$entry" ] && [ ! -L "$entry" ] || refuse_gitdir_entry "$directory"
                audit_check=gitdir-common
                held="$(find "$entry" -mindepth 1 -print -quit 2>/dev/null)" || fail $?
                [ -z "$held" ] || refuse_unknown gitdir-common 0 "$audit_repo"
                ;;
            git-daemon-export-ok)
                [ "$level" = common ] && [ -f "$entry" ] && [ ! -L "$entry" ] && [ ! -s "$entry" ] \
                    || refuse_unknown gitdir-daemon-export 0 "$audit_repo" ;;
            antiphon-build-output.lock) consider_checkpoint_output_lock "$entry" ;;
            MERGE_HEAD|CHERRY_PICK_HEAD|REVERT_HEAD|rebase-merge|rebase-apply|sequencer|BISECT_*|NOTES_MERGE_*|*.lock)
                refuse_unknown "lock-$name" 0 "$audit_repo" ;;
            shallow|modules) refuse_unknown "gitdir-$name" 0 "$audit_repo" ;;
            objects|hooks|branches|remotes|config|config.worktree|description|commondir|gitdir|locked|gc.log|gc.pid) ;;
            COMMIT_EDITMSG|MERGE_MSG|MERGE_MODE|MERGE_RR|SQUASH_MSG|TAG_EDITMSG|NOTES_EDITMSG|EDIT_DESCRIPTION|BRANCH_DESCRIPTION) ;;
            rr-cache|sharedindex.*|fsmonitor--daemon|fsmonitor--daemon.ipc) ;;
            # An editor swap or backup may hold unrecovered text: recover or delete it.
            .*.sw[a-p]|*~) refuse_unknown gitdir-editor 0 "$audit_repo" ;;
            antiphon-mirror-owner.json) consider_mirror_owner "$entry" "$level" "$directory" ;;
            *) refuse_gitdir_entry "$directory" ;;
        esac
    done < "$scratch/sorted-$level"
}
# Git's own view of one Git directory's refs and HEAD: the shared refs plus that
# directory's per-worktree refs.
consider_tips() {
    local directory="$1" status=0 avail='' suffix=''
    audit_check=for-each-ref
    git --git-dir="$directory" for-each-ref --format='%(objectname)' >> "$scratch/tips" 2> "$scratch/ref-errors" || status=$?
    if [ "$status" != 0 ]; then
        # An empty stderr file is the full-scratch shape: git's fatal line never lands.
        # df writes on the helper stdout docker captures, not on the tmpfs.
        if [ ! -s "$scratch/ref-errors" ]; then
            avail="$(df -B1 /tmp 2>/dev/null | awk 'NR==2 { print $4 }')" || avail=''
            [[ "$avail" =~ ^[0-9]+$ ]] || avail=?
            suffix=" scratch-avail=$avail"
        fi
        fail "$status" "$suffix"
    fi
    [ ! -s "$scratch/ref-errors" ] || fail 2
    # Unset in production. When set, scratch still holding consider_dirty payloads
    # refuses here; reap_dirty removes those files before this check.
    if [ -n "${C1008_SCRATCH_QUOTA_BYTES:-}" ]; then
        local used
        audit_check=scratch-quota
        used="$(du -sb "$scratch" | awk '{ print $1 }')" || fail $?
        [[ "$used" =~ ^[0-9]+$ && "$C1008_SCRATCH_QUOTA_BYTES" =~ ^[0-9]+$ ]] || fail 2
        [ "$used" -le "$C1008_SCRATCH_QUOTA_BYTES" ] || fail 1
    fi
    audit_check=head
    git --git-dir="$directory" rev-parse --verify HEAD >> "$scratch/tips" 2>/dev/null || fail $?
}
# The main checkout's content is inspected only when <checkout>/.git is the common
# directory itself; otherwise its index must equal HEAD.
consider_main() {
    local main status=0
    if [ "$top_bare" = true ]; then
        # core.bare on a directory named .git leaves the files beside it outside Git.
        [ "${top##*/}" != .git ] || refuse_unknown core-bare 0 "$audit_repo"
        return 0
    fi
    audit_check=core-worktree
    git --git-dir="$top" config --get core.worktree >/dev/null 2>&1 || status=$?
    case "$status" in
        0) refuse_unknown core-worktree 0 "$audit_repo" ;;
        1) ;;
        *) fail "$status" ;;
    esac
    if [ "${top##*/}" = .git ]; then
        main="${top%/.git}"
        if path_of readlink -e -- "$main/.git" 2>/dev/null && [ "$path_out" = "$top" ]; then
            queue_dirty "$main" status
            return 0
        fi
    fi
    consider_stale_index "$top"
}
# CARD-1105 repair 7. A checkout path the runner recorded under its /tmp, resolved in
# the tmp mount the way the runner resolves it. The helper's own /tmp is a different
# directory, so nothing resolves the path before this translation. The recorded path
# may not climb with '..'. Symlinks are followed one hop at a time: a relative target
# from its own directory, an absolute one only under the runner's /tmp (translated to
# the mount), and a '..' never above the mount. Prints the mount path; returns 1 when
# the path cannot be proven to stay inside the mount. Repair 8: a link target is read
# byte for byte (path_of), so one holding a control character returns 1; the recorded
# path itself comes from read_record.
tmp_resolve() {
    local path="$tmp_root" part target hops=0
    local -a parts=() more=()
    case "/$1/" in */../*) return 1 ;; esac
    IFS=/ read -r -a parts <<< "${1#"$runner_tmp"}"
    while [ "${#parts[@]}" -gt 0 ]; do
        part="${parts[0]}"
        parts=("${parts[@]:1}")
        case "$part" in
            ''|.) continue ;;
            ..)
                [ "$path" != "$tmp_root" ] && [ -d "$path" ] || return 1
                path="${path%/*}"
                continue
                ;;
        esac
        path="$path/$part"
        [ -L "$path" ] || continue
        hops=$((hops + 1))
        [ "$hops" -le 40 ] || return 1
        path_of readlink -- "$path" || return 1
        target="$path_out"
        case "$target" in
            "$runner_tmp"|"$runner_tmp"/*) path="$tmp_root"; target="${target#"$runner_tmp"}" ;;
            /*) return 1 ;;
            *) path="${path%/*}" ;;
        esac
        IFS=/ read -r -a more <<< "$target"
        parts=("${more[@]}" "${parts[@]}")
    done
    printf '%s\n' "$path"
}
# V1 only. Without the v2 volume roster, scan each registered tmp checkout. A .git
# file naming an admin directory whose own recorded checkout is that very directory is
# a registered checkout, inspected like this one (checked after every common directory,
# tmp_nested). Every other .git entry and every Git-shaped HEAD directory keeps its
# metadata outside /work, cannot be classified, and refuses unknown.
consider_tmp_git() {
    local checkout="$1" entry dir marker target
    audit_repo="$checkout"
    audit_check=tmp-git
    find "$checkout" -xdev -mindepth 1 -name .git -print0 -prune -o \( -type f -o -type l \) -name HEAD -print0 > "$scratch/tmp-git" 2>/dev/null || fail $?
    while IFS= read -r -d '' entry; do
        dir="${entry%/*}"
        case "$entry" in
            */.git)
                [ -f "$entry" ] && [ ! -L "$entry" ] || refuse_unknown dot-git 0 "$dir"
                read_record "$entry" || refuse_unknown dot-git 0 "$dir"
                target=''
                case "$path_out" in "gitdir: "*) target="${path_out#gitdir: }" ;; esac
                case "$target" in '') refuse_unknown dot-git 0 "$dir" ;; /*) ;; *) target="$dir/$target" ;; esac
                path_of readlink -e -- "$target" || refuse_unknown dot-git 0 "$dir"
                tmp_nested+=("$path_out" "$dir")
                ;;
            */HEAD)
                for marker in objects refs packed-refs commondir; do
                    if [ -e "$dir/$marker" ] || [ -L "$dir/$marker" ]; then refuse_unknown git-dir-shape 0 "$dir"; fi
                done
                ;;
            *) fail 2 ;;
        esac
    done < "$scratch/tmp-git"
}
# Every worktrees/<id> directory is audited whether or not its checkout exists or
# git worktree list would show it. <id>/gitdir records <checkout>/.git. When that
# checkout directory exists its content is inspected: through its own .git file
# when both pointers agree, otherwise against this admin directory's index and
# HEAD (git --git-dir=<id> --work-tree=<checkout>), so a lost or foreign .git
# pointer cannot hide modified or untracked files. Only an absent checkout (Git's
# prunable state) leaves the index, which must then equal its HEAD.
# Nested task scratchpads follow this same content and publication proof.
consider_linked() {
    local admin="$1" pointer parent recorded target='' checkout='' agreed=0 probe status=0 in_tmp=0 read=0
    audit_repo="$admin"
    audit_check=git-dir-layout
    path_of git --git-dir="$admin" rev-parse --path-format=absolute --git-common-dir 2>/dev/null || fail $?
    path_of readlink -e -- "$path_out" || fail $?
    [ "$path_out" = "$top" ] || refuse_unknown git-dir-layout 0 "$admin"
    # extensions.worktreeConfig lets config.worktree move this work tree elsewhere.
    if [ -e "$admin/config.worktree" ] || [ -L "$admin/config.worktree" ]; then
        audit_check=core-worktree
        git --git-dir="$admin" config --get core.worktree >/dev/null 2>&1 || status=$?
        case "$status" in
            0) refuse_unknown core-worktree 0 "$admin" ;;
            1) ;;
            *) fail "$status" ;;
        esac
    fi
    consider_tips "$admin"
    audit_check=worktree-path
    if [ -e "$admin/gitdir" ] || [ -L "$admin/gitdir" ]; then
        [ -f "$admin/gitdir" ] && [ ! -L "$admin/gitdir" ] || fail 2
        # Byte for byte (read_record): a record holding a control character refuses.
        read_record "$admin/gitdir" || fail 2
        pointer="$path_out"
        case "$pointer" in /*) ;; *) pointer="$admin/$pointer" ;; esac
        # Git records <checkout>/.git; the checkout directory is resolved, the .git
        # entry itself is not followed.
        [ "${pointer##*/}" = .git ] || refuse_unknown worktree-path 0 "$admin"
        parent="${pointer%/*}"
        # A checkout registered outside every mounted volume cannot be inspected and
        # may be live. One recorded under the runner's /tmp is read in the read-only
        # tmp mount: translated there before anything resolves it, and it must stay
        # inside (tmp_resolve); with no tmp mount it refuses.
        if [[ "$parent/" == "$runner_tmp/"* ]]; then
            [ -n "$tmp_root" ] || refuse_unknown worktree-confine 0 "$admin"
            checkout="$(tmp_resolve "$parent")" || refuse_unknown worktree-confine 0 "$admin"
            [[ "$checkout/" == "$tmp_root/"* ]] || refuse_unknown worktree-confine 0 "$admin"
            tmp_registered[$admin]="$checkout"
            in_tmp=1
        else
            path_of realpath -m -- "${parent:-/}" || fail $?
            checkout="$path_out"
            [[ "$checkout/.git/" == "$root/"* ]] || refuse_unknown worktree-confine 0 "$admin"
        fi
        recorded="$checkout/.git"
        if [ -f "$recorded" ] && [ ! -L "$recorded" ]; then
            # A pointer holding a NUL or another control character does not agree: the
            # checkout is then inspected against this admin directory.
            read_record "$recorded" || read=$?
            case "$read" in
                0) case "$path_out" in "gitdir: "*) target="${path_out#gitdir: }" ;; esac ;;
                1) ;;
                *) fail "$read" ;;
            esac
            case "$target" in ''|/*) ;; *) target="$checkout/$target" ;; esac
            if [ -n "$target" ] && path_of readlink -e -- "$target" 2>/dev/null && [ "$path_out" = "$admin" ]; then agreed=1; fi
        fi
    fi
    if [ -n "$checkout" ] && { [ -e "$checkout" ] || [ -L "$checkout" ]; }; then
        [ -d "$checkout" ] && [ ! -L "$checkout" ] || refuse_unknown worktree-path 0 "$admin"
        if [ "$in_tmp" = 1 ] && [ "${C1609_CONTENT_V2:-}" != 1 ]; then consider_tmp_git "$checkout"; fi
        if [ "$agreed" = 1 ]; then
            if [ "$in_tmp" = 1 ]; then tmp_verified[$checkout]=1; fi
            queue_dirty "$checkout" worktree-status
        else
            consider_stale_index "$admin"
            queue_dirty "$checkout" orphan-status "$admin"
        fi
        return 0
    fi
    if [ -n "$checkout" ]; then
        # Absence is proven only below a searchable directory.
        probe="$checkout"
        while [ ! -e "$probe" ] && [ ! -L "$probe" ]; do probe="${probe%/*}"; done
        [ ! -d "$probe" ] || [ -x "$probe" ] || refuse_unknown worktree-path 0 "$admin"
    fi
    consider_stale_index "$admin"
}
# CARD-1105 repair 6: publication against origin's real heads. A clone that stopped
# fetching lacks many advertised heads, so a tip only they reach would count as
# unpublished. A scratch bare repository in the helper's own tmpfs borrows the
# audited object store read-only (objects/info/alternates) and fetches origin's
# heads without blobs; the audited repository is never written. Every step that
# fails or times out falls back to the advertised heads present in the clone,
# which can only refuse more; so does a spent shared allowance (fetch_left_ms).
# Sets proof_dir and fetched. Git would list the
# alternate's refs with a child that drops this environment; that listing is off
# (core.alternateRefsCommand=true) and the present heads are the proof's own refs,
# so negotiation still sends them as haves.
# A host bundle is the advertised graph when the helper cannot fetch. It is a
# sibling of the proof file. Tags stay in the pack; only branch tips are comparisons.
# CARD-1901: authority is the exact advertised origin object, not a local ref
# bearing the preservation convention. v1 never admits this namespace.
c1609_is_origin_salvage_ref() {
    local salvage_re='^refs/antiphon/salvage/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/([0-9a-f]{40})$'
    [ "${C1609_CONTENT_V2:-}" = 1 ] && [[ "$2" =~ $salvage_re ]] && [ "${BASH_REMATCH[1]}" = "$1" ]
}
c1609_unbundle_host_proof() {
    local rel url name bundle n=0 heads=0 oid ref type
    [ -n "${C1008_HOST_PROOF:-}" ] || return 1
    [ -d "$proof" ] || return 1
    rel="$(proof_repo "${audit_repo:-}")" || return 1
    c1008_rel_safe "$rel" || return 1
    path_of git --git-dir="$top" remote get-url origin 2>/dev/null || return 1
    url="$path_out"
    c1008_scrub_origin "$url" || return 1
    name="$(c1008_proof_name "$rel" "$c1008_scrubbed")"
    [[ "$name" =~ ^[0-9a-f]{64}$ ]] || return 1
    bundle="${C1008_HOST_PROOF}/${name}.bundle"
    [ -f "$bundle" ] && [ ! -L "$bundle" ] && [ -r "$bundle" ] || return 1
    git --git-dir="$proof" bundle unbundle "$bundle" > "$proof.bundle-refs" 2>/dev/null || return 1
    [ -s "$proof.bundle-refs" ] || return 1
    if [ "${C1609_CONTENT_V2:-}" = 1 ]; then
        awk '$2!="HEAD" {print $1 "\t" $2}' "$proof.bundle-refs" | LC_ALL=C sort > "$proof.bundle-sorted" || return 1
        sed '/\^{}$/d' "$scratch/origin" | LC_ALL=C sort > "$proof.advertised-sorted" || return 1
        cmp -s -- "$proof.bundle-sorted" "$proof.advertised-sorted" || return 1
    fi
    : > "$proof.bundle-updates" || return 1
    while read -r oid ref || [ -n "${oid:-}${ref:-}" ]; do
        [[ "$oid" =~ ^[0-9a-f]{40}$ ]] || return 1
        case "$ref" in
            refs/heads/*)
                heads=$((heads + 1))
                n=$((n + 1))
                printf 'create refs/c1008/origin/%s %s\n' "$n" "$oid" >> "$proof.bundle-updates" || return 1
                ;;
            refs/antiphon/salvage/*)
                c1609_is_origin_salvage_ref "$oid" "$ref" || return 1
                n=$((n + 1))
                printf 'create refs/c1008/origin/%s %s\n' "$n" "$oid" >> "$proof.bundle-updates" || return 1
                ;;
            refs/tags/*|HEAD) ;;
            *) return 1 ;;
        esac
    done < "$proof.bundle-refs"
    [ "$heads" -ge 1 ] || return 1
    git --git-dir="$proof" update-ref --stdin < "$proof.bundle-updates" >/dev/null 2>&1 || return 1
    fetched=()
    git --git-dir="$proof" for-each-ref --format='%(objectname) %(objecttype)' refs/c1008/origin/ > "$proof.heads" 2>/dev/null || return 1
    while IFS=' ' read -r oid type || [ -n "${oid:-}${type:-}" ]; do
        [[ "$oid" =~ ^[0-9a-f]{40}$ ]] && [ "$type" = commit ] || { fetched=(); return 1; }
        fetched+=("$oid")
    done < "$proof.heads"
    [ "${#fetched[@]}" -gt 0 ] || return 1
    proof_dir="$proof"
    return 0
}
fetch_origin() {
    local proof="$scratch/proof-$1" url oid type n=0 cap=300 started ended status=0
    proof_dir=''
    fetched=()
    [ "$fetch_left_ms" -gt 0 ] || return 1
    [ "$fetch_left_ms" -ge 300000 ] || cap=$(((fetch_left_ms + 999) / 1000))
    path_of git --git-dir="$top" remote get-url origin 2>/dev/null || return 1
    url="$path_out"
    git init -q --bare --template= -- "$proof" >/dev/null 2>&1 || return 1
    printf '%s\n' "$top/objects" > "$proof/objects/info/alternates" || return 1
    git --git-dir="$proof" config core.repositoryformatversion 1 >/dev/null 2>&1 || return 1
    git --git-dir="$proof" config extensions.partialClone origin >/dev/null 2>&1 || return 1
    git --git-dir="$proof" config remote.origin.url "$url" >/dev/null 2>&1 || return 1
    git --git-dir="$proof" config remote.origin.promisor true >/dev/null 2>&1 || return 1
    git --git-dir="$proof" config remote.origin.partialCloneFilter blob:none >/dev/null 2>&1 || return 1
    git --git-dir="$proof" config core.alternateRefsCommand true >/dev/null 2>&1 || return 1
    for oid in "${present[@]}"; do n=$((n + 1)); printf 'create refs/c1008/present/%s %s\n' "$n" "$oid"; done > "$proof.present" || return 1
    git --git-dir="$proof" update-ref --stdin < "$proof.present" >/dev/null 2>&1 || return 1
    # Temp has no network. Its host bundle is the only publication graph;
    # attempting fetch first both violates that boundary and hides missing proof
    # behind an unrelated network/auth error. Main retains its v1 fetch below.
    if [ "${C1609_CONTENT_V2:-}" = 1 ]; then
        c1609_unbundle_host_proof
        return $?
    fi
    started="$(date +%s%N)" && [[ "$started" =~ ^[0-9]+$ ]] || { fetch_left_ms=0; return 1; }
    timeout --kill-after=5s "${cap}s" git --git-dir="$proof" fetch -q --filter=blob:none --no-tags --no-write-fetch-head \
        --no-auto-gc --no-auto-maintenance --no-recurse-submodules origin '+refs/heads/*:refs/c1008/origin/*' \
        >/dev/null 2>&1 || status=$?
    ended="$(date +%s%N)" && [[ "$ended" =~ ^[0-9]+$ ]] || { fetch_left_ms=0; return 1; }
    fetch_left_ms=$((fetch_left_ms - (ended - started) / 1000000))
    if [ "$status" != 0 ]; then
        c1609_unbundle_host_proof && return 0
        return 1
    fi
    git --git-dir="$proof" for-each-ref --format='%(objectname) %(objecttype)' refs/c1008/origin/ \
        > "$proof.heads" 2>/dev/null || return 1
    while IFS=' ' read -r oid type || [ -n "$oid$type" ]; do
        [[ "$oid" =~ ^[0-9a-f]{40}$ ]] && [ "$type" = commit ] || { fetched=(); return 1; }
        fetched+=("$oid")
    done < "$proof.heads"
    [ "${#fetched[@]}" -gt 0 ] || return 1
    proof_dir="$proof"
}
# Refusal detail for unpublished commits (the verdict is already decided; a failed
# count prints ?): the commits and distinct tips no origin head reaches, and the
# current branches and origin tracking refs among those tips whose name origin no
# longer advertises (a land deletes the branch). Whether such refs are work is an
# operator decision (CARD-1105 replay 3b); they refuse like any other tip.
unpublished_detail() {
    local commits='?' tips='?' tracking='?' local_refs='?' oid ref symref name
    local -A unpublished=() advertised=()
    if timeout --kill-after=5s 60s "${cmp[@]}" rev-list --stdin < "$scratch/count-input" > "$scratch/unpublished" 2>/dev/null \
        && git --git-dir="$top" for-each-ref --format='%(objectname) %(refname) %(symref)' refs/heads refs/remotes/origin \
            > "$scratch/named" 2>/dev/null; then
        commits=0; tips=0; tracking=0; local_refs=0
        while IFS= read -r oid; do unpublished[$oid]=1; commits=$((commits + 1)); done < "$scratch/unpublished"
        while IFS= read -r oid; do [ -z "${unpublished[$oid]+x}" ] || tips=$((tips + 1)); done < <(sort -u "$scratch/commit-tips")
        while IFS=$'\t' read -r oid ref || [ -n "$oid$ref" ]; do
            case "$ref" in refs/heads/*) advertised[${ref#refs/heads/}]=1 ;; esac
        done < "$scratch/origin-sorted"
        while IFS=' ' read -r oid ref symref || [ -n "$oid$ref" ]; do
            [ -z "$symref" ] && [ -n "${unpublished[$oid]+x}" ] || continue
            case "$ref" in
                refs/heads/*) name="${ref#refs/heads/}"; [ -n "${advertised[$name]+x}" ] || local_refs=$((local_refs + 1)) ;;
                refs/remotes/origin/*) name="${ref#refs/remotes/origin/}"; [ -n "${advertised[$name]+x}" ] || tracking=$((tracking + 1)) ;;
            esac
        done < "$scratch/named"
    fi
    printf 'proof=%s commits=%s tips=%s gone-tracking=%s unadvertised-local=%s' "$proof" "$commits" "$tips" "$tracking" "$local_refs"
}
# CARD-1607. The same scrub on the desktop (C1609HostProof.ScrubOrigin): drop
# userinfo only when it holds a password or a token prefix, then refuse if a
# token-shaped substring remains. git@ and scp-style URLs stay intact.
c1008_scrub_origin() {
    local url="$1" scheme rest userinfo lower
    case "$url" in
        *[[:space:]]*|*[[:cntrl:]]*) return 1 ;;
    esac
    c1008_scrubbed="$url"
    case "$url" in
        *://*@*)
            scheme="${url%%://*}"
            rest="${url#*://}"
            userinfo="${rest%%@*}"
            rest="${rest#*@}"
            case "$userinfo" in
                *:*)
                    c1008_scrubbed="${scheme}://${rest}"
                    ;;
                ghp_*|gho_*|ghu_*|ghs_*|ghr_*|github_pat_*|*ghp_*|*gho_*|*ghu_*|*ghs_*|*ghr_*|*github_pat_*)
                    c1008_scrubbed="${scheme}://${rest}"
                    ;;
            esac
            ;;
    esac
    lower="$(printf '%s' "$c1008_scrubbed" | tr '[:upper:]' '[:lower:]')"
    case "$lower" in
        *token*|*password*|*secret*|ghp_*|*ghp_*|gho_*|*gho_*|ghu_*|*ghu_*|ghs_*|*ghs_*|ghr_*|*ghr_*|*github_pat_*)
            return 1
            ;;
    esac
    return 0
}
c1008_sha256() {
    printf '%s' "$1" | sha256sum | cut -d' ' -f1
}
c1008_proof_name() {
    printf '%s\n%s' "$1" "$2" | sha256sum | cut -d' ' -f1
}
c1008_rel_safe() {
    case "$1" in
        ''|'?'|*'REDACTED'*|*'..'*|/*|*//*|*' '*) return 1 ;;
    esac
    [[ "$1" =~ ^[A-Za-z0-9._/-]+$ ]]
}
# Success leaves $scratch/origin. Authentication failure returns 3 and deletes
# the captured stderr. Every other failure refuses without a reason suffix.
# Git stderr never reaches the receipt.
c1008_ls_remote_status() {
    local status=0
    # Temp's helper is offline. Every origin is proved by the current host phase,
    # independent of whether Git would classify a network failure as auth. An
    # absent proof must refuse in c1008_apply_host_proof, never consult local refs
    # or a helper-visible file origin as a substitute. Main retains v1 below.
    if [ "${C1609_CONTENT_V2:-}" = 1 ]; then return 3; fi
    timeout --kill-after=5s 30s git --git-dir="$top" ls-remote --heads --tags origin > "$scratch/origin" 2>"$scratch/ls-remote.err" || status=$?
    if [ "$status" = 0 ]; then
        rm -f -- "$scratch/ls-remote.err"
        return 0
    fi
    if [ "$status" = 128 ] && grep -q -e 'could not read Username' -e 'Authentication failed' -e 'terminal prompts disabled' -- "$scratch/ls-remote.err"; then
        rm -f -- "$scratch/ls-remote.err"
        return 3
    fi
    rm -f -- "$scratch/ls-remote.err"
    fail "$status"
}
# Load one bound proof into $scratch/origin. An unset proof directory refuses
# with no reason, the same text as an unauthenticated ls-remote. A supplied
# directory whose file is missing, empty, or not a regular file names proof-missing.
c1008_apply_host_proof() {
    if [ "${C1609_CONTENT_V2:-}" = 1 ]; then c1609_apply_host_proof; return; fi
    local rel url file name line1 line2 line3 line4 line5 op oh rp created started expect n=0 lower skip line ref_re
    rel="$(rel_repo "$audit_repo")"
    if [ -z "${C1008_HOST_PROOF:-}" ]; then
        fail 128
    fi
    c1008_rel_safe "$rel" || fail 128 " reason=proof-repo"
    path_of git --git-dir="$top" remote get-url origin 2>/dev/null || fail 128
    url="$path_out"
    c1008_scrub_origin "$url" || fail 128 " reason=proof-origin"
    name="$(c1008_proof_name "$rel" "$c1008_scrubbed")"
    file="${C1008_HOST_PROOF}/${name}"
    if [ -L "$file" ] || [ ! -f "$file" ] || [ ! -r "$file" ] || [ ! -s "$file" ]; then
        fail 128 " reason=proof-missing"
    fi
    if grep -q $'\r' -- "$file"; then
        fail 128 " reason=proof-parse"
    fi
    line1=''; line2=''; line3=''; line4=''; line5=''
    {
        IFS= read -r line1 || true
        IFS= read -r line2 || true
        IFS= read -r line3 || true
        IFS= read -r line4 || true
        IFS= read -r line5 || true
    } < "$file"
    [ "$line1" = 'c1008-host-proof 1' ] || fail 128 " reason=proof-parse"
    case "$line2" in
        'operation '*) op="${line2#operation }" ;;
        *) fail 128 " reason=proof-parse" ;;
    esac
    [ "$op" = "${C1008_OPERATION:-}" ] || fail 128 " reason=proof-operation"
    case "$line3" in
        'origin '*) oh="${line3#origin }" ;;
        *) fail 128 " reason=proof-parse" ;;
    esac
    [[ "$oh" =~ ^[0-9a-f]{64}$ ]] || fail 128 " reason=proof-parse"
    expect="$(c1008_sha256 "$c1008_scrubbed")"
    [ "$oh" = "$expect" ] || fail 128 " reason=proof-origin"
    case "$line4" in
        'repo '*) rp="${line4#repo }" ;;
        *) fail 128 " reason=proof-parse" ;;
    esac
    [ "$rp" = "$rel" ] || fail 128 " reason=proof-repo"
    case "$line5" in
        'created '*) created="${line5#created }" ;;
        *) fail 128 " reason=proof-parse" ;;
    esac
    [[ "$created" =~ ^[0-9]+$ ]] || fail 128 " reason=proof-stale"
    started="${C1008_OPERATION_STARTED:-}"
    [[ "$started" =~ ^[0-9]+$ ]] || fail 128 " reason=proof-stale"
    [ "$created" -ge "$started" ] || fail 128 " reason=proof-stale"
    : > "$scratch/origin"
    skip=5
    # The pattern stays in a variable. A ] ] inside [[ is the end of the
    # conditional, so the character class cannot be written inline.
    ref_re=$'^[0-9a-f]{40}\trefs/(heads|tags)/[^[:space:]]+$'
    while IFS= read -r line || [ -n "$line" ]; do
        if [ "$skip" -gt 0 ]; then
            skip=$((skip - 1))
            continue
        fi
        [ -n "$line" ] || fail 128 " reason=proof-parse"
        [[ "$line" =~ $ref_re ]] || fail 128 " reason=proof-parse"
        lower="$(printf '%s' "$line" | tr '[:upper:]' '[:lower:]')"
        case "$lower" in
            *ghp_*|*gho_*|*ghu_*|*ghs_*|*ghr_*|*github_pat_*|*token*|*password*|*secret*)
                fail 128 " reason=proof-parse"
                ;;
        esac
        printf '%s\n' "$line" >> "$scratch/origin"
        n=$((n + 1))
    done < "$file"
    [ "$n" -ge 1 ] || fail 128 " reason=proof-parse"
}
# C1609_CONTENT_AUDIT_INSERT
c1609_prepare_common() { c1609_skip_publication=0; }
c1609_consider_fetch_head() { consider_pseudoref "$1" FETCH_HEAD; }
c1609_list_offenders() { :; }
c1609_finish_blocks() { :; }
consider_origin() {
    local rep="${common_repo[$top]}" oid ref type lines ls_status=0
    audit_repo="$rep"
    audit_check=ls-remote
    c1008_ls_remote_status || ls_status=$?
    if [ "$ls_status" = 3 ]; then
        c1008_apply_host_proof
    fi
    audit_check=origin-parse
    sort "$scratch/origin" > "$scratch/origin-sorted" || fail $?
    [ -s "$scratch/origin-sorted" ] || refuse_unknown origin-empty 0 "$rep"
    : > "$scratch/origin-oids"
    : > "$scratch/advertised"
    # Heads may be present-head comparisons. V2 salvage commits become comparisons
    # only after the bound bundle validates. Tags retain exact-object semantics.
    while IFS=$'\t' read -r oid ref || [ -n "$oid$ref" ]; do
        [[ "$oid" =~ ^[0-9a-f]{40}$ ]] || refuse_unknown origin-parse 2 "$rep"
        case "$ref" in
            refs/heads/*) printf '%s\n' "$oid" >> "$scratch/origin-oids" ;;
            refs/tags/*) ;;
            refs/antiphon/salvage/*) c1609_is_origin_salvage_ref "$oid" "$ref" || refuse_unknown origin-parse 2 "$rep" ;;
            *) refuse_unknown origin-parse 2 "$rep" ;;
        esac
        printf '%s\n' "$oid" >> "$scratch/advertised"
    done < "$scratch/origin-sorted"
    # Origin is ahead of a clone that stopped fetching (a drained runner) while other
    # runners push. The advertised heads present here are comparisons; a present
    # non-commit head refuses. Origin's heads fetched into the scratch proof
    # repository are added (fetch_origin); without them only the present heads
    # count for v1. V2 must validate its offline bundle even when all heads are
    # already local; a failed graph cannot authorize a present-head fallback.
    audit_check=origin-present
    git --git-dir="$top" cat-file --batch-check='%(objectname) %(objecttype)' < "$scratch/origin-oids" > "$scratch/present" 2>/dev/null || fail $?
    present=()
    lines=0
    while IFS=' ' read -r oid type || [ -n "$oid$type" ]; do
        lines=$((lines + 1))
        [[ "$oid" =~ ^[0-9a-f]{40}$ ]] || fail 2
        case "$type" in
            commit) present+=("$oid") ;;
            missing) ;;
            *) refuse_unknown origin-type 0 "$rep" ;;
        esac
    done < "$scratch/present"
    [ "$lines" = "$(wc -l < "$scratch/origin-oids")" ] || fail 2
    commons_fetched=$((commons_fetched + 1))
    fetch_origin "$commons_fetched" || {
        [ "${C1609_CONTENT_V2:-}" != 1 ] || refuse_unknown origin-bundle 2 "$rep"
        proof_dir=''; fetched=()
    }
    comparisons=("${present[@]}" "${fetched[@]}")
    if [ -n "$proof_dir" ]; then cmp=(git --git-dir="$proof_dir"); proof=fetched; else cmp=(git --git-dir="$top"); proof=present; fi
    audit_check=origin-present
    [ "${#comparisons[@]}" -gt 0 ] || refuse_unknown origin-present 0 "$rep"
}
# Collect and validate local state independently of origin publication.
consider_local() {
    local rep="${common_repo[$top]}" admin tip lines oid type
    audit_repo="$rep"
    audit_check=bare
    top_bare="$(git --git-dir="$top" rev-parse --is-bare-repository 2>/dev/null)" || fail $?
    case "$top_bare" in true|false) ;; *) refuse_unknown bare 2 "$rep" ;; esac
    : > "$scratch/tips"
    audit_repo="$rep"
    consider_gitdir "$top" common
    consider_tips "$top"
    audit_repo="$rep"
    consider_main
    if [ -d "$top/worktrees" ]; then
        audit_check=worktree-list
        find "$top/worktrees" -mindepth 1 -maxdepth 1 -print0 > "$scratch/admins" 2>/dev/null || fail $?
        sort -z "$scratch/admins" > "$scratch/admins-sorted" || fail $?
        while IFS= read -r -d '' admin; do
            consider_linked "$admin"
        done < "$scratch/admins-sorted"
    fi
    audit_repo="$rep"
    audit_check=tips
    sort -u "$scratch/tips" > "$scratch/unique" || fail $?
    [ -s "$scratch/unique" ] || refuse_unknown tips-empty 0 "$rep"
    while IFS= read -r tip; do
        [[ "$tip" =~ ^[0-9a-f]{40}$ ]] || refuse_unknown tips 2 "$rep"
    done < "$scratch/unique"
    # Traverse the full graph, without the publication exclusions that could hide
    # a missing ancestor. Only blobs are optional in the blobless seed contract.
    audit_check=rev-list-objects
    # Present heads only: fetched heads live in the scratch repository.
    { cat "$scratch/unique"; printf '%s\n' "${present[@]}"; } > "$scratch/roots" || fail $?
    timeout --kill-after=5s 30s git --git-dir="$top" rev-list --objects --no-object-names --filter=blob:none --missing=error --stdin \
        < "$scratch/roots" > "$scratch/objects" 2>/dev/null || fail $?
    # Each tip's own (unpeeled) object. A commit is proven by the count below. An
    # annotated tag, a tag of a tag, a tree or a blob is itself work (a tag's
    # message, a tree's paths): it is published only when origin advertises that
    # very object, a tree also when a present origin head reaches it. An advertised
    # tag's commit is still counted.
    audit_check=tip-type
    git --git-dir="$top" cat-file --batch-check='%(objectname) %(objecttype)' < "$scratch/unique" > "$scratch/types" 2>/dev/null || fail $?
    : > "$scratch/commit-tips"; : > "$scratch/tag-tips"; : > "$scratch/tree-tips"; : > "$scratch/blob-tips"
    lines=0
    while IFS=' ' read -r oid type || [ -n "$oid$type" ]; do
        lines=$((lines + 1))
        [[ "$oid" =~ ^[0-9a-f]{40}$ ]] || fail 2
        case "$type" in
            commit|tag|tree|blob) printf '%s\n' "$oid" >> "$scratch/$type-tips" ;;
            *) refuse_unknown tip-type 1 "$rep" ;;
        esac
    done < "$scratch/types"
    [ "$lines" = "$(wc -l < "$scratch/unique")" ] || fail 2
}
# One pass per common directory, shared by every entry that uses it.
consider_common() {
    local rep="${common_repo[$top]}" oid type tip count hash proof rel
    c1609_skip_publication=0
    if [ "${C1609_CONTENT_V2:-}" = 1 ]; then
        c1609_prepare_common
        if [ "${c1609_skip_publication:-0}" = 1 ]; then
            return 0
        fi
    fi
    consider_origin
    consider_local
    sort -u "$scratch/advertised" > "$scratch/advertised-sorted" || fail $?
    audit_check=tip-object
    for type in tag tree blob; do
        sort -u "$scratch/$type-tips" > "$scratch/$type-sorted" || fail $?
        comm -23 "$scratch/$type-sorted" "$scratch/advertised-sorted" > "$scratch/$type-unadvertised" || fail $?
    done
    [ ! -s "$scratch/tag-unadvertised" ] && [ ! -s "$scratch/blob-unadvertised" ] || refuse_unpublished "$rep" tip-object
    if [ -s "$scratch/tree-unadvertised" ]; then
        audit_check=tip-tree
        printf '%s\n' "${comparisons[@]}" | timeout --kill-after=5s 30s "${cmp[@]}" rev-list --objects --no-object-names \
            --filter=blob:none --missing=error --stdin > "$scratch/reached" 2>/dev/null || fail $?
        sort -u "$scratch/reached" > "$scratch/reached-sorted" || fail $?
        comm -23 "$scratch/tree-unadvertised" "$scratch/reached-sorted" > "$scratch/tree-unreached" || fail $?
        [ ! -s "$scratch/tree-unreached" ] || refuse_unpublished "$rep" tip-object
    fi
    audit_check=tip-tag
    while IFS= read -r tip; do printf '%s^{commit}\n' "$tip"; done < "$scratch/tag-sorted" > "$scratch/peel" || fail $?
    git --git-dir="$top" cat-file --batch-check='%(objectname) %(objecttype)' < "$scratch/peel" > "$scratch/peeled" 2>/dev/null || fail $?
    while IFS=' ' read -r oid type || [ -n "$oid$type" ]; do
        case "$type" in
            commit) printf '%s\n' "$oid" >> "$scratch/commit-tips" ;;
            missing) ;;
            *) fail 2 ;;
        esac
    done < "$scratch/peeled"
    # Every commit tip at once against every origin head (present or fetched): zero
    # commits reachable from a tip and from no head means each tip is published.
    audit_check=rev-list
    { cat "$scratch/commit-tips"; printf '^%s\n' "${comparisons[@]}"; } > "$scratch/count-input" || fail $?
    count="$(timeout --kill-after=5s 30s "${cmp[@]}" rev-list --count --stdin < "$scratch/count-input" 2>/dev/null)" || fail $?
    [[ "$count" =~ ^[0-9]+$ ]] || refuse_unknown rev-list-count 2 "$rep"
    [ "$count" = 0 ] || refuse_unpublished "$rep" rev-list "$(unpublished_detail)"
    hash="$(digest "$top")"
    while IFS= read -r tip; do
        printf 'tip=%s common=%s\n' "$tip" "$hash"
    done < "$scratch/unique"
    if [ "${C1609_CONTENT_V2:-}" = 1 ]; then
        rel="$(proof_repo "$rep")" || fail 2
        while IFS=' ' read -r oid type; do
            printf 'C1609_PROVED_OBJECT repo=%s object=%s type=%s\n' "$rel" "$oid" "$type"
        done < "$scratch/types"
    fi
}
cleanup() {
    local pids
    pids="$(jobs -p)" || pids=''
    if [ -n "$pids" ]; then
        kill $pids 2>/dev/null || :
        wait 2>/dev/null || :
    fi
    if [ -n "$scratch" ] && [ -d "$scratch" ]; then rm -rf -- "$scratch" || :; fi
}
trap 'fail $?' ERR
trap 'exit 143' TERM
trap cleanup EXIT
dirty_parallel="$(nproc 2>/dev/null)" || dirty_parallel=1
[[ "$dirty_parallel" =~ ^[1-9][0-9]*$ ]] || dirty_parallel=1
[ "$dirty_parallel" -le 8 ] || dirty_parallel=8
audit_check=readlink-root
path_of readlink -e /work || fail $?
root="$path_out"
# A shell-supplied mode must not turn the publication audit into a pass.
# Inventory and a host proof are mutually exclusive.
if [ -n "${C1008_AUDIT_MODE:-}" ] && [ "${C1008_AUDIT_MODE}" != inventory ]; then
    audit_check=audit-mode
    audit_repo="$root"
    fail 2
fi
if [ "${C1008_AUDIT_MODE:-}" = inventory ] && [ -n "${C1008_HOST_PROOF:-}" ]; then
    audit_check=audit-mode
    audit_repo="$root"
    fail 2
fi
if [ -n "${C1008_TMP_MOUNT:-}" ]; then
    audit_check=readlink-tmp
    [ ! -L "$C1008_TMP_MOUNT" ] || fail 2
    path_of readlink -e -- "$C1008_TMP_MOUNT" || fail $?
    tmp_root="$path_out"
    [ -d "$tmp_root" ] && [ "$tmp_root" != / ] || fail 2
fi
audit_check=scratch
if [ "${C1609_CONTENT_V2:-}" = 1 ]; then
    scratch="$(mktemp -d /audit-scratch/c1008-audit-XXXXXXXX)" || fail $?
else
    scratch="$(mktemp -d /tmp/c1008-audit-XXXXXXXX)" || fail $?
fi
declare -A tmp_verified=()
tmp_pointers=()
# CARD-2771. Share the physical walk with link discovery and v2 findings.
# Keep admin candidates out of git -C: it could open the enclosing checkout.
work_roster=(
    \( -name .git -o -name HEAD ! -path '*/.git/HEAD' \( -type f -o -type l \) \)
    \( -path '*/.git/*' -fprint0 "$scratch/admin-candidates" -o
       \( -name .git -o -type f -o -type l \) -fprint0 "$scratch/repositories" \)
    , -type l -fprint0 "$scratch/links"
)
# A HEAD beside objects, commondir, packed-refs or refs is another store.
# Work and temp share this test. A branch named refs or objects/x may refuse.
admin_head_blocked() {
    local path="$1" admin dir
    admin="${path%%/.git/*}/.git"
    # The common pass owns module roots and linked admins, never a
    # second store below them. A linked admin borrows its objects.
    dir="${path%/HEAD}"
    if [[ ${dir%/*} == "$admin/modules" ]]; then return 0; fi
    if [[ -e $dir/objects || -L $dir/objects ]]; then
        refuse_unknown git-dir-shape 0 "$dir" reason=layout
    fi
    if [[ ${dir%/*} == "$admin/worktrees" ]]; then return 0; fi
    # logs/HEAD beside logs/refs is an ordinary reflog.
    if [[ -e $dir/commondir || -L $dir/commondir || -e $dir/packed-refs || -L $dir/packed-refs ||
          ( $dir != */logs && ( -e $dir/refs || -L $dir/refs ) ) ]]; then
        refuse_unknown git-dir-shape 0 "$dir" reason=layout
    fi
}
check_work_admin() {
    local path admin
    while IFS= read -r -d '' path; do
        admin="${path%%/.git/*}/.git"
        case "${path#"$admin"/}" in
            antiphon-evidence/*|review-evidence/*)
                audit_repo="${admin%/.git}"
                refuse_evidence_entry "$admin" "$path" ;;
            .git|*/.git) refuse_unknown git-dir-shape 0 "$path" reason=layout ;;
        esac
        admin_head_blocked "$path"
    done < "$scratch/admin-candidates"
}
audit_check=find-repositories
if [ "${C1609_CONTENT_V2:-}" = 1 ]; then
    c1609_list_offenders || fail $?
else
    find_repositories "$root" -xdev "${work_roster[@]}"
    check_work_admin || fail $?
fi
# Per entry: its own Git directory and checkout. Common directories are audited
# once each afterwards.
while IFS= read -r -d '' entry; do
    case "$entry" in
        */.git) repo="${entry%/.git}" ;;
        */HEAD)
            repo="${entry%/HEAD}"
            # A file named HEAD names a repository only in a directory shaped like a
            # Git directory. Elsewhere it is checkout content (ignored build output or
            # a tracked file, audited with that checkout) or lies outside any
            # repository: it adds no entry, so it cannot change the receipt.
            shaped=0
            for marker in objects refs packed-refs commondir; do
                if [ -e "$repo/$marker" ] || [ -L "$repo/$marker" ]; then shaped=1; fi
            done
            [ "$shaped" = 1 ] || continue
            ;;
        *) refuse_unknown find-repositories 2 "$entry" ;;
    esac
    audit_repo="$repo"
    volume_root="$root"
    if [ -n "$tmp_root" ] && [[ "$repo/" == "$tmp_root/"* ]]; then volume_root="$tmp_root"; fi
    audit_check=git-common-dir
    path_of git -C "$repo" rev-parse --path-format=absolute --git-common-dir 2>/dev/null || fail $?
    path_of readlink -e -- "$path_out" || fail $?
    top="$path_out"
    [[ "$top/" == "$volume_root/"* ]] || refuse_unknown common-dir-confine 0 "$repo"
    audit_check=git-dir
    path_of git -C "$repo" rev-parse --absolute-git-dir 2>/dev/null || fail $?
    path_of readlink -e -- "$path_out" || fail $?
    gitdir="$path_out"
    [[ "$gitdir/" == "$volume_root/"* ]] || refuse_unknown git-dir-confine 0 "$repo"
    if [ "$volume_root" = "$tmp_root" ]; then
        # Gitfiles are checked through their admin below. A standalone entry
        # must be this exact common directory, never a parent or redirect.
        [ "$gitdir" = "$top" ] && [ "$gitdir" = "${entry%/HEAD}" ] || refuse_unknown git-dir-layout 0 "$repo"
    fi
    case "$entry" in
        */HEAD)
            if [ "$gitdir" != "$repo" ]; then
                # A subdirectory of a Git directory (logs/, refs/) belongs to it. Any
                # other Git-shaped directory that Git does not open refuses.
                [[ "$repo/" == "$gitdir/"* ]] || refuse_unknown git-dir-shape 0 "$repo"
                continue
            fi
            ;;
        *)
            # Git never shows an entry named .git as content: a .git directory that is
            # not this checkout's Git directory could hide files.
            if [ -d "$entry" ] && ! { path_of readlink -e -- "$entry" && [ "$path_out" = "$gitdir" ]; }; then
                refuse_unknown dot-git 0 "$repo"
            fi
            ;;
    esac
    repos=$((repos + 1))
    git_dirs[$top]=1
    git_dirs[$gitdir]=1
    # Every Git directory is the common directory or one of its worktrees/<id>,
    # so the common pass classifies it.
    [ "$gitdir" = "$top" ] || [ "${gitdir%/*}" = "$top/worktrees" ] || refuse_unknown git-dir-layout 0 "$repo"
    for directory in "$top" "$gitdir"; do
        [ ! -s "$directory/info/grafts" ] || refuse_unknown grafts 0 "$repo"
        for marker in index.lock MERGE_HEAD CHERRY_PICK_HEAD REVERT_HEAD rebase-merge rebase-apply; do
            [ ! -e "$directory/$marker" ] || refuse_unknown "lock-$marker" 0 "$repo"
        done
    done
    audit_check=shallow
    shallow="$(git -C "$repo" rev-parse --is-shallow-repository 2>/dev/null)" || fail $?
    [ "$shallow" = false ] || refuse_unknown shallow 0 "$repo"
    # Exit 0 keeps the promisor checkout on the same publication proof. Exit 1
    # means it is not partial. Any other status cannot be classified.
    audit_check=config-promisor
    partial_status=0
    git -C "$repo" config --get-regexp '^(extensions\.partialclone|remote\..*\.promisor)$' >/dev/null 2>&1 || partial_status=$?
    case "$partial_status" in
        0) partial_repos=$((partial_repos + 1)) ;;
        1) ;;
        *) fail "$partial_status" ;;
    esac
    audit_check=bare
    bare="$(git -C "$repo" rev-parse --is-bare-repository 2>/dev/null)" || fail $?
    case "$bare" in
        false)
            if [ "$volume_root" = "$root" ] && selector_fixture "$repo"; then
                selector_parents[$selector_parent]=1
                printf 'disposable-fixture classifier=selector-evidence-v1 path=%s parent=%s\n' \
                    "$(rel_repo "$repo")" "$(rel_repo "$selector_parent")"
                continue
            fi
            audited_checkouts[$repo]=1
            # Inventory only classifies ls-remote. A dirty tree is still a
            # publication refusal, so the proof path keeps queue_dirty.
            if [ "${C1008_AUDIT_MODE:-}" != inventory ]; then
                queue_dirty "$repo" status
            fi
            ;;
        true) ;;
        *) refuse_unknown bare 2 "$repo" ;;
    esac
    printf 'entry repo=%s common=%s\n' "$(digest "$repo")" "$(digest "$top")"
    if [ -z "${common_seen[$top]+x}" ]; then
        common_seen[$top]=1
        common_repo[$top]="$repo"
        commons+=("$top")
    fi
done < "$scratch/repositories"
# A fixture cannot supply its own enclosing-checkout proof. In either mode its
# parent must be an independently enumerated checkout, never another skipped repo.
for selector_parent in "${!selector_parents[@]}"; do
    [ -n "${audited_checkouts[$selector_parent]+x}" ] || refuse_unknown selector-parent 2 "$selector_parent"
done
# Inventory lists authentication failures and exits before publication, dirty
# drain, and link checks. Any other ls-remote failure already refused above.
if [ "${C1008_AUDIT_MODE:-}" = inventory ]; then
    # Discovery above does not supply the final binding. Time every URL read
    # below, after discovery, so setup cannot age the live-origin effect window.
    if [ "${C1609_CONTENT_V2:-}" = 1 ]; then
        c1609_emit_binding_clock || fail 2 ' reason=binding-clock'
    fi
    for top in "${commons[@]}"; do
        audit_repo="${common_repo[$top]}"
        if [ "${C1609_CONTENT_V2:-}" = 1 ] && declare -F c1609_consider_test_output >/dev/null 2>&1; then
            c1609_skip_publication=0
            c1609_consider_test_output
            if [ "${c1609_skip_publication:-0}" = 1 ]; then
                continue
            fi
        fi
        audit_check=ls-remote
        ls_status=0
        c1008_ls_remote_status || ls_status=$?
        if [ "$ls_status" = 0 ]; then
            continue
        fi
        if [ "$ls_status" != 3 ]; then
            fail "$ls_status"
        fi
        rel="$(proof_repo "$audit_repo")"
        c1008_rel_safe "$rel" || fail 128
        path_of git --git-dir="$top" remote get-url origin 2>/dev/null || fail 128
        url="$path_out"
        c1008_scrub_origin "$url" || fail 128
        origin_hash="$(c1008_sha256 "$c1008_scrubbed")"
        proof_name="$(c1008_proof_name "$rel" "$c1008_scrubbed")"
        [[ "$origin_hash" =~ ^[0-9a-f]{64}$ ]] && [[ "$proof_name" =~ ^[0-9a-f]{64}$ ]] || fail 128
        printf 'C1008_PRIVATE_ORIGIN repo=%s origin=%s originHash=%s proofName=%s\n' \
            "$rel" "$c1008_scrubbed" "$origin_hash" "$proof_name"
    done
    exit 0
fi
drain_dirty
for top in "${commons[@]}"; do
    consider_common
done
# A .git file inside a registered tmp checkout must be the pointer of a registered
# tmp checkout at that very directory (consider_tmp_git).
audit_check=tmp-git
for checkout in "${tmp_pointers[@]}"; do
    [ -n "${tmp_verified[$checkout]+x}" ] || refuse_unknown dot-git 0 "$checkout"
done
for ((nested = 0; nested < ${#tmp_nested[@]}; nested += 2)); do
    [ "${tmp_registered[${tmp_nested[nested]}]:-}" = "${tmp_nested[nested + 1]}" ] || refuse_unknown dot-git 0 "${tmp_nested[nested + 1]}"
done
drain_dirty
# Symlinks, after every checkout's content audit. A link inside a checkout's work
# tree is that checkout's content, never followed: ignored, compared by link text
# when tracked, refused as untracked otherwise, wherever it points. A link inside a
# Git directory or outside every checkout must resolve inside the volume.
link_owner() {
    local path="$1"
    case "$path" in */.git|*/.git/*) printf git; return 0 ;; esac
    path="${path%/*}"
    while :; do
        [ -z "${git_dirs[$path]+x}" ] || { printf git; return 0; }
        [ -z "${work_trees[$path]+x}" ] || { printf tree; return 0; }
        [ -n "$path" ] && [ "$path" != "$root" ] || { printf none; return 0; }
        path="${path%/*}"
    done
}
while IFS= read -r -d '' link; do
    audit_check=link-resolve
    audit_repo="$link"
    status=0
    path_of readlink -e -- "$link" || status=$?
    resolved="$path_out"
    if [ "$status" = 0 ] && [[ "$resolved/" == "$root/"* ]]; then continue; fi
    [ "$(link_owner "$link")" != tree ] || continue
    [ "$status" = 0 ] || fail "$status"
    refuse_unknown link-confine 0 "$link"
done < "$scratch/links"
c1609_finish_blocks
printf 'repositories=%s partial=%s\n' "$repos" "$partial_repos"
# The offline helper cannot observe origin withdrawal. Its successful scan is
# provisional, never an exit-0 retirement authorization. Only the enclosing
# coordinator can finish it through the live publication gate before Ready/effect.
if [ "${C1609_CONTENT_V2:-}" = 1 ] && [ "${C1008_AUDIT_MODE:-}" != inventory ] && [ -n "${C1008_HOST_PROOF:-}" ]; then
    printf 'audit check=publication-pending status=6 repo=.\nRecycleGitAuditUnknown\n'
    exit 6
fi
# C1008_AUDIT_END
C1008_AUDIT_BODY
case "$c1008_audit_body" in
    *'# C1008_AUDIT_END'*) ;;
    *) printf 'audit check=audit-body status=2 repo=.\nRecycleGitAuditUnknown\n'; exit 2 ;;
esac
c1008_audit_status=0
audit_cap="${C1008_AUDIT_TIMEOUT_SECONDS:-10800}"
case "$audit_cap" in
    [1-9]|[1-9][0-9]|[1-9][0-9][0-9]|[1-9][0-9][0-9][0-9]|[1-9][0-9][0-9][0-9][0-9]|[1-9][0-9][0-9][0-9][0-9][0-9]|[1-9][0-9][0-9][0-9][0-9][0-9][0-9]) ;;
    *)
        printf 'audit check=audit-timeout status=2 repo=.\n'
        printf 'RecycleGitAuditUnknown\n'
        exit 2
        ;;
esac
timeout --kill-after=10s "${audit_cap}s" bash -c "$c1008_audit_body" || c1008_audit_status=$?
case "$c1008_audit_status" in
    124|137)
        printf 'audit check=audit-timeout status=%s repo=.\n' "$c1008_audit_status"
        printf 'RecycleGitAuditUnknown\n'
        exit 2
        ;;
esac
exit "$c1008_audit_status"
C1008_GIT
)"
    file="${C1609_CONTENT_AUDIT_FILE:-}"
    if [ ! -f "$file" ] || [ -L "$file" ]; then
        file="$(dirname "$0")/c1008-content-audit.sh"
    fi
    if [ -f "$file" ] && [ ! -L "$file" ]; then
        insert="$(cat -- "$file")"
        case "$insert" in
            *C1008_AUDIT_BODY*|*C1008_GIT*|*C1609_CONTENT_AUDIT_INSERT*) insert='' ;;
        esac
        if [ -n "$insert" ]; then
            # Literal splice. ${var//pat/repl} treats & as the matched text and
            # expands ${} inside the replacement, which rewrites this file.
            stub=$'# C1609_CONTENT_AUDIT_INSERT\nc1609_prepare_common() { c1609_skip_publication=0; }\nc1609_consider_fetch_head() { consider_pseudoref "$1" FETCH_HEAD; }\nc1609_list_offenders() { :; }\nc1609_finish_blocks() { :; }'
            case "$program" in
                *"$stub"*)
                    # The first match gives the byte offset. A second #*stub
                    # search retries the glob at every possible prefix length.
                    prefix="${program%%"$stub"*}"
                    suffix="${program:${#prefix}+${#stub}}"
                    case "$suffix" in
                        *"$stub"*) ;;
                        *) program="${prefix}${insert}${suffix}" ;;
                    esac
                    ;;
            esac
        fi
    fi
    printf '%s\n' "$program"
}

# Retirement preserves shared cache identities without inspecting a seed marker,
# starting helpers, creating a missing volume or requiring a warm helper image.
c1008_cache_preservation() {
    require_lane host
    local role name facts mount canonical result='{}'
    for role in nuget-packages nuget-scratch npm-content; do
        case "$role" in nuget-packages) name="$C849_PACKAGES" ;; nuget-scratch) name="$C849_SCRATCH" ;; npm-content) name="$C849_NPM" ;; esac
        facts="$(c1008_volume "$name")" || c1008_refuse RecycleVolumeIdentityMismatch
        [ "$facts" != null ] || c1008_refuse RecycleVolumeIdentityMismatch
        printf '%s' "$facts" | jq -e --arg role "$role" '
            .Labels["io.antiphon.owner"]=="server2-runner" and
            .Labels["io.antiphon.cache-schema"]=="1" and .Labels["io.antiphon.cache-role"]==$role' >/dev/null \
            || c1008_refuse RecycleVolumeIdentityMismatch
        mount="$(printf '%s' "$facts" | jq -r .Mountpoint)"
        canonical="$(sudo -n readlink -e -- "$mount" 2>/dev/null)" || c1008_refuse RecycleVolumeIdentityMismatch
        [ "$canonical" = "$mount" ] || c1008_refuse RecycleVolumeIdentityMismatch
        result="$(printf '%s' "$result" | jq -c --arg name "$name" --argjson facts "$facts" '.[$name]=$facts')" || c1008_refuse RecycleVolumeIdentityMismatch
    done
    printf '%s' "$result"
}

c1008_private_identity() {
    local facts="$1" name="$2" project="$3" role="$4" stamp
    [ "$facts" != null ] || return 0
    printf '%s' "$facts" | jq -e --arg name "$name" --arg project "$project" --arg role "$role" '
        .Name==$name and .Labels["com.docker.compose.project"]==$project and
        .Labels["com.docker.compose.volume"]==$role' >/dev/null || return 2
    stamp="$(printf '%s' "$facts" | jq -r .CreatedAt)"
    [[ "$stamp" =~ ^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]{1,9})?(Z|[+-][0-9]{2}:[0-9]{2})$ ]] || return 2
    date -u -d "$stamp" +%s >/dev/null 2>&1 || return 2
}

# Ownership includes the actual inspected mount topology, not labels alone.
c1008_owned_mounts() {
    require_lane host
    local owned="$1" model="$2" volumes="$3" source canonical kind file
    # Metadata in the Docker host namespace only; no contents or inode pinning.
    while IFS=$'\t' read -r source file; do
        [ -n "$source" ] || continue
        canonical="$(sudo -n readlink -e -- "$source" 2>/dev/null)" || c1008_refuse RecycleContainerStateUnknown
        [ "$canonical" = "$source" ] || c1008_refuse RecycleContainerStateUnknown
        kind="$(sudo -n stat -c %F -- "$source" 2>/dev/null)" || c1008_refuse RecycleContainerStateUnknown
        if [ "$file" = true ]; then [ "$kind" = 'regular file' ] || c1008_refuse RecycleContainerStateUnknown
        else [ "$kind" = directory ] || c1008_refuse RecycleContainerStateUnknown; fi
    done < <(printf '%s' "$model" | jq -r '.c994Topology.services[][] | select(.kind=="bind" or .kind=="secret") | [.source,.file] | @tsv' | sort -u)
    C1008_OWNED="$(printf '%s' "$owned" | jq -ce --argjson model "$model" --argjson volumes "$volumes" '
      map(. as $c | .Config.Labels["com.docker.compose.service"] as $service |
        $model.c994Topology.services[$service] as $expected |
        [.Mounts[] | select(.Type!="tmpfs")] as $actual |
        if ($actual|length)!=([$expected[]|select(.kind!="tmpfs")]|length) or
           (.Mounts|map(.Destination)|unique|length)!=(.Mounts|length) then error("mount count") else . end |
        if ([$expected[]|select(.kind=="tmpfs")]|length)==0 and
          ((($c.HostConfig.Tmpfs // {})|length)!=0 or (($c.HostConfig.Mounts // [])|length)!=0 or any($c.Mounts[]; .Type=="tmpfs"))
        then error("undeclared tmpfs") else . end |
        [ $expected[] | . as $e |
          if .kind=="tmpfs" then
            ($c.HostConfig.Tmpfs // {}) as $t |
            ($c.HostConfig.Mounts // []) as $hm |
            [$c.Mounts[]|select(.Type=="tmpfs")] as $im |
            if ($t|type)!="object" or ($hm|type)!="array" or
              ($hm|length)>1 or
              (($t|keys)-[$e.target]|length)!=0 or
              any($hm[]; .Type!="tmpfs" or .Target!=$e.target or
                (has("ReadOnly") and (.ReadOnly|type)!="boolean") or .ReadOnly==true or
                (.TmpfsOptions!=null and .TmpfsOptions!={})) or
              (if $t|has($e.target) then $t[$e.target]!="" else ($hm|length)!=1 end) or
              any($im[]; .Destination!=$e.target or .RW!=true or (.RW|type)!="boolean" or
                (.Source!=null and .Source!="")) then error("tmpfs proof") else $e end
          else
            [$actual[]|select(.Destination==$e.target)] as $found |
            (if ($found|length)!=1 then error("destination") else $found[0] end) as $m |
            if ($m.RW|type)=="boolean" and $m.RW==$e.rw and
              (if $e.kind=="volume" then $m.Type=="volume" and $m.Name==$e.source and
                $m.Source==($volumes[$e.source].Mountpoint // $volumes[$e.source].original.Mountpoint) and
                ($m.Source|type)=="string"
               else $m.Type=="bind" and $m.Source==$e.source end)
            then $e else error("mount identity") end
          end ] as $topology |
        . + {Topology:{version:1,mounts:($topology|sort_by(.target))}})')" || c1008_refuse RecycleContainerStateUnknown
}

c1008_verify_tmp() {
    local container="$1" mode
    mode="$(docker exec -u 1654:1654 "$container" stat -c %a /tmp 2>/dev/null)" || c1008_refuse RecycleTmpUnavailable
    [ "$mode" = 1777 ] || c1008_refuse RecycleTmpModeInvalid
    # The runner creates /tmp/antiphon-pty-hosts on first session launch. An absent
    # path is success. A present path must be a real directory this uid can search,
    # containing a regular file it can read. A failed exec is not an absent path.
    docker exec -u 1654:1654 "$container" sh -c \
        'p=/tmp/antiphon-pty-hosts
        if [ ! -e "$p" ] && [ ! -L "$p" ]; then exit 0; fi
        if [ -L "$p" ] || [ ! -d "$p" ] || [ ! -r "$p" ] || [ ! -x "$p" ]; then exit 1; fi
        hit=$(find -H "$p" -type f -readable -print -quit)
        [ -n "$hit" ]' \
        >/dev/null 2>&1 || c1008_refuse RecycleTmpAssetsMissing
}

# CARD-1607. Optional read-only host proof. Absent proof leaves the docker
# arguments unchanged. A shell-exported audit mode refuses before docker.
c1008_forward_host_proof() {
    local -n _mounts="$1"
    local mode="${2:-}" proof started
    if [ -n "${C1008_AUDIT_MODE:-}" ]; then
        printf 'audit check=audit-mode status=2 repo=.\n'
        return 2
    fi
    if [ -n "$mode" ] && [ "$mode" != inventory ]; then
        printf 'audit check=audit-mode status=2 repo=.\n'
        return 2
    fi
    if [ "$mode" = inventory ]; then
        if [ -n "${C1008_HOST_PROOF:-}" ]; then
            printf 'audit check=audit-mode status=2 repo=.\n'
            return 2
        fi
        _mounts+=(--env C1008_AUDIT_MODE=inventory)
        return 0
    fi
    [ -z "${C1008_HOST_PROOF:-}" ] && return 0
    proof="$C1008_HOST_PROOF"
    started="${C1008_OPERATION_STARTED:-}"
    [[ "$proof" =~ ^/[A-Za-z0-9._/-]+$ ]] && [[ "$proof" != *..* ]] && [[ "$proof" != *//* ]] \
        && [[ "${C1008_OPERATION:-}" =~ ^c1008[0-9a-f]{32}$ ]] \
        && [[ "$started" =~ ^[0-9]+$ ]] && [ -d "$proof" ] && [ ! -L "$proof" ] \
        || { printf 'audit check=host-proof status=2 repo=.\n'; return 2; }
    _mounts+=(--mount "type=bind,source=$proof,target=/c1008-host-proof,readonly")
    _mounts+=(--env C1008_HOST_PROOF=/c1008-host-proof)
    _mounts+=(--env "C1008_OPERATION=$C1008_OPERATION")
    _mounts+=(--env "C1008_OPERATION_STARTED=$started")
    if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then
        [[ "${C1609_PROOF_NONCE:-}" =~ ^[0-9a-f]{32}$ ]] && [[ "${C1609_PROOF_INVENTORY:-}" =~ ^[0-9a-f]{64}$ ]] \
            || { printf 'audit check=host-proof status=2 repo=.\n'; return 2; }
        _mounts+=(--env "C1609_PROOF_NONCE=$C1609_PROOF_NONCE" --env "C1609_PROOF_INVENTORY=$C1609_PROOF_INVENTORY")
    fi
}

c1008_audit() {
    local work="$C1008_PROJECT"_work tmp="$C1008_PROJECT"_runner-tmp facts tmp_facts image helper output code=0 program
    local -a mounts=()
    if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then
        # Temp apply and preview execute the same read-only namespace scan. The
        # v1 create/start adapter below remains the main-recycle path.
        image="$(printf '%s' "$C1008_RECORD" | jq -r '.image // empty')"
        if [ -z "$image" ]; then
            image="$(c1609_resolve_current_audit)" || return 2
            C1008_RECORD="$(printf '%s' "$C1008_RECORD" | jq -c --arg image "$image" '.image=$image')" || return 2
        fi
        c1609_load_volume_metadata
        c1609_role_metadata > "$CASE_DIR/apply-audit.out" || code=$?
        if [ "$code" != 0 ]; then
            printf 'audit check=metadata status=2 repo=. reason=%s\n' "${c1609_meta_reason:-metadata}" >> "$CASE_DIR/apply-audit.out"
            cat -- "$CASE_DIR/apply-audit.out"
            return 2
        fi
        c1008_audit_readonly >> "$CASE_DIR/apply-audit.out" || code=$?
        cat -- "$CASE_DIR/apply-audit.out"
        return "$code"
    fi
    facts="$(c1008_volume "$work")" || return 2
    if [ "$facts" = null ]; then
        [ "$C1008_PROJECT" = "$TEMP_PROJECT" ] && { printf 'absent'; return 0; }
        return 2
    fi
    # The helper's own scratch (and the origin proof repository) is a private tmpfs.
    # The runner's tmp volume, which holds checkouts the runner registered under
    # /tmp, is mounted read-only beside /work when it exists; without it such a
    # checkout refuses worktree-confine.
    mounts=(--mount "type=volume,source=$work,target=/work,readonly" --mount "type=tmpfs,destination=/tmp,tmpfs-mode=1777,tmpfs-size=2147483648")
    tmp_facts="$(c1008_volume "$tmp")" || return 2
    if [ "$tmp_facts" != null ]; then
        mounts+=(--mount "type=volume,source=$tmp,target=/runner-tmp,readonly" --env C1008_TMP_MOUNT=/runner-tmp)
    fi
    image="$(printf '%s' "$C1008_RECORD" | jq -r '.image // empty')"
    if [ -z "$image" ]; then
        # An absent temp still needs a pinned uid-1654 helper. Never manufacture a
        # source volume while trying to inspect it.
        image="$(docker image inspect -f '{{.Id}}' "antiphon-server2/session-testing:${SHA:0:12}" 2>/dev/null)" \
            || return 2
    fi
    [[ "$image" =~ ^sha256:[0-9a-f]{64}$ ]] || return 2
    [ "$(docker image inspect -f '{{.Id}}' "$image" 2>/dev/null)" = "$image" ] || return 2
    local cap resolve_status=0
    cap="$(c1008_resolve_audit_cap)" || resolve_status=$?
    if [ "$resolve_status" != 0 ]; then
        printf '%s\n' "$cap"
        return 2
    fi
    mounts+=(--env "C1008_AUDIT_TIMEOUT_SECONDS=$cap")
    if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then
        mounts+=(--env C1609_CONTENT_V2=1)
    fi
    # Unset in production. The witness sets it so consider_tips can see a retained payload.
    if [ -n "${C1008_SCRATCH_QUOTA_BYTES:-}" ]; then
        mounts+=(--env "C1008_SCRATCH_QUOTA_BYTES=$C1008_SCRATCH_QUOTA_BYTES")
    fi
    c1008_forward_host_proof mounts || return 2
    program="$(c1008_git_program)"
    helper="$(docker create --user 1654:1654 --entrypoint /bin/bash \
        "${mounts[@]}" "$image" -c "$program" 2>/dev/null)" \
        || return 2
    [[ "$helper" =~ ^[0-9a-f]{64}$ ]] || return 2
    output="$(docker start -a "$helper" 2>/dev/null)" || code=$?
    docker rm -- "$helper" >/dev/null 2>&1 || return 2
    if [ "$code" != 0 ]; then
        printf '%s\n' "$output"
        case $'\n'"$output"$'\n' in
            *$'\nRecycleUnpublishedWork\n'*) return 3 ;;
            *$'\nRecycleWorktreeDirty\n'*) return 4 ;;
            *) return 2 ;;
        esac
    fi
    printf '%s' "$output" | sort
}

# Release only the helper this preview created. A missing id, a missing container,
# or a label that is not this run's is left untouched. docker kill runs only while
# that id is still running, so a helper --rm already removed is not killed.
c1008_preview_release() {
    local id="" label="" cid="" inspected="" got="" running="" watch="" candidate=""
    local writer reader
    id="${c1008_preview_owned_id:-}"
    label="${c1008_preview_owned_label:-}"
    cid="${c1008_preview_cidfile:-}"
    # A signal can arrive before the launch assignment. Bash also unsets the
    # coprocess variables on early exit, so retain the saved child for wait.
    watch="${c1008_preview_watch_pid:-${C1008_WATCH_PID:-}}"
    writer="${c1008_preview_watch_fd:-${C1008_WATCH[1]:-}}"
    reader="${C1008_WATCH[0]:-}"
    c1008_preview_owned_id=''
    c1008_preview_owned_label=''
    c1008_preview_cidfile=''
    c1008_preview_watch_pid=''
    c1008_preview_watch_fd=''
    # Watchdog health is not helper cleanup. A broken or expired watch is
    # recorded for finish to refuse; the return value covers cleanup only, so
    # a helper proved absent is still durably joined.
    if [ -n "$watch" ]; then
        [ -z "$writer" ] || exec {writer}>&- || c1008_preview_watch_failed=1
        [ -z "$reader" ] || exec {reader}<&- || c1008_preview_watch_failed=1
        wait "$watch" || c1008_preview_watch_failed=1
    fi
    if [ -z "$id" ] && [ -n "$cid" ] && [ -f "$cid" ]; then
        id="$(tr -d '[:space:]' < "$cid" 2>/dev/null || true)"
    fi
    # A cancelled Docker create may commit before its client writes --cidfile.
    # Temp can recover only its exact operation+nonce name AND matching label;
    # a same-prefix helper or a foreign label never establishes ownership.
    if [[ ! "$id" =~ ^[0-9a-f]{64}$ ]] && [ -n "${TEMP_PROJECT:-}" ] &&
        [ "${C1008_PROJECT:-}" = "$TEMP_PROJECT" ] && [[ "$label" =~ ^c1008[0-9a-f]{32}:[0-9a-f]{16}$ ]]; then
        candidate="c1008-preview-${label/:/-}"
        inspected="$(docker inspect "$candidate" 2>/dev/null)" || return 1
        id="$(printf '%s' "$inspected" | jq -er --arg name "/$candidate" --arg label "$label" '
            select(type=="array" and length==1) | .[0] |
            select(.Name==$name and .Config.Labels["io.antiphon.preview-audit"]==$label) |
            .Id | select(type=="string" and test("^[0-9a-f]{64}$"))')" || return 1
    fi
    [[ "$id" =~ ^[0-9a-f]{64}$ ]] || return 0
    [ -n "$label" ] || return 0
    inspected="$(docker inspect "$id" 2>/dev/null)" || return 0
    got="$(printf '%s' "$inspected" | jq -r '.[0].Config.Labels["io.antiphon.preview-audit"] // empty' 2>/dev/null || true)"
    [ "$got" = "$label" ] || return 0
    running="$(printf '%s' "$inspected" | jq -r '.[0].State.Running // empty' 2>/dev/null || true)"
    if [ "$running" = "true" ]; then
        docker kill "$id" >/dev/null 2>&1 || true
    fi
    docker rm -f -- "$id" >/dev/null 2>&1 || true
    if docker inspect "$id" >/dev/null 2>&1; then
        return 1
    fi
    return 0
}

c1008_preview_restore_traps() {
    trap - INT TERM HUP
    trap 'ec=$?; if [ "$WROTE" != 1 ] && [ "$ec" != 0 ]; then write_result false "UnhandledExit $ec" "$ec"; fi' EXIT
}

# The audit runs in this shell, not a command substitution, so these traps see
# the script's own signal. wait is interruptible; a foreground docker run is not.
# Killing the helper re-delivers TERM. A second entry would clear the id and
# exit before docker rm, so further signals are ignored until release finishes.
c1008_preview_on_signal() {
    trap '' INT TERM HUP
    if [ -n "${c1008_preview_run_pid:-}" ]; then
        kill -TERM "${c1008_preview_run_pid}" 2>/dev/null || true
        wait "${c1008_preview_run_pid}" 2>/dev/null || true
        c1008_preview_run_pid=''
    fi
    if c1008_preview_release; then c1609_phase_helpers_joined || true; fi
    c1008_preview_restore_traps
    exit 143
}

# The watchdog needs only its private stdin. Drop inherited locks and pipes
# including Bash's saved copies of redirected caller descriptors.
c1008_preview_drop_extra_fds() {
    local fd
    for fd in /proc/"$BASHPID"/fd/*; do
        fd="${fd##*/}"
        [[ "$fd" =~ ^[0-9]+$ ]] || return 1
        if (( fd > 2 )); then exec {fd}>&- || return 1; fi
    done
}

# One printable line from the helper client, for a failure that printed no
# audit check. Credential-shaped text is not copied into the receipt.
c1008_preview_helper_reason() {
    local err_file="${c1008_preview_output_file}.err" line lower
    [ -s "$err_file" ] || return 0
    line="$(tr -cd '[:print:]' < "$err_file" | head -c 160)"
    lower="$(printf '%s' "$line" | tr '[:upper:]' '[:lower:]')"
    case "$lower" in
        *credential*|*token*|*secret*|*password*|*ghp_*|*gho_*|*ghu_*|*ghs_*|*ghr_*|*github_pat_*) line='redacted' ;;
    esac
    printf '%s' "$line"
}

c1008_preview_finish() {
    local run_code="$1" release_status=0 output=""
    c1008_preview_release || release_status=$?
    c1008_preview_restore_traps
    if [ "$release_status" = 0 ]; then c1609_phase_helpers_joined || release_status=1; fi
    # Expiry or a broken watch refuses after the join, even if the client succeeded.
    [ "${c1008_preview_watch_failed:-}" != 1 ] || release_status=1
    if [ "$release_status" != 0 ]; then
        printf 'audit check=preview-helper status=2 repo=.\n'
        return 2
    fi
    if [ -f "${c1008_preview_output_file:-}" ]; then
        output="$(cat "$c1008_preview_output_file")"
    fi
    # Scan-only completion is admitted solely as input to the enclosing live
    # gate. A direct scanner caller keeps exit 6 / Unknown, even for a valid bundle.
    if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ] && [ "$run_code" = 6 ]; then
        case "$output" in
            *$'\naudit check=publication-pending status=6 repo=.\nRecycleGitAuditUnknown')
                output="${output%$'\naudit check=publication-pending status=6 repo=.\nRecycleGitAuditUnknown'}"
                run_code=0 ;;
        esac
    fi
    if [ "$run_code" != 0 ]; then
        case "$output" in
            *'audit check='*|*RecycleUnpublishedWork*|*RecycleWorktreeDirty*) ;;
            *) printf 'audit check=preview-helper status=%s repo=. detail=%s\n' "$run_code" "$(c1008_preview_helper_reason)" ;;
        esac
        printf '%s\n' "$output"
        case $'\n'"$output"$'\n' in
            *$'\nRecycleUnpublishedWork\n'*) return 3 ;;
            *$'\nRecycleWorktreeDirty\n'*) return 4 ;;
            *) return 2 ;;
        esac
    fi
    printf '%s' "$output" | sort
}

# Temp preview/apply share an offline, read-only root and production /work,/tmp
# mounts. No named mount copies image content. Scratch has its own tmpfs. Main's
# v1 preview keeps its existing namespace and transport through this adapter.
c1008_audit_readonly() {
    local work="$C1008_PROJECT"_work tmp="$C1008_PROJECT"_runner-tmp facts tmp_facts image cap resolve_status=0
    local name token label cidfile program code=0 run_status=0 attempt raw=""
    local -a mounts=() isolation=()
    c1008_preview_owned_id=''
    c1008_preview_owned_label=''
    c1008_preview_cidfile=''
    c1008_preview_run_pid=''
    c1008_preview_watch_pid=''
    c1008_preview_watch_fd=''
    c1008_preview_watch_failed=''
    c1008_preview_output_file=''
    facts="$(c1008_volume "$work")" || return 2
    tmp_facts="$(c1008_volume "$tmp")" || return 2
    if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then
        isolation=(--network none --read-only)
        if [ "$facts" = null ]; then
            [ "$tmp_facts" != null ] || { printf 'absent'; return 0; }
            # Resume can leave just runner-tmp. Never recreate the work volume.
            mounts=(--mount "type=tmpfs,destination=/work,tmpfs-mode=0555,readonly")
        else
            mounts=(--mount "type=volume,source=$work,target=/work,readonly,volume-nocopy")
        fi
        mounts+=(--mount "type=tmpfs,destination=/audit-scratch,tmpfs-mode=1777,tmpfs-size=2147483648"
            --env TMPDIR=/audit-scratch)
    else
        [ "$facts" != null ] || return 2
        mounts=(--mount "type=volume,source=$work,target=/work,readonly" --mount "type=tmpfs,destination=/tmp,tmpfs-mode=1777,tmpfs-size=2147483648")
    fi
    if [ "$tmp_facts" != null ]; then
        if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then
            mounts+=(--mount "type=volume,source=$tmp,target=/tmp,readonly,volume-nocopy" --env C1008_TMP_MOUNT=/tmp)
        else
            mounts+=(--mount "type=volume,source=$tmp,target=/runner-tmp,readonly" --env C1008_TMP_MOUNT=/runner-tmp)
        fi
    fi
    image="$(printf '%s' "$C1008_RECORD" | jq -r '.image // empty')"
    [[ "$image" =~ ^sha256:[0-9a-f]{64}$ ]] || return 2
    [ "$(docker image inspect -f '{{.Id}}' "$image" 2>/dev/null)" = "$image" ] || return 2
    cap="$(c1008_resolve_audit_cap)" || resolve_status=$?
    if [ "$resolve_status" != 0 ]; then
        printf '%s\n' "$cap"
        return 2
    fi
    mounts+=(--env "C1008_AUDIT_TIMEOUT_SECONDS=$cap")
    if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then
        mounts+=(--env C1609_CONTENT_V2=1)
    fi
    if [ -n "${C1008_SCRATCH_QUOTA_BYTES:-}" ]; then
        mounts+=(--env "C1008_SCRATCH_QUOTA_BYTES=$C1008_SCRATCH_QUOTA_BYTES")
    fi
    c1008_forward_host_proof mounts "${1:-}" || return 2
    [[ "${C1008_OPERATION:-}" =~ ^c1008[0-9a-f]{32}$ ]] || {
        printf 'audit check=preview-name status=2 repo=.\n'
        return 2
    }
    token="$(od -An -N8 -tx1 /dev/urandom | tr -d '[:space:]' | tr 'A-F' 'a-f')"
    [[ "$token" =~ ^[0-9a-f]{16}$ ]] || {
        printf 'audit check=preview-name status=2 repo=.\n'
        return 2
    }
    name="c1008-preview-${C1008_OPERATION}-${token}"
    label="${C1008_OPERATION}:${token}"
    cidfile="$CASE_DIR/preview-${token}.cid"
    c1008_preview_output_file="$CASE_DIR/preview-${token}.out"
    rm -f -- "$cidfile" "$c1008_preview_output_file"
    # An existing name belongs to something else. Refuse before creating, and do
    # not remove it.
    if docker inspect "$name" >/dev/null 2>&1; then
        printf 'audit check=preview-name status=2 repo=.\n'
        return 2
    fi
    program="$(c1008_git_program)"
    c1609_phase_helper "$name" "$label" || return 2
    c1008_preview_owned_label="$label"
    c1008_preview_cidfile="$cidfile"
    trap 'ec=$?; c1008_preview_release || true; if [ "$WROTE" != 1 ] && [ "$ec" != 0 ]; then write_result false "UnhandledExit $ec" "$ec"; fi' EXIT
    trap 'c1008_preview_on_signal' INT TERM HUP
    # Backgrounded so a signal reaches the trap during wait. timeout covers the
    # client; the watchdog docker-kills the owned id at the same budget.
    # Stderr stays beside the audit so a helper that prints no check line can
    # name the startup failure without copying it on the success path.
    (
        timeout --kill-after=10s "${cap}s" docker run --name "$name" --rm --cap-drop ALL "${isolation[@]}" \
            --security-opt no-new-privileges --user 1654:1654 --init \
            --label "io.antiphon.preview-audit=${label}" --cidfile "$cidfile" \
            --entrypoint /bin/bash \
            "${mounts[@]}" "$image" -c "$program"
    ) >"$c1008_preview_output_file" 2>"${c1008_preview_output_file}.err" &
    c1008_preview_run_pid=$!
    attempt=0
    while [ "$attempt" -lt 25 ]; do
        if [ -f "$cidfile" ]; then
            raw="$(tr -d '[:space:]' < "$cidfile" 2>/dev/null || true)"
            if [[ "$raw" =~ ^[0-9a-f]{64}$ ]]; then
                c1008_preview_owned_id="$raw"
                break
            fi
        fi
        if ! kill -0 "$c1008_preview_run_pid" 2>/dev/null; then
            break
        fi
        attempt=$((attempt + 1))
        sleep 0.2
    done
    if [[ "${c1008_preview_owned_id:-}" =~ ^[0-9a-f]{64}$ ]]; then
        # Start after the client so only this shell owns the writer. Closing
        # it disarms the watchdog even on owner exit. No timer child can escape.
        coproc C1008_WATCH {
            exec >/dev/null 2>&1
            trap 'exit 1' TERM INT HUP ALRM
            c1008_preview_drop_extra_fds || exit 1
            [[ -p /dev/stdin ]] || exit 1
            local result=0
            read -r -t "$cap" || result=$?
            case "$result" in
                1) exit 0 ;; # EOF
                142) timeout --signal=KILL 10s docker kill "$c1008_preview_owned_id" || true ;;
            esac
            # Expiry or a broken watch refuses even if the client raced to success.
            exit 1
        }
        c1008_preview_watch_pid=$! c1008_preview_watch_fd="${C1008_WATCH[1]:-}"
    fi
    wait "$c1008_preview_run_pid" || code=$?
    c1008_preview_run_pid=''
    c1008_preview_finish "$code" || run_status=$?
    return "$run_status"
}

c1008_audit_checked() {
    local audit code=0 work_state detail finding unlisted=''
    work_state="$(printf '%s' "$C1008_RECORD" | jq -r --arg name "${C1008_PROJECT}_work" '.volumes[$name].outcome')"
    # Only main's v1 recreation adapter may reuse a saved audit after removal.
    # Temp must freshly prove every remaining role even when work is absent.
    if [ "$C1008_PROJECT" != "$TEMP_PROJECT" ] && [ "${C1008_RESUME:-0}" = 1 ] && { [ "$work_state" = removed ] ||
        { [ "$work_state" = pending ] && [ "$(printf '%s' "$C1008_RECORD" | jq -r .phase)" = removing ]; }; }; then
        if [ "$(c1008_volume "${C1008_PROJECT}_work")" = null ]; then
            printf '%s' "$C1008_RECORD" | jq -e '(.audit|type)=="string"' >/dev/null \
                || c1008_refuse RecycleGitAuditUnknown
            C1008_AUDIT="$(printf '%s' "$C1008_RECORD" | jq -r .audit)"
            if [ "$work_state" = pending ]; then
                # Persist absence under the saved removing intent before later
                # stop/container phases overwrite that intent.
                C1008_RECORD="$(printf '%s' "$C1008_RECORD" | jq -c --arg name "${C1008_PROJECT}_work" '.volumes[$name].outcome="removed"')"
                c1008_save || c1008_refuse RecycleReceiptUnavailable
            fi
            return 0
        fi
    fi
    audit="$(c1008_audit)" || code=$?
    if [ "$code" != 0 ]; then
        if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then
            detail="$(c1609_audit_failure_detail <<< "$audit")"
        else
            detail="$(sed -n '/^audit check=/{p;q}' <<< "$audit")"
            [ -n "$detail" ] || detail='audit check=unclassified status= repo='
        fi
        # CARD-2436. Under the accept token, a re-audit finding equal to the one on
        # the Ready record proceeds; any other finding asks for a fresh preview.
        if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ] && c1609_accept_loss_enabled && finding="$(c1609_listed_loss "$code" "$detail")"; then
            if c1609_ready_lists_loss "$finding"; then
                C1008_RECORD="$(printf '%s' "$C1008_RECORD" | jq -c --arg finding "$finding" '.acceptedLoss=$finding')" || c1008_refuse RecycleReceiptUnavailable
                c1008_save || c1008_refuse RecycleReceiptUnavailable
                C1008_AUDIT="$audit"
                return 0
            fi
            unlisted=' reason=accepted-loss-unlisted'
        fi
        C1008_RECORD="$(printf '%s' "$C1008_RECORD" | jq -c --arg audit "$detail" '.auditFailure=$audit | .audit //= $audit')" || c1008_refuse RecycleReceiptUnavailable
        c1008_save || c1008_refuse RecycleReceiptUnavailable
        case "$code" in
            3) c1008_refuse "RecycleUnpublishedWork $detail$unlisted" ;;
            4) c1008_refuse "RecycleWorktreeDirty $detail$unlisted" ;;
            *) c1008_refuse "RecycleGitAuditUnknown $detail" ;;
        esac
    fi
    C1008_AUDIT="$audit"
}

c1008_references() {
    require_lane host
    local census="$1" owned="$2" name facts mount id source target
    for name in "${C1008_TARGETS[@]}"; do
        facts="$(c1008_volume "$name")" || c1008_refuse RecycleVolumeCensusUnknown
        [ "$facts" != null ] || continue
        mount="$(printf '%s' "$facts" | jq -r .Mountpoint)"
        target="$(sudo -n readlink -e -- "$mount" 2>/dev/null)" || c1008_refuse RecycleVolumeCensusUnknown
        [ "$target" = "$mount" ] || c1008_refuse RecycleVolumeIdentityMismatch
        while IFS= read -r id; do
            [ -n "$id" ] || continue
            printf '%s' "$owned" | jq -e --arg id "$id" 'index($id)!=null' >/dev/null && continue
            printf '%s' "$census" | jq -e --arg id "$id" --arg name "$name" \
                '.[]|select(.Id==$id)|.Mounts[]|select(.Type=="volume" and .Name==$name)' >/dev/null && c1008_refuse RecycleVolumeInUse
            while IFS= read -r source; do
                [ -n "$source" ] || continue
                source="$(sudo -n readlink -e -- "$source" 2>/dev/null)" || c1008_refuse RecycleVolumeCensusUnknown
                if [[ "$source/" == "$target/"* || "$target/" == "$source/"* ]]; then c1008_refuse RecycleVolumeInUse; fi
            done < <(printf '%s' "$census" | jq -r --arg id "$id" '.[]|select(.Id==$id)|.Mounts[]|select(.Type=="bind")|.Source')
        done < <(printf '%s' "$census" | jq -r '.[].Id')
    done
}

c1008_disk() {
    require_lane host
    local data raw row free
    data="$(docker info -f '{{.DockerRootDir}}' 2>/dev/null)" || return 2
    [ -n "$data" ] || return 2
    raw="$(sudo -n df -Pk "$data" 2>/dev/null)" || return 2
    row="$(printf '%s\n' "$raw" | awk 'NR==2 {print $1 " " $4 " " $6}')"
    free="$(printf '%s' "$row" | awk '{print $2}')"
    [[ "$free" =~ ^[0-9]+$ ]] && [ "${#free}" -le 14 ] || return 2
    jq -cn --arg raw "$raw" --arg dataRoot "$data" --arg filesystem "$(printf '%s' "$row" | awk '{print $1}')" \
        --argjson bytes "$((free * 1024))" '{raw:$raw,dataRoot:$dataRoot,filesystem:$filesystem,bytes:$bytes}'
}

# Persist generations created by this operation before any later verification can
# fail. A resume may continue creation/verification, but cannot return to removal.
c1008_record_recreated() {
    [ "${C1008_ACTIVE:-0}" = 1 ] && [ "$C1008_PROJECT" = "$HOST_PROJECT" ] || return 0
    local name facts volumes='{}' census owned
    for name in "${C1008_TARGETS[@]}"; do
        facts="$(c1008_volume "$name")" || c1008_refuse RecycleVolumeCensusUnknown
        volumes="$(printf '%s' "$volumes" | jq -c --arg name "$name" --argjson facts "$facts" '.[$name]=$facts')"
    done
    census="$(c1008_container_census)" || c1008_refuse RecycleVolumeCensusUnknown
    owned="$(printf '%s' "$census" | jq -c --arg project "$C1008_PROJECT" '[.[]|select(.Config.Labels["com.docker.compose.project"]==$project and .Config.Labels["com.docker.compose.service"]!="build-slots")]')"
    printf '%s' "$owned" | jq -e 'all(.[]; .Config.Labels["com.docker.compose.service"]=="session-runner" or .Config.Labels["com.docker.compose.service"]=="state-init")' >/dev/null \
        || c1008_refuse RecycleResumeMismatch
    c1008_references "$census" "$(printf '%s' "$owned" | jq '[.[].Id]')"
    local model
    model="$(c1008_compose_model)" || c1008_refuse RecycleComposeMismatch
    c1008_owned_mounts "$owned" "$model" "$(printf '%s' "$volumes" | jq -c --argjson preserved "$(printf '%s' "$C1008_RECORD" | jq -c .preserved)" '. + $preserved')"
    owned="$C1008_OWNED"
    C1008_RECORD="$(printf '%s' "$C1008_RECORD" | jq -c --argjson volumes "$volumes" --argjson owned "$owned" '.recreated={volumes:$volumes,owned:$owned}|.phase="recreating"|.outcome="verificationPending"')"
    c1008_save || c1008_refuse RecycleReceiptUnavailable
}

# Reconcile only previously persisted exact intents. Absence after an unknown
# Docker observation grants nothing; the complete fresh census must succeed.
c1008_reconcile_owned() {
    local census id current reconcile_model="$1" reconcile_volumes
    printf '%s' "$C1008_RECORD" | jq -e 'all(.owned[]?; .Topology.version==1)' >/dev/null || c1008_refuse RecycleResumeMismatch
    reconcile_volumes="$(printf '%s' "$C1008_RECORD" | jq -c '.volumes + .preserved')" || c1008_refuse RecycleResumeMismatch
    census="$(c1008_container_census)" || c1008_refuse RecycleVolumeCensusUnknown
    while IFS= read -r id; do
        [ -n "$id" ] || continue
        current="$(printf '%s' "$census" | jq -c --arg id "$id" '[.[]|select(.Id==$id)]')"
        if [ "$(printf '%s' "$current" | jq length)" = 0 ]; then
            printf '%s' "$C1008_RECORD" | jq -e --arg id "$id" 'any(.removeIntents[]?; .==$id) and any(.stopReceipts[]?; .==$id)' >/dev/null || continue
            C1008_RECORD="$(printf '%s' "$C1008_RECORD" | jq -c --arg id "$id" '.removeReceipts=((.removeReceipts+[$id])|unique)')"
        else
            current="$(c1008_refuse() { exit 2; }; c1008_owned_mounts "$current" "$reconcile_model" "$reconcile_volumes"; printf '%s' "$C1008_OWNED")" || c1008_refuse RecycleResumeMismatch
            c1008_spill_record || c1008_refuse RecycleReceiptUnavailable
            printf '%s' "$current" | jq -e --slurpfile saved "$CASE_DIR/saved-record.json" '.[0] as $c |
                any($saved[0].owned[]; .Id==$c.Id and .Image==$c.Image and .Topology==$c.Topology)' >/dev/null || c1008_refuse RecycleResumeMismatch
            c1008_spill_record || c1008_refuse RecycleReceiptUnavailable
            if printf '%s' "$current" | jq -e --slurpfile saved "$CASE_DIR/saved-record.json" '.[0] as $c |
            $c.State.Running==false and $c.State.Status=="exited" and
            any($saved[0].owned[]; .Id==$c.Id and .Image==$c.Image and .Topology==$c.Topology) and
            any($saved[0].stopIntents[]?; .==$c.Id)' >/dev/null; then
                C1008_RECORD="$(printf '%s' "$C1008_RECORD" | jq -c --arg id "$id" '.stopReceipts=((.stopReceipts+[$id])|unique)|.phase="stopped"')"
            fi
        fi
    done < <(printf '%s' "$C1008_RECORD" | jq -r '.owned[]?.Id')
    if printf '%s' "$C1008_RECORD" | jq -e '(.owned|length)>0 and (. as $r | all(.owned[]; .Id as $id | any($r.removeReceipts[]?; .==$id)))' >/dev/null; then
        case "$(printf '%s' "$C1008_RECORD" | jq -r .phase)" in preflight|stopped)
            C1008_RECORD="$(printf '%s' "$C1008_RECORD" | jq -c '.phase="containersRemoved"|.ownedRemoved=true')" ;; esac
    fi
    c1008_save || c1008_refuse RecycleReceiptUnavailable
}

# Session-runner volume and bind rows only. Secrets and tmpfs are not generation mounts.
c1008_session_mount_count() {
    printf '%s' "$1" | jq -er '[.c994Topology.services["session-runner"][]? | select(.kind=="volume" or .kind=="bind")] | length'
}

c1008_stack_revision() {
    local envfile="$SERVER2_ENV"
    if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then envfile="$SERVER2_TEMP_ENV"; fi
    if [ -L "$envfile" ] || [ ! -f "$envfile" ]; then printf ''; return 0; fi
    sed -n 's/^SOURCE_REVISION=//p' "$envfile" | head -n 1 | tr -d '[:space:]'
}

# Keep a refusing helper in this shell: JSON goes to the file, DIAGNOSIS stays on stdout.
c1008_capture_json() {
    local out="$1"
    shift
    exec 3>&1
    C1008_DIAG_FD=3
    "$@" >"$out"
    C1008_DIAG_FD=1
}

# CARD-1105 D-5. Resolve the running generation before preview, removal, or resume reconciliation.
c1008_bind_generation() {
    local model="$1" gen_owned saved_sha saved_digest stack digest_now mounts target_mounts label runners
    gen_owned="$(printf '%s' "$C1008_CENSUS" | jq -c --arg project "$C1008_PROJECT" \
        '[.[]|select(.Config.Labels["com.docker.compose.project"]==$project and .Config.Labels["com.docker.compose.service"]!="build-slots")]')" \
        || c1008_refuse RecycleGenerationUnknown
    if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then
        # Container cleanup is a separate exact-ID phase. A volume capability
        # cannot authorize a still-present container or reconstruct its build.
        [ "$(printf '%s' "$gen_owned" | jq length)" = 0 ] || c1008_refuse RecycleContainerStateUnknown
        C1008_PREVIOUS_SHA=''; C1008_PREVIOUS_MODEL="$model"
        C1008_RECORD="$(printf '%s' "$C1008_RECORD" | jq -c '.previousSha=null|.previousComposeDigest=null|.generation={statusBuildVersion:null,imageTag:null,imageId:null}')" \
            || c1008_refuse RecycleReceiptUnavailable
        if [ "${C1008_RESUME:-0}" = 1 ]; then c1008_lock; c1008_reconcile_owned "$model"; fi
        return 0
    fi
    if [ "${C1008_RESUME:-0}" = 1 ]; then
        printf '%s' "$C1008_RECORD" | jq -e 'has("previousSha") and has("previousComposeDigest") and has("generation") and
            ((.previousSha==null and .previousComposeDigest==null) or
             ((.previousSha|type)=="string" and (.previousSha|test("^[0-9a-f]{40}$")) and
              (.previousComposeDigest|type)=="string" and (.previousComposeDigest|test("^[0-9a-f]{64}$")))) and
            (.generation|type)=="object"' >/dev/null || c1008_refuse RecycleResumeMismatch
        saved_sha="$(printf '%s' "$C1008_RECORD" | jq -r 'if .previousSha==null then "" else .previousSha end')"
        saved_digest="$(printf '%s' "$C1008_RECORD" | jq -r 'if .previousComposeDigest==null then "" else .previousComposeDigest end')"
        if printf '%s' "$C1008_RECORD" | jq -e '.ownedRemoved==true' >/dev/null; then
            if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then
                # Retirement does not recreate a generation. Once cleanup is
                # journaled, fresh absence and v2 incarnations govern resume.
                [ "$(printf '%s' "$gen_owned" | jq length)" = 0 ] || c1008_refuse RecycleResumeMismatch
            else
                stack="$(c1008_stack_revision)"
                [ "$stack" = "$saved_sha" ] || [ "$stack" = "$SHA" ] || c1008_refuse RecycleResumeMismatch
            fi
            C1008_PREVIOUS_SHA="$saved_sha"
        else
            # A crashed removal can resume after the session-runner is already gone.
            # Leftovers are pinned by c1008_reconcile_owned, not by generation.imageId.
            runners="$(printf '%s' "$gen_owned" | jq -er '[.[] | select(.Config.Labels["com.docker.compose.service"]=="session-runner")] | length')" \
                || c1008_refuse RecycleGenerationUnknown
            if [ "$runners" = 0 ]; then
                if [ -n "$saved_sha" ]; then
                    stack="$(c1008_stack_revision)"
                    [ "$stack" = "$saved_sha" ] || c1008_refuse RecycleResumeMismatch
                fi
                C1008_PREVIOUS_SHA="$saved_sha"
            else
                c1008_capture_json "$CASE_DIR/generation.json" c1008_previous_generation "$C1008_PROJECT" "$gen_owned"
                [ "${C1008_PREVIOUS_SHA:-}" = "$saved_sha" ] || c1008_refuse RecycleResumeMismatch
            fi
        fi
    else
        c1008_capture_json "$CASE_DIR/generation.json" c1008_previous_generation "$C1008_PROJECT" "$gen_owned"
    fi
    if [ -n "${C1008_PREVIOUS_SHA:-}" ]; then
        c1008_capture_json "$CASE_DIR/previous-model.json" c1008_previous_model "$C1008_PREVIOUS_SHA"
        C1008_PREVIOUS_MODEL="$(cat "$CASE_DIR/previous-model.json")"
        digest_now="$(printf '%s' "$C1008_PREVIOUS_MODEL" | sha256sum | cut -d' ' -f1)"
        [[ "$digest_now" =~ ^[0-9a-f]{64}$ ]] || c1008_refuse RecycleGenerationUnknown
        if [ "${C1008_RESUME:-0}" = 1 ]; then
            [ "$digest_now" = "$saved_digest" ] || c1008_refuse RecycleResumeMismatch
        else
            C1008_RECORD="$(printf '%s' "$C1008_RECORD" | jq -c --arg sha "$C1008_PREVIOUS_SHA" --arg digest "$digest_now" \
                --slurpfile gen "$CASE_DIR/generation.json" \
                '.previousSha=$sha|.previousComposeDigest=$digest|.generation=$gen[0]')" || c1008_refuse RecycleGenerationUnknown
        fi
        mounts="$(c1008_session_mount_count "$C1008_PREVIOUS_MODEL")" || c1008_refuse RecycleGenerationUnknown
        label="$C1008_PREVIOUS_SHA"
    else
        C1008_PREVIOUS_MODEL="$model"
        if [ "${C1008_RESUME:-0}" != 1 ]; then
            C1008_RECORD="$(printf '%s' "$C1008_RECORD" | jq -c --slurpfile gen "$CASE_DIR/generation.json" \
                '.previousSha=null|.previousComposeDigest=null|.generation=$gen[0]')" || c1008_refuse RecycleGenerationUnknown
        fi
        mounts=0
        label=none
    fi
    [[ "$mounts" =~ ^[0-9]+$ ]] || c1008_refuse RecycleGenerationUnknown
    target_mounts="$(c1008_session_mount_count "$model")" || c1008_refuse RecycleGenerationUnknown
    [[ "$target_mounts" =~ ^[0-9]+$ ]] || c1008_refuse RecycleGenerationUnknown
    printf 'C1008_GENERATION project=%s previous=%s target=%s previousMounts=%s targetMounts=%s\n' \
        "$C1008_PROJECT" "$label" "$SHA" "$mounts" "$target_mounts"
    if [ "${C1008_RESUME:-0}" = 1 ]; then
        c1008_lock
        c1008_reconcile_owned "$C1008_PREVIOUS_MODEL"
    fi
}

c1609_load_volume_metadata() {
    local meta_file="${C1609_VOLUME_METADATA_FILE:-}"
    [ "${c1609_metadata_loaded:-}" = 1 ] && return 0
    c1609_metadata_loaded=1
    if [ ! -f "$meta_file" ] || [ -L "$meta_file" ]; then
        meta_file="$(dirname "$0")/c1008-volume-metadata.sh"
    fi
    if [ -f "$meta_file" ] && [ ! -L "$meta_file" ]; then
        # shellcheck disable=SC1090
        . "$meta_file"
    fi
}

c1609_load_retirement() {
    local file="${C1609_RETIREMENT_FILE:-}"
    [ "${c1609_retirement_loaded:-}" = 1 ] && return 0
    c1609_retirement_loaded=1
    if [ ! -f "$file" ] || [ -L "$file" ]; then
        file="$(dirname "$0")/c1008-retirement.sh"
    fi
    if [ -f "$file" ] && [ ! -L "$file" ]; then
        # shellcheck disable=SC1090
        . "$file"
    fi
}

# CARD-1609. Volume deletion stays off until this shell holds enabled-<operation id>.
# A fresh retirement mints a new id, so a leftover export cannot authorize it.
# Resume repeats the same id and needs the same token. write_result exits before
# any volume rm and does not call c1008_refuse (that would rewrite the journal).
c1609_apply_gate() {
    if [[ ! "${C1008_OPERATION:-}" =~ ^c1008[0-9a-f]{32}$ ]] || \
        [ "${ANTIPHON_VOLUME_RETIREMENT_APPLY:-}" != "enabled-${C1008_OPERATION}" ]; then
        write_result false 'apply-gate-off' 2
    fi
}

# Host state, the three caches, and Postgres are never retirement targets.
# Temp's own runner-state stays eligible. Refusal is before the lock and any delete.
c1609_refuse_protected_targets() {
    local name
    for name in "${C1008_TARGETS[@]}"; do
        case "$name" in
            "${HOST_PROJECT}_runner-state"|antiphon-runner-cache-nuget-packages|antiphon-runner-cache-nuget-scratch|antiphon-runner-cache-npm-content|antiphon_pgdata|antiphon-server2-postgres_pgdata|pgdata)
                write_result false RecycleProtectedVolume 2
                ;;
        esac
    done
}

c1609_preview_would_delete() {
    local name facts listed=''
    for name in "${C1008_TARGETS[@]}"; do
        facts="$(c1008_volume "$name")" || return 2
        if [ "$facts" != null ]; then listed="${listed:+$listed }$name"; fi
    done
    printf 'would delete: %s\n' "$listed"
}

c1008_recycle() {
    local c1609_tmp_removed=0
    C1008_PROJECT="$1"; C1008_RUNNER=server2
    if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then C1008_RUNNER=server2-temp; fi
    require_lane host
    c1609_load_retirement
    C1609_CENSUS_V2=0; C1609_APPLY_ACTIVE=0; C1609_RESUME_VALIDATED=0
    unset C1609_APPLY_INVENTORY_FILE
    unset C1609_ADMITTED_PID C1609_ADMITTED_DIGEST C1609_ADMITTED_AT C1609_ADMITTED_MONOTONIC C1609_ADMITTED_MANUAL
    unset C1609_PREVIEW_ADMITTED_PID C1609_PREVIEW_ADMITTED_AT C1609_PREVIEW_ADMITTED_MONOTONIC C1609_PREVIEW_ADMITTED_MANUAL
    unset C1609_BOUND_PROOF_DIGEST C1609_BOUND_OBJECT_DIGEST C1609_EXCHANGE_DIRECTORY C1609_REQUEST_DIGEST
    unset C1609_ACCEPTED_LOSS
    if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then C1609_CENSUS_V2=1; fi
    # Inventory is a docker --env only. A shell export must not reach the helper.
    if [ -n "${C1008_AUDIT_MODE:-}" ]; then write_result false RecycleContextInvalid 2; fi
    [[ "${C1008_OPERATION:-}" =~ ^c1008[0-9a-f]{32}$ ]] && \
    [[ "${C1008_PROJECT_ID:-}" =~ ^[0-9a-f-]{36}$ ]] && [ "${C1008_CONTEXT:-}" = default ] \
        || write_result false RecycleContextInvalid 2
    case "${C1008_DRY_RUN:-0}:${C1008_RESUME:-0}" in 0:0|0:1|1:0) ;; *) write_result false RecycleContextInvalid 2 ;; esac
    command -v jq >/dev/null || write_result false RecycleToolsMissing 2
    if [ "${C1008_DRY_RUN:-0}" != 1 ]; then
        c1609_apply_gate
    fi
    C1008_TARGETS=("${C1008_PROJECT}_work" "${C1008_PROJECT}_runner-tmp" "${C1008_PROJECT}_dind-data")
    if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then
        C1008_TARGETS=("${C1008_PROJECT}_runner-state" "${C1008_PROJECT}_dind-data" "${C1008_PROJECT}_runner-tmp" "${C1008_PROJECT}_work")
        C1609_APPLY_INVENTORY_FILE="$CASE_DIR/apply-audit.out"
    fi
    c1609_refuse_protected_targets
    if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then
        # Preview holds the same rollout/cache locks as apply. Helper children
        # explicitly drop these descriptors before entering their namespace.
        c1008_lock
        c1609_phase_begin || c1008_refuse RecycleReceiptUnavailable
    fi
    local model digest owned image id service facts name audit after code=0 current journal_root mount originals='{}' preserved='{}' previous_sha="" detail pending=true
    # CARD-1105. The saved digest used the tag in stack.env at save time. Resume runs after
    # case_deploy_parent has rewritten SOURCE_SHA12, so pin that compare to previousSha.
    # A missing or short previousSha leaves the pin unset and keeps the current-tag refusal.
    unset C1008_RESUME_DIGEST_SHA12
    if [ "${C1008_RESUME:-0}" = 1 ] && [ -f "$SERVER2_ROOT/recycle/$C1008_OPERATION.json" ] && [ ! -L "$SERVER2_ROOT/recycle/$C1008_OPERATION.json" ]; then
        previous_sha="$(jq -r 'if (.previousSha|type)=="string" then .previousSha else "" end' "$SERVER2_ROOT/recycle/$C1008_OPERATION.json" 2>/dev/null || printf '')"
        if [[ "$previous_sha" =~ ^[0-9a-f]{40}$ ]]; then
            C1008_RESUME_DIGEST_SHA12="${previous_sha:0:12}"
        fi
    fi
    model="$(c1008_compose_model)" || write_result false RecycleComposeMismatch 2
    # CARD-1116. The target file is already materialized. Refuse before the lock or any removal.
    if [ "$C1008_PROJECT" = "$HOST_PROJECT" ] && [ "${C1008_DRY_RUN:-0}" = 0 ]; then
        if ! cmp -s -- "$CASE_DIR/compose/${SHA:0:12}/docker-compose.server2-runner.yml" "$SERVER2_COMPOSE"; then
            c1008_refuse RecycleComposeMismatch
        fi
    fi
    digest="$(printf '%s' "$model" | sha256sum | cut -d' ' -f1)"
    C1008_JOURNAL="$SERVER2_ROOT/recycle/$C1008_OPERATION.json"
    C1008_RECORD="$(jq -cn --arg sha "$SHA" --arg op "$C1008_OPERATION" --arg project "$C1008_PROJECT" --arg digest "$digest" \
        '{schema:1,sourceSha:$sha,operationId:$op,project:$project,context:"default",dryRun:false,composeDigest:$digest,phase:"preflight",outcome:"refused",volumes:{},ownedRemoved:false}')"
    if [ "${C1008_RESUME:-0}" = 1 ]; then
        [ -f "$C1008_JOURNAL" ] && [ ! -L "$C1008_JOURNAL" ] || c1008_refuse RecycleResumeMismatch
        current="$(cat "$C1008_JOURNAL")"
        printf '%s' "$current" | jq -e --arg sha "$SHA" --arg op "$C1008_OPERATION" --arg project "$C1008_PROJECT" --arg digest "$digest" \
            '.schema==1 and (.sourceSha==$sha or .project=="antiphon-runner-temp") and .operationId==$op and .project==$project and .context=="default" and .dryRun==false and .composeDigest==$digest' >/dev/null \
            || c1008_refuse RecycleResumeMismatch
        C1008_RECORD="$current"
        printf '%s' "$current" | jq -e 'all(.owned[]?; .Topology.version==1)' >/dev/null || c1008_refuse RecycleResumeMismatch
    elif [ -e "$C1008_JOURNAL" ]; then c1008_refuse RecycleResumeMismatch; fi
    c1008_status_proof
    if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then
        declare -F c1609_resolve_current_audit >/dev/null || c1008_refuse 'RecycleGitAuditUnknown reason=current-tooling-missing'
        C994_IMAGE="$(c1609_resolve_current_audit)" || c1008_refuse 'RecycleGitAuditUnknown reason=current-tooling-unavailable'
        C1008_RECORD="$(printf '%s' "$C1008_RECORD" | jq -c --arg image "$C994_IMAGE" '.image=$image')" || c1008_refuse RecycleReceiptUnavailable
        printf 'C1609_TOOLING protocol=2 policy=1 image=%s\n' "$C994_IMAGE"
    elif [ -n "${C1008_CLEANUP_OPERATION:-}" ]; then c1008_refuse RecycleContextInvalid; fi
    c1008_bind_generation "$model"
    unset C1008_RESUME_DIGEST_SHA12
    if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ] && [ "${C1008_RESUME:-0}" = 1 ]; then
        c1609_prepare_resume || c1008_refuse RecycleResumeMismatch
        C1609_RESUME_VALIDATED=1
        C1609_APPLY_ACTIVE=1
    fi
    if [ "${C1008_DRY_RUN:-0}" = 1 ]; then
        if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then
            c1609_admit_manual_preview || c1008_refuse RecycleReceiptUnavailable
            c1609_prepare_exchange || c1008_refuse RecycleGitAuditUnknown
        fi
        if [ -n "${C994_IMAGE:-}" ]; then
            C1008_RECORD="$(printf '%s' "$C1008_RECORD" | jq -c --arg image "$C994_IMAGE" '.image=$image')" || c1008_refuse RecycleGitAuditUnknown
            code=0
            rm -f -- "$CASE_DIR/preview-audit.out"
            # Current shell: the helper traps have to see this script's signals.
            c1008_audit_readonly >"$CASE_DIR/preview-audit.out" || code=$?
            audit="$(cat "$CASE_DIR/preview-audit.out" 2>/dev/null || true)"
            meta=0
            if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then
                c1609_load_volume_metadata
                if declare -F c1609_role_metadata >/dev/null 2>&1; then
                    c1609_role_metadata >"$CASE_DIR/c1609-meta.out" || meta=$?
                    if [ -s "$CASE_DIR/c1609-meta.out" ]; then
                        cat "$CASE_DIR/c1609-meta.out"
                        cat "$CASE_DIR/c1609-meta.out" >> "$CASE_DIR/preview-audit.out"
                    fi
                fi
            fi
            # CARD-2436. Exit 3 or 4 reaches Ready only under the operator accept
            # token for this operation, and the finding is written on the Ready record.
            if [ "$code" != 0 ] && [ "$C1008_PROJECT" = "$TEMP_PROJECT" ] && c1609_accept_loss_enabled; then
                if C1609_ACCEPTED_LOSS="$(c1609_listed_loss "$code" "$(c1609_audit_failure_detail <<< "$audit")")"; then
                    printf 'C1609_ACCEPTED_LOSS finding=%s\n' "$C1609_ACCEPTED_LOSS"
                    code=0
                else
                    unset C1609_ACCEPTED_LOSS
                fi
            fi
            if [ "$code" != 0 ]; then
                if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then
                    detail="$(c1609_audit_failure_detail <<< "$audit")"
                    c1609_write_refused_preview "$detail" || true
                else
                    detail="$(sed -n '/^audit check=/{p;q}' <<< "$audit")"
                    [ -n "$detail" ] || detail='audit check=unclassified status= repo=.'
                fi
                case "$code" in
                    3) c1008_refuse "RecycleUnpublishedWork $detail" ;;
                    4) c1008_refuse "RecycleWorktreeDirty $detail" ;;
                    *) c1008_refuse "RecycleGitAuditUnknown $detail" ;;
                esac
            fi
            if [ "$meta" != 0 ]; then
                c1008_refuse "RecycleGitAuditUnknown reason=${c1609_meta_reason:-metadata}"
            fi
            pending=false
            C1609_CONTENT_READY=1
        fi
        for name in "${C1008_TARGETS[@]}"; do printf 'C1008_PREVIEW remove=%s\n' "$name"; done
        c1609_preview_would_delete || c1008_refuse RecycleVolumeCensusUnknown
        printf 'C1008_PREVIEW preserve=%s_runner-state,antiphon-runner-cache-nuget-packages,antiphon-runner-cache-nuget-scratch,antiphon-runner-cache-npm-content auditPending=%s\n' "$HOST_PROJECT" "$pending"
        if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ] && [ "${C1609_CONTENT_READY:-}" = 1 ]; then
            c1008_status_proof; c1008_references "$C1008_CENSUS" '[]'
            c1609_publication_gate ready || c1008_refuse "${C1609_WINDOW_REFUSAL:-RecycleGitAuditUnknown reason=proof-stale}"
            c1609_write_ready_receipt || c1008_refuse RecycleReceiptUnavailable
            c1609_effect_publication_fresh ready-published || c1008_refuse "${C1609_WINDOW_REFUSAL:-RecycleGitAuditUnknown reason=proof-stale}"
            printf 'C1609_RETIREMENT state=Ready operation=%s\n' "$C1008_OPERATION"
            if [ -n "${C1008_HOST_PROOF:-}" ]; then
                printf 'audit check=origin-present status=0\n'
            fi
        fi
        write_result true '' 0
    fi
    c1008_lock
    c1008_status_proof
    journal_root="$(sudo -n readlink -e -- "$SERVER2_ROOT" 2>/dev/null)" || c1008_refuse RecycleReceiptUnavailable
    [ "$journal_root" = "$SERVER2_ROOT" ] && [ ! -L "$SERVER2_ROOT/recycle" ] || c1008_refuse RecycleReceiptUnavailable
    for name in "${C1008_TARGETS[@]}"; do
        facts="$(c1008_volume "$name")" || c1008_refuse RecycleVolumeCensusUnknown
        [ "$facts" != null ] || continue
        mount="$(printf '%s' "$facts" | jq -r .Mountpoint)"
        [[ "$journal_root/" != "$mount/"* ]] || c1008_refuse RecycleReceiptUnavailable
    done
    if [ "${C1008_RESUME:-0}" = 1 ] && printf '%s' "$C1008_RECORD" | jq -e '.phase=="recreating" or .phase=="verified"' >/dev/null; then
        [ "$C1008_PROJECT" = "$HOST_PROJECT" ] || c1008_refuse RecycleResumeMismatch
        printf '%s' "$C1008_RECORD" | jq -e '.ownedRemoved==true and all(.volumes[]; .outcome=="removed" or .outcome=="alreadyAbsent") and (.recreated.volumes|type)=="object" and (.recreated.owned|type)=="array"' >/dev/null \
            || c1008_refuse RecycleResumeMismatch
        for name in "${C1008_TARGETS[@]}" "${HOST_PROJECT}_runner-state" "$C849_PACKAGES" "$C849_SCRATCH" "$C849_NPM"; do
            facts="$(c1008_volume "$name")" || c1008_refuse RecycleVolumeCensusUnknown
            [ "$(printf '%s' "$facts" | jq -Sc .)" = "$(printf '%s' "$C1008_RECORD" | jq -Sc --arg name "$name" 'if .recreated.volumes|has($name) then .recreated.volumes[$name] else .preserved[$name] end')" ] \
                || c1008_refuse RecycleResumeMismatch
        done
        owned="$(printf '%s' "$C1008_CENSUS" | jq -Sc --arg project "$C1008_PROJECT" '[.[]|select(.Config.Labels["com.docker.compose.project"]==$project and .Config.Labels["com.docker.compose.service"]!="build-slots")|{Id,Image,Mounts:(.Mounts|sort_by(.Destination)),HostConfig}]|sort_by(.Id)')"
        [ "$owned" = "$(printf '%s' "$C1008_RECORD" | jq -Sc '[.recreated.owned[]|{Id,Image,Mounts:(.Mounts|sort_by(.Destination)),HostConfig}]|sort_by(.Id)')" ] || c1008_refuse RecycleResumeMismatch
        c1008_references "$C1008_CENSUS" "$(printf '%s' "$owned" | jq '[.[].Id]')"
        C1008_ACTIVE=1
        return 0
    fi
    for name in "${C1008_TARGETS[@]}"; do
        facts="$(c1008_volume "$name")" || c1008_refuse RecycleVolumeCensusUnknown
        if [ "${C1008_RESUME:-0}" = 1 ]; then
            current="$(printf '%s' "$C1008_RECORD" | jq -c --arg name "$name" '.volumes[$name]')"
            [ "$current" != null ] || c1008_refuse RecycleResumeMismatch
            if [ "$facts" != null ]; then
                [ "$(printf '%s' "$current" | jq -Sc .original)" = "$(printf '%s' "$facts" | jq -Sc .)" ] || c1008_refuse RecycleResumeMismatch
                [ "$(printf '%s' "$current" | jq -r .outcome)" = pending ] || c1008_refuse RecycleResumeMismatch
            fi
        else
            originals="$(printf '%s' "$originals" | jq -c --arg name "$name" --argjson facts "$facts" '.[$name]={original:$facts,outcome:"pending"}')"
        fi
    done
    for name in "${C1008_TARGETS[@]}"; do
        facts="$(c1008_volume "$name")" || c1008_refuse RecycleVolumeCensusUnknown
        c1008_private_identity "$facts" "$name" "$C1008_PROJECT" "${name#"${C1008_PROJECT}_"}" || c1008_refuse RecycleVolumeIdentityMismatch
    done
    preserved="$(c1008_cache_preservation)" || c1008_refuse RecycleVolumeIdentityMismatch
    name="${HOST_PROJECT}_runner-state"
    facts="$(c1008_volume "$name")" || c1008_refuse RecycleVolumeIdentityMismatch
    [ "$facts" != null ] || c1008_refuse RecycleVolumeIdentityMismatch
    c1008_private_identity "$facts" "$name" "$HOST_PROJECT" runner-state || c1008_refuse RecycleVolumeIdentityMismatch
    preserved="$(printf '%s' "$preserved" | jq -c --arg name "$name" --argjson facts "$facts" '.[$name]=$facts')"
    owned="$(printf '%s' "$C1008_CENSUS" | jq -c --arg project "$C1008_PROJECT" \
        '[.[]|select(.Config.Labels["com.docker.compose.project"]==$project and .Config.Labels["com.docker.compose.service"]!="build-slots")]')"
    printf '%s' "$owned" | jq -e 'all(.[]; .Config.Labels["com.docker.compose.service"]=="session-runner" or
        (.Config.Labels["com.docker.compose.service"]=="state-init" and .State.Running==false and .State.Status=="exited")) and
        ([.[]|select(.Config.Labels["com.docker.compose.service"]=="session-runner")]|length)<=1' >/dev/null || c1008_refuse RecycleContainerStateUnknown
    current="$originals"
    if [ "${C1008_RESUME:-0}" = 1 ]; then current="$(printf '%s' "$C1008_RECORD" | jq -c .volumes)"; fi
    c1008_owned_mounts "$owned" "$C1008_PREVIOUS_MODEL" "$(printf '%s' "$current" | jq -c --argjson preserved "$preserved" '. + $preserved')"
    owned="$C1008_OWNED"
    if [ "${C1008_RESUME:-0}" = 0 ]; then
        image="$(printf '%s' "$owned" | jq -r '[.[]|select(.Config.Labels["com.docker.compose.service"]=="session-runner")][0].Image // empty')"
        if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ] && [ -n "${C994_IMAGE:-}" ]; then image="$C994_IMAGE"; fi
        C1008_RECORD="$(printf '%s' "$C1008_RECORD" | jq -c --argjson volumes "$originals" --argjson preserved "$preserved" \
            --argjson owned "$owned" --argjson live "$C1008_STATUS" --argjson tasks "$C1008_TASKS" --arg image "$image" \
            --arg retiredAt "${C1008_RETIRED_AT:-}" '.volumes=$volumes|.preserved=$preserved|.owned=$owned|.liveZero=$live|.tasks=$tasks|.image=$image|.retiredAt=$retiredAt|.stopReceipts=[]|.removeReceipts=[]')"
        if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ] && [ -n "${C1008_CLEANUP_OPERATION:-}" ]; then
            C1008_RECORD="$(printf '%s' "$C1008_RECORD" | jq -c --arg op "$C1008_CLEANUP_OPERATION" '.cleanupOperationId=$op')"
        fi
    else
        [ "$(printf '%s' "$preserved" | jq -Sc .)" = "$(printf '%s' "$C1008_RECORD" | jq -Sc .preserved)" ] || c1008_refuse RecycleResumeMismatch
        printf '%s' "$C1008_RECORD" | jq -e --argjson owned "$owned" \
            '. as $saved | all($owned[]; .Id as $id | .Image as $image | .Topology as $topology |
                any($saved.owned[]; .Id==$id and .Image==$image and .Topology.version==1 and .Topology==$topology))' >/dev/null 2>&1 \
            || c1008_refuse RecycleResumeMismatch
    fi
    c1008_references "$C1008_CENSUS" "$(printf '%s' "$owned" | jq '[.[].Id]')"
    mkdir -p "$SERVER2_ROOT/recycle" || c1008_refuse RecycleReceiptUnavailable
    c1008_save || c1008_refuse RecycleReceiptUnavailable
    C1008_ACTIVE=1
    if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ] && [ "${C1008_RESUME:-0}" != 1 ]; then
        # A missing capability refuses before starting an expensive helper. Keep
        # the names-only state refusal diagnostic, including absent-work cases.
        c1609_scan=0
        c1609_state_credential_scan || c1609_scan=$?
        if [ "$c1609_scan" = 1 ]; then c1008_refuse 'RecycleGitAuditUnknown reason=state-credential'; fi
        if [ "$c1609_scan" != 0 ]; then
            if [ -n "${c1609_scan_reason:-}" ]; then c1008_refuse "RecycleGitAuditUnknown reason=${c1609_scan_reason}"; fi
            c1008_refuse RecycleGitAuditUnknown
        fi
        [ -f "$(c1609_retirement_root)/receipt.json" ] || c1008_refuse 'RecycleGitAuditUnknown reason=preview-required'
        c1609_require_ready_preview admit || c1008_refuse 'RecycleGitAuditUnknown reason=preview-required'
    fi
    if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then c1609_prepare_exchange || c1008_refuse RecycleGitAuditUnknown; fi
    c1008_audit_checked; audit="$C1008_AUDIT"
    if [ "${C1008_RESUME:-0}" = 1 ]; then
        if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then
            # Removed metadata-only roles change their present/absent rows. All
            # remaining roles were freshly scanned; retained Git inventory must
            # still equal the immutable preview. Main keeps its v1 comparison.
            if [ "$(c1008_volume "${C1008_PROJECT}_work")" != null ]; then
                [ "$(c1609_inventory_digest "$CASE_DIR/apply-audit.out")" = \
                    "$(jq -r .inventoryDigest "$(c1609_retirement_root)/receipt.json")" ] || c1008_refuse RecycleResumeMismatch
            fi
        else
            [ "$audit" = "$(printf '%s' "$C1008_RECORD" | jq -r .audit)" ] || c1008_refuse RecycleResumeMismatch
        fi
    fi
    # CARD-1105-AUDIT-STORE-BEGIN
    if [ "${C1008_RESUME:-0}" = 0 ]; then
        c1008_write_private "$CASE_DIR/audit.txt" "$audit" || c1008_refuse RecycleReceiptUnavailable
        C1008_RECORD="$(printf '%s' "$C1008_RECORD" | jq -c --rawfile audit "$CASE_DIR/audit.txt" '.audit=$audit')" \
            || c1008_refuse RecycleReceiptUnavailable
        c1008_save || c1008_refuse RecycleReceiptUnavailable
    fi
    # CARD-1105-AUDIT-STORE-END
    while IFS= read -r id; do
        [ -n "$id" ] || continue
        current="$(docker inspect "$id" 2>/dev/null)" || c1008_refuse RecycleVolumeCensusUnknown
        service="$(printf '%s' "$current" | jq -r '.[0].Config.Labels["com.docker.compose.service"]')"
        if [ "$service" = session-runner ] && [ "$(printf '%s' "$current" | jq -r '.[0].State.Running')" = true ]; then
            C1008_RECORD="$(printf '%s' "$C1008_RECORD" | jq -c --arg id "$id" '.stopIntents=((.stopIntents+[$id])|unique)')"
            c1008_save || c1008_refuse RecycleReceiptUnavailable
            docker stop --time 90 -- "$id" >/dev/null 2>&1 || c1008_refuse RecycleStopFailed
            current="$(docker inspect "$id" 2>/dev/null)" || c1008_refuse RecycleVolumeCensusUnknown
        fi
        printf '%s' "$current" | jq -e '.[0].State.Running==false and .[0].State.Status=="exited"' >/dev/null || c1008_refuse RecycleStopFailed
        C1008_RECORD="$(printf '%s' "$C1008_RECORD" | jq -c --arg id "$id" '.stopReceipts=((.stopReceipts + [$id])|unique)')"
        c1008_save || c1008_refuse RecycleReceiptUnavailable
    done < <(printf '%s' "$owned" | jq -r '.[].Id')
    C1008_RECORD="$(printf '%s' "$C1008_RECORD" | jq -c '.phase="stopped"')"; c1008_save || c1008_refuse RecycleReceiptUnavailable
    while IFS= read -r id; do
        [ -n "$id" ] || continue
        C1008_RECORD="$(printf '%s' "$C1008_RECORD" | jq -c --arg id "$id" '.removeIntents=((.removeIntents+[$id])|unique)')"
        c1008_save || c1008_refuse RecycleReceiptUnavailable
        docker rm -- "$id" >/dev/null 2>&1 || c1008_refuse RecycleRemoveFailed
        current="$(c1008_container_census)" || c1008_refuse RecycleVolumeCensusUnknown
        printf '%s' "$current" | jq -e --arg id "$id" 'all(.[]; .Id!=$id)' >/dev/null || c1008_refuse RecycleRemoveFailed
        C1008_RECORD="$(printf '%s' "$C1008_RECORD" | jq -c --arg id "$id" '.removeReceipts=((.removeReceipts + [$id])|unique)')"
        c1008_save || c1008_refuse RecycleReceiptUnavailable
    done < <(printf '%s' "$owned" | jq -r '.[].Id')
    C1008_RECORD="$(printf '%s' "$C1008_RECORD" | jq -c '.phase="containersRemoved"|.ownedRemoved=true')"; c1008_save || c1008_refuse RecycleReceiptUnavailable
    # No supported writer can enter while FD8 is held. When no container was
    # removed, the first full audit is already this phase's content observation.
    # Main and temp container effects retain the post-removal audit/comparison.
    if [ "$C1008_PROJECT" != "$TEMP_PROJECT" ] || [ "$(printf '%s' "$owned" | jq length)" != 0 ]; then
        if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then c1609_publication_gate audit || c1008_refuse "${C1609_WINDOW_REFUSAL:-RecycleGitAuditUnknown}"; fi
        c1008_audit_checked; after="$C1008_AUDIT"
        [ "$after" = "$audit" ] || c1008_refuse RecycleGitAuditUnknown
    fi
    # Temp keeps the bounded v2 census through every exact-volume effect.
    c1008_status_proof
    c1008_references "$C1008_CENSUS" '[]'
    after="$(c1008_disk)" || c1008_refuse RecycleDiskUnknown
    C1008_RECORD="$(printf '%s' "$C1008_RECORD" | jq -c --argjson disk "$after" '.diskBefore=$disk|.phase="removing"')"; c1008_save || c1008_refuse RecycleReceiptUnavailable
    if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then
        c1609_scan=0
        c1609_state_credential_scan || c1609_scan=$?
        if [ "$c1609_scan" = 1 ]; then c1008_refuse 'RecycleGitAuditUnknown reason=state-credential'; fi
        if [ "$c1609_scan" != 0 ]; then
            if [ -n "${c1609_scan_reason:-}" ]; then c1008_refuse "RecycleGitAuditUnknown reason=${c1609_scan_reason}"; fi
            c1008_refuse RecycleGitAuditUnknown
        fi
        # Resume continues a journal that already passed this gate. A fresh apply does not.
        c1609_publication_gate apply || c1008_refuse "${C1609_WINDOW_REFUSAL:-RecycleGitAuditUnknown reason=proof-stale}"
        if [ "${C1008_RESUME:-0}" != 1 ]; then
            c1609_require_ready_preview || c1008_refuse 'RecycleGitAuditUnknown reason=preview-required'
        fi
    fi
    # Temp and host both delete in the loop below. The admission gate already ran,
    # before the lock and any stop. Apply-active starts here so a later refusal can
    # mark PartialRefused only after deletion was allowed to begin.
    if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then
        C1609_APPLY_ACTIVE=1
    fi
    for name in "${C1008_TARGETS[@]}"; do
        c1008_status_proof; c1008_references "$C1008_CENSUS" '[]'
        facts="$(c1008_volume "$name")" || c1008_refuse RecycleVolumeCensusUnknown
        if [ "$facts" != null ]; then
            [ "$(printf '%s' "$facts" | jq -Sc .)" = "$(printf '%s' "$C1008_RECORD" | jq -Sc --arg name "$name" '.volumes[$name].original')" ] \
                || c1008_refuse RecycleResumeMismatch
            if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then
                c1609_publication_gate "$name" || c1008_refuse "${C1609_WINDOW_REFUSAL:-RecycleGitAuditUnknown reason=proof-stale}"
                c1609_recheck_target "$name" || c1008_refuse RecycleResumeMismatch
                c1609_target_intent "$name" || c1008_refuse RecycleReceiptUnavailable
            fi
            if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then
                c1609_effect_publication_fresh || c1008_refuse "${C1609_WINDOW_REFUSAL:-RecycleGitAuditUnknown reason=proof-stale}"
            fi
            docker volume rm -- "$name" >/dev/null 2>&1 || c1008_refuse RecycleVolumeInUse
            [ "$(c1008_volume "$name")" = null ] || c1008_refuse RecycleRemoveFailed
            if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then
                c1609_target_result "$name" removed || c1008_refuse RecycleReceiptUnavailable
                if [ "$name" = "${TEMP_PROJECT}_runner-tmp" ]; then c1609_tmp_removed=1; fi
            fi
        elif [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then
            c1609_target_absent "$name" || c1008_refuse RecycleReceiptUnavailable
        fi
        C1008_RECORD="$(printf '%s' "$C1008_RECORD" | jq -c --arg name "$name" \
            '.volumes[$name].outcome=(if .volumes[$name].original==null then "alreadyAbsent" else "removed" end)')"
        c1008_save || c1008_refuse RecycleReceiptUnavailable
    done
    if [ "$C1008_PROJECT" = "$TEMP_PROJECT" ]; then
        c1609_mark_completed || c1008_refuse RecycleReceiptUnavailable
    fi
    after="$(c1008_disk)" || { after=null; code=2; }
    if [ "$after" != null ] && [ "$(printf '%s' "$after" | jq -Sc '{dataRoot,filesystem}')" != \
        "$(printf '%s' "$C1008_RECORD" | jq -Sc '.diskBefore|{dataRoot,filesystem}')" ]; then after=null; code=2; fi
    C1008_RECORD="$(printf '%s' "$C1008_RECORD" | jq -c --argjson disk "$after" '.diskAfter=$disk|.phase="volumesRemoved"')"
    for name in "${HOST_PROJECT}_runner-state" "$C849_PACKAGES" "$C849_SCRATCH" "$C849_NPM"; do
        facts="$(c1008_volume "$name")" || c1008_refuse RecycleVolumeIdentityMismatch
        [ "$(printf '%s' "$facts" | jq -Sc .)" = "$(printf '%s' "$preserved" | jq -Sc --arg name "$name" '.[$name]')" ] || c1008_refuse RecycleVolumeIdentityMismatch
    done
    [ "$code" = 0 ] || c1008_refuse RecycleDiskUnknown
    C1008_RECORD="$(printf '%s' "$C1008_RECORD" | jq -c '.outcome=(if .project=="antiphon-runner-temp" then "completed" else "reclaimed" end)')"; c1008_save || c1008_refuse RecycleReceiptUnavailable
    c1008_summary
}

case_deploy_parent() {
    require_lane host
    local workspace_slots_enabled
    workspace_slots_enabled="$(runner_workspace_slots_setting "$SERVER2_ENV")" \
        || write_result false RunnerWorkspaceSlotsSettingInvalid 2
    local workspace_slots_scheduled_execute
    workspace_slots_scheduled_execute="$(runner_workspace_slots_setting "$SERVER2_ENV" PhoneHome__WorkspaceSlots__ScheduledExecute)" \
        || write_result false RunnerWorkspaceSlotsSettingInvalid 2
    local workspace_slots_pool_disk_budget_gib
    workspace_slots_pool_disk_budget_gib="$(runner_workspace_slots_setting "$SERVER2_ENV" PhoneHome__WorkspaceSlots__PoolDiskBudgetGiB)" \
        || write_result false RunnerWorkspaceSlotsSettingInvalid 2
    local linux_compiler_policy
    linux_compiler_policy="$(runner_linux_compiler_policy "$SERVER2_ENV")" \
        || write_result false RunnerLinuxCompilerPolicySettingInvalid 2
    ensure_checkout
    ensure_runner_boot_files
    if [ "${C1008_CONTEXT:-}" = default ]; then
        c1008_recycle "$HOST_PROJECT"
        c849_budget_gate
    fi

    retire_c590_leftovers

    local pinned_broker_sha12
    pinned_broker_sha12="$(broker_sha12)"

    cat > "$SERVER2_ENV" <<EOF
COMPOSE_PROJECT_NAME=$HOST_PROJECT
SOURCE_REVISION=$SHA
SOURCE_SHA12=${SHA:0:12}
PHONE_HOME_SERVER_ORIGIN=${C604_SERVER_ORIGIN:?}
PhoneHome__WorkspaceSlots__Enabled=$workspace_slots_enabled
PhoneHome__WorkspaceSlots__ScheduledExecute=$workspace_slots_scheduled_execute
PhoneHome__WorkspaceSlots__PoolDiskBudgetGiB=$workspace_slots_pool_disk_budget_gib
ANTIPHON_LINUX_COMPILER_POLICY=$linux_compiler_policy
ANTIPHON_DEPLOY_KEY_FILE=$DEPLOY_KEY
PHONE_HOME_SECRET_FILE=$PHONE_HOME_SECRET
CLAUDE_OAUTH_TOKEN_FILE=$CLAUDE_OAUTH_TOKEN_PATH
RUNNER_GIT_IDENTITY_FILE=$GIT_IDENTITY_PATH
RUNNER_CODEX_HOME_DIR=$CODEX_HOME_PATH
RUNNER_GITHUB_TOKEN_DIR=$GITHUB_TOKEN_DIR_PATH
RUNNER_GIT_USER_NAME=$RUNNER_GIT_USER_NAME
RUNNER_GIT_USER_EMAIL=$RUNNER_GIT_USER_EMAIL
BUILD_SLOTS_SHA12=$pinned_broker_sha12
EOF

    build_server2_images
    c849_prepare yes
    c849_require_ready allow-cold
    c849_budget_gate
    ensure_build_slots_broker

    # CARD-0631 D-10: a fresh work volume gets its checkout before the runner exists.
    c1008_record_recreated
    seed_runner_checkout
    c1008_record_recreated

    local up_code=0
    if [ "${C1008_ACTIVE:-0}" = 1 ]; then
        if ! cmp -s -- "$CASE_DIR/compose/${SHA:0:12}/docker-compose.server2-runner.yml" "$SERVER2_COMPOSE"; then
            c1008_refuse RecycleComposeMismatch
        fi
    fi
    compose_host up -d --no-build >> "$CASE_DIR/command.log" 2>&1 || up_code=$?
    c1008_record_recreated
    if [ "$up_code" != 0 ]; then
        compose_host logs --no-color --tail 120 >> "$CASE_DIR/command.log" 2>&1 || true
        write_result false HostComposeFailed 2
    fi

    local container i
    for i in $(seq 1 60); do
        container="$(runner_container)"
        [ -n "$container" ] && break
        sleep 5
    done
    if [ -z "$container" ]; then
        write_result false RunnerNotStarted 2
    fi
    printf '%s\n' "$container" > "$CASE_DIR/container.txt"

    for i in $(seq 1 60); do
        if docker exec "$container" curl -fsS http://127.0.0.1:8080/health >/dev/null 2>&1; then
            break
        fi
        sleep 5
    done
    if ! docker exec "$container" curl -fsS http://127.0.0.1:8080/health > "$CASE_DIR/health.txt" 2>&1; then
        compose_host logs --no-color --tail 200 >> "$CASE_DIR/command.log" 2>&1 || true
        write_result false RunnerUnhealthy 2
    fi

    # --- D-2: healthy is not the same as registered -------------------------------------------
    # /health and `docker info` both answer yes on a runner that has never once phoned home. The
    # standing runner sat "healthy" through 304 consecutive UnauthorizedAccessException reconnects
    # because nothing here looked at the one thing that was broken. Two probes, both refusals.

    # (a) the secret the runner is configured to read must be readable AS uid 1654. A compose
    # secret mount arrives owned by the host uid at 0600, which the app uid can never open.
    docker exec "$container" printenv PhoneHome__SecretPath > "$CASE_DIR/phone-home-secret-path.txt" 2>/dev/null || true
    phone_home_secret_path="$(tr -d '[:space:]' < "$CASE_DIR/phone-home-secret-path.txt")"
    if [ -z "$phone_home_secret_path" ]; then
        write_result false PhoneHomeSecretPathUnset 2
    fi
    # One byte to /dev/null: enough to prove open(2) succeeds, and nothing is ever captured.
    if ! docker exec -u 1654:1654 "$container" head -c 1 "$phone_home_secret_path" > /dev/null 2>> "$CASE_DIR/command.log"; then
        printf 'false\n' > "$CASE_DIR/phone-home-readable.txt"
        compose_host logs --no-color --tail 200 >> "$CASE_DIR/command.log" 2>&1 || true
        write_result false PhoneHomeSecretUnreadable 2
    fi
    printf 'true\n' > "$CASE_DIR/phone-home-readable.txt"

    # (b) whether the production server is even accepting registrations yet. CP-6a is what turns
    # phone-home on there, and it runs AFTER this case, so a runner that cannot register only
    # because the server still answers `phone_home_disabled` is a recorded pending state, not this
    # deployment's fault. Asked with NO secret: the reply separates "disabled" (409 with that code)
    # from "enabled, and this caller is not authenticated" (403), and changes nothing either way.
    curl -sS -o "$CASE_DIR/register-probe.json" -w '%{http_code}' -X POST \
        "${C604_SERVER_ORIGIN:?}/api/session-runners/register" \
        -H 'Content-Type: application/json' \
        -d '{"protocolVersion":1,"runnerId":"probe","processBootId":"00000000-0000-0000-0000-000000000001","runnerStoreId":"00000000-0000-0000-0000-000000000002","platform":"linux","capacity":1}' \
        > "$CASE_DIR/register-probe-code.txt" 2>> "$CASE_DIR/command.log" || true
    if grep -q 'phone_home_disabled' "$CASE_DIR/register-probe.json" 2>/dev/null; then
        printf 'disabled\n' > "$CASE_DIR/phone-home-server-state.txt"
    else
        printf 'enabled\n' > "$CASE_DIR/phone-home-server-state.txt"
    fi

    # (c) the connection loop itself. The window opens AFTER the compose start_period, so one cold
    # reconnect is allowed. Two failures or connection drops in the 45-second window
    # refuse the deployment when phone-home is enabled.
    phone_home_since="$(date -u +%Y-%m-%dT%H:%M:%S)"
    sleep 45
    docker logs --since "$phone_home_since" "$container" > "$CASE_DIR/phone-home-window.log" 2>&1 || true
    scrub_file "$CASE_DIR/phone-home-window.log" || true
    phone_home_failures="$(grep -cE 'Phone-home registration failed|Phone-home connection ended:|Phone-home connection ended; reconnecting|UnauthorizedAccessException|PhoneHomeSecretUnreadable' \
        "$CASE_DIR/phone-home-window.log" || true)"
    printf '%s\n' "${phone_home_failures:-0}" > "$CASE_DIR/phone-home-failures.txt"
    # A server that has not been switched on yet is the ONLY excused cause. A permission fault, a
    # crash loop, a rejected secret or any other conflict still refuses -- which is the whole point
    # of this probe, since /health and `docker info` say yes to all of them.
    if [ "${phone_home_failures:-0}" -ge 2 ] \
        && [ "$(tr -d '[:space:]' < "$CASE_DIR/phone-home-server-state.txt")" != "disabled" ]; then
        write_result false PhoneHomeUnreachable 2
    fi

    # --- CARD-0631: the identity uid 1654 commits with, and the checkout it mirrors from ------
    # Both refuse before anything is retired or accepted.
    verify_runner_git_identity "$container" /
    verify_runner_checkout "$container"
    c849_assert_mounts "$container"
    if [ "${C1008_ACTIVE:-0}" = 1 ]; then c1008_verify_tmp "$container"; fi
    if [ "$C849_KIND" = full ]; then c849_smoke "$container" server2; fi

    # The new deployment is proven: this round's own superseded build products go now (D-5).
    retire_superseded_server2_images "${SHA:0:12}"
    docker images --format '{{.Repository}}:{{.Tag}}\t{{.ID}}\t{{.Size}}' > "$CASE_DIR/inventory-images-after.txt"

    # V-11: persistent, privileged, its own nested daemon, no host socket, no server, no Postgres.
    docker inspect -f '{{.HostConfig.RestartPolicy.Name}}' "$container" > "$CASE_DIR/restart-policy.txt"
    if [ "$(tr -d '[:space:]' < "$CASE_DIR/restart-policy.txt")" != "unless-stopped" ]; then
        write_result false NotPersistent 2
    fi
    docker inspect -f '{{.HostConfig.Privileged}}' "$container" > "$CASE_DIR/privileged.txt"
    if [ "$(tr -d '[:space:]' < "$CASE_DIR/privileged.txt")" != "true" ]; then
        write_result false NotPrivileged 2
    fi
    docker inspect -f '{{range .Mounts}}{{println .Source .Destination}}{{end}}' "$container" > "$CASE_DIR/mounts.txt"
    if grep -q 'docker\.sock' "$CASE_DIR/mounts.txt"; then
        write_result false HostSocketMounted 2
    fi
    docker exec "$container" docker info --format '{{.Name}}' > "$CASE_DIR/daemon-name.txt" 2>&1 \
        || write_result false NestedDaemonUnavailable 2
    docker exec "$container" hostname > "$CASE_DIR/runner-hostname.txt"
    if [ "$(tr -d '[:space:]' < "$CASE_DIR/daemon-name.txt")" != "$(tr -d '[:space:]' < "$CASE_DIR/runner-hostname.txt")" ]; then
        write_result false SiblingDaemonRefused 2
    fi
    # `ps --format '{{.Service}}'` is not supported by Compose 2.18 on server2 and answers with a
    # parse error, which no grep matches - so the assertion passed vacuously. `--services` is the
    # portable form, and an empty file is a refusal rather than a pass.
    compose_host ps --services > "$CASE_DIR/services.txt" 2>&1 || true
    if [ ! -s "$CASE_DIR/services.txt" ] || grep -q 'could not be parsed' "$CASE_DIR/services.txt"; then
        write_result false ServiceListUnavailable 2
    fi
    if grep -qE '^(antiphon|postgres)$' "$CASE_DIR/services.txt"; then
        write_result false UnexpectedStandingService 2
    fi

    # V-12: the foreign neighbours on the shared host daemon are untouched.
    docker ps --format '{{.Names}}' > "$CASE_DIR/foreign-after.txt"

    # Dispatch eligibility is recorded, not asserted: CP-6a is what turns production on.
    curl -fsS "${C604_SERVER_ORIGIN:?}/api/session-runners/server2/status" > "$CASE_DIR/status.json" 2>&1 || true
    if [ "${C1008_ACTIVE:-0}" = 1 ]; then
        local registered
        registered="$(c849_status_body server2)" || c1008_refuse RunnerStatusMissing
        printf '%s' "$registered" | jq -e --arg sha "$SHA" --arg store "$(printf '%s' "$C1008_RECORD" | jq -r .liveZero.runnerStoreId)" \
            '.buildVersion==$sha and .runnerStoreId==$store and .available==true and .dispatchEligible==true and .draining==true and .acceptingNewWork==false' >/dev/null \
            || c1008_refuse RecycleRegistrationMismatch
        C1008_RECORD="$(printf '%s' "$C1008_RECORD" | jq -c '.phase="verified"|.outcome="completed"')"
        c1008_save || c1008_refuse RecycleReceiptUnavailable
    fi
    write_result true '' 0
}

# Read-only. Present temp private volumes always block. Journals block when an
# effect, owner, or nonterminal apply is unresolved. A refused preview with no
# effect does not. Closure is an appendix; it does not delete a volume.
# An unresolved journal names the operation and the Close or Resume command.
c1609_note_unresolved() {
    local outcome="$1" stamp now digest preview
    local C1008_PROJECT=antiphon-runner-temp C1008_MODE=scripted
    local -a observed=()
    c1609_clear_reason=TempRetirementUnresolved
    c1609_clear_operation="${C1008_OPERATION:-}"
    c1609_clear_outcome="$outcome"
    c1609_clear_age=unknown
    digest=""
    if [ -n "${file:-}" ] && [ -f "$file" ] && [ ! -L "$file" ]; then
        stamp="$(jq -r '(.readyAt // .retiredAt // empty)' "$file" 2>/dev/null || true)"
        if [ -n "$stamp" ]; then
            now="$(date -u +%s 2>/dev/null || true)"
            stamp="$(date -u -d "$stamp" +%s 2>/dev/null || true)"
            if [[ "$stamp" =~ ^[0-9]+$ && "$now" =~ ^[0-9]+$ ]] && [ "$now" -ge "$stamp" ]; then
                c1609_clear_age="$((now - stamp))"
            fi
        fi
        digest="$(sha256sum "$file" | cut -d' ' -f1)" || digest=""
    fi
    if { [ "$outcome" = Applying ] || [ "$outcome" = PartialRefused ]; } &&
        c1609_require_resume_phase && c1609_resume_precheck "$file" absent; then
        c1609_clear_command="scripts/antiphon deploy-server2 --rolling --phase retire-temp --resume-recycle ${C1008_OPERATION:-}"
    else
        c1609_clear_command="scripts/antiphon retire-runner-volumes --close --operation-id ${C1008_OPERATION:-} --expected-journal-digest ${digest} --reason-file <reason-file>"
    fi
    return 0
}

c1609_clear_error_json() {
    jq -cn \
        --arg reason "${c1609_clear_reason:-TempRetirementJournalUnknown}" \
        --arg operationId "${c1609_clear_operation:-}" \
        --arg outcome "${c1609_clear_outcome:-}" \
        --arg age "${c1609_clear_age:-}" \
        --arg command "${c1609_clear_command:-}" \
        '{error:$reason,operationId:$operationId,outcome:$outcome,age:$age,command:$command}'
}

c1609_temp_retirement_clearable() {
    local name facts root dir file state effects intents C1008_OPERATION folder
    local -a C1008_TARGETS=(antiphon-runner-temp_work antiphon-runner-temp_runner-tmp antiphon-runner-temp_dind-data antiphon-runner-temp_runner-state)
    c1609_clear_reason=TempRetirementJournalUnknown
    c1609_clear_operation=
    c1609_clear_outcome=
    c1609_clear_age=
    c1609_clear_command=
    c1609_load_retirement
    declare -F c1609_read_canonical >/dev/null || c1609_clear_refuse - reader-missing || return
    for name in "${C1008_TARGETS[@]}"; do
        facts="$(c1008_volume "$name")" || c1609_clear_refuse - volume-census || return
        if [ "$facts" != null ]; then
            c1609_clear_reason=TempVolumesRetained
            printf 'retained=%s\nreason=TempVolumesRetained\n' "$name"
            c1609_clear_refuse - TempVolumesRetained || return
        fi
    done
    root="$SERVER2_ROOT/retirement"
    [ ! -L "$root" ] || c1609_clear_refuse - retirement-symlink || return
    if [ ! -d "$root" ]; then
        if [ -e "$root" ]; then c1609_clear_refuse - retirement-not-directory || return; fi
        return 0
    fi
    c1609_custody "$root" dir || c1609_clear_refuse - retirement-custody || return
    for dir in "$root"/*; do
        if [ ! -e "$dir" ]; then
            if [ -L "$dir" ]; then c1609_clear_refuse "${dir##*/}" journal-dangling || return; fi
            continue
        fi
        folder="${dir##*/}"
        if [[ ! "$folder" =~ ^c1008[0-9a-f]{32}$ ]]; then
            c1609_clear_refuse - journal-name || return
        fi
        c1609_custody "$dir" dir || c1609_clear_refuse "$folder" journal-custody || return
        C1008_OPERATION="$folder"
        file="$dir/receipt.json"
        c1609_lifecycle_valid "$dir/lifecycle.json" || c1609_clear_refuse "$folder" lifecycle-invalid || return
        jq -e '.complete==true and all(.children[];.joined==true)' "$dir/lifecycle.json" >/dev/null \
            || c1609_clear_refuse "$folder" lifecycle-open || return
        local pid ticks exempt=0 read_code=0
        pid="$(jq -r .owner.pid "$dir/lifecycle.json")"; ticks="$(jq -r .owner.startTicks "$dir/lifecycle.json")"
        if c1609_proc_start_ticks "$pid"; then
            if [ "$c1609_proc_ticks" = "$ticks" ]; then
                c1609_clear_reason=TempRetirementOwnerActive
                c1609_clear_refuse "$folder" TempRetirementOwnerActive || return
            fi
        else
            read_code=$?
            [ "$read_code" = 2 ] || c1609_clear_refuse "$folder" proc-read || return
        fi
        c1609_receiptless_preview_exempt "$dir" || exempt=$?
        if [ "$exempt" = 0 ]; then
            continue
        fi
        if [ "$exempt" != 1 ]; then
            if [ "${c1609_clear_reason:-}" = TempRetirementOwnerActive ]; then
                c1609_clear_refuse "$folder" TempRetirementOwnerActive || return
            fi
            c1609_clear_refuse "$folder" preview-not-exempt || return
        fi
        c1609_read_canonical "$file" >/dev/null && c1609_close_receipt_valid "$file" \
            || c1609_clear_refuse "$folder" receipt-invalid || return
        if [ -e "$dir/closure.json" ] || [ -L "$dir/closure.json" ]; then
            c1609_closure_valid "$dir" || c1609_clear_refuse "$folder" closure-invalid || return
            continue
        fi
        if [ -e "$dir/close-pending.json" ] || [ -L "$dir/close-pending.json" ]; then
            c1609_note_unresolved close-pending || c1609_clear_refuse "$folder" note-failed || return
            c1609_clear_refuse "$folder" close-pending || return
        fi
        state="$(jq -r .state "$file")"
        effects="$(jq '(.effects // [])|length' "$file")"
        intents="$(jq '(.intents // [])|length' "$file")"
        case "$state" in
            Ready|Refused|Pending)
                if [ "$effects" != 0 ] || [ "$intents" != 0 ]; then
                    c1609_note_unresolved "$state" || c1609_clear_refuse "$folder" note-failed || return
                    c1609_clear_refuse "$folder" "unresolved-$state" || return
                fi
                ;;
            Completed) ;;
            Applying|Partial|PartialRefused)
                c1609_note_unresolved "$state" || c1609_clear_refuse "$folder" note-failed || return
                c1609_clear_refuse "$folder" "unresolved-$state" || return
                ;;
            *) c1609_clear_refuse "$folder" state-unknown || return ;;
        esac
    done
    c1609_clear_reason=''
    return 0
}
case_deploy_temp_runner() {
    require_lane host
    local workspace_slots_enabled
    workspace_slots_enabled="$(runner_workspace_slots_setting "$SERVER2_TEMP_ENV")" \
        || write_result false RunnerWorkspaceSlotsSettingInvalid 2
    local workspace_slots_scheduled_execute
    workspace_slots_scheduled_execute="$(runner_workspace_slots_setting "$SERVER2_TEMP_ENV" PhoneHome__WorkspaceSlots__ScheduledExecute)" \
        || write_result false RunnerWorkspaceSlotsSettingInvalid 2
    local workspace_slots_pool_disk_budget_gib
    workspace_slots_pool_disk_budget_gib="$(runner_workspace_slots_setting "$SERVER2_TEMP_ENV" PhoneHome__WorkspaceSlots__PoolDiskBudgetGiB)" \
        || write_result false RunnerWorkspaceSlotsSettingInvalid 2
    local linux_compiler_policy
    linux_compiler_policy="$(runner_linux_compiler_policy "$SERVER2_TEMP_ENV")" \
        || write_result false RunnerLinuxCompilerPolicySettingInvalid 2
    if [ "${CASE:-}" = deploy-temp-runner-settings ]; then
        write_result true '' 0
    fi
    c1008_rollout_lock
    # Never replace an unverified leftover, including a stopped project container.
    c849_no_temp_containers
    # FD 8 is already held by c1008_rollout_lock. Recheck before checkout or Compose.
    if ! c1609_temp_retirement_clearable; then
        write_result false "${c1609_clear_reason:-TempVolumesRetained}" 2
    fi
    ensure_checkout
    ensure_runner_boot_files
    if [ ! -s "$SERVER2_ENV" ]; then write_result false ParentStackMissing 2; fi

    local mount free_kb grok_dir container parent i phone_home_secret_path phone_home_since phone_home_failures
    mount="$(docker volume inspect -f '{{.Mountpoint}}' antiphon-runner_runner-state 2>> "$CASE_DIR/command.log")" \
        || write_result false ParentRunnerStateMissing 2
    grok_dir="$mount/grok"
    if ! sudo -n test -d "$grok_dir"; then write_result false GrokStoreMissing 2; fi
    free_kb="$(sudo -n df -Pk "$mount" 2>> "$CASE_DIR/command.log" | awk 'NR==2 {print $4}')" \
        || write_result false NestedStoreDiskUnavailable 2
    if [[ ! "$free_kb" =~ ^[0-9]+$ ]] || [ "$free_kb" -lt 20971520 ]; then
        write_result false NestedStoreDiskLow 2
    fi
    RUNNER_GROK_STORE_DIR="$grok_dir"
    build_server2_images
    c849_prepare yes
    c849_require_ready allow-cold
    c849_budget_gate
    ensure_build_slots_broker

    cat > "$SERVER2_TEMP_ENV" <<EOF
COMPOSE_PROJECT_NAME=$TEMP_PROJECT
SOURCE_REVISION=$SHA
SOURCE_SHA12=${SHA:0:12}
PHONE_HOME_SERVER_ORIGIN=${C604_SERVER_ORIGIN:?}
PhoneHome__WorkspaceSlots__Enabled=$workspace_slots_enabled
PhoneHome__WorkspaceSlots__ScheduledExecute=$workspace_slots_scheduled_execute
PhoneHome__WorkspaceSlots__PoolDiskBudgetGiB=$workspace_slots_pool_disk_budget_gib
ANTIPHON_LINUX_COMPILER_POLICY=$linux_compiler_policy
ANTIPHON_DEPLOY_KEY_FILE=$DEPLOY_KEY
PHONE_HOME_SECRET_FILE=$PHONE_HOME_SECRET
CLAUDE_OAUTH_TOKEN_FILE=$CLAUDE_OAUTH_TOKEN_PATH
RUNNER_GIT_IDENTITY_FILE=$GIT_IDENTITY_PATH
RUNNER_CODEX_HOME_DIR=$CODEX_HOME_PATH
RUNNER_GITHUB_TOKEN_DIR=$GITHUB_TOKEN_DIR_PATH
RUNNER_GROK_STORE_DIR=$RUNNER_GROK_STORE_DIR
BUILD_SLOTS_SHA12=$(broker_sha12)
EOF
    seed_runner_checkout "$TEMP_PROJECT"
    compose_temp up -d --no-build >> "$CASE_DIR/command.log" 2>&1 || {
        compose_temp logs --no-color --tail 120 >> "$CASE_DIR/command.log" 2>&1 || true
        write_result false TempComposeFailed 2
    }
    container="$(compose_temp ps -q session-runner)"
    if [ -z "$container" ]; then write_result false TempRunnerNotStarted 2; fi
    printf '%s\n' "$container" > "$CASE_DIR/temp-container.txt"
    for i in $(seq 1 60); do
        if docker inspect -f '{{.State.Health.Status}}' "$container" 2>/dev/null | grep -qx healthy; then break; fi
        sleep 5
    done
    if ! docker inspect -f '{{.State.Health.Status}}' "$container" 2>/dev/null | grep -qx healthy; then
        compose_temp logs --no-color --tail 200 >> "$CASE_DIR/command.log" 2>&1 || true
        write_result false TempRunnerUnhealthy 2
    fi
    docker inspect -f '{{.HostConfig.RestartPolicy.Name}}' "$container" > "$CASE_DIR/restart-policy.txt"
    if [ "$(tr -d '[:space:]' < "$CASE_DIR/restart-policy.txt")" != no ]; then
        write_result false TempRunnerRestartPolicy 2
    fi
    docker inspect -f '{{.HostConfig.Privileged}}' "$container" > "$CASE_DIR/privileged.txt"
    if [ "$(tr -d '[:space:]' < "$CASE_DIR/privileged.txt")" != true ]; then
        write_result false NotPrivileged 2
    fi
    docker inspect -f '{{range .Mounts}}{{println .Source .Destination}}{{end}}' "$container" > "$CASE_DIR/mounts.txt"
    if grep -q 'docker\.sock' "$CASE_DIR/mounts.txt"; then
        write_result false HostSocketMounted 2
    fi
    compose_temp ps --services > "$CASE_DIR/services.txt" 2>&1 || true
    if [ ! -s "$CASE_DIR/services.txt" ] || grep -qE '^(antiphon|postgres)$' "$CASE_DIR/services.txt"; then
        write_result false UnexpectedStandingService 2
    fi
    docker exec "$container" curl -fsS http://127.0.0.1:8080/health > "$CASE_DIR/health.txt" 2>&1 \
        || write_result false TempRunnerUnhealthy 2
    docker exec "$container" printenv PhoneHome__SecretPath > "$CASE_DIR/phone-home-secret-path.txt" 2>/dev/null || true
    phone_home_secret_path="$(tr -d '[:space:]' < "$CASE_DIR/phone-home-secret-path.txt")"
    if [ -z "$phone_home_secret_path" ]; then write_result false PhoneHomeSecretPathUnset 2; fi
    if ! docker exec -u 1654:1654 "$container" head -c 1 "$phone_home_secret_path" >/dev/null 2>> "$CASE_DIR/command.log"; then
        write_result false PhoneHomeSecretUnreadable 2
    fi
    printf 'true\n' > "$CASE_DIR/phone-home-readable.txt"

    curl -sS -o "$CASE_DIR/register-probe.json" -w '%{http_code}' -X POST \
        "${C604_SERVER_ORIGIN:?}/api/session-runners/register" -H 'Content-Type: application/json' \
        -d '{"protocolVersion":1,"runnerId":"probe","processBootId":"00000000-0000-0000-0000-000000000001","runnerStoreId":"00000000-0000-0000-0000-000000000002","platform":"linux","capacity":1}' \
        > "$CASE_DIR/register-probe-code.txt" 2>> "$CASE_DIR/command.log" || true
    if grep -q 'phone_home_disabled' "$CASE_DIR/register-probe.json" 2>/dev/null; then
        printf 'disabled\n' > "$CASE_DIR/phone-home-server-state.txt"
    else
        printf 'enabled\n' > "$CASE_DIR/phone-home-server-state.txt"
    fi
    phone_home_since="$(date -u +%Y-%m-%dT%H:%M:%S)"
    sleep 45
    docker logs --since "$phone_home_since" "$container" > "$CASE_DIR/phone-home-window.log" 2>&1 || true
    scrub_file "$CASE_DIR/phone-home-window.log"
    phone_home_failures="$(grep -cE 'Phone-home registration failed|Phone-home connection ended:|Phone-home connection ended; reconnecting|UnauthorizedAccessException|PhoneHomeSecretUnreadable' "$CASE_DIR/phone-home-window.log" || true)"
    printf '%s\n' "${phone_home_failures:-0}" > "$CASE_DIR/phone-home-failures.txt"
    if [ "${phone_home_failures:-0}" -ge 2 ] \
        && [ "$(tr -d '[:space:]' < "$CASE_DIR/phone-home-server-state.txt")" != disabled ]; then
        write_result false PhoneHomeUnreachable 2
    fi
    verify_runner_git_identity "$container" /
    verify_runner_checkout "$container"
    c849_assert_mounts "$container"
    if [ "$C849_KIND" = full ]; then c849_smoke "$container" server2-temp; fi
    docker exec "$container" docker info --format '{{.Name}}' > "$CASE_DIR/daemon-name.txt" 2>&1 \
        || write_result false NestedDaemonUnavailable 2
    docker exec "$container" hostname > "$CASE_DIR/runner-hostname.txt"
    if [ "$(cat "$CASE_DIR/daemon-name.txt")" != "$(cat "$CASE_DIR/runner-hostname.txt")" ]; then
        write_result false SiblingDaemonRefused 2
    fi
    docker exec "$container" docker run --rm busybox true >> "$CASE_DIR/command.log" 2>&1 \
        || write_result false NestedDockerRunFailed 2
    parent="$(compose_host ps -q session-runner)"
    if [ -z "$parent" ]; then write_result false ParentRunnerNotStarted 2; fi
    { printf 'server2='; docker exec "$parent" cat /proc/sys/net/bridge/bridge-nf-call-iptables;
      printf 'server2-temp='; docker exec "$container" cat /proc/sys/net/bridge/bridge-nf-call-iptables; } \
        > "$CASE_DIR/bridge-nf.txt" 2>> "$CASE_DIR/command.log" || write_result false BridgeNfProbeFailed 2
    write_result true '' 0
}

# CARD-0994: container-only transition; the strict C1008 volume predicate is separate.
c994_save() {
    local tmp="$C994_RECEIPT.new.$" digest
    printf '%s\n' "$C994_RECORD" > "$tmp" && chmod 0600 "$tmp" && mv -f -- "$tmp" "$C994_RECEIPT" || return 2
    cp -- "$C994_RECEIPT" "$CASE_DIR/temp-containers.json" || return 2
    digest="$(sha256sum "$C994_RECEIPT" | cut -d' ' -f1)" || return 2
    [ "$digest" = "$(sha256sum "$CASE_DIR/temp-containers.json" | cut -d' ' -f1)" ] || return 2
    printf '%s\n' "$digest" > "$CASE_DIR/temp-containers.sha256" || return 2
}

c994_summary() {
    [ "${C994_SUMMARY:-0}" = 0 ] || return 0
    C994_SUMMARY=1
    printf 'C994_TEMP_CONTAINERS removed=%s alreadyAbsent=%s outcome=%s receipt=%s\n' \
        "$(printf '%s' "$C994_RECORD" | jq '[.removals[]|select(.outcome=="removed")]|length')" \
        "$(printf '%s' "$C994_RECORD" | jq '.finalCensus==[] and .candidates==[]|if . then 1 else 0 end')" \
        "$(printf '%s' "$C994_RECORD" | jq -r .outcome)" "$C994_RECEIPT"
}

c994_refuse() {
    local reason="$1"
    if [ "${C994_READY:-0}" = 1 ]; then
        C994_RECORD="$(printf '%s' "$C994_RECORD" | jq -c --arg reason "$reason" \
            '.refusal=$reason|.outcome=(if any(.removals[]; .outcome=="removed") then "partial" else "refused" end)')"
        c994_save || reason=TempContainerReceiptUnavailable
        c994_summary
    fi
    write_result false "$reason" 2
}

c994_status_proof() {
    local temp main stamp expected tasks code=0
    temp="$(c849_status_body server2-temp)" || c994_refuse RunnerStatusMissing
    printf '%s' "$temp" | jq -e '
      .draining==true and .retireWhenIdle==true and .redirectTo=="server2" and
      .available==false and .dispatchEligible==false and .acceptingNewWork==false and
      .sessions==0 and (.sessions|type)=="number" and .queuedTasks==0 and (.queuedTasks|type)=="number" and
      has("runnerSessions") and (.runnerSessions==null or (.runnerSessions==0 and (.runnerSessions|type)=="number")) and
      (.retiredAt|type)=="string"' >/dev/null || c994_refuse TempRunnerNotRetired
    stamp="$(printf '%s' "$temp" | jq -r .retiredAt)"
    [[ "$stamp" =~ ^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]{1,9})?(Z|[+-][0-9]{2}:[0-9]{2})$ ]] || c994_refuse TempRunnerNotRetired
    stamp="$(date -u -d "$stamp" +%Y-%m-%dT%H:%M:%S.%NZ 2>/dev/null)" || c994_refuse TempRunnerNotRetired
    expected="$(date -u -d "$C994_RETIRED_AT" +%Y-%m-%dT%H:%M:%S.%NZ 2>/dev/null)" || c994_refuse TempContainerContextInvalid
    [ "$stamp" = "$expected" ] || c994_refuse TempRunnerRetirementChanged
    main="$(c849_status_body server2)" || c994_refuse RunnerStatusMissing
    printf '%s' "$main" | jq -e '.available==true and .dispatchEligible==true and .acceptingNewWork==true and
      .draining==false and has("retiredAt") and .retiredAt==null' >/dev/null || c994_refuse OldRunnerNotAcceptingNewWork
    C1008_PROJECT_ID="$C994_PROJECT_ID"; C1008_RUNNER=server2-temp
    c1008_tasks_wait || code=$?
    [ "$code" = 0 ] || c994_refuse "$C1008_TASK_ERROR"
    tasks="$C1008_TASKS"
    if [ "${C994_ACTIVE:-0}" = 1 ]; then
        [ "$(printf '%s' "$tasks" | jq -Sc .)" = "$(printf '%s' "$C994_RECORD" | jq -Sc .tasks)" ] || c994_refuse "RecycleTaskCensusUnknown cause=Unstable"
    fi
    C994_TASKS="$tasks"; C994_STAMP="$stamp"
    C994_TEMP="$(printf '%s' "$temp" | jq -c '{available,dispatchEligible,acceptingNewWork,draining,retireWhenIdle,redirectTo,retiredAt,sessions,queuedTasks,runnerSessions}')"
    C994_MAIN="$(printf '%s' "$main" | jq -c '{available,dispatchEligible,acceptingNewWork,draining,retiredAt,buildVersion}')"
}

# Bound host-owned receipts supply an offline audit image. A preview is never a
# lookup authority. A current-SHA image wins. Otherwise completed non-dry-run
# receipts from another source SHA for this project, project id, and retirement
# stamp supply one image. If those images differ, the lookup refuses instead of
# taking the newest. When they agree, the newest file is recorded. A receipt for
# a different retirement is ignored. Two current-SHA images that differ refuse. An empty
# matching receipt refuses only when the caller is the audit lookup and nothing
# else binds. Partial, preview, refused, and dry-run receipts from another SHA
# do not count. The chosen image must still be present on the host.
c994_lookup_image() {
    require_lane host
    local operation="${1:-}" file record candidate='' found_id='' root allow=false audit=false
    local named_file=false match dry outcome src mtime opid inspected=''
    local same_image='' same_original='' cross_image='' cross_original='' cross_mtime=0 cross_op=''
    local cross_conflict=0
    local saw_empty=0
    # allow-preview accepts a dry-run receipt only when the caller named that operation.
    # audit is the C1008 volume gate. Container cleanup does not pass it.
    [ "${2:-}" = allow-preview ] && [ -n "$operation" ] && allow=true
    if [ "${2:-}" = audit ] || [ "${3:-}" = audit ]; then audit=true; fi
    C994_IMAGE=''; C994_ORIGINAL=''; C994_LOOKUP=''
    root="$SERVER2_ROOT/temp-container-retirement"
    [ ! -L "$root" ] || return 2
    [ -d "$root" ] || { [ -z "$operation" ] && { C994_LOOKUP=unpinned; return 0; }; return 2; }
    [ "$(sudo -n readlink -e -- "$root" 2>/dev/null)" = "$root" ] || return 2
    if [ -n "$operation" ]; then
        [[ "$operation" =~ ^c994[0-9a-f]{32}$ ]] || return 2
        [ -f "$root/$operation.json" ] || return 2
    fi
    for file in "$root"/c994*.json; do
        [ -e "$file" ] || continue
        [ -f "$file" ] && [ ! -L "$file" ] || return 2
        record="$(cat "$file")" || return 2
        printf '%s' "$record" | jq -e '.schema==1 and (.operationId|type)=="string" and (.operationId|test("^c994[0-9a-f]{32}$")) and
            ((keys - ["schema","sourceSha","runId","operationId","project","projectId","retiredAt","dryRun","temp","main","tasks","candidates","image","removals","finalCensus","refusal","outcome","originalCleanupOperationId"])|length)==0 and
            has("temp") and has("main") and has("tasks") and has("finalCensus") and has("refusal") and
            (.image|type)=="string" and (.sourceSha|test("^[0-9a-f]{40}$")) and (.runId|test("^[a-z0-9]{1,64}$")) and
            (.project|type)=="string" and (.projectId|test("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$")) and
            (.retiredAt|type)=="string" and (.dryRun|type)=="boolean" and
            (.candidates|type)=="array" and all(.candidates[]; (.Id|test("^[0-9a-f]{64}$")) and .Topology.version==1) and
            (.removals|type)=="array" and all(.removals[]; (.id|test("^[0-9a-f]{64}$")) and (.outcome=="intent" or .outcome=="removed")) and
            (.finalCensus==null or .finalCensus==[]) and (.refusal==null or (.refusal|type)=="string") and
            (.outcome as $o | ["pending","completed","partial","refused","preview"]|index($o)!=null) and
            (if has("originalCleanupOperationId") then (.originalCleanupOperationId|test("^c994[0-9a-f]{32}$")) else true end)' >/dev/null || return 2
        [ "$(printf '%s' "$record" | jq -r .operationId)" = "$(basename "$file" .json)" ] || return 2
        named_file=false
        if [ -n "$operation" ] && [ "$file" = "$root/$operation.json" ]; then named_file=true; fi
        match="$(printf '%s' "$record" | jq -r --arg project "$TEMP_PROJECT" --arg stamp "$C994_STAMP" --arg id "$C994_PROJECT_ID" \
            'if .project==$project and .projectId==$id and .retiredAt==$stamp then "yes" else "no" end')"
        if [ "$match" != yes ]; then
            # Another retirement is history. Only the named file refuses.
            [ "$named_file" = true ] && return 2
            continue
        fi
        dry="$(printf '%s' "$record" | jq -r .dryRun)"
        outcome="$(printf '%s' "$record" | jq -r .outcome)"
        candidate="$(printf '%s' "$record" | jq -r .image)"
        src="$(printf '%s' "$record" | jq -r .sourceSha)"
        # Naming a dry-run receipt does not authorize apply, and it does not borrow a sibling.
        if [ "$named_file" = true ] && [ "$dry" = true ] && [ "$allow" != true ]; then return 2; fi
        if [ -z "$candidate" ]; then
            # Container cleanup writes this operation's pending receipt before lookup.
            [ "$outcome" = pending ] && continue
            # An ineligible dry-run is not an empty-image match.
            if [ "$dry" = true ] && { [ "$allow" != true ] || [ "$named_file" != true ]; }; then continue; fi
            # Partial, preview, refused, and dry-run receipts from another SHA do not count.
            if [ "$src" != "$SHA" ] && { [ "$dry" != false ] || [ "$outcome" != completed ]; }; then continue; fi
            saw_empty=1
            continue
        fi
        found_id="$(printf '%s' "$record" | jq -r '.originalCleanupOperationId // .operationId')"
        if [ "$src" = "$SHA" ]; then
            if [ "$dry" = false ] || { [ "$allow" = true ] && [ "$named_file" = true ]; }; then
                [[ "$candidate" =~ ^sha256:[0-9a-f]{64}$ ]] || return 2
                [ -z "$same_image" ] || [ "$same_image" = "$candidate" ] || return 2
                same_image="$candidate"
                same_original="$found_id"
            fi
            continue
        fi
        # Another SHA counts only when that cleanup completed. Differing images refuse.
        if [ "$dry" != false ] || [ "$outcome" != completed ]; then continue; fi
        [[ "$candidate" =~ ^sha256:[0-9a-f]{64}$ ]] || return 2
        mtime="$(stat -c %Y -- "$file" 2>/dev/null)" || return 2
        opid="$(printf '%s' "$record" | jq -r .operationId)"
        if [ -n "$cross_image" ] && [ "$cross_image" != "$candidate" ]; then cross_conflict=1; fi
        if [ -z "$cross_image" ] || [ "$cross_image" = "$candidate" ]; then
            # Newest mtime, then operation id, when the image agrees.
            if [ -z "$cross_image" ] || [ "$mtime" -gt "$cross_mtime" ] || { [ "$mtime" -eq "$cross_mtime" ] && [ "$opid" \> "$cross_op" ]; }; then
                cross_image="$candidate"
                cross_original="$found_id"
                cross_mtime="$mtime"
                cross_op="$opid"
            fi
        fi
    done
    if [ -n "$same_image" ]; then
        candidate="$same_image"
        found_id="$same_original"
    elif [ "$cross_conflict" = 1 ]; then
        # Audit treats a historical image disagreement as unpinned. Cleanup does not.
        if [ "$audit" = true ]; then
            C994_LOOKUP=conflict
            C994_IMAGE=''
            C994_ORIGINAL=''
            return 0
        fi
        return 2
    elif [ -n "$cross_image" ]; then
        candidate="$cross_image"
        found_id="$cross_original"
    else
        candidate=''
        found_id=''
    fi
    if [ -n "$candidate" ]; then
        inspected="$(docker image inspect -f '{{.Id}}' "$candidate" 2>/dev/null || true)"
        if [ "$inspected" != "$candidate" ]; then
            C994_LOOKUP=image-absent
            C994_IMAGE=''
            C994_ORIGINAL=''
            return 0
        fi
        C994_IMAGE="$candidate"
        C994_ORIGINAL="$found_id"
        C994_LOOKUP=bound
        return 0
    fi
    # A settled matching receipt with no image refuses on the audit lookup only.
    # Container cleanup keeps an empty image for an absent temp. No receipt,
    # and a receipt for a different retirement, stays unpinned.
    if [ "$audit" = true ] && [ "$saw_empty" = 1 ]; then return 2; fi
    C994_LOOKUP=unpinned
    C994_IMAGE=''
    C994_ORIGINAL=''
}

c994_exact_absent() {
    local id="$1" raw code=0
    raw="$(docker inspect "$id" 2>&1)" || code=$?
    [ "$code" = 1 ] && [[ "${raw,,}" == *'no such object'* ]] || return 2
}

case_retire_temp_containers() {
    require_lane host
    [[ "$SHA" =~ ^[0-9a-f]{40}$ ]] && [[ "$RUN" =~ ^[a-z0-9]{1,64}$ ]] && \
    [[ "${C994_OPERATION:-}" =~ ^c994[0-9a-f]{32}$ ]] && [ "${C994_VERSION:-}" = 1 ] && \
    [ "${C994_PROJECT:-}" = "$TEMP_PROJECT" ] && \
    [[ "${C994_PROJECT_ID:-}" =~ ^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$ ]] && \
    [[ "${C994_RETIRED_AT:-}" =~ ^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]{1,9})?(Z|[+-][0-9]{2}:[0-9]{2})$ ]] \
        || c994_refuse TempContainerContextInvalid
    case "${C994_DRY_RUN:-}" in 0|1) ;; *) c994_refuse TempContainerContextInvalid ;; esac
    c1008_lock
    C994_STAMP="$(date -u -d "$C994_RETIRED_AT" +%Y-%m-%dT%H:%M:%S.%NZ 2>/dev/null)" || c994_refuse TempContainerContextInvalid
    C994_RECEIPT="$SERVER2_ROOT/temp-container-retirement/$C994_OPERATION.json"
    [ ! -L "$SERVER2_ROOT/temp-container-retirement" ] || c994_refuse TempContainerReceiptUnavailable
    mkdir -p "$SERVER2_ROOT/temp-container-retirement" || c994_refuse TempContainerReceiptUnavailable
    [ "$(sudo -n readlink -e -- "$SERVER2_ROOT/temp-container-retirement" 2>/dev/null)" = "$SERVER2_ROOT/temp-container-retirement" ] || c994_refuse TempContainerReceiptUnavailable
    [ ! -e "$C994_RECEIPT" ] && [ ! -L "$C994_RECEIPT" ] || c994_refuse TempContainerContextInvalid
    C994_RECORD="$(jq -cn --arg sha "$SHA" --arg run "$RUN" --arg op "$C994_OPERATION" --arg project "$TEMP_PROJECT" --arg id "$C994_PROJECT_ID" --arg stamp "$C994_STAMP" \
      --argjson dry "$([ "$C994_DRY_RUN" = 1 ] && echo true || echo false)" \
      '{schema:1,sourceSha:$sha,runId:$run,operationId:$op,project:$project,projectId:$id,retiredAt:$stamp,dryRun:$dry,
        temp:null,main:null,tasks:null,candidates:[],image:"",removals:[],finalCensus:null,refusal:null,outcome:"pending"}')"
    c994_save || c994_refuse TempContainerReceiptUnavailable
    C994_READY=1
    c994_status_proof
    C1008_PROJECT="$TEMP_PROJECT"
    if [ -s "$SERVER2_TEMP_ENV" ]; then RUNNER_GROK_STORE_DIR="$(sed -n 's/^RUNNER_GROK_STORE_DIR=//p' "$SERVER2_TEMP_ENV" | head -n 1)"; fi
    local model census owned volumes='{}' name facts id current expected image count gen_count
    census="$(c1008_container_census)" || c994_refuse TempContainerCensusUnavailable
    owned="$(printf '%s' "$census" | jq -c --arg project "$TEMP_PROJECT" '[.[]|select(.Config.Labels["com.docker.compose.project"]==$project)]')"
    printf '%s' "$owned" | jq -e 'all(.[]; .Config.Labels["com.docker.compose.service"]=="session-runner" or
      .Config.Labels["com.docker.compose.service"]=="state-init") and
      ([.[]|select(.Config.Labels["com.docker.compose.service"]=="session-runner")]|length)<=1' >/dev/null || c994_refuse TempContainerOwnershipUnknown
    if printf '%s' "$owned" | jq -e 'any(.[]; .State.Running==true and .State.Status=="running")' >/dev/null; then c994_refuse TempContainerStillRunning; fi
    printf '%s' "$owned" | jq -e 'all(.[]; .State.Running==false and .State.Status=="exited")' >/dev/null || c994_refuse TempContainerStateUnknown
    model="$(c1609_temp_topology_model "$owned")" || c994_refuse RecycleComposeMismatch
    for name in work runner-state runner-tmp dind-data; do
        facts="$(c1008_volume "${TEMP_PROJECT}_$name")" || c994_refuse RecycleVolumeIdentityMismatch
        c1008_private_identity "$facts" "${TEMP_PROJECT}_$name" "$TEMP_PROJECT" "$name" || c994_refuse RecycleVolumeIdentityMismatch
        volumes="$(printf '%s' "$volumes" | jq -c --arg name "${TEMP_PROJECT}_$name" --argjson facts "$facts" '.[$name]=$facts')"
    done
    volumes="$(printf '%s' "$volumes" | jq -c --argjson caches "$(c1008_cache_preservation)" '. + $caches')" || c994_refuse RecycleVolumeIdentityMismatch
    c1008_owned_mounts "$owned" "$model" "$volumes"; owned="$C1008_OWNED"
    # Best-effort history can enrich diagnostics but cannot admit/refuse cleanup.
    # The actual candidate's image is observed and pinned until its exact rm.
    read -r C994_IMAGE C994_ORIGINAL < <(c994_lookup_image >/dev/null 2>&1 && printf '%s %s\n' "${C994_IMAGE:-}" "${C994_ORIGINAL:-}") \
        || { C994_IMAGE=''; C994_ORIGINAL=''; }
    image="$(printf '%s' "$owned" | jq -r '[.[]|select(.Config.Labels["com.docker.compose.service"]=="session-runner")][0].Image // empty')"
    if [ -n "$image" ]; then
        [[ "$image" =~ ^sha256:[0-9a-f]{64}$ ]] || c994_refuse TempContainerStateUnknown
        # Historical cleanup image is provenance. The live container image is the
        # candidate. A disagreement does not refuse container removal.
        if [ -n "${C994_IMAGE:-}" ] && [ "$C994_IMAGE" != "$image" ]; then
            printf 'C994_IMAGE_HISTORICAL reason=observed-container-image\n'
        fi
    else image="${C994_IMAGE:-}"; fi
    C994_RECORD="$(jq -cn --arg sha "$SHA" --arg run "$RUN" --arg op "$C994_OPERATION" --arg project "$TEMP_PROJECT" \
      --arg id "$C994_PROJECT_ID" --arg stamp "$C994_STAMP" --arg image "$image" --arg original "${C994_ORIGINAL:-}" \
      --argjson dry "$([ "$C994_DRY_RUN" = 1 ] && echo true || echo false)" --argjson owned "$owned" \
      --argjson temp "$C994_TEMP" --argjson main "$C994_MAIN" --argjson tasks "$C994_TASKS" \
      '{schema:1,sourceSha:$sha,runId:$run,operationId:$op,project:$project,projectId:$id,retiredAt:$stamp,dryRun:$dry,
        temp:$temp,main:$main,tasks:$tasks,candidates:$owned,image:$image,removals:[],finalCensus:null,refusal:null,outcome:"pending"}
        + if $original!="" then {originalCleanupOperationId:$original} else {} end')"
    [ ! -L "$SERVER2_ROOT/temp-container-retirement" ] || c994_refuse TempContainerReceiptUnavailable
    mkdir -p "$SERVER2_ROOT/temp-container-retirement" || c994_refuse TempContainerReceiptUnavailable
    [ "$(sudo -n readlink -e -- "$SERVER2_ROOT/temp-container-retirement" 2>/dev/null)" = "$SERVER2_ROOT/temp-container-retirement" ] || c994_refuse TempContainerReceiptUnavailable
    c994_save || c994_refuse TempContainerReceiptUnavailable
    C994_ACTIVE=1
    if [ "$C994_DRY_RUN" = 1 ]; then
        printf '%s' "$owned" | jq -r '.[].Id|"C994_PREVIEW container="+.'
        for name in work runner-tmp dind-data runner-state; do printf 'C994_PREVIEW volume=%s_%s\n' "$TEMP_PROJECT" "$name"; done
        C994_RECORD="$(printf '%s' "$C994_RECORD" | jq -c '.outcome="preview"')"
        c994_save || c994_refuse TempContainerReceiptUnavailable
        c994_summary; write_result true '' 0
    fi
    while IFS= read -r id; do
        [ -n "$id" ] || continue
        c994_status_proof
        current="$(c1008_container_census)" || c994_refuse TempContainerCensusUnavailable
        current="$(printf '%s' "$current" | jq -c --arg project "$TEMP_PROJECT" '[.[]|select(.Config.Labels["com.docker.compose.project"]==$project)]')"
        c1008_owned_mounts "$current" "$model" "$volumes"; current="$C1008_OWNED"
        expected="$(printf '%s' "$owned" | jq -Sc --argjson record "$C994_RECORD" '[.[]|. as $c|select(all($record.removals[]; .id!=$c.Id or .outcome!="removed"))]|map(.Mounts|=sort_by(.Destination))|sort_by(.Id)')"
        [ "$(printf '%s' "$current" | jq -Sc 'map(.Mounts|=sort_by(.Destination))|sort_by(.Id)')" = "$expected" ] || c994_refuse TempContainerChanged
        # Re-read every retained generation immediately before effect.
        for name in work runner-state runner-tmp dind-data; do
            facts="$(c1008_volume "${TEMP_PROJECT}_$name")" || c994_refuse RecycleVolumeIdentityMismatch
            [ "$(printf '%s' "$facts" | jq -Sc .)" = "$(printf '%s' "$volumes" | jq -Sc --arg name "${TEMP_PROJECT}_$name" '.[$name]')" ] || c994_refuse RecycleVolumeIdentityMismatch
        done
        C994_RECORD="$(printf '%s' "$C994_RECORD" | jq -c --arg id "$id" '.removals += [{id:$id,outcome:"intent"}]')"
        c994_save || c994_refuse TempContainerReceiptUnavailable
        docker rm -- "$id" >/dev/null 2>&1 || c994_refuse TempContainerRemoveFailed
        c994_exact_absent "$id" || c994_refuse TempContainerAbsenceUnknown
        current="$(c1008_container_census)" || c994_refuse TempContainerCensusUnavailable
        printf '%s' "$current" | jq -e --arg id "$id" 'all(.[]; .Id!=$id)' >/dev/null || c994_refuse TempContainerRemoveFailed
        C994_RECORD="$(printf '%s' "$C994_RECORD" | jq -c --arg id "$id" '(.removals[]|select(.id==$id)).outcome="removed"')"
        c994_save || c994_refuse TempContainerReceiptUnavailable
    done < <(printf '%s' "$owned" | jq -r '.[].Id')
    c994_status_proof
    current="$(c1008_container_census)" || c994_refuse TempContainerCensusUnavailable
    current="$(printf '%s' "$current" | jq -c --arg project "$TEMP_PROJECT" '[.[]|select(.Config.Labels["com.docker.compose.project"]==$project)]')"
    [ "$current" = '[]' ] || c994_refuse TempContainersRemain
    C994_RECORD="$(printf '%s' "$C994_RECORD" | jq -c '.finalCensus=[]|.outcome="completed"')"
    c994_save || c994_refuse TempContainerReceiptUnavailable
    c994_summary; write_result true '' 0
}

# CARD-1607. Lists private origins into the case evidence directory. It does not
# write the recycle journal and does not remove a volume. An unpinned preview
# writes an empty list so the existing unpinned preview still skips the audit.
case_retire_temp_inventory() {
    require_lane host
    if [ -n "${C1008_AUDIT_MODE:-}" ] || [ -n "${C1008_HOST_PROOF:-}" ]; then
        write_result false RecycleContextInvalid 2
    fi
    [[ "${C1008_OPERATION:-}" =~ ^c1008[0-9a-f]{32}$ ]] && \
    [[ "${C1008_PROJECT_ID:-}" =~ ^[0-9a-f-]{36}$ ]] && [ "${C1008_CONTEXT:-}" = default ] \
        || write_result false RecycleContextInvalid 2
    C1008_PROJECT="$TEMP_PROJECT"
    C994_PROJECT_ID="$C1008_PROJECT_ID"
    C994_STAMP="$(date -u -d "${C590_TEMP_RETIRED_AT:-}" +%Y-%m-%dT%H:%M:%S.%NZ 2>/dev/null)" \
        || write_result false RecycleGitAuditUnknown 2
    c1609_load_retirement
    local image='' out='' code=0 detail=''
    declare -F c1609_resolve_current_audit >/dev/null || write_result false RecycleGitAuditUnknown 2
    image="$(c1609_resolve_current_audit)" || write_result false 'RecycleGitAuditUnknown reason=current-tooling-unavailable' 2
    C1008_RECORD="$(jq -cn --arg image "$image" '{image:$image}')" || write_result false RecycleGitAuditUnknown 2
    out="$(c1008_audit_readonly inventory)" || code=$?
    if [ "$code" != 0 ]; then
        detail="$(c1609_audit_failure_detail <<< "$out")"
        case "$code" in
            3) write_result false "RecycleUnpublishedWork $detail" 2 ;;
            4) write_result false "RecycleWorktreeDirty $detail" 2 ;;
            *) write_result false "RecycleGitAuditUnknown $detail" 2 ;;
        esac
    fi
    printf '%s\n' "$out" | grep '^C1008_PRIVATE_ORIGIN ' > "$CASE_DIR/private-origins.txt" || true
    c1609_export_trusted_origins "$CASE_DIR/private-origins.txt" "$CASE_DIR/trusted-origins.json" \
        || write_result false 'RecycleGitAuditUnknown reason=unapproved-origin' 2
    printf '%s\n' "$out"
    write_result true '' 0
}

case_retire_temp_runner() {
    require_lane host
    # An empty temp.env is not a content refusal. Keep a store dir already set.
    if [ -s "$SERVER2_TEMP_ENV" ]; then
        RUNNER_GROK_STORE_DIR="$(sed -n 's/^RUNNER_GROK_STORE_DIR=//p' "$SERVER2_TEMP_ENV" | head -n 1)"
    fi
    c1008_recycle "$TEMP_PROJECT"
    printf 'down retiredAt=%s\n' "$C590_TEMP_RETIRED_AT" > "$CASE_DIR/temp-down.txt"
    write_result true '' 0
}

case_custody_containment() {
    # CARD-0604 V-28 (cgroup v1 half). The SAME four measurements the Docker Desktop harness runs
    # on cgroup v2 (CP-14), executed inside the persistent runner on server2, which is kernel 4.15
    # and therefore the freezer+SIGKILL path. Both versions must pass before the backend is
    # trusted: the two code paths in the helpers are genuinely different, so measuring one says
    # nothing about the other.
    #
    # Run as uid 1654 through `docker exec -u 1654`, which is exactly how a pty-host reaches the
    # helpers. Running it as root would measure a mechanism nobody uses.
    require_lane host
    local container
    container="$(runner_container)"
    if [ -z "$container" ]; then
        write_result false RunnerNotRunning 2
    fi

    # The runner must advertise the Linux backend before anything below is worth measuring, and
    # must never advertise the Windows one.
    docker exec -u 1654 "$container" curl -fsS http://127.0.0.1:8080/capabilities \
        > "$CASE_DIR/capabilities.json" 2>&1 || write_result false CapabilitiesUnavailable 2
    if ! grep -q 'linux-cgroup-v1' "$CASE_DIR/capabilities.json"; then
        write_result false CustodyNotAdvertised 2
    fi
    if grep -q 'windows-job-v1' "$CASE_DIR/capabilities.json"; then
        write_result false WindowsBackendAdvertisedOnLinux 2
    fi

    # Root-owned helpers, 0440 sudoers, and a grant of exactly the two commands.
    docker exec -u 1654 "$container" sh -c \
        'stat -c %U:%G:%a /usr/local/bin/antiphon-custody-enter /usr/local/bin/antiphon-custody-kill /etc/sudoers.d/antiphon-custody; sudo -n -l' \
        > "$CASE_DIR/custody-grant.txt" 2>&1 || write_result false CustodyGrantUnavailable 2
    if ! grep -q 'root:root:755' "$CASE_DIR/custody-grant.txt" || ! grep -q 'root:root:440' "$CASE_DIR/custody-grant.txt"; then
        write_result false CustodyHelpersNotRootOwned 2
    fi

    docker exec -u 1654 "$container" /usr/local/bin/antiphon-custody-containment-probe \
        > "$CASE_DIR/containment.txt" 2>&1 || write_result false ContainmentFailed 2
    if ! grep -q 'containment=ok' "$CASE_DIR/containment.txt"; then
        write_result false ContainmentFailed 2
    fi
    if ! grep -q 'cgroup_version=v1' "$CASE_DIR/containment.txt"; then
        # server2 is kernel 4.15. A v2 reading here means this case measured the wrong half and
        # the v1 freezer path is still unmeasured.
        write_result false ExpectedCgroupV1 2
    fi

    # Nothing is left behind: a surviving cgroup fails the next execution's "exists and is empty"
    # precondition for a reason nobody would be able to see.
    docker exec -u 1654 "$container" bash -c '
source /usr/local/lib/antiphon-custody-common.sh || exit 1
ns="$(custody_read_namespace)" || exit 1
custody_count_execution_trees /sys/fs/cgroup/pids/antiphon-custody "$ns" || exit 1
printf "controller=freezer\n"
custody_count_execution_trees /sys/fs/cgroup/freezer/antiphon-custody "$ns" || exit 1
' > "$CASE_DIR/custody-residue.txt" 2>&1 || write_result false CustodyResidue 2
    if ! grep -q '^status=ok$' "$CASE_DIR/custody-residue.txt"; then
        write_result false CustodyResidue 2
    fi
    if ! grep -q '^current=0$' "$CASE_DIR/custody-residue.txt"; then
        write_result false CustodyResidue 2
    fi
    if grep -qE '^(current|foreign|legacy)=[1-9]' "$CASE_DIR/custody-residue.txt"; then
        write_result false CustodyResidue 2
    fi
    write_result true '' 0
}

case_nested_residue() {
    # V-20: after a run, nothing of c604<run> survives on the nested daemon, and nothing of it
    # ever appeared on the HOST daemon. Host lane, because only it can see the host daemon.
    require_lane host
    local container
    container="$(runner_container)"
    if [ -z "$container" ]; then
        write_result false RunnerNotRunning 2
    fi
    docker ps -a --format '{{.Names}}' | grep -E "c604${RUN}|c604-${RUN}" > "$CASE_DIR/host-residue.txt" || true
    docker volume ls --format '{{.Name}}' | grep -E "c604${RUN}" >> "$CASE_DIR/host-residue.txt" || true
    docker network ls --format '{{.Name}}' | grep -E "c604${RUN}" >> "$CASE_DIR/host-residue.txt" || true
    if [ -s "$CASE_DIR/host-residue.txt" ]; then
        write_result false HostResidue 2
    fi
    docker exec "$container" sh -c "docker ps -a --format '{{.Names}}'; docker volume ls --format '{{.Name}}'; docker network ls --format '{{.Name}}'" \
        > "$CASE_DIR/nested-all.txt" 2>&1 || write_result false NestedDaemonUnavailable 2
    grep -E "c604${RUN}" "$CASE_DIR/nested-all.txt" > "$CASE_DIR/nested-residue.txt" || true
    if [ -s "$CASE_DIR/nested-residue.txt" ]; then
        write_result false NestedResidue 2
    fi
    docker exec "$container" curl -fsS http://127.0.0.1:8080/health > "$CASE_DIR/health.txt" \
        || write_result false RunnerUnhealthy 2
    write_result true '' 0
}

case_persistent_restart() {
    # V-21: stop then up keeps the container name, brings the nested daemon back with its images,
    # and re-registers with the SAME runnerStoreId. A changed or lost store id is a refusal: it
    # would break every open verification execution bound to it.
    require_lane host
    local container before_store after_store before_images
    container="$(runner_container)"
    if [ -z "$container" ]; then
        write_result false RunnerNotRunning 2
    fi
    printf '%s\n' "$container" > "$CASE_DIR/container-before.txt"
    before_store="$(docker exec "$container" cat /state/runner-store-id 2>/dev/null | tr -d '[:space:]' || true)"
    if [ -z "$before_store" ]; then
        write_result false LostNestedStore 2
    fi
    printf '%s\n' "$before_store" > "$CASE_DIR/store-id-before.txt"
    before_images="$(docker exec "$container" docker images -q | sort | tr -d '[:space:]')"

    # CARD-0631: the runner now requires the identity mount. A runner deployed before that mount
    # existed would stop here and then fail both the start and the recovery below, so the file is
    # ensured (created when missing, refused when unusable) while the old runner is still up.
    ensure_runner_git_identity
    ensure_runner_codex_home
    ensure_runner_github_token_dir

    compose_host stop >> "$CASE_DIR/command.log" 2>&1 || write_result false StopFailed 2
    if ! compose_host up -d --no-build >> "$CASE_DIR/command.log" 2>&1; then
        # A red row must never be what takes the standing runner down: this case deliberately
        # stopped it, so it owns bringing it back before it refuses.
        compose_host up -d --no-build >> "$CASE_DIR/command.log" 2>&1 || true
        write_result false RestartFailed 2
    fi

    local i after_container
    for i in $(seq 1 60); do
        after_container="$(runner_container)"
        if [ -n "$after_container" ] && docker exec "$after_container" curl -fsS http://127.0.0.1:8080/health >/dev/null 2>&1; then
            break
        fi
        sleep 5
    done
    if [ -z "$after_container" ]; then
        write_result false RunnerNotStarted 2
    fi
    printf '%s\n' "$after_container" > "$CASE_DIR/container-after.txt"
    if [ "$after_container" != "$container" ]; then
        write_result false ContainerNameChanged 2
    fi
    if ! docker exec "$after_container" curl -fsS http://127.0.0.1:8080/health > "$CASE_DIR/health.txt" 2>&1; then
        write_result false RunnerUnhealthy 2
    fi
    if ! docker exec "$after_container" docker info >/dev/null 2>&1; then
        write_result false NestedDaemonUnavailable 2
    fi
    if [ "$(docker exec "$after_container" docker images -q | sort | tr -d '[:space:]')" != "$before_images" ]; then
        write_result false NestedImagesLost 2
    fi
    after_store="$(docker exec "$after_container" cat /state/runner-store-id 2>/dev/null | tr -d '[:space:]' || true)"
    printf '%s\n' "$after_store" > "$CASE_DIR/store-id-after.txt"
    if [ -z "$after_store" ]; then
        write_result false LostNestedStore 2
    fi
    if [ "$after_store" != "$before_store" ]; then
        write_result false ChangedStoreId 2
    fi
    curl -fsS "${C604_SERVER_ORIGIN:?}/api/session-runners/server2/status" > "$CASE_DIR/status.json" 2>&1 || true
    write_result true '' 0
}

case_receipt() {
    local which="$1"
    # Cut names reach the fixture and record whether serve stays up. A process that
    # prints serve and exits did not arm a cut. Stock names are refused the same way
    # until the receipt controller posts through the real queue; they still publish
    # the fixture serve log rather than RealCasePending.
    build_image delivery-fixture "$CHECKOUT/docker/tests/Dockerfile" "$CHECKOUT" delivery-fixture || write_result false FixtureBuildFailed 2
    set +e
    docker run --rm --entrypoint dotnet "$(tag delivery-fixture)" /fixture/Antiphon.DockerStack.Fixture.dll serve \
        > "$CASE_DIR/serve.txt" 2>&1
    local code=$?
    set -e
    printf 'serve-exit=%s\n' "$code" >> "$CASE_DIR/serve.txt"
    if [ "$which" != "stock-idle" ] && [ "$which" != "stock-busy" ]; then
        write_result false FixtureServeExited 2
    fi
    write_result false ReceiptFlowNotArmed 2
}

case_throwaway() {
    require_lane nested
    if [ -f /work/test-evidence/current.env ]; then
        # shellcheck disable=SC1091
        . /work/test-evidence/current.env
    fi
    local item code
    # CARD-0604 S3/D-13: the nested roster. Every item is a nested-lane case; the host-lane
    # cases (deploy, residue, restart, handoff) are never reachable from inside a session.
    local -a items=(
        child-server-image-payload
        child-runner-image-payload
        deployment-state
        client-lint
        client-tests
        messaging-tests
        dotnet-filter
        git-credential-smoke
        session-result-export-and-child-cleanup
    )
    for item in "${items[@]}"; do
        echo "THROW $item"
        C590_CASE="$item" C590_REEXEC=1 C590_SHA="$SHA" C590_RUN="$RUN" C590_CHECKOUT="$CHECKOUT" \
        C604_BRANCH="$BRANCH" \
            bash "$CHECKOUT/scripts/c590-remote.sh" || code=$?
        echo "THROW $item exit ${code:-0}"
        if [ "${code:-0}" -ne 0 ]; then
            write_result false "ThrowawayFailed $item" 2
        fi
        code=0
    done
    write_result true '' 0
}

trap 'ec=$?; c849_seed_cleanup; if [ "$WROTE" != 1 ] && [ "$ec" != 0 ]; then write_result false "UnhandledExit $ec" "$ec"; fi' EXIT

detect_lane > /dev/null
# Preview intercepts before generic checkout, recursive ownership or boot setup.
# CARD-1338. c1008_recycle returns from this intercept, so the temp store has to be
# loaded here. case_retire_temp_runner reads the same file only on the apply path.
if [ "${C1008_CONTEXT:-}" = default ] && [ "${C1008_DRY_RUN:-0}" = 1 ]; then
    require_lane host
    c849_evidence_dir
    case "$CASE" in
        deploy-parent) c1008_recycle "$HOST_PROJECT" ;;
        retire-temp-runner)
            if [ -s "$SERVER2_TEMP_ENV" ]; then
                RUNNER_GROK_STORE_DIR="$(sed -n 's/^RUNNER_GROK_STORE_DIR=//p' "$SERVER2_TEMP_ENV" | head -n 1)"
            fi
            c1008_recycle "$TEMP_PROJECT"
            ;;
        retire-temp-inventory) case_retire_temp_inventory ;;
        *) write_result false RecycleContextInvalid 2 ;;
    esac
fi
case "$CASE" in
    retire-temp-containers|deploy-temp-runner-settings) c849_evidence_dir ;;
    deploy-parent|retire-temp-runner|retire-temp-inventory)
        if [ "${C1008_CONTEXT:-}" = default ]; then c849_evidence_dir; else ensure_dirs; fi
        ;;
    runner-cache-inventory|runner-cache-fixture|runner-cache-seed|runner-cache-reset|verify-runner-caches|verify-runner-caches-retired|runner-cache-prune-preview|runner-cache-prune)
        # The cache lane is host-only and must never invoke ensure_dirs: it recursively chowns
        # /work and the server2 root, which may contain live runner state and recovery data.
        if [ "$LANE" != host ]; then printf 'DIAGNOSIS=WrongLane\n'; exit 2; fi
        if [[ ! "$RUN" =~ ^[a-z0-9]{1,64}$ ]] || [[ ! "$SHA" =~ ^[0-9a-f]{40}$ ]]; then
            printf 'DIAGNOSIS=CacheManifestInvalid\n'; exit 2
        fi
        case "${C590_COLD_SEED:-0}" in 0|1) ;; *) printf 'DIAGNOSIS=CacheColdModeInvalid\n'; exit 2 ;; esac
        if [ "${C590_COLD_SEED:-0}" = 1 ] && [ "$CASE" != runner-cache-seed ]; then
            printf 'DIAGNOSIS=CacheColdModeInvalid\n'; exit 2
        fi
        c849_evidence_dir
        ;;
    *) ensure_dirs ;;
esac
printf '%s\n' "$LANE" > "$CASE_DIR/lane.txt"
if [ "${C590_REEXEC:-}" != "1" ] && [[ "$CASE" != runner-cache-* ]] \
    && [[ "$CASE" != verify-runner-caches* ]] && [ "${C1008_CONTEXT:-}" != default ] \
    && [ "$CASE" != retire-temp-containers ] && [ "$CASE" != deploy-temp-runner-settings ]; then
    ensure_checkout
    export C590_REEXEC=1
    exec bash "$CHECKOUT/scripts/c590-remote.sh"
fi

case "$CASE" in
    baseline-build-failure) case_baseline ;;
    server-image-payload) case_server_payload ;;
    runner-image-payload) case_runner_payload ;;
    testing-runner-payload) case_testing_payload ;;
    child-server-image-payload) case_child_server ;;
    child-runner-image-payload) case_child_runner ;;
    test-image-context-and-tools) case_test_image ;;
    receipt-runner-image-payload) case_receipt_runner ;;
    fixture-image-payload) case_fixture_image ;;
    deployment-state) case_deployment_state ;;
    client-lint) case_client_lint_body ;;
    client-tests) case_client_tests_body ;;
    messaging-tests) case_messaging ;;
    dotnet-filter) case_dotnet ;;
    session-denied-socket) case_denied_socket ;;
    session-result-export-and-child-cleanup) case_cleanup ;;
    interrupted-export-cleanup) case_interrupted ;;
    runtime-context-engine) context_probe "$CHECKOUT/.dockerignore" runtime-probe server/Program.cs ;;
    test-context-engine) context_probe "$CHECKOUT/docker/tests/Dockerfile.dockerignore" test-probe tests/Shared/TestClassificationMetadata.cs ;;
    server2-independent-handoff) case_handoff ;;
    deploy-parent) case_deploy_parent ;;
    deploy-temp-runner|deploy-temp-runner-settings) case_deploy_temp_runner ;;
    retire-temp-containers) case_retire_temp_containers ;;
    retire-temp-inventory) case_retire_temp_inventory ;;
    retire-temp-runner) case_retire_temp_runner ;;
    runner-cache-seed) c849_seed ;;
    runner-cache-reset) c849_reset ;;
    runner-cache-inventory) case_runner_cache_inventory ;;
    runner-cache-prune-preview) c849_preview ;;
    runner-cache-prune) c849_prune ;;
    runner-cache-fixture) c849_fixture ;;
    verify-runner-caches) case_verify_runner_caches ;;
    verify-runner-caches-retired) case_verify_runner_caches_retired ;;
    custody-containment) case_custody_containment ;;
    nested-residue) case_nested_residue ;;
    persistent-restart) case_persistent_restart ;;
    git-credential-smoke) case_git_smoke ;;
    throwaway-all) case_throwaway ;;
    stock-idle|stock-busy|insert-refused|insert-committed-idle|insert-committed-busy|attempt-committed|body-before-enter|recipient-before-ingestion|transcript-save-fails-release|transcript-save-fails-restart|receipt-before-verdict|response-before-client|receipt-before-manifest|changed-generation|failure-summary)
        case_receipt "$CASE" ;;
    *)
        write_result false "RealCasePending $CASE" 2 ;;
esac
