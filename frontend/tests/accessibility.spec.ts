import { expect, test, type Page, type TestInfo } from '../web/node_modules/@playwright/test';
import {
  apiResource,
  createGarageByApi,
  createVehicleByApi,
  expectNoHorizontalOverflow,
  signUpAndIn,
  type Person,
} from './support/people';

/**
 * T078 (FR-026, SC-007): subconjunto automatizável de WCAG 2.2 AA nas telas reais, pelo gateway HTTPS, em Firefox e
 * WebKit (Chromium pendente: ver `docs/accessibility-review.md`), 1280x800 e 390x844. Não usa axe-core (plan.md) e não certifica conformidade: as regras abaixo são
 * verificações objetivas que complementam a revisão humana registrada em `docs/accessibility-review.md`.
 *
 * Por tela: `lang`, um único h1 e níveis sem salto, ids únicos, nome acessível em controles/botões/links/imagens,
 * contraste de texto (4.5:1, ou 3:1 em texto grande) sobre fundo sólido, alvos de pelo menos 24x24 px, controles sem
 * sobreposição, foco visível e não encoberto em toda a ordem de Tab, sem rolagem horizontal e, com movimento reduzido,
 * animações e transições desligadas. Estados de erro trazem texto, não só cor ou ícone.
 */
test.skip(!process.env.GARAGEMOTOR_SHARED_TESTS, 'Executado somente pelo gateway compartilhado.');

const viewports = [
  { width: 1280, height: 800 },
  { width: 390, height: 844 },
];

interface Finding {
  rule: string;
  detail: string;
}

for (const viewport of viewports) {
  test(`telas principais atendem às verificações automatizáveis em ${viewport.width}px`, async ({
    browser,
    browserName,
  }, testInfo) => {
    test.setTimeout(240_000);
    const findings: { screen: string; finding: Finding }[] = [];
    const audit = async (page: Page, screen: string) => {
      for (const finding of await auditPage(page)) findings.push({ screen, finding });
      for (const finding of await auditKeyboard(page)) findings.push({ screen, finding });
    };

    // Entrada (sem sessão) com movimento reduzido e um erro de validação com texto.
    const guest = await browser.newContext({
      viewport,
      baseURL: 'https://localhost:7443/garagemotor/',
      reducedMotion: 'reduce',
    });
    const guestPage = await guest.newPage();
    await guestPage.goto('./');
    await expect(guestPage.getByRole('link', { name: 'GarageMotor, início' })).toBeVisible({
      timeout: 30_000,
    });
    await audit(guestPage, 'entrada');
    for (const finding of await auditReducedMotion(guestPage))
      findings.push({ screen: 'entrada', finding });
    await guestPage.getByLabel('E-mail', { exact: true }).fill('ninguem@example.invalid');
    await guestPage.getByLabel('Senha', { exact: true }).fill('senha-incorreta-para-o-teste');
    await guestPage.getByRole('button', { name: 'Entrar', exact: true }).click();
    const error = guestPage.getByRole('alert');
    await expect(error.first()).toBeVisible();
    expect((await error.first().innerText()).trim().length, 'erro com texto').toBeGreaterThan(5);
    await audit(guestPage, 'entrada com erro');
    await guest.close();

    // Telas autenticadas com dados reais criados pela API pública.
    const owner: Person = await signUpAndIn(browser, viewport, 'Pessoa Acessível', testInfo);
    try {
      const garageId = await createGarageByApi(owner, 'Família Acessível');
      const car = await createVehicleByApi(owner, garageId, 'Carro Acessível');
      await apiResource(owner, 'POST', `/garages/${garageId}/expenses`, {
        vehicleId: car,
        spentOn: '2026-05-10',
        category: 'maintenance',
        description: 'Revisão de freios',
        amountMinor: 45_000,
      });
      await apiResource(owner, 'POST', `/garages/${garageId}/fuel-records`, {
        vehicleId: car,
        occurredOn: '2026-05-12',
        odometerKm: 20_000,
        volumeMl: 40_000,
        amountMinor: 24_000,
        fuel: 'gasoline',
        fullTank: true,
        station: 'Posto Central',
        historicalReason: null,
      });

      const page = owner.page;
      const screens: [string, string, RegExp][] = [
        ['garagens', 'garagens', /Suas garagens/],
        ['garagem', `garagens/${garageId}`, /Família Acessível/],
        ['despesas', `garagens/${garageId}/despesas`, /Despesas/],
        ['abastecimentos', `garagens/${garageId}/abastecimentos`, /Abastecimentos/],
        ['recargas', `garagens/${garageId}/recargas`, /Recargas/],
        ['manutenção', `garagens/${garageId}/manutencao`, /Manutenção/],
        ['membros', `garagens/${garageId}/membros`, /Membros/],
        ['dados', `garagens/${garageId}/dados`, /Dados/],
        ['conta', 'conta', /Sua garagem está pronta|Seus códigos de recuperação/],
      ];
      for (const [screen, path, heading] of screens) {
        await page.goto(path);
        await expect(page.getByRole('heading', { name: heading }).first()).toBeVisible();
        await page.waitForLoadState('networkidle');
        await audit(page, screen);
      }

      // Busca com resultado e com consulta vazia de resultado.
      await page.goto(`garagens/${garageId}/busca`);
      const search = page.getByLabel('Termos de busca', { exact: true }).first();
      await search.fill('freios');
      await search.press('Enter');
      await expect(page.getByText('Revisão de freios').first()).toBeVisible();
      await audit(page, 'busca com resultado');
      await search.fill('inexistente-xyz');
      await search.press('Enter');
      await page.waitForLoadState('networkidle');
      await audit(page, 'busca sem resultado');
    } finally {
      await owner.close();
    }

    await testInfo.attach(`achados-${browserName}-${viewport.width}px`, {
      body: JSON.stringify(findings, null, 2),
      contentType: 'application/json',
    });
    expect(findings, summarize(findings, browserName, testInfo)).toEqual([]);
  });
}

