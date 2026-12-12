// Jornadas do app Android no emulador (T060/T061), chamadas por tools/scripts/test-android.ps1
// -Journeys. O app roda no aparelho; o Playwright só controla o WebView pelo adb.
const config = {
  testDir: './android',
  testMatch: ['**/*.android.spec.ts'],
  fullyParallel: false,
  workers: 1,
  forbidOnly: true,
  retries: 0,
  reporter: 'line',
  outputDir: 'test-results-android',
  timeout: 180_000,
  expect: { timeout: 15_000 },
};

export default config;
