#!/usr/bin/env bash
# CARD-0604 D-3: fail-together entrypoint for the persistent server2 session runner.
# tini is pid 1 (init: true). This script runs as root, starts the nested dockerd, then
# runs the session runner as uid/gid 1654 with the nested socket group 1656. Either child
# dying takes the container down; restart: unless-stopped brings both back.
# ASCII only. No secret is ever printed or hashed.
set -euo pipefail

DEPLOY_KEY_SOURCE="${ANTIPHON_DEPLOY_KEY_SOURCE:-/run/secrets/antiphon-deploy-key}"
PHONE_HOME_SECRET_SOURCE="${ANTIPHON_PHONE_HOME_SECRET_SOURCE:-/run/secrets/phone-home}"
RUNTIME_DIR=/run/antiphon
DEPLOY_KEY_TARGET="$RUNTIME_DIR/deploy-key"
PHONE_HOME_SECRET_TARGET="$RUNTIME_DIR/phone-home"
CLAUDE_OAUTH_TOKEN_SOURCE="$RUNTIME_DIR/claude-oauth-token"
GIT_IDENTITY_SOURCE="$RUNTIME_DIR/gitconfig"
APP_UID=1654
APP_GID=1654
NESTED_SOCKET_GID=1656
CUSTODY_ROOT=antiphon-custody
DOCKERD_LOG_DIR="${ANTIPHON_DOCKERD_LOG_DIR:-/state/logs}"
DOCKERD_LOG="$DOCKERD_LOG_DIR/dockerd.log"
DOCKERD_WAIT_SECONDS=30

refuse() {
  echo "C604_ENTRYPOINT_REFUSED $1" >&2
  exit 3
}

# CARD-1174. This container's user is root, so docker exec without -u runs codex as root
# and leaves root-owned names under the app-owned /state/codex/tmp. Give that directory
# to uid 1654 before the runner starts. This directory only: not the rest of the Codex
# home and not any other path under /state. A missing directory is skipped (the harness
# and the base image do not mount this home). A symlink at this path is refused rather
# than followed.
# The runtime base is Debian bookworm (mcr.microsoft.com/dotnet/aspnet:9.0). Its chown
# is GNU coreutils 9.1, not busybox. Recursive no-follow chown is fts with FTS_PHYSICAL
# and FTS_CWDFD: directories are opened with openat and O_NOFOLLOW, and the ownership
# change is lchownat on that directory fd. It never follows a symlink it meets and does
# not chdir through an app-controlled name. -h keeps a late swap of the top component
# to changing the link only (coreutils also forces that for -R -P; -h states it).
heal_codex_tmp() {
  codex_tmp=/state/codex/tmp
  if [ -L "$codex_tmp" ]; then
    return 1
  fi
  if [ ! -d "$codex_tmp" ]; then
    return 0
  fi
  # A name that vanishes during the walk makes the command below exit non-zero.
  # There is no separate status for that race, so the vanished-entry failure is
  # ignored and a normal tree still boots. The checks above still refuse a
  # symlink and skip a missing directory.
  chown -R -h "$APP_UID:$APP_GID" -- "$codex_tmp" || true
}

# --- step 1: root and privileged ------------------------------------------------------
if [ "$(id -u)" -ne 0 ]; then
  refuse NotRoot
fi

cap_eff="$(awk '/^CapEff:/ { print $2 }' /proc/self/status)"
if [ -z "$cap_eff" ]; then
  refuse NotPrivileged
fi
# CAP_SYS_ADMIN is bit 21. A non-privileged container never holds it, and dockerd cannot
# run without it, so its absence is the privileged check.
if [ "$(( 0x$cap_eff & (1 << 21) ))" -eq 0 ]; then
  refuse NotPrivileged
fi

# --- step 2: credential materialisation (D-8) -----------------------------------------
if [ ! -f "$DEPLOY_KEY_SOURCE" ] || [ ! -s "$DEPLOY_KEY_SOURCE" ]; then
  refuse DeployKeyMissing
fi
if [ ! -f "$PHONE_HOME_SECRET_SOURCE" ] || [ ! -s "$PHONE_HOME_SECRET_SOURCE" ]; then
  refuse PhoneHomeSecretMissing
fi

mkdir -p "$RUNTIME_DIR"
chmod 0700 "$RUNTIME_DIR"
chown "$APP_UID:$APP_GID" "$RUNTIME_DIR"
install -m 0400 -o "$APP_UID" -g "$APP_GID" "$DEPLOY_KEY_SOURCE" "$DEPLOY_KEY_TARGET"
# CARD-0604 D-1. The compose secret file is mounted with the HOST owner's uid (1000) at 0600, so
# uid 1654 cannot open it: the runner registered zero times in 304 attempts, each one an
# UnauthorizedAccessException reading /run/secrets/phone-home, while the container stayed
# "healthy". The secret is staged onto the same tmpfs as the deploy key, owned by the app uid,
# and the runner is pointed at the staged copy. It is never printed and never hashed.
install -m 0400 -o "$APP_UID" -g "$APP_GID" "$PHONE_HOME_SECRET_SOURCE" "$PHONE_HOME_SECRET_TARGET"
export PhoneHome__SecretPath="$PHONE_HOME_SECRET_TARGET"
# Staged is not the same as readable: prove the app uid can actually open it before dockerd is
# started, so an ownership regression refuses here instead of looping forever behind /health.
if ! setpriv --reuid="$APP_UID" --regid="$APP_GID" --clear-groups \
     /bin/sh -c 'head -c 1 "$1" >/dev/null 2>&1' antiphon-probe "$PHONE_HOME_SECRET_TARGET"; then
  refuse PhoneHomeSecretUnreadable
