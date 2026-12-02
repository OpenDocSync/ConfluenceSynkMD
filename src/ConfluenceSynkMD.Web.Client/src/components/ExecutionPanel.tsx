import { useEffect, useState } from 'react';
import {
  CheckCircle2,
  Download,
  Loader2,
  Terminal,
  XCircle,
} from 'lucide-react';
import { api, UiRunEvent, UiRunSnapshot } from '../api';

interface ExecutionPanelProps {
  activeRunId: string | null;
  onSelectRun: (runId: string) => void;
}

export function ExecutionPanel({ activeRunId, onSelectRun }: ExecutionPanelProps) {
  const [runs, setRuns] = useState<UiRunSnapshot[]>([]);
  const [snapshot, setSnapshot] = useState<UiRunSnapshot | null>(null);
  const [events, setEvents] = useState<UiRunEvent[]>([]);

  const refreshRuns = async () => {
    try {
      const list = await api.listRuns();
      setRuns(list);
      if (!activeRunId && list.length > 0) {
        onSelectRun(list[0].runId);
      }
    } catch {
      // ignore transient poll errors
    }
  };

  useEffect(() => {
    refreshRuns();
  }, [activeRunId]);

  useEffect(() => {
    if (!activeRunId) return;

    setEvents([]);
    api.getRun(activeRunId).then((snap) => {
      setSnapshot(snap);
      if (snap.status !== 'running') {
        setEvents(snap.events);
      }
    }).catch(() => {});

    const es = new EventSource(`/api/sync/runs/${encodeURIComponent(activeRunId)}/events`);
    const handleEvent = (e: MessageEvent) => {
      try {
        const parsed = JSON.parse(e.data) as UiRunEvent;
        setEvents((prev) => [...prev, parsed]);
        if (parsed.type === 'completed' || parsed.type === 'error') {
          es.close();
          api.getRun(activeRunId).then(setSnapshot).catch(() => {});
          refreshRuns();
        }
      } catch {
        // ignore malformed chunk
      }
    };

    es.addEventListener('started', handleEvent);
    es.addEventListener('progress', handleEvent);
    es.addEventListener('completed', handleEvent);
    es.addEventListener('error', handleEvent);
    es.onerror = () => {
      es.close();
      api.getRun(activeRunId).then(setSnapshot).catch(() => {});
    };

    return () => {
      es.close();
    };
  }, [activeRunId]);

  const lastProgress = [...events].reverse().find((e) => e.total && e.total > 0);
  const pct =
    snapshot?.status === 'completed'
      ? 100
      : lastProgress && lastProgress.total
        ? Math.min(100, Math.round(((lastProgress.current ?? 0) / lastProgress.total) * 100))
        : snapshot?.status === 'running'
          ? 15
          : 0;

  const exportLog = () => {
    const payload = JSON.stringify({ snapshot, events }, null, 2);
    const blob = new Blob([payload], { type: 'application/json' });
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = `confluencesynkmd-run-${activeRunId ?? 'log'}.json`;
    a.click();
    URL.revokeObjectURL(url);
  };

  return (
    <div className="mx-auto grid max-w-6xl grid-cols-1 gap-6 p-6 lg:grid-cols-12">
      {/* Run history sidebar */}
      <div className="rounded-xl border border-slate-800 bg-slate-900/60 p-4 lg:col-span-4">
        <h2 className="mb-3 text-xs font-semibold uppercase tracking-wider text-slate-400">
          Recent Sync Runs ({runs.length})
        </h2>
        {runs.length === 0 ? (
          <p className="text-xs text-slate-500">
            No sync executions yet. Start a run from the <strong>Sync Planner</strong> tab.
          </p>
        ) : (
          <ul className="space-y-1.5">
            {runs.map((r) => (
              <li key={r.runId}>
                <button
                  onClick={() => onSelectRun(r.runId)}
                  className={`flex w-full items-center justify-between rounded-lg border px-3 py-2 text-left text-xs transition ${
                    r.runId === activeRunId
                      ? 'border-sky-500/50 bg-sky-500/10 text-slate-100'
                      : 'border-slate-800 bg-slate-950/60 text-slate-300 hover:border-slate-700'
                  }`}
                >
                  <div className="min-w-0">
                    <div className="flex items-center gap-1.5 font-semibold">
                      <span>{r.mode}</span>
                      <span className="font-mono text-[11px] text-slate-400">[{r.spaceKey}]</span>
                    </div>
                    <p className="truncate font-mono text-[10px] text-slate-500">{r.runId}</p>
                  </div>
                  {r.status === 'running' && <Loader2 className="h-4 w-4 animate-spin text-sky-400" />}
                  {r.status === 'completed' && <CheckCircle2 className="h-4 w-4 text-emerald-400" />}
                  {r.status === 'failed' && <XCircle className="h-4 w-4 text-rose-400" />}
                </button>
              </li>
            ))}
          </ul>
        )}
      </div>

      {/* Live SSE console */}
      <div className="flex flex-col rounded-xl border border-slate-800 bg-slate-900/60 p-4 lg:col-span-8">
        <div className="flex items-center justify-between border-b border-slate-800 pb-3">
          <div className="flex items-center gap-2">
            <Terminal className="h-4 w-4 text-sky-400" />
            <h2 className="text-sm font-semibold text-slate-100">
              Live SSE Audit Stream {activeRunId ? `• #${activeRunId}` : ''}
            </h2>
          </div>
          {activeRunId && (
            <button
              onClick={exportLog}
              className="flex items-center gap-1 rounded-md border border-slate-700 bg-slate-800 px-2.5 py-1 text-xs text-slate-200 hover:bg-slate-700"
            >
              <Download className="h-3.5 w-3.5" /> Export JSON
            </button>
          )}
        </div>

        {snapshot && (
          <div className="mt-3 space-y-2">
            <div className="flex items-center justify-between text-xs text-slate-300">
              <span>
                Status: <strong className="uppercase">{snapshot.status}</strong> — {snapshot.summary ?? 'Running...'}
              </span>
              <span className="font-mono">{pct}%</span>
            </div>
            <div className="h-2 overflow-hidden rounded-full bg-slate-800">
              <div
                className={`h-full transition-all duration-300 ${
                  snapshot.status === 'failed'
                    ? 'bg-rose-500'
                    : snapshot.status === 'completed'
                      ? 'bg-emerald-500'
                      : 'bg-sky-500'
                }`}
                style={{ width: `${pct}%` }}
              />
            </div>
          </div>
        )}

        <div className="mt-4 max-h-[480px] flex-1 overflow-auto rounded-lg border border-slate-800 bg-slate-950 p-3 font-mono text-xs leading-5">
          {events.length === 0 ? (
            <p className="text-slate-500">Waiting for events...</p>
          ) : (
            events.map((evt, idx) => (
              <div key={idx} className="flex gap-2 border-b border-slate-900 py-1">
                <span className="shrink-0 text-slate-500">
                  {new Date(evt.timestampUtc).toLocaleTimeString()}
                </span>
                <span
                  className={`shrink-0 font-semibold ${
                    evt.type === 'error'
                      ? 'text-rose-400'
                      : evt.type === 'completed'
                        ? 'text-emerald-400'
                        : 'text-sky-400'
                  }`}
                >
                  [{evt.step}]
                </span>
                <span className="text-slate-200">{evt.message}</span>
              </div>
            ))
          )}
        </div>
      </div>
    </div>
  );
}
