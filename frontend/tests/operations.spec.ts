import { readFileSync } from "node:fs";
import { expect, test, type Page } from "../web/node_modules/@playwright/test";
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
} from "./support/people";

/**
 * T066 / US6 (parte web): exportação e exclusão da garagem na web real pelo gateway HTTPS, sem mocks de API.
 *
 * Contrato de interface:
 * - link "Dados" na navegação da garagem somente para o owner (`/garagens/:id/dados`), título de nível 2 "Dados da
 *   garagem";
 * - região "Exportar dados" com o botão "Exportar dados da garagem", estado "Preparando a exportação…" e, pronta,
 *   "Exportação pronta. Disponível até dd/mm/aaaa hh:mm." com o botão "Baixar exportação (.zip)"; falha de rede vira
 *   alerta e o botão "Tentar novamente" repete com a mesma Idempotency-Key;
 * - região "Excluir garagem" com o prazo de 30 dias e o aviso sobre cópias particulares; "Excluir garagem…" abre o
 *   diálogo "Excluir esta garagem?" que exige digitar o nome em "Nome da garagem" antes de "Excluir definitivamente";
 * - pedido aceito volta para "Suas garagens" com o aviso "Exclusão de "<nome>" solicitada..." e a garagem some para
 *   todos os membros.
 */
test.use({ screenshot: "off", trace: "off", video: "off" });
test.skip(
  process.env.GARAGEMOTOR_SHARED_TESTS !== "1",
  "Jornada real exige o runner da stack compartilhada.",
);

async function openData(page: Page): Promise<void> {
  await page.getByRole("link", { name: "Dados", exact: true }).click();
  await expect(
    page.getByRole("heading", { level: 2, name: "Dados da garagem" }),
  ).toBeVisible();
}

for (const viewport of [
  { label: "desktop", width: 1280, height: 900 },
  { label: "mobile", width: 390, height: 844 },
]) {
  test(`dados ${viewport.label}: exportação baixada e exclusão confirmada pelo nome`, async ({
    browser,
  }, testInfo) => {
    test.setTimeout(240_000);
    const owner = await signUpAndIn(
      browser,
      { width: viewport.width, height: viewport.height },
      "Olga Dona",
      testInfo,
    );
    const editor = await signUpAndIn(
      browser,
      { width: viewport.width, height: viewport.height },
      "Edu Editor",
      testInfo,
    );
    try {
      const { page } = owner;
      const name = `Família Exporta ${viewport.label}`;
      const garageId = await createGarageByApi(owner, name);
      await createGarageByApi(owner, "Garagem que fica");
      await addMemberByApi(owner, garageId, editor, "editor");
      const car = await createVehicleByApi(owner, garageId, "Carro da família");
      await apiResource(owner, "POST", `/garages/${garageId}/expenses`, {
        vehicleId: car,
        spentOn: "2026-03-15",
        category: "other",
        description: "Estacionamento exportado",
        amountMinor: 1_500,
      });

      await page.reload();
      await openGarage(page, name);
      await openData(page);
      const exportRegion = page.getByRole("region", { name: "Exportar dados" });
      await expect(exportRegion).toContainText("24 horas");
      await exportRegion
        .getByRole("button", { name: "Exportar dados da garagem" })
        .click();
      await expect(exportRegion.getByRole("status")).toContainText(
        /Exportação pronta\. Disponível até \d{2}\/\d{2}\/\d{4}/,
        {
          timeout: 90_000,
        },
      );
      const [download] = await Promise.all([
        page.waitForEvent("download"),
        exportRegion
          .getByRole("button", { name: "Baixar exportação (.zip)" })
          .click(),
      ]);
      const zip = readFileSync(await download.path());
      expect(download.suggestedFilename()).toMatch(
        /^garagemotor-exportacao-\d{4}-\d{2}-\d{2}\.zip$/,
      );
      expect(zip.subarray(0, 2).toString("latin1")).toBe("PK");
      for (const entry of [
        "manifest.json",
        "data/garage.json",
        "data/expenses.json",
      ]) {
        expect(zip.includes(Buffer.from(entry))).toBe(true);
      }

      const deletion = page.getByRole("region", { name: "Excluir garagem" });
      await expect(deletion).toContainText("30 dias");
      await expect(deletion).toContainText("Cópias particulares");
      await expectNoHorizontalOverflow(page);
      await attachScreenshot(page, testInfo, `dados-${viewport.label}`);

      await deletion.getByRole("button", { name: "Excluir garagem…" }).click();
      const dialog = page.getByRole("dialog", {
        name: "Excluir esta garagem?",
      });
      await expect(dialog).toBeVisible();
      await page.keyboard.press("Escape");
      await expect(dialog).toBeHidden();
      await expect(
        deletion.getByRole("button", { name: "Excluir garagem…" }),
      ).toBeFocused();

      await deletion.getByRole("button", { name: "Excluir garagem…" }).click();
      await dialog.getByLabel("Nome da garagem").fill("Outro nome");
      await dialog
        .getByRole("button", { name: "Excluir definitivamente" })
        .click();
      await expect(dialog.getByRole("alert")).toContainText(
        "Digite o nome exatamente",
      );
      await expect(dialog).toBeVisible();
      await dialog.getByLabel("Nome da garagem").fill(name);
      await dialog
        .getByRole("button", { name: "Excluir definitivamente" })
        .click();

      await expect(page).toHaveURL(/\/garagens$/);
      await expect(
        page
          .getByRole("status")
          .filter({ hasText: `Exclusão de "${name}" solicitada` }),
      ).toBeVisible();
      await expect(page.getByText(name, { exact: true })).toHaveCount(0);
      await expect(page.getByText("Garagem que fica")).toBeVisible();

      await editor.page.goto(`garagens/${garageId}`);
      await expect(
        editor.page.getByRole("heading", {
          level: 1,
          name: "Garagem não encontrada",
        }),
      ).toBeVisible();
    } catch (error) {
      await attachFailure([owner, editor], testInfo, `dados-${viewport.label}`);
      throw error;
    } finally {
      await owner.close();
      await editor.close();
    }
  });
}

