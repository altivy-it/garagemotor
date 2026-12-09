import type { SelectOption } from '../../design-system';
import type { ExpenseCategory } from '../../core/expense-api';

/** Teto do contrato: 999.999.999.999 centavos (abaixo de Number.MAX_SAFE_INTEGER, sem perda). */
export const maximumAmountMinor = 999_999_999_999;

export const categoryLabels: Record<ExpenseCategory, string> = {
  fuel: 'Combustível',
  maintenance: 'Manutenção',
  insurance: 'Seguro',
  tax: 'Impostos',
  other: 'Outros',
};

export const categoryOrder: readonly ExpenseCategory[] = [
  'fuel',
  'maintenance',
  'insurance',
  'tax',
  'other',
];

export const categoryOptions: readonly SelectOption[] = categoryOrder.map((value) => ({
  value,
  label: categoryLabels[value],
}));

function groupThousands(digits: string): string {
  return digits.replace(/\B(?=(\d{3})+(?!\d))/g, '.');
}

/** "1.234,56" a partir de centavos inteiros, sem passar por ponto flutuante. */
export function formatAmountInput(amountMinor: number): string {
  const digits = String(Math.trunc(Math.abs(amountMinor))).padStart(3, '0');
  const integer = digits.slice(0, -2).replace(/^0+(?=\d)/, '');
  return `${amountMinor < 0 ? '-' : ''}${groupThousands(integer)},${digits.slice(-2)}`;
}

/** "R$ 1.234,56" (espaço não separável, como o Intl pt-BR). */
export function formatBrl(amountMinor: number): string {
  return `R$ ${formatAmountInput(amountMinor)}`;
}

/**
 * Valor digitado em pt-BR para centavos: "1.234,56", "1234,5", "350" ou "0,99".
 * Ponto só como separador de milhar em grupos de três; vírgula com até duas casas. Inválido → null.
 */
export function parseAmount(text: string): number | null {
  const value = text.trim().replace(/^R\$\s*/, '');
  const match = /^(\d{1,3}(?:\.\d{3})+|\d+)(?:,(\d{1,2}))?$/.exec(value);
  if (!match) return null;
  const integer = match[1].replace(/\./g, '').replace(/^0+(?=\d)/, '');
  if (integer.length > 10) return null;
  const cents = Number(integer) * 100 + Number((match[2] ?? '').padEnd(2, '0'));
  return Number.isSafeInteger(cents) ? cents : null;
}

/** "15/03/2026" a partir de "2026-03-15". */
export function formatDate(iso: string): string {
  const [year, month, day] = iso.split('-');
  return `${day}/${month}/${year}`;
}

/** Aceita dd/mm/aaaa ou aaaa-mm-dd e devolve ISO somente para datas que existem no calendário. */
export function parseDate(text: string): string | null {
  const value = text.trim();
  const local = /^(\d{2})\/(\d{2})\/(\d{4})$/.exec(value);
  const iso = /^(\d{4})-(\d{2})-(\d{2})$/.exec(value);
  const [year, month, day] = local
    ? [local[3], local[2], local[1]]
    : iso
      ? [iso[1], iso[2], iso[3]]
      : [];
  if (!year || !month || !day) return null;
  const date = new Date(Date.UTC(Number(year), Number(month) - 1, Number(day)));
  const valid =
    Number(year) >= 1 &&
    date.getUTCFullYear() === Number(year) &&
    date.getUTCMonth() === Number(month) - 1 &&
    date.getUTCDate() === Number(day);
  return valid ? `${year}-${month}-${day}` : null;
}

export function todayLocal(): string {
  const now = new Date();
  const pad = (value: number) => String(value).padStart(2, '0');
  return `${pad(now.getDate())}/${pad(now.getMonth() + 1)}/${now.getFullYear()}`;
}