function summarize(
  findings: { screen: string; finding: Finding }[],
  browserName: string,
  testInfo: TestInfo,
): string {
  return `${findings.length} achado(s) em ${browserName} (${testInfo.title}):\n${findings
    .slice(0, 40)
    .map(({ screen, finding }) => `- [${screen}] ${finding.rule}: ${finding.detail}`)
    .join('\n')}`;
}

/** Regras estáticas da tela atual, avaliadas no navegador. */
async function auditPage(page: Page): Promise<Finding[]> {
  await expectNoHorizontalOverflow(page);
  return page.evaluate(() => {
    const findings: { rule: string; detail: string }[] = [];
    const add = (rule: string, element: Element | null, extra = '') =>
      findings.push({ rule, detail: `${describe(element)}${extra ? ` ${extra}` : ''}` });
    function describe(element: Element | null): string {
      if (!element) return '(documento)';
      const html = element as HTMLElement;
      const text = (html.getAttribute('aria-label') ?? html.innerText ?? '')
        .trim()
        .replace(/\s+/g, ' ')
        .slice(0, 40);
      return `<${element.tagName.toLowerCase()}${html.id ? `#${html.id}` : ''}${html.className && typeof html.className === 'string' ? `.${html.className.split(' ')[0]}` : ''}> "${text}"`;
    }
    const visible = (element: Element) => {
      const style = getComputedStyle(element);
      const rect = element.getBoundingClientRect();
      return (
        style.visibility !== 'hidden' &&
        style.display !== 'none' &&
        rect.width > 0 &&
        rect.height > 0 &&
        !element.closest('[aria-hidden="true"],[hidden],[inert]')
      );
    };
    const name = (element: Element) => {
      const html = element as HTMLElement;
      const labelled = html.getAttribute('aria-labelledby');
      const fromIds = labelled
        ? labelled
            .split(/\s+/)
            .map((id) => document.getElementById(id)?.textContent ?? '')
            .join(' ')
        : '';
      const labels =
        'labels' in html
          ? Array.from((html as HTMLInputElement).labels ?? [])
              .map((label) => label.textContent ?? '')
              .join(' ')
          : '';
      const alt = Array.from(html.querySelectorAll('img[alt]'))
        .map((image) => image.getAttribute('alt'))
        .join(' ');
      return [
        html.getAttribute('aria-label'),
        fromIds,
        labels,
        html.getAttribute('title'),
        html.innerText,
        alt,
        (html as HTMLInputElement).value &&
        html.tagName === 'INPUT' &&
        ['submit', 'button'].includes((html as HTMLInputElement).type)
          ? (html as HTMLInputElement).value
          : '',
      ]
        .filter(Boolean)
        .join(' ')
        .trim();
    };

    if (!document.documentElement.lang) add('idioma da página ausente', null);

    const headings = Array.from(document.querySelectorAll('h1,h2,h3,h4,h5,h6')).filter(visible);
    const h1 = headings.filter((heading) => heading.tagName === 'H1');
    if (h1.length !== 1) add('exatamente um h1 visível', null, `(${h1.length})`);
    let previous = 0;
    for (const heading of headings) {
      const level = Number(heading.tagName[1]);
      if (previous && level > previous + 1)
        add('nível de título pulado', heading, `h${previous}->h${level}`);
      previous = level;
    }

    const ids = new Map<string, number>();
    for (const element of Array.from(document.querySelectorAll('[id]')))
      ids.set(element.id, (ids.get(element.id) ?? 0) + 1);
    for (const [id, count] of ids)
      if (count > 1) add('id duplicado', document.getElementById(id), `(${count}x)`);

    const controls = Array.from(
      document.querySelectorAll('input:not([type=hidden]),select,textarea'),
    ).filter(visible);
    for (const control of controls) if (!name(control)) add('controle sem nome acessível', control);
    const actions = Array.from(
      document.querySelectorAll(
        'button,a[href],[role=button],[role=link],[role=tab],[role=menuitem]',
      ),
    ).filter(visible);
    for (const action of actions) if (!name(action)) add('ação sem nome acessível', action);
    for (const image of Array.from(document.querySelectorAll('img')).filter(visible))
      if (!image.hasAttribute('alt')) add('imagem sem alt', image);
    for (const svg of Array.from(document.querySelectorAll('svg')).filter(visible)) {
      const decorative =
        svg.getAttribute('aria-hidden') === 'true' || svg.closest('[aria-hidden="true"]');
      const labelled =
        svg.getAttribute('aria-label') ||
        svg.querySelector('title') ||
        svg.getAttribute('aria-labelledby');
      if (
        !decorative &&
        !labelled &&
        !svg.closest('button,a,[role=img]')?.getAttribute('aria-label') &&
        !svg.parentElement?.innerText.trim()
      ) {
        add('ícone sem nome nem aria-hidden', svg);
      }
    }

    // Alvos (2.5.8): botões e controles fora de texto corrido com pelo menos 24x24 px (ou espaçamento equivalente).
    for (const target of [...actions, ...controls]) {
      const rect = target.getBoundingClientRect();
      const inline =
        target.tagName === 'A' &&
        getComputedStyle(target).display === 'inline' &&
        target.closest('p,li,td,dd');
      if (
        !inline &&
        (rect.width < 24 || rect.height < 24) &&
        !['checkbox', 'radio'].includes((target as HTMLInputElement).type)
      ) {
        add('alvo menor que 24x24', target, `${Math.round(rect.width)}x${Math.round(rect.height)}`);
      }
    }

    // Sobreposição entre controles distintos (nenhum contém o outro).
    const boxes = [...actions, ...controls].map((element) => ({
      element,
      rect: element.getBoundingClientRect(),
    }));
    for (let i = 0; i < boxes.length; i += 1) {
      for (let j = i + 1; j < boxes.length; j += 1) {
        const a = boxes[i];
        const b = boxes[j];
        if (a.element.contains(b.element) || b.element.contains(a.element)) continue;
        const overlapX = Math.min(a.rect.right, b.rect.right) - Math.max(a.rect.left, b.rect.left);
        const overlapY = Math.min(a.rect.bottom, b.rect.bottom) - Math.max(a.rect.top, b.rect.top);
        if (overlapX > 2 && overlapY > 2)
          add('controles sobrepostos', a.element, `com ${describe(b.element)}`);
      }
    }

    // Contraste do texto sobre o fundo sólido efetivo; fundos com imagem/gradiente ficam para a revisão humana.
    const parse = (value: string) => {
      const match = value.match(/rgba?\(([^)]+)\)/);
      if (!match) return null;
      const parts = match[1]
        .split(/[ ,/]+/)
        .filter(Boolean)
        .map(Number);
      return { r: parts[0], g: parts[1], b: parts[2], a: parts.length > 3 ? parts[3] : 1 };
    };
    const luminance = ({ r, g, b }: { r: number; g: number; b: number }) => {
      const channel = (value: number) => {
        const c = value / 255;
        return c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4;
      };
      return 0.2126 * channel(r) + 0.7152 * channel(g) + 0.0722 * channel(b);
    };
    const background = (element: Element): { r: number; g: number; b: number } | null => {
      for (let current: Element | null = element; current; current = current.parentElement) {
        const style = getComputedStyle(current);
        if (style.backgroundImage !== 'none') return null;
        const color = parse(style.backgroundColor);
        if (color && color.a >= 0.99) return color;
        if (color && color.a > 0) return null;
      }
      const root = parse(getComputedStyle(document.body).backgroundColor);
      return root && root.a >= 0.99 ? root : { r: 255, g: 255, b: 255 };
    };
    const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
    const seen = new Set<Element>();
    for (let node = walker.nextNode(); node; node = walker.nextNode()) {
      const element = node.parentElement;
      if (!element || seen.has(element) || !node.textContent?.trim() || !visible(element)) continue;
      seen.add(element);
      const style = getComputedStyle(element);
      const color = parse(style.color);
      const back = background(element);
      if (!color || !back || color.a < 0.99 || Number(style.opacity) < 1) continue;
      const [light, dark] = [luminance(color), luminance(back)].sort((x, y) => y - x);
      const ratio = (light + 0.05) / (dark + 0.05);
      const size = parseFloat(style.fontSize);
      const large = size >= 24 || (size >= 18.66 && Number(style.fontWeight) >= 700);
      const disabled = element.closest('[disabled],[aria-disabled="true"]');
      if (!disabled && ratio < (large ? 3 : 4.5))
        add('contraste insuficiente', element, `${ratio.toFixed(2)}:1`);
    }
    return findings;
  });
}

