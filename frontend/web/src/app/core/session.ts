import { Injectable, computed, inject, signal } from '@angular/core';
import { Capacitor } from '@capacitor/core';
import { ApiClient } from './api-client';

interface SessionResponse {
  userId: string;
  expiresUtc: string;
  token?: string;
}

export interface ActiveSession {
  userId: string;
  expiresUtc: string;
  bearerToken?: string;
}

/**
 * Sessão somente em memória. Na web o cookie HttpOnly continua sendo a credencial; após recarregar a página,
 * `restore()` consulta `GET /sessions/current` (sem token) em vez de gravar qualquer estado no navegador.
 */
@Injectable({ providedIn: 'root' })
export class SessionService {
  private readonly api = inject(ApiClient);
  private readonly current = signal<ActiveSession | null>(null);
  private restoring: Promise<void> | null = null;

  readonly session = this.current.asReadonly();
  readonly isAuthenticated = computed(() => {
    const session = this.current();
    return session !== null && Date.parse(session.expiresUtc) > Date.now();
  });

  /** Idempotente; falhas (sem sessão, API indisponível) resultam em estado não autenticado. */
  restore(): Promise<void> {
    if (Capacitor.isNativePlatform()) {
      return Promise.resolve();
    }
    this.restoring ??= this.api
      .get<SessionResponse>('/sessions/current')
      .then((response) => {
        if (this.current() === null) {
          this.current.set({ userId: response.userId, expiresUtc: response.expiresUtc });
        }
      })
      .catch(() => undefined);
    return this.restoring;
  }

  async signIn(email: string, password: string): Promise<void> {
    const channel = Capacitor.isNativePlatform() ? 'android' : 'web';
    const response = await this.api.post<SessionResponse>('/sessions', {
      email,
      password,
      channel,
    });
    this.api.resetCsrf();
    this.current.set({
      userId: response.userId,
      expiresUtc: response.expiresUtc,
      bearerToken: channel === 'android' ? response.token : undefined,
    });
  }

  async signOut(): Promise<void> {
    const session = this.current();
    await this.api.delete<void>('/sessions', { bearerToken: session?.bearerToken });
    this.clear();
  }

  /** Sessão expirada ou revogada no servidor (401). */
  clear(): void {
    this.current.set(null);
    this.api.resetCsrf();
  }

  getBearerToken(): string | undefined {
    return this.current()?.bearerToken;
  }
}
