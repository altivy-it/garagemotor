import { expect, test, type Locator, type Page } from '../web/node_modules/@playwright/test';
import {
  addMemberByApi,
  api,
  apiResource,
  attachFailure,
  attachScreenshot,
  createGarageByApi,
  expectNoHorizontalOverflow,
  openGarage,
  signUpAndIn,
} from './support/people';

/**
 * T070 / US7 (parte web): busca de registros e de auditoria na web real pelo gateway HTTPS, sem mocks de API. Escrito
 * antes da UI (T073): os nomes acessíveis abaixo são o contrato de interface. A parte Android da T070 depende da US6.
 *
 * Contrato de interface:
 * - seção "Busca" na navegação da garagem (`/garagens/:id/busca`), com título de nível 2;
 * - formulário de busca "Pesquisar registros" com o campo "Termos de busca" e o botão "Pesquisar"; resultados na lista
 *   "Resultados", cada item com o tipo ("Garagem", "Veículo", "Despesa", "Abastecimento", "Manutenção", "Plano" ou
 *   "Compromisso"), o texto descritivo e, quando houver, data dd/mm/aaaa e veículo; contagem "N resultados" (com "+"
 *   quando há mais), "Nenhum resultado para esta busca." e "Carregar mais resultados";
 * - somente para o owner: região "Auditoria" com o formulário "Pesquisar auditoria", campo "Termos da auditoria",
 *   botão "Pesquisar na auditoria" e lista "Eventos" (ação, data e hora, "Campos: ...");
 * - erro de entrada e falha de rede aparecem como alerta; a consulta não vai para a URL nem para o armazenamento.
 */
test.use({ screenshot: 'off', trace: 'off', video: 'off' });
test.skip(
  process.env.GARAGEMOTOR_SHARED_TESTS !== '1',
  'Jornada real exige o runner da stack compartilhada.',
);

async function openSearch(page: Page): Promise<void> {
  await page.getByRole('link', { name: 'Busca', exact: true }).click();
  await expect(page.getByRole('heading', { level: 2, name: 'Busca' })).toBeVisible();
}

function results(page: Page): Locator {
  return page.getByRole('list', { name: 'Resultados' }).getByRole('listitem');
}

async function search(page: Page, q: string): Promise<void> {
  const form = page.getByRole('search', { name: 'Pesquisar registros' });
  await form.getByLabel('Termos de busca').fill(q);
  await form.getByRole('button', { name: 'Pesquisar' }).click();
}

async function vehicle(
  person: Parameters<typeof apiResource>[0],
  garageId: string,
  label: string,
  plate: string | null,
) {
  return apiResource(person, 'POST', `/garages/${garageId}/vehicles`, {
    label,
    kind: 'car',
    brand: 'Volkswagen',
    model: 'Fusquinha',
    year: 2020,
    fuel: 'flex',
    plate,
    renavam: null,
    chassis: null,
    state: 'active',
  });
}

async function expense(
  person: Parameters<typeof apiResource>[0],
  garageId: string,
  vehicleId: string,
  description: string,
  spentOn = '2026-03-15',
) {
  return apiResource(person, 'POST', `/garages/${garageId}/expenses`, {
    vehicleId,
    spentOn,
    category: 'other',
    description,
    amountMinor: 12_345,
  });
}

