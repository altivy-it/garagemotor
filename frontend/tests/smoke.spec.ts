import { expect, test, type APIResponse, type Page } from '../web/node_modules/@playwright/test';
import { randomBytes, randomUUID } from 'node:crypto';
import { existsSync, readFileSync, writeFileSync } from 'node:fs';

/**
 * T077: smoke das imagens de produção numa instalação própria isolada (borda TLS, API, web e PostgreSQL em rede
 * interna). `tools/scripts/test-images.ps1` executa os estágios em ordem sobre o mesmo banco:
 * - `baseline`: API da versão anterior com o schema dela;
 * - `expanded`: mesma API depois das migrations novas (expand), antes da troca de imagem;
 * - `upgraded`: API atual;
 * - `rollback`: API anterior de volta sobre o schema expandido;
 * - `reupgraded`: API atual outra vez.
 * Cada estágio confere que nada escrito antes se perdeu e escreve algo novo. A web é sempre a imagem atual, então a
 * compatibilidade cliente/API também é exercitada nos dois sentidos de major igual.
 */
const stage = process.env.GARAGEMOTOR_SMOKE_STAGE ?? '';
const statePath = process.env.GARAGEMOTOR_SMOKE_STATE ?? '';
const currentApi = stage === 'upgraded' || stage === 'reupgraded';

interface SmokeState {
  email: string;
  password: string;
  garageId: string;
  garageName: string;
  vehicleId: string;
  expenses: { id: string; description: string; amountMinor: number; spentOn: string }[];
  fuel: { id: string; amountMinor: number; occurredOn: string }[];
}

test.skip(!stage || !statePath, 'Executado somente por tools/scripts/test-images.ps1.');
test.describe.configure({ mode: 'serial' });

test('borda TLS expõe só web e API, com compatibilidade de versão', async ({ request }) => {
  const instance = await request.get('api/v1/instance');
  expect(instance.status()).toBe(200);
  const body = (await instance.json()) as Record<string, unknown>;
  expect(Object.keys(body).sort()).toEqual(['apiMajor', 'minimumClientMajor', 'name']);
  expect(body['apiMajor']).toBe(1);
  expect(body['minimumClientMajor'] as number).toBeLessThanOrEqual(1);
  expect(instance.headers()['strict-transport-security']).toContain('max-age=');
  expect(instance.headers()['x-content-type-options']).toBe('nosniff');

  const page = await request.get('./');
  expect(page.status()).toBe(200);
  expect(page.headers()['content-type']).toContain('text/html');
  expect(page.headers()['server'] ?? '').not.toMatch(/\d/);

  // Rotas fora do contrato não alcançam serviço interno algum.
  expect((await request.get('api/internal/health', { maxRedirects: 0 })).status()).toBe(404);
  expect((await request.get('api/v1', { maxRedirects: 0 })).status()).toBe(308);
  // Rota inexistente da API sem sessão: recusa sem revelar se existe (401 antes do roteamento ou 404), como problem.
  const unknown = await request.get('api/v1/does-not-exist');
  expect([401, 404]).toContain(unknown.status());
  expect(unknown.headers()['content-type']).toContain('application/problem+json');
});

