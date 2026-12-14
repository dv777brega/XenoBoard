import { Component, ElementRef, ChangeDetectorRef, inject, ViewChild } from '@angular/core';
import { bootstrapApplication } from '@angular/platform-browser';
import { DatePipe, DecimalPipe } from '@angular/common';
import { Orb } from './orb';
import { SymbolIcon, Icon } from './icons';
import { ProjectDirectory } from './directory';
import { LiveOutput } from './output';
import {
  Agent,
  Run,
  Dashboard,
  Execution,
  NewRun,
  SystemInfo,
  Directory,
  coordinator,
  active,
  options,
  usage,
} from './models';

const emptyAgent = () => ({ id: '', name: '', role: '', instructions: '', color: '#a78bfa' });
@Component({
  selector: 'xeno-app',
  imports: [SymbolIcon, DatePipe, DecimalPipe, Orb, ProjectDirectory, LiveOutput],
  templateUrl: './app.html',
  host: {
    '(document:keydown.escape)': 'expanded=false; picker=false',
    '(document:click)': 'dismissPicker()',
  },
})
class App {
  @ViewChild('modal') modal!: ElementRef<HTMLDialogElement>;
  cd = inject(ChangeDetectorRef);
  data: Dashboard = { agents: [], runs: [], codex: { available: false, message: '', version: '' } };
  loaded = false;
  offline = false;
  busy = false;
  picker = false;
  expanded = false;
  tabs: { name: string; icon: Icon }[] = [
    { name: 'Overview', icon: 'LayoutDashboard' },
    { name: 'Agents', icon: 'Bot' },
    { name: 'Runs', icon: 'History' },
  ];
  tab = 'Overview';
  dialog = '';
  query = '';
  status = '';
  selectedId = '';
  prompt = '';
  error = '';
  detailId = '';
  confirm = false;
  copied = false;
  draft = emptyAgent();
  coordinator = coordinator;
  active = active;
  usage = usage;
  system?: SystemInfo;
  stale = false;
  streamOpen = false;
  terminal = false;
  continuing = false;
  config: Execution = { project: '', model: '', effort: '', isolate: false, writable: false };
  pending?: NewRun;
  restart = false;
  get models() {
    return this.system?.models ?? [];
  }
  get efforts() {
    return this.models.find((m) => m.id === this.config.model)?.efforts ?? [];
  }
  get project() {
    return this.config.project || this.system?.workspace || '';
  }
  get ram() {
    return this.system?.ramTotalBytes
      ? (this.system.ramUsedBytes / this.system.ramTotalBytes) * 100
      : null;
  }
  hasRun(id: string) {
    return this.data.runs.some((r) => r.id === id);
  }
  get delegated() {
    return this.data.runs.filter((r) => r.parentId === this.detailId);
  }
  get totals() {
    return usage(this.data.runs);
  }
  chooseProject(dir: Directory) {
    this.config.project = dir.path;
    this.config.isolate = false;
    this.config.writable = false;
    this.close();
  }
  async monitor() {
    try {
      const res = await fetch('/api/system', { signal: AbortSignal.timeout(7000) });
      if (!res.ok) throw Error();
      this.system = await res.json();
      this.stale = false;
    } catch {
      this.stale = true;
    }
    this.cd.markForCheck();
    setTimeout(() => this.monitor(), document.hidden ? 10000 : 3000);
  }

