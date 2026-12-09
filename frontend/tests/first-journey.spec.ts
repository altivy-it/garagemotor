import { expect, test } from '../web/node_modules/@playwright/test';
import { mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { attachFailure, attachScreenshot, signUpAndIn } from './support/people';

/**
 * T033 / SC-001: jornada inicial pela interface real (gateway HTTPS, sem mocks), cronometrada a partir da
 * tela "Suas garagens" de uma conta recém-aberta: criar a garagem, cadastrar o primeiro veículo e registrar a
 * primeira despesa. A execução automatizada mede o tempo do sistema (limite inferior), não um estudo com pessoas;
 * a medição com usuário preparado continua sendo feita no roteiro de aceite.
 */
test.use({ screenshot: 'off', trace: 'off', video: 'off' });
test.skip(
  process.env.GARAGEMOTOR_SHARED_TESTS !== '1',
  'Jornada real exige o runner da stack compartilhada.',
);

const limitMs = 5 * 60 * 1000;

test('SC-001: garagem, primeiro veículo e primeira despesa em até cinco minutos', async ({
  browser,
}, testInfo) => {
  test.setTimeout(limitMs + 60_000);
  const person = await signUpAndIn(browser, { width: 390, height: 844 }, 'Íris Inicial', testInfo);
  const { page } = person;
  const marks: Record<string, number> = {};
  const started = Date.now();
  const mark = (name: string) => (marks[name] = Date.now() - started);
  try {
    await page.getByRole('button', { name: 'Criar garagem' }).click();
    await page.getByLabel('Nome da garagem').fill('Família Primeira');
    await page.getByRole('button', { name: 'Salvar garagem' }).click();
    await expect(page.getByRole('heading', { level: 1, name: 'Família Primeira' })).toBeVisible();
    mark('garagem');

    await page.getByRole('button', { name: 'Adicionar veículo' }).click();
    await page.getByLabel('Identificação').fill('Carro da família');
    await page.getByLabel('Tipo').selectOption({ label: 'Carro' });
    await page.getByLabel('Marca').fill('Fiat');
    await page.getByLabel('Modelo').fill('Argo');
    await page.getByLabel('Ano').fill('2021');
    await page.getByLabel('Combustível').selectOption({ label: 'Flex' });
    await page.getByRole('button', { name: 'Salvar veículo' }).click();
    await expect(page.getByRole('status').filter({ hasText: 'Veículo salvo' })).toBeVisible();
    mark('veiculo');

    await page.getByRole('link', { name: 'Despesas', exact: true }).click();
    await page.getByRole('button', { name: 'Registrar despesa' }).click();
    const form = page.getByRole('form', { name: 'Nova despesa' });
    // Com um único veículo ativo, ele já vem escolhido; a data sugerida é a de hoje.
    await expect(form.getByLabel('Veículo', { exact: true })).not.toHaveValue('');
    await form.getByLabel('Categoria', { exact: true }).selectOption({ label: 'Combustível' });
    await form.getByLabel('Descrição', { exact: true }).fill('Primeiro abastecimento');
    await form.getByLabel('Valor (R$)', { exact: true }).fill('250,00');
    await page.getByRole('button', { name: 'Salvar despesa' }).click();
    await expect(page.getByRole('status').filter({ hasText: 'Despesa salva' })).toBeVisible();
    await expect(
      page.getByRole('region', { name: 'Totais' }).getByRole('group', { name: 'Total no período' }),
    ).toContainText(/R\$\s250,00/);
    mark('despesa');

    const total = marks['despesa'];
    testInfo.annotations.push({
      type: 'SC-001',
      description: `garagem ${marks['garagem']} ms; veículo ${marks['veiculo']} ms; despesa ${total} ms`,
    });
    const directory = process.env.GARAGEMOTOR_EVIDENCE_DIR;
    if (directory) {
      mkdirSync(directory, { recursive: true });
      writeFileSync(join(directory, 'sc-001.json'), JSON.stringify({ limitMs, marks }, null, 2));
    }
    await attachScreenshot(page, testInfo, 'sc-001-mobile');
    expect(total).toBeLessThan(limitMs);
  } catch (error) {
    await attachFailure([person], testInfo, 'sc-001');
    throw error;
  } finally {
    await person.close();
  }
});
