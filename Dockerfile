# Playback tools. Bump these to pick up YouTube fixes (yt-dlp especially):
#   docker build --build-arg YTDLP_VERSION=<release tag> .
ARG YTDLP_VERSION=2026.12.12
# yt-dlp needs a JavaScript runtime (Deno 2.3+) to solve YouTube's challenges.
ARG DENO_VERSION=2.9.9
# ffmpeg 8.1+ is required for bounded HTTP range requests (-request_size).
ARG FFMPEG_VERSION=9.1

FROM denoland/deno:bin-${DENO_VERSION} AS deno
FROM mwader/static-ffmpeg:${FFMPEG_VERSION} AS ffmpeg

# Official standalone yt-dlp build (bundles its YouTube challenge solver),
# verified against the checksums published with the release.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS ytdlp
ARG YTDLP_VERSION
ARG TARGETARCH
RUN set -eu; \
    case "${TARGETARCH:-amd64}" in \
      amd64) asset=yt-dlp_linux ;; \
      arm64) asset=yt-dlp_linux_aarch64 ;; \
      *) echo "unsupported architecture: ${TARGETARCH}" >&2; exit 1 ;; \
    esac; \
    base="https://github.com/yt-dlp/yt-dlp/releases/download/${YTDLP_VERSION}"; \
    curl -fsSLo /yt-dlp "${base}/${asset}"; \
    curl -fsSLo /SHA2-256SUMS "${base}/SHA2-256SUMS"; \
    echo "$(grep " ${asset}\$" /SHA2-256SUMS | cut -d' ' -f1)  /yt-dlp" | sha256sum -c -; \
    chmod 755 /yt-dlp

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY BluKube.slnx ./
COPY src/BluKube.Contracts/BluKube.Contracts.csproj src/BluKube.Contracts/
COPY src/BluKube.Client.Core/BluKube.Client.Core.csproj src/BluKube.Client.Core/
COPY src/BluKube.Tui.Rendering/BluKube.Tui.Rendering.csproj src/BluKube.Tui.Rendering/
COPY src/BluKube.Server/BluKube.Server.csproj src/BluKube.Server/
COPY src/BluKube.Tui/BluKube.Tui.csproj src/BluKube.Tui/
COPY src/BluKube.Server.Tests/BluKube.Server.Tests.csproj src/BluKube.Server.Tests/
RUN dotnet restore src/BluKube.Server/BluKube.Server.csproj \
    && dotnet restore src/BluKube.Server.Tests/BluKube.Server.Tests.csproj

COPY . .
RUN dotnet publish src/BluKube.Server/BluKube.Server.csproj -c Release -o /app/publish --no-restore
# Integration tests need yt-dlp, ffmpeg and network access; they run in the
# integration-test stage instead.
RUN dotnet test src/BluKube.Server.Tests/BluKube.Server.Tests.csproj --no-restore --filter "Category!=Integration"

# Opt-in: tests against real YouTube with the same tools the server ships.
#   docker build --target integration-test -t blukube-it . && docker run --rm blukube-it
FROM build AS integration-test
COPY --from=deno /deno /usr/local/bin/deno
COPY --from=ffmpeg /ffmpeg /usr/local/bin/ffmpeg
COPY --from=ytdlp /yt-dlp /usr/local/bin/yt-dlp
CMD ["dotnet", "test", "src/BluKube.Server.Tests/BluKube.Server.Tests.csproj", "--no-restore", "--filter", "Category=Integration", "--logger", "console;verbosity=normal"]

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

RUN apt-get update \
    && apt-get install -y --no-install-recommends ca-certificates curl \
    && apt-get clean \
    && rm -rf /var/lib/apt/lists/*

COPY --from=deno /deno /usr/local/bin/deno
COPY --from=ffmpeg /ffmpeg /usr/local/bin/ffmpeg
COPY --from=ytdlp /yt-dlp /usr/local/bin/yt-dlp

RUN useradd --create-home --shell /bin/bash --uid 1001 blukube

COPY --from=build /app/publish ./
RUN mkdir -p /var/lib/blukube \
    && chown -R blukube:blukube /app /var/lib/blukube

USER blukube
VOLUME /var/lib/blukube

ENV BLUKUBE_BIND=0.0.0.0:8765
EXPOSE 8765

HEALTHCHECK --interval=30s --timeout=5s --retries=3 \
    CMD curl -sf http://127.0.0.1:8765/health || exit 1

ENTRYPOINT ["dotnet", "BluKube.Server.dll"]
