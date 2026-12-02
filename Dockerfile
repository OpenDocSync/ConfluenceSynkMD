# syntax=docker/dockerfile:1

# Global dependency pins — refreshed monthly by
# .github/workflows/docker-manual-pin-check.yml.
ARG NODEJS_MAJOR=22
ARG MERMAID_CLI_VERSION=12.0.0
ARG DRAWIO_VERSION=32.6.1

# ──────────────────────────────────────────────────────────────────────────────
# Stage 1: Build .NET application (runs natively on BUILDPLATFORM for fast cross-builds)
# ──────────────────────────────────────────────────────────────────────────────
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0@sha256:e362a8dbcd691522456da26a5198b8f3ca1d7641c95624fadc5e3e82678bd08a AS build
ARG TARGETARCH
WORKDIR /src

# Copy solution and project files first for Docker layer caching
COPY *.slnx ./
COPY src/ConfluenceSynkMD/ConfluenceSynkMD.csproj src/ConfluenceSynkMD/
RUN RID=$([ "${TARGETARCH:-amd64}" = "arm64" ] && echo linux-arm64 || echo linux-x64) \
    && dotnet restore src/ConfluenceSynkMD/ConfluenceSynkMD.csproj -r "${RID}"

# Copy source and publish framework-dependent for the exact target Linux RID
# (avoids bundling ~470 MB of unused Windows/macOS/musl native SkiaSharp assets).
COPY src/ src/
RUN RID=$([ "${TARGETARCH:-amd64}" = "arm64" ] && echo linux-arm64 || echo linux-x64) \
    && dotnet publish src/ConfluenceSynkMD/ConfluenceSynkMD.csproj \
        -c Release -r "${RID}" --no-self-contained -o /app/publish --no-restore

# ──────────────────────────────────────────────────────────────────────────────
# Internal base stages (tool layers cached independently of C# source edits)
# ──────────────────────────────────────────────────────────────────────────────
FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:aec87aa74ddf129da573fa69f42f229a23c953a1c6fdecedea1aa6b1fe147d76 AS runtime-base
WORKDIR /app
RUN useradd -m -u 1001 appuser

FROM runtime-base AS standard-base
ARG NODEJS_MAJOR
ARG MERMAID_CLI_VERSION
ENV PUPPETEER_CACHE_DIR=/opt/puppeteer

# Install Chromium runtime libraries + Node.js LTS + mermaid-cli with a SINGLE
# headless browser stored outside /app (zero chown duplication, no npm cache).
RUN apt-get update && apt-get install -y --no-install-recommends \
        curl \
        ca-certificates \
        gnupg \
        unzip \
        libnss3 \
        libatk1.0-0t64 \
        libatk-bridge2.0-0t64 \
        libcups2t64 \
        libdrm2 \
        libxkbcommon0 \
        libxcomposite1 \
        libxdamage1 \
        libxfixes3 \
        libxrandr2 \
        libgbm1 \
        libpango-1.0-0 \
        libcairo2 \
        libasound2t64 \
        libxshmfence1 \
        libxss1 \
        fonts-liberation \
        fonts-noto-color-emoji \
    && install -d -m 0755 /etc/apt/keyrings \
    && curl -fsSL https://deb.nodesource.com/gpgkey/nodesource-repo.gpg.key \
        | gpg --dearmor -o /etc/apt/keyrings/nodesource.gpg \
    && chmod 0644 /etc/apt/keyrings/nodesource.gpg \
    && echo "deb [signed-by=/etc/apt/keyrings/nodesource.gpg] https://deb.nodesource.com/node_${NODEJS_MAJOR}.x nodistro main" \
        > /etc/apt/sources.list.d/nodesource.list \
    && apt-get update \
    && apt-get install -y --no-install-recommends nodejs \
    && mkdir -p "${PUPPETEER_CACHE_DIR}" \
    && PUPPETEER_SKIP_DOWNLOAD=true npm install -g --omit=dev --no-audit --no-fund "@mermaid-js/mermaid-cli@${MERMAID_CLI_VERSION}" \
    && /usr/lib/node_modules/@mermaid-js/mermaid-cli/node_modules/.bin/puppeteer browsers install chrome-headless-shell \
    && chmod -R a+rX "${PUPPETEER_CACHE_DIR}" \
    && npm cache clean --force \
    && rm -rf /root/.npm /root/.cache /tmp/* /var/lib/apt/lists/*

FROM standard-base AS full-base
ARG DRAWIO_VERSION
ARG TARGETARCH
ENV DISPLAY=:99 \
    DRAWIO_CMD=drawio-headless

RUN DRAWIO_ARCH=$([ "${TARGETARCH:-amd64}" = "arm64" ] && echo arm64 || echo amd64) \
    && curl -fsSL -o /tmp/drawio.deb \
        "https://github.com/jgraph/drawio-desktop/releases/download/v${DRAWIO_VERSION}/drawio-${DRAWIO_ARCH}-${DRAWIO_VERSION}.deb" \
    && mkdir -p /usr/share/man/man1 \
    && apt-get update \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
        # PlantUML (JRE + Graphviz/PlantUML)
        default-jre-headless \
        plantuml \
        # Minimal LaTeX rendering (LatexRenderer uses base article + gs bbox)
        texlive-latex-base \
        texlive-fonts-recommended \
        ghostscript \
        # Headless display + session bus for drawio-desktop (Electron)
        xvfb \
        x11-utils \
        dbus \
        dbus-x11 \
        /tmp/drawio.deb \
    && rm -rf /tmp/drawio.deb /var/lib/apt/lists/* /usr/share/doc/* /usr/share/man/*

COPY entrypoint.sh /usr/local/bin/entrypoint.sh
COPY drawio-headless.sh /usr/local/bin/drawio-headless
RUN chmod +x /usr/local/bin/entrypoint.sh /usr/local/bin/drawio-headless

# ──────────────────────────────────────────────────────────────────────────────
# Target 1: `slim` — ultra-lightweight runtime (~365 MB uncompressed / ~120 MB pull)
# Pair with a Kroki sidecar (CONFLUENCE__KROKIURL=http://kroki:8000) for
# zero-bloat Mermaid, PlantUML, and Draw.io rendering (see docker-compose.yml).
# ──────────────────────────────────────────────────────────────────────────────
FROM runtime-base AS slim
ENV CONFLUENCE_IMAGE_PROFILE=slim
COPY --chown=appuser:appuser --from=build /app/publish /app
USER appuser
ENTRYPOINT ["dotnet", "/app/ConfluenceSynkMD.dll"]

# ──────────────────────────────────────────────────────────────────────────────
# Target 2: `standard` — Mermaid offline rendering (~2.0 GB uncompressed)
# No Java, TeX Live, Electron, or Xvfb startup overhead.
# ──────────────────────────────────────────────────────────────────────────────
FROM standard-base AS standard
ENV CONFLUENCE_IMAGE_PROFILE=standard
COPY --chown=appuser:appuser --from=build /app/publish /app
USER appuser
ENTRYPOINT ["dotnet", "/app/ConfluenceSynkMD.dll"]

# ──────────────────────────────────────────────────────────────────────────────
# Target 3: `full` (default) — full air-gapped offline diagram toolchain
# All 4 local renderers (Mermaid, Draw.io, PlantUML, LaTeX) without bloat.
# ──────────────────────────────────────────────────────────────────────────────
FROM full-base AS full
ENV CONFLUENCE_IMAGE_PROFILE=full
COPY --chown=appuser:appuser --from=build /app/publish /app
USER appuser
ENTRYPOINT ["/usr/local/bin/entrypoint.sh"]