  colors = ['#a78bfa', '#22d3ee', '#34d399', '#fbbf24', '#fb7185', '#60a5fa', '#fb923c'];
  get agents() {
    return this.data.agents;
  }
  get selected() {
    return this.agent(this.selectedId) ?? this.agents[0];
  }
  get visible() {
    if (
      this.selected === coordinator ||
      this.agents.length < 5 ||
      this.agents.slice(0, 4).includes(this.selected)
    )
      return this.agents.slice(0, 4);
    return [...this.agents.slice(0, 3), this.selected];
  }
  get detail() {
    return this.data.runs.find((r) => r.id === this.detailId);
  }
  get runs() {
    if (this.tab === 'Overview') return this.data.runs.slice(0, 5);
    return this.data.runs.filter(
      (r) =>
        (!this.status || r.status === this.status) &&
        (r.prompt + ' ' + this.agent(r.agentId)?.name)
          .toLowerCase()
          .includes(this.query.toLowerCase().trim()),
    );
  }
  agent(id: string) {
    return id === coordinator.id ? coordinator : this.agents.find((a) => a.id === id);
  }
  count(status: string) {
    return this.data.runs.filter((r) => r.status === status).length;
  }
  state(a: Agent) {
    const runs = this.data.runs.filter((r) => r.agentId === a.id);
    return runs.some((r) => r.status === 'running')
      ? 'Running'
      : runs.some((r) => r.status === 'paused')
        ? 'Paused'
        : runs.some((r) => r.status === 'queued')
          ? 'Queued'
          : 'Idle';
  }
  icon(a?: Agent): Icon {
    const map: Record<string, Icon> = {
      xeno: 'Sparkles',
      architect: 'Layers',
      phantom: 'Ghost',
      nexus: 'Cpu',
      sentinel: 'ShieldCheck',
    };
    return a && Object.hasOwn(map, a.id) ? map[a.id] : 'Bot';
  }
  duration(r: Run) {
    if (!r.startedAt) return '—';
    let s = Math.max(
      0,
      Math.floor(
        ((r.finishedAt ? Date.parse(r.finishedAt) : Date.now()) - Date.parse(r.startedAt)) / 1000,
      ),
    );
    return s < 60 ? s + 's' : Math.floor(s / 60) + 'm ' + (s % 60) + 's';
  }

