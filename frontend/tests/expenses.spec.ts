import { expect, test, type Locator, type Page } from '../web/node_modules/@playwright/test';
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
 * T029 / US2: despesas e totais na web real pelo gateway HTTPS, sem mocks. Escrito antes da UI (T032):
 * os nomes acessíveis abaixo são o contrato de interface da implementação. O preparo usa a API pública
 * com a sessão de cada pessoa; registro, correção, anulação e filtros são feitos pela interface.
 *
 * Contrato de interface:
 * - seção "Despesas" na navegação da garagem (`/garagens/:id/despesas`);
 * - tabela "Despesas" com colunas Data, Veículo, Categoria, Descrição, Valor, Situação e Ações;
 *   datas dd/mm/aaaa, valores em BRL pt-BR, situação "Ativa" ou "Anulada" (anulada sem ações);
 * - formulário (role form) "Nova despesa"/"Corrigir despesa": Veículo (só ativos), Data, Categoria, Descrição e
 *   Valor (R$) digitado em pt-BR; botão "Salvar despesa" e aviso "Despesa salva";
 * - anulação com diálogo "Anular despesa?" e aviso "Despesa anulada";
 * - busca "Filtros de despesas" (role search) com De, Até e Veículo ("Todos os veículos"), com "Aplicar filtros" e "Limpar filtros";
 * - região "Totais" com grupos "Total no período", "Custo por km" e "Consumo", e lista
 *   "Totais por categoria"; indicador sem distância aparece como "Indisponível" com o motivo,
 *   nunca como número. Cobertura parcial exige distância e será exercitada com abastecimentos (T035).
 */
test.use({ screenshot: 'off', trace: 'off', video: 'off' });
test.skip(
  process.env.GARAGEMOTOR_SHARED_TESTS !== '1',
  'Jornada real exige o runner da stack compartilhada.',
);

/** Valor monetário pt-BR; o separador entre "R$" e o número pode ser espaço comum ou não separável. */
function brl(value: string): RegExp {
  return new RegExp(`R\\$\\s${value.replace(/\./g, '\\.')}`);
}

function expenseTable(page: Page): Locator {
  return page.getByRole('table', { name: 'Despesas' });
}

function expenseRow(page: Page, description: string): Locator {
  return expenseTable(page).getByRole('row').filter({ hasText: description });
}

function totals(page: Page): Locator {
  return page.getByRole('region', { name: 'Totais' });
}

function stat(page: Page, name: string): Locator {
  return totals(page).getByRole('group', { name });
}

function categoryTotal(page: Page, category: string): Locator {
  return totals(page)
    .getByRole('list', { name: 'Totais por categoria' })
    .getByRole('listitem')
    .filter({ hasText: category });
}

/** Formulário de registro/correção, com nome acessível dado pelo título. */
function expenseForm(page: Page): Locator {
  return page.getByRole('form', { name: /^(Nova|Corrigir) despesa$/ });
}

function field(page: Page, label: string): Locator {
  return expenseForm(page).getByLabel(label, { exact: true });
}

async function openExpenses(page: Page): Promise<void> {
  const link = page.getByRole('link', { name: 'Despesas', exact: true });
  // Falha rápida (com screenshot) se a seção não existir, em vez de esgotar o tempo do teste.
  await expect(link).toBeVisible();
  await link.click();
  await expect(page.getByRole('heading', { level: 2, name: 'Despesas' })).toBeVisible();
}

async function fillExpense(
  page: Page,
  expense: {
    vehicle?: string;
    date?: string;
    category?: string;
    description?: string;
    amount?: string;
  },
): Promise<void> {
  if (expense.vehicle) await field(page, 'Veículo').selectOption({ label: expense.vehicle });
  if (expense.date) await field(page, 'Data').fill(expense.date);
  if (expense.category) await field(page, 'Categoria').selectOption({ label: expense.category });
  if (expense.description !== undefined) await field(page, 'Descrição').fill(expense.description);
  if (expense.amount !== undefined) await field(page, 'Valor (R$)').fill(expense.amount);
}

async function registerExpense(
  page: Page,
  expense: Parameters<typeof fillExpense>[1],
): Promise<void> {
  await page.getByRole('button', { name: 'Registrar despesa' }).click();
  await expect(page.getByRole('heading', { name: 'Nova despesa' })).toBeVisible();
  await fillExpense(page, expense);
  await page.getByRole('button', { name: 'Salvar despesa' }).click();
  await expect(page.getByRole('status').filter({ hasText: 'Despesa salva' })).toBeVisible();
}

