import { createServer, connect, isIP, type Server, type Socket } from 'node:net';

/**
 * Ponte TCP de 127.0.0.1:7443 (rede do pod, alcançada pelo emulador via `adb reverse` e via
 * 10.0.2.2) até o gateway compartilhado. Não termina TLS: o app valida o certificado de ponta a
 * ponta. `offline()` derruba as conexões abertas e recusa novas, simulando a perda de rede.
 */
export class GatewayBridge {
  private server: Server | null = null;
  private readonly sockets = new Set<Socket>();
  private online = true;

  async start(): Promise<void> {
    const gateway = process.env.GARAGEMOTOR_GATEWAY_IP ?? '';
    if (isIP(gateway) !== 4) throw new Error('GARAGEMOTOR_GATEWAY_IP ausente: rode pelo test-android.ps1.');
    this.server = createServer((client) => {
      if (!this.online) {
        client.destroy();
        return;
      }
      const upstream = connect(7443, gateway);
      for (const socket of [client, upstream]) {
        this.sockets.add(socket);
        socket.on('close', () => this.sockets.delete(socket));
        socket.on('error', () => undefined);
      }
      client.on('close', () => upstream.destroy());
      upstream.on('close', () => client.destroy());
      client.pipe(upstream).pipe(client);
    });
    await new Promise<void>((resolve, reject) => {
      this.server!.once('error', reject);
      this.server!.listen(7443, '127.0.0.1', () => resolve());
    });
  }

  offline(): void {
    this.online = false;
    for (const socket of this.sockets) socket.destroy();
  }

  restore(): void {
    this.online = true;
  }

  async stop(): Promise<void> {
    this.offline();
    await new Promise<void>((resolve) => (this.server ? this.server.close(() => resolve()) : resolve()));
  }
}
