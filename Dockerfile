# syntax=docker/dockerfile:1

# Global dependency pins — refreshed monthly by
# .github/workflows/docker-manual-pin-check.yml.
ARG DRAWIO_VERSION=32.6.1

# ──────────────────────────────────────────────────────────────────────────────
# Stage 0: Build embedded Web UI (React + TypeScript + Tailwind -> wwwroot/)
# Runs on BUILDPLATFORM — ZERO Node.js lands in any final runtime image.
# ──────────────────────────────────────────────────────────────────────────────
FROM --platform=$BUILDPLATFORM node:25-alpine AS ui-build
WORKDIR /src/ConfluenceSynkMD.Web.Client
COPY src/ConfluenceSynkMD.Web.Client/package*.json ./
RUN npm ci --no-audit --no-fund
COPY src/ConfluenceSynkMD.Web.Client/ ./
RUN npm run build

# ──────────────────────────────────────────────────────────────────────────────
# Stage 1: Build .NET 11 application (runs natively on BUILDPLATFORM)
# ──────────────────────────────────────────────────────────────────────────────
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0@sha256:df45bb838cf806ad4436aac1bf2246187824dd6b87c7c6d08b35238a33a57112 AS build
ARG TARGETARCH
WORKDIR /src

# Copy solution and project files first for Docker layer caching
COPY *.slnx ./
COPY src/ConfluenceSynkMD/ConfluenceSynkMD.csproj src/ConfluenceSynkMD/
RUN RID=$([ "${TARGETARCH:-amd64}" = "arm64" ] && echo linux-arm64 || echo linux-x64) \
    && dotnet restore src/ConfluenceSynkMD/ConfluenceSynkMD.csproj -r "${RID}"

# Copy C# sources + pre-built SPA static assets and publish for exact Linux RID
# (avoids bundling ~470 MB of unused Windows/macOS/musl native SkiaSharp assets).
COPY src/ConfluenceSynkMD/ src/ConfluenceSynkMD/
COPY --from=ui-build /src/ConfluenceSynkMD/wwwroot src/ConfluenceSynkMD/wwwroot
RUN RID=$([ "${TARGETARCH:-amd64}" = "arm64" ] && echo linux-arm64 || echo linux-x64) \
    && dotnet publish src/ConfluenceSynkMD/ConfluenceSynkMD.csproj \
        -c Release -r "${RID}" --no-self-contained -o /app/publish --no-restore

# ──────────────────────────────────────────────────────────────────────────────
# Internal runtime base (.NET 11 + minimal fonts for native C# Mermaider/Svg.Skia)
# Includes built-in native C# Mermaid (Mermaider+Svg.Skia), native C# LaTeX
# (CSharpMath.SkiaSharp), SkiaSharp image optimization, and embedded Web UI.
# ZERO Node.js, ZERO Chromium, ZERO TeX Live, ZERO Ghostscript!
# ──────────────────────────────────────────────────────────────────────────────
FROM mcr.microsoft.com/dotnet/aspnet:11.0@sha256:529e320c926237e4e65460db697c580d8f83c0c573bb340e6846a7e8d46cb8bf AS runtime-base
WORKDIR /app
RUN apt-get update && apt-get install -y --no-install-recommends \
        libfontconfig1 \
        fonts-dejavu-core \
        fonts-liberation \
    && rm -rf /var/lib/apt/lists/* \
    && useradd -m -u 1001 appuser
EXPOSE 5080

# ──────────────────────────────────────────────────────────────────────────────
# Full base: adds ONLY PlantUML (JRE + Graphviz) and Draw.io Desktop (Electron + Xvfb).
# Mermaid & LaTeX run natively in C# — no Node.js, Puppeteer Chromium, or TeX Live!
# ──────────────────────────────────────────────────────────────────────────────
FROM runtime-base AS full-base
ARG DRAWIO_VERSION
ARG TARGETARCH
ENV DISPLAY=:99 \
    DRAWIO_CMD=drawio-headless

RUN DRAWIO_ARCH=$([ "${TARGETARCH:-amd64}" = "arm64" ] && echo arm64 || echo amd64) \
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
    && rm -rf /tmp/drawio.deb /var/lib/apt/lists/* /usr/share/doc/* /usr/share/man/*

COPY entrypoint.sh /usr/local/bin/entrypoint.sh
COPY drawio-headless.sh /usr/local/bin/drawio-headless
RUN chmod +x /usr/local/bin/entrypoint.sh /usr/local/bin/drawio-headless

# ──────────────────────────────────────────────────────────────────────────────
# Target 1: `slim` — ultra-lightweight runtime (~430 MB uncompressed / ~130 MB pull)
# Includes native C# Mermaid + native C# LaTeX + embedded Web UI out of the box!
# Pair with a Kroki sidecar (CONFLUENCE__KROKIURL) for PlantUML & Draw.io.
# ──────────────────────────────────────────────────────────────────────────────
FROM runtime-base AS slim
ENV CONFLUENCE_IMAGE_PROFILE=slim
COPY --chown=appuser:appuser --from=build /app/publish /app
USER appuser
ENTRYPOINT ["dotnet", "/app/ConfluenceSynkMD.dll"]

# ──────────────────────────────────────────────────────────────────────────────
# Target 2: `standard` — default lightweight image (~430 MB uncompressed)
# Native C# Mermaid + native C# LaTeX + Web UI with zero Node.js/Chromium/TeX Live.
# ──────────────────────────────────────────────────────────────────────────────
FROM runtime-base AS standard
ENV CONFLUENCE_IMAGE_PROFILE=standard
COPY --chown=appuser:appuser --from=build /app/publish /app
USER appuser
ENTRYPOINT ["dotnet", "/app/ConfluenceSynkMD.dll"]

# ──────────────────────────────────────────────────────────────────────────────
# Target 3: `full` (default) — full air-gapped offline diagram toolchain
# Native C# Mermaid + native C# LaTeX + local PlantUML & Draw.io (~1.5 GB, down from 5.9 GB).
# ──────────────────────────────────────────────────────────────────────────────
FROM full-base AS full
ENV CONFLUENCE_IMAGE_PROFILE=full
COPY --chown=appuser:appuser --from=build /app/publish /app
USER appuser
ENTRYPOINT ["/usr/local/bin/entrypoint.sh"]
