import { useEffect, useState } from 'react';
import {
  CheckCircle2,
  FolderTree,
  KeyRound,
  Loader2,
  RefreshCw,
  Save,
  Server,
  ShieldAlert,
} from 'lucide-react';
import {
  api,
  UiConfigResponse,
  UiHealthTestResponse,
  UiPageNodeDto,
  UiSpaceDto,
} from '../api';

interface ConfigPanelProps {
  onSelectTarget: (spaceKey: string, parentId?: string) => void;
  onConfigSaved: () => void;
}

export function ConfigPanel({ onSelectTarget, onConfigSaved }: ConfigPanelProps) {
  const [config, setConfig] = useState<UiConfigResponse | null>(null);
  const [baseUrl, setBaseUrl] = useState('');
  const [apiPath, setApiPath] = useState('/wiki');
  const [apiVersion, setApiVersion] = useState('v2');
  const [authMode, setAuthMode] = useState('Basic');
  const [userEmail, setUserEmail] = useState('');
  const [apiToken, setApiToken] = useState('');
  const [bearerToken, setBearerToken] = useState('');
  const [krokiUrl, setKrokiUrl] = useState('');
  const [optimizeImages, setOptimizeImages] = useState(true);
  const [maxImageWidth, setMaxImageWidth] = useState(1200);

  const [saving, setSaving] = useState(false);
  const [testing, setTesting] = useState(false);
  const [message, setMessage] = useState<{ ok: boolean; text: string } | null>(null);
  const [healthResult, setHealthResult] = useState<UiHealthTestResponse | null>(null);

  const [spaces, setSpaces] = useState<UiSpaceDto[]>([]);
  const [selectedSpace, setSelectedSpace] = useState<string>('');
  const [pages, setPages] = useState<UiPageNodeDto[]>([]);
  const [loadingTree, setLoadingTree] = useState(false);
  const [treeError, setTreeError] = useState<string | null>(null);

  const loadConfig = async () => {
    try {
      const cfg = await api.getConfig();
      setConfig(cfg);
      setBaseUrl(cfg.baseUrl || '');
      setApiPath(cfg.apiPath || '/wiki');
      setApiVersion(cfg.apiVersion || 'v2');
      setAuthMode(cfg.authMode || 'Basic');
      setUserEmail(cfg.userEmail || '');
      setApiToken(cfg.apiTokenMasked || '');
      setBearerToken(cfg.bearerTokenMasked || '');
      setKrokiUrl(cfg.krokiUrl || '');
      setOptimizeImages(cfg.optimizeImages);
      setMaxImageWidth(cfg.maxImageWidth || 1200);
    } catch (err) {
      setMessage({ ok: false, text: (err as Error).message });
    }
  };

  useEffect(() => {
    loadConfig();
  }, []);

  const handleSave = async (e: React.FormEvent) => {
    e.preventDefault();
    setSaving(true);
    setMessage(null);
    try {
      const updated = await api.updateConfig({
        baseUrl,
        apiPath,
        apiVersion,
        authMode,
        userEmail,
        apiToken,
        bearerToken,
        krokiUrl,
        optimizeImages,
        maxImageWidth,
        saveToDisk: true,
      });
      setConfig(updated);
      setApiToken(updated.apiTokenMasked || '');
      setBearerToken(updated.bearerTokenMasked || '');
      setMessage({ ok: true, text: `Saved configuration to ${updated.configPath}` });
      onConfigSaved();
    } catch (err) {
      setMessage({ ok: false, text: (err as Error).message });
    } finally {
      setSaving(false);
    }
  };

  const handleTest = async () => {
    setTesting(true);
    setHealthResult(null);
    try {
      const res = await api.testConnection();
      setHealthResult(res);
    } catch (err) {
      setHealthResult({ ok: false, status: 'Error', message: (err as Error).message });
    } finally {
      setTesting(false);
    }
  };

  const handleLoadSpaces = async () => {
    setLoadingTree(true);
    setTreeError(null);
    try {
      const list = await api.listSpaces();
      setSpaces(list);
      if (list.length > 0 && !selectedSpace) {
        setSelectedSpace(list[0].key);
        await loadTreeForSpace(list[0].key);
      }
    } catch (err) {
      setTreeError((err as Error).message);
    } finally {
      setLoadingTree(false);
    }
  };

  const loadTreeForSpace = async (key: string) => {
    setSelectedSpace(key);
    setLoadingTree(true);
    setTreeError(null);
    try {
      const res = await api.getSpaceTree(key);
      setPages(res.pages);
    } catch (err) {
      setTreeError((err as Error).message);
      setPages([]);
    } finally {
      setLoadingTree(false);
    }
  };

  return (
    <div className="mx-auto grid max-w-6xl grid-cols-1 gap-6 p-6 lg:grid-cols-12">
      {/* Left: Config form */}
      <form
        onSubmit={handleSave}
        className="space-y-4 rounded-xl border border-slate-800 bg-slate-900/60 p-5 lg:col-span-7"
      >
        <div className="flex items-center justify-between border-b border-slate-800 pb-3">
          <div className="flex items-center gap-2">
            <KeyRound className="h-4 w-4 text-sky-400" />
            <h2 className="text-sm font-semibold text-slate-100">Confluence Connection &amp; Settings</h2>
          </div>
          {config && (
            <span className="truncate font-mono text-[11px] text-slate-500" title={config.configPath}>
              {config.configPath}
            </span>
          )}
        </div>

        <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
          <label className="block sm:col-span-2">
            <span className="text-xs font-medium text-slate-300">Confluence Base URL</span>
            <input
              type="url"
              value={baseUrl}
              onChange={(e) => setBaseUrl(e.target.value)}
              placeholder="https://yoursite.atlassian.net"
              className="mt-1 w-full rounded-lg border border-slate-700 bg-slate-950 px-3 py-2 text-xs text-slate-100 focus:border-sky-500 focus:outline-none"
            />
          </label>

          <label className="block">
            <span className="text-xs font-medium text-slate-300">Auth Mode</span>
            <select
              value={authMode}
              onChange={(e) => setAuthMode(e.target.value)}
              className="mt-1 w-full rounded-lg border border-slate-700 bg-slate-950 px-3 py-2 text-xs text-slate-100 focus:border-sky-500 focus:outline-none"
            >
              <option value="Basic">Basic (Email + API Token)</option>
              <option value="Bearer">Bearer (OAuth 2.0 Token)</option>
            </select>
          </label>

          <label className="block">
            <span className="text-xs font-medium text-slate-300">API Path / Version</span>
            <div className="mt-1 flex gap-2">
              <input
                type="text"
                value={apiPath}
                onChange={(e) => setApiPath(e.target.value)}
                className="w-2/3 rounded-lg border border-slate-700 bg-slate-950 px-3 py-2 text-xs text-slate-100 focus:border-sky-500 focus:outline-none"
              />
              <select
                value={apiVersion}
                onChange={(e) => setApiVersion(e.target.value)}
                className="w-1/3 rounded-lg border border-slate-700 bg-slate-950 px-2 py-2 text-xs text-slate-100 focus:border-sky-500 focus:outline-none"
              >
                <option value="v2">v2</option>
                <option value="v1">v1</option>
              </select>
            </div>
          </label>

          {authMode === 'Basic' ? (
            <>
              <label className="block">
                <span className="text-xs font-medium text-slate-300">Atlassian Account Email</span>
                <input
                  type="email"
                  value={userEmail}
                  onChange={(e) => setUserEmail(e.target.value)}
                  placeholder="you@example.com"
                  className="mt-1 w-full rounded-lg border border-slate-700 bg-slate-950 px-3 py-2 text-xs text-slate-100 focus:border-sky-500 focus:outline-none"
                />
              </label>
              <label className="block">
                <span className="text-xs font-medium text-slate-300">
                  API Token {config?.hasApiToken && <span className="text-emerald-400">(stored)</span>}
                </span>
                <input
                  type="password"
                  value={apiToken}
                  onChange={(e) => setApiToken(e.target.value)}
                  placeholder="Enter new token or leave masked"
                  className="mt-1 w-full rounded-lg border border-slate-700 bg-slate-950 px-3 py-2 text-xs text-slate-100 focus:border-sky-500 focus:outline-none"
                />
              </label>
            </>
          ) : (
            <label className="block sm:col-span-2">
              <span className="text-xs font-medium text-slate-300">
                Bearer Token {config?.hasBearerToken && <span className="text-emerald-400">(stored)</span>}
              </span>
              <input
                type="password"
                value={bearerToken}
                onChange={(e) => setBearerToken(e.target.value)}
                placeholder="Enter new OAuth 2.0 bearer token"
                className="mt-1 w-full rounded-lg border border-slate-700 bg-slate-950 px-3 py-2 text-xs text-slate-100 focus:border-sky-500 focus:outline-none"
              />
            </label>
          )}

          <label className="block sm:col-span-2">
            <span className="text-xs font-medium text-slate-300">Optional Kroki Server URL (PlantUML / Draw.io)</span>
            <input
              type="url"
              value={krokiUrl}
              onChange={(e) => setKrokiUrl(e.target.value)}
              placeholder="http://localhost:8000 (leave empty to use built-in renderers)"
              className="mt-1 w-full rounded-lg border border-slate-700 bg-slate-950 px-3 py-2 text-xs text-slate-100 focus:border-sky-500 focus:outline-none"
            />
          </label>

          <div className="flex items-center justify-between rounded-lg border border-slate-800 bg-slate-950/60 px-3 py-2 sm:col-span-2">
            <label className="flex items-center gap-2 text-xs text-slate-300">
              <input
                type="checkbox"
                checked={optimizeImages}
                onChange={(e) => setOptimizeImages(e.target.checked)}
                className="rounded border-slate-600 bg-slate-900 accent-sky-500"
              />
              Optimize raster images with SkiaSharp
            </label>
            <div className="flex items-center gap-2 text-xs text-slate-400">
              <span>Max Width</span>
              <input
                type="number"
                min={200}
                max={4096}
                value={maxImageWidth}
                onChange={(e) => setMaxImageWidth(Number(e.target.value) || 1200)}
                className="w-20 rounded border border-slate-700 bg-slate-900 px-2 py-1 text-right text-xs text-slate-100"
              />
              <span>px</span>
            </div>
          </div>
        </div>

        <div className="flex flex-wrap items-center gap-2 pt-2">
          <button
            type="submit"
            disabled={saving}
            className="flex items-center gap-1.5 rounded-lg bg-sky-600 px-3.5 py-2 text-xs font-semibold text-white transition hover:bg-sky-500 disabled:opacity-50"
          >
            {saving ? <Loader2 className="h-3.5 w-3.5 animate-spin" /> : <Save className="h-3.5 w-3.5" />}
            Save to .confluencesynkmd.json
          </button>
          <button
            type="button"
            onClick={handleTest}
            disabled={testing}
            className="flex items-center gap-1.5 rounded-lg border border-slate-700 bg-slate-800 px-3.5 py-2 text-xs font-medium text-slate-200 transition hover:bg-slate-700 disabled:opacity-50"
          >
            {testing ? <Loader2 className="h-3.5 w-3.5 animate-spin" /> : <Server className="h-3.5 w-3.5" />}
            Test Connection
          </button>
        </div>

        {message && (
          <div
            className={`rounded-lg border px-3 py-2 text-xs ${
              message.ok
                ? 'border-emerald-500/30 bg-emerald-500/10 text-emerald-300'
                : 'border-rose-500/30 bg-rose-500/10 text-rose-300'
            }`}
          >
            {message.text}
          </div>
        )}

        {healthResult && (
          <div
            className={`flex items-start gap-2 rounded-lg border px-3 py-2 text-xs ${
              healthResult.ok
                ? 'border-emerald-500/30 bg-emerald-500/10 text-emerald-300'
                : 'border-rose-500/30 bg-rose-500/10 text-rose-300'
            }`}
          >
            {healthResult.ok ? (
              <CheckCircle2 className="mt-0.5 h-4 w-4 shrink-0" />
            ) : (
              <ShieldAlert className="mt-0.5 h-4 w-4 shrink-0" />
            )}
            <div>
              <p className="font-semibold">{healthResult.message}</p>
              {healthResult.detail && <p className="mt-0.5 opacity-80">{healthResult.detail}</p>}
            </div>
          </div>
        )}
      </form>

      {/* Right: Space & Page Tree Browser */}
      <div className="flex flex-col rounded-xl border border-slate-800 bg-slate-900/60 p-5 lg:col-span-5">
        <div className="flex items-center justify-between border-b border-slate-800 pb-3">
          <div className="flex items-center gap-2">
            <FolderTree className="h-4 w-4 text-sky-400" />
            <h2 className="text-sm font-semibold text-slate-100">Confluence Space &amp; Page Tree</h2>
          </div>
          <button
            type="button"
            onClick={handleLoadSpaces}
            disabled={loadingTree}
            className="flex items-center gap-1 rounded-md border border-slate-700 bg-slate-800 px-2.5 py-1 text-xs text-slate-200 hover:bg-slate-700"
          >
            <RefreshCw className={`h-3 w-3 ${loadingTree ? 'animate-spin' : ''}`} />
            Load Spaces
          </button>
        </div>

        {spaces.length > 0 && (
          <div className="mt-3 flex items-center gap-2">
            <select
              value={selectedSpace}
              onChange={(e) => loadTreeForSpace(e.target.value)}
              className="flex-1 rounded-lg border border-slate-700 bg-slate-950 px-2.5 py-1.5 text-xs text-slate-100"
            >
              {spaces.map((s) => (
                <option key={s.id} value={s.key}>
                  {s.key} — {s.name}
                </option>
              ))}
            </select>
            <button
              type="button"
              onClick={() => onSelectTarget(selectedSpace)}
              className="rounded-lg bg-sky-600/20 px-2.5 py-1.5 text-xs font-medium text-sky-300 hover:bg-sky-600/30"
            >
              Use Space
            </button>
          </div>
        )}

        {treeError && (
          <div className="mt-3 rounded-lg border border-rose-500/30 bg-rose-500/10 p-2.5 text-xs text-rose-300">
            {treeError}
          </div>
        )}

        <div className="mt-3 flex-1 overflow-auto rounded-lg border border-slate-800 bg-slate-950/70 p-2">
          {pages.length === 0 ? (
            <p className="p-4 text-center text-xs text-slate-500">
              Click <strong>Load Spaces</strong> after configuring your Confluence credentials to browse pages and select a parent page ID.
            </p>
          ) : (
            <ul className="space-y-1 text-xs">
              {pages.map((p) => (
                <li
                  key={p.id}
                  className="flex items-center justify-between rounded px-2 py-1.5 hover:bg-slate-800/70"
                >
                  <div className="min-w-0">
                    <p className="truncate font-medium text-slate-200">{p.title}</p>
                    <p className="font-mono text-[10px] text-slate-500">
                      ID: {p.id} {p.version ? `• v${p.version}` : ''}
                    </p>
                  </div>
                  <button
                    type="button"
                    onClick={() => onSelectTarget(selectedSpace, p.id)}
                    className="ml-2 shrink-0 rounded bg-slate-800 px-2 py-1 text-[11px] text-sky-300 hover:bg-sky-600 hover:text-white"
                  >
                    Use Parent
                  </button>
                </li>
              ))}
            </ul>
          )}
        </div>
      </div>
    </div>
  );
}
