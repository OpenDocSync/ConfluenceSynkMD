import { useEffect, useMemo, useState } from 'react';
import {
  Check,
  Code2,
  Columns2,
  Copy,
  Eye,
  FileDiff,
  Paperclip,
  Rows3,
  Sparkles,
} from 'lucide-react';
import { api, DiffLine, PagePlanItem } from '../api';

interface DiffViewerProps {
  item: PagePlanItem | null;
  mode: string;
}

type InspectorTab = 'diff' | 'code' | 'preview';
type DiffLayout = 'split' | 'unified';

interface SplitRow {
  left?: DiffLine;
  right?: DiffLine;
}

interface ExtractedBlock {
  kind: 'mermaid' | 'latex';
  source: string;
}

function buildSplitRows(lines: DiffLine[]): SplitRow[] {
  const rows: SplitRow[] = [];
  let i = 0;

  while (i < lines.length) {
    const line = lines[i];
    if (line.kind === 'context') {
      rows.push({ left: line, right: line });
      i++;
      continue;
    }

    const removed: DiffLine[] = [];
    const added: DiffLine[] = [];
    while (i < lines.length && lines[i].kind !== 'context') {
      if (lines[i].kind === 'removed') removed.push(lines[i]);
      else if (lines[i].kind === 'added') added.push(lines[i]);
      i++;
    }

    const maxLen = Math.max(removed.length, added.length);
    for (let k = 0; k < maxLen; k++) {
      rows.push({ left: removed[k], right: added[k] });
    }
  }

  return rows;
}

function extractDiagramBlocks(markdown?: string | null): ExtractedBlock[] {
  if (!markdown) return [];
  const blocks: ExtractedBlock[] = [];
  const regex = /```(mermaid|latex|math)\s*\r?\n([\s\S]*?)```/gi;
  let match: RegExpExecArray | null;
  while ((match = regex.exec(markdown)) !== null) {
    const lang = match[1].toLowerCase();
    const src = match[2].trim();
    if (!src) continue;
    blocks.push({
      kind: lang === 'mermaid' ? 'mermaid' : 'latex',
      source: src,
    });
  }
  return blocks;
}

