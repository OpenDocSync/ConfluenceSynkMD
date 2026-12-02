using ConfluenceSynkMD.Models;
using ConfluenceSynkMD.Services;
using FluentAssertions;

namespace ConfluenceSynkMD.Tests.Services;

public sealed class LineDiffEngineTests
{
    [Fact]
    public void ComputeDiff_Should_ReturnEmpty_When_BothIdentical()
    {
        var (lines, added, removed) = LineDiffEngine.ComputeDiff("line1\nline2", "line1\nline2");

        lines.Should().BeEmpty();
        added.Should().Be(0);
        removed.Should().Be(0);
    }

    [Fact]
    public void ComputeDiff_Should_ReturnEmpty_When_BothEmpty()
    {
        var (lines, added, removed) = LineDiffEngine.ComputeDiff(string.Empty, null);

        lines.Should().BeEmpty();
        added.Should().Be(0);
        removed.Should().Be(0);
    }

    [Fact]
    public void ComputeDiff_Should_ReportAllAdditions_When_OldIsEmpty()
    {
        var (lines, added, removed) = LineDiffEngine.ComputeDiff(string.Empty, "a\nb\nc");

        added.Should().Be(3);
        removed.Should().Be(0);
        lines.Should().HaveCount(3);
        lines.Should().OnlyContain(l => l.Kind == DiffLineKind.Added);
    }

    [Fact]
    public void ComputeDiff_Should_ReportAllRemovals_When_NewIsEmpty()
    {
        var (lines, added, removed) = LineDiffEngine.ComputeDiff("a\nb", string.Empty);

        added.Should().Be(0);
        removed.Should().Be(2);
        lines.Should().HaveCount(2);
        lines.Should().OnlyContain(l => l.Kind == DiffLineKind.Removed);
    }

    [Fact]
    public void ComputeDiff_Should_NormalizeCrlfAndComputeMinimalHunk()
    {
        var oldText = "line1\r\nline2\r\nline3\r\nline4\r\nline5\r\nline6\r\nline7\r\nline8";
        var newText = "line1\nline2\nline3\nline4-changed\nline5\nline6\nline7\nline8";

        var (lines, added, removed) = LineDiffEngine.ComputeDiff(oldText, newText, contextLines: 1);

        added.Should().Be(1);
        removed.Should().Be(1);
        lines.Should().Contain(l => l.Kind == DiffLineKind.Removed && l.Text == "line4" && l.OldLineNumber == 4);
        lines.Should().Contain(l => l.Kind == DiffLineKind.Added && l.Text == "line4-changed" && l.NewLineNumber == 4);
        lines.Should().Contain(l => l.Kind == DiffLineKind.Context && l.Text == "line3");
        lines.Should().Contain(l => l.Kind == DiffLineKind.Context && l.Text == "line5");
        lines.Should().NotContain(l => l.Text == "line1");
        lines.Should().NotContain(l => l.Text == "line8");
    }

    [Fact]
    public void ComputeDiff_Should_ReturnAllLines_When_ContextLinesNegative()
    {
        var (lines, added, removed) = LineDiffEngine.ComputeDiff("a\nb\nc", "a\nB\nc", contextLines: -1);

        added.Should().Be(1);
        removed.Should().Be(1);
        lines.Should().HaveCount(4);
    }
}
