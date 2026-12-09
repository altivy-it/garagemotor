/** Limite do contrato (ElectricChargeInput.energyWh). */
export const maximumEnergyWh = 1_000_000;

function groupThousands(digits: string): string {
  return digits.replace(/\B(?=(\d{3})+(?!\d))/g, '.');
}

/** "45,500" a partir de Wh inteiros (kWh com três casas, sem ponto flutuante). */
export function formatEnergyInput(energyWh: number): string {
  const digits = String(Math.trunc(energyWh)).padStart(4, '0');
  const integer = digits.slice(0, -3).replace(/^0+(?=\d)/, '');
  return `${groupThousands(integer)},${digits.slice(-3)}`;
}

/** "45,500 kWh". */
export function formatEnergy(energyWh: number): string {
  return `${formatEnergyInput(energyWh)} kWh`;
}

/** Energia digitada em pt-BR ("45,5", "40", "1.000") para Wh inteiros, até três casas; inválido → null. */
export function parseEnergy(text: string): number | null {
  const value = text.trim().replace(/\s*kwh$/i, '');
  const match = /^(\d{1,3}(?:\.\d{3})+|\d+)(?:,(\d{1,3}))?$/.exec(value);
  if (!match) return null;
  const integer = match[1].replace(/\./g, '').replace(/^0+(?=\d)/, '');
  if (integer.length > 4) return null;
  return Number(integer) * 1000 + Number((match[2] ?? '').padEnd(3, '0'));
}
