import { Component, ElementRef, input, output, viewChild } from '@angular/core';
import { GmButton } from '../../design-system';

let nextId = 0;

/**
 * Confirmação modal nativa (<dialog>): foco preso pelo navegador, Escape cancela e o foco volta ao acionador.
 */
@Component({
  selector: 'gm-confirm-dialog',
  standalone: true,
  imports: [GmButton],
  template: `
    <dialog
      #dialog
      class="confirm-dialog"
      [attr.aria-labelledby]="titleId"
      (close)="restoreFocus()"
    >
      <h2 [id]="titleId">{{ title() }}</h2>
      @if (detail()) {
        <p>{{ detail() }}</p>
      }
      <ng-content />
      <div class="dialog-actions">
        <button gm-button variant="secondary" type="button" (click)="close()">Cancelar</button>
        <button
          gm-button
          [variant]="danger() ? 'danger' : 'primary'"
          type="button"
          (click)="accept()"
        >
          {{ confirmLabel() }}
        </button>
      </div>
    </dialog>
  `,
})
export class ConfirmDialog {
  readonly title = input.required<string>();
  readonly confirmLabel = input.required<string>();
  readonly detail = input<string | null>(null);
  readonly danger = input(false);
  /** Com campos projetados, quem usa decide quando fechar (por exemplo, só depois de validar e salvar). */
  readonly closeOnConfirm = input(true);
  readonly confirmed = output<void>();
  protected readonly titleId = `gm-confirm-${++nextId}`;
  private readonly dialog = viewChild.required<ElementRef<HTMLDialogElement>>('dialog');
  private trigger: HTMLElement | null = null;

  open(trigger: EventTarget | null): void {
    this.trigger = trigger instanceof HTMLElement ? trigger : null;
    this.dialog().nativeElement.showModal();
  }

  close(): void {
    this.dialog().nativeElement.close();
  }

  protected accept(): void {
    if (this.closeOnConfirm()) this.close();
    this.confirmed.emit();
  }

  protected restoreFocus(): void {
    // O acionador pode ter sido removido após a ação confirmada (ex.: botão Arquivar); só refoca se ainda existe.
    if (this.trigger?.isConnected) this.trigger.focus();
    this.trigger = null;
  }
}
