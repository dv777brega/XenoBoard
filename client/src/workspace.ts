import { ChangeDetectionStrategy } from '@angular/core';
import { Component, Input, ChangeDetectorRef, inject } from '@angular/core';
import { DatePipe, DecimalPipe } from '@angular/common';
import type { App } from './main';
import { Agent, Run, NewRun, Review, active, supports, coordinator, workspaceWriteDefault } from './models';
import { SymbolIcon, Icon } from './icons';
import { ProviderBrand } from './provider-brand';
import { Transcript } from './transcript';

type Tool = { type: string; name: string; text: string; path?: string };
@Component({changeDetection:ChangeDetectionStrategy.Eager,
  selector: 'x-workspace',
  imports: [SymbolIcon, ProviderBrand, Transcript, DatePipe, DecimalPipe],
  templateUrl: './workspace.html',
  styleUrl: './workspace.css',
})
export class Workspace {
  @Input({ required: true }) app!: App;
  cd = inject(ChangeDetectorRef);
  agent?: Agent;
  run?: Run;
  active = active;
  supports = supports;
  coordinator = coordinator;
  mode = 'Conversation';

  search = '';
  filter = '';
  terminal = true;
  history = true;
  narrow = false;
  panel = false;
  left = 234;
  right = 290;
  bottom = 190;
  events: Tool[] = [];
  patch?: Review;
  message = '';
  waiting = false;
  priorEvents = '';
  draftAgent = '';
  private requested = '';
  private followup = { prompt: '', permission: null as boolean | null, isolate: false };

