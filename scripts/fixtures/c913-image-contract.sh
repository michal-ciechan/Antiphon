#!/usr/bin/env bash
# Execute checked-out source in inherited children; only external commands/absolute roots are remapped.
set -eu
mode="$1"; repo="$2"
root=$(mktemp -d /tmp/c913-image-XXXXXXXX)
trap 'rm -rf -- "$root"' EXIT
fail() {
    local witness="$1"
    case "$1" in
      archive-corruption-accepted|archive-digest-gates-extraction) witness=bad-archive-no-extract ;;
      project-contract) witness=native-project-contract ;;
      no-workload-traffic|no-audit-traffic) witness=audit-and-workload-disabled ;;
      missing-Microsoft.NETCore.App.Host.linux-x64*) witness=missing-host-refused ;;
      missing-Microsoft.NETCore.App.Ref*) witness=missing-core-ref-refused ;;
      missing-Microsoft.AspNetCore.App.Ref*) witness=missing-aspnet-ref-refused ;;
      restore-refused) witness=restore-exit-refused ;;
      build-refused) witness=build-exit-refused ;;
      probe-success|not-executable-refused|native-exit-refused|token-refused) witness=native-run-required ;;
      post-cache-refused) witness=downloaded-framework-refused ;;
    esac
    printf 'FAIL %s [case=%s]\n' "$witness" "$*"; exit 1
}
pass() { printf 'PASS %s\n' "$1"; }
if [ "$mode" = archive ]; then
    mkdir -p "$root/source/packs" "$root/bin"
    for pack in Microsoft.NETCore.App.Host.linux-x64 Microsoft.NETCore.App.Ref Microsoft.AspNetCore.App.Ref; do
        mkdir -p "$root/source/packs/$pack/9.0.20/data" "$root/source/packs/$pack/9.0.20/runtimes/linux-x64/native"
        printf sentinel > "$root/source/packs/$pack/9.0.20/data/FrameworkList.xml"
        printf '#!/bin/sh\nexit 0\n' > "$root/source/packs/$pack/9.0.20/runtimes/linux-x64/native/apphost"
        # Microsoft's archive carries owner-only execute (0744); uid 1654 must
        # receive a usable image apphost even when the archive owner differs.
        chmod 744 "$root/source/packs/$pack/9.0.20/runtimes/linux-x64/native/apphost"
    done
    tar -czf "$root/good.tar.gz" -C "$root/source" ./packs
    digest=$(sha512sum "$root/good.tar.gz" | cut -d' ' -f1)
    awk '/^RUN mkdir -p \/opt\/net9-packs/ { active=1 } active { print } active && !/\\$/ { exit }' "$repo/docker/session-runner-grok/Dockerfile" |
        sed -e '1s/^RUN //' -e "s|/opt/net9-packs|$root/output|g" -e "s|/tmp/net9-sdk.tar.gz|$root/download.tar.gz|g" > "$root/chain"
    cat > "$root/bin/curl" <<'SH'
#!/bin/sh
cp "$C913_ARCHIVE" "$3"
SH
    cat > "$root/bin/tar" <<'SH'
#!/bin/sh
printf 'tar\n' >> "$C913_TRACE"
exec /usr/bin/tar "$@"
SH
    chmod 755 "$root/bin/"*
    export PATH="$root/bin:$PATH" NET9_PACK_VERSION=9.0.20 NET9_SDK_VERSION=9.0.318 NET9_SDK_SHA512="$digest"
    export C913_ARCHIVE="$root/good.tar.gz" C913_TRACE="$root/tar-trace"
    bash "$root/chain" > "$root/out" 2>&1 || fail archive-valid
    [ "$(wc -l < "$C913_TRACE")" = 1 ] || fail archive-extraction
    [ "$(stat -c %a "$root/output/packs/Microsoft.NETCore.App.Host.linux-x64/9.0.20/runtimes/linux-x64/native/apphost")" = 755 ] || fail host-pack-public-executable
    pass host-pack-public-executable
    for pack in Microsoft.NETCore.App.Host.linux-x64 Microsoft.NETCore.App.Ref Microsoft.AspNetCore.App.Ref; do
        cmp "$root/source/packs/$pack/9.0.20/data/FrameworkList.xml" "$root/output/packs/$pack/9.0.20/data/FrameworkList.xml" || fail archive-recipient
    done
    : > "$C913_TRACE"
    printf corruption >> "$C913_ARCHIVE"
    if bash "$root/chain" > "$root/out" 2>&1; then fail archive-corruption-accepted; fi
    [ ! -s "$C913_TRACE" ] || fail archive-digest-gates-extraction
    pass archive-digest-gates-extraction
    exit 0
