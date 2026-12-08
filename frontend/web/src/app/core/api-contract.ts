/**
 * Regras do contrato HTTP v1 sem dependência de Angular, para uso pelo ApiClient e por testes de contrato.
 * Base `/api/v1`, problem+json com traceId, ETag com versão inteira e indicadores decimais como strings.
 */

export const API_BASE_PATH = 'api/v1';
export const CLIENT_API_MAJOR = 1;
export const CLIENT_MAJOR = 1;

export interface Instance {
  name: string;
  apiMajor: 1;
  minimumClientMajor: number;
}

export interface Problem {
  type: string;
  title: string;
  status: number;
  detail?: string;
  traceId: string;
}

/** Decimal com ponto, sem notação exponencial; nunca convertido para number. */
export type DecimalString = string & { readonly __decimal: unique symbol };

export type ApiErrorKind =
  | 'network'
  | 'rate-limited'
  | 'unavailable'
  | 'session'
  | 'conflict'
  | 'problem'
  | 'incompatible'
  | 'protocol';

export class ApiError extends Error {
  constructor(
    readonly kind: ApiErrorKind,
    readonly status: number,
    readonly problem?: Problem,
    readonly retryAfterSeconds?: number,
  ) {
    super(problem?.title ?? `GarageMotor API ${kind}`);
    this.name = 'ApiError';
  }

  /** Repetir a mesma operação (mesma chave/payload) pode ter sucesso sem mudança de dados pelo usuário. */
  get recoverable(): boolean {
    return this.kind === 'network' || this.kind === 'rate-limited' || this.kind === 'unavailable';
  }

  get traceId(): string | undefined {
    return this.problem?.traceId;
  }
}

const uuidPattern = /^[0-9a-f]{8}-[0-9a-f]{4}-[1-8][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i;
const decimalPattern = /^-?(0|[1-9]\d*)(\.\d+)?$/;

export function isProblem(value: unknown, status?: number): value is Problem {
  if (typeof value !== 'object' || value === null) return false;
  const candidate = value as Record<string, unknown>;
  return (
    typeof candidate['type'] === 'string' &&
    typeof candidate['title'] === 'string' &&
    Number.isInteger(candidate['status']) &&
    (candidate['status'] as number) >= 400 &&
    (candidate['status'] as number) <= 599 &&
    (status === undefined || candidate['status'] === status) &&
    typeof candidate['traceId'] === 'string' &&
    (candidate['detail'] === undefined || typeof candidate['detail'] === 'string')
  );
}

/** Retry-After em segundos inteiros ou data HTTP; valores inválidos ou passados são ignorados. */
export function parseRetryAfter(
  value: string | null | undefined,
  now = Date.now(),
): number | undefined {
  if (!value) return undefined;
  const trimmed = value.trim();
  if (/^\d+$/.test(trimmed)) return Number(trimmed);
  const date = Date.parse(trimmed);
  if (Number.isNaN(date)) return undefined;
  const seconds = Math.ceil((date - now) / 1000);
  return seconds >= 0 ? seconds : undefined;
}

export function toApiError(
  status: number,
  body: unknown,
  retryAfter?: string | null,
  now = Date.now(),
): ApiError {
  if (status === 0) return new ApiError('network', 0);
  const problem = isProblem(body, status) ? body : undefined;
  const delay = parseRetryAfter(retryAfter, now);
  if (status === 429) return new ApiError('rate-limited', status, problem, delay);
  if (status === 502 || status === 503 || status === 504) {
    return new ApiError('unavailable', status, problem, delay);
  }
  if (!problem) return new ApiError('protocol', status);
  if (status === 401) return new ApiError('session', status, problem);
  if (status === 409) return new ApiError('conflict', status, problem);
  return new ApiError('problem', status, problem);
}

export function parseInstance(value: unknown): Instance {
  if (typeof value === 'object' && value !== null) {
    const candidate = value as Record<string, unknown>;
    const keys = Object.keys(candidate).sort().join(',');
    if (
      keys === 'apiMajor,minimumClientMajor,name' &&
      typeof candidate['name'] === 'string' &&
      candidate['name'].trim().length > 0 &&
      candidate['apiMajor'] === 1 &&
      Number.isInteger(candidate['minimumClientMajor']) &&
      (candidate['minimumClientMajor'] as number) >= 1
    ) {
      return candidate as unknown as Instance;
    }
  }
  throw new ApiError('protocol', 200);
}

/** Instância precisa do mesmo major de API e aceitar o major deste cliente; senão o cliente não escreve. */
export function assertCompatibleInstance(instance: Instance, clientMajor = CLIENT_MAJOR): Instance {
  if (instance.apiMajor !== CLIENT_API_MAJOR || instance.minimumClientMajor > clientMajor) {
    throw new ApiError('incompatible', 200);
  }
  return instance;
}

export function assertIdempotencyKey(key: string): string {
  if (!uuidPattern.test(key)) throw new TypeError('Idempotency-Key must be a UUID.');
  return key;
}

/** If-Match usa a versão inteira positiva entre aspas, igual ao ETag. */
export function ifMatchHeader(version: number): string {
  if (!Number.isSafeInteger(version) || version < 1) {
    throw new TypeError('Resource version must be a positive integer.');
  }
  return `"${version}"`;
}

export function parseEtagVersion(etag: string | null | undefined): number | undefined {
  const match = /^"([1-9]\d*)"$/.exec(etag?.trim() ?? '');
  if (!match) return undefined;
  const version = Number(match[1]);
  return Number.isSafeInteger(version) ? version : undefined;
}

export function parseDecimalString(value: unknown): DecimalString {
  if (typeof value !== 'string' || !decimalPattern.test(value)) {
    throw new TypeError('Indicator must be a decimal string with a dot separator.');
  }
  return value as DecimalString;
}

/** Apresenta o decimal em pt-BR por manipulação textual, sem perda de precisão por float. */
export function formatDecimalPtBr(value: DecimalString | string): string {
  const decimal = parseDecimalString(value);
  const negative = decimal.startsWith('-');
  const [integer, fraction] = (negative ? decimal.slice(1) : decimal).split('.');
  const grouped = integer.replace(/\B(?=(\d{3})+(?!\d))/g, '.');
  const isZero = /^0$/.test(integer) && (!fraction || /^0+$/.test(fraction));
  return `${negative && !isZero ? '-' : ''}${grouped}${fraction ? `,${fraction}` : ''}`;
}
