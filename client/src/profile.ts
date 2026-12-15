import { Component, Input, Output, EventEmitter } from '@angular/core';
import { SymbolIcon, avatars, avatar } from './icons';
import { Agent, emptyAgent, Provider, supports } from './models';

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
  page = 0;
  colors = ['#a78bfa', '#22d3ee', '#34d399', '#fbbf24', '#fb7185', '#60a5fa', '#fb923c'];
  avatars = avatars;
  avatar = avatar;
  supports = supports;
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
  setProvider(id: string) {
    Object.assign(this.draft, {
      provider: id,
      model: '',
      effort: '',
      mcp: '',
      tools: 'default',
      budget: null,
    });
  }
  submit() {
    if (!this.busy && this.draft.name.trim() && this.draft.role.trim() && this.draft.instructions.trim())
      this.saveProfile.emit(this.draft);
  }
}
