import {
  expect,
  test,
  type Browser,
  type Locator,
  type Page,
  type TestInfo,
} from '../web/node_modules/@playwright/test';
import { randomBytes, randomUUID } from 'node:crypto';
import { mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';

/**
 * T022 / US1: jornada web real pelo gateway HTTPS (sem mocks). Escrito antes da UI de garagens (T026):
 * os nomes acessíveis abaixo são o contrato de interface que a implementação deve atender.
 */
test.use({ screenshot: 'off', trace: 'off', video: 'off' });
test.skip(
  process.env.GARAGEMOTOR_SHARED_TESTS !== '1',
  'Jornada real exige o runner da stack compartilhada.',
);

interface Person {
  page: Page;
  email: string;
  name: string;
  close(): Promise<void>;
}

async function fillSecret(locator: Locator, value: string): Promise<void> {
  try {
    await locator.fill(value);
  } catch {
    throw new Error('Secret field action failed; details suppressed.');
  }
}

async function signUpAndIn(
  browser: Browser,
  viewport: { width: number; height: number },
  name: string,
  testInfo: TestInfo,
): Promise<Person> {
  const context = await browser.newContext({
    viewport,
    baseURL: 'https://localhost:7443/garagemotor/',
  });
  const page = await context.newPage();
  const email = `gm-garage-${randomUUID()}@example.invalid`;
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
    const person = name.split(' ')[0].toLowerCase();
    await attachScreenshot(page, testInfo, `falha-apos-login-${viewport.width}px-${person}`);
    await context.close();
    throw error;
  }
  return { page, email, name, close: () => context.close() };
}

async function createGarage(page: Page, name: string): Promise<void> {
  await page.getByRole('button', { name: 'Criar garagem' }).click();
  await page.getByLabel('Nome da garagem').fill(name);
  await expect(page.getByLabel('Fuso horário')).toHaveValue('America/Sao_Paulo');
  await page.getByRole('button', { name: 'Salvar garagem' }).click();
  await expect(page.getByRole('heading', { level: 1, name })).toBeVisible();
  await expect(page.getByRole('status').filter({ hasText: 'Garagem criada' })).toBeVisible();
}

async function openGarage(page: Page, name: string): Promise<void> {
  await page.getByRole('link', { name: 'Garagens', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'Suas garagens' })).toBeVisible();
  await page.getByRole('link', { name, exact: true }).click();
  await expect(page.getByRole('heading', { level: 1, name })).toBeVisible();
}

async function addVehicle(
  page: Page,
  vehicle: {
    label: string;
    kind: 'Carro' | 'Moto';
    brand: string;
    model: string;
    year: string;
    fuel: string;
    plate?: string;
  },
): Promise<void> {
  await page.getByRole('button', { name: 'Adicionar veículo' }).click();
  await page.getByLabel('Identificação').fill(vehicle.label);
  await page.getByLabel('Tipo').selectOption({ label: vehicle.kind });
  await page.getByLabel('Marca').fill(vehicle.brand);
  await page.getByLabel('Modelo').fill(vehicle.model);
  await page.getByLabel('Ano').fill(vehicle.year);
  await page.getByLabel('Combustível').selectOption({ label: vehicle.fuel });
  if (vehicle.plate) await page.getByLabel('Placa (opcional)').fill(vehicle.plate);
  await page.getByRole('button', { name: 'Salvar veículo' }).click();
  await expect(page.getByRole('status').filter({ hasText: 'Veículo salvo' })).toBeVisible();
  await expect(vehicleItem(page, vehicle.label)).toBeVisible();
}

function vehicleItem(page: Page, label: string): Locator {
  return page
    .getByRole('list', { name: 'Veículos' })
    .getByRole('listitem')
    .filter({ hasText: label });
}

function memberItem(page: Page, name: string): Locator {
  return page
    .getByRole('list', { name: 'Membros' })
    .getByRole('listitem')
    .filter({ hasText: name });
}

