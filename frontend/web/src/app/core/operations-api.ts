import { Injectable, inject } from '@angular/core';
import { ApiClient } from './api-client';
import { Garage, Resource } from './garage-api';
import { SessionService } from './session';

export type ExportState = 'pending' | 'running' | 'ready' | 'failed' | 'expired';

export type GarageExport = Resource<
  'export',
  { state: ExportState; createdUtc: string; expiresUtc: string; sha256: string | null }
>;

const uuidPattern = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/**
 * Operações da US6 do contrato v1: exportação familiar (owner que pediu, 24 horas) e pedido de exclusão da garagem
 * (`requestGarageDeletion`, If-Match, 202). A exportação é baixada como Blob com a sessão, sem URL pública.
 */
@Injectable({ providedIn: 'root' })
export class OperationsApi {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);

  createExport(garageId: string, idempotencyKey: string): Promise<GarageExport> {
    return this.api.post<GarageExport>(`/garages/${this.id(garageId)}/exports`, null, {
      ...this.auth(),
      idempotencyKey,
    });
  }

  getExport(garageId: string, exportId: string): Promise<GarageExport> {
    return this.api.get<GarageExport>(
      `/garages/${this.id(garageId)}/exports/${this.id(exportId)}`,
      this.auth(),
    );
  }

  downloadExport(garageId: string, exportId: string): Promise<Blob> {
    return this.api.getBlob(
      `/garages/${this.id(garageId)}/exports/${this.id(exportId)}/download`,
      this.auth(),
    );
  }

  requestDeletion(garage: Garage): Promise<void> {
    return this.api.delete<void>(`/garages/${this.id(garage.id)}`, {
      ...this.auth(),
      version: garage.version,
    });
  }

  private id(value: string): string {
    if (!uuidPattern.test(value)) throw new TypeError('Identificador inválido.');
    return value;
  }

  private auth(): { bearerToken?: string } {
    return { bearerToken: this.session.getBearerToken() };
  }
}
