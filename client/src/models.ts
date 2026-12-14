export interface Agent {
  id: string;
  name: string;
  role: string;
  instructions: string;
  color: string;
}
export interface Execution {
  project: string;
  model: string;
  effort: string;
  writable: boolean;
  isolate: boolean;
}
export interface NewRun extends Execution {
  agentId: string;
  prompt: string;
}
export interface Run extends NewRun {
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
    reported.some((r) => r[field] != null)
      ? reported.reduce((n, r) => n + (r[field] ?? 0), 0)
      : null;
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
