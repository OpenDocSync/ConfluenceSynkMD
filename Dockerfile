# syntax=docker/dockerfile:1

# Global dependency pins — refreshed monthly by
# .github/workflows/docker-manual-pin-check.yml.
ARG DRAWIO_VERSION=32.6.1

# ──────────────────────────────────────────────────────────────────────────────
# Stage 0: Build embedded Web UI (React + TypeScript + Tailwind -> wwwroot/)
# Runs on BUILDPLATFORM — ZERO Node.js lands in any final runtime image.
# ──────────────────────────────────────────────────────────────────────────────
FROM --platform=$BUILDPLATFORM node:26-alpine AS ui-build
WORKDIR /src/ConfluenceSynkMD.Web.Client
COPY src/ConfluenceSynkMD.Web.Client/package*.json ./
RUN npm ci --no-audit --no-fund
COPY src/ConfluenceSynkMD.Web.Client/ ./
RUN npm run build

# ──────────────────────────────────────────────────────────────────────────────
# Stage 1: Build .NET 11 application (runs natively on BUILDPLATFORM)
# Also extracts DejaVuSans.ttf (~750 KB) so chiseled distroless runtime images
# can render crisp Mermaid SVG text via Svg.Skia without installing fontconfig.
# ──────────────────────────────────────────────────────────────────────────────
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0@sha256:df45bb838cf806ad4436aac1bf2246187824dd6b87c7c6d08b35238a33a57112 AS build
ARG TARGETARCH
WORKDIR /src

