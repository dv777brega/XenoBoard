export interface Agent {
  id: string;
  name: string;
  role: string;
  instructions: string;
  color: string;
  provider: string;
  model: string;
  effort: string;
  avatar: string;
  skills: string;
  mcp: string;
  tools: string;
  access: string;
  defaultPermission: Permission;
  minutes: number;
  budget: number | null;
}
export interface Execution {
  project: string;
  model: string;
  effort: string;
  writable: boolean;
  isolate: boolean;
}
export interface NewRun extends Execution {
  taskId?: string;
  agentId: string;
  prompt: string;
  provider: string;
  sessionId: string | null;
  dependsOn: string;
}
export type Permission = 'read-only' | 'workspace-write';
export interface Run extends NewRun {
  reportedModel?: string | null;
  effectivePermission?: Permission;
  permissionWarning?: string;
  outcome?: string;
  events?: string;
  id: string;
  status: string;
  output: string;
  error: string;
  createdAt: string;
  startedAt: string | null;
  finishedAt: string | null;
  parentId: string | null;
  terminal: string;
  inputTokens: number | null;
  cachedInputTokens: number | null;
  outputTokens: number | null;
  worktree: string | null;
}
export interface Dashboard {
  agents: Agent[];
  runs: Run[];
  codex: { available: boolean; version: string; message: string };
}
export interface SystemInfo {
  cpuPercent: number | null;
  ramUsedBytes: number;
  ramTotalBytes: number;
  workspace: string;
  models: { id: string; efforts: string[] }[];
  canPause: boolean;
  desktop: boolean;
  windows: boolean;
}
export interface Directory {
  path: string;
  parent: string | null;
  directories: string[];
  git: boolean;
}
export const coordinator: Agent = {
  ...emptyAgent(),
  id: 'xeno',
  name: 'XENO',
  role: 'Coordinator',
  instructions:
    'Reads the project and delegates tasks to up to four agent profiles. Each task runs separately.',
  color: '#5de6d1',
};
export const active = (r: Run) => ['queued', 'running', 'paused'].includes(r.status);
export const options = (r: Execution): Execution => ({
  project: r.project ?? '',
  model: r.model ?? '',
  effort: r.effort ?? '',
  writable: !!r.writable,
  isolate: !!r.isolate,
});
export const permissionLabel = (permission: Permission) =>
  permission === 'workspace-write' ? 'Workspace-write' : 'Read-only';
export const runPermission = (r: Run) =>
  permissionLabel(r.effectivePermission ?? (r.writable && r.agentId !== 'xeno' ? 'workspace-write' : 'read-only'));
export const runModel = (r: Run) =>
  r.reportedModel || (r.model ? r.model + ' (requested)' : 'Provider default (unreported)');
export const outcomeLabel = (outcome?: string) =>
  outcome === 'delivered' ? 'Delivered' :
    outcome === 'delegated' ? 'Tasks dispatched' :
      outcome === 'finished' ? 'Run finished' : '';

export const workspaceWriteDefault = (agent?: Agent) => agent?.defaultPermission === 'workspace-write';

export function writeRestriction(agent: Agent | undefined, provider: Provider | undefined, label: string) {
  if (agent?.id === coordinator.id) return '';
  if (agent?.access === 'read-only') return `${agent.name} is restricted to read-only access in its profile.`;
  if (!provider) return 'The provider capabilities are unavailable.';
  return supports(provider, 'write') ? '' : `${label} supports read-only access only.`;
}

export const implementationPrompt = (prompt: string) =>
  /\b(?:implement|fix|refactor|patch|modify|edit|write|rewrite|create|add|remove|delete|update|build|install|migrate|repair|rename|replace|deploy|deliver)\b/i.test(prompt);

export class RuntimeSelection {
  private readonly overrides = new Map<string, { model: string; effort: string }>();

  get(providerId: string, agent?: Agent) {
    return this.overrides.get(agent?.id + '/' + providerId) ??
      { model: agent?.model ?? '', effort: agent?.effort ?? '' };
  }

  set(providerId: string, agent: Agent | undefined, model: string, effort: string) {
    if (!agent) return;
    const key = agent.id + '/' + providerId;
    if (!model) this.overrides.delete(key);
    else this.overrides.set(key, { model, effort });
  }

  reset(agent: Agent) {
    this.overrides.delete(agent.id + '/' + agent.provider);
  }
}
export function usage(runs: Run[]) {
  const reported = runs.filter((r) => r.inputTokens != null || r.outputTokens != null);
  const sum = (field: 'inputTokens' | 'outputTokens' | 'cachedInputTokens') =>
    reported.some((r) => r[field] != null) ? reported.reduce((n, r) => n + (r[field] ?? 0), 0) : null;
  const input = sum('inputTokens'),
    output = sum('outputTokens');
  return {
    count: reported.length,
    input,
    output,
    cached: sum('cachedInputTokens'),
    total: reported.length ? (input ?? 0) + (output ?? 0) : null,
  };
}

export function emptyAgent(): Agent {
  return {
    id: '',
    name: '',
    role: '',
    instructions: '',
    color: '#a78bfa',
    provider: 'codex',
    model: '',
    effort: '',
    avatar: '',
    skills: '',
    mcp: '',
    tools: 'default',
    access: 'ask',
    defaultPermission: 'read-only',
    minutes: 15,
    budget: null,
  };
}
export interface Provider {
  liveVerified?: boolean;
  rateLimitedUntil?: string | null;
  preview?: boolean;
  id: string;
  name: string;
  installed: boolean;
  version: string;
  authenticated: boolean | null;
  available: boolean;
  message: string;
  models: SystemInfo['models'];
  capabilities: string[];
  docs: string;
  install: string;
  installer?: string;
  login: string;
  supportsKey: boolean;
  hasKey: boolean;
}
export interface Limits {
  global: number;
  providers: Record<string, number>;
}
export interface Review {
  diff: string;
  conflict: boolean;
  reason: string;
  digest: string;
}
export const supports = (p: Provider | undefined, cap: string) => p?.capabilities.includes(cap) ?? false;
export const authLabel = (p: Provider) =>
  p.authenticated === null
    ? p.id === 'ollama' && p.available
      ? 'Local runtime'
      : 'Unverified'
    : p.authenticated
      ? 'Authenticated'
      : 'Not connected';

export const capabilityLabels: Record<string, string> = {
  read: 'Read-only',
  write: 'Write',
  tools: 'Tools',
  usage: 'Tokens',
  streaming: 'Streaming',
  pause: 'Pause',
  resume: 'Session resume',
  coordinator: 'Coordinator',
  budget: 'USD budget',
  mcp: 'MCP',
  files: 'Files only',
  cancel: 'Cancel',
  login: 'Native login',
};