async function readInviteCode(page: Page): Promise<string> {
  const field = page.getByLabel('Código do convite');
  await expect(field).toBeVisible();
  const value =
    (
      await field.evaluate((element) =>
        element instanceof HTMLInputElement || element instanceof HTMLTextAreaElement
          ? element.value
          : element.textContent,
      )
    )?.trim() ?? '';
  expect(value.length).toBeGreaterThanOrEqual(22);
  return value;
}

async function expectNoHorizontalOverflow(page: Page): Promise<void> {
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
}

/** Anexa ao relatório e, se GARAGEMOTOR_EVIDENCE_DIR existir, persiste fora do diretório temporário do runner. */
async function attachScreenshot(page: Page, testInfo: TestInfo, name: string): Promise<void> {
  const body = await page.screenshot({ fullPage: true });
  await testInfo.attach(name, { body, contentType: 'image/png' });
  const directory = process.env.GARAGEMOTOR_EVIDENCE_DIR;
  if (directory) {
    mkdirSync(directory, { recursive: true });
    writeFileSync(join(directory, `${name}.png`), body);
  }
}

async function attachFailure(people: Person[], testInfo: TestInfo, label: string): Promise<void> {
  for (const [index, person] of people.entries()) {
    await attachScreenshot(person.page, testInfo, `falha-${label}-${index + 1}`).catch(
      () => undefined,
    );
  }
}

