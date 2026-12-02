using ConfluenceSynkMD.Configuration;
using ConfluenceSynkMD.Services;
using FluentAssertions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Serilog;
using SkiaSharp;

namespace ConfluenceSynkMD.Tests.Services;

public sealed class ImageOptimizerTests : IDisposable
{
    private readonly List<string> _createdPaths = [];

    [Fact]
    public async Task OptimizeImageAsync_Should_ReturnInputPath_When_OptimizationIsDisabled()
    {
        var inputPath = CreatePng(1600, 900);
        var sut = CreateSut(optimizeImages: false, maxWidth: 1200);

        var result = await sut.OptimizeImageAsync(inputPath);

        result.Should().Be(inputPath);
    }

    [Fact]
    public async Task OptimizeImageAsync_Should_ReturnInputPath_When_FileDoesNotExist()
    {
        var missingPath = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.png");
        var sut = CreateSut(optimizeImages: true, maxWidth: 1200);

        var result = await sut.OptimizeImageAsync(missingPath);

        result.Should().Be(missingPath);
    }

    [Fact]
    public async Task OptimizeImageAsync_Should_ReturnInputPath_When_SvgFile()
    {
        var svgPath = CreateFile(".svg", "<svg xmlns=\"http://www.w3.org/2000/svg\"></svg>");
        var sut = CreateSut(optimizeImages: true, maxWidth: 1200);

        var result = await sut.OptimizeImageAsync(svgPath);

        result.Should().Be(svgPath);
    }

    [Fact]
    public async Task OptimizeImageAsync_Should_ReturnInputPath_When_ImageWidthWithinLimit()
    {
        var inputPath = CreatePng(800, 400);
        var sut = CreateSut(optimizeImages: true, maxWidth: 1280);

        var result = await sut.OptimizeImageAsync(inputPath);

        result.Should().Be(inputPath);
    }

    [Fact]
    public async Task OptimizeImageAsync_Should_CreateResizedImage_When_ImageExceedsMaxWidth()
    {
        var inputPath = CreatePng(2000, 1000);
        var sut = CreateSut(optimizeImages: true, maxWidth: 1000);

        var result = await sut.OptimizeImageAsync(inputPath);

        result.Should().NotBe(inputPath);
        File.Exists(result).Should().BeTrue();
        TrackForCleanup(result);

        using var optimized = SKBitmap.Decode(await File.ReadAllBytesAsync(result));
        optimized.Should().NotBeNull();
        optimized!.Width.Should().Be(1000);
        optimized.Height.Should().Be(500);
    }

    [Fact]
    public async Task OptimizeImageAsync_Should_ResizeJpeg_When_ExceedsMaxWidth()
    {
        var inputPath = CreateJpeg(1600, 800);
        var sut = CreateSut(optimizeImages: true, maxWidth: 800);

        var result = await sut.OptimizeImageAsync(inputPath);

        result.Should().NotBe(inputPath);
        Path.GetExtension(result).Should().Be(".jpg");
        TrackForCleanup(result);

        using var optimized = SKBitmap.Decode(await File.ReadAllBytesAsync(result));
        optimized.Should().NotBeNull();
        optimized!.Width.Should().Be(800);
        optimized.Height.Should().Be(400);
    }

    [Fact]
    public async Task OptimizeImageAsync_Should_ResizeWebp_When_ExceedsMaxWidth()
    {
        var inputPath = CreateWebp(1600, 800);
        var sut = CreateSut(optimizeImages: true, maxWidth: 800);

        var result = await sut.OptimizeImageAsync(inputPath);

        result.Should().NotBe(inputPath);
        Path.GetExtension(result).Should().Be(".webp");
        TrackForCleanup(result);

        using var optimized = SKBitmap.Decode(await File.ReadAllBytesAsync(result));
        optimized.Should().NotBeNull();
        optimized!.Width.Should().Be(800);
    }

    [Fact]
    public async Task OptimizeImageAsync_Should_ReturnInputPath_When_ImageLoadFails()
    {
        var invalidPath = CreateFile(".txt", "not-an-image");
        var sut = CreateSut(optimizeImages: true, maxWidth: 1000);

        var result = await sut.OptimizeImageAsync(invalidPath);

        result.Should().Be(invalidPath);
    }

    [Fact]
    public async Task OptimizeImageAsync_Should_ReturnInputPath_When_OperationThrows()
    {
        var inputPath = CreatePng(1600, 800);
        var sut = CreateSut(optimizeImages: true, maxWidth: 800);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var result = await sut.OptimizeImageAsync(inputPath, cts.Token);

        result.Should().Be(inputPath);
    }

    public void Dispose()
    {
        foreach (var path in _createdPaths)
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    private static ImageOptimizer CreateSut(bool optimizeImages, int maxWidth)
    {
        var settings = Options.Create(new ConfluenceSettings
        {
            OptimizeImages = optimizeImages,
            MaxImageWidth = maxWidth
        });

        var logger = Substitute.For<ILogger>();
        logger.ForContext<ImageOptimizer>().Returns(logger);

        return new ImageOptimizer(settings, logger);
    }

    private string CreatePng(int width, int height)
    {
        var path = Path.Combine(Path.GetTempPath(), $"img-{Guid.NewGuid():N}.png");
        using var bitmap = new SKBitmap(width, height);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
        TrackForCleanup(path);
        return path;
    }

    private string CreateJpeg(int width, int height)
    {
        var path = Path.Combine(Path.GetTempPath(), $"img-{Guid.NewGuid():N}.jpg");
        using var bitmap = new SKBitmap(width, height);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 90);
        File.WriteAllBytes(path, data.ToArray());
        TrackForCleanup(path);
        return path;
    }

    private string CreateWebp(int width, int height)
    {
        var path = Path.Combine(Path.GetTempPath(), $"img-{Guid.NewGuid():N}.webp");
        using var bitmap = new SKBitmap(width, height);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Webp, 90);
        File.WriteAllBytes(path, data.ToArray());
        TrackForCleanup(path);
        return path;
    }

    private string CreateFile(string ext, string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"file-{Guid.NewGuid():N}{ext}");
        File.WriteAllText(path, content);
        TrackForCleanup(path);
        return path;
    }

    private void TrackForCleanup(string path) => _createdPaths.Add(path);
}
