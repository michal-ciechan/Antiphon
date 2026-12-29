# CARD-0490 linux-x64 phone-home runner, extended for CARD-0590 targets.
# The default target is the last stage (runtime). receipt-probe and session-testing
# are opt-in and must not become the default image.
ARG SOURCE_REVISION=unknown
# CARD-0661: LandingGit, GuardedWorktreeRemoval and GuardedVerificationRemoval use
# `git show-ref --exists` (new in 2.43) to tell a missing ref (2) from a lookup error (1). The floor
# is declared once, in docker/git-minimum-version.sh (CARD-1260), which runtime-base runs below.
# Debian bookworm ships 2.39.5 and bookworm-backports carries no git, so the image builds a pinned
# upstream release, verified by its kernel.org SHA-256 before it is unpacked. A re-published
# tarball fails the build at sha256sum -c; the remedy is a new pinned pair, never dropping the check.
ARG GIT_VERSION=2.47.3
ARG GIT_SHA256=c073471530e92b716641ea2b381fcd0ece53eea9a76a9c5415f93f89e870dd5f

# Built on the runtime's own base so the binary links against the same bookworm libraries.
# sysconfdir=/etc keeps the baked system config (/etc/gitconfig) in force; the /usr/local default
# would read /usr/local/etc/gitconfig and silently drop core.sshCommand and pushInsteadOf.
FROM mcr.microsoft.com/dotnet/aspnet:9.0 AS git-build
ARG GIT_VERSION
ARG GIT_SHA256
RUN apt-get update \
 && apt-get install -y --no-install-recommends ca-certificates curl make gcc libc6-dev \
      libcurl4-gnutls-dev libexpat1-dev zlib1g-dev \
 && rm -rf /var/lib/apt/lists/* \
 && mkdir -p /tmp/git-src \
 && curl -fsSL -o /tmp/git-src/git.tar.gz "https://mirrors.edge.kernel.org/pub/software/scm/git/git-${GIT_VERSION}.tar.gz" \
 && echo "${GIT_SHA256}  /tmp/git-src/git.tar.gz" | sha256sum -c - \
 && tar -xzf /tmp/git-src/git.tar.gz -C /tmp/git-src \
 && make -C "/tmp/git-src/git-${GIT_VERSION}" -j"$(nproc)" prefix=/usr/local sysconfdir=/etc \
      NO_GETTEXT=1 NO_TCLTK=1 NO_PERL=1 NO_PYTHON=1 NO_OPENSSL=1 INSTALL_SYMLINKS=1 \
      DESTDIR=/opt/git-root all install \
 && /opt/git-root/usr/local/bin/git --version | grep -F "git version ${GIT_VERSION}" \
 && test -x /opt/git-root/usr/local/libexec/git-core/git-remote-https \
 && rm -rf /tmp/git-src

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG SOURCE_REVISION=unknown
WORKDIR /src
COPY . .
RUN dotnet publish src/Antiphon.SessionRunner/Antiphon.SessionRunner.csproj -c Release -r linux-x64 --self-contained false -p:SourceRevisionId=$SOURCE_REVISION -o /out/runner \
 && dotnet publish src/Antiphon.PtyHost/Antiphon.PtyHost.csproj -c Release -r linux-x64 --self-contained false -p:SourceRevisionId=$SOURCE_REVISION -o /out/ptyhost \
 && dotnet publish src/Antiphon.FakeGrok/Antiphon.FakeGrok.csproj -c Release -r linux-x64 --self-contained false -p:SourceRevisionId=$SOURCE_REVISION -o /out/fakegrok

FROM node:22-bookworm AS node22

FROM mcr.microsoft.com/dotnet/aspnet:9.0 AS custody-placement-build
RUN apt-get update \
 && apt-get install -y --no-install-recommends gcc libc6-dev \
 && rm -rf /var/lib/apt/lists/*
COPY docker/session-runner-grok/antiphon-custody-placement.c /src/antiphon-custody-placement.c
COPY docker/session-runner-grok/antiphon-workspace-holder-probe.c /src/antiphon-workspace-holder-probe.c
RUN cc -std=c11 -O2 -Wall -Wextra -Werror -D_FORTIFY_SOURCE=2 \
      -fstack-protector-strong -fPIE -pie -Wl,-z,relro,-z,now \
      /src/antiphon-custody-placement.c -o /antiphon-custody-placement
RUN cc -std=c11 -O2 -Wall -Wextra -Werror -D_FORTIFY_SOURCE=2 \
      -fstack-protector-strong -fPIE -pie -Wl,-z,relro,-z,now \
      /src/antiphon-workspace-holder-probe.c -o /antiphon-workspace-holder-probe
# CARD-2060 D-1: the unprivileged placement driver runs the same source as a test-only build.
# It honours a private fixture root and records its exec; it is never the installed stage.
RUN cc -std=c11 -O2 -Wall -Wextra -Werror -DANTIPHON_PLACEMENT_FIXTURE \
      /src/antiphon-custody-placement.c -o /antiphon-custody-placement-fixture

# CARD-0913: SDK 10 knows the net9 9.0.20 packs but does not ship them. Extract only
# the net9 reference and linux-x64 apphost packs from Microsoft's pinned SDK 9.0.318
# archive. The official release metadata publishes this SHA-512. A changed archive
# fails before tar runs; never refresh the digest without reviewing the version pair.
# A full side-by-side SDK would add about 564 MiB and could replace the SDK 10 host
# when merged into /usr/share/dotnet. The selected packs add about 88 MiB.
# The archive's apphost is owner-executable only (0744, uid 2001). Extract as the
# image owner and make that one native template executable by runner uid 1654.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS net9-packs
ARG NET9_SDK_VERSION=9.0.318
ARG NET9_PACK_VERSION=9.0.20
ARG NET9_SDK_SHA512=e8685293a3512178e0de1bb3c1663e31fdf9d761af705094bf833cc1ff6b9a18c543aa4141f0216503c98039c719585a6d32905b0bbb3279e93b7e7616e047c3
RUN mkdir -p /opt/net9-packs \
 && curl -fsSL -o /tmp/net9-sdk.tar.gz "https://builds.dotnet.microsoft.com/dotnet/Sdk/${NET9_SDK_VERSION}/dotnet-sdk-${NET9_SDK_VERSION}-linux-x64.tar.gz" \
 && echo "${NET9_SDK_SHA512}  /tmp/net9-sdk.tar.gz" | sha512sum -c - \
 && tar --no-same-owner -xzf /tmp/net9-sdk.tar.gz -C /opt/net9-packs \
      "./packs/Microsoft.NETCore.App.Ref/${NET9_PACK_VERSION}" \
      "./packs/Microsoft.NETCore.App.Host.linux-x64/${NET9_PACK_VERSION}" \
      "./packs/Microsoft.AspNetCore.App.Ref/${NET9_PACK_VERSION}" \
 && chmod 0755 "/opt/net9-packs/packs/Microsoft.NETCore.App.Host.linux-x64/${NET9_PACK_VERSION}/runtimes/linux-x64/native/apphost" \
 && test -f "/opt/net9-packs/packs/Microsoft.NETCore.App.Ref/${NET9_PACK_VERSION}/data/FrameworkList.xml" \
 && test -x "/opt/net9-packs/packs/Microsoft.NETCore.App.Host.linux-x64/${NET9_PACK_VERSION}/runtimes/linux-x64/native/apphost" \
 && test -f "/opt/net9-packs/packs/Microsoft.AspNetCore.App.Ref/${NET9_PACK_VERSION}/data/FrameworkList.xml" \
 && rm /tmp/net9-sdk.tar.gz

# CARD-0916: an ordinary net9.0 project takes the packs its SDK selects, and SDK 10.0.405
# selects 9.0.23. That is the last .NET 9 release (end of life 2026-11-10). Without these
# packs, a net9.0 restore without a package source fails with NU1100. The 9.0.20 packs above
# stay: the cache smoke in scripts/c590-remote.sh pins them, and Fixture can run that smoke
# in the standing runner's older image. About 71 MiB.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS net9-default-packs
ARG NET9_DEFAULT_SDK_VERSION=9.0.321
ARG NET9_DEFAULT_PACK_VERSION=9.0.23
ARG NET9_DEFAULT_SDK_SHA512=612bae8e90be6e69b65b904647b88a28d0d8c4d79ed4b208d9fdfa61ab34be57e6fd018ab46c3897dc08aad203380130e6af3e748f742a09aa11f8f189cab7e8
RUN mkdir -p /opt/net9-default-packs \
 && curl -fsSL -o /tmp/net9-sdk.tar.gz "https://builds.dotnet.microsoft.com/dotnet/Sdk/${NET9_DEFAULT_SDK_VERSION}/dotnet-sdk-${NET9_DEFAULT_SDK_VERSION}-linux-x64.tar.gz" \
 && echo "${NET9_DEFAULT_SDK_SHA512}  /tmp/net9-sdk.tar.gz" | sha512sum -c - \
 && tar --no-same-owner -xzf /tmp/net9-sdk.tar.gz -C /opt/net9-default-packs \
      "./packs/Microsoft.NETCore.App.Ref/${NET9_DEFAULT_PACK_VERSION}" \
      "./packs/Microsoft.NETCore.App.Host.linux-x64/${NET9_DEFAULT_PACK_VERSION}" \
      "./packs/Microsoft.AspNetCore.App.Ref/${NET9_DEFAULT_PACK_VERSION}" \
 && chmod 0755 "/opt/net9-default-packs/packs/Microsoft.NETCore.App.Host.linux-x64/${NET9_DEFAULT_PACK_VERSION}/runtimes/linux-x64/native/apphost" \
 && test -f "/opt/net9-default-packs/packs/Microsoft.NETCore.App.Ref/${NET9_DEFAULT_PACK_VERSION}/data/FrameworkList.xml" \
 && test -x "/opt/net9-default-packs/packs/Microsoft.NETCore.App.Host.linux-x64/${NET9_DEFAULT_PACK_VERSION}/runtimes/linux-x64/native/apphost" \
 && test -f "/opt/net9-default-packs/packs/Microsoft.AspNetCore.App.Ref/${NET9_DEFAULT_PACK_VERSION}/data/FrameworkList.xml" \
 && rm /tmp/net9-sdk.tar.gz

FROM mcr.microsoft.com/dotnet/aspnet:9.0 AS runtime-base
ARG SOURCE_REVISION=unknown
ARG GIT_VERSION
# CARD-0989: Grok's raw linux-x64 artifact, pinned by version AND reviewed SHA-256.
# The whole GROK_SHA256 value must be exactly 64 lowercase hex characters. A missing
# pin, any other length, or any non-hex character (newline, CR, space, uppercase)
# fails before curl. printf builds the checksum line. The strict checksum command
# must exit 0 and its output, after command substitution strips trailing newlines,
# must equal exactly "/tmp/grok-download/grok: OK". An empty download or a real
# checksum mismatch fails before install and before grok --version. The remedy is
# a new pinned pair, never install.sh and never executing the download before the check.
ARG GROK_VERSION=1.0.41
ARG GROK_SHA256=9ce03ed23e16ea01072b4496263d6213a27899e1e3e107f008d36edf82e70407
# CARD-0628 D-2: Claude Code's native linux-x64 binary, pinned by version AND published SHA-256.
# A re-published 2.1.354 fails the build at sha256sum -c; the remedy is a new pinned pair, never
# dropping the check. The digest is platforms["linux-x64"].checksum from
# https://downloads.claude.ai/claude-code-releases/2.1.354/manifest.json (2026-12-22).
ARG CLAUDE_CODE_VERSION=2.1.354
ARG CLAUDE_CODE_SHA256=90de4f327e39b750d9592f5c5254b398f43b5dbc6faa91dc688b7006966ed7e5
LABEL org.opencontainers.image.revision="${SOURCE_REVISION}"
WORKDIR /app
# Phone-home stays off until compose/launch injects PhoneHome__Enabled and PhoneHome__ServerOrigin.
# Do not bake a ServerOrigin URL into the image.
# Do not COPY OAuth credential files or any GROK_HOME or CLAUDE_CONFIG_DIR contents (CARD-0575,
# CARD-0628). Claude's credential is CLAUDE_CODE_OAUTH_TOKEN, exported by dind-entrypoint.sh from
# the deploy's read-only token file mount, or an interactive login on the runner-state volume --
# never a layer of this image.
USER root
RUN apt-get update \
 && apt-get install -y --no-install-recommends curl ca-certificates bash libcurl3-gnutls libexpat1 zlib1g procps \
 && rm -rf /var/lib/apt/lists/* \
 && test -n "${GROK_SHA256}" \
 && [ "${#GROK_SHA256}" -eq 64 ] \
 && case "${GROK_SHA256}" in *[!0-9a-f]*) false ;; esac \
 && mkdir -p /tmp/grok-download \
 && curl -fsSL -o /tmp/grok-download/grok "https://x.ai/cli/grok-${GROK_VERSION}-linux-x86_64" \
 && [ -s /tmp/grok-download/grok ] \
 && grok_checksum_status="$(printf '%s  %s\n' "${GROK_SHA256}" /tmp/grok-download/grok | sha256sum --check --strict)" \
 && [ "${grok_checksum_status}" = "/tmp/grok-download/grok: OK" ] \
 && install -m 0755 /tmp/grok-download/grok /usr/local/bin/grok \
 && ln -sf grok /usr/local/bin/agent \
 && /usr/local/bin/grok --version | grep -F "${GROK_VERSION}" \
 && rm -rf /tmp/grok-download \
 && mkdir -p /tmp/claude-install \
 && curl -fsSL -o /tmp/claude-install/claude "https://downloads.claude.ai/claude-code-releases/${CLAUDE_CODE_VERSION}/linux-x64/claude" \
 && echo "${CLAUDE_CODE_SHA256}  /tmp/claude-install/claude" | sha256sum -c - \
 && install -m 0755 /tmp/claude-install/claude /usr/local/bin/claude \
 && env HOME=/tmp/claude-install CLAUDE_CONFIG_DIR=/tmp/claude-install/cfg DISABLE_AUTOUPDATER=1 /usr/local/bin/claude --version | grep -F "${CLAUDE_CODE_VERSION}" \
 && rm -rf /tmp/claude-install
# CARD-0927: every runner target carries the verified static jq for cold-seed shell tests.
ARG JQ_VERSION=1.7.1
ARG JQ_SHA256=5942c9b0934e510ee61eb3e30273f1b3fe2590df93933a93d7c58b81d19c8ff5
RUN mkdir -p /tmp/jq-download \
 && curl -fsSL -o /tmp/jq-download/jq "https://github.com/jqlang/jq/releases/download/jq-${JQ_VERSION}/jq-linux-amd64" \
 && echo "${JQ_SHA256}  /tmp/jq-download/jq" | sha256sum -c - \
 && install -o root -g root -m 0755 /tmp/jq-download/jq /usr/local/bin/jq \
 && test "$(/usr/local/bin/jq --version)" = "jq-${JQ_VERSION}" \
 && rm -rf /tmp/jq-download
# CARD-0660 D-1/D-2: codex-cli's native linux-x64 platform package, pinned by version AND npm's
# published SHA-512 (dist.integrity sha512-DRvCCqRt4krDATyxcEYVHHniCshGkSlDOAyZXp0APe1y9F3ZFlDnNKZSnGVtQVUPhjR/h5t4GeT8jCp/kUnfFw==
# in hex; CARD-2437: 0.177.4, the first pin that can launch gpt-6.3-astra, catalog floor 0.177.3).
# The archive is hashed before tar runs; a re-published tarball fails the build and the
# remedy is a new reviewed pair, never a refreshed digest. The WHOLE package is kept: the binary
# finds codex-code-mode-host, codex-path/rg and codex-resources/bwrap through codex-package.json
# in its package root, so a binary-only copy is not an install. Root-owned, not writable by 1654.
# No CODEX_HOME, credential file or credential name is ever a layer: the runner's home lives on
# the runner-state volume (docker/stack/init-state.sh), signed in there by the operator.
ARG CODEX_VERSION=0.177.4
ARG CODEX_SHA512=0d1bc20aa46de24ac3013cb17046151c79e20ac846912943380c995e9d003ded72f45dd91650e734a6529c656d41550f86347f879b7819e4fc8c2a7f9149df17
RUN mkdir -p /opt/codex-download "/opt/codex/${CODEX_VERSION}" /opt/codex-probe/home \
 && curl -fsSL -o /opt/codex-download/codex.tgz "https://registry.npmjs.org/@openai/codex/-/codex-${CODEX_VERSION}-linux-x64.tgz" \
 && echo "${CODEX_SHA512}  /opt/codex-download/codex.tgz" | sha512sum -c - \
 && tar --no-same-owner -xzf /opt/codex-download/codex.tgz -C /opt/codex/${CODEX_VERSION} \
 && chown -R 0:0 /opt/codex \
 && chmod -R go-w /opt/codex \
 && test -x /opt/codex/${CODEX_VERSION}/package/vendor/x86_64-unknown-linux-musl/bin/codex \
 && test -x /opt/codex/${CODEX_VERSION}/package/vendor/x86_64-unknown-linux-musl/bin/codex-code-mode-host \
 && test -x /opt/codex/${CODEX_VERSION}/package/vendor/x86_64-unknown-linux-musl/codex-path/rg \
 && test -x /opt/codex/${CODEX_VERSION}/package/vendor/x86_64-unknown-linux-musl/codex-resources/bwrap \
 && test -f /opt/codex/${CODEX_VERSION}/package/vendor/x86_64-unknown-linux-musl/codex-package.json \
 && ln -s /opt/codex/${CODEX_VERSION}/package/vendor/x86_64-unknown-linux-musl/bin/codex /usr/local/bin/codex \
 && test "$(env HOME=/opt/codex-probe CODEX_HOME=/opt/codex-probe/home /usr/local/bin/codex --version)" = "codex-cli ${CODEX_VERSION}" \
 && rm -rf /opt/codex-download /opt/codex-probe
# CARD-0661: the pinned Git (see git-build) replaces Debian's 2.39.5; no apt git is installed.
COPY --from=git-build /opt/git-root/usr/local/ /usr/local/
COPY docker/git-minimum-version.sh /usr/local/share/antiphon/git-minimum-version.sh
RUN test "$(command -v git)" = /usr/local/bin/git \
 && git --version | grep -F "git version ${GIT_VERSION}" \
 && sh /usr/local/share/antiphon/git-minimum-version.sh \
 && test -x /usr/local/libexec/git-core/git-remote-https
COPY --from=build /out/runner/ /app/
COPY --from=build /out/ptyhost/ /tmp/ptyhost/
RUN cp /tmp/ptyhost/Antiphon.PtyHost /app/Antiphon.PtyHost \
 && cp /tmp/ptyhost/libporta_pty.so /app/libporta_pty.so \
 && cp /tmp/ptyhost/Antiphon.PtyHost.runtimeconfig.json /app/Antiphon.PtyHost.runtimeconfig.json \
 && cp /tmp/ptyhost/Antiphon.PtyHost.deps.json /app/Antiphon.PtyHost.deps.json \
 && cp /tmp/ptyhost/*.dll /app/ \
 && chmod 0755 /app/Antiphon.PtyHost \
 && test -x /app/Antiphon.PtyHost \
 && test -f /app/libporta_pty.so \
 && test -f /app/Antiphon.PtyHost.runtimeconfig.json \
 && rm -rf /tmp/ptyhost
# CARD-0628: the one-key remote-control overlay Claude is launched with. The server constant
# ClaudeRemoteControlLaunchArgs.RunnerOffSettingsPath must stay this path, and the file bytes
# (trimmed) must stay OffSettingsJson. A runner-bound --settings value is this path.
COPY server/Runtime/claude-remote-control-off.json /opt/antiphon/claude-remote-control-off.json
RUN chmod 0644 /opt/antiphon/claude-remote-control-off.json
ENV PhoneHome__Enabled=false
ENV ASPNETCORE_URLS=http://+:8080
HEALTHCHECK CMD curl -fsS http://127.0.0.1:8080/health || exit 1
USER 1654:1654
ENTRYPOINT ["dotnet", "Antiphon.SessionRunner.dll"]

FROM runtime-base AS receipt-probe
USER root
COPY --from=build /out/fakegrok/ /opt/antiphon-tests/fakegrok/
COPY docker/session-testing/fakegrok-linux.sh /opt/antiphon-tests/fakegrok-linux.sh
RUN chmod 0755 /opt/antiphon-tests/fakegrok/fakegrok /opt/antiphon-tests/fakegrok-linux.sh \
 && test -x /opt/antiphon-tests/fakegrok/fakegrok \
 && test -x /opt/antiphon-tests/fakegrok-linux.sh
USER 1654:1654

FROM receipt-probe AS session-testing
# CARD-0604 D-4: the persistent server2 runner owns a nested engine. The whole engine comes from
# the same pinned tarball the CLI already came from (no second engine source); iptables is pinned
# to the legacy backend because server2 is kernel 4.15 with iptables 1.6.1 and mixing backends
# across the two layers is the classic DinD failure.
USER root
# CARD-1323: Microsoft.Playwright 1.63.0's bundled .playwright/package/lib/coreBundle.js,
# nativeDeps deps["debian12-x64"].chromium plus .tools. Keep this package set aligned with
# tests/Antiphon.E2E's driver pin; download the matching browser separately as the test user.
RUN apt-get update \
 && apt-get install -y --no-install-recommends ca-certificates tar gzip iptables iproute2 openssh-client sudo libcap2-bin \
      libasound2 libatk-bridge2.0-0 libatk1.0-0 libatspi2.0-0 libcairo2 libcups2 libdbus-1-3 \
      libdrm2 libgbm1 libglib2.0-0 libnspr4 libnss3 libpango-1.0-0 libx11-6 libxcb1 \
      libxcomposite1 libxdamage1 libxext6 libxfixes3 libxkbcommon0 libxrandr2 \
      xvfb fonts-noto-color-emoji fonts-unifont libfontconfig1 libfreetype6 xfonts-scalable \
      fonts-liberation fonts-ipafont-gothic fonts-wqy-zenhei fonts-tlwg-loma-otf fonts-freefont-ttf \
 && mkdir -p /usr/local/lib/docker/cli-plugins /opt/powershell \
 && curl -fsSL https://download.docker.com/linux/static/stable/x86_64/docker-27.5.1.tgz \
    | tar -xz -C /usr/local/bin --strip-components=1 \
      docker/docker docker/dockerd docker/containerd docker/containerd-shim-runc-v2 \
      docker/runc docker/docker-init docker/docker-proxy docker/ctr \
 && curl -fsSL -o /usr/local/lib/docker/cli-plugins/docker-compose https://github.com/docker/compose/releases/download/v2.32.4/docker-compose-linux-x86_64 \
 && chmod 0755 /usr/local/bin/docker /usr/local/bin/dockerd /usr/local/bin/containerd \
      /usr/local/bin/containerd-shim-runc-v2 /usr/local/bin/runc /usr/local/bin/docker-init \
      /usr/local/bin/docker-proxy /usr/local/bin/ctr /usr/local/lib/docker/cli-plugins/docker-compose \
 && curl -fsSL -o /tmp/powershell.tar.gz https://github.com/PowerShell/PowerShell/releases/download/v7.5.4/powershell-7.5.4-linux-x64.tar.gz \
 && tar -xzf /tmp/powershell.tar.gz -C /opt/powershell \
 && chmod 0755 /opt/powershell/pwsh \
 && ln -sf /opt/powershell/pwsh /usr/local/bin/pwsh \
 && update-alternatives --set iptables /usr/sbin/iptables-legacy \
 && update-alternatives --set ip6tables /usr/sbin/ip6tables-legacy \
 && groupadd -g 1656 docker-nested \
 && rm -rf /var/lib/apt/lists/* /tmp/powershell.tar.gz
# Toolchain for in-runner builds and tests (D-6). COPY merges, so the aspnet 9 runtime already in
# the base survives alongside SDK 10 and runtime 10.
COPY --from=build /usr/share/dotnet /usr/share/dotnet
COPY --from=net9-packs /opt/net9-packs/packs/ /usr/share/dotnet/packs/
COPY --from=net9-default-packs /opt/net9-default-packs/packs/ /usr/share/dotnet/packs/
COPY --from=node22 /usr/local /usr/local
# Baked, non-secret git and ssh custody configuration (D-8). The private key half never enters
# the image; dind-entrypoint.sh materialises it on the /run/antiphon tmpfs at 0400 uid 1654,
# and stages the phone-home secret the same way (D-1) because a compose secret file arrives
# owned by the host uid at 0600 and uid 1654 cannot open it.
COPY docker/session-runner-grok/daemon.json /etc/docker/daemon.json
COPY docker/session-runner-grok/ssh_config /etc/antiphon/ssh_config
COPY docker/session-runner-grok/github_known_hosts /etc/antiphon/github_known_hosts
COPY docker/session-runner-grok/gitconfig /etc/gitconfig
COPY docker/session-runner-grok/github-credential.sh /usr/local/bin/antiphon-github-credential
RUN chown root:root /usr/local/bin/antiphon-github-credential \
    && chmod 0755 /usr/local/bin/antiphon-github-credential \
    && sh -n /usr/local/bin/antiphon-github-credential
COPY docker/session-runner-grok/dind-entrypoint.sh /usr/local/bin/antiphon-dind-entrypoint.sh
COPY docker/session-runner-grok/seed-claude-onboarding.mjs /usr/local/bin/antiphon-seed-claude-onboarding.mjs
# CARD-0604 D-17 (Cut B): the custody mechanism. Both helpers are root-owned 0755 and the
# sudoers drop-in is root-owned 0440; uid 1654 may run exactly these two commands and nothing
# else (G-35, G-40). They exist only in this stage -- the default runtime and receipt-probe
# targets must never carry them, which is what Default_runtime_excludes_custody_helpers guards.
COPY docker/session-runner-grok/antiphon-custody-enter.sh /usr/local/bin/antiphon-custody-enter
COPY --from=custody-placement-build --chown=0:0 /antiphon-custody-placement /usr/local/lib/antiphon-custody-placement
COPY --from=custody-placement-build --chown=0:1654 /antiphon-workspace-holder-probe /usr/local/lib/antiphon-workspace-holder-probe
COPY --from=custody-placement-build --chown=0:0 /antiphon-custody-placement-fixture /opt/antiphon-tests/antiphon-custody-placement-fixture
COPY docker/session-runner-grok/antiphon-custody-kill.sh /usr/local/bin/antiphon-custody-kill
COPY docker/session-runner-grok/antiphon-custody-common.sh /usr/local/lib/antiphon-custody-common.sh
COPY docker/session-runner-grok/sudoers-antiphon-custody /etc/sudoers.d/antiphon-custody
# V-28's four containment measurements, run in-image by the harness (CP-14) and by the
# server2 custody-containment case (CP-15). It is a measurement, not a privilege: it runs as
# uid 1654 and reaches the helpers exactly the way a pty-host does.
COPY docker/session-runner-grok/custody-containment-probe.sh /usr/local/bin/antiphon-custody-containment-probe
RUN chmod 0755 /usr/local/bin/antiphon-dind-entrypoint.sh \
 && chown 0:0 /usr/local/bin/antiphon-custody-enter /usr/local/bin/antiphon-custody-kill \
 && chmod 0755 /usr/local/bin/antiphon-custody-enter /usr/local/bin/antiphon-custody-kill \
 && chmod 0755 /usr/local/lib/antiphon-custody-placement \
 && chmod 0750 /usr/local/lib/antiphon-workspace-holder-probe \
 && setcap cap_dac_read_search,cap_sys_ptrace=ep /usr/local/lib/antiphon-workspace-holder-probe \
 && chown 0:0 /usr/local/lib/antiphon-custody-common.sh \
 && chmod 0444 /usr/local/lib/antiphon-custody-common.sh \
 && chmod 0755 /usr/local/bin/antiphon-custody-containment-probe \
 && chown 0:0 /etc/sudoers.d/antiphon-custody \
 && chmod 0440 /etc/sudoers.d/antiphon-custody \
 && visudo -c \
 && chmod 0644 /etc/docker/daemon.json /etc/antiphon/ssh_config /etc/antiphon/github_known_hosts /etc/gitconfig \
 && mkdir -p /home/app/.nuget /home/app/.npm \
 && chown 1654:1654 /home/app /home/app/.nuget /home/app/.npm \
 && docker --version \
 && docker compose version \
 && dockerd --version \
 && runc --version \
 && containerd --version \
 && iptables --version | grep -F 'legacy' \
 && dotnet --list-sdks | grep -E '^10\.' \
 && dotnet --list-runtimes | grep -F 'Microsoft.AspNetCore.App 9.' \
 && dotnet --list-runtimes | grep -F 'Microsoft.AspNetCore.App 10.' \
 && node --version \
 && env HOME=/tmp/claude-probe CLAUDE_CONFIG_DIR=/tmp/claude-probe DISABLE_AUTOUPDATER=1 claude --version | grep -F '2.1.354' \
 && rm -rf /tmp/claude-probe \
 && ssh -V \
 && git config --system --show-origin --get core.sshCommand | grep -F 'file:/etc/gitconfig' \
 && sudo --version \
 && setpriv --help | grep -F -- '--no-new-privs' \
 && getent group docker-nested \
 && pwsh -NoProfile -Command "Write-Output ok"
# The container starts as root so dind-entrypoint.sh can run dockerd; it drops the runner to
# uid 1654 with the docker-nested supplementary group (D-3 step 6). The base compose file and
# every other target stay non-root.
USER 0:0
ENTRYPOINT ["/usr/local/bin/antiphon-dind-entrypoint.sh"]
CMD ["dotnet", "Antiphon.SessionRunner.dll"]

FROM runtime-base AS runtime
