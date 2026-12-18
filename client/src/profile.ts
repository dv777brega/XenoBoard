import { Component, Input, Output, EventEmitter } from '@angular/core';
import { SymbolIcon, avatars, avatar } from './icons';
import { Agent, emptyAgent, Provider, supports, writeRestriction } from './models';

@Component({
  selector: 'x-profile',
  imports: [SymbolIcon],
  templateUrl: './profile.html',
})
export class Profile {
  @Input() draft: Agent = emptyAgent();
  @Input() providers: Provider[] = [];
  @Input() busy = false;
  @Output() saveProfile = new EventEmitter<Agent>();
  @Input() page = 0;
  colors = ['#a78bfa', '#22d3ee', '#34d399', '#fbbf24', '#fb7185', '#60a5fa', '#fb923c'];
  avatars = avatars;
  avatar = avatar;
  supports = supports;
  private readonly runtimes = new Map<string, Pick<Agent, 'model' | 'effort' | 'mcp' | 'tools' | 'budget'>>();
  get provider() {
    return this.providers.find((p) => p.id === this.draft.provider);
  }
  get models() {
    return this.provider?.models ?? [];
  }
  get efforts() {
    return this.models.find((m) => m.id === this.draft.model)?.efforts ?? [];
  }
  get modelListed() {
    return this.models.some((m) => m.id === this.draft.model);
  }
  get writeRestriction() {
    return writeRestriction(this.draft, this.provider, this.provider?.name || this.draft.provider);
  }
  get invalidDefault() {
    return this.draft.defaultPermission === 'workspace-write' && !!this.writeRestriction;
  }
  setProvider(id: string) {
    const { provider, model, effort, mcp, tools, budget } = this.draft;
    this.runtimes.set(provider, { model, effort, mcp, tools, budget });
    Object.assign(this.draft, {
      provider: id,
      model: '',
      effort: '',
      mcp: '',
      tools: 'default',
      budget: null,
      ...this.runtimes.get(id),
    });
  }
  submit() {
    if (!this.busy && !this.invalidDefault && this.draft.name.trim() && this.draft.role.trim() && this.draft.instructions.trim())
      this.saveProfile.emit(this.draft);
  }
}
