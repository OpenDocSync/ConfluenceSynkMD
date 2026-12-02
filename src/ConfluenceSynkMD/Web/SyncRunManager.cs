using System.Collections.Concurrent;
using System.Threading.Channels;
using ConfluenceSynkMD.Configuration;
using ConfluenceSynkMD.ETL.Core;
using ConfluenceSynkMD.ETL.Extract;
using ConfluenceSynkMD.ETL.Load;
using ConfluenceSynkMD.ETL.Transform;
using ConfluenceSynkMD.Models;
using Microsoft.Extensions.DependencyInjection;

namespace ConfluenceSynkMD.Web;

/// <summary>
/// Coordinates asynchronous synchronization runs initiated by the embedded Web UI,
/// buffering per-run audit events and fanning them out to live SSE subscribers.
/// </summary>
public sealed class SyncRunManager
{
    private const int MaxRetainedRuns = 25;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ConcurrentDictionary<string, RunState> _runs = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<string> _runOrder = new();

    public SyncRunManager(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory;
    }

    public UiStartRunResponse StartRun(UiExecuteRequest request)
    {
        var mode = ParseMode(request.Mode);
        var runId = Guid.NewGuid().ToString("N")[..12];
        var state = new RunState(runId, mode.ToString(), request.SpaceKey, request.Path);

        _runs[runId] = state;
        _runOrder.Enqueue(runId);
        PruneOldRuns();

        _ = Task.Run(() => ExecuteRunAsync(state, request, mode));
        return new UiStartRunResponse(runId, state.Status);
    }

    public UiRunSnapshot? GetSnapshot(string runId) =>
        _runs.TryGetValue(runId, out var state) ? state.ToSnapshot() : null;

    public IReadOnlyList<UiRunSnapshot> ListRuns() =>
        _runs.Values
            .OrderByDescending(r => r.StartedAtUtc)
            .Select(r => r.ToSnapshot())
            .ToList();

    public (IReadOnlyList<UiRunEvent> Backlog, ChannelReader<UiRunEvent>? LiveReader, Action Unsubscribe)? Subscribe(string runId)
    {
        if (!_runs.TryGetValue(runId, out var state))
        {
            return null;
        }

        return state.Subscribe();
    }

