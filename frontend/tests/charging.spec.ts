import {
  expect,
  test,
  type Locator,
  type Page,
  type Request,
} from '../web/node_modules/@playwright/test';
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
  tabTo,
  type Person,
} from './support/people';

/**
 * T041 / US8: recargas elétricas e tarifa doméstica na web real pelo gateway HTTPS, sem mocks. Escrito antes da UI
 * (T044): os nomes acessíveis abaixo são o contrato de interface da implementação. A integração Android é qualificada
 * em T061/T068, depois do shell nativo da US6.
 *
 * Contrato de interface:
 * - seção "Recargas" na navegação da garagem (`/garagens/:id/recargas`), com título de nível 2;
 * - região "Tarifa doméstica" com a tarifa vigente ("R$ 0,89/kWh desde 01/01/2026") e a lista "Histórico de tarifas";
 *   owner/editor têm o botão "Nova tarifa", que abre o formulário "Nova tarifa" com "Vigência a partir de" e
 *   "Valor por kWh (R$)", botão "Salvar tarifa" e aviso "Tarifa salva"; reader não tem o botão;
 * - tabela "Recargas", mais recente primeiro, com colunas Data, Veículo, Odômetro, Energia, Tipo, Bateria, Valor, Ponto,
 *   Situação e Ações; energia em kWh com três casas ("40,000 kWh"), tipo "Casa"/"Pública", bateria "Cheia"/"Parcial",
 *   situação "Ativa"/"Anulada" (anulada sem ações); botões "Corrigir recarga de dd/mm/aaaa" e "Anular recarga de dd/mm/aaaa";
 * - formulário "Nova recarga"/"Corrigir recarga", na ordem: Veículo (só elétricos ativos), Data, Odômetro (km),
 *   Energia (kWh), Tipo (Casa/Pública), Valor (R$) só quando Pública, Bateria cheia (checkbox) e Ponto; botão
 *   "Salvar recarga" e aviso "Recarga salva"; recarga em casa sem tarifa vigente mostra alerta sobre a tarifa doméstica;
 * - anulação com diálogo "Anular recarga?" e aviso "Recarga anulada"; conflito "alterada por outra pessoa";
 * - painel "Totais" com o grupo "Eficiência" ("10,00 km/kWh"), além de "Custo por km"; parcial mostra "Parcial" e o
 *   período coberto; sem intervalo válido, "Indisponível" sem número.
 */
test.use({ screenshot: 'off', trace: 'off', video: 'off' });
test.skip(
  process.env.GARAGEMOTOR_SHARED_TESTS !== '1',
  'Jornada real exige o runner da stack compartilhada.',
);

function brl(value: string): RegExp {
  return new RegExp(`R\\$\\s${value.replace(/\./g, '\\.')}`);
}

function dataRows(table: Locator): Locator {
  return table.getByRole('row').filter({ hasText: /\d{2}\/\d{2}\/\d{4}/ });
}

function chargeTable(page: Page): Locator {
  return page.getByRole('table', { name: 'Recargas' });
}

function chargeRow(page: Page, date: string): Locator {
  return dataRows(chargeTable(page)).filter({ hasText: date });
}

function stat(page: Page, name: string): Locator {
  return page.getByRole('region', { name: 'Totais' }).getByRole('group', { name });
}

function tariffRegion(page: Page): Locator {
  return page.getByRole('region', { name: 'Tarifa doméstica' });
}

function chargeForm(page: Page): Locator {
  return page.getByRole('form', { name: /^(Nova|Corrigir) recarga$/ });
}

function field(page: Page, label: string): Locator {
  return chargeForm(page).getByLabel(label, { exact: true });
}

async function openCharging(page: Page): Promise<void> {
  const link = page.getByRole('link', { name: 'Recargas', exact: true });
  await expect(link).toBeVisible();
  await link.click();
  await expect(page.getByRole('heading', { level: 2, name: 'Recargas' })).toBeVisible();
}

