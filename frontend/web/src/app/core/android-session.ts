import { Injectable } from '@angular/core';
import { Capacitor, registerPlugin } from '@capacitor/core';

/**
 * Ponte para o plugin nativo `SecureSession` (frontend/web/android, T065): valores cifrados com uma
 * chave AES-256-GCM do Android Keystore, só texto cifrado nas preferências privadas e fora de backup.
 * Não existe na web: lá a sessão é o cookie HttpOnly e nada é persistido no navegador.
 */
interface SecureSessionPlugin {
  set(options: { name: string; value: string }): Promise<void>;
  get(options: { name: string }): Promise<{ value: string | null }>;
  remove(options: { name: string }): Promise<void>;
  /** Apaga todos os valores e a própria chave do Keystore. */
  clear(): Promise<void>;
}

const SecureSession = registerPlugin<SecureSessionPlugin>('SecureSession');

export type SecureName = 'instance-origin' | 'session-token' | 'session-expires' | 'session-user';

@Injectable({ providedIn: 'root' })
export class AndroidSecureStore {
  readonly available = Capacitor.isNativePlatform();

  async get(name: SecureName): Promise<string | null> {
    if (!this.available) return null;
    return (await SecureSession.get({ name })).value;
  }

  async set(name: SecureName, value: string): Promise<void> {
    if (!this.available) return;
    await SecureSession.set({ name, value });
  }

  async remove(name: SecureName): Promise<void> {
    if (!this.available) return;
    await SecureSession.remove({ name });
  }

  /** Troca de instância: nada da instância anterior sobrevive no aparelho. */
  async clear(): Promise<void> {
    if (!this.available) return;
    await SecureSession.clear();
  }
}
