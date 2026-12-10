import { expect, test, type Locator, type Page } from '../web/node_modules/@playwright/test';
import {
  addMemberByApi,
  apiResource,
  attachFailure,
  attachScreenshot,
  createGarageByApi,
  createVehicleByApi,
  expectNoHorizontalOverflow,
  openGarage,
  signUpAndIn,
  tabTo,
  type Person,
} from './support/people';

/**
 * T047 / US4: manutenção, planos, compromissos e lembretes na web real pelo gateway HTTPS, sem mocks. Escrito antes da
 * UI (T050): os nomes acessíveis abaixo são o contrato de interface da implementação.
 *
 * Contrato de interface:
 * - seção "Manutenção" na navegação da garagem (`/garagens/:id/manutencao`), com título de nível 2;
 * - região "Lembretes" com a lista "Lembretes"; cada item tem o título, a situação em texto e ícone ("Vencido",
 *   "Próximo", "Sem leitura" ou "Concluído"), o critério ("Vence em dd/mm/aaaa" e/ou "Vence aos 10.100 km") e a última
 *   leitura usada ("Última leitura: 9.600 km em dd/mm/aaaa" ou "Sem leitura de odômetro registrada"), nunca uma
 *   quilometragem atual estimada; sem itens, "Nenhum lembrete no momento";
 * - região "Planos" com o botão "Novo plano" e a lista "Planos"; formulário "Novo plano"/"Corrigir plano" com Veículo,
 *   Título, "Vence em", "Vence aos (km)", "Repetir a cada (meses)" e "Repetir a cada (km)"; aviso "Plano salvo";
 * - região "Compromissos" com o botão "Novo compromisso" e a lista "Compromissos"; formulário "Novo compromisso" com
 *   Veículo, Tipo (Seguro/Licenciamento/Vistoria/Outro), Título e os mesmos campos de limite; aviso "Compromisso salvo";
 *   cada compromisso ativo tem o botão "Concluir {título}", que abre o diálogo "Concluir compromisso" com "Data da
 *   conclusão", "Odômetro (km)" e o botão "Concluir"; aviso "Compromisso concluído";
 * - tabela "Manutenções" com colunas Data, Veículo, Tipo, Descrição, Odômetro, Valor, Plano e Ações; botão
 *   "Registrar manutenção" abre o formulário "Nova manutenção"/"Corrigir manutenção" na ordem Veículo, Tipo
 *   (Preventiva/Corretiva), Descrição, Data, Odômetro (km), Valor (R$) (opcional) e Plano ("Nenhum" e os planos ativos
 *   do veículo); aviso "Manutenção salva"; botão "Corrigir manutenção de dd/mm/aaaa";
 * - datas vêm da API (data do fuso da garagem) e são exibidas sem conversão pelo fuso do navegador; sem push nem
 *   pedido de permissão de notificação.
 */
test.use({ screenshot: 'off', trace: 'off', video: 'off' });
test.skip(
  process.env.GARAGEMOTOR_SHARED_TESTS !== '1',
  'Jornada real exige o runner da stack compartilhada.',
);

function brl(value: string): RegExp {
  return new RegExp(`R\\$\\s${value.replace(/\./g, '\\.')}`);
}

function isoInSaoPaulo(offsetDays: number): string {
  const parts = new Intl.DateTimeFormat('en-CA', {
    timeZone: 'America/Sao_Paulo',
    year: 'numeric',
    month: '2-digit',
    day: '2-digit',
  }).format(new Date());
  const date = new Date(`${parts}T12:00:00Z`);
  date.setUTCDate(date.getUTCDate() + offsetDays);
  return date.toISOString().slice(0, 10);
}

function br(iso: string): string {
  const [year, month, day] = iso.split('-');
  return `${day}/${month}/${year}`;
}

function reminder(page: Page, title: string): Locator {
  return page
    .getByRole('region', { name: 'Lembretes' })
    .getByRole('list', { name: 'Lembretes' })
    .getByRole('listitem')
    .filter({ hasText: title });
}

