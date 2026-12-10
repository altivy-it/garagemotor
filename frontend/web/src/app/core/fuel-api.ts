import { Injectable, inject } from '@angular/core';
import { ApiClient, ApiError } from './api-client';
import { Resource } from './garage-api';
import { SessionService } from './session';

export type FuelType = 'gasoline' | 'ethanol' | 'diesel' | 'other';

/** FuelInput do contrato: km, mL e centavos inteiros; data ISO (aaaa-mm-dd). */
export interface FuelInput {
  vehicleId: string;
  occurredOn: string;
  odometerKm: number;
  volumeMl: number;
  amountMinor: number;
  fuel: FuelType;
  fullTank: boolean;
  station: string | null;
  historicalReason: string | null;
}

export type FuelRecord = Resource<
  'fuel',
  FuelInput & { expenseId: string; expenseDate: string; state: 'active' | 'voided' }
>;

/** Tipo do problem 422 de leitura de odômetro fora de sequência (api.md). */
export const odometerOutOfSequence = 'urn:garagemotor:problem:odometer-out-of-sequence';

export function isOutOfSequence(error: unknown): boolean {
  return (
    error instanceof ApiError &&
    error.status === 422 &&
    error.problem?.type === odometerOutOfSequence
  );
}

interface Collection<T> {
  items: T[];
  nextCursor: string | null;
}

const maximumPages = 50;
const uuidPattern = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/** Operações tipadas de abastecimentos (contrato v1), somente com DTOs públicos. */
@Injectable({ providedIn: 'root' })
export class FuelApi {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);

  async listFuelRecords(garageId: string): Promise<FuelRecord[]> {
    const base = `/garages/${this.id(garageId)}/fuel-records`;
    const items: FuelRecord[] = [];
    let cursor: string | null = null;
    for (let page = 0; page < maximumPages; page += 1) {
      const query = new URLSearchParams({ limit: '100' });
      if (cursor) query.set('cursor', cursor);
      const response: Collection<FuelRecord> = await this.api.get<Collection<FuelRecord>>(
        `${base}?${query.toString()}`,
        this.auth(),
      );
      items.push(...response.items);
      cursor = response.nextCursor;
      if (!cursor) break;
    }
    return items;
  }

  createFuelRecord(
    garageId: string,
    input: FuelInput,
    idempotencyKey: string,
  ): Promise<FuelRecord> {
    return this.api.post<FuelRecord>(`/garages/${this.id(garageId)}/fuel-records`, input, {
      ...this.auth(),
      idempotencyKey,
    });
  }

  updateFuelRecord(garageId: string, record: FuelRecord, input: FuelInput): Promise<FuelRecord> {
    return this.api.put<FuelRecord>(
      `/garages/${this.id(garageId)}/fuel-records/${this.id(record.id)}`,
      input,
      { ...this.auth(), version: record.version },
    );
  }

  voidFuelRecord(garageId: string, record: FuelRecord): Promise<FuelRecord> {
    return this.api.delete<FuelRecord>(
      `/garages/${this.id(garageId)}/fuel-records/${this.id(record.id)}`,
      { ...this.auth(), version: record.version },
    );
  }

  private auth(): { bearerToken?: string } {
    return { bearerToken: this.session.getBearerToken() };
  }

  /** Ids vêm da URL ou de recursos: somente UUID entra no path. */
  private id(value: string): string {
    if (!uuidPattern.test(value)) throw new TypeError('Identificador inválido.');
    return value;
  }
}
