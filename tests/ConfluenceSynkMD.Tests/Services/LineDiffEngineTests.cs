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

    [Fact]
    public void ComputeDiff_Should_HandleMiddleInsertionOnly_AndMiddleDeletionOnly()
    {
        var (insLines, insAdd, insRem) = LineDiffEngine.ComputeDiff("a\nz", "a\nb\nc\nz", contextLines: 1);
        insAdd.Should().Be(2);
        insRem.Should().Be(0);
        insLines.Should().Contain(l => l.Kind == DiffLineKind.Added && l.Text == "b");

        var (delLines, delAdd, delRem) = LineDiffEngine.ComputeDiff("a\nb\nc\nz", "a\nz", contextLines: 1);
        delAdd.Should().Be(0);
        delRem.Should().Be(2);
        delLines.Should().Contain(l => l.Kind == DiffLineKind.Removed && l.Text == "c");
    }

    [Fact]
    public void ComputeDiff_Should_HandleComplexMultiHunkLcsDiff()
    {
        var oldText = "h1\nkeep\noldA\noldB\nshared\noldTail1\noldTail2";
        var newText = "h1\nnewHead\nkeep\nnewMid\nshared\nnewTail";

        var (lines, added, removed) = LineDiffEngine.ComputeDiff(oldText, newText, contextLines: 1);

        added.Should().Be(3);
        removed.Should().Be(4);
        lines.Should().Contain(l => l.Kind == DiffLineKind.Added && l.Text == "newHead");
        lines.Should().Contain(l => l.Kind == DiffLineKind.Removed && l.Text == "oldTail2");
        lines.Should().Contain(l => l.Kind == DiffLineKind.Added && l.Text == "newTail");
    }

    [Fact]
    public void ComputeDiff_Should_EmitRemainingRemovals_When_LcsExhaustsNewLinesFirst()
    {
        var oldText = "h\na\nb\nc\nd\nt";
        var newText = "h\nx\na\nb\nt";

        var (lines, added, removed) = LineDiffEngine.ComputeDiff(oldText, newText, contextLines: 1);

        added.Should().Be(1);
        removed.Should().Be(2);
        lines.Should().Contain(l => l.Kind == DiffLineKind.Added && l.Text == "x");
        lines.Should().Contain(l => l.Kind == DiffLineKind.Removed && l.Text == "c");
        lines.Should().Contain(l => l.Kind == DiffLineKind.Removed && l.Text == "d");
    }

    [Fact]
    public void ComputeDiff_Should_FallbackToFullReplacement_When_MatrixExceedsThreshold()
    {
        var oldText = string.Join('\n', Enumerable.Range(1, 1500).Select(i => $"old-{i}"));
        var newText = string.Join('\n', Enumerable.Range(1, 1500).Select(i => $"new-{i}"));

        var (lines, added, removed) = LineDiffEngine.ComputeDiff(oldText, newText, contextLines: 1);

        added.Should().Be(1500);
        removed.Should().Be(1500);
        lines.Should().HaveCount(3000);
        lines[0].Kind.Should().Be(DiffLineKind.Removed);
        lines[^1].Kind.Should().Be(DiffLineKind.Added);
    }

    [Fact]
    public void SyncPlan_Should_ExposeCountsAndItemProperties()
    {
        var items = new[]
        {
            new PagePlanItem("A", "/a.md", PageChangeKind.Create, null, null, 5, 0, 1, Array.Empty<DiffLine>()),
            new PagePlanItem("B", "/b.md", PageChangeKind.Update, "2", 3, 2, 1, 0, Array.Empty<DiffLine>()),
            new PagePlanItem("C", "/c.md", PageChangeKind.Unchanged, "3", 1, 0, 0, 0, Array.Empty<DiffLine>()),
            new PagePlanItem("D", "/d.md", PageChangeKind.Skip, "4", 2, 0, 0, 0, Array.Empty<DiffLine>())
        };
        var plan = new SyncPlan(SyncMode.Upload, "DOCS", items);

        plan.Mode.Should().Be(SyncMode.Upload);
        plan.SpaceKey.Should().Be("DOCS");
        plan.CreateCount.Should().Be(1);
        plan.UpdateCount.Should().Be(1);
        plan.UnchangedCount.Should().Be(1);
        plan.SkipCount.Should().Be(1);
        plan.Items[1].SourcePath.Should().Be("/b.md");
        plan.Items[1].ExistingPageId.Should().Be("2");
        plan.Items[1].CurrentVersion.Should().Be(3);
        plan.Items[0].AttachmentCount.Should().Be(1);
        plan.Items[0].DiffLines.Should().BeEmpty();

        var options = new SyncOptions(SyncMode.Upload, "/docs", "DOCS", LocalOnly: true, LogLevel: "debug", DryRun: true);
        options.LocalOnly.Should().BeTrue();
        options.LogLevel.Should().Be("debug");
        options.DryRun.Should().BeTrue();
    }
}
