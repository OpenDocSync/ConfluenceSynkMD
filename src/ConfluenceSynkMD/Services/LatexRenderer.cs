using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using CSharpMath.SkiaSharp;
using Serilog;
using SkiaSharp;

namespace ConfluenceSynkMD.Services;

/// <summary>
/// Renders LaTeX mathematical formulas to tightly-cropped PNG images.
/// Uses pure-C# <c>CSharpMath.SkiaSharp</c> by default (zero TeX Live / Ghostscript
/// dependency, ~5 ms per formula). If an expression uses non-math LaTeX packages that
/// <c>CSharpMath</c> does not parse and <c>pdflatex</c> + <c>gs</c> are installed on PATH,
/// it transparently falls back to <c>pdflatex</c> + Ghostscript.
/// </summary>
public sealed partial class LatexRenderer : ILatexRenderer
{
    private const double BorderPoints = 2.0;
    private const int RasterDpi = 300;
    private const float NativeFontSize = 36f;
    private const int NativePaddingPx = 12;
    // CSharpMath maintains internal non-thread-safe font/glyph dictionaries; serialize native renders.
    private static readonly Lock NativeRenderLock = new();
    private readonly ILogger _logger;

    public LatexRenderer(ILogger logger)
    {
        _logger = logger.ForContext<LatexRenderer>();
    }

    /// <summary>
    /// Renders LaTeX source to a PNG image.
    /// </summary>
    /// <param name="latexSource">The LaTeX formula or document fragment.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Tuple of image bytes and the format used.</returns>
    public async Task<(byte[] ImageBytes, string Format)> RenderAsync(
        string latexSource, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(latexSource);
        ct.ThrowIfCancellationRequested();

        Exception? nativeException = null;
        try
        {
            var nativeBytes = RenderNativeToPng(latexSource);
            if (nativeBytes is { Length: > 0 })
            {
                _logger.Debug("LaTeX formula rendered natively via CSharpMath: {Size} bytes.", nativeBytes.Length);
                return (nativeBytes, "png");
            }
        }
        catch (Exception ex)
        {
            nativeException = ex;
            _logger.Debug(ex, "Native CSharpMath LaTeX rendering failed; checking pdflatex fallback.");
        }

        // Optional fallback to external pdflatex + ghostscript when explicitly available
        var pdflatex = ResolvePdflatexCommand();
        if (IsCommandAvailable(pdflatex.FileName))
        {
            return await RenderWithPdflatexAsync(latexSource, pdflatex, ct);
        }

        throw new InvalidOperationException(
            $"Native LaTeX rendering failed ({nativeException?.Message ?? "unsupported syntax"}) and pdflatex is not available on PATH.",
            nativeException);
    }

    internal static byte[] RenderNativeToPng(string latexSource)
    {
        var normalized = NormalizeLatexFormula(latexSource);
        lock (NativeRenderLock)
        {
            var painter = new MathPainter
            {
                LaTeX = normalized,
                FontSize = NativeFontSize,
                TextColor = SKColors.Black,
                AntiAlias = true
            };

            if (!string.IsNullOrWhiteSpace(painter.ErrorMessage))
            {
                throw new InvalidOperationException($"CSharpMath parse error: {painter.ErrorMessage}");
            }

            var bounds = painter.Measure();
            var width = Math.Max(1, (int)Math.Ceiling(bounds.Width) + (NativePaddingPx * 2));
            var height = Math.Max(1, (int)Math.Ceiling(bounds.Height) + (NativePaddingPx * 2));

            using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
            if (surface is null)
            {
                throw new InvalidOperationException("Failed to allocate SkiaSharp surface for LaTeX formula.");
            }

            var canvas = surface.Canvas;
            canvas.Clear(SKColors.Transparent);

            // Position formula tightly inside the padded surface using measured bounds offset
            var x = NativePaddingPx - bounds.Left;
            var y = NativePaddingPx - bounds.Top;
            painter.Draw(canvas, new SKPoint(x, y));
            canvas.Flush();

            using var image = surface.Snapshot();
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            if (data is null || data.Size == 0)
            {
                throw new InvalidOperationException("Failed to encode LaTeX formula surface to PNG.");
            }

            return data.ToArray();
        }
    }

    internal static string NormalizeLatexFormula(string formula)
    {
        var trimmed = formula.Trim();
        if (trimmed.StartsWith("$$", StringComparison.Ordinal) && trimmed.EndsWith("$$", StringComparison.Ordinal) && trimmed.Length > 4)
        {
            return trimmed[2..^2].Trim();
        }
        if (trimmed.StartsWith('$') && trimmed.EndsWith('$') && trimmed.Length > 2)
        {
            return trimmed[1..^1].Trim();
        }
        return trimmed;
    }