for (const viewport of [
  { label: 'desktop', width: 1280, height: 900 },
  { label: 'mobile', width: 390, height: 844 },
]) {
  test(`busca ${viewport.label}: tipos, campos permitidos, paginação, erro de entrada e auditoria do owner`, async ({
    browser,
  }, testInfo) => {
    test.setTimeout(240_000);
    const owner = await signUpAndIn(
      browser,
      { width: viewport.width, height: viewport.height },
      'Sara Busca',
      testInfo,
    );
    try {
      const { page } = owner;
      const garageId = await createGarageByApi(owner, 'Família Andrade');
      const otherGarage = await createGarageByApi(owner, 'Outra Garagem');
      const car = await vehicle(owner, garageId, 'Fusca Azul', 'ABC1D23');
      const otherCar = await vehicle(owner, otherGarage, 'Carro da outra', null);
      await expense(owner, garageId, car.id, 'Estacionamento no shopping');
      await expense(owner, otherGarage, otherCar.id, 'Estacionamento alheio');
      await apiResource(owner, 'POST', `/garages/${garageId}/maintenance`, {
        vehicleId: car.id,
        kind: 'preventive',
        description: 'Troca de óleo',
        completedOn: '2026-03-20',
        odometerKm: 10_200,
        planId: null,
      });
      await apiResource(owner, 'POST', `/garages/${garageId}/plans`, {
        vehicleId: car.id,
        title: 'Revisão anual',
        dueOn: '2027-03-20',
        dueKm: null,
        intervalMonths: 12,
        intervalKm: null,
        state: 'active',
      });
      for (let index = 0; index < 22; index += 1) {
        await expense(owner, garageId, car.id, `Pedágio ${index + 1}`, '2026-04-01');
      }

      await page.reload();
      await openGarage(page, 'Família Andrade');
      await openSearch(page);
      const before = page.url();

      await search(page, 'estacionamento');
      await expect(results(page)).toHaveCount(1);
      await expect(results(page).first()).toContainText('Despesa');
      await expect(results(page).first()).toContainText('Estacionamento no shopping');
      await expect(results(page).first()).toContainText('15/03/2026 · Fusca Azul');
      await expect(page.getByText('alheio')).toHaveCount(0);

      // Acentos e tipos: manutenção, plano e veículo aparecem com o rótulo do tipo.
      await search(page, 'oleo OR revisao OR volkswagen');
      await expect(results(page)).toHaveCount(3);
      for (const label of ['Manutenção', 'Plano', 'Veículo']) {
        await expect(results(page).filter({ hasText: label })).toHaveCount(1);
      }

      // Campos excluídos não localizam nem aparecem.
      for (const q of ['ABC1D23', '12345', '123,45']) {
        await search(page, q);
        await expect(page.getByText('Nenhum resultado para esta busca.')).toBeVisible();
      }
      await expect(page.locator('main')).not.toContainText('ABC1D23');

      // Paginação: 20 por página e "Carregar mais".
      await search(page, 'pedágio');
      await expect(results(page)).toHaveCount(20);
      await expect(page.getByRole('status').filter({ hasText: '20+ resultados' })).toBeVisible();
      await page.getByRole('button', { name: 'Carregar mais resultados' }).click();
      await expect(results(page)).toHaveCount(22);
      await expect(page.getByRole('button', { name: 'Carregar mais resultados' })).toHaveCount(0);
      await expectNoHorizontalOverflow(page);
      await attachScreenshot(page, testInfo, `busca-${viewport.label}`);

      // Consulta só com palavra muito comum: alerta sem resultados antigos.
      await search(page, 'de');
      await expect(page.getByRole('alert')).toContainText('termos muito comuns');
      await expect(results(page)).toHaveCount(0);

      // Auditoria do owner: ações e campos, sem valores.
      const audit = page.getByRole('region', { name: 'Auditoria' });
      await audit.getByLabel('Termos da auditoria').fill('createMaintenance OR createPlan');
      await audit.getByRole('button', { name: 'Pesquisar na auditoria' }).click();
      const events = audit.getByRole('list', { name: 'Eventos' }).getByRole('listitem');
      await expect(events).toHaveCount(2);
      await expect(events.filter({ hasText: 'createPlan' })).toContainText('Campos:');
      await expect(audit).not.toContainText('Troca de óleo');
      await expect(audit).not.toContainText('Revisão anual');

      // A consulta não vai para a URL nem para o armazenamento do navegador.
      expect(page.url()).toBe(before);
      const stored = await page.evaluate(() =>
        JSON.stringify({ ...localStorage, ...sessionStorage }),
      );
      expect(stored).not.toContain('pedágio');
      expect(stored).not.toContain('createPlan');
    } catch (error) {
      await attachFailure([owner], testInfo, `busca-${viewport.label}`);
      throw error;
    } finally {
      await owner.close();
    }
  });
}

test('editor e leitor pesquisam registros sem auditoria, outra conta não acessa e falha de rede é recuperável', async ({
  browser,
}, testInfo) => {
  test.setTimeout(180_000);
  const owner = await signUpAndIn(browser, { width: 1280, height: 900 }, 'Davi Dono', testInfo);
  const editor = await signUpAndIn(browser, { width: 1280, height: 900 }, 'Eva Editora', testInfo);
  const reader = await signUpAndIn(browser, { width: 1280, height: 900 }, 'Lia Leitora', testInfo);
  const stranger = await signUpAndIn(
    browser,
    { width: 1280, height: 900 },
    'Ivo Externo',
    testInfo,
  );
  try {
    const garageId = await createGarageByApi(owner, 'Família Papéis');
    await addMemberByApi(owner, garageId, editor, 'editor');
    await addMemberByApi(owner, garageId, reader, 'reader');
    const car = await vehicle(owner, garageId, 'Carro', null);
    await expense(owner, garageId, car.id, 'Lavagem completa');

    for (const person of [editor, reader]) {
      const { page } = person;
      await page.reload();
      await openGarage(page, 'Família Papéis');
      await openSearch(page);
      await search(page, 'lavagem');
      await expect(results(page)).toHaveCount(1);
      await expect(page.getByRole('region', { name: 'Auditoria' })).toHaveCount(0);
      expect(
        (await api(person, 'GET', `/garages/${garageId}/audit/search?q=createExpense`)).status(),
      ).toBe(403);
    }

    expect((await api(stranger, 'GET', `/garages/${garageId}/search?q=lavagem`)).status()).toBe(
      404,
    );

    // Falha de rede: alerta e nova tentativa bem-sucedida.
    const { page } = reader;
    await page.route('**/api/v1/garages/*/search?*', (route) => route.abort('failed'));
    await search(page, 'lavagem');
    await expect(page.getByRole('alert')).toContainText('Serviço indisponível');
    await page.unroute('**/api/v1/garages/*/search?*');
    await search(page, 'lavagem');
    await expect(results(page)).toHaveCount(1);
    await expect(page.getByRole('alert')).toHaveCount(0);
  } catch (error) {
    await attachFailure([owner, editor, reader, stranger], testInfo, 'busca-papeis');
    throw error;
  } finally {
    for (const person of [owner, editor, reader, stranger]) await person.close();
  }
});
