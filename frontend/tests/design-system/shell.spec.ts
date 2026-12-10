import { expect, test, type Page } from '../../web/node_modules/@playwright/test';

const themeLabels = { light: 'Claro', dark: 'Escuro' } as const;

async function selectTheme(page: Page, theme: keyof typeof themeLabels): Promise<void> {
  const trigger = page.getByRole('button', { name: /^Tema:/ });
  if ((await trigger.getAttribute('aria-expanded')) !== 'true') {
    await trigger.click();
  }
  await page.getByText(themeLabels[theme], { exact: true }).click();
  await expect(page.getByRole('radio', { name: themeLabels[theme] })).toBeChecked();
}

/** Painéis densos: fundo calculado sem transparência e nenhum desfoque de fundo. */
async function translucentPanels(page: Page, selectors: string[]): Promise<string[]> {
  return page.evaluate((panelSelectors) => {
    const failures: string[] = [];
    for (const selector of panelSelectors) {
      const elements = Array.from(document.querySelectorAll<HTMLElement>(selector));
      if (elements.length === 0) {
        failures.push(`${selector}: ausente`);
      }
      for (const element of elements) {
        const style = getComputedStyle(element);
        const channels = style.backgroundColor.match(/[\d.]+/g)?.map(Number) ?? [];
        const alpha = channels.length === 4 ? channels[3] : channels.length === 3 ? 1 : 0;
        if (alpha !== 1) failures.push(`${selector}: fundo ${style.backgroundColor}`);
        if (style.backdropFilter !== 'none' && style.backdropFilter !== '') {
          failures.push(`${selector}: backdrop-filter ${style.backdropFilter}`);
        }
      }
    }
    for (const element of Array.from(document.querySelectorAll<HTMLElement>('body *'))) {
      const filter = getComputedStyle(element).backdropFilter;
      if (filter !== 'none' && filter !== '')
        failures.push(`${element.tagName}: backdrop-filter ${filter}`);
    }
    return failures;
  }, selectors);
}

for (const theme of ['light', 'dark'] as const) {
  test(`shell expõe marca, tema e conteúdo principal com painéis opacos em ${theme}`, async ({
    page,
  }) => {
    await page.goto('/');
    await selectTheme(page, theme);
    const banner = page.getByRole('banner');
    await expect(banner.getByRole('link', { name: 'GarageMotor, início' })).toBeVisible();
    await expect(banner.getByRole('button', { name: /^Tema:/ })).toBeVisible();
    await expect(page.getByRole('main')).toHaveCount(1);
    await expect(page.getByRole('main').getByRole('heading', { level: 2 })).toBeVisible();
    expect(
      await translucentPanels(page, ['body', '.topbar', '.auth-panel', '.theme-options']),
    ).toEqual([]);
  });

  test(`superfícies do design system são opacas em ${theme}`, async ({ page }) => {
    await page.goto('/__design-system__/');
    await selectTheme(page, theme);
    await page.getByRole('button', { name: 'Notificar sucesso' }).click();
    await expect(page.locator('.gm-toast-item')).toBeVisible();
    expect(
      await translucentPanels(page, ['.gm-card-surface', '.gm-toast-item', '.theme-options']),
    ).toEqual([]);
  });
}

test('status combinam ícone decorativo e texto distinto, sem depender só da cor', async ({
  page,
}) => {
  await page.goto('/__design-system__/');
  const statuses = page.locator('gm-status');
  await expect(statuses).toHaveCount(4);
  const details = await statuses.evaluateAll((elements) =>
    elements.map((element) => ({
      text: element.textContent?.trim() ?? '',
      decorativeIcon: element.querySelector('svg')?.getAttribute('aria-hidden') === 'true',
    })),
  );
  for (const detail of details) {
    expect(detail.text.length).toBeGreaterThan(0);
    expect(detail.decorativeIcon).toBe(true);
  }
  expect(new Set(details.map((detail) => detail.text)).size).toBe(details.length);
});

test('a fonte Outfit é distribuída localmente com sua licença', async ({ request }) => {
  const font = await request.get('/assets/fonts/Outfit-Variable-Latin.woff2');
  expect(font.ok()).toBe(true);
  const license = await request.get('/assets/fonts/LICENSE-Outfit-1.1.txt');
  expect(license.ok()).toBe(true);
  const text = await license.text();
  expect(text).toContain('The Outfit Project Authors');
  expect(text).toContain('SIL OPEN FONT LICENSE Version 1.1');
});
