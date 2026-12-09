import {
  ChangeDetectorRef,
  Component,
  DestroyRef,
  inject,
  input,
  output,
  viewChild,
} from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ApiError } from '../../core/api-contract';
import { Garage } from '../../core/garage-api';
import { GarageExport, OperationsApi } from '../../core/operations-api';
import { newUuid } from '../../core/uuid';
import { GmButton, GmField, GmStatus } from '../../design-system';
import { ConfirmDialog } from '../garages/confirm-dialog.component';
import { describeFailure, isRecoverable } from '../garages/feedback';

const pollInterval = 2_000;

/**
 * Dados da garagem (US6), somente para o owner: exportação estruturada opcional, com download protegido de 24 horas,
 * e pedido de exclusão com confirmação explícita pelo nome da garagem. Informa o prazo máximo de 30 dias e que cópias
 * particulares fora da gestão do operador (como exportações já baixadas) não são apagadas pelo app. Falha recuperável
 * repete com a mesma chave; nada é dado como concluído antes da confirmação do servidor.
 */
@Component({
  selector: 'gm-operations-section',
  standalone: true,
  imports: [FormsModule, GmButton, GmField, GmStatus, ConfirmDialog],
  template: `
    <section class="garage-section" aria-labelledby="operations-title">
      <div class="section-header">
        <h2 id="operations-title">Dados da garagem</h2>
      </div>

      <section class="panel operations-panel" aria-labelledby="export-title">
        <h3 id="export-title">Exportar dados</h3>
        <p class="muted">
          Gera um arquivo .zip com garagem, membros, veículos, despesas, abastecimentos, recargas,
          tarifas, manutenção, planos, compromissos e comprovantes, com a soma de verificação
          (SHA-256) de cada arquivo. Não inclui senhas, sessões, códigos de recuperação, convites
          nem e-mails. O arquivo fica disponível por 24 horas.
        </p>
        @if (exportError) {
          <gm-status class="page-error" role="alert" tone="error" [label]="exportError" />
        }
        @if (current) {
          <p class="muted" role="status">{{ exportStatus(current) }}</p>
        }
        <div class="form-actions">
          @if (current?.attributes?.state === 'ready') {
            <button gm-button type="button" [loading]="downloading" (click)="download()">
              Baixar exportação (.zip)
            </button>
          }
          <button
            gm-button
            [variant]="current?.attributes?.state === 'ready' ? 'secondary' : 'primary'"
            type="button"
            [loading]="requesting || preparing"
            [disabled]="requesting || preparing"
            (click)="requestExport()"
          >
            {{ pendingKey ? 'Tentar novamente' : 'Exportar dados da garagem' }}
          </button>
        </div>
      </section>

      <section class="panel operations-panel danger-zone" aria-labelledby="delete-title">
        <h3 id="delete-title">Excluir garagem</h3>
        <p>
          A exclusão é definitiva. Ela vale para todos os membros: a garagem deixa de aparecer na
          hora e não aceita novos registros. Os dados, os comprovantes e as cópias de segurança
          gerenciadas pelo operador que contêm a garagem são eliminados em até 30 dias após o
          pedido.
        </p>
        <p class="muted">
          Cópias particulares fora da gestão do operador, como exportações já baixadas ou arquivos
          guardados por membros, não podem ser apagadas pelo app. Se quiser guardar os dados,
          exporte antes de excluir.
        </p>
        @if (deleteError) {
          <gm-status class="page-error" role="alert" tone="error" [label]="deleteError" />
        }
        <div class="form-actions">
          <button gm-button variant="danger" type="button" (click)="askDelete($event)">
            Excluir garagem…
          </button>
        </div>
      </section>

      <gm-confirm-dialog
        #deleteDialog
        title="Excluir esta garagem?"
        confirmLabel="Excluir definitivamente"
        [danger]="true"
        [closeOnConfirm]="false"
        detail="Digite o nome da garagem para confirmar. Os dados e comprovantes serão eliminados em até 30 dias, inclusive nas cópias de segurança gerenciadas."
        (confirmed)="confirmDelete()"
      >
        <gm-field
          label="Nome da garagem"
          name="confirmName"
          [(ngModel)]="confirmName"
          [error]="confirmError"
          autocomplete="off"
        />
      </gm-confirm-dialog>
    </section>
  `,
})
export class OperationsSectionComponent {
  readonly garage = input.required<Garage>();
  readonly failure = output<unknown>();
  readonly deleted = output<void>();
  /** Conflito de versão no pedido de exclusão: a página recarrega a garagem antes de nova tentativa. */
  readonly changed = output<void>();

  protected current: GarageExport | null = null;
  protected exportError: string | null = null;
  protected deleteError: string | null = null;
  protected requesting = false;
  protected preparing = false;
  protected downloading = false;
  protected deleting = false;
  protected pendingKey: string | null = null;
  protected confirmName = '';
  protected confirmError: string | null = null;

  private readonly api = inject(OperationsApi);
  private readonly changeDetector = inject(ChangeDetectorRef);
  private readonly deleteDialog = viewChild.required<ConfirmDialog>('deleteDialog');
  private timer: ReturnType<typeof setTimeout> | null = null;