export function DiffViewer({ item, mode }: DiffViewerProps) {
  const [tab, setTab] = useState<InspectorTab>('diff');
  const [layout, setLayout] = useState<DiffLayout>('split');
  const [copiedKey, setCopiedKey] = useState<string | null>(null);
  const [previews, setPreviews] = useState<Record<number, { content?: string; contentType?: string; error?: string; loading: boolean }>>({});

  const splitRows = useMemo(() => buildSplitRows(item?.diffLines ?? []), [item]);
  const diagramBlocks = useMemo(() => extractDiagramBlocks(item?.sourceMarkdown), [item]);

  useEffect(() => {
    setPreviews({});
  }, [item?.sourcePath]);

  useEffect(() => {
    if (tab !== 'preview' || diagramBlocks.length === 0) return;

    let cancelled = false;
    diagramBlocks.forEach((block, idx) => {
      setPreviews((prev) => ({ ...prev, [idx]: { loading: true } }));
      api
        .renderDiagramPreview(block.kind, block.source)
        .then((res) => {
          if (!cancelled) {
            setPreviews((prev) => ({
              ...prev,
              [idx]: { loading: false, content: res.content, contentType: res.contentType },
            }));
          }
        })
        .catch((err: Error) => {
          if (!cancelled) {
            setPreviews((prev) => ({
              ...prev,
              [idx]: { loading: false, error: err.message },
            }));
          }
        });
    });

    return () => {
      cancelled = true;
    };
  }, [tab, diagramBlocks]);

  const handleCopy = (key: string, value: string) => {
    navigator.clipboard.writeText(value);
    setCopiedKey(key);
    setTimeout(() => setCopiedKey(null), 1500);
  };

  if (!item) {
    return (
      <div className="flex h-full flex-col items-center justify-center p-10 text-center text-slate-400">
        <FileDiff className="mb-3 h-10 w-10 text-slate-600" />
        <p className="text-sm font-medium text-slate-300">Select a page to inspect changes</p>
        <p className="mt-1 max-w-sm text-xs text-slate-500">
          Run <span className="font-semibold text-sky-400">Analyze &amp; Plan</span> to compute line-by-line diffs,
          Confluence XHTML output, and live Mermaid/LaTeX previews.
        </p>
      </div>
    );
  }

  const badgeStyle: Record<string, string> = {
    create: 'bg-emerald-500/15 text-emerald-400 border-emerald-500/30',
    update: 'bg-amber-500/15 text-amber-300 border-amber-500/30',
    unchanged: 'bg-slate-500/15 text-slate-400 border-slate-600/40',
    skip: 'bg-zinc-500/15 text-zinc-400 border-zinc-600/40',
  };

  return (
    <div className="flex h-full flex-col overflow-hidden">
      {/* Header */}
      <div className="flex flex-wrap items-center justify-between gap-2 border-b border-slate-800 bg-slate-900/70 px-4 py-3">
        <div className="min-w-0">
          <div className="flex items-center gap-2">
            <h2 className="truncate text-sm font-semibold text-slate-100">{item.title}</h2>
            <span
              className={`rounded-full border px-2 py-0.5 text-[10px] font-semibold uppercase tracking-wide ${badgeStyle[item.changeKind] ?? badgeStyle.unchanged}`}
            >
              {item.changeKind}
            </span>
          </div>
          <div className="mt-0.5 flex flex-wrap items-center gap-3 text-xs text-slate-400">
            <span className="font-mono text-[11px]">{item.sourcePath}</span>
            {item.existingPageId && (
              <span>
                Page ID: <span className="font-mono text-slate-300">{item.existingPageId}</span>
                {item.currentVersion ? ` (v${item.currentVersion})` : ''}
              </span>
            )}
            <span className="text-emerald-400">+{item.addedLines}</span>
            <span className="text-rose-400">-{item.removedLines}</span>
          </div>
        </div>

        {/* Sub-tabs */}
        <div className="flex items-center gap-1 rounded-lg border border-slate-800 bg-slate-950 p-0.5 text-xs">
          <button
            onClick={() => setTab('diff')}
            className={`flex items-center gap-1.5 rounded-md px-2.5 py-1 font-medium transition ${
              tab === 'diff' ? 'bg-sky-500/20 text-sky-300' : 'text-slate-400 hover:text-slate-200'
            }`}
          >
            <FileDiff className="h-3.5 w-3.5" /> Diff
          </button>
          <button
            onClick={() => setTab('code')}
            className={`flex items-center gap-1.5 rounded-md px-2.5 py-1 font-medium transition ${
              tab === 'code' ? 'bg-sky-500/20 text-sky-300' : 'text-slate-400 hover:text-slate-200'
            }`}
          >
            <Code2 className="h-3.5 w-3.5" /> Source &amp; XHTML
          </button>
          <button
            onClick={() => setTab('preview')}
            className={`flex items-center gap-1.5 rounded-md px-2.5 py-1 font-medium transition ${
              tab === 'preview' ? 'bg-sky-500/20 text-sky-300' : 'text-slate-400 hover:text-slate-200'
            }`}
          >
            <Eye className="h-3.5 w-3.5" /> Preview &amp; Assets
            {item.attachmentCount > 0 && (
              <span className="rounded bg-slate-800 px-1 text-[10px] text-slate-300">
                {item.attachmentCount}
              </span>
            )}
          </button>
        </div>
      </div>

      {/* Body */}
      <div className="flex-1 overflow-auto bg-slate-950">
        {tab === 'diff' && (
          <div className="flex flex-col">
            <div className="flex items-center justify-between border-b border-slate-800/80 bg-slate-900/40 px-4 py-1.5 text-xs text-slate-400">
              <span>
                {mode === 'Download'
                  ? 'Local Markdown (Left) ↔ Confluence Downloaded Markdown (Right)'
                  : 'Existing Confluence Storage XHTML (Left) ↔ Generated XHTML (Right)'}
              </span>
              <div className="flex items-center gap-1">
                <button
                  onClick={() => setLayout('split')}
                  className={`flex items-center gap-1 rounded px-2 py-0.5 ${
                    layout === 'split' ? 'bg-slate-800 text-slate-100' : 'hover:text-slate-200'
                  }`}
                >
                  <Columns2 className="h-3.5 w-3.5" /> Split
                </button>
                <button
                  onClick={() => setLayout('unified')}
                  className={`flex items-center gap-1 rounded px-2 py-0.5 ${
                    layout === 'unified' ? 'bg-slate-800 text-slate-100' : 'hover:text-slate-200'
                  }`}
                >
                  <Rows3 className="h-3.5 w-3.5" /> Unified
                </button>
              </div>
            </div>

            {item.diffLines.length === 0 ? (
              <div className="p-8 text-center text-xs text-slate-400">
                No line differences detected — content is identical.
              </div>
            ) : layout === 'unified' ? (
              <div className="font-mono text-xs leading-5">
                {item.diffLines.map((line, idx) => {
                  const rowCls =
                    line.kind === 'added'
                      ? 'bg-emerald-500/10 text-emerald-200'
                      : line.kind === 'removed'
                        ? 'bg-rose-500/10 text-rose-200'
                        : 'text-slate-300';
                  const marker = line.kind === 'added' ? '+' : line.kind === 'removed' ? '-' : ' ';
                  return (
                    <div key={idx} className={`flex border-b border-slate-900/60 ${rowCls}`}>
                      <span className="w-11 shrink-0 select-none border-r border-slate-800/70 px-2 text-right text-[11px] text-slate-500">
                        {line.oldLineNumber ?? ''}
                      </span>
                      <span className="w-11 shrink-0 select-none border-r border-slate-800/70 px-2 text-right text-[11px] text-slate-500">
                        {line.newLineNumber ?? ''}
                      </span>
                      <span className="w-6 shrink-0 select-none text-center font-bold opacity-80">
                        {marker}
                      </span>
                      <pre className="flex-1 overflow-x-auto whitespace-pre-wrap break-all pr-3">
                        {line.text}
                      </pre>
                    </div>
                  );
                })}
              </div>
            ) : (
              <div className="font-mono text-xs leading-5">
                {splitRows.map((row, idx) => (
                  <div key={idx} className="grid grid-cols-2 border-b border-slate-900/60">
                    {/* Left side (Old) */}
                    <div
                      className={`flex border-r border-slate-800 ${
                        row.left?.kind === 'removed'
                          ? 'bg-rose-500/12 text-rose-200'
                          : row.left
                            ? 'text-slate-300'
                            : 'bg-slate-900/40'
                      }`}
                    >
                      <span className="w-10 shrink-0 select-none border-r border-slate-800/70 px-1.5 text-right text-[11px] text-slate-500">
                        {row.left?.oldLineNumber ?? ''}
                      </span>
                      <span className="w-5 shrink-0 select-none text-center font-bold">
                        {row.left?.kind === 'removed' ? '-' : ' '}
                      </span>
                      <pre className="flex-1 overflow-x-auto whitespace-pre-wrap break-all pr-2">
                        {row.left?.text ?? ''}
                      </pre>
                    </div>
                    {/* Right side (New) */}
                    <div
                      className={`flex ${
                        row.right?.kind === 'added'
                          ? 'bg-emerald-500/12 text-emerald-200'
                          : row.right
                            ? 'text-slate-300'
                            : 'bg-slate-900/40'
                      }`}
                    >
                      <span className="w-10 shrink-0 select-none border-r border-slate-800/70 px-1.5 text-right text-[11px] text-slate-500">
                        {row.right?.newLineNumber ?? ''}
                      </span>
                      <span className="w-5 shrink-0 select-none text-center font-bold">
                        {row.right?.kind === 'added' ? '+' : ' '}
                      </span>
                      <pre className="flex-1 overflow-x-auto whitespace-pre-wrap break-all pr-2">
                        {row.right?.text ?? ''}
                      </pre>
                    </div>
                  </div>
                ))}
              </div>
            )}
          </div>
        )}

        {tab === 'code' && (
          <div className="grid h-full grid-cols-1 divide-y divide-slate-800 lg:grid-cols-2 lg:divide-x lg:divide-y-0">
            <div className="flex flex-col overflow-hidden">
              <div className="flex items-center justify-between border-b border-slate-800 bg-slate-900/50 px-3 py-1.5 text-xs font-medium text-slate-300">
                <span>Markdown Source</span>
                {item.sourceMarkdown && (
                  <button
                    onClick={() => handleCopy('md', item.sourceMarkdown ?? '')}
                    className="flex items-center gap-1 rounded bg-slate-800 px-2 py-0.5 text-[11px] text-slate-300 hover:bg-slate-700"
                  >
                    {copiedKey === 'md' ? <Check className="h-3 w-3 text-emerald-400" /> : <Copy className="h-3 w-3" />}
                    Copy
                  </button>
                )}
              </div>
              <pre className="flex-1 overflow-auto p-3 font-mono text-xs leading-5 text-slate-300 whitespace-pre-wrap break-words">
                {item.sourceMarkdown || '(Not available in this mode)'}
              </pre>
            </div>
            <div className="flex flex-col overflow-hidden">
              <div className="flex items-center justify-between border-b border-slate-800 bg-slate-900/50 px-3 py-1.5 text-xs font-medium text-slate-300">
                <span>Target Content ({mode === 'Download' ? 'Markdown' : 'Confluence Storage XHTML'})</span>
                {item.newContent && (
                  <button
                    onClick={() => handleCopy('xhtml', item.newContent ?? '')}
                    className="flex items-center gap-1 rounded bg-slate-800 px-2 py-0.5 text-[11px] text-slate-300 hover:bg-slate-700"
                  >
                    {copiedKey === 'xhtml' ? <Check className="h-3 w-3 text-emerald-400" /> : <Copy className="h-3 w-3" />}
                    Copy
                  </button>
                )}
              </div>
              <pre className="flex-1 overflow-auto p-3 font-mono text-xs leading-5 text-sky-200/90 whitespace-pre-wrap break-words">
                {item.newContent || '(Empty)'}
              </pre>
            </div>
          </div>
        )}

        {tab === 'preview' && (
          <div className="space-y-6 p-5">
            {/* Native Diagram Previews */}
            <section>
              <div className="mb-2 flex items-center gap-2 text-xs font-semibold uppercase tracking-wider text-slate-400">
                <Sparkles className="h-3.5 w-3.5 text-sky-400" />
                Live Native C# Diagram Previews ({diagramBlocks.length})
              </div>
              {diagramBlocks.length === 0 ? (
                <p className="rounded-lg border border-slate-800 bg-slate-900/40 p-3 text-xs text-slate-500">
                  No <code>mermaid</code> or <code>latex</code> blocks found in this page.
                </p>
              ) : (
                <div className="space-y-4">
                  {diagramBlocks.map((block, idx) => {
                    const state = previews[idx];
                    return (
                      <div key={idx} className="overflow-hidden rounded-lg border border-slate-800 bg-slate-900/60">
                        <div className="flex items-center justify-between border-b border-slate-800 px-3 py-1.5 text-xs">
                          <span className="font-semibold uppercase text-sky-400">{block.kind}</span>
                          <span className="text-[11px] text-slate-500">Rendered natively in .NET 11</span>
                        </div>
                        <div className="flex min-h-20 items-center justify-center bg-white p-4">
                          {state?.loading && <span className="text-xs text-slate-500">Rendering...</span>}
                          {state?.error && (
                            <span className="text-xs text-rose-600">Preview error: {state.error}</span>
                          )}
                          {state?.content && state.contentType === 'image/svg+xml' && (
                            <div
                              className="diagram-svg w-full overflow-auto"
                              dangerouslySetInnerHTML={{ __html: state.content }}
                            />
                          )}
                          {state?.content && state.contentType === 'image/png' && (
                            <img src={state.content} alt="LaTeX formula" className="max-h-48" />
                          )}
                        </div>
                      </div>
                    );
                  })}
                </div>
              )}
            </section>

            {/* Attachments */}
            <section>
              <div className="mb-2 flex items-center gap-2 text-xs font-semibold uppercase tracking-wider text-slate-400">
                <Paperclip className="h-3.5 w-3.5 text-sky-400" />
                Planned Attachments ({item.attachments?.length ?? item.attachmentCount})
              </div>
              {!item.attachments || item.attachments.length === 0 ? (
                <p className="rounded-lg border border-slate-800 bg-slate-900/40 p-3 text-xs text-slate-500">
                  No binary attachments referenced by this page.
                </p>
              ) : (
                <ul className="divide-y divide-slate-800 rounded-lg border border-slate-800 bg-slate-900/50 text-xs">
                  {item.attachments.map((att, idx) => (
                    <li key={idx} className="flex items-center justify-between px-3 py-2">
                      <span className="font-mono text-slate-200">{att}</span>
                      <span className="rounded bg-sky-500/15 px-2 py-0.5 text-[10px] font-medium text-sky-300">
                        Attachment
                      </span>
                    </li>
                  ))}
                </ul>
              )}
            </section>
          </div>
        )}
      </div>
    </div>
  );
}
