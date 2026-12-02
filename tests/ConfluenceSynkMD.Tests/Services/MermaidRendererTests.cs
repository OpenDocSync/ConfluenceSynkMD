using ConfluenceSynkMD.Services;
using FluentAssertions;
using NSubstitute;
using Serilog;
using SkiaSharp;

namespace ConfluenceSynkMD.Tests.Services;

public sealed class MermaidRendererTests
{
    private static readonly SemaphoreSlim _envLock = new(1, 1);

    [Fact]
    public async Task RenderToPngAsync_Should_RenderFlowchartNativelyWithoutMmdcOnPath()
    {
        const string source = "graph TD\n  A[Markdown] --> B[Confluence]";
        var logger = Substitute.For<ILogger>();
        logger.ForContext<MermaidRenderer>().Returns(logger);
        var sut = new MermaidRenderer(logger);

        (byte[] PngBytes, string FileName) result;
        await _envLock.WaitAsync();
        try
        {
            var originalPath = Environment.GetEnvironmentVariable("PATH");
            try
            {
                Environment.SetEnvironmentVariable("PATH", string.Empty);
                result = await sut.RenderToPngAsync(source);
            }
            finally
            {
                Environment.SetEnvironmentVariable("PATH", originalPath);
            }
        }
        finally
        {
            _envLock.Release();
        }

        result.FileName.Should().StartWith("mermaid-").And.EndWith(".png");
        result.PngBytes.Length.Should().BeGreaterThan(100);
        result.PngBytes[..4].Should().Equal([0x89, 0x50, 0x4E, 0x47]);

        using var bitmap = SKBitmap.Decode(result.PngBytes);
        bitmap.Should().NotBeNull();
        bitmap!.Width.Should().BeGreaterThan(20);
        bitmap.Height.Should().BeGreaterThan(20);
    }

    [Fact]
    public void RenderNativeToSvg_Should_ProduceSvgForSequenceDiagram()
    {
        const string source = """
            sequenceDiagram
              Alice->>Bob: Hello
              Bob-->>Alice: Hi!
            """;

        var svg = MermaidRenderer.RenderNativeToSvg(source);

        svg.Should().Contain("<svg");
        svg.Should().Contain("Alice");
        svg.Should().Contain("Bob");
    }

    [Fact]
    public async Task RenderToPngAsync_WithUnsupportedSyntaxAndWithoutMmdcOnPath_ThrowsClearError()
    {
        const string invalidSource = "not-a-valid-mermaid-diagram-type !!!";
        var logger = Substitute.For<ILogger>();
        logger.ForContext<MermaidRenderer>().Returns(logger);
        var sut = new MermaidRenderer(logger);

        InvalidOperationException? exception;
        await _envLock.WaitAsync();
        try
        {
            var originalPath = Environment.GetEnvironmentVariable("PATH");
            try
            {
                Environment.SetEnvironmentVariable("PATH", string.Empty);
                exception = await Assert.ThrowsAsync<InvalidOperationException>(() => sut.RenderToPngAsync(invalidSource));
            }
            finally
            {
                Environment.SetEnvironmentVariable("PATH", originalPath);
            }
        }
        finally
        {
            _envLock.Release();
        }

        exception.Should().NotBeNull();
        exception!.Message.Should().Contain("mmdc is not available on PATH");
    }
}
