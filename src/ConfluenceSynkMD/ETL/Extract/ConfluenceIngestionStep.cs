using System.Diagnostics;
using ConfluenceSynkMD.ETL.Core;
using ConfluenceSynkMD.Models;
using ConfluenceSynkMD.Services;
using Serilog;

namespace ConfluenceSynkMD.ETL.Extract;

/// <summary>
/// Extract step: reads pages from Confluence via REST API and populates
/// <see cref="TranslationBatchContext.ExtractedConfluencePages"/>.
/// Also resolves and caches the Confluence space in <see cref="TranslationBatchContext.ResolvedSpace"/>.
/// Optimizes API throughput by:
///   - Passing pre-fetched child lists into recursive subtree traversal (eliminating 2x duplicate
///     <see cref="IConfluenceApiClient.GetChildPagesAsync"/> calls per node),
///   - Reusing storage bodies already returned by list endpoints (avoiding redundant
///     <see cref="IConfluenceApiClient.GetPageByIdAsync"/> round-trips), and
///   - Enriching pages with attachments using bounded concurrency while preserving tree order.
/// </summary>
public sealed class ConfluenceIngestionStep : IPipelineStep
{
    private const int MaxEnrichConcurrency = 4;
    private readonly IConfluenceApiClient _api;
    private readonly ILogger _logger;

    public string StepName => "ConfluenceIngestion";

    public ConfluenceIngestionStep(IConfluenceApiClient api, ILogger logger)
    {
        _api = api;
        _logger = logger.ForContext<ConfluenceIngestionStep>();
    }

    public async Task<PipelineResult> ExecuteAsync(TranslationBatchContext context, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();

        try
        {
            var space = await _api.GetSpaceByKeyAsync(context.Options.ConfluenceSpaceKey, ct);
            context.ResolvedSpace = space;
            _logger.Information("Extracting pages from space '{Key}' (ID: {Id}).",
                space.Key, space.Id);

            // Resolve effective parent ID: --conf-parent-id > --root-page > (space-wide)
            var parentId = context.Options.ConfluenceParentId;
            if (parentId is null && context.Options.RootPage is not null)
            {
                var rootPage = await _api.GetPageByTitleAsync(
                    context.Options.RootPage, space.Id, ct);
                if (rootPage is null)
                {
                    return PipelineResult.Abort(StepName,
                        $"Root page '{context.Options.RootPage}' not found in space '{space.Key}'.");
                }
                parentId = rootPage.Id;
                _logger.Information("Resolved --root-page '{Title}' → ID '{Id}'.",
                    context.Options.RootPage, parentId);
            }

            var plannedPages = new List<(ConfluencePage? Summary, string PageId, string? ParentPageId, int Depth, bool HasChildren)>();

            if (parentId is not null)
            {
                _logger.Information("Fetching subtree under parent '{Id}'.", parentId);

                // Include the root page itself as a document (round-trip parity)
                plannedPages.Add((null, parentId, null, 0, true));

                var topChildren = await CollectChildrenAsync(parentId, ct);
                await CollectSubtreeAsync(topChildren, parentId, depth: 1, plannedPages, ct);
            }
            else
            {
                await foreach (var pageSummary in _api.GetPagesInSpaceAsync(space.Id, ct))
                {
                    plannedPages.Add((pageSummary, pageSummary.Id, pageSummary.ParentId, 0, false));
                }
            }

            // Enrich pages (body if missing + attachments) with bounded concurrency, preserving traversal order.
            var enrichedResults = new ConfluencePageWithAttachments?[plannedPages.Count];
            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = plannedPages.Count <= 1 ? 1 : MaxEnrichConcurrency,
                CancellationToken = ct
            };

            await Parallel.ForEachAsync(Enumerable.Range(0, plannedPages.Count), parallelOptions, async (i, token) =>
            {
                var (summary, pageId, resolvedParentId, depth, hasChildren) = plannedPages[i];
                var enriched = await EnrichWithAttachmentsAsync(pageId, summary, token);
                if (enriched is not null)
                {
                    enrichedResults[i] = enriched with
                    {
                        ParentPageId = resolvedParentId,
                        Depth = depth,
                        HasChildren = hasChildren
                    };
                }
            });

            var count = 0;
            for (var i = 0; i < enrichedResults.Length; i++)
            {
                if (enrichedResults[i] is { } page)
                {
                    context.ExtractedConfluencePages.Add(page);
                    count++;
                }
            }

            sw.Stop();

            if (count == 0)
            {
                return PipelineResult.Abort(
                    StepName,
                    $"No pages found in space '{context.Options.ConfluenceSpaceKey}'.");
            }

            _logger.Information("Extracted {Count} Confluence page(s).", count);
            return PipelineResult.Success(StepName, count, sw.Elapsed);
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
                $"Failed to extract Confluence pages: {ex.Message}",
                ex);
        }
    }

    private async Task<List<ConfluencePage>> CollectChildrenAsync(string parentId, CancellationToken ct)
    {
        var list = new List<ConfluencePage>();
        await foreach (var child in _api.GetChildPagesAsync(parentId, ct))
        {
            list.Add(child);
        }
        return list;
    }

    /// <summary>
    /// Recursively traverses a pre-fetched child list, querying each node's children ONCE
    /// instead of twice (eliminates redundant API calls on every internal node).
    /// </summary>
    private async Task CollectSubtreeAsync(
        IReadOnlyList<ConfluencePage> children,
        string parentPageId,
        int depth,
        List<(ConfluencePage? Summary, string PageId, string? ParentPageId, int Depth, bool HasChildren)> output,
        CancellationToken ct)
    {
        foreach (var child in children)
        {
            ct.ThrowIfCancellationRequested();
            var grandchildren = await CollectChildrenAsync(child.Id, ct);
            var hasChildren = grandchildren.Count > 0;

            output.Add((child, child.Id, parentPageId, depth, hasChildren));

            if (hasChildren)
            {
                await CollectSubtreeAsync(grandchildren, child.Id, depth + 1, output, ct);
            }
        }
    }

    /// <summary>
    /// Fetches full page content (only if not already populated on <paramref name="summary"/>)
    /// plus attachment list for a given page ID.
    /// </summary>
    private async Task<ConfluencePageWithAttachments?> EnrichWithAttachmentsAsync(
        string pageId, ConfluencePage? summary, CancellationToken ct)
    {
        var fullPage = summary?.Body?.Storage?.Value is not null
            ? summary
            : await _api.GetPageByIdAsync(pageId, ct);

        if (fullPage is null) return null;

        var attachments = new List<ConfluenceAttachment>();
        await foreach (var att in _api.GetAttachmentsAsync(pageId, ct))
        {
            attachments.Add(att);
        }

        _logger.Debug("Extracted page '{Title}' (ID: {Id}) with {Count} attachments.",
            fullPage.Title, fullPage.Id, attachments.Count);

        return new ConfluencePageWithAttachments(fullPage, attachments);
    }
}
