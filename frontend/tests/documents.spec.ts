import { expect, test, type Locator, type Page } from '../web/node_modules/@playwright/test';
import { readFileSync } from 'node:fs';
import { randomUUID } from 'node:crypto';
import { join } from 'node:path';
import {
  addMemberByApi,
  api,
  apiResource,
  attachFailure,
  attachScreenshot,
  createGarageByApi,
  createVehicleByApi,
  expectNoHorizontalOverflow,
  openGarage,
  signUpAndIn,
  type Person,
} from './support/people';

/**
 * T053 / US5: comprovantes na web real pelo gateway HTTPS, sem mocks de API. Escrito antes da UI (T057): os nomes
 * acessíveis abaixo são o contrato de interface da implementação.
 *
 * Contrato de interface:
 * - cada linha das tabelas "Despesas" e "Manutenções" tem o botão "Comprovantes de {descrição}", que abre a região
 *   "Comprovantes de {descrição}" com a lista "Comprovantes" (nome, tipo e tamanho) e, para owner/editor em registro
 *   ativo, o campo de arquivo "Adicionar comprovante" com as vagas restantes;
 * - envio em andamento aparece como "Enviando…" e nunca como concluído (sem "Baixar"); falha recuperável mostra
 *   "Envio não concluído" com "Tentar novamente {nome}", que repete com a mesma chave sem duplicar; sucesso avisa
 *   "Comprovante {nome} enviado.";
 * - cada comprovante tem "Baixar {nome}" (todos os papéis) e "Remover {nome}" (owner/editor), com o diálogo
 *   "Remover comprovante?"; aviso "Comprovante {nome} removido.";
 * - arquivo acima de 10 MiB ou fora de PDF/JPG/PNG é recusado antes do envio; conteúdo incompatível é recusado pelo
 *   servidor; no quinto comprovante o campo some e aparece "Limite de cinco comprovantes atingido".
 */
test.use({ screenshot: 'off', trace: 'off', video: 'off' });
test.skip(
  process.env.GARAGEMOTOR_SHARED_TESTS !== '1',
  'Jornada real exige o runner da stack compartilhada.',
);

const fixtures = {
  pdf: { name: 'recibo-ficticio.pdf', mimeType: 'application/pdf' },
  jpg: { name: 'foto-ficticia.jpg', mimeType: 'image/jpeg' },
  png: { name: 'nota-ficticia.png', mimeType: 'image/png' },
} as const;

/** Fixtures versionadas e fictícias (ver fixtures/attachments/README.md); lidas sob demanda pelo runner. */
function fixture(kind: keyof typeof fixtures, name: string = fixtures[kind].name) {
  const buffer = readFileSync(join(process.cwd(), 'fixtures', 'attachments', fixtures[kind].name));
  return { name, mimeType: fixtures[kind].mimeType, buffer };
}

function panel(page: Page, label: string): Locator {
  return page.getByRole('region', { name: `Comprovantes de ${label}` });
}

function items(scope: Locator): Locator {
  return scope.getByRole('list', { name: 'Comprovantes' }).getByRole('listitem');
}

async function openSection(page: Page, name: 'Despesas' | 'Manutenção'): Promise<void> {
  await page.getByRole('link', { name, exact: true }).click();
  await expect(page.getByRole('heading', { level: 2, name })).toBeVisible();
}

async function upload(
  page: Page,
  scope: Locator,
  file: { name: string; mimeType: string; buffer: Buffer },
): Promise<void> {
  await scope.getByLabel('Adicionar comprovante').setInputFiles(file);
  await expect(
    page.getByRole('status').filter({ hasText: `Comprovante ${file.name} enviado.` }),
  ).toBeVisible();
  await expect(scope.getByRole('button', { name: `Baixar ${file.name}` })).toBeVisible();
}

async function downloadBytes(
  page: Page,
  scope: Locator,
  name: string,
): Promise<{ bytes: Buffer; suggested: string }> {
  const [download] = await Promise.all([
    page.waitForEvent('download'),
    scope.getByRole('button', { name: `Baixar ${name}` }).click(),
  ]);
  const path = await download.path();
  return { bytes: readFileSync(path), suggested: download.suggestedFilename() };
}

async function createExpense(
  person: Person,
  garageId: string,
  vehicleId: string,
  description: string,
) {
  return apiResource(person, 'POST', `/garages/${garageId}/expenses`, {
    vehicleId,
    spentOn: '2026-03-15',
    category: 'other',
    description,
    amountMinor: 1_500,
  });
}

