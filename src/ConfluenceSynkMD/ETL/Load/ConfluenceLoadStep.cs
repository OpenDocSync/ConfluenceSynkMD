using System.Diagnostics;
using System.Linq;
using ConfluenceSynkMD.ETL.Core;
using ConfluenceSynkMD.Models;
using ConfluenceSynkMD.Services;
using Serilog;

namespace ConfluenceSynkMD.ETL.Load;

/// <summary>
/// Load step (Upload direction): writes <see cref="TranslationBatchContext.TransformedDocuments"/>
/// to Confluence by creating/updating pages and uploading attachments.
/// Replaces the former <c>ConfluenceLoader</c>.
/// </summary>
public sealed class ConfluenceLoadStep : IPipelineStep
{
    private readonly IConfluenceApiClient _api;
    private readonly ILogger _logger;

    public string StepName => "ConfluenceLoad";

    public ConfluenceLoadStep(IConfluenceApiClient api, ILogger logger)
    {
        _api = api;
        _logger = logger.ForContext<ConfluenceLoadStep>();
    }

    public async Task<PipelineResult> ExecuteAsync(TranslationBatchContext context, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();

        try
        {
            // Resolve space if not already done by an earlier step
            if (context.ResolvedSpace is null)
            {
                context.ResolvedSpace = await _api.GetSpaceByKeyAsync(context.Options.ConfluenceSpaceKey, ct);
            }

            var space = context.ResolvedSpace;
            _logger.Information("Resolved space '{Key}' → ID '{Id}'.", space.Key, space.Id);

            // Resolve root parent: explicit ID > root page by title > space homepage
            var rootParentId = context.Options.ConfluenceParentId;

            if (rootParentId is null && !string.IsNullOrWhiteSpace(context.Options.RootPage))
            {
                _logger.Information("Resolving --root-page '{Title}'...", context.Options.RootPage);
                var resolution = await _api.GetOrCreatePageUnderParentAsync(
                    context.Options.RootPage,
                    space.HomepageId ?? throw new InvalidOperationException(
                        $"Space '{space.Key}' has no homepage to create root page under."),
                    space.Id, ct);

                _logger.Information(
                    "RootPageDecision status={Status} title={Title} totalMatches={TotalMatches} matchesUnderParent={MatchesUnderParent}",
                    resolution.Status,
                    context.Options.RootPage,
                    resolution.TotalMatches,
                    resolution.MatchesUnderParent);

                if (resolution.Status == ConfluenceRootPageResolutionStatus.Ambiguous)
                {
                    return PipelineResult.Abort(
                        StepName,
                        $"Root page '{context.Options.RootPage}' is ambiguous in space '{space.Key}' " +
                        $"({resolution.TotalMatches} matches, {resolution.MatchesUnderParent} under homepage). " +
                        "Please resolve duplicates or use --conf-parent-id.");
                }

                rootParentId = resolution.Page?.Id
                    ?? throw new InvalidOperationException(
                        $"Root page '{context.Options.RootPage}' could not be resolved.");
                _logger.Information("Using root page '{Title}' (ID: {Id}).", context.Options.RootPage, rootParentId);
            }

            rootParentId ??= space.HomepageId
                ?? throw new InvalidOperationException(
                    $"Space '{context.Options.ConfluenceSpaceKey}' has no homepage and no --conf-parent-id / --root-page was specified.");

            // Pre-flight: ensure the chosen root parent exists and belongs to the resolved target space.
            var rootParent = await _api.GetPageByIdAsync(rootParentId, ct);
            if (rootParent is null)
            {
                throw new InvalidOperationException(
                    $"Configured root parent page '{rootParentId}' was not found. " +
                    "Please verify --conf-parent-id or use --root-page.");
            }

            if (!string.Equals(rootParent.SpaceId, space.Id, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Configured root parent page '{rootParentId}' belongs to space '{rootParent.SpaceId}', " +
                    $"but target space is '{space.Id}' (key '{space.Key}'). " +
                    "Use a parent page ID from the same space, omit --conf-parent-id, or use --root-page.");
            }

            // Pre-flight: verify title uniqueness across batch (Python parity — _process_items)
            var titleToPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var doc in context.TransformedDocuments)
            {
                if (titleToPath.TryGetValue(doc.Title, out var existingPath))
                {
                    throw new InvalidOperationException(
                        $"Duplicate page title '{doc.Title}' in '{existingPath}' and '{doc.SourcePath}'. " +
                        "Each synchronized page must have a unique title.");
                }
                titleToPath[doc.Title] = doc.SourcePath;
            }

            var ancestorParentCache = new Dictionary<string, string?>(StringComparer.Ordinal);
            var planItems = new List<PagePlanItem>(context.TransformedDocuments.Count);
            var markdownByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var node in context.ExtractedDocumentNodes)
            {
                markdownByPath[node.AbsolutePath] = node.MarkdownContent;
                markdownByPath[node.RelativePath] = node.MarkdownContent;
            }

