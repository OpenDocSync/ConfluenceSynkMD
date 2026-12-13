using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Serilog;
using SkiaSharp;
using Svg.Skia;
using Svg.Skia.TypefaceProviders;
using NativeMermaider = Mermaider.MermaidRenderer;

namespace ConfluenceSynkMD.Services;

/// <summary>
/// Renders Mermaid diagrams to PNG images (and SVG strings).
/// Uses the pure-C# <c>Mermaider</c> layout engine + <c>Svg.Skia</c> rasterizer by default
/// (zero Node.js / Chromium dependency, ~10 ms per diagram). If an unsupported diagram syntax
/// fails native rendering and <c>mmdc</c> (<c>@mermaid-js/mermaid-cli</c>) is installed on PATH,
/// it transparently falls back to <c>mmdc</c>.
/// </summary>
public sealed class MermaidRenderer : IMermaidRenderer
{
    private const float RasterScale = 2f;
    private static readonly Lazy<ITypefaceProvider[]> BundledTypefaceProviders =
        new(LoadBundledTypefaceProviders);
    private readonly ILogger _logger;

    public MermaidRenderer(ILogger logger)
    {
        _logger = logger.ForContext<MermaidRenderer>();
    }

    /// <summary>
    /// Renders Mermaid source to a PNG byte array.
    /// Returns the PNG bytes and a deterministic filename based on content hash.
    /// </summary>
    public async Task<(byte[] PngBytes, string FileName)> RenderToPngAsync(
        string mermaidSource, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mermaidSource);
        ct.ThrowIfCancellationRequested();

        var hash = ComputeShortHash(mermaidSource);
        var fileName = $"mermaid-{hash}.png";

        Exception? nativeException = null;
        try
        {
            var nativePng = RenderNativeToPng(mermaidSource);
            if (nativePng is { Length: > 0 })
            {
                _logger.Information("Rendered Mermaid diagram '{FileName}' natively ({Size} bytes).",
                    fileName, nativePng.Length);
                return (nativePng, fileName);
            }
        }
        catch (Exception ex)
        {
            nativeException = ex;
            _logger.Debug(ex, "Native Mermaider rendering failed for '{FileName}'; checking mmdc fallback.", fileName);
        }

        if (IsCommandAvailable("mmdc"))
        {
            return await RenderWithMmdcAsync(mermaidSource, hash, fileName, ct);
        }