function listItem(page: Page, region: 'Planos' | 'Compromissos', title: string): Locator {
  return page
    .getByRole('region', { name: region })
    .getByRole('list', { name: region })
    .getByRole('listitem')
    .filter({ hasText: title });
}

function dataRows(table: Locator): Locator {
  return table.getByRole('row').filter({ hasText: /\d{2}\/\d{2}\/\d{4}/ });
}

function form(page: Page, name: RegExp): Locator {
  return page.getByRole('form', { name });
}

async function openMaintenance(page: Page): Promise<void> {
  const link = page.getByRole('link', { name: 'Manutenção', exact: true });
  await expect(link).toBeVisible();
  await link.click();
  await expect(page.getByRole('heading', { level: 2, name: 'Manutenção' })).toBeVisible();
}

async function fill(scope: Locator, values: Record<string, string>): Promise<void> {
  for (const [label, value] of Object.entries(values)) {
    const field = scope.getByLabel(label, { exact: true });
    if ((await field.evaluate((element) => element.tagName)) === 'SELECT') {
      await field.selectOption({ label: value });
    } else {
      await field.fill(value);
    }
  }
}

async function createPlan(page: Page, values: Record<string, string>): Promise<void> {
  await page
    .getByRole('region', { name: 'Planos' })
    .getByRole('button', { name: 'Novo plano' })
    .click();
  const planForm = form(page, /^Novo plano$/);
  await fill(planForm, values);
  await planForm.getByRole('button', { name: 'Salvar plano' }).click();
  await expect(page.getByRole('status').filter({ hasText: 'Plano salvo' })).toBeVisible();
}

async function createCommitment(page: Page, values: Record<string, string>): Promise<void> {
  await page
    .getByRole('region', { name: 'Compromissos' })
    .getByRole('button', { name: 'Novo compromisso' })
    .click();
  const commitmentForm = form(page, /^Novo compromisso$/);
  await fill(commitmentForm, values);
  await commitmentForm.getByRole('button', { name: 'Salvar compromisso' }).click();
  await expect(page.getByRole('status').filter({ hasText: 'Compromisso salvo' })).toBeVisible();
}

/** Registra no navegador qualquer pedido de notificação ou service worker (o produto não usa push). */
async function watchPush(person: Person): Promise<void> {
  await person.page.addInitScript(() => {
    const calls: string[] = [];
    Object.defineProperty(window, '__gmPushCalls', { value: calls });
    if ('Notification' in window) {
      Notification.requestPermission = () => {
        calls.push('notification');
        return Promise.resolve('denied');
      };
    }
    if (navigator.serviceWorker) {
      navigator.serviceWorker.register = () => {
        calls.push('service-worker');
        return Promise.reject(new Error('blocked'));
      };
    }
  });
}

async function pushCalls(page: Page): Promise<string[]> {
  return page.evaluate(
    () => (window as unknown as { __gmPushCalls?: string[] }).__gmPushCalls ?? [],
  );
}

