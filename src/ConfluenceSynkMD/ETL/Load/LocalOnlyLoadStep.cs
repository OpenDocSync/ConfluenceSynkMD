using System.Diagnostics;
using ConfluenceSynkMD.ETL.Core;
using ConfluenceSynkMD.Models;
using ConfluenceSynkMD.Services;
using Serilog;

namespace ConfluenceSynkMD.ETL.Load;

/// <summary>
/// Saves converted documents as Confluence Storage Format (CSF) files
/// to the local filesystem without making any API calls.
/// Used when the `local` subcommand is invoked (SyncMode.LocalExport).
/// </summary>
public sealed class LocalOnlyLoadStep : IPipelineStep
{
    private readonly ILogger _logger;
    private static readonly char[] AlwaysInvalidFileNameChars = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    public string StepName => "LocalExport";

    public LocalOnlyLoadStep(ILogger logger)
    {
        _logger = logger.ForContext<LocalOnlyLoadStep>();
    }

    public async Task<PipelineResult> ExecuteAsync(TranslationBatchContext context, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var outputDir = Path.Combine(context.Options.Path, ".confluence-export");
        if (!context.Options.DryRun)
        {
            Directory.CreateDirectory(outputDir);
        }

        var markdownByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in context.ExtractedDocumentNodes)
        {
            markdownByPath[node.AbsolutePath] = node.MarkdownContent;
            markdownByPath[node.RelativePath] = node.MarkdownContent;
        }

        var planItems = new List<PagePlanItem>(context.TransformedDocuments.Count);
        var exported = 0;
        var failed = 0;
        var totalDocs = context.TransformedDocuments.Count;
        var index = 0;

        foreach (var doc in context.TransformedDocuments)
        {
            if (ct.IsCancellationRequested) break;
            index++;

            try
            {
                var safeTitle = SanitizeFileName(doc.Title);
                var outputPath = Path.Combine(outputDir, $"{safeTitle}.csf.html");
                var exists = File.Exists(outputPath);
                var oldContent = exists ? await File.ReadAllTextAsync(outputPath, ct) : string.Empty;
                var isUnchanged = exists && string.Equals(oldContent, doc.Content, StringComparison.Ordinal);

                var (diffLines, addedLines, removedLines) = !exists
                    ? LineDiffEngine.ComputeDiff(string.Empty, doc.Content)
                    : isUnchanged
                        ? (Array.Empty<DiffLine>(), 0, 0)
                        : LineDiffEngine.ComputeDiff(oldContent, doc.Content);

                var changeKind = !exists
                    ? PageChangeKind.Create
                    : isUnchanged
                        ? PageChangeKind.Unchanged
                        : PageChangeKind.Update;

                markdownByPath.TryGetValue(doc.SourcePath, out var sourceMarkdown);

                var planItem = new PagePlanItem(
                    Title: doc.Title,
                    SourcePath: doc.SourcePath,
                    ChangeKind: changeKind,
                    ExistingPageId: doc.Metadata.PageId,
                    CurrentVersion: null,
                    AddedLines: addedLines,
                    RemovedLines: removedLines,
                    AttachmentCount: doc.Attachments.Count,
                    DiffLines: diffLines,
                    OldContent: oldContent,
                    NewContent: doc.Content,
                    SourceMarkdown: sourceMarkdown,
                    Attachments: doc.Attachments.Select(a => a.FileName).ToList());

                if (context.Options.DryRun)
                {
                    planItems.Add(planItem);
                    exported++;
                    continue;
                }

                if (!context.IsSelected(doc.SourcePath))
                {
                    planItems.Add(planItem with { ChangeKind = PageChangeKind.Skip });
                    context.OnProgress?.Invoke(StepName, $"Skipped '{doc.Title}'", index, totalDocs);
                    continue;
                }

                await File.WriteAllTextAsync(outputPath, doc.Content, ct);
                _logger.Information("Exported: {Title} → {Path}", doc.Title, outputPath);

                if (doc.Attachments.Count > 0)
                {
                    var attachDir = Path.Combine(outputDir, "attachments", safeTitle);
                    Directory.CreateDirectory(attachDir);

                    foreach (var attachment in doc.Attachments)
                    {
                        var targetPath = Path.Combine(attachDir, Path.GetFileName(attachment.FileName));
                        if (File.Exists(attachment.AbsolutePath))
                        {
                            File.Copy(attachment.AbsolutePath, targetPath, overwrite: true);
                        }
                    }
                }

                planItems.Add(planItem);
                exported++;
                context.OnProgress?.Invoke(StepName, $"Exported '{doc.Title}'", index, totalDocs);
            }
            catch (Exception ex)
            {
                failed++;
                _logger.Error(ex, "Failed to export {Title}.", doc.Title);
                context.OnProgress?.Invoke(StepName, $"Error on '{doc.Title}': {ex.Message}", index, totalDocs);
            }
        }

        context.Plan = new SyncPlan(context.Options.Mode, context.Options.ConfluenceSpaceKey, planItems);
        sw.Stop();
        _logger.Information("Local export complete: {Count} documents → {Dir}",
            exported, outputDir);

        if (exported == 0 && failed > 0)
        {
            return PipelineResult.CriticalError(StepName,
                $"All {failed} documents failed to export.");
        }

        if (failed > 0)
        {
            return PipelineResult.Warning(StepName, exported, failed, sw.Elapsed,
                $"{exported} exported, {failed} failed.");
        }

        return PipelineResult.Success(StepName, exported, sw.Elapsed);
    }

    private static string SanitizeFileName(string title)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sanitized = new char[title.Length];
        for (var i = 0; i < title.Length; i++)
        {
            var current = title[i];
            var isInvalid = Array.IndexOf(invalid, current) >= 0
                            || Array.IndexOf(AlwaysInvalidFileNameChars, current) >= 0
                            || char.IsControl(current);

            sanitized[i] = isInvalid ? '_' : current;
        }
        return new string(sanitized);
    }
}
