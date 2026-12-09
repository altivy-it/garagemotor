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
 * T035 / US3: abastecimentos e consumo na web real pelo gateway HTTPS, sem mocks. Escrito antes da UI (T038):
 * os nomes acessíveis abaixo são o contrato de interface da implementação. O preparo usa a API pública com a
 * sessão de cada pessoa; registro, correção, anulação e repetição são feitos pela interface. A queda de conexão é
 * simulada no próprio navegador: a requisição chega ao servidor e a resposta é descartada.
 *
 * Contrato de interface:
 * - seção "Abastecimentos" na navegação da garagem (`/garagens/:id/abastecimentos`), com título de nível 2;
 * - tabela "Abastecimentos", mais recente primeiro, com colunas Data, Veículo, Odômetro, Litros, Combustível,
 *   Tanque, Valor, Posto, Situação e Ações; odômetro "100.550 km", litros com duas ou três casas ("50,00 L",
 *   "20,505 L"), combustível Gasolina/Etanol/Diesel/Outro, tanque "Cheio" ou "Parcial", situação "Ativo" ou
 *   "Anulado" (anulado sem ações); botões "Corrigir abastecimento de dd/mm/aaaa" e "Anular abastecimento de dd/mm/aaaa";
 * - formulário (role form) "Novo abastecimento"/"Corrigir abastecimento", na ordem: Veículo (só ativos e não
 *   elétricos), Data, Odômetro (km), Litros, Valor (R$), Combustível, Tanque cheio (checkbox), Posto e Justificativa;
 *   botão "Salvar abastecimento" e aviso "Abastecimento salvo";
 * - leitura fora de sequência recusada pela API: alerta "fora de sequência" e foco em Justificativa;
 * - falha de conexão: alerta sobre a conexão, formulário mantido e nova tentativa com a mesma chave de operação;
 * - versão divergente: alerta "alterado por outra pessoa", sem sobrescrever;
 * - anulação com diálogo "Anular abastecimento?" e aviso "Abastecimento anulado";
 * - região "Totais" (o mesmo painel da seção Despesas) com "Consumo" em "11,00 km/l" e "Custo por km" em
 *   "R$ 0,5455/km"; cobertura parcial mostra o número com "Parcial" e o período coberto (dd/mm/aaaa);
 *   sem intervalo válido, "Indisponível" sem nenhum número.
 */
test.use({ screenshot: 'off', trace: 'off', video: 'off' });
test.skip(
  process.env.GARAGEMOTOR_SHARED_TESTS !== '1',
  'Jornada real exige o runner da stack compartilhada.',
);

function brl(value: string): RegExp {
  return new RegExp(`R\\$\\s${value.replace(/\./g, '\\.')}`);
}

function fuelTable(page: Page): Locator {
  return page.getByRole('table', { name: 'Abastecimentos' });
}

function dataRows(table: Locator): Locator {
  return table.getByRole('row').filter({ hasText: /\d{2}\/\d{2}\/\d{4}/ });
}

function fuelRow(page: Page, date: string): Locator {
  return dataRows(fuelTable(page)).filter({ hasText: date });
}

function stat(page: Page, name: string): Locator {
  return page.getByRole('region', { name: 'Totais' }).getByRole('group', { name });
}

function fuelForm(page: Page): Locator {
  return page.getByRole('form', { name: /^(Novo|Corrigir) abastecimento$/ });
}

function field(page: Page, label: string): Locator {
  return fuelForm(page).getByLabel(label, { exact: true });
}

async function openSection(page: Page, name: 'Abastecimentos' | 'Despesas'): Promise<void> {
  const link = page.getByRole('link', { name, exact: true });
  // Falha rápida (com screenshot) se a seção não existir, em vez de esgotar o tempo do teste.
  await expect(link).toBeVisible();
  await link.click();
  await expect(page.getByRole('heading', { level: 2, name })).toBeVisible();
}

