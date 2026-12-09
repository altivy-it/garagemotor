import { Injectable, inject } from '@angular/core';
import { ApiClient, ApiError } from './api-client';
import { Resource } from './garage-api';
import { SessionService } from './session';

export type ChargeSource = 'home' | 'public';

/** Home/PublicElectricChargeInput do contrato: Wh, km e centavos inteiros; casa não envia valor. */
export interface ElectricChargeInput {
  vehicleId: string;
  occurredOn: string;
  energyWh: number;
  odometerKm: number;
  fullAtEnd: boolean;
  source: ChargeSource;
  station: string | null;
  amountMinor?: number;
}

export type ElectricCharge = Resource<
  'electric-charge',
  Omit<ElectricChargeInput, 'amountMinor'> & {
    amountMinor: number;
    tariffRateMinorPerKwh: number | null;
    expenseId: string;
    expenseDate: string;
    state: 'active' | 'voided';
  }
>;

export interface ElectricityTariffInput {
  effectiveFrom: string;
  rateMinorPerKwh: number;
}

export type ElectricityTariff = Resource<'electricity-tariff', ElectricityTariffInput>;

/** Tipo do problem 422 de recarga em casa sem tarifa vigente (api.md). */
export const homeTariffMissing = 'urn:garagemotor:problem:home-tariff-missing';

export function isHomeTariffMissing(error: unknown): boolean {
  return (
    error instanceof ApiError && error.status === 422 && error.problem?.type === homeTariffMissing
  );
}

interface Collection<T> {
  items: T[];
  nextCursor: string | null;
}

const maximumPages = 50;
const uuidPattern = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/** Operações tipadas de recargas e tarifas (contrato v1), somente com DTOs públicos. */
@Injectable({ providedIn: 'root' })
export class ChargingApi {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);

  listCharges(garageId: string): Promise<ElectricCharge[]> {
    return this.listAll<ElectricCharge>(`/garages/${this.id(garageId)}/charging-sessions`);
  }

  listTariffs(garageId: string): Promise<ElectricityTariff[]> {
    return this.listAll<ElectricityTariff>(`/garages/${this.id(garageId)}/electricity-tariffs`);
  }

  createCharge(
    garageId: string,
    input: ElectricChargeInput,
    idempotencyKey: string,
  ): Promise<ElectricCharge> {
    return this.api.post<ElectricCharge>(`/garages/${this.id(garageId)}/charging-sessions`, input, {
      ...this.auth(),
      idempotencyKey,
    });
  }

  updateCharge(
    garageId: string,
    charge: ElectricCharge,
    input: ElectricChargeInput,
  ): Promise<ElectricCharge> {
    return this.api.put<ElectricCharge>(
      `/garages/${this.id(garageId)}/charging-sessions/${this.id(charge.id)}`,
      input,
      { ...this.auth(), version: charge.version },
    );
  }

  voidCharge(garageId: string, charge: ElectricCharge): Promise<ElectricCharge> {
    return this.api.delete<ElectricCharge>(
      `/garages/${this.id(garageId)}/charging-sessions/${this.id(charge.id)}`,
      { ...this.auth(), version: charge.version },
    );
  }

  createTariff(
    garageId: string,
    input: ElectricityTariffInput,
    idempotencyKey: string,
  ): Promise<ElectricityTariff> {
    return this.api.post<ElectricityTariff>(
      `/garages/${this.id(garageId)}/electricity-tariffs`,
      input,
      { ...this.auth(), idempotencyKey },
    );
  }

  private async listAll<T>(base: string): Promise<T[]> {
    const items: T[] = [];
    let cursor: string | null = null;
    for (let page = 0; page < maximumPages; page += 1) {
      const query = new URLSearchParams({ limit: '100' });
      if (cursor) query.set('cursor', cursor);
      const response: Collection<T> = await this.api.get<Collection<T>>(
        `${base}?${query.toString()}`,
        this.auth(),
      );
      items.push(...response.items);
      cursor = response.nextCursor;
      if (!cursor) break;
    }
    return items;
  }

  private auth(): { bearerToken?: string } {
    return { bearerToken: this.session.getBearerToken() };
  }

  private id(value: string): string {
    if (!uuidPattern.test(value)) throw new TypeError('Identificador inválido.');
    return value;
  }
}
