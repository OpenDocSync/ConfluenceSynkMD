export type PageChangeKind = 'create' | 'update' | 'unchanged' | 'skip';
export type DiffLineKind = 'context' | 'added' | 'removed';
export type SyncModeOption = 'Upload' | 'Download' | 'LocalExport';

export interface DoctorCheckItem {
  name: string;
  status: string;
  ok: boolean;
  detail?: string | null;
}

export interface DoctorReport {
  profile: string;
  allOk: boolean;
  checks: DoctorCheckItem[];
}

export interface UiStatusResponse {
  version: string;
  runtime: string;
  profile: string;
  workspacePath: string;
  configPath: string;
  krokiConfigured: boolean;
  krokiUrl?: string | null;
  doctor: DoctorReport;
}

export interface UiConfigResponse {
  configPath: string;
  baseUrl: string;
  apiPath: string;
  apiVersion: string;
  authMode: string;
  userEmail: string;
  hasApiToken: boolean;
  apiTokenMasked?: string | null;
  hasBearerToken: boolean;
  bearerTokenMasked?: string | null;
  krokiUrl?: string | null;
  optimizeImages: boolean;
  maxImageWidth: number;
}

export interface UiConfigUpdateRequest {
  baseUrl?: string;
  apiPath?: string;
  apiVersion?: string;
  authMode?: string;
  userEmail?: string;
  apiToken?: string;
  bearerToken?: string;
  krokiUrl?: string;
  optimizeImages?: boolean;
  maxImageWidth?: number;
  saveToDisk?: boolean;
}

export interface UiHealthTestResponse {
  status: string;
  ok: boolean;
  message: string;
  detail?: string | null;
}

export interface UiSpaceDto {
  id: string;
  key: string;
  name: string;
  homepageId?: string | null;
}

export interface UiPageNodeDto {
  id: string;
  title: string;
  parentId?: string | null;
  version?: number | null;
}

export interface UiSpaceTreeResponse {
  space: UiSpaceDto;
  pages: UiPageNodeDto[];
}

export interface DiffLine {
  kind: DiffLineKind;
  text: string;
  oldLineNumber?: number | null;
  newLineNumber?: number | null;
}

export interface PagePlanItem {
  title: string;
  sourcePath: string;
  changeKind: PageChangeKind;
  existingPageId?: string | null;
  currentVersion?: number | null;
  addedLines: number;
  removedLines: number;
  attachmentCount: number;
  diffLines: DiffLine[];
  oldContent?: string | null;
  newContent?: string | null;
  sourceMarkdown?: string | null;
  attachments?: string[] | null;
}

export interface SyncPlan {
  mode: string;
  spaceKey: string;
  items: PagePlanItem[];
  createCount: number;
  updateCount: number;
  unchangedCount: number;
  skipCount: number;
}

export interface UiPlanRequest {
  mode: SyncModeOption;
  path: string;
  spaceKey: string;
  parentId?: string | null;
  rootPage?: string | null;
  keepHierarchy: boolean;
  skipUpdate: boolean;
  noWriteBack: boolean;
  renderMermaid: boolean;
  renderLatex: boolean;
  renderDrawio: boolean;
  renderPlantuml: boolean;
  titlePrefix?: string | null;
}

export interface UiPlanResponse {
  success: boolean;
  error?: string | null;
  plan?: SyncPlan | null;
  elapsedMs: number;
}

export interface UiExecuteRequest extends UiPlanRequest {
  selectedSourcePaths?: string[] | null;
}

export interface UiStartRunResponse {
  runId: string;
  status: string;
}

export interface UiRunEvent {
  timestampUtc: string;
  type: string;
  step: string;
  message: string;
  current?: number | null;
  total?: number | null;
}

export interface UiRunSnapshot {
  runId: string;
  mode: string;
  spaceKey: string;
  path: string;
  status: string;
  startedAtUtc: string;
  completedAtUtc?: string | null;
  itemsProcessed: number;
  itemsFailed: number;
  summary?: string | null;
  plan?: SyncPlan | null;
  events: UiRunEvent[];
}

export interface UiDiagramPreviewResponse {
  kind: string;
  contentType: string;
  content: string;
}

async function fetchJson<T>(url: string, init?: RequestInit): Promise<T> {
  const res = await fetch(url, {
    ...init,
    headers: {
      'Content-Type': 'application/json',
      ...(init?.headers ?? {}),
    },
  });

  if (!res.ok) {
    let msg = `HTTP ${res.status}`;
    try {
      const body = await res.json();
      if (body?.error) msg = body.error;
    } catch {
      // ignore non-json error body
    }
    throw new Error(msg);
  }

  return res.json() as Promise<T>;
}

export const api = {
  getStatus: (renderersOnly = false) =>
    fetchJson<UiStatusResponse>(`/api/status?renderersOnly=${renderersOnly}`),

  getConfig: () => fetchJson<UiConfigResponse>('/api/config'),

  updateConfig: (req: UiConfigUpdateRequest) =>
    fetchJson<UiConfigResponse>('/api/config', {
      method: 'PUT',
      body: JSON.stringify(req),
    }),

  testConnection: () =>
    fetchJson<UiHealthTestResponse>('/api/config/test', { method: 'POST' }),

  listSpaces: () => fetchJson<UiSpaceDto[]>('/api/confluence/spaces'),

  getSpaceTree: (spaceKey: string) =>
    fetchJson<UiSpaceTreeResponse>(`/api/confluence/spaces/${encodeURIComponent(spaceKey)}/tree`),

  computePlan: (req: UiPlanRequest) =>
    fetchJson<UiPlanResponse>('/api/plan', {
      method: 'POST',
      body: JSON.stringify(req),
    }),

  renderDiagramPreview: (kind: 'mermaid' | 'latex', source: string) =>
    fetchJson<UiDiagramPreviewResponse>('/api/preview/diagram', {
      method: 'POST',
      body: JSON.stringify({ kind, source }),
    }),

  executeSync: (req: UiExecuteRequest) =>
    fetchJson<UiStartRunResponse>('/api/sync/execute', {
      method: 'POST',
      body: JSON.stringify(req),
    }),

  listRuns: () => fetchJson<UiRunSnapshot[]>('/api/sync/runs'),

  getRun: (runId: string) => fetchJson<UiRunSnapshot>(`/api/sync/runs/${encodeURIComponent(runId)}`),
};