interface FuelEntry {
  vehicle?: string;
  date?: string;
  odometer?: string;
  liters?: string;
  amount?: string;
  fuel?: 'Gasolina' | 'Etanol' | 'Diesel' | 'Outro';
  full?: boolean;
  station?: string;
  reason?: string;
}

async function fillFuel(page: Page, entry: FuelEntry): Promise<void> {
  if (entry.vehicle) await field(page, 'Veículo').selectOption({ label: entry.vehicle });
  if (entry.date !== undefined) await field(page, 'Data').fill(entry.date);
  if (entry.odometer !== undefined) await field(page, 'Odômetro (km)').fill(entry.odometer);
  if (entry.liters !== undefined) await field(page, 'Litros').fill(entry.liters);
  if (entry.amount !== undefined) await field(page, 'Valor (R$)').fill(entry.amount);
  if (entry.fuel) await field(page, 'Combustível').selectOption({ label: entry.fuel });
  if (entry.full !== undefined) await field(page, 'Tanque cheio').setChecked(entry.full);
  if (entry.station !== undefined) await field(page, 'Posto').fill(entry.station);
  if (entry.reason !== undefined) await field(page, 'Justificativa').fill(entry.reason);
}

async function saveFuel(page: Page): Promise<void> {
  await page.getByRole('button', { name: 'Salvar abastecimento' }).click();
  await expect(page.getByRole('status').filter({ hasText: 'Abastecimento salvo' })).toBeVisible();
}

async function registerFuel(page: Page, entry: FuelEntry): Promise<void> {
  await page.getByRole('button', { name: 'Registrar abastecimento' }).click();
  await expect(page.getByRole('heading', { name: 'Novo abastecimento' })).toBeVisible();
  await fillFuel(page, entry);
  await saveFuel(page);
}

async function expectComplete(page: Page, consumption: string, costPerKm: string): Promise<void> {
  await expect(stat(page, 'Consumo')).toContainText(`${consumption} km/l`);
  await expect(stat(page, 'Custo por km')).toContainText(new RegExp(`R\\$\\s${costPerKm}/km`));
  for (const name of ['Consumo', 'Custo por km']) {
    await expect(stat(page, name)).not.toContainText(/parcial|indisponível/i);
  }
}

async function expectPartial(
  page: Page,
  consumption: string,
  from: string,
  to: string,
): Promise<void> {
  const group = stat(page, 'Consumo');
  await expect(group).toContainText(`${consumption} km/l`);
  await expect(group).toContainText('Parcial');
  await expect(group).toContainText(from);
  await expect(group).toContainText(to);
}

async function expectUnavailable(page: Page): Promise<void> {
  for (const name of ['Consumo', 'Custo por km']) {
    await expect(stat(page, name)).toContainText('Indisponível');
    await expect(stat(page, name)).not.toContainText(/\d/);
  }
}

async function countFuelRecords(person: Person, garageId: string): Promise<number> {
  const response = await api(person, 'GET', `/garages/${garageId}/fuel-records`);
  expect(response.status()).toBe(200);
  return ((await response.json()) as { items: unknown[] }).items.length;
}