    private async Task ExecuteRunAsync(RunState state, UiExecuteRequest request, SyncMode mode)
    {
        state.Publish(new UiRunEvent(DateTimeOffset.UtcNow, "started", "Pipeline",
            $"Starting {mode} sync for space '{request.SpaceKey}' ({request.Path})"));

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var sp = scope.ServiceProvider;

            var options = new SyncOptions(
                Mode: mode,
                Path: request.Path,
                ConfluenceSpaceKey: request.SpaceKey,
                ConfluenceParentId: string.IsNullOrWhiteSpace(request.ParentId) ? null : request.ParentId.Trim(),
                RootPage: string.IsNullOrWhiteSpace(request.RootPage) ? null : request.RootPage.Trim(),
                KeepHierarchy: request.KeepHierarchy,
                SkipUpdate: request.SkipUpdate,
                LocalOnly: mode == SyncMode.LocalExport,
                NoWriteBack: request.NoWriteBack,
                DryRun: false);

            var converterOptions = new ConverterOptions
            {
                RenderMermaid = request.RenderMermaid,
                RenderLatex = request.RenderLatex,
                RenderDrawio = request.RenderDrawio,
                RenderPlantuml = request.RenderPlantuml,
                TitlePrefix = string.IsNullOrWhiteSpace(request.TitlePrefix) ? null : request.TitlePrefix
            };

            var selectedSet = request.SelectedSourcePaths is { Count: > 0 }
                ? new HashSet<string>(request.SelectedSourcePaths, StringComparer.OrdinalIgnoreCase)
                : null;

            var context = new TranslationBatchContext
            {
                Options = options,
                ConverterOptions = converterOptions,
                SelectedSourcePaths = selectedSet,
                OnProgress = (step, msg, current, total) =>
                    state.Publish(new UiRunEvent(DateTimeOffset.UtcNow, "progress", step, msg, current, total))
            };

            var runner = sp.GetRequiredService<PipelineRunner>();
            var pipeline = BuildPipeline(sp, mode);

            var result = await pipeline.ExecuteAsync(context, runner, CancellationToken.None);

            var status = result.CanContinue ? "completed" : "failed";
            state.Complete(
                status,
                result.ItemsProcessed,
                result.ItemsFailed,
                result.Message,
                context.Plan);
        }
        catch (Exception ex)
        {
            state.Complete("failed", 0, 1, ex.Message, null);
        }
    }

    internal static ETLPipelineBuilder BuildPipeline(IServiceProvider sp, SyncMode mode)
    {
        var pipeline = new ETLPipelineBuilder();
        if (mode == SyncMode.Upload)
        {
            pipeline
                .AddExtractor(sp.GetRequiredService<MarkdownIngestionStep>())
                .AddTransformer(sp.GetRequiredService<ConfluenceXhtmlTransformStep>())
                .AddLoader(sp.GetRequiredService<ConfluenceLoadStep>())
                .AddLoader(sp.GetRequiredService<WriteBackStep>());
        }
        else if (mode == SyncMode.LocalExport)
        {
            pipeline
                .AddExtractor(sp.GetRequiredService<MarkdownIngestionStep>())
                .AddTransformer(sp.GetRequiredService<ConfluenceXhtmlTransformStep>())
                .AddLoader(sp.GetRequiredService<LocalOnlyLoadStep>());
        }
        else
        {
            pipeline
                .AddExtractor(sp.GetRequiredService<ConfluenceIngestionStep>())
                .AddTransformer(sp.GetRequiredService<MarkdownTransformStep>())
                .AddLoader(sp.GetRequiredService<FileSystemLoadStep>());
        }

        return pipeline;
    }

    internal static SyncMode ParseMode(string? mode) =>
        mode?.Trim().ToLowerInvariant() switch
        {
            "upload" => SyncMode.Upload,
            "download" => SyncMode.Download,
            "local" or "localexport" => SyncMode.LocalExport,
            _ => throw new ArgumentException($"Unsupported sync mode '{mode}'. Expected Upload, Download, or LocalExport.")
        };

    private void PruneOldRuns()
    {
        while (_runOrder.Count > MaxRetainedRuns && _runOrder.TryDequeue(out var oldest))
        {
            if (_runs.TryGetValue(oldest, out var run) && run.IsCompleted)
            {
                _runs.TryRemove(oldest, out _);
            }
        }
    }

    private sealed class RunState
    {
        private readonly Lock _gate = new();
        private readonly List<UiRunEvent> _events = [];
        private readonly List<Channel<UiRunEvent>> _subscribers = [];

        public string RunId { get; }
        public string Mode { get; }
        public string SpaceKey { get; }
        public string Path { get; }
        public DateTimeOffset StartedAtUtc { get; } = DateTimeOffset.UtcNow;
        public DateTimeOffset? CompletedAtUtc { get; private set; }
        public string Status { get; private set; } = "running";
        public int ItemsProcessed { get; private set; }
        public int ItemsFailed { get; private set; }
        public string? Summary { get; private set; }
        public SyncPlan? Plan { get; private set; }
        public bool IsCompleted => CompletedAtUtc.HasValue;

        public RunState(string runId, string mode, string spaceKey, string path)
        {
            RunId = runId;
            Mode = mode;
            SpaceKey = spaceKey;
            Path = path;
        }

        public void Publish(UiRunEvent evt)
        {
            lock (_gate)
            {
                _events.Add(evt);
                foreach (var ch in _subscribers)
                {
                    ch.Writer.TryWrite(evt);
                }
            }
        }

        public void Complete(string status, int processed, int failed, string? summary, SyncPlan? plan)
        {
            lock (_gate)
            {
                Status = status;
                ItemsProcessed = processed;
                ItemsFailed = failed;
                Summary = summary;
                Plan = plan;
                CompletedAtUtc = DateTimeOffset.UtcNow;

                var finalEvt = new UiRunEvent(
                    CompletedAtUtc.Value,
                    status == "completed" ? "completed" : "error",
                    "Pipeline",
                    summary ?? $"Sync {status}.",
                    processed,
                    processed + failed);
                _events.Add(finalEvt);

                foreach (var ch in _subscribers)
                {
                    ch.Writer.TryWrite(finalEvt);
                    ch.Writer.TryComplete();
                }
                _subscribers.Clear();
            }
        }

        public (IReadOnlyList<UiRunEvent> Backlog, ChannelReader<UiRunEvent>? LiveReader, Action Unsubscribe) Subscribe()
        {
            lock (_gate)
            {
                var backlog = _events.ToList();
                if (IsCompleted)
                {
                    return (backlog, null, static () => { });
                }

                var channel = Channel.CreateUnbounded<UiRunEvent>();
                _subscribers.Add(channel);
                return (backlog, channel.Reader, () =>
                {
                    lock (_gate)
                    {
                        _subscribers.Remove(channel);
                        channel.Writer.TryComplete();
                    }
                });
            }
        }

        public UiRunSnapshot ToSnapshot()
        {
            lock (_gate)
            {
                return new UiRunSnapshot(
                    RunId,
                    Mode,
                    SpaceKey,
                    Path,
                    Status,
                    StartedAtUtc,
                    CompletedAtUtc,
                    ItemsProcessed,
                    ItemsFailed,
                    Summary,
                    Plan,
                    _events.ToList());
            }
        }
    }
}
