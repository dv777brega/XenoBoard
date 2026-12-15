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
export interface Run extends NewRun {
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