for (const viewport of [
  { label: 'desktop', width: 1280, height: 900 },
  { label: 'mobile', width: 390, height: 844 },
]) {
  test(`comprovantes ${viewport.label}: três tipos, download exato, limites, pendente e remoção`, async ({
    browser,
  }, testInfo) => {
    test.setTimeout(240_000);
    const owner = await signUpAndIn(
      browser,
      { width: viewport.width, height: viewport.height },
      'Rita Recibos',
      testInfo,
    );
    try {
      const { page } = owner;
      const garageId = await createGarageByApi(owner, 'Família Recibos');
      const car = await createVehicleByApi(owner, garageId, 'Carro');
      await createExpense(owner, garageId, car, 'Estacionamento');
      await page.reload();
      await openGarage(page, 'Família Recibos');
      await openSection(page, 'Despesas');

      await page.getByRole('button', { name: 'Comprovantes de Estacionamento' }).click();
      const scope = panel(page, 'Estacionamento');
      await expect(scope).toBeVisible();
      await expect(scope.getByText('Nenhum comprovante neste registro.')).toBeVisible();
      await expect(scope.getByText('5 de 5 vagas disponíveis.')).toBeVisible();

      // Envio retido no caminho: aparece como "Enviando…", sem botão de baixar nem aviso de sucesso.
      let release: () => void = () => undefined;
      const held = new Promise<void>((resolve) => (release = resolve));
      await page.route('**/api/v1/garages/*/attachments', async (route) => {
        if (route.request().method() === 'POST') await held;
        await route.continue();
      });
      const pdf = fixture('pdf');
      await scope.getByLabel('Adicionar comprovante').setInputFiles(pdf);
      const pending = items(scope).filter({ hasText: pdf.name });
      await expect(pending.getByText('Enviando…')).toBeVisible();
      await expect(scope.getByRole('button', { name: `Baixar ${pdf.name}` })).toHaveCount(0);
      await expect(page.getByRole('status').filter({ hasText: 'enviado.' })).toHaveCount(0);
      release();
      await expect(
        page.getByRole('status').filter({ hasText: `Comprovante ${pdf.name} enviado.` }),
      ).toBeVisible();
      await page.unroute('**/api/v1/garages/*/attachments');
      await expect(items(scope).filter({ hasText: pdf.name })).toContainText('PDF · 164 B');

      await upload(page, scope, fixture('jpg'));
      await upload(page, scope, fixture('png'));
      await expect(items(scope)).toHaveCount(3);
      await expect(items(scope).filter({ hasText: fixtures.png.name })).toContainText(
        'PNG · 109 B',
      );

      // Download pela interface: bytes idênticos e nome original.
      for (const kind of ['pdf', 'jpg', 'png'] as const) {
        const { bytes, suggested } = await downloadBytes(page, scope, fixtures[kind].name);
        expect(bytes.equals(fixture(kind).buffer)).toBe(true);
        expect(suggested).toBe(fixtures[kind].name);
      }

      // Cabeçalhos do download autorizado: attachment, nosniff, sem cache, tipo genérico.
      const listed = (await (
        await api(
          owner,
          'GET',
          `/garages/${garageId}/attachments?parentKind=expense&parentId=${await expenseId(owner, garageId)}`,
        )
      ).json()) as { items: { id: string; attributes: { originalName: string } }[] };
      const pdfId = listed.items.find((item) => item.attributes.originalName === pdf.name)!.id;
      const direct = await api(owner, 'GET', `/garages/${garageId}/attachments/${pdfId}`);
      expect(direct.status()).toBe(200);
      expect(direct.headers()['content-type']).toBe('application/octet-stream');
      expect(direct.headers()['content-disposition']).toMatch(/^attachment;/);
      expect(direct.headers()['content-disposition']).toContain(pdf.name);
      expect(direct.headers()['x-content-type-options']).toBe('nosniff');
      expect(direct.headers()['cache-control']).toContain('no-store');
      expect((await direct.body()).equals(pdf.buffer)).toBe(true);

      // Recusas antes do envio (tamanho e tipo) não geram pedido; conteúdo disfarçado é recusado pelo servidor.
      const posts: string[] = [];
      page.on('request', (request) => {
        if (request.method() === 'POST' && request.url().includes('/attachments'))
          posts.push(request.url());
      });
      await scope.getByLabel('Adicionar comprovante').setInputFiles({
        name: 'grande.pdf',
        mimeType: 'application/pdf',
        buffer: Buffer.alloc(10 * 1024 * 1024 + 1, 0x20),
      });
      await expect(scope.getByRole('alert')).toContainText('passa de 10 MiB');
      await scope.getByLabel('Adicionar comprovante').setInputFiles({
        name: 'pagina.html',
        mimeType: 'text/html',
        buffer: Buffer.from('<html></html>'),
      });
      await expect(scope.getByRole('alert')).toContainText('Envie um arquivo PDF, JPG ou PNG.');
      expect(posts).toHaveLength(0);
      await scope
        .getByLabel('Adicionar comprovante')
        .setInputFiles({ ...fixture('png'), name: 'disfarce.pdf', mimeType: 'application/pdf' });
      await expect(scope.getByRole('alert')).toContainText('não corresponde');
      expect(posts).toHaveLength(1);
      await expect(items(scope)).toHaveCount(3);

      await upload(page, scope, fixture('pdf', 'quarto.pdf'));
      await upload(page, scope, fixture('pdf', 'quinto.pdf'));
      await expect(items(scope)).toHaveCount(5);
      await expect(scope.getByText('Limite de cinco comprovantes atingido')).toBeVisible();
      await expect(scope.getByLabel('Adicionar comprovante')).toHaveCount(0);
      await expectNoHorizontalOverflow(page);
      await attachScreenshot(page, testInfo, `comprovantes-${viewport.label}`);

      // Remoção confirmada libera a vaga; o arquivo some da lista.
      await scope.getByRole('button', { name: 'Remover quarto.pdf' }).click();
      const dialog = page.getByRole('dialog', { name: 'Remover comprovante?' });
      await dialog.getByRole('button', { name: 'Remover' }).click();
      await expect(
        page.getByRole('status').filter({ hasText: 'Comprovante quarto.pdf removido.' }),
      ).toBeVisible();
      await expect(items(scope)).toHaveCount(4);
      await expect(scope.getByText('1 de 5 vagas disponíveis.')).toBeVisible();
    } catch (error) {
      await attachFailure([owner], testInfo, `comprovantes-${viewport.label}`);
      throw error;
    } finally {
      await owner.close();
    }
  });
}