    private async Task<(byte[] ImageBytes, string Format)> RenderWithPdflatexAsync(
        string latexSource,
        (string FileName, string ArgsPrefix) pdflatex,
        CancellationToken ct)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "ConfluenceSynkMD-latex");
        Directory.CreateDirectory(tempDir);

        var texFile = Path.Combine(tempDir, $"formula-{Guid.NewGuid():N}.tex");
        var pdfFile = Path.ChangeExtension(texFile, ".pdf");
        var pngFile = Path.ChangeExtension(texFile, ".png");

        try
        {
            var texContent = WrapInDocument(latexSource);
            await File.WriteAllTextAsync(texFile, texContent, ct);

            var pdflatexCallArgs = $"-interaction=nonstopmode -output-directory=\"{tempDir}\" \"{texFile}\"";
            await RunProcessAsync(
                pdflatex.FileName,
                RendererCommandResolver.CombineArgs(pdflatex.ArgsPrefix, pdflatexCallArgs),
                ct);

            if (File.Exists(pdfFile))
            {
                var gs = ResolveGhostscriptCommand();
                var bboxCallArgs = $"-dNOPAUSE -dBATCH -q -sDEVICE=bbox \"{pdfFile}\"";
                var (_, bboxStderr) = await RunProcessAsync(
                    gs.FileName,
                    RendererCommandResolver.CombineArgs(gs.ArgsPrefix, bboxCallArgs),
                    ct);

                var gsCallArgs = BuildGhostscriptRasterArgs(pdfFile, pngFile, bboxStderr);
                await RunProcessAsync(
                    gs.FileName,
                    RendererCommandResolver.CombineArgs(gs.ArgsPrefix, gsCallArgs),
                    ct);
            }

            if (!File.Exists(pngFile))
            {
                throw new InvalidOperationException(
                    "LaTeX rendering failed. Ensure pdflatex and ghostscript are installed.");
            }

            var imageBytes = await File.ReadAllBytesAsync(pngFile, ct);
            _logger.Debug("LaTeX formula rendered via pdflatex fallback: {Size} bytes.", imageBytes.Length);
            return (imageBytes, "png");
        }
        finally
        {
            TryDeleteFile(texFile);
            TryDeleteFile(pdfFile);
            TryDeleteFile(pngFile);
            TryDeleteFile(Path.ChangeExtension(texFile, ".aux"));
            TryDeleteFile(Path.ChangeExtension(texFile, ".log"));
        }
    }

    internal static string WrapInDocument(string formula)
    {
        return @"\documentclass{article}
\usepackage{amsmath,amssymb,amsfonts}
\pagestyle{empty}
\begin{document}
$" + formula + @"$
\end{document}";
    }

    internal static bool TryParseBoundingBox(
        string gsStderr,
        out double llx,
        out double lly,
        out double urx,
        out double ury)
    {
        llx = lly = urx = ury = 0;
        if (string.IsNullOrWhiteSpace(gsStderr))
            return false;

        var match = HiResBoundingBoxPattern().Match(gsStderr);
        if (!match.Success)
            match = BoundingBoxPattern().Match(gsStderr);

        if (!match.Success)
            return false;

        return double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out llx)
               && double.TryParse(match.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out lly)
               && double.TryParse(match.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out urx)
               && double.TryParse(match.Groups[4].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out ury)
               && urx > llx
               && ury > lly;
    }

    internal static string BuildGhostscriptRasterArgs(string pdfFile, string pngFile, string bboxStderr)
    {
        if (TryParseBoundingBox(bboxStderr, out var llx, out var lly, out var urx, out var ury))
        {
            var padLlx = llx - BorderPoints;
            var padLly = lly - BorderPoints;
            var widthPts = (urx - llx) + (2 * BorderPoints);
            var heightPts = (ury - lly) + (2 * BorderPoints);
            var widthPx = Math.Max(1, (int)Math.Ceiling(widthPts * RasterDpi / 72.0));
            var heightPx = Math.Max(1, (int)Math.Ceiling(heightPts * RasterDpi / 72.0));

            var offsetX = (-padLlx).ToString("F2", CultureInfo.InvariantCulture);
            var offsetY = (-padLly).ToString("F2", CultureInfo.InvariantCulture);

            return $"-dNOPAUSE -dBATCH -dQUIET -sDEVICE=pngalpha -r{RasterDpi} " +
                   $"-g{widthPx}x{heightPx} -dFIXEDMEDIA -sOutputFile=\"{pngFile}\" " +
                   $"-c \"<</PageOffset [{offsetX} {offsetY}]>> setpagedevice\" " +
                   $"-f \"{pdfFile}\"";
        }

        return $"-dNOPAUSE -dBATCH -dQUIET -sDEVICE=pngalpha -r{RasterDpi} -sOutputFile=\"{pngFile}\" \"{pdfFile}\"";
    }

    private static (string FileName, string ArgsPrefix) ResolvePdflatexCommand()
    {
        var envCmd = Environment.GetEnvironmentVariable("LATEX_PDFLATEX_CMD");
        return !string.IsNullOrWhiteSpace(envCmd)
            ? RendererCommandResolver.Parse(envCmd)
            : ("pdflatex", string.Empty);
    }

    private static (string FileName, string ArgsPrefix) ResolveGhostscriptCommand()
    {
        var envCmd = Environment.GetEnvironmentVariable("LATEX_GHOSTSCRIPT_CMD");
        return !string.IsNullOrWhiteSpace(envCmd)
            ? RendererCommandResolver.Parse(envCmd)
            : ("gs", string.Empty);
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

    private static async Task<(string Stdout, string Stderr)> RunProcessAsync(
        string command, string arguments, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = command,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start {command} process.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);

        return (await stdoutTask, await stderrTask);
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }

    [GeneratedRegex(@"%%HiResBoundingBox:\s*([-\d.]+)\s+([-\d.]+)\s+([-\d.]+)\s+([-\d.]+)")]
    private static partial Regex HiResBoundingBoxPattern();

    [GeneratedRegex(@"%%BoundingBox:\s*([-\d.]+)\s+([-\d.]+)\s+([-\d.]+)\s+([-\d.]+)")]
    private static partial Regex BoundingBoxPattern();
}
