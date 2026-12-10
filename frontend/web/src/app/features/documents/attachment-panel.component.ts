import {
  ChangeDetectorRef,
  Component,
  ElementRef,
  OnChanges,
  inject,
  input,
  output,
  viewChild,
} from '@angular/core';
import { ApiError } from '../../core/api-contract';
import {
  Attachment,
  AttachmentApi,
  type AttachmentMediaType,
  type AttachmentParentKind,
  attachmentType,
  maximumAttachmentBytes,
  maximumAttachments,
} from '../../core/attachment-api';
import { newUuid } from '../../core/uuid';
import { GmButton, GmStatus } from '../../design-system';
import { ConfirmDialog } from '../garages/confirm-dialog.component';
import { describeFailure, isRecoverable } from '../garages/feedback';

/** Envio em andamento ou interrompido: mantém a mesma chave e o mesmo arquivo para repetir sem duplicar. */
interface PendingUpload {
  id: string;
  file: File;
  mediaType: AttachmentMediaType;
  key: string;
  state: 'sending' | 'failed';
}

const typeLabels: Record<AttachmentMediaType, string> = {
  'application/pdf': 'PDF',
  'image/jpeg': 'JPEG',
  'image/png': 'PNG',
};

/**
 * Comprovantes de uma despesa ou manutenção (US5): lista, envio, download protegido e remoção confirmada. Envio
 * pendente aparece como "Enviando", nunca como concluído; falha recuperável oferece repetir com a mesma chave. O
 * download usa a sessão em cada pedido e entrega o arquivo como Blob local, sem URL pública. A conferência de tipo
 * não é antivírus.
 */
@Component({
  selector: 'gm-attachment-panel',
  standalone: true,
  imports: [GmButton, GmStatus, ConfirmDialog],
  template: `
    <section class="panel attachment-panel" [attr.aria-labelledby]="titleId">
      <div class="section-header">
        <h3 [id]="titleId">Comprovantes de {{ parentLabel() }}</h3>
        <button gm-button variant="text" type="button" (click)="closed.emit()">Fechar</button>
      </div>
      <p class="muted attachment-help">
        PDF, JPG ou PNG de até 10 MiB, até cinco por registro. A conferência do tipo do arquivo não
        substitui um antivírus.
      </p>

      @if (error) {
        <gm-status class="page-error" role="alert" tone="error" [label]="error" />
      }

      @if (loading) {
        <p class="muted" role="status">Carregando comprovantes…</p>
      } @else {
        @if (attachments.length === 0 && pending.length === 0) {
          <p class="muted">Nenhum comprovante neste registro.</p>
        }
        <ul class="attachment-list" aria-label="Comprovantes">
          @for (attachment of attachments; track attachment.id) {
            <li class="attachment-item">
              <div class="attachment-meta">
                <strong class="attachment-name">{{ attachment.attributes.originalName }}</strong>
                <span class="muted">{{ describe(attachment) }}</span>
              </div>
              @if (attachment.attributes.state === 'ready') {
                <div class="item-actions">
                  <button
                    gm-button
                    variant="secondary"
                    type="button"
                    [attr.aria-label]="'Baixar ' + attachment.attributes.originalName"
                    [loading]="downloading === attachment.id"
                    (click)="download(attachment)"
                  >
                    Baixar
                  </button>
                  @if (canWrite()) {
                    <button
                      gm-button
                      variant="ghost"
                      type="button"
                      [attr.aria-label]="'Remover ' + attachment.attributes.originalName"
                      (click)="askRemove(attachment, $event)"
                    >
                      Remover
                    </button>
                  }
                </div>
              } @else {
                <gm-status tone="neutral" label="Em processamento" />
              }
            </li>
          }
          @for (upload of pending; track upload.id) {
            <li class="attachment-item attachment-item--pending">
              <div class="attachment-meta">
                <strong class="attachment-name">{{ upload.file.name }}</strong>
                @if (upload.state === 'sending') {
                  <gm-status tone="info" role="status" label="Enviando…" />
                } @else {
                  <gm-status tone="warning" label="Envio não concluído" />
                }
              </div>
              @if (upload.state === 'failed') {
                <div class="item-actions">
                  <button
                    gm-button
                    variant="secondary"
                    type="button"
                    [attr.aria-label]="'Tentar novamente ' + upload.file.name"
                    (click)="send(upload)"
                  >
                    Tentar novamente
                  </button>
                  <button
                    gm-button
                    variant="text"
                    type="button"
                    [attr.aria-label]="'Descartar ' + upload.file.name"
                    (click)="discard(upload)"
                  >
                    Descartar
                  </button>
                </div>
              }
            </li>
          }
        </ul>

        @if (canWrite() && writable()) {
          @if (slotsLeft > 0) {
            <div class="attachment-upload">
              <label class="gm-label" [for]="inputId">Adicionar comprovante</label>
              <input
                #fileInput
                [id]="inputId"
                type="file"
                accept=".pdf,.jpg,.jpeg,.png,application/pdf,image/jpeg,image/png"
                [attr.aria-describedby]="hintId"
                (change)="choose($event)"
              />
              <span class="gm-help" [id]="hintId">
                {{ slotsLeft }} de {{ maximum }} vagas disponíveis.
              </span>
            </div>
          } @else {
            <p class="muted" role="status">
              Limite de cinco comprovantes atingido. Remova um para enviar outro.
            </p>
          }
        } @else if (canWrite()) {
          <p class="muted">
            Registro anulado: os comprovantes podem ser consultados, mas não enviados.
          </p>
        }
      }

      <gm-confirm-dialog
        #removeDialog
        title="Remover comprovante?"
        confirmLabel="Remover"
        [danger]="true"
        [detail]="removeDetail"
        (confirmed)="remove()"
      />
    </section>
  `,
})
export class AttachmentPanelComponent implements OnChanges {
  readonly garageId = input.required<string>();
  readonly parentKind = input.required<AttachmentParentKind>();
  readonly parentId = input.required<string>();
  readonly parentLabel = input.required<string>();
  readonly canWrite = input(false);
  /** Pai aceita novos comprovantes (despesa anulada não aceita). */
  readonly writable = input(true);
  readonly closed = output<void>();
  readonly notice = output<string>();
  readonly failure = output<unknown>();

