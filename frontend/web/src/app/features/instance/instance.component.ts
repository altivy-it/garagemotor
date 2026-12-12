import { ChangeDetectorRef, Component, OnInit, inject } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router } from '@angular/router';
import { ApiClient } from '../../core/api-client';
import { ApiError } from '../../core/api-contract';
import { InstanceAddressError, InstanceTarget, normalizeInstanceBase } from '../../core/instance';
import { SessionService } from '../../core/session';
import { GmButton, GmField, GmStatus } from '../../design-system';
import { ConfirmDialog } from '../garages/confirm-dialog.component';

/**
 * Escolha da instância no app Android (US6, T066). Só HTTPS, com certificado validado pelo sistema e
 * sem alternativa insegura. A instância só é gravada depois de responder como GarageMotor de major
 * compatível. Trocar de instância apaga primeiro do aparelho instância, sessão e chave do Keystore,
 * depois revoga a sessão na instância (melhor esforço) e recarrega o app, sem levar dados em memória
 * da instância anterior.
 */
@Component({
  selector: 'gm-instance',
  standalone: true,
  imports: [FormsModule, GmButton, GmField, GmStatus, ConfirmDialog],
  template: `
    <section class="auth-layout" aria-labelledby="page-title">
      <div class="auth-copy">
        <p class="eyebrow">SUA INSTÂNCIA</p>
        <h1 id="page-title">Conecte o app à sua garagem.</h1>
        <p class="lede">
          Informe o endereço HTTPS da instância GarageMotor que guarda seus dados: a sua própria ou
          a de quem hospeda para você.
        </p>
        <div class="copy-rule" aria-hidden="true"></div>
        <p class="privacy-note">
          <span class="privacy-dot" aria-hidden="true"></span> O app só conversa com a instância
          escolhida, sempre com certificado válido.
        </p>
      </div>

      <section class="auth-panel" aria-labelledby="form-title">
        @if (target.origin(); as origin) {
          <div class="signed-in">
            <p class="eyebrow">INSTÂNCIA CONECTADA</p>
            <h2 id="form-title">{{ target.host() }}</h2>
            <p class="muted">
              Trocar de instância encerra a sessão e apaga deste aparelho a sessão e os dados da
              instância atual.
            </p>
            <button gm-button [block]="true" type="button" (click)="continue()">
              Continuar nesta instância
            </button>
            <button
              gm-button
              variant="secondary"
              [block]="true"
              type="button"
              [loading]="busy"
              [disabled]="busy"
              (click)="switchDialog.open($event.target)"
            >
              Trocar de instância
            </button>
          </div>
        } @else {
          <form (ngSubmit)="connect()" #instanceForm="ngForm" novalidate>
            <div class="panel-heading">
              <p class="eyebrow">PRIMEIRO ACESSO</p>
              <h2 id="form-title">Endereço da instância</h2>
            </div>
            <gm-field
              label="Endereço (HTTPS)"
              name="address"
              [(ngModel)]="address"
              type="url"
              autocomplete="url"
              placeholder="garagem.exemplo.com.br"
              required
              [maxlength]="253"
            />
            <button
              gm-button
              [block]="true"
              [loading]="busy"
              endIcon="arrow-right"
              type="submit"
              [disabled]="busy || instanceForm.invalid"
            >
              Conectar
            </button>
          </form>
        }
        @if (error) {
          <gm-status class="auth-feedback" role="alert" tone="error" [label]="error" />
        }
      </section>
    </section>

    <gm-confirm-dialog
      #switchDialog
      title="Trocar de instância?"
      confirmLabel="Trocar e apagar deste aparelho"
      [danger]="true"
      detail="A sessão atual será encerrada e a sessão e os dados desta instância serão apagados deste aparelho. Os dados continuam na instância."
      (confirmed)="switchInstance()"
    />
  `,
})
export class InstanceComponent implements OnInit {
  protected readonly target = inject(InstanceTarget);
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);
  private readonly router = inject(Router);
  private readonly changeDetector = inject(ChangeDetectorRef);

  address = '';
  error = '';
  busy = false;

  ngOnInit(): void {
    if (!this.target.native) void this.router.navigateByUrl('/');
  }

  async connect(): Promise<void> {
    this.error = '';
    let origin: string;
    try {
      origin = normalizeInstanceBase(this.address);
    } catch (error: unknown) {
      if (error instanceof InstanceAddressError) {
        this.error =
          'Informe o endereço HTTPS da instância, como garagem.exemplo.com.br, sem consulta nem fragmento.';
        return;
      }
      throw error;
    }
    this.busy = true;
    try {
      // Só grava a instância depois da resposta compatível; falha de TLS ou rede não grava nada.
      await this.api.getInstance(origin);
      await this.target.select(origin);
      await this.router.navigateByUrl('/');
    } catch (error: unknown) {
      this.error = describeInstanceFailure(error);
    } finally {
      this.busy = false;
      this.changeDetector.markForCheck();
    }
  }

  async continue(): Promise<void> {
    await this.router.navigateByUrl('/');
  }

  async switchInstance(): Promise<void> {
    this.error = '';
    this.busy = true;
    const token = this.session.getBearerToken();
    try {
      // Primeiro o aparelho: se o app for fechado no meio, nada da instância anterior sobra nele.
      await this.target.wipeDevice();
    } catch {
      this.error = 'Não foi possível apagar a sessão deste aparelho. Tente novamente.';
      this.busy = false;
      this.changeDetector.markForCheck();
      return;
    }
    this.session.clear();
    // Revogar na instância é o melhor esforço: sem rede, a sessão expira sozinha no servidor.
    if (token) {
      await this.api.delete<void>('/sessions', { bearerToken: token }).catch(() => undefined);
    }
    this.target.reset();
    // Recarregar descarta todo estado em memória da instância anterior.
    window.location.replace('/instancia');
  }
}

export function describeInstanceFailure(error: unknown): string {
  if (error instanceof ApiError && error.kind === 'incompatible') {
    return 'Esta instância exige uma versão diferente do aplicativo.';
  }
  if (error instanceof ApiError && (error.kind === 'network' || error.status === 0)) {
    return 'Não foi possível conectar com segurança. Confira o endereço, a rede e se o certificado HTTPS da instância é válido.';
  }
  if (error instanceof ApiError && error.kind === 'unavailable') {
    return 'A instância está indisponível no momento. Tente novamente em instantes.';
  }
  return 'Este endereço não respondeu como uma instância GarageMotor compatível.';
}