async function applyFilters(
  page: Page,
  filters: { from?: string; to?: string; vehicle?: string },
): Promise<void> {
  const form = page.getByRole('search', { name: 'Filtros de despesas' });
  await form.getByLabel('De', { exact: true }).fill(filters.from ?? '');
  await form.getByLabel('Até', { exact: true }).fill(filters.to ?? '');
  await form
    .getByLabel('Veículo', { exact: true })
    .selectOption({ label: filters.vehicle ?? 'Todos os veículos' });
  await form.getByRole('button', { name: 'Aplicar filtros' }).click();
}

async function expectIndicatorsUnavailable(page: Page): Promise<void> {
  for (const name of ['Custo por km', 'Consumo']) {
    await expect(stat(page, name)).toContainText('Indisponível');
    await expect(stat(page, name)).toContainText(/sem distância registrada/i);
    await expect(stat(page, name)).not.toContainText(/\d/);
  }
}

for (const viewport of [
  { label: 'desktop', width: 1280, height: 900 },
  { label: 'mobile', width: 390, height: 844 },
]) {
  test(`despesas ${viewport.label}: registro, tabela pt-BR, filtros, correção, anulação e totais`, async ({
    browser,
  }, testInfo) => {
    test.setTimeout(180_000);
    const owner = await signUpAndIn(
      browser,
      { width: viewport.width, height: viewport.height },
      'Dora Despesas',
      testInfo,
    );
    try {
      const { page } = owner;
      const garageId = await createGarageByApi(owner, 'Família Gastos');
      const car = await createVehicleByApi(owner, garageId, 'Carro');
      await createVehicleByApi(owner, garageId, 'Moto');
      await createVehicleByApi(owner, garageId, 'Carro antigo', 'archived');
      await openGarage(page, 'Família Gastos');
      await openExpenses(page);

      // Estado vazio: sem registros, total zero e indicadores sem número.
      await expect(page.getByText('Nenhuma despesa registrada')).toBeVisible();
      await expect(stat(page, 'Total no período')).toContainText(brl('0,00'));
      await expectIndicatorsUnavailable(page);

      // Validação no formulário, com foco no primeiro campo inválido.
      await page.getByRole('button', { name: 'Registrar despesa' }).click();
      await expect(field(page, 'Veículo')).toBeFocused();
      // Lido pelo próprio select: a resolução encadeada form > label > option com evaluateAll derruba o
      // processo de conteúdo do Firefox do runner (Page crashed), embora count() e o select funcionem.
      const vehicleOptions = await field(page, 'Veículo').evaluate((select) =>
        [...(select as HTMLSelectElement).options].map((option) => option.text),
      );
      expect(vehicleOptions.map((option) => option.trim())).not.toContain('Carro antigo');
      await fillExpense(page, {
        vehicle: 'Carro',
        date: '2026-03-15',
        category: 'Seguro',
        description: '',
        amount: '0,00',
      });
      await page.getByRole('button', { name: 'Salvar despesa' }).click();
      await expect(page.getByText('Informe a descrição.')).toBeVisible();
      await expect(page.getByText('Informe um valor maior que zero.')).toBeVisible();
      await expect(field(page, 'Descrição')).toBeFocused();
      await page.getByRole('button', { name: 'Cancelar' }).click();
      await expect(page.getByRole('button', { name: 'Registrar despesa' })).toBeFocused();

      // Registro pela interface: valor digitado em pt-BR vira centavos exatos.
      await registerExpense(page, {
        vehicle: 'Carro',
        date: '2026-03-15',
        category: 'Seguro',
        description: 'Seguro anual',
        amount: '1.234,56',
      });
      await registerExpense(page, {
        vehicle: 'Moto',
        date: '2026-04-02',
        category: 'Impostos',
        description: 'IPVA moto',
        amount: '350',
      });
      await apiResource(owner, 'POST', `/garages/${garageId}/expenses`, {
        vehicleId: car,
        spentOn: '2026-04-20',
        category: 'other',
        description: 'Lavagem',
        amountMinor: 4000,
      });
      await openExpenses(page);

      const headers = await expenseTable(page).getByRole('columnheader').allTextContents();
      expect(headers.map((header) => header.trim())).toEqual([
        'Data',
        'Veículo',
        'Categoria',
        'Descrição',
        'Valor',
        'Situação',
        'Ações',
      ]);
      const insurance = expenseRow(page, 'Seguro anual');
      for (const cell of ['15/03/2026', 'Carro', 'Seguro', 'Ativa']) {
        await expect(insurance).toContainText(cell);
      }
      await expect(insurance).toContainText(brl('1.234,56'));
      await expect(expenseRow(page, 'IPVA moto')).toContainText(brl('350,00'));
      await expect(expenseRow(page, 'IPVA moto')).toContainText('02/04/2026');
      await expect(expenseRow(page, 'Lavagem')).toContainText(brl('40,00'));
      await expect(stat(page, 'Total no período')).toContainText(brl('1.624,56'));
      await expect(categoryTotal(page, 'Seguro')).toContainText(brl('1.234,56'));
      await expect(categoryTotal(page, 'Impostos')).toContainText(brl('350,00'));
      await expect(categoryTotal(page, 'Outros')).toContainText(brl('40,00'));
      await expectIndicatorsUnavailable(page);

      // Filtros inclusivos por período e veículo refletem tabela e totais.
      await applyFilters(page, { from: '2026-04-02', to: '2026-04-20' });
      await expect(expenseRow(page, 'IPVA moto')).toBeVisible();
      await expect(expenseRow(page, 'Lavagem')).toBeVisible();
      await expect(expenseRow(page, 'Seguro anual')).toHaveCount(0);
      await expect(stat(page, 'Total no período')).toContainText(brl('390,00'));
      await applyFilters(page, { from: '2026-04-01', to: '2026-04-30', vehicle: 'Carro' });
      await expect(expenseRow(page, 'Lavagem')).toBeVisible();
      await expect(expenseRow(page, 'IPVA moto')).toHaveCount(0);
      await expect(stat(page, 'Total no período')).toContainText(brl('40,00'));
      await applyFilters(page, { from: '2025-01-01', to: '2025-01-31' });
      await expect(page.getByText('Nenhuma despesa no período')).toBeVisible();
      await expect(stat(page, 'Total no período')).toContainText(brl('0,00'));
      await page.getByRole('button', { name: 'Limpar filtros' }).click();
      await expect(
        expenseTable(page)
          .getByRole('row')
          .filter({ hasText: /\d{2}\/\d{2}\/\d{4}/ }),
      ).toHaveCount(3);

      // Correção: o formulário traz o valor em pt-BR e o total não duplica o valor anterior.
      await expenseRow(page, 'Lavagem').getByRole('button', { name: 'Corrigir Lavagem' }).click();
      await expect(page.getByRole('heading', { name: 'Corrigir despesa' })).toBeVisible();
      await expect(field(page, 'Valor (R$)')).toHaveValue('40,00');
      await fillExpense(page, { description: 'Lavagem completa', amount: '45,50' });
      await page.getByRole('button', { name: 'Salvar despesa' }).click();
      await expect(page.getByRole('status').filter({ hasText: 'Despesa salva' })).toBeVisible();
      await expect(expenseRow(page, 'Lavagem completa')).toContainText(brl('45,50'));
      await expect(stat(page, 'Total no período')).toContainText(brl('1.630,06'));

      // Anulação: confirmação, evidência mantida como "Anulada", sem ações e fora dos totais.
      await expenseRow(page, 'IPVA moto').getByRole('button', { name: 'Anular IPVA moto' }).click();
      const dialog = page.getByRole('dialog', { name: 'Anular despesa?' });
      await expect(dialog).toBeVisible();
      await dialog.getByRole('button', { name: 'Anular' }).click();
      await expect(page.getByRole('status').filter({ hasText: 'Despesa anulada' })).toBeVisible();
      const voided = expenseRow(page, 'IPVA moto');
      await expect(voided).toContainText('Anulada');
      await expect(voided).toContainText(brl('350,00'));
      await expect(voided.getByRole('button').filter({ hasNotText: 'Comprovantes' })).toHaveCount(
        0,
      );
      await expect(stat(page, 'Total no período')).toContainText(brl('1.280,06'));
      await expect(categoryTotal(page, 'Impostos')).not.toContainText(brl('350,00'));

      await expectNoHorizontalOverflow(page);
      await attachScreenshot(page, testInfo, `despesas-${viewport.label}`);
    } catch (error) {
      await attachFailure([owner], testInfo, `despesas-${viewport.label}`);
      throw error;
    } finally {
      await owner.close();
    }
  });
}

