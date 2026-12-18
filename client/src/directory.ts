import { Component, Input, Output, EventEmitter, inject, ChangeDetectorRef } from '@angular/core';
import { SymbolIcon } from './icons';
import { Directory } from './models';

@Component({
  selector: 'x-directory',
  imports: [SymbolIcon],
  template: `
    <form (submit)="$event.preventDefault(); browse(path)">
      <label for="path">Directory path</label>
      <div class="row">
        <input
          id="path"
          placeholder="Absolute path"
          [value]="path"
          (input)="path = $any($event.target).value"
          [disabled]="loading"
          autocomplete="off"
        />
        <button class="secondary" [disabled]="loading">Browse</button>
      </div>
    </form>
    <div class="row trail">
      <button (click)="browse()" [disabled]="loading">
        <x-icon name="FolderOpen" />Default workspace
      </button>
      @if (directory?.parent; as parent) {
        <button (click)="browse(parent)" [disabled]="loading">
          <x-icon name="ArrowUp" />Parent
        </button>
      }
    </div>
    @if (error) {
      <p role="alert" class="warn">{{ error }}</p>
    }
    <div class="listing" [attr.aria-busy]="loading">
      @if (loading) {
        <small>Opening directory…</small>
      } @else if (directory; as dir) {
        @for (folder of dir.directories; track folder) {
          <button (click)="browse(folder)" [title]="folder">
            <x-icon name="Folder" />{{ folder.replaceAll('\\\\','/').split('/').pop() }}
          </button>
        } @empty {
          <small>No subdirectories</small>
        }
      }
    </div>
    <div class="row">
      <small
        ><x-icon name="GitBranch" />{{
          directory?.git ? 'Git repository' : directory ? 'No Git repository' : 'Select a directory'
        }}</small
      >
      <button class="primary" [disabled]="loading || !!error" (click)="choose()">
          {{ chooseLabel }}
      </button>
    </div>
  `,
})
export class ProjectDirectory {
  @Input() initial = '';
  @Input() chooseLabel = 'Use project';
  @Output() projectChosen = new EventEmitter<Directory>();
  cd = inject(ChangeDetectorRef);
  path = '';
  loading = false;
  error = '';
  directory?: Directory;
  ngOnInit() {
    this.browse(this.initial);
  }
  async choose() {
    if (this.path !== this.directory?.path) await this.browse(this.path);
    if (this.directory && !this.error) this.projectChosen.emit(this.directory);
  }
  async browse(path = '') {
    this.loading = true;
    this.error = '';
    try {
      const res = await fetch('/api/projects' + (path ? '?path=' + encodeURIComponent(path) : ''), {
        signal: AbortSignal.timeout(10000),
      });
      const result = await res.json();
      if (!res.ok) throw Error(result.error || 'Cannot open this directory.');
      this.directory = result;
      this.path = result.path;
    } catch (e) {
      this.error = e instanceof Error ? e.message : 'Directory unavailable.';
    } finally {
      this.loading = false;
      this.cd.markForCheck();
    }
  }
}