test(`dados preservados e escrita compatível no estágio ${stage}`, async ({ browser }) => {
  const context = await browser.newContext({
    viewport: { width: 1280, height: 800 },
    baseURL: process.env.GARAGEMOTOR_SMOKE_URL,
  });
  const page = await context.newPage();
  try {
    let state: SmokeState;
    if (stage === 'baseline') {
      expect(existsSync(statePath)).toBe(false);
      const email = `gm-smoke-${randomUUID()}@example.invalid`;
      const password = randomBytes(24).toString('hex');
      await openApp(page);
      await page.getByRole('tab', { name: 'Criar conta' }).click();
      await page.getByLabel('Nome', { exact: true }).fill('Pessoa Smoke');
      await page.getByLabel('E-mail', { exact: true }).fill(email);
      await page.getByLabel('Senha', { exact: true }).fill(password);
      await page.getByRole('button', { name: 'Criar conta', exact: true }).click();
      await expect(page.getByRole('heading', { name: 'Entre na sua conta' })).toBeVisible();
      await page.getByLabel('Senha', { exact: true }).fill(password);
      await page.getByRole('button', { name: 'Entrar', exact: true }).click();
      await expect(page.getByRole('heading', { name: 'Suas garagens' })).toBeVisible();
      const garageName = 'Garagem Smoke';
      const garage = await create(page, '/garages', {
        name: garageName,
        timezone: 'America/Sao_Paulo',
      });
      const vehicle = await create(page, `/garages/${garage}/vehicles`, {
        label: 'Carro Smoke',
        kind: 'car',
        brand: 'Marca',
        model: 'Modelo',
        year: 2020,
        fuel: 'flex',
        plate: null,
        renavam: null,
        chassis: null,
        state: 'active',
      });
      state = {
        email,
        password,
        garageId: garage,
        garageName,
        vehicleId: vehicle,
        expenses: [],
        fuel: [],
      };
    } else {
      state = JSON.parse(readFileSync(statePath, 'utf8')) as SmokeState;
      await openApp(page);
      await page.getByLabel('E-mail', { exact: true }).fill(state.email);
      await page.getByLabel('Senha', { exact: true }).fill(state.password);
      await page.getByRole('button', { name: 'Entrar', exact: true }).click();
      await expect(page.getByRole('heading', { name: 'Suas garagens' })).toBeVisible();
    }

    // A web atual lista a garagem com qualquer uma das APIs de major igual.
    await page.reload();
    await expect(page.getByRole('heading', { name: 'Suas garagens' })).toBeVisible();
    await expect(
      page.getByRole('link', { name: new RegExp(state.garageName) }).first(),
    ).toBeVisible();

    // Nada escrito em estágios anteriores se perdeu, nem mudou de valor.
    const expenses = await list(page, `/garages/${state.garageId}/expenses`);
    for (const expected of state.expenses) {
      const found = expenses.find((item) => item.id === expected.id);
      expect(found, `despesa ${expected.description}`).toBeDefined();
      expect(found!.attributes['amountMinor']).toBe(expected.amountMinor);
      expect(found!.attributes['description']).toBe(expected.description);
      expect(found!.attributes['spentOn']).toBe(expected.spentOn);
    }
    expect(expenses).toHaveLength(state.expenses.length);

    if (currentApi) {
      const fuel = await list(page, `/garages/${state.garageId}/fuel-records`);
      for (const expected of state.fuel) {
        const found = fuel.find((item) => item.id === expected.id);
        expect(found, 'abastecimento preservado').toBeDefined();
        expect(found!.attributes['amountMinor']).toBe(expected.amountMinor);
        expect(found!.attributes['occurredOn']).toBe(expected.occurredOn);
      }
      expect(fuel).toHaveLength(state.fuel.length);
      const occurredOn = `2026-0${state.fuel.length + 1}-15`;
      const amountMinor = 20_000 + state.fuel.length;
      const fuelRecord = await createResource(page, `/garages/${state.garageId}/fuel-records`, {
        vehicleId: state.vehicleId,
        occurredOn,
        odometerKm: 10_000 + state.fuel.length * 500,
        volumeMl: 35_000,
        amountMinor,
        fuel: 'gasoline',
        fullTank: true,
        station: null,
        historicalReason: null,
      });
      state.fuel.push({ id: fuelRecord.id, amountMinor, occurredOn });
      // O abastecimento gera a despesa derivada; ela também precisa sobreviver ao rollback (a API anterior a lista).
      state.expenses.push({
        id: fuelRecord.attributes['expenseId'] as string,
        description: 'Abastecimento',
        amountMinor,
        spentOn: occurredOn,
      });
    } else {
      // A API anterior não conhece a rota nova; os registros dela seguem no banco expandido.
      expect((await call(page, 'GET', `/garages/${state.garageId}/fuel-records`)).status()).toBe(
        404,
      );
    }

    const description = `Despesa ${stage}`;
    const amountMinor = 1_000 + state.expenses.length;
    const spentOn = `2026-0${state.expenses.length + 1}-10`;
    const id = await create(page, `/garages/${state.garageId}/expenses`, {
      vehicleId: state.vehicleId,
      spentOn,
      category: 'other',
      description,
      amountMinor,
    });
    state.expenses.push({ id, description, amountMinor, spentOn });
    writeFileSync(statePath, JSON.stringify(state), { mode: 0o600 });
  } finally {
    await context.close();
  }
});

async function openApp(page: Page): Promise<void> {
  await page.goto('./');
  await expect(page.getByRole('link', { name: 'GarageMotor, início' })).toBeVisible();
}

async function call(
  page: Page,
  method: 'GET' | 'POST',
  path: string,
  body?: unknown,
): Promise<APIResponse> {
  const headers: Record<string, string> = {};
  if (method !== 'GET') {
    const csrf = await page.request.get('api/v1/csrf');
    expect(csrf.status()).toBe(200);
    headers['Origin'] = new URL(page.url()).origin;
    headers['X-CSRF-Token'] = ((await csrf.json()) as { requestToken: string }).requestToken;
    headers['Idempotency-Key'] = randomUUID();
  }
  return page.request.fetch(`api/v1${path}`, { method, headers, data: body });
}

async function createResource(
  page: Page,
  path: string,
  body: unknown,
): Promise<{ id: string; attributes: Record<string, unknown> }> {
  const response = await call(page, 'POST', path, body);
  expect([200, 201], `POST ${path}`).toContain(response.status());
  return (await response.json()) as { id: string; attributes: Record<string, unknown> };
}

async function create(page: Page, path: string, body: unknown): Promise<string> {
  return (await createResource(page, path, body)).id;
}

async function list(
  page: Page,
  path: string,
): Promise<{ id: string; attributes: Record<string, unknown> }[]> {
  const response = await call(page, 'GET', path);
  expect(response.status(), `GET ${path}`).toBe(200);
  return (
    (await response.json()) as { items: { id: string; attributes: Record<string, unknown> }[] }
  ).items;
}
