using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Serilog;

namespace ConfluenceSynkMD.Services;

/// <summary>
/// Renders LaTeX formulas to tightly-cropped transparent PNG images.
/// Pipeline: <c>pdflatex</c> compiles a minimal <c>article</c> wrapper document
/// (requiring only <c>texlive-latex-base</c> — not the massive <c>texlive-latex-extra</c>
/// bundle needed for <c>standalone</c>), then <c>gs</c> (Ghostscript) computes the tight
/// bounding box via <c>-sDEVICE=bbox</c> and rasterizes the cropped formula to PNG via
/// <c>-sDEVICE=pngalpha</c>.
///
/// Both binaries are resolved from PATH by default; override either via
/// the <c>LATEX_PDFLATEX_CMD</c> and <c>LATEX_GHOSTSCRIPT_CMD</c> environment
/// variables. Each accepts either a bare binary name ("pdflatex") or a
/// multi-token invocation ("xelatex --shell-escape") parsed via
/// <see cref="RendererCommandResolver"/>.
/// </summary>
public sealed partial class LatexRenderer : ILatexRenderer
{
    private const double BorderPoints = 2.0;
    private const int RasterDpi = 300;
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
        var tempDir = Path.Combine(Path.GetTempPath(), "ConfluenceSynkMD-latex");
        Directory.CreateDirectory(tempDir);

        var texFile = Path.Combine(tempDir, $"formula-{Guid.NewGuid():N}.tex");
        var pdfFile = Path.ChangeExtension(texFile, ".pdf");
        var pngFile = Path.ChangeExtension(texFile, ".png");

        try
        {
            // Wrap formula in minimal LaTeX document (uses base article class — no texlive-latex-extra required)
            var texContent = WrapInDocument(latexSource);
            await File.WriteAllTextAsync(texFile, texContent, ct);

            // Step 1: Compile LaTeX to PDF.
            var pdflatex = ResolvePdflatexCommand();
            var pdflatexCallArgs = $"-interaction=nonstopmode -output-directory=\"{tempDir}\" \"{texFile}\"";
            await RunProcessAsync(
                pdflatex.FileName,
                RendererCommandResolver.CombineArgs(pdflatex.ArgsPrefix, pdflatexCallArgs),
                ct);

            // Step 2: Detect tight ink bounding box via Ghostscript bbox device, then rasterize cropped PNG.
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
            _logger.Debug("LaTeX formula rendered: {Size} bytes.", imageBytes.Length);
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