  protected readonly maximum = maximumAttachments;
  protected readonly titleId = `gm-attachments-${newUuid()}`;
  protected readonly inputId = `${this.titleId}-file`;
  protected readonly hintId = `${this.titleId}-hint`;
  protected attachments: Attachment[] = [];
  protected pending: PendingUpload[] = [];
  protected loading = true;
  protected error: string | null = null;
  protected downloading: string | null = null;
  protected removeDetail: string | null = null;

  private readonly api = inject(AttachmentApi);
  private readonly changeDetector = inject(ChangeDetectorRef);
  private readonly fileInput = viewChild<ElementRef<HTMLInputElement>>('fileInput');
  private readonly removeDialog = viewChild.required<ConfirmDialog>('removeDialog');
  private removing: Attachment | null = null;

  protected get slotsLeft(): number {
    return Math.max(0, maximumAttachments - this.attachments.length - this.pending.length);
  }

  ngOnChanges(): void {
    this.pending = [];
    this.error = null;
    void this.load();
  }

  protected describe(attachment: Attachment): string {
    return `${typeLabels[attachment.attributes.mediaType]} · ${formatSize(attachment.attributes.sizeBytes)}`;
  }

  protected choose(event: Event): void {
    const target = event.target as HTMLInputElement;
    const file = target.files?.[0];
    target.value = '';
    if (!file) return;
    this.error = null;
    const mediaType = attachmentType(file);
    if (!mediaType) {
      this.error = 'Envie um arquivo PDF, JPG ou PNG.';
      return;
    }
    if (file.size === 0) {
      this.error = 'O arquivo está vazio.';
      return;
    }
    if (file.size > maximumAttachmentBytes) {
      this.error = 'O arquivo passa de 10 MiB. Escolha um arquivo menor.';
      return;
    }
    const upload: PendingUpload = {
      id: newUuid(),
      file,
      mediaType,
      key: newUuid(),
      state: 'sending',
    };
    this.pending = [...this.pending, upload];
    void this.send(upload);
  }