/** Percorre a ordem de Tab: todo foco é visível (outline, sombra ou borda) e não fica encoberto (2.4.7, 2.4.11). */
async function auditKeyboard(page: Page): Promise<Finding[]> {
  const findings: Finding[] = [];
  await page.evaluate(() => {
    (document.activeElement as HTMLElement | null)?.blur();
    window.scrollTo(0, 0);
  });
  await page
    .locator('body')
    .focus()
    .catch(() => undefined);
  const visited = new Set<string>();
  for (let step = 0; step < 80; step += 1) {
    await page.keyboard.press('Tab');
    // Espera a rolagem até o foco terminar (o WebKit rola depois do evento de foco) antes de medir.
    await page.evaluate(
      () =>
        new Promise((resolve) =>
          requestAnimationFrame(() => requestAnimationFrame(() => setTimeout(resolve, 150))),
        ),
    );
    const state = await page.evaluate(() => {
      const element = document.activeElement as HTMLElement | null;
      if (!element || element === document.body) return null;
      const key = `${element.tagName}|${element.id}|${(element.getAttribute('aria-label') ?? element.innerText ?? '').trim().slice(0, 30)}|${Math.round(element.getBoundingClientRect().top + scrollY)}`;
      const style = getComputedStyle(element);
      const indicator =
        (style.outlineStyle !== 'none' && parseFloat(style.outlineWidth) >= 1) ||
        style.boxShadow !== 'none' ||
        (element.matches(':focus-visible') && style.textDecorationLine.includes('underline'));
      const rect = element.getBoundingClientRect();
      const x = Math.min(Math.max(rect.left + rect.width / 2, 0), innerWidth - 1);
      const y = Math.min(Math.max(rect.top + Math.min(rect.height / 2, 12), 0), innerHeight - 1);
      const top = document.elementFromPoint(x, y);
      const obscured = !!top && top !== element && !element.contains(top) && !top.contains(element);
      const label = `<${element.tagName.toLowerCase()}> "${(element.getAttribute('aria-label') ?? element.innerText ?? '').trim().replace(/\s+/g, ' ').slice(0, 40)}"`;
      const cover = top
        ? `<${top.tagName.toLowerCase()}.${String((top as HTMLElement).className).split(' ')[0]}>`
        : '';
      return {
        key,
        indicator,
        obscured,
        label: obscured ? `${label} sob ${cover} (${Math.round(x)},${Math.round(y)})` : label,
      };
    });
    if (!state) continue;
    if (visited.has(state.key)) break;
    visited.add(state.key);
    if (!state.indicator)
      findings.push({ rule: 'foco sem indicador visível', detail: state.label });
    if (state.obscured) findings.push({ rule: 'foco encoberto', detail: state.label });
  }
  if (visited.size === 0)
    findings.push({ rule: 'nenhum elemento alcançável por Tab', detail: page.url() });
  return findings;
}

/** Com `prefers-reduced-motion: reduce`, nenhuma animação ou transição perceptível (> 10 ms). */
async function auditReducedMotion(page: Page): Promise<Finding[]> {
  return page.evaluate(() => {
    const findings: { rule: string; detail: string }[] = [];
    const seconds = (value: string) =>
      Math.max(
        ...value
          .split(',')
          .map((part) => (part.trim().endsWith('ms') ? parseFloat(part) / 1000 : parseFloat(part))),
      );
    for (const element of Array.from(document.querySelectorAll('*'))) {
      const style = getComputedStyle(element);
      const animated = style.animationName !== 'none' && seconds(style.animationDuration) > 0.01;
      const transition =
        seconds(style.transitionDuration) > 0.01 && style.transitionProperty !== 'none';
      if (animated || transition) {
        findings.push({
          rule: 'movimento com redução pedida',
          detail: `<${element.tagName.toLowerCase()}.${String((element as HTMLElement).className).split(' ')[0]}>`,
        });
      }
    }
    return findings.slice(0, 20);
  });
}
