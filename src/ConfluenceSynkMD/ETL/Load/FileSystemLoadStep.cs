using System.Diagnostics;
using ConfluenceSynkMD.ETL.Core;
using ConfluenceSynkMD.Models;
using ConfluenceSynkMD.Services;
using Serilog;

namespace ConfluenceSynkMD.ETL.Load;

/// <summary>
/// Load step (Download direction): writes <see cref="TranslationBatchContext.TransformedDocuments"/>
/// to the local filesystem, reconstructing the directory hierarchy.
/// Pages with children get a subdirectory with an index.md.
/// Leaf pages are written as &lt;slug&gt;.md in their parent's directory.
/// Replaces the former <c>FileSystemLoader</c>.
/// </summary>
public sealed class FileSystemLoadStep : IPipelineStep
{
    private readonly IConfluenceApiClient _api;
    private readonly ILogger _logger;

    public string StepName => "FileSystemLoad";

    public FileSystemLoadStep(
        IConfluenceApiClient api,
        ILogger logger)
    {
        _api = api;
        _logger = logger.ForContext<FileSystemLoadStep>();
    }

    public async Task<PipelineResult> ExecuteAsync(TranslationBatchContext context, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var rootPath = context.Options.Path;
        if (!context.Options.DryRun)
        {
            Directory.CreateDirectory(rootPath);
        }

        var downloadedAttachments = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var planItems = new List<PagePlanItem>(context.TransformedDocuments.Count);
        var totalDocs = context.TransformedDocuments.Count;
        var index = 0;

        foreach (var doc in context.TransformedDocuments)
        {
            ct.ThrowIfCancellationRequested();
            index++;

            try
            {
                var planItem = await SaveDocumentAsync(doc, rootPath, downloadedAttachments, context, ct);
                if (planItem is not null)
                {
                    planItems.Add(planItem);
                }
                context.LoadedCount++;
                context.OnProgress?.Invoke(StepName, $"{planItem?.ChangeKind ?? PageChangeKind.Skip}: '{doc.Title}'", index, totalDocs);
            }
            catch (Exception ex)
            {
                context.FailedCount++;
                _logger.Error(ex, "Failed to save '{Title}'. Continuing.", doc.Title);
                context.OnProgress?.Invoke(StepName, $"Error on '{doc.Title}': {ex.Message}", index, totalDocs);
            }
        }

        context.Plan = new SyncPlan(context.Options.Mode, context.Options.ConfluenceSpaceKey, planItems);
        sw.Stop();

        _logger.Information("Download {Mode} complete: {Success} processed, {Errors} failed.",
            context.Options.DryRun ? "dry-run" : "sync", context.LoadedCount, context.FailedCount);

        if (context.LoadedCount == 0 && context.FailedCount > 0)
        {
            return PipelineResult.CriticalError(
                StepName,
                $"All {context.FailedCount} documents failed to save.");
        }

        if (context.FailedCount > 0)
        {
            return PipelineResult.Warning(
                StepName, context.LoadedCount, context.FailedCount, sw.Elapsed,
                $"{context.LoadedCount} saved, {context.FailedCount} failed.");
        }

        return PipelineResult.Success(StepName, context.LoadedCount, sw.Elapsed);
    }