  constructor() {
    this.monitor();
    const events = new EventSource('/api/events');
    let scheduled = false;
    const invalidate = () => {
      if (scheduled) return;
      scheduled = true;
      setTimeout(() => {
        scheduled = false;
        this.refresh();
      }, 150);
    };
    events.onopen = () => {
      this.streamOpen = true;
      invalidate();
    };
    events.onerror = () => {
      this.streamOpen = false;
      this.cd.markForCheck();
    };
    events.onmessage = invalidate;
    document.addEventListener('visibilitychange', () => {
      if (!document.hidden) invalidate();
    });
    setInterval(() => {
      if (!document.hidden && this.data.runs.some(active)) this.cd.markForCheck();
    }, 1000);
    const loop = async () => {
      await this.refresh();
      setTimeout(loop, document.hidden ? 12000 : this.streamOpen ? 6000 : 1500);
    };
    loop();
  }
  private seq = 0;
  private etag: string | null = null;
  async refresh() {
    const seq = ++this.seq;
    try {
      const res = await fetch('/api/dashboard', {
        headers: this.etag ? { 'If-None-Match': this.etag } : {},
        signal: AbortSignal.timeout(10000),
      });
      if (res.status === 304) {
        if (seq === this.seq) this.offline = false;
        this.cd.markForCheck();
        return;
      }
      if (!res.ok) throw Error();
      const data: Dashboard = await res.json();
      if (seq === this.seq) {
        this.data = data;
        this.etag = res.headers.get('ETag');
        this.loaded = true;
        this.offline = false;
      }
    } catch {
      if (seq === this.seq) this.offline = true;
    }
    this.cd.markForCheck();
  }
  dismissPicker() {
    this.picker = false;
  }
  go(tab: string) {
    this.tab = tab;
    this.query = this.status = this.error = '';
    this.expanded = false;
    window.scrollTo(0, 0);
  }
  select(agent: Agent) {
    this.selectedId = agent.id;
    this.picker = false;
    this.error = '';
    this.expanded = false;
  }
  focus() {
    setTimeout(() =>
      document.querySelector('textarea#prompt')?.scrollIntoView({ block: 'nearest' }),
    );
    setTimeout(() =>
      document.querySelector<HTMLTextAreaElement>('#prompt')?.focus({ preventScroll: true }),
    );
  }
  show(dialog: string, id = '') {
    this.dialog = dialog;
    this.detailId = id;
    this.error = '';
    this.confirm = this.copied = false;
    this.terminal = false;
    this.draft = dialog === 'Edit agent' ? { ...this.agent(id)! } : emptyAgent();
    this.modal.nativeElement.showModal();
    this.modal.nativeElement.scrollTop = 0;
  }
  close() {
    this.modal.nativeElement.close();
    this.dialog = this.error = '';
  }
  compose(a?: Agent, prompt?: string) {
    this.close();
    this.go('Overview');
    if (a) this.select(a);
    if (prompt !== undefined) this.prompt = prompt;
    this.focus();
  }
  async copy(output: string) {
    try {
      await navigator.clipboard.writeText(output);
      this.copied = true;
    } catch {
      this.error = 'Clipboard unavailable. Select the output to copy it manually.';
    }
    this.cd.markForCheck();
  }
  async request(path: string, body?: unknown, method = body ? 'POST' : 'DELETE') {
    const res = await fetch('/api/' + path, {
      method,
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(body),
      signal: AbortSignal.timeout(30000),
    });
    const result = await res.json().catch(() => null);
    if (!res.ok) throw Error(result?.error || 'Request failed (' + res.status + ').');
    return result;
  }
  async send(path: string, body?: unknown, method?: string, approve = false) {
    if (this.busy) return;
    this.busy = true;
    this.error = '';
    try {
      if (approve) {
        const { approval } = await this.request('approval', body);
        body = { ...(body as NewRun), approval };
      }
      const result = await this.request(path, body, method);
      await this.refresh();
      if (path === 'runs') {
        if (!this.restart && this.prompt === this.pending?.prompt) this.prompt = '';
        this.pending = undefined;
        if (!this.restart) this.continuing = false;
        this.config.writable = false;
        this.show('Run details', result.id);
      } else if (path === 'agents') {
        this.select(result);
        this.close();
      } else if (!body || method === 'PUT') this.close();
    } catch (e) {
      this.error = e instanceof Error ? e.message : 'Connection failed.';
    } finally {
      this.busy = false;
      this.cd.markForCheck();
    }
  }
  create() {
    const { name, role, instructions, color } = this.draft;
    const payload = { name, role, instructions, color };
    if (this.dialog === 'Edit agent') this.send('agents/' + this.draft.id, payload, 'PUT');
    else this.send('agents', payload);
  }
  dispatch(r?: Run) {
    if (this.busy || !this.data.codex.available || this.offline) return;
    if (!r && (!this.selected || !this.prompt.trim() || !this.project)) return;
    const { agentId, prompt } = r ?? { agentId: this.selected.id, prompt: this.prompt };
    this.restart = !!r;
    this.pending = {
      ...options(r ?? this.config),
      agentId,
      prompt,
      project: r?.project || this.project,
    };
    if (this.pending.writable) this.show('Approve workspace write');
    else this.send('runs', this.pending);
  }
  followUp(r: Run) {
    this.config = options(r);
    if (r.worktree) {
      this.config.project = r.worktree;
      this.config.isolate = false;
    }
    const prompt = r.prompt.length > 2200 ? '…' + r.prompt.slice(-2200) : r.prompt;
    const output = r.output.length > 3500 ? '…' + r.output.slice(-3500) : r.output;
    const context =
      'Previous task:\n' + prompt + '\n\nPrevious response:\n' + output + '\n\nFollow-up:\n';
    this.continuing = true;
    this.compose(this.agent(r.agentId), context);
    setTimeout(() => {
      const input = document.querySelector<HTMLTextAreaElement>('#prompt');
      input?.setSelectionRange(context.length, context.length);
      if (input) input.scrollTop = input.scrollHeight;
    });
  }
  retry(r: Run) {
    this.continuing = false;
    this.config = options(r);
    this.compose(this.agent(r.agentId), r.prompt);
  }
}
bootstrapApplication(App);
