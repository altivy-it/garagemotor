import {
  expect,
  type APIResponse,
  type Browser,
  type Locator,
  type Page,
  type TestInfo,
} from '../../web/node_modules/@playwright/test';
import { randomBytes, randomUUID } from 'node:crypto';
import { mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';

/**
 * Pessoas reais pelo gateway HTTPS: conta criada e sessão aberta pela UI, em contexto de navegador próprio.
 * O preparo de dados usa a mesma sessão pela API pública (cookie, Origin e X-CSRF-Token), sem acesso ao banco.
 */
export const baseURL = 'https://localhost:7443/garagemotor/';
const origin = new URL(baseURL).origin;

export interface Person {
  page: Page;
  email: string;
  name: string;
  userId: string;
  close(): Promise<void>;
}

export interface ApiOptions {
  idempotencyKey?: string;
  version?: number;
}

export async function fillSecret(locator: Locator, value: string): Promise<void> {
  try {
    await locator.fill(value);
  } catch {
    throw new Error('Secret field action failed; details suppressed.');
  }
}

export async function signUpAndIn(
  browser: Browser,
  viewport: { width: number; height: number },
  name: string,
  testInfo: TestInfo,
  options: { timezoneId?: string } = {},
): Promise<Person> {
  const context = await browser.newContext({ viewport, baseURL, ...options });
  const page = await context.newPage();
  const email = `gm-us2-${randomUUID()}@example.invalid`;
  const password = randomBytes(24).toString('hex');
  await expect(async () => {
    await page.goto('./');
    await expect(page.getByRole('link', { name: 'GarageMotor, início' })).toBeVisible({
      timeout: 3_000,
    });
  }).toPass({ timeout: 30_000, intervals: [500, 1_000, 2_000] });
  await page.getByRole('tab', { name: 'Criar conta' }).click();
  await page.getByLabel('Nome', { exact: true }).fill(name);
  await page.getByLabel('E-mail', { exact: true }).fill(email);
  await fillSecret(page.getByLabel('Senha', { exact: true }), password);
  await page.getByRole('button', { name: 'Criar conta', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'Entre na sua conta' })).toBeVisible();
  await fillSecret(page.getByLabel('Senha', { exact: true }), password);
  await page.getByRole('button', { name: 'Entrar', exact: true }).click();
  try {
    await expect(page.getByRole('heading', { name: 'Suas garagens' })).toBeVisible();
  } catch (error) {
    await attachScreenshot(page, testInfo, `falha-apos-login-${viewport.width}px`);
    await context.close();
    throw error;
  }
  const session = await page.request.get('api/v1/sessions/current');
  expect(session.status()).toBe(200);
  const userId = ((await session.json()) as { userId: string }).userId;
  return { page, email, name, userId, close: () => context.close() };
}

/** Chamada autenticada pela sessão da pessoa; mutações levam Origin, CSRF e, quando dados, chave e versão. */
export async function api(
  person: Person,
  method: 'GET' | 'POST' | 'PUT' | 'DELETE',
  path: string,
  body?: unknown,
  options: ApiOptions = {},
): Promise<APIResponse> {
  const request = person.page.request;
  const headers: Record<string, string> = {};
  if (method !== 'GET') {
    const csrf = await request.get('api/v1/csrf');
    expect(csrf.status()).toBe(200);
    headers['Origin'] = origin;
    headers['X-CSRF-Token'] = ((await csrf.json()) as { requestToken: string }).requestToken;
  }
  if (options.idempotencyKey) headers['Idempotency-Key'] = options.idempotencyKey;
  if (options.version !== undefined) headers['If-Match'] = `"${options.version}"`;
  return request.fetch(`api/v1${path}`, { method, headers, data: body });
}

