import type { Fuel, GarageRole, VehicleKind } from '../../core/garage-api';
import type { SelectOption } from '../../design-system';

export const roleLabels: Record<GarageRole, string> = {
  owner: 'Proprietário',
  editor: 'Editor',
  reader: 'Leitor',
};

export const roleNotices: Record<GarageRole, string> = {
  owner: 'Você é proprietário nesta garagem',
  editor: 'Você é editor nesta garagem',
  reader: 'Você é leitor nesta garagem',
};

export const kindLabels: Record<VehicleKind, string> = { car: 'Carro', motorcycle: 'Moto' };

export const fuelLabels: Record<Fuel, string> = {
  gasoline: 'Gasolina',
  ethanol: 'Etanol',
  diesel: 'Diesel',
  flex: 'Flex',
  electric: 'Elétrico',
  other: 'Outro',
};

export const memberRoleOptions: readonly SelectOption[] = [
  { value: 'editor', label: 'Editor' },
  { value: 'reader', label: 'Leitor' },
];

export const kindOptions: readonly SelectOption[] = Object.entries(kindLabels).map(
  ([value, label]) => ({
    value,
    label,
  }),
);

export const fuelOptions: readonly SelectOption[] = Object.entries(fuelLabels).map(
  ([value, label]) => ({
    value,
    label,
  }),
);

/** Fusos IANA de região mais comuns no Brasil; America/Sao_Paulo é o padrão do contrato. */
export const timezoneOptions: readonly SelectOption[] = [
  { value: 'America/Sao_Paulo', label: 'Brasília (America/Sao_Paulo)' },
  { value: 'America/Bahia', label: 'Bahia (America/Bahia)' },
  { value: 'America/Fortaleza', label: 'Fortaleza (America/Fortaleza)' },
  { value: 'America/Recife', label: 'Recife (America/Recife)' },
  { value: 'America/Belem', label: 'Belém (America/Belem)' },
  { value: 'America/Manaus', label: 'Manaus (America/Manaus)' },
  { value: 'America/Cuiaba', label: 'Cuiabá (America/Cuiaba)' },
  { value: 'America/Campo_Grande', label: 'Campo Grande (America/Campo_Grande)' },
  { value: 'America/Porto_Velho', label: 'Porto Velho (America/Porto_Velho)' },
  { value: 'America/Boa_Vista', label: 'Boa Vista (America/Boa_Vista)' },
  { value: 'America/Rio_Branco', label: 'Rio Branco (America/Rio_Branco)' },
  { value: 'America/Noronha', label: 'Fernando de Noronha (America/Noronha)' },
];

export function formatDateTime(value: string): string {
  return new Intl.DateTimeFormat('pt-BR', { dateStyle: 'short', timeStyle: 'short' }).format(
    new Date(value),
  );
}
