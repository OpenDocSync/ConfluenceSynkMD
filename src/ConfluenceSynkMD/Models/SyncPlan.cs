namespace ConfluenceSynkMD.Models;

/// <summary>Classification of a planned synchronization action for a single page.</summary>
public enum PageChangeKind
{
    Create,
    Update,
    Unchanged,
    Skip
}

/// <summary>Kind of line in a unified diff.</summary>
public enum DiffLineKind
{
    Context,
    Added,
    Removed
}

/// <summary>A single line in a computed diff.</summary>
public sealed record DiffLine(
    DiffLineKind Kind,
    string Text,
    int? OldLineNumber = null,
    int? NewLineNumber = null);

/// <summary>Planned change and diff summary for a single document.</summary>
public sealed record PagePlanItem(
    string Title,
    string SourcePath,
    PageChangeKind ChangeKind,
    string? ExistingPageId,
    int? CurrentVersion,
    int AddedLines,
    int RemovedLines,
    int AttachmentCount,
    IReadOnlyList<DiffLine> DiffLines,
    string? OldContent = null,
    string? NewContent = null,
    string? SourceMarkdown = null,
    IReadOnlyList<string>? Attachments = null);

/// <summary>
/// Full synchronization plan produced by dry-run or pre-sync inspection.
/// Shared foundation for CLI <c>--dry-run</c> output and future Web UI diff views.
/// </summary>
public sealed record SyncPlan(
    SyncMode Mode,
    string SpaceKey,
    IReadOnlyList<PagePlanItem> Items)
{
    public int CreateCount => Items.Count(i => i.ChangeKind == PageChangeKind.Create);
    public int UpdateCount => Items.Count(i => i.ChangeKind == PageChangeKind.Update);
    public int UnchangedCount => Items.Count(i => i.ChangeKind == PageChangeKind.Unchanged);
    public int SkipCount => Items.Count(i => i.ChangeKind == PageChangeKind.Skip);
}