export async function apiResource(
  person: Person,
  method: 'POST' | 'PUT' | 'DELETE',
  path: string,
  body?: unknown,
  options: ApiOptions = {},
): Promise<{ id: string; version: number; attributes: Record<string, unknown> }> {
  const key = method === 'POST' && options.idempotencyKey === undefined ? randomUUID() : undefined;
  const response = await api(person, method, path, body, {
    ...options,
    idempotencyKey: options.idempotencyKey ?? key,
  });
  expect([200, 201], `${method} ${path}`).toContain(response.status());
  return (await response.json()) as {
    id: string;
    version: number;
    attributes: Record<string, unknown>;
  };
}

export async function createGarageByApi(owner: Person, name: string): Promise<string> {
  return (await apiResource(owner, 'POST', '/garages', { name, timezone: 'America/Sao_Paulo' })).id;
}

export async function createVehicleByApi(
  person: Person,
  garageId: string,
  label: string,
  state: 'active' | 'archived' = 'active',
  fuel: 'flex' | 'gasoline' | 'electric' = 'flex',
): Promise<string> {
  const input = {
    label,
    kind: 'car',
    brand: 'Marca',
    model: 'Modelo',
    year: 2020,
    fuel,
    plate: null,
    renavam: null,
    chassis: null,
    state: 'active',
  };
  const created = await apiResource(person, 'POST', `/garages/${garageId}/vehicles`, input);
  if (state === 'archived') {
    await apiResource(
      person,
      'PUT',
      `/garages/${garageId}/vehicles/${created.id}`,
      { ...input, state },
      { version: created.version },
    );
  }
  return created.id;
}

export async function addMemberByApi(
  owner: Person,
  garageId: string,
  member: Person,
  role: 'editor' | 'reader',
): Promise<void> {
  const invite = await apiResource(owner, 'POST', `/garages/${garageId}/invites`, {
    email: member.email,
    role,
  });
  const code = await api(owner, 'POST', `/garages/${garageId}/invites/${invite.id}/code`);
  expect(code.status()).toBe(200);
  const token = ((await code.json()) as { code: string }).code;
  const accepted = await api(member, 'POST', `/invites/${invite.id}/accept`, { token });
  expect(accepted.status()).toBe(200);
}

export async function openGarage(page: Page, name: string): Promise<void> {
  await page.getByRole('link', { name: 'Garagens', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'Suas garagens' })).toBeVisible();
  await page.getByRole('link', { name, exact: true }).click();
  await expect(page.getByRole('heading', { level: 1, name })).toBeVisible();
}

export async function expectNoHorizontalOverflow(page: Page): Promise<void> {
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
}

/** Anexa ao relatório e, se GARAGEMOTOR_EVIDENCE_DIR existir, persiste fora do diretório temporário do runner. */
export async function attachScreenshot(
  page: Page,
  testInfo: TestInfo,
  name: string,
): Promise<void> {
  const body = await page.screenshot({ fullPage: true });
  await testInfo.attach(name, { body, contentType: 'image/png' });
  const directory = process.env.GARAGEMOTOR_EVIDENCE_DIR;
  if (directory) {
    mkdirSync(directory, { recursive: true });
    writeFileSync(join(directory, `${name}.png`), body);
  }
}

export async function attachFailure(
  people: Person[],
  testInfo: TestInfo,
  label: string,
): Promise<void> {
  for (const [index, person] of people.entries()) {
    await attachScreenshot(person.page, testInfo, `falha-${label}-${index + 1}`).catch(
      () => undefined,
    );
  }
}

export async function tabTo(page: Page, name: string): Promise<Locator> {
  for (let step = 0; step < 60; step += 1) {
    await page.keyboard.press('Tab');
    const focused = await page.evaluate(() => {
      const element = document.activeElement as HTMLElement | null;
      return element ? (element.getAttribute('aria-label') ?? element.innerText ?? '').trim() : '';
    });
    if (focused === name) return page.locator(':focus');
  }
  throw new Error(`Elemento não alcançável por Tab: ${name}`);
}
