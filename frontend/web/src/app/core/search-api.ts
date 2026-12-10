import { Injectable, inject } from '@angular/core';
import { ApiClient } from './api-client';
import { Resource } from './garage-api';
import { SessionService } from './session';

export type SearchRecordKind =
  'garage' | 'vehicle' | 'expense' | 'fuel' | 'maintenance' | 'plan' | 'commitment';

/** Resultado fechado: só o texto descritivo pesquisado, a data e o veículo do registro encontrado. */
export type SearchResult = Resource<
  'searchResult',
  {
    recordKind: SearchRecordKind;
    text: string;
    occurredOn: string | null;
    vehicleId: string | null;
  }
>;

export interface AuditEvent {
  id: string;
  occurredUtc: string;
  action: string;
  actorId: string;
  targetId: string | null;
  changedFields: string[];
}

export interface SearchPage<T> {
  items: T[];
  nextCursor: string | null;
}

const uuidPattern = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/**
 * Busca de registros (membros ativos) e de auditoria (owner ativo). A consulta vai só no pedido: não é guardada em
 * URL de navegação, histórico ou armazenamento do navegador.
 */
@Injectable({ providedIn: 'root' })
export class SearchApi {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);

  records(
    garageId: string,
    q: string,
    cursor: string | null = null,
  ): Promise<SearchPage<SearchResult>> {
    return this.api.get<SearchPage<SearchResult>>(
      this.path(garageId, 'search', q, cursor),
      this.auth(),
    );
  }

  audit(
    garageId: string,
    q: string,
    cursor: string | null = null,
  ): Promise<SearchPage<AuditEvent>> {
    return this.api.get<SearchPage<AuditEvent>>(
      this.path(garageId, 'audit/search', q, cursor),
      this.auth(),
    );
  }

  private path(garageId: string, operation: string, q: string, cursor: string | null): string {
    if (!uuidPattern.test(garageId)) throw new TypeError('Identificador inválido.');
    const query = new URLSearchParams({ q, limit: '20' });
    if (cursor) query.set('cursor', cursor);
    // Pontos codificados: o cliente recusa caminhos com "..", e a consulta pode conter reticências.
    return `/garages/${garageId}/${operation}?${query.toString().replace(/\./g, '%2E')}`;
  }

  private auth(): { bearerToken?: string } {
    return { bearerToken: this.session.getBearerToken() };
  }
}