for (const viewport of [
  { label: 'desktop', width: 1280, height: 900 },
  { label: 'mobile', width: 390, height: 844 },
]) {
  test(`jornada familiar ${viewport.label}: garagens, veículos, convite, papéis, arquivo e revogação`, async ({
    browser,
  }, testInfo) => {
    test.setTimeout(180_000);
    const size = { width: viewport.width, height: viewport.height };
    const owner = await signUpAndIn(browser, size, 'Ana Proprietária', testInfo);
    const relative = await signUpAndIn(browser, size, 'Beto Familiar', testInfo);
    try {
      const { page } = owner;
      await expect(page.getByText('Nenhuma garagem ainda')).toBeVisible();
      await createGarage(page, 'Família Teste');
      await addVehicle(page, {
        label: 'Carro da família',
        kind: 'Carro',
        brand: 'Fiat',
        model: 'Argo',
        year: '2022',
        fuel: 'Flex',
        plate: 'ABC1D23',
      });
      await addVehicle(page, {
        label: 'Moto do Beto',
        kind: 'Moto',
        brand: 'Honda',
        model: 'CG 160',
        year: '2021',
        fuel: 'Gasolina',
      });
      await expectNoHorizontalOverflow(page);
      await attachScreenshot(page, testInfo, `garagem-${viewport.label}`);

      // Seleção entre garagens sem mistura de dados.
      await page.getByRole('link', { name: 'Garagens', exact: true }).click();
      await createGarage(page, 'Casa da praia');
      await expect(page.getByText('Nenhum veículo cadastrado')).toBeVisible();
      await expect(page.getByText('Carro da família')).toHaveCount(0);
      await openGarage(page, 'Família Teste');
      await expect(vehicleItem(page, 'Carro da família')).toBeVisible();
      await page.getByRole('link', { name: 'Garagens', exact: true }).click();
      await expect(page.getByRole('list', { name: 'Garagens' }).getByRole('link')).toHaveCount(2);
      await openGarage(page, 'Família Teste');

      // Convite com código revelado uma vez ao proprietário.
      await page.getByRole('link', { name: 'Membros', exact: true }).click();
      await page.getByRole('button', { name: 'Convidar pessoa' }).click();
      await page.getByLabel('E-mail do convidado').fill(relative.email);
      await page.getByLabel('Papel').selectOption({ label: 'Leitor' });
      await page.getByRole('button', { name: 'Criar convite' }).click();
      const code = await readInviteCode(page);
      await expect(page.getByText('Este código aparece somente agora')).toBeVisible();
      await expect(
        page
          .getByRole('list', { name: 'Convites pendentes' })
          .getByRole('listitem')
          .filter({ hasText: relative.email }),
      ).toBeVisible();
      await attachScreenshot(page, testInfo, `convite-${viewport.label}`);
      await page.getByRole('button', { name: 'Fechar código' }).click();
      await expect(page.getByLabel('Código do convite')).toHaveCount(0);

      // Aceite pela conta convidada: leitor consulta e não escreve.
      const guest = relative.page;
      await expect(guest.getByText('Nenhuma garagem ainda')).toBeVisible();
      await guest.getByRole('button', { name: 'Aceitar convite' }).click();
      await fillSecret(guest.getByLabel('Código do convite'), code);
      await guest.getByRole('button', { name: 'Confirmar convite' }).click();
      await expect(guest.getByRole('status').filter({ hasText: 'Convite aceito' })).toBeVisible();
      await openGarage(guest, 'Família Teste');
      const garageUrl = guest.url();
      await expect(vehicleItem(guest, 'Carro da família')).toBeVisible();
      await expect(guest.getByText('Você é leitor nesta garagem')).toBeVisible();
      await expect(guest.getByRole('button', { name: 'Adicionar veículo' })).toHaveCount(0);
      await expect(guest.getByRole('button', { name: /^Arquivar / })).toHaveCount(0);
      await guest.getByRole('link', { name: 'Membros', exact: true }).click();
      await expect(guest.getByRole('button', { name: 'Convidar pessoa' })).toHaveCount(0);
      await expect(memberItem(guest, 'Ana Proprietária').getByText('Proprietário')).toBeVisible();

      // Proprietário promove para editor; novo acesso reflete o papel revalidado.
      await page.getByRole('link', { name: 'Membros', exact: true }).click();
      await memberItem(page, 'Beto Familiar')
        .getByLabel('Papel de Beto Familiar')
        .selectOption({ label: 'Editor' });
      await expect(page.getByRole('status').filter({ hasText: 'Papel atualizado' })).toBeVisible();
      await expect(
        memberItem(page, 'Ana Proprietária').getByRole('button', {
          name: /^Revogar acesso/,
        }),
      ).toHaveCount(0);
      await openGarage(guest, 'Família Teste');
      await expect(guest.getByRole('button', { name: 'Adicionar veículo' })).toBeVisible();

      // Editor arquiva a moto: continua consultável, sem ação de arquivar repetida.
      await vehicleItem(guest, 'Moto do Beto')
        .getByRole('button', { name: 'Arquivar Moto do Beto' })
        .click();
      const confirm = guest.getByRole('dialog', { name: 'Arquivar veículo?' });
      await expect(confirm).toBeVisible();
      await confirm.getByRole('button', { name: 'Arquivar' }).click();
      await expect(
        guest.getByRole('status').filter({ hasText: 'Veículo arquivado' }),
      ).toBeVisible();
      await expect(vehicleItem(guest, 'Moto do Beto').getByText('Arquivado')).toBeVisible();
      await expect(
        vehicleItem(guest, 'Moto do Beto').getByRole('button', {
          name: 'Arquivar Moto do Beto',
        }),
      ).toHaveCount(0);
      await openGarage(page, 'Família Teste');
      await expect(vehicleItem(page, 'Moto do Beto').getByText('Arquivado')).toBeVisible();

      // Revogação: acesso some imediatamente, inclusive por URL direta.
      await page.getByRole('link', { name: 'Membros', exact: true }).click();
      await memberItem(page, 'Beto Familiar')
        .getByRole('button', { name: 'Revogar acesso de Beto Familiar' })
        .click();
      const revoke = page.getByRole('dialog', { name: 'Revogar acesso?' });
      await revoke.getByRole('button', { name: 'Revogar' }).click();
      await expect(page.getByRole('status').filter({ hasText: 'Acesso revogado' })).toBeVisible();
      await expect(memberItem(page, 'Beto Familiar')).toHaveCount(0);
      await guest.getByRole('link', { name: 'Garagens', exact: true }).click();
      await expect(guest.getByRole('link', { name: 'Família Teste', exact: true })).toHaveCount(0);
      await guest.goto(garageUrl);
      await expect(guest.getByRole('heading', { name: 'Garagem não encontrada' })).toBeVisible();
      await expect(guest.getByText('Carro da família')).toHaveCount(0);
      await expectNoHorizontalOverflow(guest);
    } catch (error) {
      await attachFailure([owner, relative], testInfo, viewport.label);
      throw error;
    } finally {
      await owner.close();
      await relative.close();
    }
  });
}

