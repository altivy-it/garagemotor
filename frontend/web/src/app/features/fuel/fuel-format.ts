import type { SelectOption } from '../../design-system';
import type { FuelType } from '../../core/fuel-api';

/** Limites do contrato (FuelInput). */
export const maximumOdometerKm = 9_999_999;
export const maximumVolumeMl = 1_000_000;

export const fuelLabels: Record<FuelType, string> = {
  gasoline: 'Gasolina',
  ethanol: 'Etanol',
  diesel: 'Diesel',
  other: 'Outro',
};

export const fuelOptions: readonly SelectOption[] = (
  ['gasoline', 'ethanol', 'diesel', 'other'] as const
).map((value) => ({ value, label: fuelLabels[value] }));

function groupThousands(digits: string): string {
  return digits.replace(/\B(?=(\d{3})+(?!\d))/g, '.');
}

/** "100.550" a partir de km inteiros. */
export function formatOdometerInput(km: number): string {
  return groupThousands(String(Math.trunc(km)));
}

/** "100.550 km". */
export function formatOdometer(km: number): string {
  return `${formatOdometerInput(km)} km`;
}

/** Odômetro digitado em pt-BR ("100.550" ou "100550") para km inteiros; inválido → null. */
export function parseOdometer(text: string): number | null {
  const value = text.trim().replace(/\s*km$/i, '');
  if (!/^(\d{1,3}(?:\.\d{3})+|\d+)$/.test(value)) return null;
  const digits = value.replace(/\./g, '').replace(/^0+(?=\d)/, '');
  if (digits.length > 7) return null;
  return Number(digits);
}

/** "50,00" ou "20,505" a partir de mililitros: duas casas no mínimo, três quando houver mL. */
export function formatLitersInput(volumeMl: number): string {
  const digits = String(Math.trunc(volumeMl)).padStart(4, '0');
  const integer = digits.slice(0, -3).replace(/^0+(?=\d)/, '');
  const fraction = digits.slice(-3);
  return `${groupThousands(integer)},${fraction.endsWith('0') ? fraction.slice(0, 2) : fraction}`;
}

/** "50,00 L". */
export function formatLiters(volumeMl: number): string {
  return `${formatLitersInput(volumeMl)} L`;
}

/** Litros digitados em pt-BR ("40", "20,505", "1.000") para mL inteiros, até três casas; inválido → null. */
export function parseLiters(text: string): number | null {
  const value = text.trim().replace(/\s*l$/i, '');
  const match = /^(\d{1,3}(?:\.\d{3})+|\d+)(?:,(\d{1,3}))?$/.exec(value);
  if (!match) return null;
  const integer = match[1].replace(/\./g, '').replace(/^0+(?=\d)/, '');
  if (integer.length > 4) return null;
  return Number(integer) * 1000 + Number((match[2] ?? '').padEnd(3, '0'));
}