test("editor e leitor não veem dados da garagem e queda de conexão na exportação repete a mesma chave", async ({
  browser,
}, testInfo) => {
  test.setTimeout(180_000);
  const owner = await signUpAndIn(
    browser,
    { width: 1280, height: 900 },
    "Nina Dona",
    testInfo,
  );
  const editor = await signUpAndIn(
    browser,
    { width: 1280, height: 900 },
    "Rui Editor",
    testInfo,
  );
  const reader = await signUpAndIn(
    browser,
    { width: 1280, height: 900 },
    "Bia Leitora",
    testInfo,
  );
  try {
    const garageId = await createGarageByApi(owner, "Família Papéis Dados");
    await addMemberByApi(owner, garageId, editor, "editor");
    await addMemberByApi(owner, garageId, reader, "reader");

    for (const person of [editor, reader]) {
      await person.page.reload();
      await openGarage(person.page, "Família Papéis Dados");
      await expect(
        person.page.getByRole("link", { name: "Dados", exact: true }),
      ).toHaveCount(0);
      await person.page.goto(`garagens/${garageId}/dados`);
      await expect(
        person.page.getByRole("button", { name: "Exportar dados da garagem" }),
      ).toHaveCount(0);
      await expect(
        person.page.getByRole("button", { name: "Excluir garagem…" }),
      ).toHaveCount(0);
    }

    const { page } = owner;
    await page.reload();
    await openGarage(page, "Família Papéis Dados");
    await openData(page);
    const keys: string[] = [];
    let failNext = true;
    await page.route("**/api/v1/garages/*/exports", async (route) => {
      keys.push((await route.request().headerValue("Idempotency-Key")) ?? "");
      if (failNext) {
        failNext = false;
        await route.abort("failed");
        return;
      }
      await route.continue();
    });
    const exportRegion = page.getByRole("region", { name: "Exportar dados" });
    await exportRegion
      .getByRole("button", { name: "Exportar dados da garagem" })
      .click();
    await expect(exportRegion.getByRole("alert")).toContainText(
      "não foi confirmada",
    );
    await exportRegion
      .getByRole("button", { name: "Tentar novamente" })
      .click();
    await expect(exportRegion.getByRole("status")).toContainText(
      "Exportação pronta",
      { timeout: 90_000 },
    );
    await expect(exportRegion.getByRole("alert")).toHaveCount(0);
    expect(keys).toHaveLength(2);
    expect(keys[0]).toMatch(/^[0-9a-f-]{36}$/);
    expect(keys[1]).toBe(keys[0]);
  } catch (error) {
    await attachFailure([owner, editor, reader], testInfo, "dados-papeis");
    throw error;
  } finally {
    for (const person of [owner, editor, reader]) await person.close();
  }
});
