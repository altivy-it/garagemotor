import { expect, test } from "../../web/node_modules/@playwright/test";
import Ajv2020 from "../../web/node_modules/ajv/dist/2020";
import addFormats from "../../web/node_modules/ajv-formats";
import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import {
  ApiError,
  assertCompatibleInstance,
  assertIdempotencyKey,
  formatDecimalPtBr,
  ifMatchHeader,
  parseDecimalString,
  parseEtagVersion,
  parseInstance,
  parseRetryAfter,
  toApiError,
} from "../../web/src/app/core/api-contract";

const contracts = resolve(
  process.cwd(),
  "../../specs/001-garagem-pessoal/contracts",
);
const validator = new Ajv2020({ strict: false });
addFormats(validator);
validator.addSchema(
  JSON.parse(readFileSync(resolve(contracts, "resources.schema.json"), "utf8")),
  "resources.schema.json",
);
validator.addSchema(
  JSON.parse(readFileSync(resolve(contracts, "openapi.json"), "utf8")),
  "openapi.json",
);
const validInstance = validator.getSchema(
  "openapi.json#/components/schemas/Instance",
)!;
const validProblem = validator.getSchema(
  "openapi.json#/components/schemas/Problem",
)!;
const problem = (status: number) => ({
  type: "about:blank",
  title: "Falha",
  status,
  traceId: "t-1",
});

test("instância exige major 1, campos fechados e major mínimo aceito pelo cliente", () => {
  const instance = parseInstance({
    name: "Casa",
    apiMajor: 1,
    minimumClientMajor: 1,
  });
  expect(validInstance(instance)).toBe(true);
  expect(assertCompatibleInstance(instance)).toEqual(instance);
  for (const invalid of [
    { name: "Casa", apiMajor: 2, minimumClientMajor: 1 },
    { name: "Casa", apiMajor: 1, minimumClientMajor: 0 },
    { name: " ", apiMajor: 1, minimumClientMajor: 1 },
    { name: "Casa", apiMajor: 1, minimumClientMajor: 1, admin: true },
    "<!doctype html>",
  ]) {
    expect(() => parseInstance(invalid)).toThrow(
      expect.objectContaining({ kind: "protocol" }),
    );
  }
  expect(() =>
    assertCompatibleInstance({
      name: "Casa",
      apiMajor: 1,
      minimumClientMajor: 2,
    }),
  ).toThrow(
    expect.objectContaining({ kind: "incompatible", recoverable: false }),
  );
});

test("erros são classificados e somente rede, 429 e indisponibilidade são recuperáveis", () => {
  const now = Date.parse("2026-12-08T12:00:00Z");
  const cases: Array<
    [number, unknown, string | null, string, boolean, number | undefined]
  > = [
    [0, null, null, "network", true, undefined],
    [429, problem(429), "30", "rate-limited", true, 30],
    [
      503,
      problem(503),
      "Tue, 08 Dec 2026 12:01:00 GMT",
      "unavailable",
      true,
      60,
    ],
    [502, "<html>", null, "unavailable", true, undefined],
    [401, problem(401), null, "session", false, undefined],
    [409, problem(409), null, "conflict", false, undefined],
    [422, problem(422), null, "problem", false, undefined],
    [422, problem(400), null, "protocol", false, undefined],
    [404, "<html>not found</html>", null, "protocol", false, undefined],
  ];
  for (const [status, body, retryAfter, kind, recoverable, delay] of cases) {
    const error = toApiError(status, body, retryAfter, now);
    expect(error).toBeInstanceOf(ApiError);
    expect({
      kind: error.kind,
      recoverable: error.recoverable,
      delay: error.retryAfterSeconds,
    }).toEqual({
      kind,
      recoverable,
      delay,
    });
  }
  expect(toApiError(422, problem(422)).traceId).toBe("t-1");
  expect(parseRetryAfter("Tue, 08 Dec 2026 11:00:00 GMT", now)).toBeUndefined();
  expect(parseRetryAfter("-5", now)).toBeUndefined();
});

test("cabeçalhos de mutação usam UUID e versão inteira entre aspas", () => {
  expect(assertIdempotencyKey("0f8fad5b-d9cb-469f-a165-70867728950e")).toBe(
    "0f8fad5b-d9cb-469f-a165-70867728950e",
  );
  expect(() => assertIdempotencyKey("repetir")).toThrow(TypeError);
  expect(ifMatchHeader(7)).toBe('"7"');
  for (const version of [0, -1, 1.5, Number.MAX_SAFE_INTEGER + 1]) {
    expect(() => ifMatchHeader(version)).toThrow(TypeError);
  }
  expect(parseEtagVersion('"12"')).toBe(12);
  for (const etag of ["12", 'W/"12"', '"0"', '"abc"', null]) {
    expect(parseEtagVersion(etag)).toBeUndefined();
  }
});

test("indicadores decimais são strings com ponto e aparecem em pt-BR sem perda de precisão", () => {
  expect(formatDecimalPtBr("12.35")).toBe("12,35");
  expect(formatDecimalPtBr("1234567.891234567890123")).toBe(
    "1.234.567,891234567890123",
  );
  expect(formatDecimalPtBr("-1000")).toBe("-1.000");
  expect(formatDecimalPtBr("-0.00")).toBe("0,00");
  expect(formatDecimalPtBr("0")).toBe("0");
  for (const invalid of [
    12.35,
    "12,35",
    "1e3",
    "+1",
    ".5",
    "5.",
    "01.0",
    "",
    " 1",
  ]) {
    expect(() => parseDecimalString(invalid)).toThrow(TypeError);
  }
});

test.describe("API real pelo gateway", () => {
  test.skip(
    process.env.GARAGEMOTOR_SHARED_TESTS !== "1",
    "Exige o runner da stack compartilhada.",
  );

  test("getInstance real atende ao schema e é compatível com este cliente", async ({
    request,
  }) => {
    const response = await request.get("api/v1/instance");
    expect(response.status()).toBe(200);
    expect(response.headers()["cache-control"]).toContain("no-store");
    const body: unknown = await response.json();
    expect(validInstance(body)).toBe(true);
    expect(assertCompatibleInstance(parseInstance(body)).apiMajor).toBe(1);
  });

  test("falha real é problem+json e vira ApiError classificado com traceId", async ({
    request,
  }) => {
    const response = await request.post("api/v1/accounts", {
      headers: { "Content-Type": "application/json" },
      data: '{"email":',
    });
    expect(response.status()).toBe(400);
    expect(response.headers()["content-type"]).toContain(
      "application/problem+json",
    );
    const body: unknown = await response.json();
    expect(validProblem(body)).toBe(true);
    const error = toApiError(response.status(), body);
    expect(error.kind).toBe("problem");
    expect(error.traceId).toMatch(/\S+/);
  });
});