            var totalDocs = context.TransformedDocuments.Count;
            var index = 0;
            foreach (var doc in context.TransformedDocuments)
            {
                ct.ThrowIfCancellationRequested();
                index++;

                if (!context.Options.DryRun && !context.IsSelected(doc.SourcePath))
                {
                    planItems.Add(new PagePlanItem(
                        Title: doc.Title,
                        SourcePath: doc.SourcePath,
                        ChangeKind: PageChangeKind.Skip,
                        ExistingPageId: doc.Metadata.PageId,
                        CurrentVersion: null,
                        AddedLines: 0,
                        RemovedLines: 0,
                        AttachmentCount: doc.Attachments.Count,
                        DiffLines: Array.Empty<DiffLine>()));
                    context.OnProgress?.Invoke(StepName, $"Skipped '{doc.Title}' (not selected)", index, totalDocs);
                    continue;
                }

                try
                {
                    markdownByPath.TryGetValue(doc.SourcePath, out var sourceMarkdown);
                    var planItem = await ProcessDocumentAsync(
                        doc, rootParentId, space.Id, context, ancestorParentCache, sourceMarkdown, ct);
                    planItems.Add(planItem);
                    context.LoadedCount++;
                    context.OnProgress?.Invoke(StepName, $"{planItem.ChangeKind}: '{doc.Title}'", index, totalDocs);
                }
                catch (Exception ex)
                {
                    context.FailedCount++;
                    _logger.Error(ex, "Failed to upload '{Title}'. Continuing with next document.", doc.Title);
                    context.OnProgress?.Invoke(StepName, $"Error on '{doc.Title}': {ex.Message}", index, totalDocs);
                }
            }

            context.Plan = new SyncPlan(context.Options.Mode, space.Key, planItems);

            sw.Stop();

            if (context.Options.DryRun)
            {
                _logger.Information(
                    "Dry-run complete: {CreateCount} create, {UpdateCount} update, {UnchangedCount} unchanged, " +
                    "{FailedCount} failed ({ElapsedMs:N0}ms, space '{SpaceKey}'). No changes were written.",
                    context.Plan.CreateCount,
                    context.Plan.UpdateCount,
                    context.Plan.UnchangedCount,
                    context.FailedCount,
                    sw.ElapsedMilliseconds,
                    context.Options.ConfluenceSpaceKey);
            }
            else
            {
                var totalAttachments = context.TransformedDocuments.Sum(d => d.Attachments.Count);
                _logger.Information(
                    "Upload complete: {SuccessCount}/{TotalCount} pages uploaded, " +
                    "{AttachmentCount} attachments, {FailedCount} failed " +
                    "({ElapsedMs:N0}ms, space '{SpaceKey}').",
                    context.LoadedCount,
                    context.TransformedDocuments.Count,
                    totalAttachments,
                    context.FailedCount,
                    sw.ElapsedMilliseconds,
                    context.Options.ConfluenceSpaceKey);
            }

            if (context.LoadedCount == 0 && context.FailedCount > 0)
            {
                return PipelineResult.CriticalError(
                    StepName,
                    $"All {context.FailedCount} documents failed to upload.");
            }

            if (context.FailedCount > 0)
            {
                return PipelineResult.Warning(
                    StepName, context.LoadedCount, context.FailedCount, sw.Elapsed,
                    $"{context.LoadedCount} uploaded, {context.FailedCount} failed.");
            }