        throw new InvalidOperationException(
            $"Native Mermaid rendering failed ({nativeException?.Message ?? "empty output"}) and mmdc is not available on PATH. " +
            "Verify diagram syntax, configure CONFLUENCE__KROKIURL, or install @mermaid-js/mermaid-cli.",
            nativeException);
    }

    /// <summary>
    /// Renders Mermaid source directly to an SVG markup string via native C# Mermaider.
    /// Used by the embedded Web UI for instant crisp diagram previews.
    /// </summary>
    public static string RenderNativeToSvg(string mermaidSource)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mermaidSource);
        return NativeMermaider.RenderSvg(mermaidSource);
    }

    internal static byte[] RenderNativeToPng(string mermaidSource)
    {
        var svg = RenderNativeToSvg(mermaidSource);
        return RasterizeSvgToPng(svg);
    }

    internal static byte[] RasterizeSvgToPng(string svg)
    {
        using var skSvg = new SKSvg();
        var providers = BundledTypefaceProviders.Value;
        if (providers.Length > 0 && skSvg.Settings.TypefaceProviders is not null)
        {
            for (var i = providers.Length - 1; i >= 0; i--)
            {
                skSvg.Settings.TypefaceProviders.Insert(0, providers[i]);
            }
        }

        using var picture = skSvg.FromSvg(svg);
        if (picture is null)
        {
            throw new InvalidOperationException("Svg.Skia failed to parse rendered Mermaid SVG.");
        }

        using var ms = new MemoryStream();
        var encoded = picture.ToImage(
            ms,
            SKColors.White,
            SKEncodedImageFormat.Png,
            quality: 100,
            scaleX: RasterScale,
            scaleY: RasterScale,
            SKColorType.Rgba8888,
            SKAlphaType.Premul,
            SKColorSpace.CreateSrgb());

        if (!encoded || ms.Length == 0)
        {
            throw new InvalidOperationException("Svg.Skia failed to encode Mermaid SVG to PNG.");
        }

        return ms.ToArray();
    }

    private static ITypefaceProvider[] LoadBundledTypefaceProviders()
    {
        var fontPath = Path.Combine(AppContext.BaseDirectory, "fonts", "DejaVuSans.ttf");
        if (!File.Exists(fontPath))
        {
            return Array.Empty<ITypefaceProvider>();
        }

        try
        {
            var provider = new CustomTypefaceProvider(fontPath);
            provider.FamilyAliases.Add("sans-serif");
            provider.FamilyAliases.Add("Arial");
            provider.FamilyAliases.Add("Helvetica");
            provider.FamilyAliases.Add("Inter");
            provider.FamilyAliases.Add("Segoe UI");
            provider.FamilyAliases.Add("system-ui");
            provider.FamilyAliases.Add("monospace");
            provider.FamilyAliases.Add("DejaVu Sans");
            return [provider];
        }
        catch
        {
            return Array.Empty<ITypefaceProvider>();
        }
    }

    private async Task<(byte[] PngBytes, string FileName)> RenderWithMmdcAsync(
        string mermaidSource, string hash, string fileName, CancellationToken ct)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "ConfluenceSynkMD-mermaid");
        Directory.CreateDirectory(tempDir);

        var inputFile = Path.Combine(tempDir, $"{hash}.mmd");
        var outputFile = Path.Combine(tempDir, $"{hash}.png");
        var puppeteerConfig = Path.Combine(tempDir, $"puppeteer-config-{Guid.NewGuid():N}.json");

        try
        {
            await File.WriteAllTextAsync(inputFile, mermaidSource, ct);

            var puppeteerConfigJson = IsRunningInContainer()
                ? """{"args": ["--no-sandbox", "--disable-setuid-sandbox"]}"""
                : "{}";
            await File.WriteAllTextAsync(puppeteerConfig, puppeteerConfigJson, ct);

            var mmdcArgs = $"-i \"{inputFile}\" -o \"{outputFile}\" -b transparent --scale 2 -p \"{puppeteerConfig}\"";

            var psi = new ProcessStartInfo
            {
                FileName = "mmdc",
                Arguments = mmdcArgs,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            _logger.Debug("Falling back to mmdc for '{FileName}': mmdc {Args}", fileName, mmdcArgs);

            using var process = Process.Start(psi)
                ?? throw new InvalidOperationException(
                    "Failed to start mmdc process. Ensure @mermaid-js/mermaid-cli is installed and available on PATH.");

            var stdout = await process.StandardOutput.ReadToEndAsync(ct);
            var stderr = await process.StandardError.ReadToEndAsync(ct);

            await process.WaitForExitAsync(ct);

            if (process.ExitCode != 0)
            {
                _logger.Error(
                    "mmdc failed (exit {Code}):\nstdout: {Out}\nstderr: {Err}",
                    process.ExitCode, stdout.Trim(), stderr.Trim());
                throw new InvalidOperationException(
                    $"mmdc rendering failed (exit {process.ExitCode}): {stderr.Trim()}");
            }

            if (!File.Exists(outputFile))
            {
                throw new FileNotFoundException(
                    $"mmdc did not produce output file: {outputFile}");
            }

            var pngBytes = await File.ReadAllBytesAsync(outputFile, ct);
            _logger.Information("Rendered Mermaid diagram '{FileName}' via mmdc fallback ({Size} bytes).",
                fileName, pngBytes.Length);

            return (pngBytes, fileName);
        }
        finally
        {
            TryDelete(inputFile);
            TryDelete(outputFile);
            TryDelete(puppeteerConfig);
        }
    }

    private static bool IsRunningInContainer()
    {
        var value = Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER");
        return string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCommandAvailable(string command)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = OperatingSystem.IsWindows() ? "where.exe" : "which",
                Arguments = command,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = Process.Start(psi);
            process?.WaitForExit(3000);
            return process?.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static string ComputeShortHash(string content)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return Convert.ToHexString(bytes)[..8].ToLowerInvariant();
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* best-effort cleanup */ }
    }
}
