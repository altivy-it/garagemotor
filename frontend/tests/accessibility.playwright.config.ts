/**
 * Auditoria de acessibilidade (T078) pelo gateway compartilhado em Firefox e WebKit. A CA pública é confiada por policy
 * (Firefox) ou pelo repositório do container efêmero (WebKit), sem bypass de certificado. Chromium fica fora: no runner
 * fixado não há forma de instalar a CA no NSS sem bypass (sem certutil e sem efeito da policy CACertificates).
 */
const use = {
  baseURL: 'https://localhost:7443/garagemotor/',
  ignoreHTTPSErrors: false,
  screenshot: 'off',
  trace: 'off',
  video: 'off',
};

const config = {
  testDir: '.',
  testMatch: /tests\/accessibility\.spec\.ts$/,
  fullyParallel: false,
  workers: 1,
  forbidOnly: true,
  retries: 0,
  reporter: 'line',
  outputDir: 'test-results-accessibility',
  timeout: 240_000,
  expect: { timeout: 10_000 },
  projects: [
    { name: 'firefox', use: { ...use, browserName: 'firefox' } },
    { name: 'webkit', use: { ...use, browserName: 'webkit' } },
  ],
};

export default config;