  private all = false;
  get sessions() {
    const q = this.filter.toLowerCase();
    return this.app.data.runs.filter(
      (r) =>
        (this.all || !r.project || r.project === this.app.project || r.id === this.run?.id) &&
        (!q ||
          [r.prompt, r.output, r.terminal, this.app.agent(r.agentId)?.name, r.provider].some((s) =>
            s?.toLowerCase().includes(q),
          )),
    );
  }
  get allProjects() {
    return this.all;
  }
  set allProjects(value: boolean) {
    this.all = value;
    this.retain('all', value);
  }
  get providerId() {
    return this.agent === coordinator ? this.run?.provider || this.app.planner : this.agent?.provider || '';
  }
  get runtime() {
    return this.app.provider(this.providerId);
  }
  get draft() {
    return this.run ? this.followup : this.app.workspaceDraft;
  }
  get writeRestriction() {
    return this.app.permissionRestriction(this.agent, this.providerId);
  }
  get wantsWrite() {
    return this.draft.permission ?? workspaceWriteDefault(this.agent);
  }
  get runtimeSettings() {
    return this.run ?? this.app.workspaceDraft.runtimes.get(this.providerId, this.agent);
  }
  get modelListed() {
    return this.runtime?.models.some(m => m.id === this.runtimeSettings.model) ?? false;
  }
  setModel(model: string) {
    this.app.workspaceDraft.runtimes.set(this.providerId, this.agent, model, '');
  }
  setEffort(effort: string) {
    this.app.workspaceDraft.runtimes.set(this.providerId, this.agent, this.runtimeSettings.model, effort);
  }
  get native() {
    return !!(
      this.run?.sessionId &&
      supports(this.runtime, 'resume') &&
      this.run.agentId !== 'xeno' &&
      this.agent?.provider === this.run.provider
    );
  }
  get working() {
    return this.run?.worktree || this.run?.project || this.app.project;
  }
  get archived() {
    return (
      !this.agent ||
      (!!this.run && this.agent.id !== 'xeno' && this.run.provider !== this.agent.provider)
    );
  }
  get efforts() {
    return this.runtime?.models.find((m) => m.id === this.runtimeSettings.model)?.efforts || [];
  }
  ngOnInit() {
    this.narrow = window.innerWidth < 900;
    this.history = !this.narrow && this.app.pref('ws-history') !== '0';
    this.panel = window.innerWidth >= 1250 && this.app.pref('ws-panel') !== '0';
    this.terminal = this.app.pref('ws-terminal') !== '0';
    this.all = this.app.pref('ws-all') === '1';
    for (const side of ['left', 'right', 'bottom'] as const) {
      const n = Number(this.app.pref('ws-' + side));
      if (n > 0) this.resize(side, n, false);
    }
  }
  ngDoCheck() {
    const a = this.app;
    if (!a.loaded) return;
    if (!this.requested || a.sessionRunId !== this.requested) {
      const selected = a.sessionRunId.startsWith('new')
        ? undefined
        : (a.source(a.sessionRunId) ?? this.sessions[0]);
      const draftId = a.sessionRunId.startsWith('new-') ? a.sessionRunId.slice(4) : a.pref('ws-agent');
      this.set(selected, a.agent(draftId || '') ?? a.selected);
    }
    if (this.run) {
      const current = a.source(this.run.id);
      if (!current) {
        this.set();
        return;
      }
      this.run = current;
      this.agent = a.agent(current.agentId);
      if (this.priorEvents !== current.events) {
        this.priorEvents = current.events || '';
        try {
          const list = JSON.parse(this.priorEvents || '[]');
          this.events = Array.isArray(list) ? list : [];
        } catch {
          this.events = [];
        }
      }
    } else this.agent = a.agent(this.draftAgent);
  }
  retain(key: string, value: boolean | string) {
    this.app.savePref('ws-' + key, value);
  }
  set(run?: Run, agent = this.app.selected) {
    this.app.sessionRunId = this.requested = run?.id || (agent ? 'new-' + agent.id : 'new');
    if (!run && agent) this.retain('agent', agent.id);

    this.app.copied = false;
    this.run = run;
    this.draftAgent = agent?.id || '';
    this.agent = run ? this.app.agent(run.agentId) : agent;
    this.search = this.message = this.priorEvents = '';
    this.patch = undefined;
    this.events = [];
    this.waiting = false;
    this.followup = { prompt: '', permission: null, isolate: false };
    this.mode = 'Conversation';
    if (window.innerWidth < 900) this.history = false;
  }
  toggle(panel: 'history' | 'panel' | 'terminal') {
    this[panel] = !this[panel];
    this.retain(panel, this[panel]);
    if (window.innerWidth < 900 && this[panel]) {
      if (panel === 'history') this.panel = false;
      if (panel === 'panel') this.history = false;
    }
  }
  resize(side: 'left' | 'right' | 'bottom', value: number, save = true) {
    this[side] = Math.min(
      side === 'bottom'
        ? Math.max(window.innerHeight * 0.45, 120)
        : Math.min(490, window.innerWidth * 0.3),
      Math.max(side === 'bottom' ? 92 : 190, value),
    );
    if (save) this.retain(side, String(this[side]));
  }
  drag(event: PointerEvent, side: 'left' | 'right' | 'bottom') {
    event.preventDefault();
    const target = event.currentTarget as HTMLElement;
    target.setPointerCapture(event.pointerId);
    const initial = this[side];
    target.onpointermove = (move) => {
      this.resize(
        side,
        initial +
          (side === 'bottom'
            ? event.clientY - move.clientY
            : (move.clientX - event.clientX) * (side === 'left' ? 1 : -1)),
        false,
      );
      this.cd.markForCheck();
    };
    target.onlostpointercapture = () => {
      target.onpointermove = target.onlostpointercapture = null;
      this.retain(side, String(this[side]));
    };
  }
  async diff() {
    if (!this.run?.worktree || this.waiting) return;
    const id = this.run.id;
    this.mode = 'Diff';
    this.waiting = true;
    try {
      const result = await this.app.request('runs/' + id + '/review');
      if (this.run?.id === id) this.patch = result;
    } catch (e) {
      if (this.run?.id === id) this.message = String(e);
    } finally {
      if (this.run?.id === id) this.waiting = false;
      this.cd.markForCheck();
    }
  }
  eventIcon(kind: string): Icon {
    return kind === 'file'
      ? 'FileCode2'
      : kind === 'command'
        ? 'Terminal'
        : kind === 'permission' || kind === 'error'
          ? 'ShieldAlert'
          : kind === 'result'
            ? 'CircleCheck'
            : 'Wrench';
  }
  export(run: Run) {
    const blob = new Blob([JSON.stringify({ ...run, events: this.events }, null, 2)], {
      type: 'application/json',
    });
    const link = document.createElement('a');
    link.href = URL.createObjectURL(blob);
    link.download = 'xenoboard-' + run.id + '.json';
    link.click();
    setTimeout(() => URL.revokeObjectURL(link.href), 3000);
  }
  submit() {
    if (
      this.app.busy ||
      !this.draft.prompt.trim() ||
      this.archived ||
      !this.agent ||
      !this.runtime?.available ||
      (this.run && active(this.run))
    )
      return;
    const run = this.run;
    const body: NewRun = {
      provider: this.runtime.id,
      prompt: this.draft.prompt,
      model: this.runtimeSettings.model,
      effort: this.runtimeSettings.effort,
      agentId: this.agent.id,
      project: this.working,
      writable: this.wantsWrite,
      isolate: this.draft.isolate && !this.native,
      dependsOn: '',
      sessionId: this.native ? run?.sessionId || '' : '',
    };
    if (run && !this.native) {
      const room = Math.min(4500, 8000 - body.prompt.length - 100);
      if (room < 200) {
        this.message = 'Shorten this follow-up to include context or start a new session.';
        return;
      }
      const ctx = [
        'Prior task:',
        run.prompt.slice(-Math.floor(room * 0.35)),
        'Prior reply:',
        run.output.slice(-Math.floor(room * 0.65)),
        'Follow-up:',
        body.prompt,
      ];
      body.prompt = ctx.join('\n');
    }
    this.app.approveRun(body);
  }
}