interface ChargeEntry {
  vehicle?: string;
  date?: string;
  odometer?: string;
  energy?: string;
  source?: 'Casa' | 'Pública';
  amount?: string;
  full?: boolean;
  station?: string;
}

async function fillCharge(page: Page, entry: ChargeEntry): Promise<void> {
  if (entry.vehicle) await field(page, 'Veículo').selectOption({ label: entry.vehicle });
  if (entry.date !== undefined) await field(page, 'Data').fill(entry.date);
  if (entry.odometer !== undefined) await field(page, 'Odômetro (km)').fill(entry.odometer);
  if (entry.energy !== undefined) await field(page, 'Energia (kWh)').fill(entry.energy);
  if (entry.source) await field(page, 'Tipo').selectOption({ label: entry.source });
  if (entry.amount !== undefined) await field(page, 'Valor (R$)').fill(entry.amount);
  if (entry.full !== undefined) await field(page, 'Bateria cheia').setChecked(entry.full);
  if (entry.station !== undefined) await field(page, 'Ponto').fill(entry.station);
}

async function saveCharge(page: Page): Promise<void> {
  await page.getByRole('button', { name: 'Salvar recarga' }).click();
  await expect(page.getByRole('status').filter({ hasText: 'Recarga salva' })).toBeVisible();
}

async function registerCharge(page: Page, entry: ChargeEntry): Promise<void> {
  await page.getByRole('button', { name: 'Registrar recarga' }).click();
  await expect(page.getByRole('heading', { name: 'Nova recarga' })).toBeVisible();
  await fillCharge(page, entry);
  await saveCharge(page);
}

async function registerTariff(page: Page, from: string, rate: string): Promise<void> {
  await tariffRegion(page).getByRole('button', { name: 'Nova tarifa' }).click();
  const form = page.getByRole('form', { name: 'Nova tarifa' });
  await form.getByLabel('Vigência a partir de', { exact: true }).fill(from);
  await form.getByLabel('Valor por kWh (R$)', { exact: true }).fill(rate);
  await form.getByRole('button', { name: 'Salvar tarifa' }).click();
  await expect(page.getByRole('status').filter({ hasText: 'Tarifa salva' })).toBeVisible();
}

async function expectEfficiency(
  page: Page,
  value: string,
  cost: string,
  partial: { from: string; to: string } | null,
): Promise<void> {
  await expect(stat(page, 'Eficiência')).toContainText(`${value} km/kWh`);
  await expect(stat(page, 'Custo por km')).toContainText(new RegExp(`R\\$\\s${cost}/km`));
  if (partial) {
    await expect(stat(page, 'Eficiência')).toContainText('Parcial');
    await expect(stat(page, 'Eficiência')).toContainText(partial.from);
    await expect(stat(page, 'Eficiência')).toContainText(partial.to);
  } else {
    await expect(stat(page, 'Eficiência')).not.toContainText(/parcial|indisponível/i);
  }
}

async function expectEfficiencyUnavailable(page: Page): Promise<void> {
  await expect(stat(page, 'Eficiência')).toContainText('Indisponível');
  await expect(stat(page, 'Eficiência')).not.toContainText(/\d/);
}

async function countCharges(person: Person, garageId: string): Promise<number> {
  const response = await api(person, 'GET', `/garages/${garageId}/charging-sessions`);
  expect(response.status()).toBe(200);
  return ((await response.json()) as { items: unknown[] }).items.length;
}