for (const viewport of [
  { label: 'desktop', width: 1280, height: 900 },
  { label: 'mobile', width: 390, height: 844 },
]) {
  test(`abastecimentos ${viewport.label}: registro, histórico pt-BR, consumo parcial e completo, correção e anulação`, async ({
    browser,
  }, testInfo) => {
    test.setTimeout(180_000);
    const owner = await signUpAndIn(
      browser,
      { width: viewport.width, height: viewport.height },
      'Iara Abastece',
      testInfo,
    );
    try {
      const { page } = owner;
      const garageId = await createGarageByApi(owner, 'Família Consumo');
      await createVehicleByApi(owner, garageId, 'Carro');
      await createVehicleByApi(owner, garageId, 'Elétrico', 'active', 'electric');
      await createVehicleByApi(owner, garageId, 'Carro antigo', 'archived');
      await openGarage(page, 'Família Consumo');
      await openSection(page, 'Abastecimentos');

      // Estado vazio: nenhum registro e indicadores sem número.
      await expect(page.getByText('Nenhum abastecimento registrado')).toBeVisible();
      await expectUnavailable(page);

      // Validação com foco no primeiro campo inválido; veículo elétrico ou arquivado não é opção.
      await page.getByRole('button', { name: 'Registrar abastecimento' }).click();
      const options = await field(page, 'Veículo').evaluate((select) =>
        [...(select as HTMLSelectElement).options].map((option) => option.text.trim()),
      );
      expect(options).toContain('Carro');
      expect(options).not.toContain('Elétrico');
      expect(options).not.toContain('Carro antigo');
      await fillFuel(page, {
        vehicle: 'Carro',
        date: '01/02/2026',
        liters: '0',
        amount: '0,00',
      });
      await page.getByRole('button', { name: 'Salvar abastecimento' }).click();
      await expect(page.getByText('Informe o odômetro.')).toBeVisible();
      await expect(page.getByText('Informe um volume maior que zero.')).toBeVisible();
      await expect(page.getByText('Informe um valor maior que zero.')).toBeVisible();
      await expect(field(page, 'Odômetro (km)')).toBeFocused();
      await page.getByRole('button', { name: 'Cancelar' }).click();
      await expect(page.getByRole('button', { name: 'Registrar abastecimento' })).toBeFocused();

      // Primeiro tanque cheio: ainda não há intervalo.
      await registerFuel(page, {
        vehicle: 'Carro',
        date: '01/02/2026',
        odometer: '100.000',
        liters: '40',
        amount: '240,00',
        fuel: 'Gasolina',
        full: true,
        station: 'Posto Central',
      });
      await expectUnavailable(page);

      // Cenário da spec: 550 km com 50 L = 11,00 km/l; R$ 300,00 / 550 km.
      await registerFuel(page, {
        vehicle: 'Carro',
        date: '15/02/2026',
        odometer: '100550',
        liters: '50',
        amount: '300,00',
        fuel: 'Gasolina',
        full: true,
      });
      await expectComplete(page, '11,00', '0,5455');

      // Parcial sem fechamento: o número continua o do intervalo fechado, explicitamente parcial.
      await registerFuel(page, {
        vehicle: 'Carro',
        date: '01/03/2026',
        odometer: '100.750',
        liters: '20,505',
        amount: '123,00',
        fuel: 'Gasolina',
        full: false,
      });
      await expectPartial(page, '11,00', '01/02/2026', '15/02/2026');

      // Histórico: colunas fixas, mais recente primeiro, unidades e valores em pt-BR.
      const headers = await fuelTable(page).getByRole('columnheader').allTextContents();
      expect(headers.map((header) => header.trim())).toEqual([
        'Data',
        'Veículo',
        'Odômetro',
        'Litros',
        'Combustível',
        'Tanque',
        'Valor',
        'Posto',
        'Situação',
        'Ações',
      ]);
      await expect(dataRows(fuelTable(page)).first()).toContainText('01/03/2026');
      await expect(dataRows(fuelTable(page)).last()).toContainText('01/02/2026');
      const first = fuelRow(page, '01/02/2026');
      for (const cell of [
        'Carro',
        '100.000 km',
        '40,00 L',
        'Gasolina',
        'Cheio',
        'Posto Central',
        'Ativo',
      ]) {
        await expect(first).toContainText(cell);
      }
      await expect(first).toContainText(brl('240,00'));
      await expect(fuelRow(page, '01/03/2026')).toContainText('20,505 L');
      await expect(fuelRow(page, '01/03/2026')).toContainText('Parcial');
      await expect(fuelRow(page, '15/02/2026')).toContainText('100.550 km');

      // Correção: o formulário traz os valores em pt-BR e o consumo é recalculado sem duplicar.
      await fuelRow(page, '15/02/2026')
        .getByRole('button', { name: 'Corrigir abastecimento de 15/02/2026' })
        .click();
      await expect(page.getByRole('heading', { name: 'Corrigir abastecimento' })).toBeVisible();
      await expect(field(page, 'Litros')).toHaveValue('50,00');
      await expect(field(page, 'Valor (R$)')).toHaveValue('300,00');
      await expect(field(page, 'Tanque cheio')).toBeChecked();
      await fillFuel(page, { liters: '55', amount: '330,00' });
      await saveFuel(page);
      await expect(fuelRow(page, '15/02/2026')).toContainText('55,00 L');
      await expectPartial(page, '10,00', '01/02/2026', '15/02/2026');

      // Anulação: confirmação, evidência "Anulado" sem ações e cobertura volta a ser completa.
      await fuelRow(page, '01/03/2026')
        .getByRole('button', { name: 'Anular abastecimento de 01/03/2026' })
        .click();
      const dialog = page.getByRole('dialog', {
        name: 'Anular abastecimento?',
      });
      await expect(dialog).toBeVisible();
      await dialog.getByRole('button', { name: 'Anular' }).click();
      await expect(
        page.getByRole('status').filter({ hasText: 'Abastecimento anulado' }),
      ).toBeVisible();
      await expect(fuelRow(page, '01/03/2026')).toContainText('Anulado');
      await expect(fuelRow(page, '01/03/2026').getByRole('button')).toHaveCount(0);
      await expectComplete(page, '10,00', '0,6000');
      await expect(stat(page, 'Total no período')).toContainText(brl('570,00'));
      await expectNoHorizontalOverflow(page);
      await attachScreenshot(page, testInfo, `abastecimentos-${viewport.label}`);

      // Em Despesas, cada abastecimento é uma única despesa de combustível, sem ações próprias.
      await openSection(page, 'Despesas');
      const expenses = page.getByRole('table', { name: 'Despesas' });
      await expect(dataRows(expenses)).toHaveCount(3);
      const centralExpense = dataRows(expenses).filter({
        hasText: 'Abastecimento em Posto Central',
      });
      await expect(centralExpense).toContainText(brl('240,00'));
      await expect(centralExpense).toContainText('Combustível');
      await expect(
        centralExpense.getByRole('button').filter({ hasNotText: 'Comprovantes' }),
      ).toHaveCount(0);
      await expect(dataRows(expenses).filter({ hasText: '15/02/2026' })).toContainText(
        brl('330,00'),
      );
      await expect(dataRows(expenses).filter({ hasText: '01/03/2026' })).toContainText('Anulada');
      await expect(stat(page, 'Total no período')).toContainText(brl('570,00'));
      await expect(
        page
          .getByRole('region', { name: 'Totais' })
          .getByRole('list', { name: 'Totais por categoria' })
          .getByRole('listitem')
          .filter({ hasText: 'Combustível' }),
      ).toContainText(brl('570,00'));
      await expectComplete(page, '10,00', '0,6000');
      await expectNoHorizontalOverflow(page);
    } catch (error) {
      await attachFailure([owner], testInfo, `abastecimentos-${viewport.label}`);
      throw error;
    } finally {
      await owner.close();
    }
  });
}

