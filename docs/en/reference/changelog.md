# Changelog

All notable changes to ConfluenceSynkMD are documented here.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project follows [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

---

## [0.1.1] - 2026-12-02

Patch release resolving the v0.1.0 Draw.io container rendering known issue, fixing Markdown ↔ Confluence round-trip content fidelity bugs, patching the AngleSharp advisory, and refreshing runtime, NuGet, and CI dependencies.

### Fixed

- **Draw.io headless rendering in Docker:** `drawio-headless.sh` now passes Electron/Chromium flags (`--no-sandbox`, `--disable-gpu`, `--disable-dev-shm-usage`) after drawio's export arguments and input path (`"$@"`), resolving the v0.1.0 known issue (`Error: input file/directory not found`). `DrawioRenderer` enforces the same ordering for custom `DRAWIO_CMD` invocations, and `doctor --renderers-only` now verifies all four renderers (Mermaid, Draw.io, PlantUML, LaTeX).
- **Soft line breaks on upload:** `LineBreakInlineRenderer` now emits literal newlines for soft breaks so paragraph-internal line wraps no longer mash words together.
- **CDATA `]]>` escaping in code blocks:** `CodeBlockRenderer` splits `]]>` across adjacent CDATA sections and `MarkdownTransformStep` resolves them using per-document nonce-scoped placeholders without colliding with literal placeholder text or truncating trailing `]]>`.
- **Plain Markdown blockquotes:** Plain quotes (`> Quote`, including empty `>`) now round-trip as `<blockquote>` / `>` instead of being rewritten to `[!NOTE]` info macros.
- **Inline formatting inside link text:** `MarkdownTransformStep` recurses into `<a>` children so `<strong>`, `<em>`, and `<code>` survive downloads.
- **Table cells with embedded newlines:** Internal whitespace inside downloaded table cells collapses to single spaces so rows stay intact.
- **Typed GitHub alerts:** `QuoteBlockRenderer` reads Markdig's typed `AlertBlock.Kind` directly.
- **Mermaid temp-file cleanup:** `MermaidRenderer` writes a per-run `puppeteer-config-<guid>.json` and cleans it up in `finally`.

### Changed

- **Docker runtime toolchain refreshed:** updated pinned `.NET 10` base image digests, `@mermaid-js/mermaid-cli` `12.0.0`, and `drawio-desktop` `32.6.1`.
- **NuGet & CI dependencies updated:** `AngleSharp` `1.11.0`, `System.CommandLine` `2.0.8`, `Markdig` `1.2.0`, `YamlDotNet` `17.1.0`, `Microsoft.Extensions.*` `10.0.8`, `FluentAssertions` `8.10.0`, `coverlet` `10.0.0`, `Microsoft.NET.Test.Sdk` `18.5.1`, and Node 24-compatible GitHub Actions workflows.
- **Build & test quality:** resolved all compiler/analyzer warnings (`CA1869`, `CA1861`) and added `DoctorCommand` unit tests (92.08% line coverage).

### Security

- **Patched `AngleSharp` (`1.4.0` → `1.11.0`)** resolving [GHSA-pgww-w46g-26qg](https://github.com/advisories/GHSA-pgww-w46g-26qg) (CVE-2026-54570).
- *Note on `SixLabors.ImageSharp`:* held at `3.1.12` in `v0.1.1` because `4.0.0` (`3.2.0+`) introduces build-time proprietary license key checks (`sixlabors.lic`); replacing it with a permissively licensed library is tracked for `v0.2`.

---

## [0.1.0] - 2026-05-05

The first published, signed, multi-arch release. ConfluenceSynkMD ships as a single Docker image with the full diagram toolchain preinstalled — no host-side Node, Java, TeX Live, or drawio installs required.

### Added

- **Full diagram toolchain in the runtime image** (Mermaid + Chromium, PlantUML + JRE, TeX Live + Ghostscript without ImageMagick, drawio-desktop + Xvfb).
- **Container entrypoint (`entrypoint.sh`)** with shared `Xvfb :99` display server.
- **`doctor` subcommand** for runtime renderer and Confluence authentication self-tests.
- **`init` subcommand** first-run configuration wizard validated via `IConfluenceHealthCheck`.
- **Signed multi-arch GHCR release workflow** (`release-container.yml`) with cosign keyless OIDC, SBOM, SLSA provenance, and emergency yank workflow (`release-yank.yml`).
- **Composite GitHub Action** (`action.yml`) wrapping the published image.
- **Legacy CLI migration check (`CliMigrationCheck`)** printing a migration table for removed `--mode` / `--local` flags.

### Changed

- **Subcommand CLI tree:** replaced `--mode Upload|Download|LocalExport` and `--local` with `upload`, `download`, `local`, `doctor`, and `init`.
- **`LatexRenderer` invokes Ghostscript directly**, dropping ImageMagick (~80 MB saved).

### Known Issues

- Draw.io container-headless export was unreliable in `v0.1.0` — **fixed in `v0.1.1`**.