  constructor() {
    inject(DestroyRef).onDestroy(() => this.stopPolling());
  }

  protected exportStatus(item: GarageExport): string {
    switch (item.attributes.state) {
      case 'pending':
      case 'running':
        return 'Preparando a exportação…';
      case 'ready':
        return `Exportação pronta. Disponível até ${this.when(item.attributes.expiresUtc)}.`;
      case 'failed':
        return 'A exportação não pôde ser concluída. Peça uma nova exportação.';
      default:
        return 'A exportação expirou. Peça uma nova exportação.';
    }
  }

  protected async requestExport(): Promise<void> {
    this.exportError = null;
    this.requesting = true;
    // A mesma chave é reaproveitada até o servidor confirmar: repetir não cria uma segunda exportação.
    const key = this.pendingKey ?? newUuid();
    this.pendingKey = key;
    this.changeDetector.markForCheck();
    try {
      this.current = await this.api.createExport(this.garage().id, key);
      this.pendingKey = null;
      this.schedulePoll();
    } catch (error: unknown) {
      if (!isRecoverable(error)) this.pendingKey = null;
      this.exportError = isRecoverable(error)
        ? 'A exportação não foi confirmada. Tente novamente; o pedido não será duplicado.'
        : describeFailure(error);
      this.report(error);
    } finally {
      this.requesting = false;
      this.changeDetector.markForCheck();
    }
  }

  protected async download(): Promise<void> {
    if (!this.current) return;
    this.downloading = true;
    this.exportError = null;
    try {
      const blob = await this.api.downloadExport(this.garage().id, this.current.id);
      const url = URL.createObjectURL(blob);
      const link = document.createElement('a');
      link.href = url;
      link.download = `garagemotor-exportacao-${this.current.attributes.createdUtc.slice(0, 10)}.zip`;
      link.rel = 'noopener';
      document.body.append(link);
      link.click();
      link.remove();
      setTimeout(() => URL.revokeObjectURL(url), 30_000);
    } catch (error: unknown) {
      if (error instanceof ApiError && error.status === 410) {
        this.exportError = 'A exportação expirou. Peça uma nova exportação.';
        await this.refresh();
      } else if (error instanceof ApiError && error.status === 409) {
        this.exportError =
          'Não foi possível conferir a integridade da exportação. Peça uma nova exportação.';
      } else {
        this.exportError = describeFailure(error);
      }
      this.report(error);
    } finally {
      this.downloading = false;
      this.changeDetector.markForCheck();
    }
  }

  protected askDelete(event: Event): void {
    this.deleteError = null;
    this.confirmName = '';
    this.confirmError = null;
    this.deleteDialog().open(event.currentTarget);
  }

  protected async confirmDelete(): Promise<void> {
    if (this.deleting) return;
    if (this.confirmName.trim() !== this.garage().attributes.name) {
      this.confirmError = 'Digite o nome exatamente como aparece no título da garagem.';
      this.changeDetector.markForCheck();
      return;
    }
    this.deleting = true;
    this.confirmError = null;
    try {
      await this.api.requestDeletion(this.garage());
      this.deleteDialog().close();
      this.stopPolling();
      this.deleted.emit();
    } catch (error: unknown) {
      this.deleteDialog().close();
      this.deleteError =
        error instanceof ApiError && error.status === 409
          ? 'A garagem foi alterada por outra pessoa. A tela foi atualizada; confira e peça a exclusão novamente.'
          : isRecoverable(error)
            ? 'O pedido de exclusão não foi confirmado. Nada foi excluído; tente novamente.'
            : describeFailure(error);
      if (error instanceof ApiError && error.status === 409) this.changed.emit();
      this.report(error);
    } finally {
      this.deleting = false;
      this.changeDetector.markForCheck();
    }
  }

  private schedulePoll(): void {
    this.stopPolling();
    const state = this.current?.attributes.state;
    this.preparing = state === 'pending' || state === 'running';
    if (this.preparing) {
      this.timer = setTimeout(() => void this.refresh(), pollInterval);
    }
  }

  private async refresh(): Promise<void> {
    if (!this.current) return;
    try {
      this.current = await this.api.getExport(this.garage().id, this.current.id);
      this.schedulePoll();
    } catch (error: unknown) {
      this.preparing = false;
      this.exportError = describeFailure(error);
      this.report(error);
      if (isRecoverable(error))
        this.timer = setTimeout(() => void this.refresh(), pollInterval * 2);
    } finally {
      this.changeDetector.markForCheck();
    }
  }

  private stopPolling(): void {
    if (this.timer !== null) clearTimeout(this.timer);
    this.timer = null;
  }

  /** Só sessão encerrada e acesso revogado sobem para a página; o resto fica no alerta da própria seção. */
  private report(error: unknown): void {
    if (error instanceof ApiError && (error.kind === 'session' || error.status === 404)) {
      this.failure.emit(error);
    }
  }

  private when(value: string): string {
    return new Intl.DateTimeFormat('pt-BR', {
      dateStyle: 'short',
      timeStyle: 'short',
      timeZone: this.garage().attributes.timezone,
    }).format(new Date(value));
  }
}