test('falha recuperável repete com a mesma chave sem duplicar e manutenção também aceita comprovantes', async ({
  browser,
}, testInfo) => {
  test.setTimeout(180_000);
  const owner = await signUpAndIn(browser, { width: 1280, height: 900 }, 'Rui Repete', testInfo);
  try {
    const { page } = owner;
    const garageId = await createGarageByApi(owner, 'Família Repete');
    const car = await createVehicleByApi(owner, garageId, 'Carro');
    await apiResource(owner, 'POST', `/garages/${garageId}/maintenance`, {
      vehicleId: car,
      kind: 'corrective',
      description: 'Troca de lâmpada',
      completedOn: '2026-03-20',
      odometerKm: 12_000,
      planId: null,
    });
    await page.reload();
    await openGarage(page, 'Família Repete');
    await openSection(page, 'Manutenção');
    await page.getByRole('button', { name: 'Comprovantes de Troca de lâmpada' }).click();
    const scope = panel(page, 'Troca de lâmpada');

    // O servidor recebe e grava, mas a resposta se perde: a interface não mostra sucesso e oferece repetir.
    const keys: string[] = [];
    let dropped = false;
    await page.route('**/api/v1/garages/*/attachments', async (route) => {
      if (route.request().method() !== 'POST') return route.continue();
      keys.push(route.request().headers()['idempotency-key']);
      if (dropped) return route.continue();
      dropped = true;
      await route.fetch();
      await route.abort('failed');
    });
    const pdf = fixture('pdf');
    await scope.getByLabel('Adicionar comprovante').setInputFiles(pdf);
    const failed = items(scope).filter({ hasText: pdf.name });
    await expect(failed.getByText('Envio não concluído')).toBeVisible();
    await expect(scope.getByRole('button', { name: `Baixar ${pdf.name}` })).toHaveCount(0);
    await scope.getByRole('button', { name: `Tentar novamente ${pdf.name}` }).click();
    await expect(
      page.getByRole('status').filter({ hasText: `Comprovante ${pdf.name} enviado.` }),
    ).toBeVisible();
    expect(keys).toHaveLength(2);
    expect(keys[1]).toBe(keys[0]);
    await expect(items(scope)).toHaveCount(1);
    const maintenanceId = (
      (await (await api(owner, 'GET', `/garages/${garageId}/maintenance`)).json()) as {
        items: { id: string }[];
      }
    ).items[0].id;
    const listed = (await (
      await api(
        owner,
        'GET',
        `/garages/${garageId}/attachments?parentKind=maintenance&parentId=${maintenanceId}`,
      )
    ).json()) as { items: unknown[] };
    expect(listed.items).toHaveLength(1);
    const { bytes } = await downloadBytes(page, scope, pdf.name);
    expect(bytes.equals(pdf.buffer)).toBe(true);
  } catch (error) {
    await attachFailure([owner], testInfo, 'comprovantes-repeticao');
    throw error;
  } finally {
    await owner.close();
  }
});

