import { ChangeDetectorRef, Component, OnInit, inject, input, output } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ApiError } from '../../core/api-contract';
import { GarageApi, Vehicle } from '../../core/garage-api';
import {
  AuditEvent,
  SearchApi,
  type SearchPage,
  type SearchRecordKind,
  SearchResult,
} from '../../core/search-api';
import { GmButton, GmField, GmStatus } from '../../design-system';
import { formatDate } from '../expenses/money';
import { describeFailure } from '../garages/feedback';

const kindLabels: Record<SearchRecordKind, string> = {
  garage: 'Garagem',
  vehicle: 'Veículo',
  expense: 'Despesa',
  fuel: 'Abastecimento',
  maintenance: 'Manutenção',
  plan: 'Plano',
  commitment: 'Compromisso',
};

const maximumQueryLength = 200;

/** Estado de uma busca: só em memória, descartado ao sair da seção ou da sessão. */
interface SearchState<T> {
  query: string;
  submitted: string | null;
  items: T[];
  nextCursor: string | null;
  loading: boolean;
  error: string | null;
}

function emptyState<T>(): SearchState<T> {
  return { query: '', submitted: null, items: [], nextCursor: null, loading: false, error: null };
}

/**
 * Busca da garagem (US7): registros para qualquer membro ativo e auditoria somente para o owner. Mostra o tipo, o texto
 * descritivo pesquisado e a data; nunca placa, Renavam, chassi, valores ou comprovantes. Consultas e resultados ficam
 * apenas na memória desta tela.
 */
@Component({
  selector: 'gm-search-section',
  standalone: true,
  imports: [FormsModule, GmButton, GmField, GmStatus],
  template: `
    <section class="garage-section" aria-labelledby="search-title">
      <div class="section-header">
        <h2 id="search-title">Busca</h2>
      </div>

      <form
        class="panel search-form"
        role="search"
        aria-label="Pesquisar registros"
        (ngSubmit)="searchRecords()"
        novalidate
      >
        <gm-field
          label="Termos de busca"
          name="recordQuery"
          [(ngModel)]="records.query"
          [maxlength]="maximum"
          help="Nome da garagem, apelido, marca e modelo do veículo, descrições, postos e títulos. Use aspas para frases, OR para alternativas e - para excluir. Placa, Renavam, chassi, valores e comprovantes não são pesquisados."
        />
        <div class="form-actions">
          <button gm-button type="submit" [loading]="records.loading" [disabled]="records.loading">
            Pesquisar
          </button>
        </div>
      </form>

      @if (records.error) {
        <gm-status class="page-error" role="alert" tone="error" [label]="records.error" />
      }
      @if (records.loading && records.items.length === 0) {
        <p class="muted" role="status">Pesquisando…</p>
      } @else if (records.submitted !== null && !records.error) {
        <p class="muted" role="status">
          {{ countLabel(records.items.length, records.nextCursor) }}
        </p>
        @if (records.items.length === 0) {
          <p class="muted">Nenhum resultado para esta busca.</p>
        } @else {
          <ul class="search-results" aria-label="Resultados">
            @for (item of records.items; track item.attributes.recordKind + item.id) {
              <li class="search-item">
                <gm-status tone="info" [label]="kindLabel(item)" />
                <strong class="search-text">{{ item.attributes.text }}</strong>
                <span class="muted">{{ details(item) }}</span>
              </li>
            }
          </ul>
          @if (records.nextCursor) {
            <button
              gm-button
              variant="secondary"
              type="button"
              [loading]="records.loading"
              (click)="moreRecords()"
            >
              Carregar mais resultados
            </button>
          }
        }
      }

      @if (isOwner()) {
        <section class="panel search-audit" aria-labelledby="audit-title">
          <h3 id="audit-title">Auditoria</h3>
          <form
            class="search-form"
            role="search"
            aria-label="Pesquisar auditoria"
            (ngSubmit)="searchAudit()"
            novalidate
          >
            <gm-field
              label="Termos da auditoria"
              name="auditQuery"
              [(ngModel)]="audit.query"
              [maxlength]="maximum"
              help="Ações, nomes dos campos alterados, identificador do registro e ator pseudonimizado dos últimos 90 dias. Os valores alterados não são registrados."
            />
            <div class="form-actions">
              <button
                gm-button
                variant="secondary"
                type="submit"
                [loading]="audit.loading"
                [disabled]="audit.loading"
              >
                Pesquisar na auditoria
              </button>
            </div>
          </form>
          @if (audit.error) {
            <gm-status class="page-error" role="alert" tone="error" [label]="audit.error" />
          }
          @if (
            audit.submitted !== null && !audit.error && !(audit.loading && audit.items.length === 0)
          ) {
            <p class="muted" role="status">
              {{ countLabel(audit.items.length, audit.nextCursor, true) }}
            </p>
            @if (audit.items.length === 0) {
              <p class="muted">Nenhum evento para esta busca.</p>
            } @else {
              <ul class="search-results" aria-label="Eventos">
                @for (event of audit.items; track event.id) {
                  <li class="search-item">
                    <strong class="search-text">{{ event.action }}</strong>
                    <span class="muted">{{ when(event) }}</span>
                    <span class="muted">{{ fields(event) }}</span>
                    @if (event.targetId) {
                      <span class="muted search-id">Registro {{ event.targetId }}</span>
                    }
                  </li>
                }
              </ul>
              @if (audit.nextCursor) {
                <button
                  gm-button
                  variant="secondary"
                  type="button"
                  [loading]="audit.loading"
                  (click)="moreAudit()"
                >
                  Carregar mais eventos
                </button>
              }
            }
          }
        </section>
      }
    </section>
  `,
})
export class SearchSectionComponent implements OnInit {
  readonly garageId = input.required<string>();
  readonly isOwner = input(false);
  readonly failure = output<unknown>();