  protected async send(upload: PendingUpload): Promise<void> {
    upload.state = 'sending';
    this.error = null;
    this.changeDetector.markForCheck();
    try {
      await this.api.upload(
        this.garageId(),
        this.parentKind(),
        this.parentId(),
        upload.file,
        upload.mediaType,
        upload.key,
      );
      this.pending = this.pending.filter((item) => item !== upload);
      await this.load();
      this.notice.emit(`Comprovante ${upload.file.name} enviado.`);
    } catch (error: unknown) {
      if (isRecoverable(error)) {
        upload.state = 'failed';
        this.error =
          'O envio não foi concluído. Tente novamente; o comprovante não será duplicado.';
      } else {
        this.pending = this.pending.filter((item) => item !== upload);
        this.error = uploadFailure(error);
        this.failure.emit(error);
        if (error instanceof ApiError && error.kind === 'conflict') await this.load();
      }
    } finally {
      this.changeDetector.markForCheck();
      setTimeout(() => this.fileInput()?.nativeElement.focus());
    }
  }

  protected discard(upload: PendingUpload): void {
    this.pending = this.pending.filter((item) => item !== upload);
    this.error = null;
  }

  protected async download(attachment: Attachment): Promise<void> {
    this.downloading = attachment.id;
    this.error = null;
    try {
      const blob = await this.api.download(this.garageId(), attachment);
      const url = URL.createObjectURL(blob);
      const link = document.createElement('a');
      link.href = url;
      link.download = attachment.attributes.originalName;
      link.rel = 'noopener';
      document.body.append(link);
      link.click();
      link.remove();
      setTimeout(() => URL.revokeObjectURL(url), 30_000);
    } catch (error: unknown) {
      this.error =
        error instanceof ApiError && error.status === 409
          ? 'Não foi possível conferir a integridade deste arquivo. Ele não foi entregue.'
          : describeFailure(error);
      this.failure.emit(error);
      if (error instanceof ApiError && error.status === 404) await this.load();
    } finally {
      this.downloading = null;
      this.changeDetector.markForCheck();
    }
  }

  protected askRemove(attachment: Attachment, event: Event): void {
    this.removing = attachment;
    this.removeDetail = `${attachment.attributes.originalName} deixará de estar disponível para a garagem.`;
    this.removeDialog().open(event.currentTarget);
  }

  protected async remove(): Promise<void> {
    const attachment = this.removing;
    this.removing = null;
    if (!attachment) return;
    try {
      await this.api.remove(this.garageId(), attachment);
      this.notice.emit(`Comprovante ${attachment.attributes.originalName} removido.`);
    } catch (error: unknown) {
      this.error = describeFailure(error);
      this.failure.emit(error);
    }
    await this.load();
  }

  private async load(): Promise<void> {
    try {
      this.attachments = await this.api.list(this.garageId(), this.parentKind(), this.parentId());
    } catch (error: unknown) {
      this.error = describeFailure(error);
      this.failure.emit(error);
    } finally {
      this.loading = false;
      this.changeDetector.markForCheck();
    }
  }
}

function uploadFailure(error: unknown): string {
  if (error instanceof ApiError) {
    const type = error.problem?.type;
    if (type === 'urn:garagemotor:problem:attachment-limit') {
      return 'Este registro já tem cinco comprovantes. Remova um para enviar outro.';
    }
    if (type === 'urn:garagemotor:problem:attachment-content') {
      return 'O conteúdo do arquivo não corresponde a um PDF, JPG ou PNG válido.';
    }
    if (error.status === 413) return 'O arquivo passa de 10 MiB. Escolha um arquivo menor.';
    if (error.status === 415) return 'Envie um arquivo PDF, JPG ou PNG.';
    if (error.status === 422) return 'Este registro não aceita comprovantes no momento.';
  }
  return describeFailure(error);
}

/** Tamanho em pt-BR: bytes, KB ou MB com uma casa decimal (base 1024). */
export function formatSize(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`;
  const units = ['KB', 'MB'];
  let value = bytes / 1024;
  let unit = units[0];
  if (value >= 1024) {
    value /= 1024;
    unit = units[1];
  }
  return `${value.toLocaleString('pt-BR', { maximumFractionDigits: 1, minimumFractionDigits: 0 })} ${unit}`;
}