fi
mkdir -p "$root/bin"
# Preserve predicates, project, config, process ordering and result from the real script.
sed -e "s|/c660-home|$root/home|g" \
    -e "s|/home/app/.nuget/packages|$root/packages|g" \
    -e "s|/var/cache/antiphon/nuget-scratch|$root/scratch|g" \
    -e "s|/usr/share/dotnet|$root/dotnet|g" \
    "$repo/docker/session-runner-grok/verify-codex-image.sh" > "$root/probe.sh"
cp "$repo/global.json" "$root/global.json"
cat > "$root/bin/id" <<'SH'
#!/bin/sh
printf '1654\n'
SH
cat > "$root/bin/dotnet" <<'SH'
#!/bin/bash
set -eu
printf '%s\n' "$*" >> "$C913_ROOT/trace"
case "$1" in
 --version)
    cmp -s global.json "$C913_ROOT/global.json" || exit 16
    echo 10.0.499
    ;;
 --list-runtimes) echo 'Microsoft.NETCore.App 9.0.20 [/usr/share/dotnet/shared/Microsoft.NETCore.App]' ;;
 restore)
    framework=$(sed -n 's|.*<TargetFramework>\(.*\)</TargetFramework>.*|\1|p' "$2")
    printf '%s\n' "$framework" >> "$C913_ROOT/restores"
    cp "$2" "$C913_ROOT/project-$framework"
    [ "$C913_FAULT" != "restore-$framework" ] || exit 17
    printf '%s\n' "HOME=$HOME" "DOTNET_CLI_HOME=${DOTNET_CLI_HOME:-}" "NUGET_PACKAGES=${NUGET_PACKAGES:-}" "NUGET_SCRATCH=${NUGET_SCRATCH:-}" "DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE=${DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE:-}" > "$C913_ROOT/environment"
    cp NuGet.Config "$C913_ROOT/config"
    ;;
 build)
    directory=${2%/*}
    output="$directory/bin/Debug/${directory##*/}"
    mkdir -p "$output"
    cat > "$output/Offline" <<'NATIVE'
#!/bin/sh
[ "$C913_FAULT" != native-exit ] || exit 19
if [ "$C913_FAULT" = token ]; then echo wrong; else echo offline-apphost-ok; fi
NATIVE
    [ "$C913_FAULT" = not-executable ] || chmod 755 "$output/Offline"
    if [ "$C913_FAULT" = post-cache ]; then mkdir -p "$NUGET_PACKAGES/microsoft.netcore.app.ref/9.0.20"; fi
    # A failed build can leave an executable. Its exit must gate acceptance itself.
    [ "$C913_FAULT" != build ] || exit 18
    ;;
 *) exit 91 ;;
esac
SH
for command in curl npm pwsh; do
    printf '#!/bin/sh\nprintf "unexpected-call\\n" >> "$C913_ROOT/trace"\nexit 92\n' > "$root/bin/$command"
