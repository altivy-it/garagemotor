import { Injectable, signal } from '@angular/core';

/** Aviso de sucesso que sobrevive a uma navegação (ex.: "Garagem criada" ao abrir a garagem nova). */
@Injectable({ providedIn: 'root' })
export class NoticeService {
  private readonly pending = signal('');

  set(message: string): void {
    this.pending.set(message);
  }

  take(): string {
    const message = this.pending();
    this.pending.set('');
    return message;
  }
}