for (const viewport of [
  { label: 'desktop', width: 1280, height: 900 },
  { label: 'mobile', width: 390, height: 844 },
]) {
  test(`recargas ${viewport.label}: tarifa por vigência, casa e pública, eficiência, correção e anulação`, async ({
    browser,
  }, testInfo) => {
    test.setTimeout(240_000);
    const owner = await signUpAndIn(
      browser,
      { width: viewport.width, height: viewport.height },
      'Olga Recarga',
      testInfo,
    );
    try {
      const { page } = owner;
      const garageId = await createGarageByApi(owner, 'Família Elétrica');
      await createVehicleByApi(owner, garageId, 'Elétrico', 'active', 'electric');
      await createVehicleByApi(owner, garageId, 'Carro a combustão');
      await openGarage(page, 'Família Elétrica');
      await openCharging(page);

      await expect(page.getByText('Nenhuma recarga registrada')).toBeVisible();
      await expect(tariffRegion(page)).toContainText(/nenhuma tarifa/i);
      await expectEfficiencyUnavailable(page);

      // Veículo a combustão não é opção; recarga em casa sem tarifa vigente é recusada com orientação.
      await page.getByRole('button', { name: 'Registrar recarga' }).click();
      const options = await field(page, 'Veículo').evaluate((select) =>
        [...(select as HTMLSelectElement).options].map((option) => option.text.trim()),
      );
      expect(options).toContain('Elétrico');
      expect(options).not.toContain('Carro a combustão');
      await expect(field(page, 'Valor (R$)')).toHaveCount(0);
      await fillCharge(page, {
        vehicle: 'Elétrico',
        date: '01/06/2026',
        odometer: '20.000',
        energy: '40',
        source: 'Casa',
        full: true,
      });
      await page.getByRole('button', { name: 'Salvar recarga' }).click();
      await expect(page.getByRole('alert')).toContainText(/tarifa doméstica/i);
      expect(await countCharges(owner, garageId)).toBe(0);
      await page.getByRole('button', { name: 'Cancelar' }).click();

      await registerTariff(page, '01/01/2026', '0,89');
      await expect(tariffRegion(page)).toContainText(/R\$\s0,89\/kWh desde 01\/01\/2026/);

      // 40 kWh × R$ 0,89 = R$ 35,60, calculado pela tarifa vigente na data.
      await registerCharge(page, {
        vehicle: 'Elétrico',
        date: '01/06/2026',
        odometer: '20.000',
        energy: '40',
        source: 'Casa',
        full: true,
      });
      await registerCharge(page, {
        vehicle: 'Elétrico',
        date: '05/06/2026',
        odometer: '20150',
        energy: '10',
        source: 'Pública',
        amount: '25,00',
        full: false,
        station: 'Eletroposto Centro',
      });
      await expectEfficiencyUnavailable(page);
      await registerCharge(page, {
        vehicle: 'Elétrico',
        date: '10/06/2026',
        odometer: '20.400',
        energy: '30',
        source: 'Casa',
        full: true,
      });
      // 400 km com 40 kWh; (R$ 25,00 + R$ 26,70) / 400 km = R$ 0,1293/km.
      await expectEfficiency(page, '10,00', '0,1293', null);

      await registerCharge(page, {
        vehicle: 'Elétrico',
        date: '12/06/2026',
        odometer: '20.480',
        energy: '8',
        source: 'Casa',
        full: false,
      });
      await expectEfficiency(page, '10,00', '0,1293', { from: '01/06/2026', to: '10/06/2026' });

      const headers = await chargeTable(page).getByRole('columnheader').allTextContents();
      expect(headers.map((header) => header.trim())).toEqual([
        'Data',
        'Veículo',
        'Odômetro',
        'Energia',
        'Tipo',
        'Bateria',
        'Valor',
        'Ponto',
        'Situação',
        'Ações',
      ]);
      await expect(dataRows(chargeTable(page)).first()).toContainText('12/06/2026');
      const first = chargeRow(page, '01/06/2026');
      for (const cell of ['Elétrico', '20.000 km', '40,000 kWh', 'Casa', 'Cheia', 'Ativa']) {
        await expect(first).toContainText(cell);
      }
      await expect(first).toContainText(brl('35,60'));
      const publicRow = chargeRow(page, '05/06/2026');
      for (const cell of ['Pública', 'Parcial', 'Eletroposto Centro']) {
        await expect(publicRow).toContainText(cell);
      }
      await expect(publicRow).toContainText(brl('25,00'));

      // Nova vigência anterior às sessões não reprecifica nada.
      await registerTariff(page, '01/02/2026', '1,50');
      await expect(tariffRegion(page)).toContainText(/R\$\s1,50\/kWh desde 01\/02\/2026/);
      await expect(
        tariffRegion(page)
          .getByRole('list', { name: 'Histórico de tarifas' })
          .getByRole('listitem'),
      ).toHaveCount(2);
      await expect(chargeRow(page, '01/06/2026')).toContainText(brl('35,60'));
      await expect(chargeRow(page, '10/06/2026')).toContainText(brl('26,70'));

      // Correção da pública: 20 kWh por R$ 50,00 → 400 km / 50 kWh = 8,00 km/kWh.
      await chargeRow(page, '05/06/2026')
        .getByRole('button', { name: 'Corrigir recarga de 05/06/2026' })
        .click();
      await expect(page.getByRole('heading', { name: 'Corrigir recarga' })).toBeVisible();
      await expect(field(page, 'Energia (kWh)')).toHaveValue('10,000');
      await expect(field(page, 'Valor (R$)')).toHaveValue('25,00');
      await fillCharge(page, { energy: '20', amount: '50,00' });
      await saveCharge(page);
      await expect(chargeRow(page, '05/06/2026')).toContainText('20,000 kWh');
      await expectEfficiency(page, '8,00', '0,1918', { from: '01/06/2026', to: '10/06/2026' });

      // Anular a parcial aberta: cobertura completa.
      await chargeRow(page, '12/06/2026')
        .getByRole('button', { name: 'Anular recarga de 12/06/2026' })
        .click();
      const dialog = page.getByRole('dialog', { name: 'Anular recarga?' });
      await dialog.getByRole('button', { name: 'Anular' }).click();
      await expect(page.getByRole('status').filter({ hasText: 'Recarga anulada' })).toBeVisible();
      await expect(chargeRow(page, '12/06/2026')).toContainText('Anulada');
      await expect(chargeRow(page, '12/06/2026').getByRole('button')).toHaveCount(0);
      await expectEfficiency(page, '8,00', '0,1918', null);
      await expect(stat(page, 'Total no período')).toContainText(brl('112,30'));
      await expectNoHorizontalOverflow(page);
      await attachScreenshot(page, testInfo, `recargas-${viewport.label}`);

      // Em Despesas, uma despesa de combustível por recarga, sem ações próprias.
      await page.getByRole('link', { name: 'Despesas', exact: true }).click();
      const expenses = page.getByRole('table', { name: 'Despesas' });
      await expect(dataRows(expenses)).toHaveCount(4);
      const publicExpense = dataRows(expenses).filter({
        hasText: 'Recarga pública em Eletroposto Centro',
      });
      await expect(publicExpense).toContainText(brl('50,00'));
      await expect(
        publicExpense.getByRole('button').filter({ hasNotText: 'Comprovantes' }),
      ).toHaveCount(0);
      await expect(dataRows(expenses).filter({ hasText: 'Recarga em casa' })).toHaveCount(3);
      await expect(stat(page, 'Total no período')).toContainText(brl('112,30'));
      await expectNoHorizontalOverflow(page);
    } catch (error) {
      await attachFailure([owner], testInfo, `recargas-${viewport.label}`);
      throw error;
    } finally {
      await owner.close();
    }
  });
}