fi

# --- step 2b: the runner's git identity (CARD-0631 D-9, amended) ----------------------
# Not baked into the image: deploy-parent keeps it as a file on server2 and compose mounts it
# read-only here. GIT_CONFIG_GLOBAL, not an [include] from /etc/gitconfig: global outranks the
# system file, and it REPLACES ~/.gitconfig and the XDG file, so no identity left in a home
# directory or a volume can shadow the mounted one. Only a repository's own config outranks it,
# and deploy-parent removes an identity it finds there. Missing, empty or incomplete refuses:
# a runner that cannot commit would only fail later, inside a task. Non-secret.
if [ ! -f "$GIT_IDENTITY_SOURCE" ] || [ ! -s "$GIT_IDENTITY_SOURCE" ]; then
  refuse GitIdentityMissing
fi
if ! setpriv --reuid="$APP_UID" --regid="$APP_GID" --clear-groups \
     /bin/sh -c 'git config --file "$1" --get user.name >/dev/null && git config --file "$1" --get user.email >/dev/null' \
     antiphon-probe "$GIT_IDENTITY_SOURCE"; then
  refuse GitIdentityUnusable
fi
export GIT_CONFIG_GLOBAL="$GIT_IDENTITY_SOURCE"

# --- step 2c: Claude onboarding and worktree trust (CARD-0628, CARD-1176) -------------
# A fresh Claude store has no hasCompletedOnboarding and no project trust, so the first
# task in /work/worktrees/* stops on those dialogs. Measured on CLI 2.1.280 / 2.1.281,
# that binary reads hasCompletedOnboarding and projects[<path>].hasTrustDialogAccepted.
# Observed again on image pin 2.1.354 (2026-12-22): a seeded store opens a worktree task
# straight at the prompt, an unseeded one runs onboarding. ah() maps a linked
# worktree to its canonical git root, and ub() walks parents up to that root. Honour
# CLAUDE_CONFIG_DIR, and when it is unset keep the production store /state/claude. Create
# that directory as root before dropping privileges: the CARD-0604 harness mounts no
# /state and points the store elsewhere, and uid 1654 cannot mkdir a missing root path.
# Merge as uid 1654 before dockerd so a failure refuses without leaving a daemon behind.
# The script never writes .credentials.json.
claude_config_dir="${CLAUDE_CONFIG_DIR:-/state/claude}"
install -d -o "$APP_UID" -g "$APP_GID" "$claude_config_dir"
if ! setpriv --reuid="$APP_UID" --regid="$APP_GID" --clear-groups \
     env HOME=/home/app CLAUDE_CONFIG_DIR="$claude_config_dir" \
     node /usr/local/bin/antiphon-seed-claude-onboarding.mjs; then
  refuse ClaudeOnboardingSeedFailed
fi

# --- step 2d: GitHub token presence only (CARD-0817) ---------------------------------
# Read live by the credential helper, never staged or exported at boot.
GITHUB_TOKEN_SOURCE="$RUNTIME_DIR/github-token/token"
if [ -s "$GITHUB_TOKEN_SOURCE" ]; then
  echo 'C604_ENTRYPOINT_NOTE GithubTokenPresent' >&2
else
  echo 'C604_ENTRYPOINT_NOTE GithubTokenAbsent' >&2
fi

# --- step 2e: Codex tmp ownership (CARD-1174) ----------------------------------------
heal_codex_tmp || refuse CodexTmpUnowned

# --- step 3: cgroup preparation (D-3 step 3, D-17 custody root) -----------------------
if [ -f /sys/fs/cgroup/cgroup.controllers ]; then
  # cgroup v2 (Docker Desktop). Block attributed to the upstream docker:dind entrypoint:
  # move this process out of the root cgroup so controllers can be delegated.
  mkdir -p /sys/fs/cgroup/init
  echo 0 > /sys/fs/cgroup/init/cgroup.procs 2>/dev/null || true
  for controller in cpu memory pids io; do
    echo "+$controller" > /sys/fs/cgroup/cgroup.subtree_control 2>/dev/null || true
  done
  mkdir -p "/sys/fs/cgroup/$CUSTODY_ROOT"
  chmod 0755 "/sys/fs/cgroup/$CUSTODY_ROOT"
  echo "+pids" > "/sys/fs/cgroup/$CUSTODY_ROOT/cgroup.subtree_control" 2>/dev/null || true