for (const viewport of [
  { label: 'desktop', width: 1280, height: 900 },
  { label: 'mobile', width: 390, height: 844 },
]) {
  test(`manutenção ${viewport.label}: lembretes com critério e última leitura, plano, compromisso e custo único`, async ({
    browser,
  }, testInfo) => {
    test.setTimeout(240_000);
    const owner = await signUpAndIn(
      browser,
      { width: viewport.width, height: viewport.height },
      'Vera Oficina',
      testInfo,
    );
    try {
      const { page } = owner;
      await watchPush(owner);
      const garageId = await createGarageByApi(owner, 'Família Oficina');
      const car = await createVehicleByApi(owner, garageId, 'Carro');
      const stale = isoInSaoPaulo(-200);
      await apiResource(owner, 'POST', `/garages/${garageId}/fuel-records`, {
        vehicleId: car,
        occurredOn: stale,
        odometerKm: 9_600,
        volumeMl: 30_000,
        amountMinor: 18_000,
        fuel: 'gasoline',
        fullTank: true,
        station: null,
        historicalReason: null,
      });
      await page.reload();
      await openGarage(page, 'Família Oficina');
      await openMaintenance(page);

      await expect(page.getByText('Nenhum lembrete no momento')).toBeVisible();
      await expect(page.getByText('Nenhuma manutenção registrada')).toBeVisible();

      // Plano por uso: a última leitura (defasada) é mostrada com a data, sem estimar a quilometragem de hoje.
      await createPlan(page, {
        Veículo: 'Carro',
        Título: 'Troca de óleo',
        'Vence aos (km)': '10.100',
        'Repetir a cada (km)': '10.000',
      });
      const oil = reminder(page, 'Troca de óleo');
      await expect(oil).toContainText('Próximo');
      await expect(oil).toContainText('Vence aos 10.100 km');
      await expect(oil).toContainText(`Última leitura: 9.600 km em ${br(stale)}`);

      // Compromisso por data vencido ontem: texto "Vencido" e o critério, não só cor.
      const yesterday = isoInSaoPaulo(-1);
      await createCommitment(page, {
        Veículo: 'Carro',
        Tipo: 'Licenciamento',
        Título: 'Licenciamento anual',
        'Vence em': br(yesterday),
        'Repetir a cada (meses)': '12',
      });
      const licensing = reminder(page, 'Licenciamento anual');
      await expect(licensing).toContainText('Vencido');
      await expect(licensing).toContainText(`Vence em ${br(yesterday)}`);
      await expect(licensing.locator('svg, [aria-hidden="true"]').first()).toBeAttached();

      // Manutenção com custo ligada ao plano: uma despesa e o próximo ciclo a partir da conclusão.
      await page.getByRole('button', { name: 'Registrar manutenção' }).click();
      const maintenanceForm = form(page, /^Nova manutenção$/);
      await fill(maintenanceForm, {
        Veículo: 'Carro',
        Tipo: 'Preventiva',
        Descrição: 'Troca de óleo',
        Data: br(isoInSaoPaulo(-2)),
        'Odômetro (km)': '10.050',
        'Valor (R$)': '250,00',
        Plano: 'Troca de óleo',
      });
      await page.getByRole('button', { name: 'Salvar manutenção' }).click();
      await expect(page.getByRole('status').filter({ hasText: 'Manutenção salva' })).toBeVisible();
      await expect(listItem(page, 'Planos', 'Troca de óleo')).toContainText('Vence aos 20.050 km');
      await expect(reminder(page, 'Troca de óleo')).toHaveCount(0);
      const table = page.getByRole('table', { name: 'Manutenções' });
      const headers = await table.getByRole('columnheader').allTextContents();
      expect(headers.map((header) => header.trim())).toEqual([
        'Data',
        'Veículo',
        'Tipo',
        'Descrição',
        'Odômetro',
        'Valor',
        'Plano',
        'Ações',
      ]);
      const row = dataRows(table).filter({ hasText: 'Troca de óleo' });
      for (const cell of ['Carro', 'Preventiva', '10.050 km', br(isoInSaoPaulo(-2))]) {
        await expect(row).toContainText(cell);
      }
      await expect(row).toContainText(brl('250,00'));

      // Concluir o compromisso: próximo ciclo parte da conclusão (12 meses depois da data informada).
      await listItem(page, 'Compromissos', 'Licenciamento anual')
        .getByRole('button', { name: 'Concluir Licenciamento anual' })
        .click();
      const dialog = page.getByRole('dialog', { name: 'Concluir compromisso' });
      await fill(dialog, { 'Data da conclusão': '31/01/2026', 'Odômetro (km)': '10.060' });
      await dialog.getByRole('button', { name: 'Concluir' }).click();
      await expect(
        page.getByRole('status').filter({ hasText: 'Compromisso concluído' }),
      ).toBeVisible();
      await expect(
        reminder(page, 'Licenciamento anual').filter({ hasText: 'Concluído' }),
      ).toHaveCount(1);
      await expect(
        listItem(page, 'Compromissos', 'Licenciamento anual').filter({
          hasText: 'Vence em 31/01/2027',
        }),
      ).toHaveCount(1);
      await expectNoHorizontalOverflow(page);
      await attachScreenshot(page, testInfo, `manutencao-${viewport.label}`);

      // A despesa da manutenção aparece uma única vez em Despesas, sem ações próprias.
      await page.getByRole('link', { name: 'Despesas', exact: true }).click();
      const expenses = page.getByRole('table', { name: 'Despesas' });
      const maintenanceExpense = dataRows(expenses).filter({ hasText: 'Troca de óleo' });
      await expect(maintenanceExpense).toHaveCount(1);
      await expect(maintenanceExpense).toContainText('Manutenção');
      await expect(
        maintenanceExpense.getByRole('button').filter({ hasNotText: 'Comprovantes' }),
      ).toHaveCount(0);
      expect(await pushCalls(page)).toEqual([]);
    } catch (error) {
      await attachFailure([owner], testInfo, `manutencao-${viewport.label}`);
      throw error;
    } finally {
      await owner.close();
    }
  });
}

