# CARD-0590 server image. SDK 10 publish, ASP.NET 9 runtime, linux-x64.
# The last stage is the runtime image. Tests do not ship, and the SDK ships only when RUNTIME_BASE selects it.
ARG SOURCE_REVISION=unknown
# GitHub #246: the review engine's dependency graph restores a .NET project that has no packages.lock.json (GitHub #222), and
# that restore needs a .NET SDK, which the default ASP.NET runtime base does not have. Without one the graph shows declared
# versions and says once that the restore is unavailable. For an image whose restore works, build with
#   --build-arg RUNTIME_BASE=mcr.microsoft.com/dotnet/sdk:9.0
# The SDK image is built on the same aspnet:9.0 bookworm base (the git-build stage's libraries match), so the server runs the
# same; the image is several hundred MB larger. It restores projects up to net9.0. Or mount an SDK and set
# Review:DependencyGraph:DotnetPath to its dotnet.
ARG RUNTIME_BASE=mcr.microsoft.com/dotnet/aspnet:9.0
# CARD-1260: the server runs LandingGit and the guarded removals, so it needs Git at or above the
# floor in docker/git-minimum-version.sh. Debian bookworm ships 2.39.5 and bookworm-backports carries
# no git, so this image builds the same pinned release as docker/session-runner-grok/Dockerfile,
# verified by its kernel.org SHA-256 before it is unpacked. Raise both images together.
ARG GIT_VERSION=2.47.3
ARG GIT_SHA256=c073471530e92b716641ea2b381fcd0ece53eea9a76a9c5415f93f89e870dd5f

FROM node:22-bookworm AS client-build
WORKDIR /src/client
COPY client/package.json client/package-lock.json ./
RUN npm ci
COPY client/ ./
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS server-build
ARG SOURCE_REVISION=unknown
WORKDIR /src
ARG RELEASE_TAG
COPY global.json version.json Directory.Build.props Directory.Build.targets ./
COPY src/ src/
COPY server/ server/
COPY scripts/lib/*.cs scripts/lib/
COPY scripts/lib/Antiphon.Nightly/ReleaseGateTag.cs scripts/lib/Antiphon.Nightly/
COPY docker/stack/init-state.sh /stack/init-state.sh
RUN dotnet publish server/Antiphon.Server.csproj -c Release -r linux-x64 --self-contained false -p:SourceRevisionId=$SOURCE_REVISION ${RELEASE_TAG:+"-p:InformationalVersion=$RELEASE_TAG+$SOURCE_REVISION"} -o /publish

# Built on the runtime's own base so the binary links against the same bookworm libraries.
# sysconfdir=/etc keeps /etc/gitconfig the system config, where Debian's git read it.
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

FROM ${RUNTIME_BASE} AS runtime
ARG SOURCE_REVISION=unknown
ARG GIT_VERSION
LABEL org.opencontainers.image.revision="${SOURCE_REVISION}"
WORKDIR /app
USER root
RUN apt-get update \
 && apt-get install -y --no-install-recommends curl ca-certificates libcurl3-gnutls libexpat1 zlib1g \
 && rm -rf /var/lib/apt/lists/* \
 && curl --version
# Review engine in Docker (docker-compose.review.yml): optional Claude Code CLI for the cli reviewer
# transport and the claude-cli decision/completion dialects. Off by default, so a default build is the
# same image as before. The native linux-x64 binary is pinned by version AND its published SHA-256,
# the same pair as docker/session-runner-grok/Dockerfile: raise both together, never drop the check.
# No credential is ever a layer: claude signs in at run time from CLAUDE_CODE_OAUTH_TOKEN
# (`claude setup-token`) or ANTHROPIC_API_KEY in the container's environment.
ARG INSTALL_CLAUDE_CODE=false
ARG CLAUDE_CODE_VERSION=2.1.354
ARG CLAUDE_CODE_SHA256=90de4f327e39b750d9592f5c5254b398f43b5dbc6faa91dc688b7006966ed7e5
RUN if [ "${INSTALL_CLAUDE_CODE}" = "true" ]; then \
      mkdir -p /tmp/claude-install \
   && curl -fsSL -o /tmp/claude-install/claude "https://downloads.claude.ai/claude-code-releases/${CLAUDE_CODE_VERSION}/linux-x64/claude" \
   && echo "${CLAUDE_CODE_SHA256}  /tmp/claude-install/claude" | sha256sum -c - \
   && install -m 0755 /tmp/claude-install/claude /usr/local/bin/claude \
   && env HOME=/tmp/claude-install CLAUDE_CONFIG_DIR=/tmp/claude-install/cfg DISABLE_AUTOUPDATER=1 /usr/local/bin/claude --version | grep -F "${CLAUDE_CODE_VERSION}" \
   && rm -rf /tmp/claude-install; \
    elif [ "${INSTALL_CLAUDE_CODE}" != "false" ]; then \
      echo "INSTALL_CLAUDE_CODE must be true or false, not '${INSTALL_CLAUDE_CODE}'" >&2; exit 1; \
    fi
ENV DISABLE_AUTOUPDATER=1
# CARD-1260: the pinned Git (see git-build) replaces Debian's 2.39.5; no apt git is installed.
COPY --from=git-build /opt/git-root/usr/local/ /usr/local/
COPY docker/git-minimum-version.sh /usr/local/share/antiphon/git-minimum-version.sh
RUN test "$(command -v git)" = /usr/local/bin/git \
 && git --version | grep -F "git version ${GIT_VERSION}" \
 && sh /usr/local/share/antiphon/git-minimum-version.sh \
 && test -x /usr/local/libexec/git-core/git-remote-https
COPY --from=server-build /publish ./
COPY --from=server-build /stack/init-state.sh /stack/init-state.sh
COPY --from=client-build /src/client/dist ./wwwroot
RUN chmod 0755 /stack/init-state.sh \
 && test -f /app/Antiphon.Server.dll \
 && test -f /app/wwwroot/index.html
# CARD-1776: the runner's credential helper, pinned GitHub host keys, and a system
# gitconfig that names the helper. The token directory is a read-only mount, not a layer.
COPY docker/session-runner-grok/github-credential.sh /usr/local/bin/antiphon-github-credential
COPY docker/session-runner-grok/github_known_hosts /etc/antiphon/github_known_hosts
COPY docker/server/gitconfig /etc/gitconfig
RUN chown root:root /usr/local/bin/antiphon-github-credential \
 && chmod 0755 /usr/local/bin/antiphon-github-credential \
 && sh -n /usr/local/bin/antiphon-github-credential \
 && chmod 0644 /etc/antiphon/github_known_hosts /etc/gitconfig \
 && git config --file /etc/gitconfig --get credential.https://github.com.helper \
    | grep -F '/usr/local/bin/antiphon-github-credential'
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
HEALTHCHECK CMD curl -fsS http://127.0.0.1:8080/health || exit 1
USER 1654:1654
ENTRYPOINT ["dotnet", "Antiphon.Server.dll"]
