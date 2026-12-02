using ConfluenceSynkMD.Configuration;
using Microsoft.Extensions.Options;
using Serilog;
using SkiaSharp;

namespace ConfluenceSynkMD.Services;

/// <summary>
/// Optimizes raster images for web use by downscaling them when their width exceeds
/// <see cref="ConfluenceSettings.MaxImageWidth"/>. Uses SkiaSharp (MIT-licensed,
/// zero native Linux OS package dependencies via NativeAssets.Linux.NoDependencies).
/// </summary>
public sealed class ImageOptimizer : IImageOptimizer
{
    private readonly ConfluenceSettings _settings;
    private readonly ILogger _logger;
    private readonly string _tempDir;

    public ImageOptimizer(IOptions<ConfluenceSettings> settings, ILogger logger)
    {
        _settings = settings.Value;
        _logger = logger.ForContext<ImageOptimizer>();
        _tempDir = Path.Combine(Path.GetTempPath(), "ConfluenceSynkMD-optimized");
        Directory.CreateDirectory(_tempDir);
    }

    /// <summary>
    /// Checks if an image should be optimized. If so, resizes it and returns the path to the optimized version.
    /// Otherwise returns the original path.
    /// </summary>
    public async Task<string> OptimizeImageAsync(string inputPath, CancellationToken ct = default)
    {
        if (!_settings.OptimizeImages)
        {
            return inputPath;
        }

        if (!File.Exists(inputPath))
        {
            _logger.Warning("Cannot optimize non-existent image: {Path}", inputPath);
            return inputPath;
        }

        // Skip vector formats such as SVG which SkiaSharp raster decoders do not handle.
        var ext = Path.GetExtension(inputPath);
        if (ext.Equals(".svg", StringComparison.OrdinalIgnoreCase))
        {
            return inputPath;
        }

        try
        {
            var inputBytes = await File.ReadAllBytesAsync(inputPath, ct);
            using var original = SKBitmap.Decode(inputBytes);
            if (original is null)
            {
                _logger.Warning("Failed to decode image for optimization: {Path}", inputPath);
                return inputPath;
            }

            if (original.Width <= _settings.MaxImageWidth)
            {
                _logger.Debug("Image '{Path}' ({Width}px) is within limits. Skipping optimization.",
                    Path.GetFileName(inputPath), original.Width);
                return inputPath;
            }

            var ratio = (double)_settings.MaxImageWidth / original.Width;
            var newHeight = Math.Max(1, (int)(original.Height * ratio));

            _logger.Information("Optimizing image '{FileName}': {Width}x{Height} -> {NewWidth}x{NewHeight}",
                Path.GetFileName(inputPath), original.Width, original.Height, _settings.MaxImageWidth, newHeight);

            var targetInfo = new SKImageInfo(_settings.MaxImageWidth, newHeight, original.ColorType, original.AlphaType);
            using var resized = original.Resize(targetInfo, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            if (resized is null)
            {
                _logger.Warning("SkiaSharp resize returned null for '{Path}'. Using original.", inputPath);
                return inputPath;
            }

            using var image = SKImage.FromBitmap(resized);
            var format = ResolveFormat(ext);
            var quality = format == SKEncodedImageFormat.Png ? 100 : 90;
            using var encoded = image.Encode(format, quality);
            if (encoded is null)
            {
                _logger.Warning("Failed to encode resized image '{Path}'. Using original.", inputPath);
                return inputPath;
            }

            var fileName = $"{Guid.NewGuid():N}{ext}";
            var outputPath = Path.Combine(_tempDir, fileName);
            await File.WriteAllBytesAsync(outputPath, encoded.ToArray(), ct);
            return outputPath;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to optimize image: {Path}", inputPath);
            return inputPath;
        }
    }

    private static SKEncodedImageFormat ResolveFormat(string extension) =>
        extension.ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => SKEncodedImageFormat.Jpeg,
            ".webp" => SKEncodedImageFormat.Webp,
            _ => SKEncodedImageFormat.Png
        };
}