test('recarga repetida após queda de conexão não duplica e pública sem cobrança usa R$ 0,01', async ({
  browser,
}, testInfo) => {
  test.setTimeout(180_000);
  const owner = await signUpAndIn(
    browser,
    { width: 1280, height: 900 },
    'Paulo Reconecta',
    testInfo,
  );
  const { page } = owner;
  try {
    const garageId = await createGarageByApi(owner, 'Família Reconexão Elétrica');
    await createVehicleByApi(owner, garageId, 'Elétrico', 'active', 'electric');
    await apiResource(owner, 'POST', `/garages/${garageId}/electricity-tariffs`, {
      effectiveFrom: '2026-01-01',
      rateMinorPerKwh: 89,
    });
    await openGarage(page, 'Família Reconexão Elétrica');
    await openCharging(page);

    const keys: string[] = [];
    const recordKey = (request: Request) => {
      if (request.method() === 'POST' && request.url().endsWith('/charging-sessions')) {
        keys.push(request.headers()['idempotency-key'] ?? '');
      }
    };
    page.on('request', recordKey);
    let dropped = 0;
    await page.route('**/api/v1/garages/*/charging-sessions', async (route) => {
      if (route.request().method() !== 'POST' || dropped > 0) return route.fallback();
      dropped += 1;
      const response = await route.fetch();
      expect(response.status()).toBe(201);
      await route.abort('connectionreset');
    });
    await page.getByRole('button', { name: 'Registrar recarga' }).click();
    await fillCharge(page, {
      vehicle: 'Elétrico',
      date: '01/06/2026',
      odometer: '20000',
      energy: '45,5',
      source: 'Casa',
      full: true,
    });
    await page.getByRole('button', { name: 'Salvar recarga' }).click();
    await expect(page.getByRole('alert')).toContainText(/conexão/i);
    await page.unroute('**/api/v1/garages/*/charging-sessions');
    await saveCharge(page);
    page.off('request', recordKey);
    expect(keys).toHaveLength(2);
    expect(keys[1]).toBe(keys[0]);
    expect(await countCharges(owner, garageId)).toBe(1);
    await expect(dataRows(chargeTable(page))).toHaveCount(1);
    // 45,5 kWh × R$ 0,89 = R$ 40,495 → R$ 40,50.
    await expect(chargeRow(page, '01/06/2026')).toContainText(brl('40,50'));
    await expect(chargeRow(page, '01/06/2026')).toContainText('45,500 kWh');

    // Pública: valor zero é recusado no formulário; sem cobrança, R$ 0,01.
    await page.getByRole('button', { name: 'Registrar recarga' }).click();
    await fillCharge(page, {
      vehicle: 'Elétrico',
      date: '02/06/2026',
      odometer: '20.050',
      energy: '5',
      source: 'Pública',
      amount: '0,00',
      full: false,
    });
    await page.getByRole('button', { name: 'Salvar recarga' }).click();
    await expect(page.getByText('Informe o valor cobrado; sem cobrança, use 0,01.')).toBeVisible();
    await expect(field(page, 'Valor (R$)')).toBeFocused();
    await fillCharge(page, { amount: '0,01' });
    await saveCharge(page);
    await expect(chargeRow(page, '02/06/2026')).toContainText(brl('0,01'));
    await expect(stat(page, 'Total no período')).toContainText(brl('40,51'));
    expect(await countCharges(owner, garageId)).toBe(2);
    await attachScreenshot(page, testInfo, 'recargas-reconexao-desktop');
  } catch (error) {
    await attachFailure([owner], testInfo, 'recargas-reconexao');
    throw error;
  } finally {
    await owner.close();
  }
});