test('repetição após queda de conexão não duplica e leitura fora de sequência pede justificativa', async ({
  browser,
}, testInfo) => {
  test.setTimeout(180_000);
  const owner = await signUpAndIn(
    browser,
    { width: 1280, height: 900 },
    'Joel Reconecta',
    testInfo,
  );
  const { page } = owner;
  try {
    const garageId = await createGarageByApi(owner, 'Família Reconexão');
    const car = await createVehicleByApi(owner, garageId, 'Carro');
    await apiResource(owner, 'POST', `/garages/${garageId}/fuel-records`, {
      vehicleId: car,
      occurredOn: '2026-02-01',
      odometerKm: 100_000,
      volumeMl: 40_000,
      amountMinor: 24_000,
      fuel: 'gasoline',
      fullTank: true,
      station: null,
      historicalReason: null,
    });
    await openGarage(page, 'Família Reconexão');
    await openSection(page, 'Abastecimentos');

    const keys: string[] = [];
    const recordKey = (request: Request) => {
      if (request.method() === 'POST' && request.url().endsWith('/fuel-records')) {
        keys.push(request.headers()['idempotency-key'] ?? '');
      }
    };
    page.on('request', recordKey);

    // A primeira gravação chega ao servidor, mas a resposta se perde.
    let dropped = 0;
    await page.route('**/api/v1/garages/*/fuel-records', async (route) => {
      if (route.request().method() !== 'POST' || dropped > 0) return route.fallback();
      dropped += 1;
      const response = await route.fetch();
      expect(response.status()).toBe(201);
      await route.abort('connectionreset');
    });
    await page.getByRole('button', { name: 'Registrar abastecimento' }).click();
    await fillFuel(page, {
      vehicle: 'Carro',
      date: '15/02/2026',
      odometer: '100550',
      liters: '50',
      amount: '300,00',
      fuel: 'Gasolina',
      full: true,
    });
    await page.getByRole('button', { name: 'Salvar abastecimento' }).click();
    await expect(page.getByRole('alert')).toContainText(/conexão/i);
    await expect(page.getByRole('status').filter({ hasText: 'Abastecimento salvo' })).toHaveCount(
      0,
    );
    await expect(field(page, 'Odômetro (km)')).toHaveValue(/100\.?550/);

    // Nova tentativa com a mesma chave: o servidor devolve o resultado anterior, sem duplicar.
    await page.unroute('**/api/v1/garages/*/fuel-records');
    await saveFuel(page);
    page.off('request', recordKey);
    expect(keys).toHaveLength(2);
    expect(keys[0]).toMatch(/^[0-9a-f-]{36}$/i);
    expect(keys[1]).toBe(keys[0]);
    expect(await countFuelRecords(owner, garageId)).toBe(2);
    await expect(dataRows(fuelTable(page))).toHaveCount(2);
    await expectComplete(page, '11,00', '0,5455');
    await expect(stat(page, 'Total no período')).toContainText(brl('540,00'));

    // Odômetro regressivo: recusado sem justificativa, com foco no campo; aceito com ela, sem virar consumo.
    await page.getByRole('button', { name: 'Registrar abastecimento' }).click();
    await fillFuel(page, {
      vehicle: 'Carro',
      date: '20/02/2026',
      odometer: '100.500',
      liters: '10',
      amount: '60,00',
      fuel: 'Gasolina',
      full: true,
    });
    await page.getByRole('button', { name: 'Salvar abastecimento' }).click();
    await expect(page.getByRole('alert')).toContainText(/fora de sequência/i);
    await expect(field(page, 'Justificativa')).toBeFocused();
    expect(await countFuelRecords(owner, garageId)).toBe(2);
    await fillFuel(page, { reason: 'Painel substituído na oficina' });
    await saveFuel(page);
    expect(await countFuelRecords(owner, garageId)).toBe(3);
    await expectPartial(page, '11,00', '01/02/2026', '15/02/2026');
    await expect(stat(page, 'Total no período')).toContainText(brl('600,00'));
    await attachScreenshot(page, testInfo, 'abastecimentos-reconexao-desktop');
  } catch (error) {
    await attachFailure([owner], testInfo, 'abastecimentos-reconexao');
    throw error;
  } finally {
    await owner.close();
  }
});

