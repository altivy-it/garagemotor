/** Smoke das imagens de produção (T077), chamado somente por `tools/scripts/test-images.ps1` pela borda TLS isolada. */
const config = {
  testDir: '.',
  testMatch: ['smoke.spec.ts'],
  fullyParallel: false,
  workers: 1,
  forbidOnly: true,
  retries: 0,
  reporter: 'line',
  outputDir: 'test-results-smoke',
  timeout: 60_000,
  expect: { timeout: 10_000 },
  use: {
    baseURL: process.env.GARAGEMOTOR_SMOKE_URL,
    browserName: 'firefox',
    ignoreHTTPSErrors: false,
    screenshot: 'off',
    trace: 'off',
    video: 'off',
  },
};

export default config;