done
chmod 755 "$root/bin/"*
export PATH="$root/bin:$PATH" C913_ROOT="$root" C913_FAULT=none
fresh() {
    rm -rf -- "$root/home" "$root/packages" "$root/scratch" "$root/dotnet"
    mkdir -p "$root/home" "$root/packages" "$root/scratch"
    for pack in Microsoft.NETCore.App.Host.linux-x64 Microsoft.NETCore.App.Ref Microsoft.AspNetCore.App.Ref; do
        mkdir -p "$root/dotnet/packs/$pack/9.0.20/data" "$root/dotnet/packs/$pack/9.0.20/runtimes/linux-x64/native"
        printf sentinel > "$root/dotnet/packs/$pack/9.0.20/data/FrameworkList.xml"
        printf sentinel > "$root/dotnet/packs/$pack/9.0.20/runtimes/linux-x64/native/apphost"
        chmod 755 "$root/dotnet/packs/$pack/9.0.20/runtimes/linux-x64/native/apphost"
    done
    : > "$root/trace"
    : > "$root/restores"
}
fresh
bash "$root/probe.sh" net9-offline > "$root/out" 2>&1 || { cat "$root/out"; fail probe-success; }
[ -f "$root/config" ] && grep -Fq '<packageSources><clear/></packageSources>' "$root/config" &&
    grep -Fq '<fallbackPackageFolders><clear/></fallbackPackageFolders>' "$root/config" || fail sources-and-fallbacks-cleared
pass sources-and-fallbacks-cleared
[ "$(cat "$root/restores")" = "$(printf '%s\n' net9.0 net10.0)" ] || fail both-default-restores
for framework in net9.0 net10.0; do
    project="$root/project-$framework"
    for token in "<TargetFramework>$framework</TargetFramework>" '<UseAppHost>true</UseAppHost>' '<FrameworkReference Include="Microsoft.AspNetCore.App"' '<NuGetAudit>false</NuGetAudit>'; do
        grep -Fq "$token" "$project" || fail "$framework-project-contract"
    done
    if grep -Eq 'RuntimeFrameworkVersion|TargetLatestRuntimePatch|TargetingPackVersion|RuntimeIdentifier|SelfContained' "$project"; then
        fail "$framework-sdk-default-project-overrides-pack-selection"
    fi
    grep -Fq 'Microsoft.AspNetCore.Http' "$root/home/net9-offline/project/$framework/Program.cs" || fail "$framework-aspnet-compiled-use"
    grep -Fxq "C913_OFFLINE $framework restore=0 build=0 native-run=0 stdout=offline-apphost-ok" "$root/out" || fail "$framework-receipt"
done
pass sdk-default-net9-and-net10
grep -Fxq 'DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE=true' "$root/environment" || fail no-workload-traffic
for directory in packages scratch home; do
    fresh; printf warm > "$root/$directory/.warm"
    if bash "$root/probe.sh" net9-offline > "$root/out" 2>&1; then fail "warm-$directory-refused"; fi
    ! grep -q '^restore ' "$root/trace" || fail "warm-$directory-before-restore"
    grep -Fq "NuGet $directory" "$root/out" || fail "warm-$directory-diagnosis"
    pass "warm-$directory-refused"
done
for pack in Microsoft.NETCore.App.Host.linux-x64 Microsoft.NETCore.App.Ref Microsoft.AspNetCore.App.Ref; do
    for warm in no yes; do
        fresh; rm -rf -- "$root/dotnet/packs/$pack/9.0.20"
        if [ "$warm" = yes ]; then mkdir -p "$root/packages/$(printf '%s' "$pack" | tr '[:upper:]' '[:lower:]')/9.0.20"; fi
        if bash "$root/probe.sh" net9-offline > "$root/out" 2>&1; then fail "missing-$pack"; fi
        if [ "$warm" = no ]; then grep -Fq "ImagePackMissing:$pack" "$root/out" || fail missing-pack-diagnosis; fi
        ! grep -q '^restore ' "$root/trace" || fail missing-pack-before-restore
    done
    pass "missing-$pack-refused"