async function tabTo(page: Page, name: string): Promise<Locator> {
  for (let step = 0; step < 40; step += 1) {
    await page.keyboard.press('Tab');
    const focused = await page.evaluate(() => {
      const element = document.activeElement as HTMLElement | null;
      return element ? (element.getAttribute('aria-label') ?? element.innerText ?? '').trim() : '';
    });
    if (focused === name) return page.locator(':focus');
  }
  throw new Error(`Elemento não alcançável por Tab: ${name}`);
}

async function expectFocusedField(page: Page, label: string): Promise<void> {
  await expect(page.getByLabel(label, { exact: true })).toBeFocused();
}

test('cadastro de garagem e veículo somente por teclado com foco visível e previsível', async ({
  browser,
}, testInfo) => {
  test.setTimeout(120_000);
  const person = await signUpAndIn(
    browser,
    { width: 1280, height: 900 },
    'Carla Teclado',
    testInfo,
  );
  const { page } = person;
  try {
    await page.emulateMedia({ reducedMotion: 'reduce' });
    const create = await tabTo(page, 'Criar garagem');
    const outline = await create.evaluate((element) => getComputedStyle(element).outlineStyle);
    expect(outline).not.toBe('none');
    await page.keyboard.press('Enter');
    await expectFocusedField(page, 'Nome da garagem');
    await page.keyboard.type('Garagem do teclado');
    await page.keyboard.press('Tab');
    await expectFocusedField(page, 'Fuso horário');
    await page.keyboard.press('Tab');
    await expect(page.getByRole('button', { name: 'Salvar garagem' })).toBeFocused();
    await page.keyboard.press('Enter');
    const title = page.getByRole('heading', {
      level: 1,
      name: 'Garagem do teclado',
    });
    await expect(title).toBeVisible();
    await expect(title).toBeFocused();

    await tabTo(page, 'Adicionar veículo');
    await page.keyboard.press('Enter');
    const order = [
      'Identificação',
      'Tipo',
      'Marca',
      'Modelo',
      'Ano',
      'Combustível',
      'Placa (opcional)',
      'Renavam (opcional)',
      'Chassi (opcional)',
    ];
    await expectFocusedField(page, order[0]);
    const values: Record<string, string> = {
      Identificação: 'Moto do teclado',
      Tipo: 'Moto',
      Marca: 'Yamaha',
      Modelo: 'Fazer',
      Ano: '2023',
      Combustível: 'Gasolina',
    };
    for (const [index, label] of order.entries()) {
      if (index > 0) {
        await page.keyboard.press('Tab');
        await expectFocusedField(page, label);
      }
      if (values[label]) await page.keyboard.type(values[label]);
    }
    await expect(page.getByLabel('Tipo', { exact: true })).toHaveValue('motorcycle');
    await expect(page.getByLabel('Combustível', { exact: true })).toHaveValue('gasoline');
    await page.keyboard.press('Tab');
    await expect(page.getByRole('button', { name: 'Salvar veículo' })).toBeFocused();
    await page.keyboard.press('Enter');
    await expect(page.getByRole('status').filter({ hasText: 'Veículo salvo' })).toBeVisible();
    await expect(vehicleItem(page, 'Moto do teclado')).toBeVisible();
    await expect(page.getByRole('button', { name: 'Adicionar veículo' })).toBeFocused();

    // Diálogo de arquivo: Escape cancela e devolve o foco ao acionador.
    const archive = await tabTo(page, 'Arquivar Moto do teclado');
    await page.keyboard.press('Enter');
    await expect(page.getByRole('dialog', { name: 'Arquivar veículo?' })).toBeVisible();
    await page.keyboard.press('Escape');
    await expect(page.getByRole('dialog', { name: 'Arquivar veículo?' })).toHaveCount(0);
    await expect(archive).toBeFocused();
    await expect(vehicleItem(page, 'Moto do teclado').getByText('Arquivado')).toHaveCount(0);
    await attachScreenshot(page, testInfo, 'teclado-desktop');
  } catch (error) {
    await attachFailure([person], testInfo, 'teclado');
    throw error;
  } finally {
    await person.close();
  }
});
