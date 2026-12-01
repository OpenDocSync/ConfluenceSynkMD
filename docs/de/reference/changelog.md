# Änderungsprotokoll

Alle bemerkenswerten Änderungen an ConfluenceSynkMD werden hier dokumentiert.

Das Format basiert auf [Keep a Changelog](https://keepachangelog.com/de/1.1.0/), und dieses Projekt folgt [Semantischer Versionierung](https://semver.org/lang/de/spec/v2.0.0.html).

---

## [0.1.1] - 2026-12-02

Patch-Release, das das bekannte Draw.io-Container-Problem aus v0.1.0 behebt, Round-Trip-Fidelity-Fehler zwischen Markdown und Confluence Storage Format beseitigt, die AngleSharp-Sicherheitslücke schließt und Runtime-, NuGet- sowie CI-Abhängigkeiten aktualisiert.

### Behoben

- **Draw.io Headless-Rendering im Docker-Image:** `drawio-headless.sh` übergibt Electron-/Chromium-Flags (`--no-sandbox`, `--disable-gpu`, `--disable-dev-shm-usage`) nun **nach** den Draw.io-Export-Argumenten und dem Eingabepfad (`"$@"`). Damit ist das bekannte v0.1.0-Problem (`Error: input file/directory not found`) behoben. `DrawioRenderer` erzwingt dieselbe Reihenfolge für benutzerdefinierte `DRAWIO_CMD`-Aufrufe, und `doctor --renderers-only` prüft nun alle vier Renderer (Mermaid, Draw.io, PlantUML, LaTeX) im Release-Smoke-Gate.
- **Weiche Zeilenumbrüche beim Upload:** `LineBreakInlineRenderer` gibt für Soft-Breaks nun echte Zeilenumbrüche aus, sodass Wörter über Absatzzeilen hinweg nicht mehr verschmelzen.
- **CDATA-Escaping (`]]>`) in Code-Blöcken:** `CodeBlockRenderer` teilt `]]>` sauber auf zwei CDATA-Blöcke auf und `MarkdownTransformStep` löst Platzhalter per dokumentweiter Nonce (`CDATA_PLACEHOLDER_<guid>_<index>`) kollisionsfrei und ohne Kürzung von abschließendem `]]>` wieder auf.
- **Normale Markdown-Blockquotes:** Gewöhnliche Zitate (`> Zitat`, inklusive leerer `>`) werden als `<blockquote>` / `>` round-tripped statt stillschweigend in `[!NOTE]`-Makros umgewandelt zu werden.
- **Inline-Formatierung in Linktexten:** `MarkdownTransformStep` traversiert `<a>`-Kindelemente rekursiv, sodass `<strong>`, `<em>` und `<code>` beim Download erhalten bleiben.
- **Tabellenzellen mit Zeilenumbrüchen:** Interne Zeilenumbrüche in heruntergeladenen Tabellenzellen werden normalisiert, damit Tabellenzeilen intakt bleiben.
- **Typisierte GitHub-Alerts:** `QuoteBlockRenderer` wertet Markdigs typisiertes `AlertBlock.Kind` direkt aus.
- **Aufräumen temporärer Mermaid-Dateien:** `MermaidRenderer` legt pro Lauf eine eindeutige `puppeteer-config-<guid>.json` an und löscht sie im `finally`-Block.

### Geändert

- **Docker-Runtime-Toolchain aktualisiert:** gepinnte `.NET 10`-Basisimage-Digests, `@mermaid-js/mermaid-cli` `12.0.0` und `drawio-desktop` `32.6.1`.
- **NuGet- und CI-Abhängigkeiten aktualisiert:** `AngleSharp` `1.11.0`, `System.CommandLine` `2.0.8`, `Markdig` `1.2.0`, `YamlDotNet` `17.1.0`, `Microsoft.Extensions.*` `10.0.8`, `FluentAssertions` `8.10.0`, `coverlet` `10.0.0`, `Microsoft.NET.Test.Sdk` `18.5.1` sowie Node-24-kompatible GitHub-Actions-Workflows.
- **Build- und Testqualität:** Alle Compiler-/Analyzer-Warnungen (`CA1869`, `CA1861`) behoben und Unit-Tests für `DoctorCommand` ergänzt (92,08 % Line Coverage).

### Sicherheit

- **`AngleSharp` aktualisiert (`1.4.0` → `1.11.0`)**, schließt [GHSA-pgww-w46g-26qg](https://github.com/advisories/GHSA-pgww-w46g-26qg) (CVE-2026-54570).
- *Hinweis zu `SixLabors.ImageSharp`:* bleibt in `v0.1.1` bewusst auf `3.1.12`, da `4.0.0` (und `3.2.0+`) proprietäre Lizenzschlüssel zur Build-Zeit erzwingt (`sixlabors.lic`); der Wechsel auf eine permissiv lizenzierte Alternative ist für `v0.2` vorgesehen.

---

## [0.1.0] - 2026-05-05

Erstes veröffentlichtes, signiertes Multi-Arch-Release. ConfluenceSynkMD wird als einzelnes Docker-Image mit vollständiger Diagramm-Toolchain ausgeliefert — ohne lokale Installation von Node, Java, TeX Live oder draw.io.

### Hinzugefügt

- **Vollständige Diagramm-Toolchain im Runtime-Image** (Mermaid + Chromium, PlantUML + JRE, TeX Live + Ghostscript ohne ImageMagick, drawio-desktop + Xvfb).
- **Container-Entrypoint (`entrypoint.sh`)** mit dauerhaftem `Xvfb :99` Display-Server.
- **`doctor`-Subkommando** für Laufzeit-Selbsttests von Renderern und Confluence-Authentifizierung.
- **`init`-Subkommando** als Konfigurations-Wizard mit Validierung über `IConfluenceHealthCheck`.
- **Signierter Multi-Arch-GHCR-Release-Workflow** (`release-container.yml`) mit Cosign Keyless OIDC, SBOM, SLSA-Provenance und Notfall-Yank-Workflow (`release-yank.yml`).
- **Composite GitHub Action** (`action.yml`) rund um das veröffentlichte Container-Image.
- **CLI-Migrationsprüfung (`CliMigrationCheck`)** mit Migrationstabelle für entfernte `--mode`-/`--local`-Flags.

### Geändert

- **Subkommando-CLI-Struktur:** `--mode Upload|Download|LocalExport` und `--local` wurden durch `upload`, `download`, `local`, `doctor` und `init` ersetzt.
- **`LatexRenderer` ruft Ghostscript direkt auf**, sodass ImageMagick (~80 MB) entfällt.

### Bekannte Probleme

- Draw.io Headless-Export im Container war in `v0.1.0` unzuverlässig — **behoben in `v0.1.1`**.
