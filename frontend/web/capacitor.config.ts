import type { CapacitorConfig } from '@capacitor/cli';

// App Android do GarageMotor (T065): mesmos assets do build Angular de produção, servidos localmente
// pelo WebView. A API é a instância HTTPS escolhida pela pessoa (T066); não há servidor remoto de
// conteúdo, relay do fornecedor nem tráfego em claro.
const config: CapacitorConfig = {
  appId: 'it.altivy.garagemotor',
  appName: 'GarageMotor',
  webDir: 'dist/garagemotor-web/browser',
  // Sem logs da ponte nativa: chamadas de plugin podem carregar tokens de sessão.
  loggingBehavior: 'none',
  server: {
    androidScheme: 'https',
    cleartext: false,
  },
  android: {
    allowMixedContent: false,
    // Depuração do WebView só no build debug (padrão do Capacitor); nunca no release.
  },
};

export default config;
