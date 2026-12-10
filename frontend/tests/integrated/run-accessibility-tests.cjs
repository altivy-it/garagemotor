// Runner da auditoria de acessibilidade (T078): mesmo transporte TLS intacto do runner compartilhado, em Firefox, WebKit
// e Chromium. Roda no runner derivado com certutil (deploy/Dockerfile.playwright-nss).
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawn, execFileSync } = require('node:child_process');
const https = require('node:https');
const { isIP, createServer, connect } = require('node:net');

const caPath = '/trust/rootCA.pem';
if (isIP(process.env.GARAGEMOTOR_GATEWAY_IP || '') !== 4)
  throw new Error('Public gateway IPv4 must be provided to the isolated runner.');
if (!fs.existsSync(caPath)) throw new Error('Public Identity CA must be mounted in the runner.');
const runtime = fs.mkdtempSync(path.join(os.tmpdir(), 'garagemotor-firefox-'));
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
// WebKit: CA anexada ao repositório do sistema deste container efêmero (root), descartado ao fim. Não é bypass.
const pem = fs.readFileSync(caPath, 'utf8');
fs.appendFileSync('/etc/ssl/certs/ca-certificates.crt', `\n${pem.trim()}\n`);
// Chromium: CA confiada só para TLS (trust "C,,") num banco NSS novo do container efêmero, descartado ao fim. Não é bypass.
const nssDb = path.join(os.homedir(), '.pki', 'nssdb');
if (fs.existsSync(nssDb)) throw new Error('Chromium NSS database must start empty in the ephemeral runner.');
fs.mkdirSync(nssDb, { recursive: true, mode: 0o700 });
execFileSync('certutil', ['-N', '-d', `sql:${nssDb}`, '--empty-password'], { stdio: 'ignore' });
execFileSync('certutil', ['-A', '-d', `sql:${nssDb}`, '-n', 'garagemotor-shared-gateway-ca', '-t', 'C,,', '-i', caPath], {
  stdio: 'ignore',
});
const environment = {
  ...process.env,
  PLAYWRIGHT_FIREFOX_POLICIES_JSON: policies,
  NODE_EXTRA_CA_CERTS: caPath,
  GARAGEMOTOR_SHARED_TESTS: '1',
};
delete environment.DEBUG;
delete environment.PWDEBUG;
delete environment.NODE_DEBUG;
const cli = path.resolve(__dirname, '../../web/node_modules/@playwright/test/cli.js');
const bridge = createServer((client) => {
  const upstream = connect(7443, process.env.GARAGEMOTOR_GATEWAY_IP);
  client.on('error', () => upstream.destroy());
  upstream.on('error', () => client.destroy());
  client.pipe(upstream).pipe(client);
});
// A stack acabou de subir quando o perfil chama o runner: espera a página e a API responderem pelo gateway (TLS
// validado pela CA montada) antes de abrir o navegador, para o primeiro teste não correr contra o aquecimento.
function probe(pathname) {
  return new Promise((resolve) => {
    const request = https.get(
      {
        host: '127.0.0.1',
        port: 7443,
        path: pathname,
        ca: fs.readFileSync(caPath),
        servername: 'localhost',
        timeout: 5000,
      },
      (response) => {
        response.resume();
        resolve(response.statusCode === 200);
      },
    );
    request.on('timeout', () => request.destroy());
    request.on('error', () => resolve(false));
  });
}

async function waitForStack() {
  const deadline = Date.now() + 90_000;
  while (Date.now() < deadline) {
    if ((await probe('/garagemotor/')) && (await probe('/garagemotor/api/v1/instance'))) return;
    await new Promise((resolve) => setTimeout(resolve, 1000));
  }
  throw new Error('GarageMotor did not become ready through the shared gateway within 90 seconds.');
}

bridge.listen(7443, '0.0.0.0', async () => {
  try {
    await waitForStack();
  } catch (error) {
    bridge.close();
    fs.rmSync(runtime, { recursive: true, force: true });
    console.error(error.message);
    process.exit(1);
  }
  const child = spawn(
    process.execPath,
    [
      cli,
      'test',
      '--config',
      path.resolve(__dirname, '../accessibility.playwright.config.ts'),
      '--output',
      path.join(runtime, 'test-results'),
      ...process.argv.slice(2),
    ],
    {
      cwd: path.resolve(__dirname, '..'),
      env: environment,
      stdio: 'inherit',
    },
  );
  child.on('exit', (status) => {
    bridge.close();
    fs.rmSync(runtime, { recursive: true, force: true });
    process.exit(status ?? 1);
  });
});
