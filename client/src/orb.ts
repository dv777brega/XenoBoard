import { Component, ElementRef, inject, afterNextRender } from '@angular/core';

@Component({
  selector: 'x-orb',
  template: '<canvas width="440" height="440" aria-hidden="true"></canvas>',
})
export class Orb {
  host = inject(ElementRef<HTMLElement>);
  constructor() {
    afterNextRender(() => {
      const ctx = this.host.nativeElement.querySelector('canvas')!.getContext('2d')!;
      ctx.translate(220, 220);
      ctx.globalCompositeOperation = 'lighter';
      for (let i = 0; i < 96; i++) {
        const phase = (i / 96) * Math.PI * 2;
        ctx.beginPath();
        for (let j = 0; j <= 360; j++) {
          const a = (j / 180) * Math.PI;
          const r =
            131 +
            21 * Math.sin(phase + 2 * a) +
            10 * Math.cos(phase - 3 * a) +
            10 * Math.sin(phase * 2 + a);
          ctx.lineTo(r * Math.cos(a), r * Math.sin(a));
        }
        ctx.lineWidth = i % 8 === 0 ? 1.9 : 0.95;
        ctx.strokeStyle = i % 8 === 0 ? '#1db5a86e' : '#1ec3ce36';
        ctx.stroke();
      }
      for (let i = 0; i < 1400; i++) {
        const a = i * 2.39996,
          r = 95 + Math.pow(i / 1400, 1.6) * 110;
        ctx.fillStyle = 'rgba(110,255,237,' + (0.15 + 0.7 * Math.sin(i) ** 2) + ')';
        ctx.fillRect(Math.cos(a) * r, Math.sin(a) * r, (i % 3) + 1, (i % 3) + 1);
      }
    });
  }
}