test('leitor baixa sem enviar nem remover, outra conta não acessa e despesa anulada só consulta', async ({
  browser,
}, testInfo) => {
  test.setTimeout(180_000);
  const owner = await signUpAndIn(browser, { width: 1280, height: 900 }, 'Olga Dona', testInfo);
  const reader = await signUpAndIn(browser, { width: 1280, height: 900 }, 'Lia Leitora', testInfo);
  const stranger = await signUpAndIn(
    browser,
    { width: 1280, height: 900 },
    'Ivo Externo',
    testInfo,
  );
  try {
    const garageId = await createGarageByApi(owner, 'Família Leitura');
    await addMemberByApi(owner, garageId, reader, 'reader');
    const car = await createVehicleByApi(owner, garageId, 'Carro');
    const kept = await createExpense(owner, garageId, car, 'Pedágio');
    const voided = await createExpense(owner, garageId, car, 'Lavagem');
    const pdf = fixture('pdf');
    const form = {
      parentKind: 'expense',
      parentId: kept.id,
      file: { name: pdf.name, mimeType: pdf.mimeType, buffer: pdf.buffer },
    };
    const csrf = (await (await owner.page.request.get('api/v1/csrf')).json()) as {
      requestToken: string;
    };
    const created = await owner.page.request.post(`api/v1/garages/${garageId}/attachments`, {
      multipart: form,
      headers: {
        Origin: new URL(owner.page.url()).origin,
        'X-CSRF-Token': csrf.requestToken,
        'Idempotency-Key': randomUUID(),
      },
    });
    expect(created.status()).toBe(201);
    const attachmentId = ((await created.json()) as { id: string }).id;
    await apiResource(owner, 'DELETE', `/garages/${garageId}/expenses/${voided.id}`, undefined, {
      version: voided.version,
    });

    const { page } = reader;
    await page.reload();
    await openGarage(page, 'Família Leitura');
    await openSection(page, 'Despesas');
    await page.getByRole('button', { name: 'Comprovantes de Pedágio' }).click();
    const scope = panel(page, 'Pedágio');
    await expect(items(scope)).toHaveCount(1);
    await expect(scope.getByLabel('Adicionar comprovante')).toHaveCount(0);
    await expect(scope.getByRole('button', { name: `Remover ${pdf.name}` })).toHaveCount(0);
    const { bytes } = await downloadBytes(page, scope, pdf.name);
    expect(bytes.equals(pdf.buffer)).toBe(true);

    // Outra conta não vê nem baixa, mesmo com o id.
    expect(
      (await api(stranger, 'GET', `/garages/${garageId}/attachments/${attachmentId}`)).status(),
    ).toBe(404);
    expect(
      (
        await api(
          stranger,
          'GET',
          `/garages/${garageId}/attachments?parentKind=expense&parentId=${kept.id}`,
        )
      ).status(),
    ).toBe(404);

    // Despesa anulada: o dono consulta os comprovantes, mas não envia novos.
    await owner.page.reload();
    await openGarage(owner.page, 'Família Leitura');
    await openSection(owner.page, 'Despesas');
    await owner.page.getByRole('button', { name: 'Comprovantes de Lavagem' }).click();
    const voidedScope = panel(owner.page, 'Lavagem');
    await expect(voidedScope.getByText('Registro anulado')).toBeVisible();
    await expect(voidedScope.getByLabel('Adicionar comprovante')).toHaveCount(0);
  } catch (error) {
    await attachFailure([owner, reader, stranger], testInfo, 'comprovantes-papeis');
    throw error;
  } finally {
    await owner.close();
    await reader.close();
    await stranger.close();
  }
});

async function expenseId(person: Person, garageId: string): Promise<string> {
  const response = await api(person, 'GET', `/garages/${garageId}/expenses`);
  return ((await response.json()) as { items: { id: string }[] }).items[0].id;
}