else
  # cgroup v1 (server2, kernel 4.15).
  mkdir -p "/sys/fs/cgroup/pids/$CUSTODY_ROOT" "/sys/fs/cgroup/freezer/$CUSTODY_ROOT"
  chmod 0755 "/sys/fs/cgroup/pids/$CUSTODY_ROOT" "/sys/fs/cgroup/freezer/$CUSTODY_ROOT"
fi
# Nothing under the custody root is chowned to the app uid: the child must not be able to
# leave the cgroup it is placed in.

# --- step 3b: custody namespace (CARD-1614) -------------------------------------------
# A failed namespace leaves custody unadvertised. It must not refuse dockerd or the runner.
# The guid is never printed. Success does not turn qualification on.
# The library is sourced only when it is readable. A missing library is the same
# custody-unready continuation as a failed boot, not an entrypoint refusal.
if [ -r /usr/local/lib/antiphon-custody-common.sh ]; then
  # shellcheck disable=SC1091
  # A readable library that fails to load is the same continuation as a missing
  # one. The step call stays bare: its own failure path returns 0.
  if source /usr/local/lib/antiphon-custody-common.sh \
    && declare -F custody_namespace_entrypoint_step >/dev/null 2>&1; then
    custody_namespace_entrypoint_step \
      /var/lib/antiphon-custody \
      /run/antiphon-custody \
      /usr/local/lib/antiphon-custody-common.sh
  else
    echo "C604_ENTRYPOINT_NOTE CustodyNamespaceUnready" >&2 || true
    export SessionRunner__LinuxCustodyQualified=false || true
  fi
else
  echo "C604_ENTRYPOINT_NOTE CustodyNamespaceUnready" >&2 || true
  export SessionRunner__LinuxCustodyQualified=false || true
fi

# --- step 4: iptables backend (D-4) ---------------------------------------------------
if ! iptables -nL >/dev/null 2>&1; then
  refuse IptablesUnusable
fi

# --- step 5: the nested daemon --------------------------------------------------------
mkdir -p "$DOCKERD_LOG_DIR"
dockerd --config-file /etc/docker/daemon.json >>"$DOCKERD_LOG" 2>&1 &
DOCKERD_PID=$!

waited=0
while [ "$waited" -lt "$DOCKERD_WAIT_SECONDS" ]; do
  if docker info >/dev/null 2>&1; then
    break
  fi
  if ! kill -0 "$DOCKERD_PID" 2>/dev/null; then
    refuse NestedDaemonUnavailable
  fi
  sleep 1
  waited=$(( waited + 1 ))
done
if ! docker info >/dev/null 2>&1; then
  refuse NestedDaemonUnavailable
fi

# --- step 5b: the Claude setup-token (CARD-0628 D-1) ---------------------------------
# Compose mounts the deploy's token file read-only; it is never a compose environment entry, so
# `docker inspect` never shows it. Exported here, after dockerd has started, so only the runner
# (and through it every pty child) carries it. The file is the only source. Missing or empty is
# not a refusal: the runner reports Claude as signed out. Never printed, logged or hashed.
unset CLAUDE_CODE_OAUTH_TOKEN
if [ -f "$CLAUDE_OAUTH_TOKEN_SOURCE" ] && [ -s "$CLAUDE_OAUTH_TOKEN_SOURCE" ]; then
  claude_oauth_token="$(tr -d '[:space:]' < "$CLAUDE_OAUTH_TOKEN_SOURCE")"
  if [ -n "$claude_oauth_token" ]; then
    export CLAUDE_CODE_OAUTH_TOKEN="$claude_oauth_token"
  fi
  unset claude_oauth_token
fi

# --- step 6: the runner, as the app uid ----------------------------------------------
export HOME=/home/app
setpriv --reuid="$APP_UID" --regid="$APP_GID" --groups="$NESTED_SOCKET_GID" "$@" &
RUNNER_PID=$!

# --- step 7: fail together ------------------------------------------------------------
forward_term() {
  kill -TERM "$DOCKERD_PID" 2>/dev/null || true
  kill -TERM "$RUNNER_PID" 2>/dev/null || true
}
trap forward_term TERM INT

set +e
wait -n "$DOCKERD_PID" "$RUNNER_PID"
first_status=$?
set -e

if kill -0 "$DOCKERD_PID" 2>/dev/null; then
  echo "C604_ENTRYPOINT_EXIT runner status=$first_status" >&2
  kill -TERM "$DOCKERD_PID" 2>/dev/null || true
else
  echo "C604_ENTRYPOINT_EXIT dockerd status=$first_status" >&2
  kill -TERM "$RUNNER_PID" 2>/dev/null || true
fi
wait "$DOCKERD_PID" 2>/dev/null || true
wait "$RUNNER_PID" 2>/dev/null || true
exit "$first_status"