            return PipelineResult.Success(StepName, context.LoadedCount, sw.Elapsed);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            return PipelineResult.CriticalError(
                StepName,
                $"Upload failed: {ex.Message}",
                ex);
        }
    }

    private async Task<PagePlanItem> ProcessDocumentAsync(
        ConvertedDocument doc, string rootParentId, string spaceId,
        TranslationBatchContext context,
        Dictionary<string, string?> ancestorParentCache,
        string? sourceMarkdown,
        CancellationToken ct)
    {
        // Per-document space override (Python parity: space_key from frontmatter)
        var effectiveSpaceId = spaceId;
        var effectiveSpaceKey = context.Options.ConfluenceSpaceKey;
        if (doc.Metadata.SpaceKey is not null
            && !string.Equals(doc.Metadata.SpaceKey, context.Options.ConfluenceSpaceKey, StringComparison.OrdinalIgnoreCase))
        {
            var overrideSpace = await _api.GetSpaceByKeyAsync(doc.Metadata.SpaceKey, ct);
            effectiveSpaceId = overrideSpace.Id;
            effectiveSpaceKey = overrideSpace.Key;
            rootParentId = overrideSpace.HomepageId
                ?? throw new InvalidOperationException(
                    $"Override space '{doc.Metadata.SpaceKey}' has no homepage.");
            _logger.Information(
                "Using per-document space '{Key}' for '{Title}'.", effectiveSpaceKey, doc.Title);
        }

        // Resolve the parent page ID from hierarchy (only when --keep-hierarchy is active)
        var effectiveParentId = rootParentId;
        if (context.Options.KeepHierarchy
            && doc.ParentSourcePath is not null
            && context.PageIdCache.TryGetValue(doc.ParentSourcePath, out var cachedParentId))
        {
            effectiveParentId = cachedParentId;
            _logger.Debug("Resolved parent for '{Title}' → page ID '{ParentId}' (from '{ParentPath}').",
                doc.Title, cachedParentId, doc.ParentSourcePath);
        }

        // Resolve existing target page (by explicit page_id or by title under root)
        var explicitPageId = doc.Metadata.PageId;
        ConfluencePage? existing;
        if (explicitPageId is not null)
        {
            existing = await _api.GetPageByIdAsync(explicitPageId, ct);
            if (existing is null)
            {
                _logger.Warning("Page ID '{Id}' not found, will create new page '{Title}'.",
                    explicitPageId, doc.Title);
            }
        }
        else
        {
            existing = await _api.GetPageByTitleAsync(doc.Title, effectiveSpaceId, ct);
            if (existing is not null
                && !await IsTraceableToRootAsync(existing.Id, rootParentId, ancestorParentCache, ct))
            {
                _logger.Warning(
                    "Page '{Title}' (ID: {Id}) exists but is not under root page '{RootId}'. Creating new page instead.",
                    doc.Title, existing.Id, rootParentId);
                existing = null;
            }
        }

        var existingContent = existing?.Body?.Storage?.Value ?? string.Empty;
        var isUnchanged = existing is not null
                          && string.Equals(existingContent, doc.Content, StringComparison.Ordinal);

        var (diffLines, addedLines, removedLines) = existing is null
            ? LineDiffEngine.ComputeDiff(string.Empty, doc.Content)
            : isUnchanged
                ? (Array.Empty<DiffLine>(), 0, 0)
                : LineDiffEngine.ComputeDiff(existingContent, doc.Content);

        var changeKind = existing is null
            ? PageChangeKind.Create
            : isUnchanged
                ? PageChangeKind.Unchanged
                : PageChangeKind.Update;

        var planItem = new PagePlanItem(
            Title: doc.Title,
            SourcePath: doc.SourcePath,
            ChangeKind: changeKind,
            ExistingPageId: existing?.Id,
            CurrentVersion: existing?.Version?.Number,
            AddedLines: addedLines,
            RemovedLines: removedLines,
            AttachmentCount: doc.Attachments.Count,
            DiffLines: diffLines,
            OldContent: existingContent,
            NewContent: doc.Content,
            SourceMarkdown: sourceMarkdown,
            Attachments: doc.Attachments.Select(a => a.FileName).ToList());

        if (context.Options.DryRun)
        {
            _logger.Information(
                "[DRY-RUN] [{Action}] '{Title}' (pageId={PageId}, +{Added}/-{Removed} lines, {Attachments} attachment(s))",
                changeKind.ToString().ToUpperInvariant(),
                doc.Title,
                existing?.Id ?? "<new>",
                addedLines,
                removedLines,
                doc.Attachments.Count);
            if (existing is not null)
            {
                context.PageIdCache[doc.SourcePath] = existing.Id;
                context.SpaceKeyCache[doc.SourcePath] = effectiveSpaceKey;
            }
            return planItem;
        }

        ConfluencePage page;
        var isNewPage = existing is null;
        if (existing is not null)
        {
            // --skip-update: applies to both explicit page_id and title-resolved pages.
            // Also skip redundant attachment re-uploads, label queries, and property writes
            // when the page content is unchanged.
            if (context.Options.SkipUpdate && isUnchanged)
            {
                _logger.Information("Skipping unchanged page '{Title}' (ID: {Id}).",
                    doc.Title, existing.Id);
                context.PageIdCache[doc.SourcePath] = existing.Id;
                context.SpaceKeyCache[doc.SourcePath] = effectiveSpaceKey;
                return planItem;
            }

            var newVersion = (existing.Version?.Number ?? 0) + 1;
            page = await _api.UpdatePageAsync(
                existing.Id, doc.Title, doc.Content, newVersion, ct);
            _logger.Information("Updated page '{Title}' (ID: {Id}, v{Version}).",
                doc.Title, page.Id, newVersion);
        }
        else
        {
            page = await _api.CreatePageAsync(doc.Title, doc.Content, effectiveParentId, effectiveSpaceId, ct);
            _logger.Information("Created page '{Title}' (ID: {Id}) under parent '{ParentId}'.",
                doc.Title, page.Id, effectiveParentId);
        }

        // Cache the page ID for potential child lookups
        context.PageIdCache[doc.SourcePath] = page.Id;
        context.SpaceKeyCache[doc.SourcePath] = effectiveSpaceKey;

        // Upload attachments: pre-fetch existing attachment IDs ONCE for updated pages (or empty
        // for newly created pages) to avoid N+1 GET calls, then upload with bounded concurrency.
        if (doc.Attachments.Count > 0)
        {
            Dictionary<string, string>? existingAttachments = null;
            if (!isNewPage && doc.Attachments.Count > 1)
            {
                existingAttachments = new Dictionary<string, string>(StringComparer.Ordinal);
                await foreach (var att in _api.GetAttachmentsAsync(page.Id, ct))
                {
                    existingAttachments[att.Title] = att.Id;
                }
            }

            var uploadOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Min(4, doc.Attachments.Count),
                CancellationToken = ct
            };

            await Parallel.ForEachAsync(doc.Attachments, uploadOptions, async (attachment, token) =>
            {
                try
                {
                    await using var stream = File.OpenRead(attachment.AbsolutePath);
                    if (isNewPage)
                    {
                        await _api.UploadAttachmentWithKnownIdAsync(
                            page.Id, attachment.FileName, stream, attachment.MimeType, knownExistingAttachmentId: null, token);
                    }
                    else if (existingAttachments is not null)
                    {
                        existingAttachments.TryGetValue(attachment.FileName, out var existingAttId);
                        await _api.UploadAttachmentWithKnownIdAsync(
                            page.Id, attachment.FileName, stream, attachment.MimeType, existingAttId, token);
                    }
                    else
                    {
                        await _api.UploadAttachmentAsync(page.Id, attachment.FileName, stream, attachment.MimeType, token);
                    }

                    _logger.Debug("Uploaded attachment '{File}' to page '{Id}'.",
                        attachment.FileName, page.Id);
                }
                catch (Exception ex)
                {
                    _logger.Warning(ex, "Failed to upload attachment '{File}' to page '{Title}'.",
                        attachment.FileName, doc.Title);
                }
            });
        }

        // Sync labels from frontmatter tags
        if (doc.Metadata.Tags is { Count: > 0 })
        {
            try
            {
                var existingLabels = await _api.GetPageLabelsAsync(page.Id, ct);
                var labelsToAdd = doc.Metadata.Tags
                    .Where(t => !existingLabels.Contains(t, StringComparer.OrdinalIgnoreCase))
                    .ToList();

                if (labelsToAdd.Count > 0)
                {
                    await _api.AddPageLabelsAsync(page.Id, labelsToAdd, ct);
                    _logger.Debug("Added {Count} label(s) to page '{Title}'.",
                        labelsToAdd.Count, doc.Title);
                }
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Failed to sync labels for page '{Title}'.", doc.Title);
            }
        }

        // Set content properties for traceability
        if (doc.Metadata.Properties is { Count: > 0 })
        {
            foreach (var (key, value) in doc.Metadata.Properties)
            {
                try
                {
                    await _api.SetContentPropertyAsync(page.Id, key, value?.ToString() ?? "", ct);
                }
                catch (Exception ex)
                {
                    _logger.Warning(ex, "Failed to set property '{Key}' on page '{Title}'.",
                        key, doc.Title);
                }
            }
        }

        return planItem;
    }

    /// <summary>
    /// Walks the parent chain from <paramref name="pageId"/> up to verify it is a
    /// descendant of <paramref name="rootId"/> (Python parity — ParentCatalog.is_traceable),
    /// caching resolved parent IDs across the batch to avoid redundant API calls.
    /// </summary>
    private async Task<bool> IsTraceableToRootAsync(
        string pageId,
        string rootId,
        Dictionary<string, string?> ancestorParentCache,
        CancellationToken ct)
    {
        var currentId = pageId;
        const int maxDepth = 50; // safety limit
        for (var i = 0; i < maxDepth; i++)
        {
            if (currentId == rootId)
                return true;

            if (!ancestorParentCache.TryGetValue(currentId, out var parentId))
            {
                var page = await _api.GetPageByIdAsync(currentId, ct);
                parentId = page?.ParentId;
                ancestorParentCache[currentId] = parentId;
            }

            if (parentId is null)
                return false;

            currentId = parentId;
        }
        _logger.Warning("Ancestor chain exceeded {MaxDepth} levels for page '{Id}'.", maxDepth, pageId);
        return false;
    }
}