test('datas não mudam com o fuso do navegador e o produto não pede notificação push', async ({
  browser,
}, testInfo) => {
  test.setTimeout(180_000);
  const size = { width: 1280, height: 900 };
  const east = await signUpAndIn(browser, size, 'Wanda Leste', testInfo, {
    timezoneId: 'Pacific/Kiritimati',
  });
  const west = await signUpAndIn(browser, size, 'Xavier Oeste', testInfo, {
    timezoneId: 'Pacific/Pago_Pago',
  });
  const people: Person[] = [east, west];
  try {
    for (const person of people) await watchPush(person);
    const garageId = await createGarageByApi(east, 'Família Fusos');
    const car = await createVehicleByApi(east, garageId, 'Carro');
    await addMemberByApi(east, garageId, west, 'editor');
    // Vence no último dia do mês: um deslocamento de fuso mudaria o dia e o mês exibidos.
    await apiResource(east, 'POST', `/garages/${garageId}/commitments`, {
      vehicleId: car,
      title: 'Seguro anual',
      kind: 'insurance',
      dueOn: '2027-01-31',
      dueKm: null,
      intervalMonths: 1,
      intervalKm: null,
      state: 'active',
    });
    for (const person of people) {
      await person.page.reload();
      await openGarage(person.page, 'Família Fusos');
      await openMaintenance(person.page);
      await expect(listItem(person.page, 'Compromissos', 'Seguro anual')).toContainText(
        'Vence em 31/01/2027',
      );
    }

    // Conclusão mensal a partir de 31/01: o próximo ciclo vence no fim de fevereiro, igual nos dois fusos.
    await listItem(west.page, 'Compromissos', 'Seguro anual')
      .getByRole('button', { name: 'Concluir Seguro anual' })
      .click();
    const dialog = west.page.getByRole('dialog', { name: 'Concluir compromisso' });
    await fill(dialog, { 'Data da conclusão': '31/01/2027', 'Odômetro (km)': '1.000' });
    await dialog.getByRole('button', { name: 'Concluir' }).click();
    await expect(
      west.page.getByRole('status').filter({ hasText: 'Compromisso concluído' }),
    ).toBeVisible();
    for (const person of people) {
      await person.page.reload();
      await openGarage(person.page, 'Família Fusos');
      await openMaintenance(person.page);
      await expect(
        listItem(person.page, 'Compromissos', 'Seguro anual').filter({
          hasText: 'Vence em 28/02/2027',
        }),
      ).toHaveCount(1);
      expect(await pushCalls(person.page)).toEqual([]);
    }
    await expect(east.page.getByText(/notifica[çc][ãa]o push|permitir notifica/i)).toHaveCount(0);
    await attachScreenshot(west.page, testInfo, 'manutencao-fuso-desktop');
  } catch (error) {
    await attachFailure(people, testInfo, 'manutencao-fuso');
    throw error;
  } finally {
    for (const person of people) await person.close();
  }
});