done
for C913_FAULT in restore-net9.0 restore-net10.0 build not-executable native-exit token post-cache; do
    fresh
    if bash "$root/probe.sh" net9-offline > "$root/out" 2>&1; then fail "$C913_FAULT-refused"; fi
    grep -q '^restore ' "$root/trace" || fail fault-setup
    case "$C913_FAULT" in
        restore-*) grep -Fq "C660_ROW net9-offline fail ${C913_FAULT#restore-} offline restore exit=17:" "$root/out" || fail "$C913_FAULT-diagnosis" ;;
    esac
    pass "$C913_FAULT-refused"
done
! grep -q unexpected-call "$root/trace" || fail offline-no-inner-lease
pass offline-no-inner-lease
# Execute the deployment heredoc with only process/environment/filesystem boundaries remapped.
awk '/^c849_smoke\(\) \{/ { active=1; next } active && /^set -eu$/ { body=1 } body && /^C849_SMOKE_SCRIPT$/ { exit } body { print }' "$repo/scripts/c590-remote.sh" |
    sed -e "s|/usr/share/dotnet|$root/dotnet|g" -e "s|/tmp/c849-smoke-XXXXXXXX|$root/deployment-XXXXXXXX|g" > "$root/smoke.sh"
cat > "$root/bin/curl" <<'CURL'
#!/bin/sh
printf 'broker-read\n' >> "$C913_ROOT/trace"
printf '{}\n'
CURL
# Unit 68: the smoke leases through the host-published CLI's build-slot (dotnet exec of the read-only /opt/antiphon-cli
# build); pwsh stays an unexpected call.
cat > "$root/bin/dotnet" <<'DOTNET'
#!/bin/sh
printf '%s\n' "$*" >> "$C913_ROOT/trace"
case "$1" in
exec)
    printf 'lease %s\n' "$*" >> "$C913_ROOT/trace"
    [ "$2 $3 $4 $5" = '/opt/antiphon-cli/Antiphon.Scripts.dll build-slot --label c849-smoke' ] || exit 92
    while [ "$1" != -- ]; do shift; done
    shift
    "$@"
    exit $? ;;
restore) [ "$NUGET_PACKAGES" != /home/app/.nuget/packages ] && [ "$NUGET_SCRATCH" != /var/cache/antiphon/nuget-scratch ] || exit 93 ;;
build)
    mkdir -p bin/Debug/net9.0/linux-x64
    printf '#!/bin/sh\nprintf "CARD0849_APPHOST_OK\\n"\n' > bin/Debug/net9.0/linux-x64/Smoke
    chmod 755 bin/Debug/net9.0/linux-x64/Smoke ;;
*) exit 94 ;;
esac
DOTNET
export NUGET_PACKAGES=/home/app/.nuget/packages NUGET_SCRATCH=/var/cache/antiphon/nuget-scratch NPM_CONFIG_CACHE=/home/app/.npm
export C849_CLI=/opt/antiphon-cli/Antiphon.Scripts.dll
fresh
sh "$root/smoke.sh" > "$root/out" 2>&1 || { cat "$root/out"; fail deployment-smoke-positive; }
grep -Fq 'lease exec /opt/antiphon-cli/Antiphon.Scripts.dll build-slot --label c849-smoke -- /bin/sh ' "$root/trace" || fail smoke-lease-required
grep -Fxq 'C849_SMOKE uid=1654 restore=0 build=0 run=0 stdout=CARD0849_APPHOST_OK' "$root/out" || fail deployment-smoke-receipt
pass smoke-lease-required
for variable in NUGET_PACKAGES NUGET_SCRATCH NPM_CONFIG_CACHE; do
    : > "$root/trace"
    if env "$variable=/foreign" sh "$root/smoke.sh" > "$root/out" 2>&1; then fail smoke-environment-refused; fi
    [ ! -s "$root/trace" ] || fail smoke-environment-before-driver
done
pass smoke-environment-refused
pass probe-boundaries-complete
