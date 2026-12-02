import { useEffect, useMemo, useState } from 'react';
import {
  Activity,
  ArrowDownToLine,
  ArrowUpFromLine,
  CheckCircle2,
  FolderOpen,
  HardDrive,
  Loader2,
  Play,
  RefreshCw,
  Search,
  Settings,
  Sparkles,
  Terminal,
  XCircle,
} from 'lucide-react';
import {
  api,
  PageChangeKind,
  PagePlanItem,
  SyncModeOption,
  SyncPlan,
  UiStatusResponse,
} from './api';
import { DiffViewer } from './components/DiffViewer';
import { ConfigPanel } from './components/ConfigPanel';
import { ExecutionPanel } from './components/ExecutionPanel';

type TopTab = 'planner' | 'config' | 'logs';

export default function App() {
  const [activeTab, setActiveTab] = useState<TopTab>('planner');
  const [status, setStatus] = useState<UiStatusResponse | null>(null);
  const [loadingStatus, setLoadingStatus] = useState(false);

  // Sync Planner inputs
  const [mode, setMode] = useState<SyncModeOption>('LocalExport');
  const [workspacePath, setWorkspacePath] = useState('.');
  const [spaceKey, setSpaceKey] = useState('DOCS');
  const [parentId, setParentId] = useState('');
  const [keepHierarchy, setKeepHierarchy] = useState(true);
  const [skipUpdate, setSkipUpdate] = useState(true);
  const [noWriteBack, setNoWriteBack] = useState(false);
  const [renderMermaid, setRenderMermaid] = useState(true);
  const [renderLatex, setRenderLatex] = useState(true);

  // Plan state
  const [planning, setPlanning] = useState(false);
  const [planError, setPlanError] = useState<string | null>(null);
  const [plan, setPlan] = useState<SyncPlan | null>(null);
  const [planElapsedMs, setPlanElapsedMs] = useState<number | null>(null);
  const [selectedPaths, setSelectedPaths] = useState<Set<string>>(new Set());
  const [activeItemPath, setActiveItemPath] = useState<string | null>(null);
  const [filterKind, setFilterKind] = useState<PageChangeKind | 'all'>('all');
  const [searchQuery, setSearchQuery] = useState('');

  // Execution state
  const [executing, setExecuting] = useState(false);
  const [activeRunId, setActiveRunId] = useState<string | null>(null);

  const loadStatus = async (renderersOnly = true) => {
    setLoadingStatus(true);
    try {
      const res = await api.getStatus(renderersOnly);
      setStatus(res);
      setWorkspacePath((prev) => (prev === '.' ? res.workspacePath : prev));
    } catch {
      // keep UI usable even if status probe fails
    } finally {
      setLoadingStatus(false);
    }
  };

  useEffect(() => {
    loadStatus(true);
  }, []);

  const handlePlan = async () => {
    setPlanning(true);
    setPlanError(null);
    try {
      const res = await api.computePlan({
        mode,
        path: workspacePath,
        spaceKey,
        parentId: parentId || null,
        keepHierarchy,
        skipUpdate,
        noWriteBack,
        renderMermaid,
        renderLatex,
        renderDrawio: false,
        renderPlantuml: false,
      });

      setPlanElapsedMs(res.elapsedMs);
      if (!res.success) {
        setPlanError(res.error ?? 'Failed to compute sync plan.');
        setPlan(res.plan ?? null);
        return;
      }

      const nextPlan = res.plan ?? null;
      setPlan(nextPlan);
      if (nextPlan) {
        const changed = new Set(
          nextPlan.items
            .filter((i) => i.changeKind === 'create' || i.changeKind === 'update')
            .map((i) => i.sourcePath),
        );
        setSelectedPaths(changed);
        setActiveItemPath(nextPlan.items[0]?.sourcePath ?? null);
      }
    } catch (err) {
      setPlanError((err as Error).message);
    } finally {
      setPlanning(false);
    }
  };

  const handleExecute = async () => {
    setExecuting(true);
    setPlanError(null);
    try {
      const started = await api.executeSync({
        mode,
        path: workspacePath,
        spaceKey,
        parentId: parentId || null,
        keepHierarchy,
        skipUpdate,
        noWriteBack,
        renderMermaid,
        renderLatex,
        renderDrawio: false,
        renderPlantuml: false,
        selectedSourcePaths: selectedPaths.size > 0 ? Array.from(selectedPaths) : null,
      });
      setActiveRunId(started.runId);
      setActiveTab('logs');
    } catch (err) {
      setPlanError((err as Error).message);
    } finally {
      setExecuting(false);
    }
  };

  const filteredItems = useMemo(() => {
    if (!plan) return [];
    const q = searchQuery.trim().toLowerCase();
    return plan.items.filter((item) => {
      if (filterKind !== 'all' && item.changeKind !== filterKind) return false;
      if (q && !item.title.toLowerCase().includes(q) && !item.sourcePath.toLowerCase().includes(q)) {
        return false;
      }
      return true;
    });
  }, [plan, filterKind, searchQuery]);

  const activeItem: PagePlanItem | null = useMemo(() => {
    if (!plan || !activeItemPath) return null;
    return plan.items.find((i) => i.sourcePath === activeItemPath) ?? null;
  }, [plan, activeItemPath]);

  const toggleSelect = (path: string) => {
    setSelectedPaths((prev) => {
      const next = new Set(prev);
      if (next.has(path)) next.delete(path);
      else next.add(path);
      return next;
    });
  };

  const selectChanged = () => {
    if (!plan) return;
    setSelectedPaths(
      new Set(
        plan.items
          .filter((i) => i.changeKind === 'create' || i.changeKind === 'update')
          .map((i) => i.sourcePath),
      ),
    );
  };

  const selectAll = () => {
    if (!plan) return;
    setSelectedPaths(new Set(plan.items.map((i) => i.sourcePath)));
  };

  const clearSelection = () => setSelectedPaths(new Set());

  const badgeDot: Record<PageChangeKind, string> = {
    create: 'bg-emerald-500/15 text-emerald-400 border-emerald-500/30',
    update: 'bg-amber-500/15 text-amber-300 border-amber-500/30',
    unchanged: 'bg-slate-700/40 text-slate-400 border-slate-700',
    skip: 'bg-zinc-700/40 text-zinc-400 border-zinc-700',
  };

  return (
    <div className="flex h-screen flex-col overflow-hidden bg-slate-950 text-slate-100">
      {/* Top Navigation & Health Bar */}
      <header className="flex flex-wrap items-center justify-between gap-3 border-b border-slate-800 bg-slate-900/90 px-4 py-2.5">
        <div className="flex items-center gap-3">
          <div className="flex h-8 w-8 items-center justify-center rounded-lg bg-gradient-to-br from-sky-500 to-indigo-600 shadow-sm">
            <Sparkles className="h-4 w-4 text-white" />
          </div>
          <div>
            <div className="flex items-center gap-2">
              <h1 className="text-sm font-bold tracking-tight text-white">ConfluenceSynkMD</h1>
              <span className="rounded bg-sky-500/15 px-1.5 py-0.5 font-mono text-[10px] font-semibold text-sky-300">
                {status?.runtime || '.NET 11'}
              </span>
              {status && (
                <span className="rounded bg-slate-800 px-1.5 py-0.5 font-mono text-[10px] uppercase text-slate-300">
                  {status.profile}
                </span>
              )}
            </div>
          </div>
        </div>

        {/* Navigation Tabs */}
        <nav className="flex items-center gap-1 rounded-lg border border-slate-800 bg-slate-950 p-0.5 text-xs">
          <button
            onClick={() => setActiveTab('planner')}
            className={`flex items-center gap-1.5 rounded-md px-3 py-1.5 font-medium transition ${
              activeTab === 'planner' ? 'bg-sky-600 text-white' : 'text-slate-400 hover:text-slate-100'
            }`}
          >
            <Activity className="h-3.5 w-3.5" /> Sync Planner
          </button>
          <button
            onClick={() => setActiveTab('config')}
            className={`flex items-center gap-1.5 rounded-md px-3 py-1.5 font-medium transition ${
              activeTab === 'config' ? 'bg-sky-600 text-white' : 'text-slate-400 hover:text-slate-100'
            }`}
          >
            <Settings className="h-3.5 w-3.5" /> Connection &amp; Tree
          </button>
          <button
            onClick={() => setActiveTab('logs')}
            className={`flex items-center gap-1.5 rounded-md px-3 py-1.5 font-medium transition ${
              activeTab === 'logs' ? 'bg-sky-600 text-white' : 'text-slate-400 hover:text-slate-100'
            }`}
          >
            <Terminal className="h-3.5 w-3.5" /> Live Logs
          </button>
        </nav>

        {/* Live Doctor Status Badges */}
        <div className="flex items-center gap-2 text-[11px]">
          {status?.doctor.checks.map((c) => {
            const isSkip = c.status.includes('SKIP');
            return (
              <span
                key={c.name}
                title={c.detail ?? c.status}
                className={`flex items-center gap-1 rounded-full border px-2 py-0.5 ${
                  isSkip
                    ? 'border-slate-700 bg-slate-800/70 text-slate-400'
                    : c.ok
                      ? 'border-emerald-500/30 bg-emerald-500/10 text-emerald-300'
                      : 'border-rose-500/30 bg-rose-500/10 text-rose-300'
                }`}
              >
                {!isSkip && (c.ok ? <CheckCircle2 className="h-3 w-3" /> : <XCircle className="h-3 w-3" />)}
                {c.name}
              </span>
            );
          })}
          <button
            onClick={() => loadStatus(false)}
            disabled={loadingStatus}
            title="Re-run Doctor & Auth Check"
            className="rounded-md border border-slate-700 bg-slate-800 p-1.5 text-slate-300 hover:bg-slate-700"
          >
            <RefreshCw className={`h-3.5 w-3.5 ${loadingStatus ? 'animate-spin' : ''}`} />
          </button>
        </div>
      </header>

      {/* Main Views */}
      {activeTab === 'config' && (
        <main className="flex-1 overflow-auto">
          <ConfigPanel
            onSelectTarget={(key, parent) => {
              setSpaceKey(key);
              if (parent) setParentId(parent);
              setActiveTab('planner');
            }}
            onConfigSaved={() => loadStatus(false)}
          />
        </main>
      )}

      {activeTab === 'logs' && (
        <main className="flex-1 overflow-auto">
          <ExecutionPanel activeRunId={activeRunId} onSelectRun={setActiveRunId} />
        </main>
      )}

      {activeTab === 'planner' && (
        <main className="flex flex-1 flex-col overflow-hidden">
          {/* Planner Control Strip */}
          <div className="border-b border-slate-800 bg-slate-900/50 px-4 py-3">
            <div className="flex flex-wrap items-end gap-3">
              {/* Direction Switch */}
              <div>
                <span className="mb-1 block text-[11px] font-medium text-slate-400">Direction</span>
                <div className="flex rounded-lg border border-slate-700 bg-slate-950 p-0.5 text-xs">
                  <button
                    onClick={() => setMode('Upload')}
                    className={`flex items-center gap-1 rounded-md px-2.5 py-1.5 font-medium ${
                      mode === 'Upload' ? 'bg-sky-600 text-white' : 'text-slate-400 hover:text-slate-200'
                    }`}
                  >
                    <ArrowUpFromLine className="h-3.5 w-3.5" /> Upload
                  </button>
                  <button
                    onClick={() => setMode('Download')}
                    className={`flex items-center gap-1 rounded-md px-2.5 py-1.5 font-medium ${
                      mode === 'Download' ? 'bg-sky-600 text-white' : 'text-slate-400 hover:text-slate-200'
                    }`}
                  >
                    <ArrowDownToLine className="h-3.5 w-3.5" /> Download
                  </button>
                  <button
                    onClick={() => setMode('LocalExport')}
                    className={`flex items-center gap-1 rounded-md px-2.5 py-1.5 font-medium ${
                      mode === 'LocalExport' ? 'bg-sky-600 text-white' : 'text-slate-400 hover:text-slate-200'
                    }`}
                  >
                    <HardDrive className="h-3.5 w-3.5" /> Local Export
                  </button>
                </div>
              </div>

              {/* Workspace Path */}
              <label className="min-w-[220px] flex-1">
                <span className="mb-1 flex items-center gap-1 text-[11px] font-medium text-slate-400">
                  <FolderOpen className="h-3 w-3" /> Local Markdown Path
                </span>
                <input
                  type="text"
                  value={workspacePath}
                  onChange={(e) => setWorkspacePath(e.target.value)}
                  className="w-full rounded-lg border border-slate-700 bg-slate-950 px-3 py-1.5 font-mono text-xs text-slate-100 focus:border-sky-500 focus:outline-none"
                />
              </label>

              {/* Space Key */}
              <label className="w-32">
                <span className="mb-1 block text-[11px] font-medium text-slate-400">Space Key</span>
                <input
                  type="text"
                  value={spaceKey}
                  onChange={(e) => setSpaceKey(e.target.value)}
                  className="w-full rounded-lg border border-slate-700 bg-slate-950 px-2.5 py-1.5 font-mono text-xs uppercase text-slate-100 focus:border-sky-500 focus:outline-none"
                />
              </label>

              {/* Parent Page ID */}
              <label className="w-36">
                <span className="mb-1 block text-[11px] font-medium text-slate-400">Parent ID (opt.)</span>
                <input
                  type="text"
                  value={parentId}
                  onChange={(e) => setParentId(e.target.value)}
                  placeholder="Homepage"
                  className="w-full rounded-lg border border-slate-700 bg-slate-950 px-2.5 py-1.5 font-mono text-xs text-slate-100 focus:border-sky-500 focus:outline-none"
                />
              </label>

              {/* Action Buttons */}
              <div className="flex items-center gap-2">
                <button
                  onClick={handlePlan}
                  disabled={planning}
                  className="flex items-center gap-1.5 rounded-lg bg-sky-600 px-3.5 py-2 text-xs font-semibold text-white shadow-sm transition hover:bg-sky-500 disabled:opacity-50"
                >
                  {planning ? <Loader2 className="h-3.5 w-3.5 animate-spin" /> : <Activity className="h-3.5 w-3.5" />}
                  Analyze &amp; Plan
                </button>
                <button
                  onClick={handleExecute}
                  disabled={executing || !plan || selectedPaths.size === 0}
                  className="flex items-center gap-1.5 rounded-lg bg-emerald-600 px-3.5 py-2 text-xs font-semibold text-white shadow-sm transition hover:bg-emerald-500 disabled:opacity-40"
                >
                  {executing ? <Loader2 className="h-3.5 w-3.5 animate-spin" /> : <Play className="h-3.5 w-3.5" />}
                  Apply Selected ({selectedPaths.size})
                </button>
              </div>
            </div>

            {/* Secondary Option Toggles */}
            <div className="mt-2.5 flex flex-wrap items-center gap-4 text-[11px] text-slate-400">
              <label className="flex items-center gap-1.5">
                <input
                  type="checkbox"
                  checked={keepHierarchy}
                  onChange={(e) => setKeepHierarchy(e.target.checked)}
                  className="accent-sky-500"
                />
                Keep Hierarchy
              </label>
              <label className="flex items-center gap-1.5">
                <input
                  type="checkbox"
                  checked={skipUpdate}
                  onChange={(e) => setSkipUpdate(e.target.checked)}
                  className="accent-sky-500"
                />
                Skip Unchanged
              </label>
              <label className="flex items-center gap-1.5">
                <input
                  type="checkbox"
                  checked={noWriteBack}
                  onChange={(e) => setNoWriteBack(e.target.checked)}
                  className="accent-sky-500"
                />
                No Write-Back
              </label>
              <label className="flex items-center gap-1.5">
                <input
                  type="checkbox"
                  checked={renderMermaid}
                  onChange={(e) => setRenderMermaid(e.target.checked)}
                  className="accent-sky-500"
                />
                Native Mermaid
              </label>
              <label className="flex items-center gap-1.5">
                <input
                  type="checkbox"
                  checked={renderLatex}
                  onChange={(e) => setRenderLatex(e.target.checked)}
                  className="accent-sky-500"
                />
                Native LaTeX
              </label>
              {planElapsedMs !== null && (
                <span className="ml-auto font-mono text-slate-500">
                  Plan computed in {planElapsedMs} ms
                </span>
              )}
            </div>

            {planError && (
              <div className="mt-2.5 rounded-lg border border-rose-500/30 bg-rose-500/10 px-3 py-2 text-xs text-rose-300">
                {planError}
              </div>
            )}
          </div>

          {/* Split Pane: Left Page List | Right 3-Tab Diff Inspector */}
          <div className="grid flex-1 grid-cols-1 overflow-hidden lg:grid-cols-12">
            {/* Left Pane */}
            <aside className="flex flex-col overflow-hidden border-r border-slate-800 bg-slate-900/30 lg:col-span-4">
              {plan ? (
                <>
                  {/* Summary & Filter Controls */}
                  <div className="space-y-2 border-b border-slate-800 p-3">
                    <div className="flex flex-wrap items-center gap-1 text-[11px]">
                      {(['all', 'create', 'update', 'unchanged', 'skip'] as const).map((k) => {
                        const count =
                          k === 'all'
                            ? plan.items.length
                            : k === 'create'
                              ? plan.createCount
                              : k === 'update'
                                ? plan.updateCount
                                : k === 'unchanged'
                                  ? plan.unchangedCount
                                  : plan.skipCount;
                        return (
                          <button
                            key={k}
                            onClick={() => setFilterKind(k)}
                            className={`rounded-md px-2 py-0.5 font-medium capitalize ${
                              filterKind === k
                                ? 'bg-sky-600 text-white'
                                : 'bg-slate-800 text-slate-400 hover:text-slate-200'
                            }`}
                          >
                            {k} ({count})
                          </button>
                        );
                      })}
                    </div>

                    <div className="flex items-center gap-2">
                      <div className="relative flex-1">
                        <Search className="pointer-events-none absolute left-2.5 top-2 h-3.5 w-3.5 text-slate-500" />
                        <input
                          type="text"
                          value={searchQuery}
                          onChange={(e) => setSearchQuery(e.target.value)}
                          placeholder="Filter pages..."
                          className="w-full rounded-md border border-slate-800 bg-slate-950 py-1 pl-8 pr-2 text-xs text-slate-200 focus:border-sky-500 focus:outline-none"
                        />
                      </div>
                      <button onClick={selectChanged} className="text-[11px] text-sky-400 hover:underline">
                        Changed
                      </button>
                      <button onClick={selectAll} className="text-[11px] text-slate-400 hover:underline">
                        All
                      </button>
                      <button onClick={clearSelection} className="text-[11px] text-slate-400 hover:underline">
                        None
                      </button>
                    </div>
                  </div>

                  {/* Page List */}
                  <ul className="flex-1 divide-y divide-slate-800/70 overflow-auto">
                    {filteredItems.map((item) => {
                      const isActive = item.sourcePath === activeItemPath;
                      const isChecked = selectedPaths.has(item.sourcePath);
                      return (
                        <li
                          key={item.sourcePath}
                          onClick={() => setActiveItemPath(item.sourcePath)}
                          className={`flex cursor-pointer items-start gap-2.5 px-3 py-2.5 transition ${
                            isActive ? 'bg-sky-500/12' : 'hover:bg-slate-800/40'
                          }`}
                        >
                          <input
                            type="checkbox"
                            checked={isChecked}
                            onClick={(e) => e.stopPropagation()}
                            onChange={() => toggleSelect(item.sourcePath)}
                            className="mt-0.5 accent-sky-500"
                          />
                          <div className="min-w-0 flex-1">
                            <div className="flex items-center justify-between gap-2">
                              <span className="truncate text-xs font-semibold text-slate-100">
                                {item.title}
                              </span>
                              <span
                                className={`shrink-0 rounded border px-1.5 py-0.5 text-[10px] font-semibold uppercase ${badgeDot[item.changeKind]}`}
                              >
                                {item.changeKind}
                              </span>
                            </div>
                            <div className="mt-0.5 flex items-center justify-between gap-2 text-[11px] text-slate-500">
                              <span className="truncate font-mono">{item.sourcePath}</span>
                              <span className="shrink-0 font-mono">
                                <span className="text-emerald-400">+{item.addedLines}</span>{' '}
                                <span className="text-rose-400">-{item.removedLines}</span>
                              </span>
                            </div>
                          </div>
                        </li>
                      );
                    })}
                  </ul>
                </>
              ) : (
                <div className="flex flex-1 flex-col items-center justify-center p-8 text-center text-xs text-slate-500">
                  <FolderOpen className="mb-2 h-8 w-8 text-slate-700" />
                  <p>No sync plan loaded yet.</p>
                  <p className="mt-1">
                    Choose a direction &amp; path above, then click <strong className="text-sky-400">Analyze &amp; Plan</strong>.
                  </p>
                </div>
              )}
            </aside>

            {/* Right Pane */}
            <section className="overflow-hidden lg:col-span-8">
              <DiffViewer item={activeItem} mode={mode} />
            </section>
          </div>
        </main>
      )}
    </div>
  );
}