test('leitor só consulta, conflito é recuperável e o formulário segue a ordem por teclado', async ({
  browser,
}, testInfo) => {
  test.setTimeout(180_000);
  const size = { width: 1280, height: 900 };
  const owner = await signUpAndIn(browser, size, 'Lia Proprietária', testInfo);
  const editor = await signUpAndIn(browser, size, 'Mauro Editor', testInfo);
  const reader = await signUpAndIn(browser, size, 'Nina Leitora', testInfo);
  const people: Person[] = [owner, editor, reader];
  try {
    const garageId = await createGarageByApi(owner, 'Família Compartilhada');
    const car = await createVehicleByApi(owner, garageId, 'Carro');
    await addMemberByApi(owner, garageId, editor, 'editor');
    await addMemberByApi(owner, garageId, reader, 'reader');
    const input = {
      vehicleId: car,
      occurredOn: '2026-05-10',
      odometerKm: 30_000,
      volumeMl: 35_000,
      amountMinor: 21_000,
      fuel: 'ethanol',
      fullTank: true,
      station: 'Posto da Praça',
      historicalReason: null,
    };
    const record = await apiResource(owner, 'POST', `/garages/${garageId}/fuel-records`, input);

    // Leitor: histórico sem nenhuma ação de escrita.
    await openGarage(reader.page, 'Família Compartilhada');
    await openSection(reader.page, 'Abastecimentos');
    await expect(fuelRow(reader.page, '10/05/2026')).toContainText('Etanol');
    await expect(fuelRow(reader.page, '10/05/2026')).toContainText(brl('210,00'));
    await expect(reader.page.getByRole('button', { name: 'Registrar abastecimento' })).toHaveCount(
      0,
    );
    await expect(fuelRow(reader.page, '10/05/2026').getByRole('button')).toHaveCount(0);

    // Editor abre a correção; o proprietário corrige antes; a gravação do editor é recusada sem sobrescrever.
    await openGarage(editor.page, 'Família Compartilhada');
    await openSection(editor.page, 'Abastecimentos');
    await fuelRow(editor.page, '10/05/2026')
      .getByRole('button', { name: 'Corrigir abastecimento de 10/05/2026' })
      .click();
    const corrected = await api(
      owner,
      'PUT',
      `/garages/${garageId}/fuel-records/${record.id}`,
      { ...input, amountMinor: 22_000 },
      { version: record.version },
    );
    expect(corrected.status()).toBe(200);
    await fillFuel(editor.page, { amount: '999,99' });
    await editor.page.getByRole('button', { name: 'Salvar abastecimento' }).click();
    await expect(editor.page.getByRole('alert')).toContainText(/alterado por outra pessoa/i);
    await expect(fuelRow(editor.page, '10/05/2026')).toContainText(brl('220,00'));
    await expect(fuelRow(editor.page, '10/05/2026')).not.toContainText(brl('999,99'));
    await attachScreenshot(editor.page, testInfo, 'abastecimentos-conflito-desktop');

    // Teclado: foco visível, ordem dos campos e Escape no diálogo de anulação devolvendo o foco.
    const { page } = owner;
    await page.emulateMedia({ reducedMotion: 'reduce' });
    await openGarage(page, 'Família Compartilhada');
    await openSection(page, 'Abastecimentos');
    const register = await tabTo(page, 'Registrar abastecimento');
    expect(await register.evaluate((element) => getComputedStyle(element).outlineStyle)).not.toBe(
      'none',
    );
    await page.keyboard.press('Enter');
    const order = [
      'Veículo',
      'Data',
      'Odômetro (km)',
      'Litros',
      'Valor (R$)',
      'Combustível',
      'Tanque cheio',
      'Posto',
      'Justificativa',
    ];
    await expect(field(page, order[0])).toBeFocused();
    for (const label of order.slice(1)) {
      await page.keyboard.press('Tab');
      await expect(field(page, label)).toBeFocused();
    }
    await page.keyboard.press('Tab');
    await expect(page.getByRole('button', { name: 'Salvar abastecimento' })).toBeFocused();
    await page.getByRole('button', { name: 'Cancelar' }).click();

    const voidButton = await tabTo(page, 'Anular abastecimento de 10/05/2026');
    await page.keyboard.press('Enter');
    await expect(page.getByRole('dialog', { name: 'Anular abastecimento?' })).toBeVisible();
    await page.keyboard.press('Escape');
    await expect(page.getByRole('dialog', { name: 'Anular abastecimento?' })).toHaveCount(0);
    await expect(voidButton).toBeFocused();
    await expect(fuelRow(page, '10/05/2026')).toContainText('Ativo');
  } catch (error) {
    await attachFailure(people, testInfo, 'abastecimentos-papeis');
    throw error;
  } finally {
    for (const person of people) await person.close();
  }
});