test('leitor só consulta, conflito de edição é recuperável e garagem sem veículo orienta o cadastro', async ({
  browser,
}, testInfo) => {
  test.setTimeout(180_000);
  const size = { width: 1280, height: 900 };
  const owner = await signUpAndIn(browser, size, 'Eva Proprietária', testInfo);
  const editor = await signUpAndIn(browser, size, 'Fábio Editor', testInfo);
  const reader = await signUpAndIn(browser, size, 'Gina Leitora', testInfo);
  const people: Person[] = [owner, editor, reader];
  try {
    const garageId = await createGarageByApi(owner, 'Família Compartilhada');
    const car = await createVehicleByApi(owner, garageId, 'Carro');
    await addMemberByApi(owner, garageId, editor, 'editor');
    await addMemberByApi(owner, garageId, reader, 'reader');
    const expense = await apiResource(owner, 'POST', `/garages/${garageId}/expenses`, {
      vehicleId: car,
      spentOn: '2026-05-10',
      category: 'maintenance',
      description: 'Revisão',
      amountMinor: 50000,
    });

    // Leitor: tabela e totais, sem nenhuma ação de escrita.
    await openGarage(reader.page, 'Família Compartilhada');
    await openExpenses(reader.page);
    await expect(expenseRow(reader.page, 'Revisão')).toContainText(brl('500,00'));
    await expect(stat(reader.page, 'Total no período')).toContainText(brl('500,00'));
    await expect(reader.page.getByRole('button', { name: 'Registrar despesa' })).toHaveCount(0);
    await expect(
      expenseRow(reader.page, 'Revisão').getByRole('button').filter({ hasNotText: 'Comprovantes' }),
    ).toHaveCount(0);

    // Editor abre a correção; o proprietário corrige antes; a gravação do editor é recusada sem sobrescrever.
    await openGarage(editor.page, 'Família Compartilhada');
    await openExpenses(editor.page);
    await expenseRow(editor.page, 'Revisão')
      .getByRole('button', { name: 'Corrigir Revisão' })
      .click();
    const corrected = await api(
      owner,
      'PUT',
      `/garages/${garageId}/expenses/${expense.id}`,
      {
        vehicleId: car,
        spentOn: '2026-05-10',
        category: 'maintenance',
        description: 'Revisão',
        amountMinor: 52000,
      },
      { version: expense.version },
    );
    expect(corrected.status()).toBe(200);
    await fillExpense(editor.page, { amount: '999,99' });
    await editor.page.getByRole('button', { name: 'Salvar despesa' }).click();
    await expect(editor.page.getByRole('alert')).toContainText(/alterada por outra pessoa/i);
    await expect(expenseRow(editor.page, 'Revisão')).toContainText(brl('520,00'));
    await expect(expenseRow(editor.page, 'Revisão')).not.toContainText(brl('999,99'));
    await attachScreenshot(editor.page, testInfo, 'despesas-conflito-desktop');

    // Garagem sem veículo: orientação, sem formulário de despesa.
    await createGarageByApi(owner, 'Garagem vazia');
    await openGarage(owner.page, 'Garagem vazia');
    await openExpenses(owner.page);
    await expect(owner.page.getByText('Cadastre um veículo para registrar despesas')).toBeVisible();
    await expect(owner.page.getByRole('button', { name: 'Registrar despesa' })).toHaveCount(0);
  } catch (error) {
    await attachFailure(people, testInfo, 'despesas-papeis');
    throw error;
  } finally {
    for (const person of people) await person.close();
  }
});

