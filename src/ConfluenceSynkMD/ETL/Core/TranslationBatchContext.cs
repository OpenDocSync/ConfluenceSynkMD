using ConfluenceSynkMD.Configuration;
using ConfluenceSynkMD.Models;

namespace ConfluenceSynkMD.ETL.Core;

/// <summary>
/// Central context object shared across all ETL pipeline steps.
/// Each phase (Extract, Transform, Load) reads from and writes to this context,
/// eliminating the need for direct inter-step communication.
/// </summary>
public sealed class TranslationBatchContext
{
    // ─── Input Configuration ────────────────────────────────────────────────

    /// <summary>CLI-provided synchronization options.</summary>
    public required SyncOptions Options { get; init; }

    /// <summary>Converter-specific options (anchors, diagrams, line numbers, etc.).</summary>
    public ConverterOptions ConverterOptions { get; init; } = new();

    /// <summary>Layout options (image alignment, table width, etc.).</summary>
    public LayoutOptions LayoutOptions { get; init; } = new();

    // ─── Extract Phase Data ─────────────────────────────────────────────────

    /// <summary>Document nodes extracted from the local filesystem (Upload direction).</summary>
    public List<DocumentNode> ExtractedDocumentNodes { get; } = new();

    /// <summary>Confluence pages extracted from the API (Download direction).</summary>
    public List<ConfluencePageWithAttachments> ExtractedConfluencePages { get; } = new();

    // ─── Transform Phase Data ───────────────────────────────────────────────

    /// <summary>Documents transformed and ready for loading.</summary>
    public List<ConvertedDocument> TransformedDocuments { get; } = new();

    // ─── Load Phase Metrics ─────────────────────────────────────────────────

    /// <summary>Number of documents successfully loaded to the target.</summary>
    public int LoadedCount { get; set; }

    /// <summary>Number of documents that failed during load.</summary>
    public int FailedCount { get; set; }

    // ─── Shared State ───────────────────────────────────────────────────────

    /// <summary>
    /// Maps source file paths (Upload) or Confluence page IDs (Download) to
    /// their target identifiers, used for parent-child hierarchy tracking.
    /// </summary>
    public Dictionary<string, string> PageIdCache { get; } = new();

    /// <summary>
    /// Maps source file paths to the effective Confluence space key used during upload.
    /// Used by WriteBackStep to write back the correct per-document space key.
    /// </summary>
    public Dictionary<string, string> SpaceKeyCache { get; } = new();

    /// <summary>Resolved Confluence space metadata (set during Extract or Load).</summary>
    public ConfluenceSpace? ResolvedSpace { get; set; }

    // ─── Pipeline Diagnostics ───────────────────────────────────────────────

    /// <summary>Accumulated results from each pipeline step, in execution order.</summary>
    public List<PipelineResult> StepResults { get; } = new();

    /// <summary>Count of unresolved internal markdown links that required filename fallback.</summary>
    public int UnresolvedLinkFallbackCount { get; set; }

    /// <summary>Count of WebUI page-id strategy fallbacks to title-based URL generation.</summary>
    public int WebUiPageIdFallbackCount { get; set; }

    /// <summary>Sample unresolved links for diagnostics (source + link + fallback title).</summary>
    public List<string> UnresolvedLinkSamples { get; } = new();

    /// <summary>Sample page-id strategy fallbacks for diagnostics (source + link).</summary>
    public List<string> WebUiPageIdFallbackSamples { get; } = new();

    /// <summary>
    /// Synchronization plan generated during <c>--dry-run</c> or pre-sync inspection.
    /// </summary>
    public SyncPlan? Plan { get; set; }

    /// <summary>
    /// Optional filter of relative/source paths selected for execution (used by Web UI
    /// selective sync). When null, every document in the batch is processed.
    /// </summary>
    public IReadOnlySet<string>? SelectedSourcePaths { get; set; }

    /// <summary>
    /// Optional progress callback invoked by pipeline steps to stream real-time updates
    /// (stepName, message, currentItem, totalItems) to Web UI SSE subscribers.
    /// </summary>
    public Action<string, string, int, int>? OnProgress { get; set; }

    /// <summary>
    /// Checks whether <paramref name="sourcePath"/> should be processed given
    /// <see cref="SelectedSourcePaths"/>.
    /// </summary>
    public bool IsSelected(string sourcePath) =>
        SelectedSourcePaths is null || SelectedSourcePaths.Contains(sourcePath);

    /// <summary>
    /// Temporary files created during transform/optimization steps (e.g. resized images,
    /// rendered diagram PNG/SVGs) that should be deleted after the pipeline finishes.
    /// </summary>
    public HashSet<string> TempFilesToCleanup { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Tracks a temporary file path for post-pipeline cleanup.</summary>
    public void TrackTempFile(string path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            TempFilesToCleanup.Add(path);
        }
    }

    /// <summary>Best-effort deletion of all tracked temporary files.</summary>
    public void CleanupTempFiles()
    {
        foreach (var path in TempFilesToCleanup)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // Best-effort cleanup
            }
        }
        TempFilesToCleanup.Clear();
    }
}
