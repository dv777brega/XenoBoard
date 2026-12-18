import { Component, ElementRef, ChangeDetectorRef, inject, ViewChild } from '@angular/core';
import { bootstrapApplication } from '@angular/platform-browser';
import { DatePipe, DecimalPipe } from '@angular/common';
import { Workspace } from './workspace';
import { Hub } from './hub';
import { Mcp } from './mcp';
import { Extensions } from './extensions';
import { Orb } from './orb';
import { Providers } from './providers';
import { Profile } from './profile';
import { ProviderBrand, labelFor } from './provider-brand';
import { SymbolIcon, Icon, avatar } from './icons';
import { ProjectDirectory } from './directory';
import { LiveOutput } from './output';
import {
  Agent,
  Provider,
  Limits,
  Review,
  emptyAgent,
  supports,
  authLabel,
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
  implementationPrompt,
  outcomeLabel,
  runPermission,
  runModel,
  RuntimeSelection,
  workspaceWriteDefault,
  writeRestriction,
} from './models';

@Component({
  selector: 'xeno-app',
  imports: [
    Workspace,
    Hub,
    Mcp,
    Extensions,
    Providers,
    Profile,
    ProviderBrand,
    SymbolIcon,
    DatePipe,
    DecimalPipe,
    Orb,
    ProjectDirectory,
    LiveOutput,
  ],
  templateUrl: './app.html',
  host: {
    '(document:keydown.escape)': 'dismiss()',
    '(document:click)': 'dismissPicker()',
  },
})
export class App {
  @ViewChild('modal') modal!: ElementRef<HTMLDialogElement>;
  cd = inject(ChangeDetectorRef);
  data: Dashboard = { agents: [], runs: [], codex: { available: false, message: '', version: '' } };
  revision = 0;
  loaded = false;
  offline = false;
  busy = false;
  picker = false;
  expanded = false;
  tabs: { name: string; icon: Icon }[] = [
    { name: 'Overview', icon: 'LayoutDashboard' },
    { name: 'Workspace', icon: 'SquareTerminal' },
    { name: 'Tasks', icon: 'Kanban' },
    { name: 'Messages', icon: 'MessagesSquare' },
    { name: 'Memory', icon: 'BookOpen' },
    { name: 'Review', icon: 'FileDiff' },
    { name: 'Agents', icon: 'Bot' },
    { name: 'Runs', icon: 'History' },
    { name: 'Providers', icon: 'Server' },
    { name: 'Extensions', icon: 'Package' },
    { name: 'MCP', icon: 'Cable' },
  ];
  tab = this.tabs.find((t) => t.name.toLowerCase() === location.hash.slice(1))?.name ?? 'Overview';
  collapsed = this.pref('collapsed') === '1';
  compact = this.pref('compact') === '1';
  noMotion = this.pref('static') === '1';
  drawer = false;
  focusMode = false;
  sessionRunId = '';
  pref(key: string) {
    try {
      return localStorage.getItem('xeno-' + key);
    } catch {
      return null;
    }
  }
  savePref(key: string, value: string | boolean) {
    try {
      localStorage.setItem('xeno-' + key, typeof value === 'boolean' ? (value ? '1' : '0') : value);
    } catch {}
  }
  get projectName() {
    return this.project.split(/[\\/]/).filter(Boolean).at(-1) || this.project || 'Choose project';
  }
  openSession(run: Run) {
    this.close();
    this.sessionRunId = run.id;
    this.go('Workspace');
  }
  approveRun(body: NewRun, restart = false) {
    if (this.busy) return;
    const restriction = this.permissionRestriction(this.agent(body.agentId), body.provider);
    if (body.writable && restriction) {
      this.error = 'Workspace-write unavailable. ' + restriction;
      return;
    }
    this.pending = body;
    this.approvedDelegates = body.writable && body.agentId === 'xeno' ? this.writeCandidates : [];
    this.restart = restart;
    if (body.writable) this.show('Approve workspace write');
    else if (implementationPrompt(body.prompt)) this.show('Confirm read-only run');
    else this.send('runs', body);
  }
  layoutToggle(option: 'collapsed' | 'compact' | 'noMotion') {
    this[option] = !this[option];
    this.savePref(option === 'noMotion' ? 'static' : option, this[option]);
  }
  toggleRail() {
    if (matchMedia('(max-width: 1080px)').matches) this.drawer = !this.drawer;
    else this.layoutToggle('collapsed');
  }
  openAgent(a: Agent) {
    const last = this.data.runs.find((r) => r.agentId === a.id && r.project === this.project);
    this.select(a);
    this.sessionRunId = last?.id || 'new-' + a.id;
    this.go('Workspace');
  }
  dismiss() {
    this.expanded = false;
    this.picker = false;
    if (this.dialog) return;
    this.drawer = false;
    this.focusMode = false;
  }
  dialog = '';
  installCommand = '';
  async quit(){
    try {
      await this.request('desktop/quit',{confirm:true});
      this.close();
      document.body.textContent='XenoBoard stopped. You can close this tab.';
    } catch(e){this.error=(e as Error).message;this.cd.markForCheck();}
  }
  query = '';
  status = '';
  selectedId = this.pref('agent') ?? '';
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
  config: Pick<Execution, 'project' | 'isolate'> = { project: '', isolate: false };
  permissionChoice: boolean | null = null;
  readonly runtimes = new RuntimeSelection();
  workspaceDraft = this.newWorkspaceDraft();
  pending?: NewRun;
  approvedDelegates: Agent[] = [];
  restart = false;
  providers: Provider[] = [];
  providerFilter = '';
  planner = this.pref('planner') || 'codex';
  catalogError = '';
  checking = false;
  testing = '';
  testResult: Record<string, string> = {};
  limits?: Limits;
  editedLimits?: Limits;
  note = '';
  labelFor = labelFor;
  auth = authLabel;
  supports = supports;
  runPermission = runPermission;
  runModel = runModel;
  outcomeLabel = outcomeLabel;
  sessionId = '';
  dependsOn = '';
  review?: Review;
  get providerId() {
    return this.selected === coordinator ? this.planner : this.selected?.provider || 'codex';
  }
  provider(id: string) {
    return this.providers.find((p) => p.id === id);
  }
  get current() {
    return this.provider(this.providerId);
  }
  get chosen() {
    return this.provider(this.detailId);
  }
  get available() {
    return this.current?.available ?? (this.providerId === 'codex' && this.data.codex.available);
  }
  get connectionName() {
    return this.providerId === 'codex' ? 'Codex' : this.current?.name || labelFor(this.providerId);
  }
  permissionRestriction(agent?: Agent, providerId = agent?.provider || '') {
    if (agent === coordinator && this.providers.length) {
      const planner = this.provider(providerId);
      if (!planner?.available || !supports(planner, 'coordinator')) {
        return `${labelFor(providerId)} is unavailable for delegation.`;
      }
      if (!this.writeCandidates.length) return 'No available delegated profile can write to the workspace.';
    }
    const provider = this.provider(providerId);
    const restriction = writeRestriction(agent, provider, labelFor(providerId));
    return restriction || (provider && !provider.available ? `${provider.name} is unavailable. ${provider.message}` : '');
  }
  get writeRestriction() {
    return this.permissionRestriction(this.selected, this.providerId);
  }
  get wantsWrite() {
    return this.permissionChoice ?? workspaceWriteDefault(this.selected);
  }
  get runtimeSettings() {
    return this.runtimes.get(this.providerId, this.selected);
  }
  editRuntime(agent: Agent, settings: Pick<Execution, 'model' | 'effort'>) {
    this.show('Edit agent', agent.id);
    this.draft.model = settings.model;
    this.draft.effort = settings.effort;
    this.editingRuntime = true;
  }
  editingRuntime = false;
  setModel(model: string) {
    this.runtimes.set(this.providerId, this.selected, model, '');
  }
  setEffort(effort: string) {
    this.runtimes.set(this.providerId, this.selected, this.runtimeSettings.model, effort);
  }
  setPlanner(providerId: string) {
    this.planner = providerId;
    this.savePref('planner', providerId);
    this.sessionId = '';
  }
  newWorkspaceDraft() {
    return { prompt: '', permission: null as boolean | null, isolate: false, runtimes: new RuntimeSelection() };
  }
  get filteredAgents() {
    return this.agents.filter((a) => !this.providerFilter || a.provider === this.providerFilter);
  }
  get fleet() {
    return this.data.runs.filter(active);
  }
  providerUsage(id: string) {
    return usage(this.data.runs.filter((r) => r.provider === id));
  }
  get dependencies() {
    return this.data.runs.filter(
      (r) => r.project === this.project && (r.status === 'completed' || active(r)),
    );
  }
  get timeline() {
    return this.data.runs.filter((r) => r.dependsOn || r.parentId);
  }
  source(id: string) {
    return this.data.runs.find((r) => r.id === id);
  }
  async loadProviders(refresh = false) {
    if (this.checking) return;
    this.checking = true;
    try {
      const [items, limits] = await Promise.all([
        this.request('providers', undefined, 'GET'),
        this.request('limits', undefined, 'GET'),
      ]);
      this.providers = refresh
        ? await Promise.all(items.map((p: Provider) => this.request('providers/' + p.id + '/test', {})))
        : items;
      this.limits = limits;
      this.catalogError = '';
    } catch (e) {
      this.catalogError = 'Provider status unavailable. Retry the connection.';
    } finally {
      this.checking = false;
      this.cd.markForCheck();
    }
  }
  async testProvider(id: string) {
    if (this.testing) return;
    this.testing = id;
    try {
      const p: Provider = await this.request('providers/' + id + '/test', {});
      this.providers = this.providers.map((item) => (item.id === id ? p : item));
      this.testResult[id] = 'Last check · ' + p.message;
    } catch (e) {
      this.testResult[id] = 'Could not check this provider.';
    } finally {
      this.testing = '';
      this.cd.markForCheck();
    }
  }
  async action(path: string, body?: unknown, method?: string) {
    if (this.busy) return;
    this.busy = true;
    this.note = this.error = '';
    const dialog = this.dialog,
      id = this.detailId;
    try {
      const result = await this.request(path, body, method);
      if (dialog !== this.dialog || id !== this.detailId) return;
      if (path === 'limits') {
        this.limits = result;
        this.close();
      } else if (path.endsWith('/review')) this.review = result;
      else if (path.endsWith('/merge')) {
        this.review = undefined;
        this.note = 'Changes applied to the project. Review before committing.';
      } else if (path.endsWith('/install'))
        this.note = 'Installer opened. Finish in the terminal, then test the connection.';
      else if (path.endsWith('/login'))
        this.note = 'Complete the official sign-in in the terminal, then test the connection.';
      else {
        this.note = body
          ? 'Key saved to the desktop keyring.'
          : 'Saved key removed. Native sign-in is unchanged.';
        delete this.testResult[id];
        await this.loadProviders();
      }
      this.confirm = false;
    } catch (e) {
      if (dialog === this.dialog && id === this.detailId)
        this.error = e instanceof Error ? e.message : 'Operation failed.';
    } finally {
      this.busy = false;
      this.cd.markForCheck();
    }
  }
  setLimit(l: Limits, id: string, value: string) {
    if (value) l.providers[id] = +value;
    else delete l.providers[id];
  }
  saveKey(field: HTMLInputElement) {
    const key = field.value.trim();
    field.value = '';
    if (key) this.action('providers/' + this.detailId + '/connect', { key });
  }
  get models() {
    return this.current?.models ?? (this.providerId === 'codex' ? this.system?.models : []) ?? [];
  }
  get efforts() {
    return this.models.find((m) => m.id === this.runtimeSettings.model)?.efforts ?? [];
  }
  get modelListed() {
    return this.models.some((m) => m.id === this.runtimeSettings.model);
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
  get writeCandidates() {
    return this.agents.filter((agent) =>
      this.provider(agent.provider)?.available && !this.permissionRestriction(agent));
  }
  get writableDelegateNames() {
    return this.approvedDelegates.map((agent) => agent.name).join(', ');
  }
  canConfirmDelivery(run: Run) {
    return run.status === 'completed' && run.writable && run.outcome !== 'delivered' &&
      (run.agentId !== 'xeno' ||
        (this.delegated.some((child) => child.writable) && this.delegated.every((child) => child.status === 'completed')));
  }
  get totals() {
    return usage(this.data.runs);
  }
  chooseProject(dir: Directory) {
    this.sessionId = this.dependsOn = '';
    if (dir.path !== this.project) {
      this.config.isolate = false;
      this.permissionChoice = null;
      this.workspaceDraft.isolate = false;
      this.workspaceDraft.permission = null;
    }
    this.config.project = dir.path;
    this.drawer = false;
    this.sessionRunId = '';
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
    setTimeout(
      () => this.monitor(),
      document.hidden
        ? 30000
        : this.tab === 'Overview' || this.dialog === 'System monitor'
          ? 3000
          : 15000,
    );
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
        (!this.providerFilter || r.provider === this.providerFilter) &&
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
    if (avatar(a?.avatar)) return avatar(a?.avatar)!;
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
    window.addEventListener('hashchange', () => {
      const tab =
        this.tabs.find((t) => t.name.toLowerCase() === location.hash.slice(1))?.name ?? 'Overview';
      if (tab !== this.tab) {
        this.go(tab, false);
        this.cd.markForCheck();
      }
    });
    Promise.all([this.monitor(),this.loadProviders()]).then(()=>{
      if(this.system?.desktop && !this.pref('setup') && !this.dialog){
        this.show('Welcome to XenoBoard');
        this.savePref('setup',true);
        this.cd.markForCheck();
      }
    });
    setInterval(() => {
      if (!document.hidden && !this.testing && !this.busy) this.loadProviders();
    }, 30000);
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
      if (!document.hidden && !this.streamOpen) await this.refresh();
      setTimeout(loop, this.streamOpen || document.hidden ? 10000 : 2000);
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
        for (const agent of data.agents) {
          const previous = this.agent(agent.id);
          if (previous && (previous.provider !== agent.provider || previous.model !== agent.model ||
              previous.effort !== agent.effort)) {
            this.runtimes.reset(previous);
            this.workspaceDraft.runtimes.reset(previous);
          }
        }
        this.data = data;
        this.revision++;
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
  go(tab: string, writeHash = true) {
    this.drawer = false;
    this.focusMode = false;
    if (writeHash && this.tab !== tab) location.hash = tab.toLowerCase();
    this.providerFilter = '';
    this.tab = tab;
    this.query = this.status = this.error = '';
    this.expanded = false;
    window.scrollTo(0, 0);
    requestAnimationFrame(() =>
      document
        .querySelector('.mobile-tabs .active')
        ?.scrollIntoView({ block: 'nearest', inline: 'nearest' }),
    );
  }
  select(agent: Agent) {
    if (agent.id !== this.selected?.id) {
      this.sessionId = '';
      this.continuing = false;
    }
    this.selectedId = agent.id;
    this.savePref('agent', agent.id);
    this.picker = false;
    this.error = '';
    this.expanded = false;
  }
  focus() {
    setTimeout(() => document.querySelector('textarea#prompt')?.scrollIntoView({ block: 'nearest' }));
    setTimeout(() =>
      document.querySelector<HTMLTextAreaElement>('#prompt')?.focus({ preventScroll: true }),
    );
  }
  show(dialog: string, id = '') {
    this.editingRuntime = false;
    this.note = '';
    this.review = undefined;
    if (dialog === 'Execution limits' && this.limits) this.editedLimits = structuredClone(this.limits);
    this.installCommand = '';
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
  async request(path: string, body?: unknown, method = body ? 'POST' : 'GET') {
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
        const run = body as NewRun;
        const scope = run.agentId === 'xeno' ? { writeAgentIds: this.approvedDelegates.map((agent) => agent.id) } : {};
        const { approval } = await this.request('approval', { ...run, ...scope });
        body = { ...(body as NewRun), approval };
      }
      const result = await this.request(path, body, method);
      await this.refresh();
      if (path === 'runs') {
        if (this.tab === 'Overview' && !this.restart && this.prompt === this.pending?.prompt) this.prompt = '';
        this.pending = undefined;
        if (!this.restart) this.sessionId = this.dependsOn = '';
        if (!this.restart) this.continuing = false;
        if (this.tab === 'Workspace') {
          if (this.sessionRunId.startsWith('new')) this.workspaceDraft = this.newWorkspaceDraft();
          this.close();
          this.sessionRunId = result.id;
        } else {
          if (this.tab === 'Overview') this.permissionChoice = null;
          this.show('Run details', result.id);
        }
      } else if (path === 'agents') {
        this.select(result);
        this.close();
      } else if (method === 'PUT' && path.startsWith('agents/')) {
        this.runtimes.reset(result);
        this.workspaceDraft.runtimes.reset(result);
        this.close();
      } else if (path.endsWith('/delivery')) {
        this.show('Run details', result.id);
      } else if (!body || method === 'PUT') this.close();
    } catch (e) {
      this.error = e instanceof Error ? e.message : 'Connection failed.';
    } finally {
      this.busy = false;
      this.cd.markForCheck();
    }
  }
  duplicate(a: Agent) {
    this.show('New agent');
    this.draft = { ...a, mcp: '', id: '', name: a.name.slice(0, 34) + ' copy' };
  }
  exportProfile(a: Agent) {
    const { id, mcp, ...profile } = a;
    const link = document.createElement('a');
    link.download = a.name.replace(/[^a-zA-Z0-9_-]/g, '_') + '.json';
    link.href = URL.createObjectURL(
      new Blob([JSON.stringify(profile, null, 2)], { type: 'application/json' }),
    );
    link.click();
    setTimeout(() => URL.revokeObjectURL(link.href), 3000);
  }
  async readProfile(input: HTMLInputElement) {
    const file = input.files?.[0];
    input.value = '';
    if (!file) return;
    try {
      if (file.size > 60000) throw Error();
      const data = JSON.parse(await file.text());
      const draft = emptyAgent();
      for (const key of Object.keys(draft) as (keyof Agent)[]) {
        if (key === 'id' || key === 'mcp' || !Object.hasOwn(data, key)) continue;
        if (
          typeof data[key] !== typeof draft[key] &&
          !(key === 'budget' && typeof data[key] === 'number')
        )
          throw Error();
        Object.assign(draft, { [key]: data[key] });
      }
      if (
        !draft.name ||
        !draft.instructions ||
        !draft.role ||
        !/^#[0-9a-f]{6}$/i.test(draft.color) ||
        !this.provider(draft.provider)
      )
        throw Error();
      this.show('New agent');
      this.draft = draft;
      this.note = 'Review the imported instructions and permissions before saving.';
    } catch {
      this.show('Import profile');
      this.error = 'Choose a valid XenoBoard JSON profile under 60 KB with a known provider.';
    } finally {
      this.cd.markForCheck();
    }
  }
  create() {
    const { id, ...payload } = this.draft;
    if (this.dialog === 'Edit agent') this.send('agents/' + this.draft.id, payload, 'PUT');
    else this.send('agents', payload);
  }
  dispatch(r?: Run) {
    if (this.busy || (!r && !this.available) || this.offline) return;
    if (!r && (!this.selected || !this.prompt.trim() || !this.project)) return;
    const { agentId, prompt } = r ?? { agentId: this.selected.id, prompt: this.prompt };
    this.approveRun({
      ...(r ? options(r) : { ...this.config, ...this.runtimeSettings, writable: this.wantsWrite }),
      provider: r?.provider || this.providerId,
      sessionId: r ? '' : this.sessionId,
      dependsOn: r?.dependsOn || (!r ? this.dependsOn : ''),
      agentId,
      prompt,
      project: r?.project || this.project,
    }, !!r);
  }
  handoff(r: Run) {
    this.compose(this.agents.find((a) => a.id !== r.agentId) ?? this.agents[0], '');
    this.config.project = r.project;
    this.permissionChoice = this.config.isolate = false;
    this.dependsOn = r.id;
    this.continuing = false;
  }
  restore(r: Run) {
    this.compose(this.agent(r.agentId), r.prompt);
    if (r.agentId === 'xeno') this.setPlanner(r.provider);
    const execution = options(r);
    this.config = { project: execution.project, isolate: execution.isolate };
    if (r.provider === this.providerId) this.runtimes.set(r.provider, this.selected, execution.model, execution.effort);
    this.permissionChoice = execution.writable;
    this.dependsOn = r.dependsOn || '';
  }
  followUp(r: Run) {
    this.restore(r);
    if (r.worktree) {
      this.config.project = r.worktree;
      this.dependsOn = '';
      this.config.isolate = false;
    }
    if (r.agentId !== 'xeno' && r.sessionId && supports(this.provider(r.provider), 'resume')) {
      this.sessionId = r.sessionId;
      this.continuing = false;
      this.prompt = '';
      this.dependsOn = '';
      this.config.isolate = false;
      return;
    }
    const prompt = r.prompt.length > 2200 ? '…' + r.prompt.slice(-2200) : r.prompt;
    const output = r.output.length > 3500 ? '…' + r.output.slice(-3500) : r.output;
    const context =
      'Previous task:\n' + prompt + '\n\nPrevious response:\n' + output + '\n\nFollow-up:\n';
    this.continuing = true;
    this.prompt = context;
    setTimeout(() => {
      const input = document.querySelector<HTMLTextAreaElement>('#prompt');
      input?.setSelectionRange(context.length, context.length);
      if (input) input.scrollTop = input.scrollHeight;
    });
  }
  retry(r: Run) {
    this.continuing = false;
    this.restore(r);
  }
}
bootstrapApplication(App);
