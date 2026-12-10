import { Injectable, inject } from '@angular/core';
import { ApiClient } from './api-client';
import { Resource } from './garage-api';
import { SessionService } from './session';

export type ExpenseCategory = 'fuel' | 'maintenance' | 'insurance' | 'tax' | 'other';
export type ExpenseOrigin = 'manual' | 'fuel' | 'electric_charge' | 'maintenance';

/** ExpenseInput do contrato: centavos inteiros e data ISO (aaaa-mm-dd). */
export interface ExpenseInput {
  vehicleId: string;
  spentOn: string;
  category: ExpenseCategory;
  description: string;
  amountMinor: number;
}

export type Expense = Resource<
  'expense',
  ExpenseInput & {
    currency: 'BRL';
    origin: ExpenseOrigin;
    originId: string | null;
    state: 'active' | 'voided';
  }
>;

export interface Summary {
  totalMinor: number;
  byCategory: Partial<Record<ExpenseCategory, number>>;
  coverage: 'complete' | 'partial' | 'unavailable';
  consumptionKmPerLiter: string | null;
  efficiencyKmPerKwh: string | null;
  costPerKm: string | null;
  coveredFrom: string | null;
  coveredTo: string | null;
  distanceKm: number | null;
  coveredExpenseMinor: number | null;
}

/** Filtros inclusivos de listExpenses/getSummary; datas ISO. */
export interface ExpenseFilter {
  from: string | null;
  to: string | null;
  vehicleId: string | null;
}

interface Collection<T> {
  items: T[];
  nextCursor: string | null;
}

const maximumPages = 50;
const uuidPattern = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const isoDatePattern = /^\d{4}-\d{2}-\d{2}$/;

/** Operações tipadas de despesas e resumo (contrato v1): somente DTOs públicos, sem fonte paralela. */
@Injectable({ providedIn: 'root' })
export class ExpenseApi {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);

  async listExpenses(garageId: string, filter: ExpenseFilter): Promise<Expense[]> {
    const base = `/garages/${this.id(garageId)}/expenses`;
    const items: Expense[] = [];
    let cursor: string | null = null;
    for (let page = 0; page < maximumPages; page += 1) {
      const query = this.query(filter, { limit: '100', cursor });
      const response: Collection<Expense> = await this.api.get<Collection<Expense>>(
        `${base}${query}`,
        this.auth(),
      );
      items.push(...response.items);
      cursor = response.nextCursor;
      if (!cursor) break;
    }
    return items;
  }

  getSummary(garageId: string, filter: ExpenseFilter): Promise<Summary> {
    return this.api.get<Summary>(
      `/garages/${this.id(garageId)}/summary${this.query(filter, {})}`,
      this.auth(),
    );
  }

  createExpense(garageId: string, input: ExpenseInput, idempotencyKey: string): Promise<Expense> {
    return this.api.post<Expense>(`/garages/${this.id(garageId)}/expenses`, input, {
      ...this.auth(),
      idempotencyKey,
    });
  }

  updateExpense(garageId: string, expense: Expense, input: ExpenseInput): Promise<Expense> {
    return this.api.put<Expense>(
      `/garages/${this.id(garageId)}/expenses/${this.id(expense.id)}`,
      input,
      { ...this.auth(), version: expense.version },
    );
  }

  voidExpense(garageId: string, expense: Expense): Promise<Expense> {
    return this.api.delete<Expense>(
      `/garages/${this.id(garageId)}/expenses/${this.id(expense.id)}`,
      { ...this.auth(), version: expense.version },
    );
  }

  private query(filter: ExpenseFilter, extra: Record<string, string | null>): string {
    const parameters = new URLSearchParams();
    if (filter.from && isoDatePattern.test(filter.from)) parameters.set('from', filter.from);
    if (filter.to && isoDatePattern.test(filter.to)) parameters.set('to', filter.to);
    if (filter.vehicleId) parameters.set('vehicleId', this.id(filter.vehicleId));
    for (const [name, value] of Object.entries(extra)) {
      if (value) parameters.set(name, value);
    }
    const text = parameters.toString();
    return text ? `?${text}` : '';
  }

  private auth(): { bearerToken?: string } {
    return { bearerToken: this.session.getBearerToken() };
  }

  /** Ids vêm da URL ou de recursos: somente UUID entra no path ou na query. */
  private id(value: string): string {
    if (!uuidPattern.test(value)) throw new TypeError('Identificador inválido.');
    return value;
  }
}
