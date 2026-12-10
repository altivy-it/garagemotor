// Runner do smoke das imagens (T077). Recebe a CA efêmera da borda isolada em /trust/rootCA.pem e a confia somente
// neste processo (Firefox por policy, Node por NODE_EXTRA_CA_CERTS), com bypass de certificado desabilitado. Espera a
// web e a API responderem pela borda antes de abrir o navegador.
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const https = require('node:https');
const { spawn } = require('node:child_process');

const caPath = '/trust/rootCA.pem';
const base = new URL(process.env.GARAGEMOTOR_SMOKE_URL || 'invalid:');
if (base.protocol !== 'https:') throw new Error('Smoke URL must be HTTPS.');
if (!fs.existsSync(caPath)) throw new Error('Smoke CA must be mounted in the runner.');
if (
  !['baseline', 'expanded', 'upgraded', 'rollback', 'reupgraded'].includes(
    process.env.GARAGEMOTOR_SMOKE_STAGE || '',
  )
) {
  throw new Error('Smoke stage is required.');
}
const runtime = fs.mkdtempSync(path.join(os.tmpdir(), 'garagemotor-smoke-'));
const policies = path.join(runtime, 'policies.json');
fs.writeFileSync(
  policies,
  JSON.stringify({
    policies: {
      Certificates: { Install: [caPath] },
      DisableSecurityBypass: { InvalidCertificate: true },
      DisableAppUpdate: true,
      DisableTelemetry: true,
    },
  }),
  { flag: 'wx', mode: 0o600 },
);
const environment = {
  ...process.env,
  PLAYWRIGHT_FIREFOX_POLICIES_JSON: policies,
  NODE_EXTRA_CA_CERTS: caPath,
};
delete environment.DEBUG;
delete environment.PWDEBUG;
delete environment.NODE_DEBUG;
const cli = path.resolve(__dirname, '../../web/node_modules/@playwright/test/cli.js');

function probe(pathname) {
  return new Promise((resolve) => {
    const request = https.get(
      new URL(pathname, base),
      { ca: fs.readFileSync(caPath), timeout: 5000 },
      (response) => {
        response.resume();
        resolve(response.statusCode === 200);
      },
    );
    request.on('timeout', () => request.destroy());
    request.on('error', () => resolve(false));
  });
}

(async () => {
  const deadline = Date.now() + 120_000;
  let ready = false;
  while (!ready && Date.now() < deadline) {
    ready = (await probe('/')) && (await probe('/api/v1/instance'));
    if (!ready) await new Promise((resolve) => setTimeout(resolve, 1000));
  }
  if (!ready) {
    fs.rmSync(runtime, { recursive: true, force: true });
    console.error(
      'GarageMotor did not become ready through the isolated TLS edge within 120 seconds.',
    );
    process.exit(1);
  }
  const child = spawn(
    process.execPath,
    [
      cli,
      'test',
      '--config',
      path.resolve(__dirname, '../smoke.playwright.config.ts'),
      '--output',
      path.join(runtime, 'test-results'),
    ],
    {
      cwd: path.resolve(__dirname, '..'),
      env: environment,
      stdio: 'inherit',
    },
  );
  child.on('exit', (status) => {
    fs.rmSync(runtime, { recursive: true, force: true });
    process.exit(status ?? 1);
  });
})();
