# CARD-2623 witness: the holder probe under real thread churn, an unreadable live thread and
# a cwd holder. Test-only; the production Dockerfile and image never build or run it.
FROM mcr.microsoft.com/dotnet/aspnet:9.0
RUN apt-get update \
 && apt-get install -y --no-install-recommends gcc libc6-dev \
 && rm -rf /var/lib/apt/lists/*
COPY antiphon-workspace-holder-probe.c holder-probe-race-helper.c /src/
COPY holder-probe-race.sh /holder-probe-race.sh
RUN cc -std=c11 -O2 -Wall -Wextra -Werror -D_FORTIFY_SOURCE=2 \
      -fstack-protector-strong -fPIE -pie -Wl,-z,relro,-z,now \
      /src/antiphon-workspace-holder-probe.c -o /antiphon-workspace-holder-probe
RUN cc -O2 -pthread /src/holder-probe-race-helper.c -o /holder-probe-race-helper
CMD ["sh", "/holder-probe-race.sh"]