test('leitor não altera tarifa nem recargas, editor cadastra tarifa e o formulário segue a ordem por teclado', async ({
  browser,
}, testInfo) => {
  test.setTimeout(180_000);
  const size = { width: 1280, height: 900 };
  const owner = await signUpAndIn(browser, size, 'Rita Proprietária', testInfo);
  const editor = await signUpAndIn(browser, size, 'Saulo Editor', testInfo);
  const reader = await signUpAndIn(browser, size, 'Tânia Leitora', testInfo);
  const people: Person[] = [owner, editor, reader];
  try {
    const garageId = await createGarageByApi(owner, 'Família Elétrica Compartilhada');
    const ev = await createVehicleByApi(owner, garageId, 'Elétrico', 'active', 'electric');
    await addMemberByApi(owner, garageId, editor, 'editor');
    await addMemberByApi(owner, garageId, reader, 'reader');
    await apiResource(owner, 'POST', `/garages/${garageId}/electricity-tariffs`, {
      effectiveFrom: '2026-01-01',
      rateMinorPerKwh: 95,
    });
    const charge = await apiResource(owner, 'POST', `/garages/${garageId}/charging-sessions`, {
      vehicleId: ev,
      occurredOn: '2026-05-10',
      energyWh: 10_000,
      odometerKm: 1_000,
      fullAtEnd: true,
      source: 'home',
      station: null,
    });

    await openGarage(reader.page, 'Família Elétrica Compartilhada');
    await openCharging(reader.page);
    await expect(tariffRegion(reader.page)).toContainText(/R\$\s0,95\/kWh desde 01\/01\/2026/);
    await expect(
      tariffRegion(reader.page).getByRole('button', { name: 'Nova tarifa' }),
    ).toHaveCount(0);
    await expect(reader.page.getByRole('button', { name: 'Registrar recarga' })).toHaveCount(0);
    await expect(chargeRow(reader.page, '10/05/2026')).toContainText(brl('9,50'));
    await expect(chargeRow(reader.page, '10/05/2026').getByRole('button')).toHaveCount(0);

    // Editor cadastra nova vigência; conflito de versão na recarga não sobrescreve.
    await openGarage(editor.page, 'Família Elétrica Compartilhada');
    await openCharging(editor.page);
    await registerTariff(editor.page, '01/07/2026', '1,10');
    await chargeRow(editor.page, '10/05/2026')
      .getByRole('button', { name: 'Corrigir recarga de 10/05/2026' })
      .click();
    const corrected = await api(
      owner,
      'PUT',
      `/garages/${garageId}/charging-sessions/${charge.id}`,
      {
        vehicleId: ev,
        occurredOn: '2026-05-10',
        energyWh: 12_000,
        odometerKm: 1_000,
        fullAtEnd: true,
        source: 'home',
        station: null,
      },
      { version: charge.version },
    );
    expect(corrected.status()).toBe(200);
    await fillCharge(editor.page, { energy: '99' });
    await editor.page.getByRole('button', { name: 'Salvar recarga' }).click();
    await expect(editor.page.getByRole('alert')).toContainText(/alterada por outra pessoa/i);
    await expect(chargeRow(editor.page, '10/05/2026')).toContainText('12,000 kWh');
    await expect(chargeRow(editor.page, '10/05/2026')).toContainText(brl('11,40'));

    // Teclado: foco visível e ordem dos campos; Valor (R$) só aparece para recarga pública, logo depois de Tipo.
    const { page } = owner;
    await page.emulateMedia({ reducedMotion: 'reduce' });
    await openGarage(page, 'Família Elétrica Compartilhada');
    await openCharging(page);
    const register = await tabTo(page, 'Registrar recarga');
    expect(await register.evaluate((element) => getComputedStyle(element).outlineStyle)).not.toBe(
      'none',
    );
    await page.keyboard.press('Enter');
    await field(page, 'Tipo').selectOption({ label: 'Casa' });
    await field(page, 'Veículo').focus();
    for (const label of [
      'Data',
      'Odômetro (km)',
      'Energia (kWh)',
      'Tipo',
      'Bateria cheia',
      'Ponto',
    ]) {
      await page.keyboard.press('Tab');
      await expect(field(page, label)).toBeFocused();
    }
    await field(page, 'Tipo').selectOption({ label: 'Pública' });
    await field(page, 'Tipo').focus();
    await page.keyboard.press('Tab');
    await expect(field(page, 'Valor (R$)')).toBeFocused();
    await page.keyboard.press('Tab');
    await expect(field(page, 'Bateria cheia')).toBeFocused();
    await page.getByRole('button', { name: 'Cancelar' }).click();

    const voidButton = await tabTo(page, 'Anular recarga de 10/05/2026');
    await page.keyboard.press('Enter');
    await expect(page.getByRole('dialog', { name: 'Anular recarga?' })).toBeVisible();
    await page.keyboard.press('Escape');
    await expect(page.getByRole('dialog', { name: 'Anular recarga?' })).toHaveCount(0);
    await expect(voidButton).toBeFocused();
    await attachScreenshot(editor.page, testInfo, 'recargas-conflito-desktop');
  } catch (error) {
    await attachFailure(people, testInfo, 'recargas-papeis');
    throw error;
  } finally {
    for (const person of people) await person.close();
  }
});
