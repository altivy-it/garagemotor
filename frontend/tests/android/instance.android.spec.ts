import { _android as android, expect, test } from '../../web/node_modules/@playwright/test';
import type { AndroidDevice, Page } from '../../web/node_modules/@playwright/test';
import { randomUUID } from 'node:crypto';
import { GatewayBridge } from './gateway-bridge';

/**
 * T060 (US6, FR-022): seleção de instância e rede no app Android real, no emulador da matriz
 * API 35/36, contra a stack compartilhada pela borda nginx com TLS validado (sem bypass). O APK
 * debug de teste confia só nas CAs do sistema e na CA pública do gateway local.
 *
 * - 127.0.0.1:7443 chega ao gateway por `adb reverse` e pela ponte; o certificado cobre 127.0.0.1;
 * - 10.0.2.2:7443 chega ao mesmo gateway, mas o certificado não cobre esse endereço: TLS inválido.
 */
const pkg = 'it.altivy.garagemotor';
const validInstance = 'https://127.0.0.1:7443/garagemotor';
const mismatchedInstance = 'https://10.0.2.2:7443/garagemotor';
const password = 'GarageMotor-Android-Test-2026!';

test.describe.configure({ mode: 'serial' });
test.skip(process.env.GARAGEMOTOR_ANDROID_JOURNEYS !== '1', 'Exige o emulador e a stack do test-android.ps1.');

let device: AndroidDevice;
const bridge = new GatewayBridge();
const email = `android-${randomUUID()}@example.test`;

test.beforeAll(async () => {
  await bridge.start();
  const devices = await android.devices({ omitDriverInstall: true });
  expect(devices).toHaveLength(1);
  device = devices[0];
  await device.shell(`pm clear ${pkg}`);
});

test.afterAll(async () => {
  await device?.close();
  await bridge.stop();
});

/** Abre o app do zero (processo novo) e devolve a página do WebView. */
async function launch(): Promise<Page> {
  await device.shell(`am force-stop ${pkg}`);
  await device.shell(`am start -W -n ${pkg}/.MainActivity`);
  const webview = await device.webView({ pkg }, { timeout: 60_000 });
  const page = await webview.page();
  await page.waitForLoadState('domcontentloaded');
  return page;
}

async function connectTo(page: Page, address: string): Promise<void> {
  await page.getByLabel('Endereço (HTTPS)').fill(address);
  await page.getByRole('button', { name: 'Conectar' }).click();
}

test('recusa endereço sem HTTPS, sem alternativa em claro', async () => {
  const page = await launch();
  await expect(page.getByRole('heading', { name: 'Endereço da instância' })).toBeVisible();
  await connectTo(page, 'http://127.0.0.1:7443/garagemotor');
  await expect(page.getByRole('alert')).toContainText('Informe o endereço HTTPS da instância');
});

test('recusa certificado que não corresponde ao endereço e não grava a instância', async () => {
  let page = await launch();
  await connectTo(page, mismatchedInstance);
  await expect(page.getByRole('alert')).toContainText('Não foi possível conectar com segurança', {
    timeout: 30_000,
  });
  page = await launch();
  await expect(page.getByRole('heading', { name: 'Endereço da instância' })).toBeVisible();
});

test('conecta com TLS válido, cria a conta, entra e mantém a sessão ao reabrir', async () => {
  let page = await launch();
  await connectTo(page, validInstance);
  await expect(page.getByText('127.0.0.1:7443/garagemotor')).toBeVisible({ timeout: 30_000 });

  await page.getByRole('tab', { name: 'Criar conta' }).click();
  await page.getByLabel('Nome').fill('Ana Android');
  await page.getByLabel('E-mail').fill(email);
  await page.getByRole('textbox', { name: 'Senha' }).fill(password);
  await page.getByRole('button', { name: 'Criar conta' }).click();
  await expect(page.getByRole('heading', { name: 'Entre na sua conta' })).toBeVisible();
  await page.getByLabel('E-mail').fill(email);
  await page.getByRole('textbox', { name: 'Senha' }).fill(password);
  await page.getByRole('button', { name: 'Entrar' }).click();
  await expect(page.getByRole('heading', { name: 'Suas garagens' })).toBeVisible();

  // Processo novo: instância e sessão voltam do Keystore e o bearer é revalidado na instância.
  page = await launch();
  await expect(page.getByRole('heading', { name: 'Suas garagens' })).toBeVisible({ timeout: 30_000 });
});

test('gravação sem conexão não mostra sucesso e a repetição cria uma única garagem', async () => {
  const page = await launch();
  await expect(page.getByRole('heading', { name: 'Suas garagens' })).toBeVisible({ timeout: 30_000 });
  const name = `Garagem offline ${randomUUID().slice(0, 8)}`;
  await page.getByRole('button', { name: 'Criar garagem' }).click();
  await page.getByLabel('Nome da garagem').fill(name);

  bridge.offline();
  await page.getByRole('button', { name: 'Salvar garagem' }).click();
  await expect(page.getByRole('alert')).toContainText('Serviço indisponível', { timeout: 30_000 });
  await expect(page.getByText('Garagem criada')).toHaveCount(0);

  // Reconectado, o mesmo formulário repete com a mesma chave de idempotência.
  bridge.restore();
  await page.getByRole('button', { name: 'Salvar garagem' }).click();
  await expect(page.getByRole('heading', { name })).toBeVisible({ timeout: 30_000 });
  await page.goto('https://localhost/garagens');
  await expect(page.getByRole('link', { name })).toHaveCount(1);
});

test('trocar de instância encerra a sessão e apaga a sessão deste aparelho', async () => {
  let page = await launch();
  await page.goto('https://localhost/conta');
  await page.getByRole('link', { name: 'Trocar' }).click();
  await expect(page.getByRole('heading', { name: '127.0.0.1:7443/garagemotor' })).toBeVisible();
  await page.getByRole('button', { name: 'Trocar de instância' }).click();
  await page.getByRole('button', { name: 'Trocar e apagar deste aparelho' }).click();
  // O app apaga o aparelho e recarrega em /instancia; só então o processo é reiniciado.
  await page.waitForURL('**/instancia', { timeout: 30_000 });

  page = await launch();
  await expect(page.getByRole('heading', { name: 'Endereço da instância' })).toBeVisible({ timeout: 30_000 });
  // Voltar para a mesma instância exige login novo: nada da sessão anterior ficou no aparelho.
  await connectTo(page, validInstance);
  await expect(page.getByRole('heading', { name: 'Entre na sua conta' })).toBeVisible({ timeout: 30_000 });
});