# Extract a single clean Unicode sans-serif font (~750 KB) for Svg.Skia in chiseled images
RUN apt-get update && apt-get install -y --no-install-recommends fonts-dejavu-core \
    && rm -rf /var/lib/apt/lists/*

# Copy solution and project files first for Docker layer caching
COPY *.slnx ./
COPY src/ConfluenceSynkMD/ConfluenceSynkMD.csproj src/ConfluenceSynkMD/
RUN RID=$([ "${TARGETARCH:-amd64}" = "arm64" ] && echo linux-arm64 || echo linux-x64) \
    && dotnet restore src/ConfluenceSynkMD/ConfluenceSynkMD.csproj -r "${RID}"

# Copy C# sources + pre-built SPA static assets and publish for exact Linux RID
# (avoids bundling ~470 MB of unused Windows/macOS/musl native SkiaSharp assets,
# and strips PDB debug symbols from the runtime layer).
COPY src/ConfluenceSynkMD/ src/ConfluenceSynkMD/
COPY --from=ui-build /src/ConfluenceSynkMD/wwwroot src/ConfluenceSynkMD/wwwroot
RUN RID=$([ "${TARGETARCH:-amd64}" = "arm64" ] && echo linux-arm64 || echo linux-x64) \
    && dotnet publish src/ConfluenceSynkMD/ConfluenceSynkMD.csproj \
        -c Release -r "${RID}" --no-self-contained --no-restore \
        -p:DebugType=none -p:DebugSymbols=false \
        -o /app/publish \
    && mkdir -p /app/publish/fonts \
    && cp /usr/share/fonts/truetype/dejavu/DejaVuSans.ttf /app/publish/fonts/DejaVuSans.ttf

# ──────────────────────────────────────────────────────────────────────────────
# Chiseled distroless runtime base (.NET 11 Ubuntu 26.04 Chiseled + ICU + tzdata)
# ZERO apt, ZERO shell, ZERO Node.js, ZERO Chromium, ZERO TeX Live!
# Runs as built-in non-root $APP_UID (1654). Includes native C# Mermaid,
# native C# LaTeX, SkiaSharp image optimization, and embedded Web UI (~170 MB).
# ──────────────────────────────────────────────────────────────────────────────
FROM mcr.microsoft.com/dotnet/aspnet:11.0-resolute-chiseled-extra@sha256:d593c0a912867bbc887bc558ac2dce9bee7d78a37d9be693bec77e45a8a00d33 AS chiseled-base
WORKDIR /app
EXPOSE 5080

# ──────────────────────────────────────────────────────────────────────────────
# Full base: Ubuntu 26.04 + ONLY PlantUML (JRE + Graphviz) and Draw.io Desktop.
# Strips curl, unused Electron locales (~55 MB), man pages, and apt caches.
# Mermaid & LaTeX run natively in C# — no Node.js, Puppeteer Chromium, or TeX Live!
# ──────────────────────────────────────────────────────────────────────────────
FROM mcr.microsoft.com/dotnet/aspnet:11.0@sha256:529e320c926237e4e65460db697c580d8f83c0c573bb340e6846a7e8d46cb8bf AS full-base
ARG DRAWIO_VERSION
ARG TARGETARCH
WORKDIR /app
ENV DISPLAY=:99 \
    DRAWIO_CMD=drawio-headless
EXPOSE 5080

RUN useradd -m -u 1001 appuser \
    && DRAWIO_ARCH=$([ "${TARGETARCH:-amd64}" = "arm64" ] && echo arm64 || echo amd64) \
    && mkdir -p /usr/share/man/man1 \
    && apt-get update \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
        curl \
        ca-certificates \
        # PlantUML (JRE + Graphviz/PlantUML)
        default-jre-headless \
        plantuml \
        # Headless display + audio stub + session bus for drawio-desktop (Electron)
        xvfb \
        x11-utils \
        dbus \
        dbus-x11 \
        libasound2t64 \
    && curl -fsSL -o /tmp/drawio.deb \
        "https://github.com/jgraph/drawio-desktop/releases/download/v${DRAWIO_VERSION}/drawio-${DRAWIO_ARCH}-${DRAWIO_VERSION}.deb" \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends /tmp/drawio.deb \
    && apt-get purge -y --auto-remove curl \
    && find /opt/drawio/locales -type f ! -name 'en-US.pak' -delete 2>/dev/null || true \
    && rm -rf /tmp/drawio.deb /var/cache/apt/archives/* /var/lib/apt/lists/* /usr/share/doc/* /usr/share/man/*

COPY entrypoint.sh /usr/local/bin/entrypoint.sh
COPY drawio-headless.sh /usr/local/bin/drawio-headless
RUN chmod +x /usr/local/bin/entrypoint.sh /usr/local/bin/drawio-headless

# ──────────────────────────────────────────────────────────────────────────────
# Target 1: `slim` — ultra-lightweight chiseled distroless image (~170 MB)
# Includes native C# Mermaid + native C# LaTeX + embedded Web UI out of the box!
# Pair with a Kroki sidecar (CONFLUENCE__KROKIURL) for PlantUML & Draw.io.
# ──────────────────────────────────────────────────────────────────────────────
FROM chiseled-base AS slim
ENV CONFLUENCE_IMAGE_PROFILE=slim
COPY --chown=$APP_UID:$APP_UID --from=build /app/publish /app
USER $APP_UID
ENTRYPOINT ["dotnet", "/app/ConfluenceSynkMD.dll"]

# ──────────────────────────────────────────────────────────────────────────────
# Target 2: `standard` — default lightweight chiseled image (~170 MB)
# Native C# Mermaid + native C# LaTeX + Web UI with zero Node.js/Chromium/TeX Live.
# ──────────────────────────────────────────────────────────────────────────────
FROM chiseled-base AS standard
ENV CONFLUENCE_IMAGE_PROFILE=standard
COPY --chown=$APP_UID:$APP_UID --from=build /app/publish /app
USER $APP_UID
ENTRYPOINT ["dotnet", "/app/ConfluenceSynkMD.dll"]

# ──────────────────────────────────────────────────────────────────────────────
# Target 3: `full` (default) — full air-gapped offline diagram toolchain
# Native C# Mermaid + native C# LaTeX + local PlantUML & Draw.io (~1.75 GB, down from 5.9 GB).
# ──────────────────────────────────────────────────────────────────────────────
FROM full-base AS full
ENV CONFLUENCE_IMAGE_PROFILE=full
COPY --chown=appuser:appuser --from=build /app/publish /app
USER appuser
ENTRYPOINT ["/usr/local/bin/entrypoint.sh"]