  protected readonly maximum = maximumQueryLength;
  protected records: SearchState<SearchResult> = emptyState();
  protected audit: SearchState<AuditEvent> = emptyState();
  private vehicles: Vehicle[] = [];
  private readonly searchApi = inject(SearchApi);
  private readonly garageApi = inject(GarageApi);
  private readonly changeDetector = inject(ChangeDetectorRef);

  async ngOnInit(): Promise<void> {
    try {
      this.vehicles = await this.garageApi.listVehicles(this.garageId());
    } catch (error: unknown) {
      this.failure.emit(error);
    }
    this.changeDetector.markForCheck();
  }

  protected kindLabel(item: SearchResult): string {
    return kindLabels[item.attributes.recordKind];
  }

  protected details(item: SearchResult): string {
    const parts: string[] = [];
    if (item.attributes.occurredOn) parts.push(formatDate(item.attributes.occurredOn));
    if (item.attributes.vehicleId && item.attributes.recordKind !== 'vehicle') {
      const vehicle = this.vehicles.find((candidate) => candidate.id === item.attributes.vehicleId);
      if (vehicle) parts.push(vehicle.attributes.label);
    }
    return parts.join(' · ');
  }

  protected when(event: AuditEvent): string {
    return new Intl.DateTimeFormat('pt-BR', { dateStyle: 'short', timeStyle: 'short' }).format(
      new Date(event.occurredUtc),
    );
  }

  protected fields(event: AuditEvent): string {
    return event.changedFields.length > 0
      ? `Campos: ${event.changedFields.join(', ')}`
      : 'Sem campos alterados';
  }

  protected countLabel(count: number, next: string | null, events = false): string {
    const noun = events
      ? count === 1
        ? 'evento'
        : 'eventos'
      : count === 1
        ? 'resultado'
        : 'resultados';
    return `${count}${next ? '+' : ''} ${noun}`;
  }

  protected searchRecords(): Promise<void> {
    return this.run(
      this.records,
      (q, cursor) => this.searchApi.records(this.garageId(), q, cursor),
      false,
    );
  }

  protected moreRecords(): Promise<void> {
    return this.run(
      this.records,
      (q, cursor) => this.searchApi.records(this.garageId(), q, cursor),
      true,
    );
  }

  protected searchAudit(): Promise<void> {
    return this.run(
      this.audit,
      (q, cursor) => this.searchApi.audit(this.garageId(), q, cursor),
      false,
    );
  }

  protected moreAudit(): Promise<void> {
    return this.run(
      this.audit,
      (q, cursor) => this.searchApi.audit(this.garageId(), q, cursor),
      true,
    );
  }

  private async run<T>(
    state: SearchState<T>,
    fetch: (q: string, cursor: string | null) => Promise<SearchPage<T>>,
    more: boolean,
  ): Promise<void> {
    const q = more ? state.submitted : state.query.trim();
    if (!q) {
      state.error = 'Digite um termo para pesquisar.';
      return;
    }
    state.error = null;
    state.loading = true;
    if (!more) {
      state.submitted = q;
      state.items = [];
      state.nextCursor = null;
    }
    this.changeDetector.markForCheck();
    try {
      const page = await fetch(q, more ? state.nextCursor : null);
      state.items = more ? [...state.items, ...page.items] : page.items;
      state.nextCursor = page.nextCursor;
    } catch (error: unknown) {
      state.error =
        error instanceof ApiError && error.status === 400
          ? 'Use palavras com letras ou números; termos muito comuns, como "de" ou "a", são ignorados.'
          : describeFailure(error);
      // A falha fica no alerta da busca; a página só trata sessão encerrada e acesso revogado.
      if (error instanceof ApiError && (error.kind === 'session' || error.status === 404)) {
        this.failure.emit(error);
      }
    } finally {
      state.loading = false;
      this.changeDetector.markForCheck();
    }
  }
}