test('leitor só consulta e o formulário de manutenção segue a ordem por teclado', async ({
  browser,
}, testInfo) => {
  test.setTimeout(180_000);
  const size = { width: 1280, height: 900 };
  const owner = await signUpAndIn(browser, size, 'Yara Proprietária', testInfo);
  const reader = await signUpAndIn(browser, size, 'Zeca Leitor', testInfo);
  const people: Person[] = [owner, reader];
  try {
    const garageId = await createGarageByApi(owner, 'Família Manutenção Compartilhada');
    const car = await createVehicleByApi(owner, garageId, 'Carro');
    await addMemberByApi(owner, garageId, reader, 'reader');
    await apiResource(owner, 'POST', `/garages/${garageId}/maintenance`, {
      vehicleId: car,
      kind: 'corrective',
      description: 'Troca da bateria',
      completedOn: '2026-05-10',
      odometerKm: 30_000,
      amountMinor: 45_000,
      planId: null,
    });
    await apiResource(owner, 'POST', `/garages/${garageId}/commitments`, {
      vehicleId: car,
      title: 'Vistoria',
      kind: 'inspection',
      dueOn: isoInSaoPaulo(5),
      dueKm: null,
      intervalMonths: null,
      intervalKm: null,
      state: 'active',
    });

    await openGarage(reader.page, 'Família Manutenção Compartilhada');
    await openMaintenance(reader.page);
    await expect(reminder(reader.page, 'Vistoria')).toContainText('Próximo');
    await expect(
      dataRows(reader.page.getByRole('table', { name: 'Manutenções' })).filter({
        hasText: 'Troca da bateria',
      }),
    ).toContainText(brl('450,00'));
    for (const name of [
      'Registrar manutenção',
      'Novo plano',
      'Novo compromisso',
      'Concluir Vistoria',
    ]) {
      await expect(reader.page.getByRole('button', { name })).toHaveCount(0);
    }
    await expect(
      dataRows(reader.page.getByRole('table', { name: 'Manutenções' }))
        .getByRole('button')
        .filter({ hasNotText: 'Comprovantes' }),
    ).toHaveCount(0);

    // Teclado: foco visível, ordem dos campos e Escape no diálogo de conclusão.
    const { page } = owner;
    await page.emulateMedia({ reducedMotion: 'reduce' });
    await openGarage(page, 'Família Manutenção Compartilhada');
    await openMaintenance(page);
    const register = await tabTo(page, 'Registrar manutenção');
    expect(await register.evaluate((element) => getComputedStyle(element).outlineStyle)).not.toBe(
      'none',
    );
    await page.keyboard.press('Enter');
    const maintenanceForm = form(page, /^Nova manutenção$/);
    const order = ['Veículo', 'Tipo', 'Descrição', 'Data', 'Odômetro (km)', 'Valor (R$)', 'Plano'];
    await expect(maintenanceForm.getByLabel(order[0], { exact: true })).toBeFocused();
    for (const label of order.slice(1)) {
      await page.keyboard.press('Tab');
      await expect(maintenanceForm.getByLabel(label, { exact: true })).toBeFocused();
    }
    await page.keyboard.press('Tab');
    await expect(page.getByRole('button', { name: 'Salvar manutenção' })).toBeFocused();
    await page.getByRole('button', { name: 'Cancelar' }).click();

    const complete = await tabTo(page, 'Concluir Vistoria');
    await page.keyboard.press('Enter');
    await expect(page.getByRole('dialog', { name: 'Concluir compromisso' })).toBeVisible();
    await page.keyboard.press('Escape');
    await expect(page.getByRole('dialog', { name: 'Concluir compromisso' })).toHaveCount(0);
    await expect(complete).toBeFocused();
    await attachScreenshot(reader.page, testInfo, 'manutencao-leitor-desktop');
  } catch (error) {
    await attachFailure(people, testInfo, 'manutencao-papeis');
    throw error;
  } finally {
    for (const person of people) await person.close();
  }
});
