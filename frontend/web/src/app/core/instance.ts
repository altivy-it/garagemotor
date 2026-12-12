import { Injectable, inject, signal } from '@angular/core';
import { Capacitor } from '@capacitor/core';
import { AndroidSecureStore } from './android-session';

/** Endereço digitado que não é uma origem HTTPS de instância. */
export class InstanceAddressError extends Error {
  constructor() {
    super('invalid-instance-address');
  }
}

/**
 * Normaliza o endereço digitado para a URL-base da instância (sempre terminada em `/`). Só HTTPS, sem
 * usuário/senha, consulta ou fragmento; aceita caminho-base (instância publicada sob um prefixo, como
 * `/garagemotor/`). O app chama sempre `{base}api/v1`, e o servidor nunca busca URL arbitrária. Sem
 * esquema, assume `https://`; `http://` é recusado, sem alternativa em claro.
 */
export function normalizeInstanceBase(input: string): string {
  const trimmed = input.trim();
  if (trimmed === '' || /\s/.test(trimmed) || /[?#]/.test(trimmed))
    throw new InstanceAddressError();
  const withScheme = /^[a-z][a-z0-9+.-]*:/i.test(trimmed) ? trimmed : `https://${trimmed}`;
  let url: URL;
  try {
    url = new URL(withScheme);
  } catch {
    throw new InstanceAddressError();
  }
  const segments = url.pathname.split('/').filter((segment) => segment !== '');
  if (
    url.protocol !== 'https:' ||
    url.hostname === '' ||
    url.username !== '' ||
    url.password !== '' ||
    segments.some((segment) => segment === '.' || segment === '..' || segment.includes('%2'))
  ) {
    throw new InstanceAddressError();
  }
  // Quem cola o endereço da API (`.../api/v1`) chega à mesma instância.
  if (segments.length >= 2 && segments.at(-2) === 'api' && segments.at(-1) === 'v1') {
    segments.splice(-2, 2);
  }
  return `${url.origin}/${segments.map((segment) => `${segment}/`).join('')}`;
}

/**
 * Instância escolhida no app Android. Na web a instância é a própria origem da página e este serviço
 * fica inativo. A URL-base é guardada cifrada pelo Keystore junto da sessão, e trocar de instância
 * apaga tudo (`AndroidSecureStore.clear`).
 */
@Injectable({ providedIn: 'root' })
export class InstanceTarget {
  private readonly store = inject(AndroidSecureStore);
  private readonly current = signal<string | null>(null);

  readonly native = Capacitor.isNativePlatform();
  readonly origin = this.current.asReadonly();

  async load(): Promise<void> {
    if (!this.native) return;
    const stored = await this.store.get('instance-origin').catch(() => null);
    try {
      this.current.set(stored === null ? null : normalizeInstanceBase(stored));
    } catch {
      this.current.set(null);
    }
  }

  /** Chamado só depois de a instância responder como GarageMotor compatível. */
  async select(base: string): Promise<void> {
    const normalized = normalizeInstanceBase(base);
    await this.store.set('instance-origin', normalized);
    this.current.set(normalized);
  }

  /** Apaga do aparelho instância, sessão e a chave do Keystore (a origem em memória segue até `reset`). */
  async wipeDevice(): Promise<void> {
    await this.store.clear();
  }

  /** Esquece a instância em memória, depois de `wipeDevice`. */
  reset(): void {
    this.current.set(null);
  }

  /** Nome para exibir (host, porta e caminho-base), sem o esquema nem a barra final. */
  host(): string {
    const base = this.current();
    if (base === null) return '';
    const url = new URL(base);
    return `${url.host}${url.pathname}`.replace(/\/$/, '');
  }
}