    private async Task<PagePlanItem?> SaveDocumentAsync(
        ConvertedDocument doc,
        string rootPath,
        HashSet<string> downloadedAttachments,
        TranslationBatchContext context,
        CancellationToken ct)
    {
        string targetPath;
        string targetDir;
        string relativeTarget;

        // ── Strategy 1: Use persisted source-path for exact round-trip reconstruction ──
        if (doc.OriginalSourcePath is not null)
        {
            var normalizedPath = doc.OriginalSourcePath.Replace('/', Path.DirectorySeparatorChar);
            targetPath = Path.Combine(rootPath, normalizedPath);
            targetDir = Path.GetDirectoryName(targetPath)!;
            relativeTarget = doc.OriginalSourcePath.Replace('\\', '/');

            if (doc.Metadata.PageId is not null)
                context.PageIdCache[doc.Metadata.PageId] = targetDir;
        }
        else
        {
            // ── Strategy 2: Slug-based fallback (legacy pages without metadata) ──
            _logger.Debug("No source-path metadata for '{Title}', using slug fallback.", doc.Title);

            if (doc.ParentPageId is null && doc.HasChildren && doc.OriginalFilename is null)
            {
                if (doc.Metadata.PageId is not null)
                    context.PageIdCache[doc.Metadata.PageId] = rootPath;
                _logger.Information("Skipped root page '{Title}' (no source-path, virtual root).", doc.Title);
                return new PagePlanItem(
                    Title: doc.Title,
                    SourcePath: doc.SourcePath,
                    ChangeKind: PageChangeKind.Skip,
                    ExistingPageId: doc.Metadata.PageId,
                    CurrentVersion: null,
                    AddedLines: 0,
                    RemovedLines: 0,
                    AttachmentCount: doc.Attachments.Count,
                    DiffLines: Array.Empty<DiffLine>());
            }

            var slug = SlugGenerator.GenerateSlug(doc.Title);
            var fileBaseName = doc.OriginalFilename is not null
                ? Path.GetFileNameWithoutExtension(doc.OriginalFilename)
                : slug;

            var parentDir = doc.ParentPageId is not null && context.PageIdCache.TryGetValue(doc.ParentPageId, out var parentPath)
                ? parentPath
                : rootPath;

            if (doc.HasChildren)
            {
                targetDir = Path.Combine(parentDir, slug);
                targetPath = Path.Combine(targetDir, "index.md");
                if (doc.Metadata.PageId is not null)
                    context.PageIdCache[doc.Metadata.PageId] = targetDir;
            }
            else
            {
                targetDir = parentDir;
                targetPath = Path.Combine(parentDir, $"{fileBaseName}.md");
                if (!context.Options.DryRun)
                {
                    var counter = 1;
                    while (File.Exists(targetPath))
                    {
                        targetPath = Path.Combine(parentDir, $"{fileBaseName}-{counter++}.md");
                    }
                }
            }

            relativeTarget = Path.GetRelativePath(rootPath, targetPath).Replace('\\', '/');
        }

        var existsOnDisk = File.Exists(targetPath);
        var existingContent = existsOnDisk ? await File.ReadAllTextAsync(targetPath, ct) : string.Empty;
        var isUnchanged = existsOnDisk && string.Equals(existingContent, doc.Content, StringComparison.Ordinal);

        var (diffLines, addedLines, removedLines) = !existsOnDisk
            ? LineDiffEngine.ComputeDiff(string.Empty, doc.Content)
            : isUnchanged
                ? (Array.Empty<DiffLine>(), 0, 0)
                : LineDiffEngine.ComputeDiff(existingContent, doc.Content);

        var changeKind = !existsOnDisk
            ? PageChangeKind.Create
            : isUnchanged
                ? PageChangeKind.Unchanged
                : PageChangeKind.Update;

        var planItem = new PagePlanItem(
            Title: doc.Title,
            SourcePath: relativeTarget,
            ChangeKind: changeKind,
            ExistingPageId: doc.Metadata.PageId,
            CurrentVersion: null,
            AddedLines: addedLines,
            RemovedLines: removedLines,
            AttachmentCount: doc.Attachments.Count,
            DiffLines: diffLines,
            OldContent: existingContent,
            NewContent: doc.Content,
            SourceMarkdown: doc.Content,
            Attachments: doc.Attachments.Select(a => a.FileName).ToList());

        if (context.Options.DryRun)
        {
            return planItem;
        }

        if (!context.IsSelected(relativeTarget) && !context.IsSelected(doc.SourcePath))
        {
            return planItem with { ChangeKind = PageChangeKind.Skip };
        }

        Directory.CreateDirectory(targetDir);
        await File.WriteAllTextAsync(targetPath, doc.Content, ct);
        var sanitizedLogPath = targetPath
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal);
        _logger.Information("Saved '{Title}' → {Path}", doc.Title, sanitizedLogPath);

        await DownloadAttachmentsAsync(doc, targetDir, downloadedAttachments, ct);
        return planItem;
    }

    /// <summary>Downloads attachments into img/ inside the given directory.</summary>
    private async Task DownloadAttachmentsAsync(
        ConvertedDocument doc, string docDir,
        HashSet<string> downloadedAttachments,
        CancellationToken ct)
    {
        if (doc.Attachments.Count == 0) return;

        var imgDir = Path.Combine(docDir, "img");
        Directory.CreateDirectory(imgDir);

        foreach (var att in doc.Attachments)
        {
            var attKey = $"{docDir}|{att.FileName}";
            if (!downloadedAttachments.Add(attKey))
            {
                _logger.Debug("Attachment '{File}' already downloaded for this directory, skipping.", att.FileName);
                continue;
            }

            var imgPath = Path.Combine(imgDir, att.FileName);
            if (File.Exists(imgPath))
            {
                _logger.Debug("Attachment '{File}' already exists on disk, skipping.", att.FileName);
                continue;
            }

            try
            {
                await using var stream = await _api.DownloadAttachmentAsync(att.AbsolutePath, ct);
                await using var fileStream = File.Create(imgPath);
                await stream.CopyToAsync(fileStream, ct);
                _logger.Information("Downloaded attachment '{File}' → {Path}", att.FileName, imgPath);
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Failed to download attachment '{File}'. Continuing.", att.FileName);
            }
        }
    }
}