test('despesa por teclado: ordem dos campos, foco previsível e Escape no diálogo de anulação', async ({
  browser,
}, testInfo) => {
  test.setTimeout(120_000);
  const person = await signUpAndIn(browser, { width: 1280, height: 900 }, 'Hugo Teclado', testInfo);
  const { page } = person;
  try {
    await page.emulateMedia({ reducedMotion: 'reduce' });
    const garageId = await createGarageByApi(person, 'Garagem do teclado');
    await createVehicleByApi(person, garageId, 'Carro do teclado');
    await openGarage(page, 'Garagem do teclado');
    await openExpenses(page);

    const register = await tabTo(page, 'Registrar despesa');
    expect(await register.evaluate((element) => getComputedStyle(element).outlineStyle)).not.toBe(
      'none',
    );
    await page.keyboard.press('Enter');
    const order = ['Veículo', 'Data', 'Categoria', 'Descrição', 'Valor (R$)'];
    await expect(field(page, order[0])).toBeFocused();
    for (const label of order.slice(1)) {
      await page.keyboard.press('Tab');
      await expect(field(page, label)).toBeFocused();
    }
    await fillExpense(page, {
      vehicle: 'Carro do teclado',
      date: '2026-06-01',
      category: 'Outros',
      description: 'Estacionamento',
      amount: '12,00',
    });
    await field(page, 'Valor (R$)').focus();
    await page.keyboard.press('Tab');
    await expect(page.getByRole('button', { name: 'Salvar despesa' })).toBeFocused();
    await page.keyboard.press('Enter');
    await expect(page.getByRole('status').filter({ hasText: 'Despesa salva' })).toBeVisible();
    await expect(page.getByRole('button', { name: 'Registrar despesa' })).toBeFocused();

    const voidButton = await tabTo(page, 'Anular Estacionamento');
    await page.keyboard.press('Enter');
    await expect(page.getByRole('dialog', { name: 'Anular despesa?' })).toBeVisible();
    await page.keyboard.press('Escape');
    await expect(page.getByRole('dialog', { name: 'Anular despesa?' })).toHaveCount(0);
    await expect(voidButton).toBeFocused();
    await expect(expenseRow(page, 'Estacionamento')).toContainText('Ativa');
    await attachScreenshot(page, testInfo, 'despesas-teclado-desktop');
  } catch (error) {
    await attachFailure([person], testInfo, 'despesas-teclado');
    throw error;
  } finally {
    await person.close();
  }
});
