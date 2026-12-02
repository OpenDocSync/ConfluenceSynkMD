using ConfluenceSynkMD.Services;
using FluentAssertions;
using NSubstitute;
using Serilog;
using SkiaSharp;

namespace ConfluenceSynkMD.Tests.Services;

public class LatexRendererTests
{
    [Fact]
    public void Constructor_Should_NotThrow()
    {
        var logger = Substitute.For<ILogger>();
        var act = () => new LatexRenderer(logger);

        act.Should().NotThrow();
    }

    [Fact]
    public async Task RenderAsync_Should_RenderMathFormulaNativelyToValidPng()
    {
        var logger = Substitute.For<ILogger>();
        logger.ForContext<LatexRenderer>().Returns(logger);
        var sut = new LatexRenderer(logger);

        var (bytes, format) = await sut.RenderAsync(@"\frac{-b \pm \sqrt{b^2 - 4ac}}{2a}");

        format.Should().Be("png");
        bytes.Length.Should().BeGreaterThan(100);
        bytes[..4].Should().Equal([0x89, 0x50, 0x4E, 0x47]);

        using var bitmap = SKBitmap.Decode(bytes);
        bitmap.Should().NotBeNull();
        bitmap!.Width.Should().BeGreaterThan(20);
        bitmap.Height.Should().BeGreaterThan(20);
    }

    [Fact]
    public void NormalizeLatexFormula_Should_StripSurroundingDollarDelimiters()
    {
        LatexRenderer.NormalizeLatexFormula(@"$$E = mc^2$$").Should().Be("E = mc^2");
        LatexRenderer.NormalizeLatexFormula(@"$x + y$").Should().Be("x + y");
        LatexRenderer.NormalizeLatexFormula(@"  \alpha + \beta  ").Should().Be(@"\alpha + \beta");
    }

    [Fact]
    public void WrapInDocument_Should_UseBaseArticleClass_WithoutStandaloneDependency()
    {
        var tex = LatexRenderer.WrapInDocument(@"\frac{1}{2}");

        tex.Should().Contain(@"\documentclass{article}");
        tex.Should().Contain(@"\pagestyle{empty}");
        tex.Should().Contain(@"\usepackage{amsmath,amssymb,amsfonts}");
        tex.Should().Contain(@"$\frac{1}{2}$");
        tex.Should().NotContain("standalone");
    }

    [Fact]
    public void TryParseBoundingBox_Should_PreferHiResBoundingBox()
    {
        var stderr = """
            %%BoundingBox: 148 656 158 669
            %%HiResBoundingBox: 148.50 656.25 157.75 668.90
            """;

        var ok = LatexRenderer.TryParseBoundingBox(stderr, out var llx, out var lly, out var urx, out var ury);

        ok.Should().BeTrue();
        llx.Should().BeApproximately(148.50, 0.001);
        lly.Should().BeApproximately(656.25, 0.001);
        urx.Should().BeApproximately(157.75, 0.001);
        ury.Should().BeApproximately(668.90, 0.001);
    }

    [Fact]
    public void TryParseBoundingBox_Should_FallbackToIntegerBoundingBox()
    {
        var ok = LatexRenderer.TryParseBoundingBox("%%BoundingBox: 10 20 110 80", out var llx, out var lly, out var urx, out var ury);

        ok.Should().BeTrue();
        llx.Should().Be(10);
        lly.Should().Be(20);
        urx.Should().Be(110);
        ury.Should().Be(80);
    }

    [Fact]
    public void TryParseBoundingBox_Should_ReturnFalse_When_MissingOrDegenerate()
    {
        LatexRenderer.TryParseBoundingBox("", out _, out _, out _, out _).Should().BeFalse();
        LatexRenderer.TryParseBoundingBox("%%BoundingBox: 10 20 10 20", out _, out _, out _, out _).Should().BeFalse();
    }

    [Fact]
    public void BuildGhostscriptRasterArgs_Should_IncludeCropAndPageOffset_When_BboxPresent()
    {
        var args = LatexRenderer.BuildGhostscriptRasterArgs("/tmp/f.pdf", "/tmp/f.png", "%%HiResBoundingBox: 100.0 200.0 136.0 218.0");

        args.Should().Contain("-sDEVICE=pngalpha");
        args.Should().Contain("-dFIXEDMEDIA");
        args.Should().Contain("PageOffset [-98.00 -198.00]");
        args.Should().Contain("-g");
        args.Should().Contain("-sOutputFile=\"/tmp/f.png\"");
        args.IndexOf("-sOutputFile=", StringComparison.Ordinal)
            .Should().BeLessThan(args.IndexOf("-c ", StringComparison.Ordinal),
                "Ghostscript treats arguments after -c as PostScript tokens until -f");
    }

    [Fact]
    public void BuildGhostscriptRasterArgs_Should_FallbackToUncropped_When_NoBbox()
    {
        var args = LatexRenderer.BuildGhostscriptRasterArgs("/tmp/f.pdf", "/tmp/f.png", string.Empty);

        args.Should().Contain("-sDEVICE=pngalpha");
        args.Should().NotContain("-dFIXEDMEDIA");
        args.Should().Contain("-sOutputFile=\"/tmp/f.png\"");
    }
}
