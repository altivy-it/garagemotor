import { Injectable, computed, inject, signal } from '@angular/core';
import { Capacitor } from '@capacitor/core';
import { AndroidSecureStore } from './android-session';
import { ApiClient } from './api-client';
import { ApiError } from './api-contract';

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
 * Sessão em memória. Na web o cookie HttpOnly continua sendo a credencial; após recarregar a página,
 * `restore()` consulta `GET /sessions/current` (sem token) em vez de gravar qualquer estado no navegador.
 * No app Android o bearer opaco fica cifrado pelo Android Keystore (`AndroidSecureStore`) e é
 * revalidado na instância ao abrir o app; nunca vai para URL, log ou armazenamento do WebView.
 */
@Injectable({ providedIn: 'root' })
export class SessionService {
  private readonly api = inject(ApiClient);
  private readonly secure = inject(AndroidSecureStore);
  private readonly native = Capacitor.isNativePlatform();
  private readonly current = signal<ActiveSession | null>(null);
  private restoring: Promise<void> | null = null;

  readonly session = this.current.asReadonly();
  readonly isAuthenticated = computed(() => {
    const session = this.current();
    return session !== null && Date.parse(session.expiresUtc) > Date.now();
  });

  /** Idempotente; falhas (sem sessão, API indisponível) resultam em estado não autenticado. */
  restore(): Promise<void> {
    this.restoring ??= this.native ? this.restoreNative() : this.restoreWeb();
    return this.restoring;
  }

  async signIn(email: string, password: string): Promise<void> {
    const channel = this.native ? 'android' : 'web';
    const response = await this.api.post<SessionResponse>('/sessions', {
      email,
      password,
      channel,
    });
    this.api.resetCsrf();
    if (channel === 'android') {
      if (!response.token) {
        throw new ApiError('protocol', 200);
      }
      // Só considera a sessão aberta depois de guardá-la no Keystore: sem sucesso falso.
      await this.secure.set('session-token', response.token);
      await this.secure.set('session-expires', response.expiresUtc);
      await this.secure.set('session-user', response.userId);
    }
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

  /** Sessão expirada ou revogada no servidor (401), ou saída local. */
  clear(): void {
    this.current.set(null);
    this.api.resetCsrf();
    if (this.native) {
      void this.secure.remove('session-token').catch(() => undefined);
      void this.secure.remove('session-expires').catch(() => undefined);
      void this.secure.remove('session-user').catch(() => undefined);
    }
  }

  getBearerToken(): string | undefined {
    return this.current()?.bearerToken;
  }

  private restoreWeb(): Promise<void> {
    return this.api
      .get<SessionResponse>('/sessions/current')
      .then((response) => {
        if (this.current() === null) {
          this.current.set({ userId: response.userId, expiresUtc: response.expiresUtc });
        }
      })
      .catch(() => undefined);
  }

  /**
   * Revalida o bearer guardado. 401 apaga a sessão local. Sem rede, a sessão guardada (não expirada)
   * é mantida para a pessoa ver o estado; cada operação continua dependendo da instância e falha de
   * forma recuperável, sem sucesso falso.
   */
  private async restoreNative(): Promise<void> {
    const token = await this.secure.get('session-token').catch(() => null);
    const expiresUtc = await this.secure.get('session-expires').catch(() => null);
    const userId = await this.secure.get('session-user').catch(() => null);
    if (
      token === null ||
      expiresUtc === null ||
      userId === null ||
      !(Date.parse(expiresUtc) > Date.now())
    ) {
      if (token !== null || expiresUtc !== null) this.clear();
      return;
    }
    try {
      const response = await this.api.get<SessionResponse>('/sessions/current', {
        bearerToken: token,
      });
      if (this.current() === null) {
        this.current.set({
          userId: response.userId,
          expiresUtc: response.expiresUtc,
          bearerToken: token,
        });
      }
    } catch (error: unknown) {
      if (error instanceof ApiError && error.kind === 'session') {
        this.clear();
      } else if (error instanceof ApiError && error.recoverable && this.current() === null) {
        this.current.set({ userId, expiresUtc, bearerToken: token });
      }
    }
  }
}
