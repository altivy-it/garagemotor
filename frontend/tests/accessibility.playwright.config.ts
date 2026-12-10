/**
 * Auditoria de acessibilidade (T078) pelo gateway compartilhado em Firefox, WebKit e Chromium. A CA pública é confiada por
 * policy (Firefox), pelo repositório do container efêmero (WebKit) ou pelo banco NSS criado com certutil no runner
 * derivado (Chromium), sem bypass de certificado.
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
    { name: 'chromium', use: { ...use, browserName: 'chromium' } },
  ],
};

export default config;
