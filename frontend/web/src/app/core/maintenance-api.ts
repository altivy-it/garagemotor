import { Injectable, inject } from '@angular/core';
import { ApiClient } from './api-client';
import { Resource } from './garage-api';
import { SessionService } from './session';

export type MaintenanceKind = 'preventive' | 'corrective';
export type CommitmentKind = 'insurance' | 'licensing' | 'inspection' | 'other';

export interface MaintenanceInput {
  vehicleId: string;
  kind: MaintenanceKind;
  description: string;
  completedOn: string;
  odometerKm: number;
  amountMinor?: number;
  planId: string | null;
}

export type Maintenance = Resource<
  'maintenance',
  Omit<MaintenanceInput, 'amountMinor'> & {
    amountMinor: number | null;
    expenseId: string | null;
    expenseDate: string | null;
  }
>;

export interface ScheduleLimits {
  vehicleId: string;
  title: string;
  dueOn: string | null;
  dueKm: number | null;
  intervalMonths: number | null;
  intervalKm: number | null;
}

export interface PlanInput extends ScheduleLimits {
  state: 'active' | 'paused' | 'completed';
}

export type Plan = Resource<'plan', PlanInput>;

export interface CommitmentInput extends ScheduleLimits {
  kind: CommitmentKind;
  state: 'active' | 'completed' | 'cancelled';
}

export type Commitment = Resource<
  'commitment',
  CommitmentInput & { completedOn: string | null; completedKm: number | null }
>;

export type Reminder = Resource<
  'reminder',
  {
    referenceId: string;
    referenceKind: 'plan' | 'commitment';
    vehicleId: string;
    title: string;
    dueOn: string | null;
    dueKm: number | null;
    lastReadingOn: string | null;
    lastReadingKm: number | null;
    state: 'upcoming' | 'due' | 'completed' | 'unknown';
  }
>;

interface Collection<T> {
  items: T[];
  nextCursor: string | null;
}

const maximumPages = 50;
const uuidPattern = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/** Operações tipadas de manutenção, planos, compromissos e lembretes (contrato v1). */
@Injectable({ providedIn: 'root' })
export class MaintenanceApi {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);

  listMaintenance(garageId: string): Promise<Maintenance[]> {
    return this.listAll<Maintenance>(`/garages/${this.id(garageId)}/maintenance`);
  }

  listPlans(garageId: string): Promise<Plan[]> {
    return this.listAll<Plan>(`/garages/${this.id(garageId)}/plans`);
  }

  listCommitments(garageId: string): Promise<Commitment[]> {
    return this.listAll<Commitment>(`/garages/${this.id(garageId)}/commitments`);
  }

  async listReminders(garageId: string): Promise<Reminder[]> {
    const response = await this.api.get<Collection<Reminder>>(
      `/garages/${this.id(garageId)}/reminders`,
      this.auth(),
    );
    return response.items;
  }

  createMaintenance(garageId: string, input: MaintenanceInput, key: string): Promise<Maintenance> {
    return this.api.post<Maintenance>(`/garages/${this.id(garageId)}/maintenance`, input, {
      ...this.auth(),
      idempotencyKey: key,
    });
  }

  updateMaintenance(
    garageId: string,
    record: Maintenance,
    input: MaintenanceInput,
  ): Promise<Maintenance> {
    return this.api.put<Maintenance>(
      `/garages/${this.id(garageId)}/maintenance/${this.id(record.id)}`,
      input,
      { ...this.auth(), version: record.version },
    );
  }

  createPlan(garageId: string, input: PlanInput, key: string): Promise<Plan> {
    return this.api.post<Plan>(`/garages/${this.id(garageId)}/plans`, input, {
      ...this.auth(),
      idempotencyKey: key,
    });
  }

  updatePlan(garageId: string, plan: Plan, input: PlanInput): Promise<Plan> {
    return this.api.put<Plan>(`/garages/${this.id(garageId)}/plans/${this.id(plan.id)}`, input, {
      ...this.auth(),
      version: plan.version,
    });
  }

  createCommitment(garageId: string, input: CommitmentInput, key: string): Promise<Commitment> {
    return this.api.post<Commitment>(`/garages/${this.id(garageId)}/commitments`, input, {
      ...this.auth(),
      idempotencyKey: key,
    });
  }

  completeCommitment(
    garageId: string,
    commitment: Commitment,
    completion: { completedOn: string; odometerKm: number },
    key: string,
  ): Promise<Commitment> {
    return this.api.post<Commitment>(
      `/garages/${this.id(garageId)}/commitments/${this.id(commitment.id)}/completion`,
      completion,
      { ...this.auth(), idempotencyKey: key, version: commitment.version },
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
