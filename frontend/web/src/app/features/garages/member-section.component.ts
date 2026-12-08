import {
  ChangeDetectorRef,
  Component,
  ElementRef,
  OnInit,
  inject,
  input,
  output,
  viewChild,
} from '@angular/core';
import { FormsModule } from '@angular/forms';
import {
  Garage,
  GarageApi,
  GarageRole,
  Invite,
  InviteCode,
  Member,
  formatInviteShareCode,
} from '../../core/garage-api';
import { newUuid } from '../../core/uuid';
import { GmButton, GmField, GmSelect } from '../../design-system';
import { ConfirmDialog } from './confirm-dialog.component';
import { focusFirstField, isRecoverable } from './feedback';
import { formatDateTime, memberRoleOptions, roleLabels } from './labels';

/**
 * Membros e convites. Somente o proprietário convida, altera papel, revoga e transfere; os demais consultam.
 * O código do convite aparece uma única vez e some ao fechar o painel; nada dele é guardado no navegador.
 */
@Component({
  selector: 'gm-member-section',
  standalone: true,
  imports: [FormsModule, GmButton, GmField, GmSelect, ConfirmDialog],
  template: `
    <section class="garage-section" aria-labelledby="members-title">
      <div class="section-header">
        <h2 id="members-title">Membros</h2>
        @if (isOwner) {
          <button gm-button #inviteButton type="button" (click)="openInvite()">
            Convidar pessoa
          </button>
        }
      </div>

      @if (inviteOpen) {
        <form
          #panel
          class="panel form-panel"
          aria-labelledby="invite-form-title"
          (ngSubmit)="createInvite()"
          novalidate
        >
          <h3 id="invite-form-title">Novo convite</h3>
          <gm-field
            label="E-mail do convidado"
            name="inviteEmail"
            type="email"
            [(ngModel)]="inviteEmail"
            required
            autocomplete="email"
            [maxlength]="254"
            help="A pessoa precisa entrar com uma conta deste mesmo e-mail."
            [error]="emailError"
          />
          <gm-select
            label="Papel"
            name="inviteRole"
            [(ngModel)]="inviteRole"
            [options]="roleOptions"
          />
          <div class="form-actions">
            <button gm-button type="submit" [loading]="busy" [disabled]="busy">
              Criar convite
            </button>
            <button gm-button variant="text" type="button" (click)="closeInvite()">Cancelar</button>
          </div>
        </form>
      }

      @if (shareCode) {
        <div class="panel invite-code" role="region" aria-labelledby="invite-code-title">
          <h3 id="invite-code-title">Convite pronto</h3>
          <label class="gm-label" for="invite-share-code">Código do convite</label>
          <input
            id="invite-share-code"
            #codeInput
            class="code-input"
            readonly
            spellcheck="false"
            autocomplete="off"
            [value]="shareCode"
            (focus)="codeInput.select()"
          />
          <p class="muted">
            Este código aparece somente agora. Envie à pessoa convidada por um canal privado; ele
            vale uma única vez, até {{ shareExpires }}.
          </p>
          <div class="form-actions">
            <button gm-button variant="secondary" type="button" (click)="copyCode()">
              Copiar código
            </button>
            <button gm-button variant="text" type="button" (click)="closeCode()">
              Fechar código
            </button>
          </div>
        </div>
      }

      <ul class="item-list" aria-label="Membros">
        @for (member of members(); track member.id) {
          <li class="item">
            <div class="item-main">
              <strong>{{ member.attributes.displayName }}</strong>
              @if (member.id === selfId()) {
                <span class="muted">Você</span>
              }
            </div>
            <div class="item-actions">
              @if (isOwner && member.attributes.role !== 'owner') {
                <gm-select
                  inline
                  [ariaLabel]="'Papel de ' + member.attributes.displayName"
                  [options]="roleOptions"
                  [ngModel]="member.attributes.role"
                  (ngModelChange)="changeRole(member, $event)"
                />
                <button
                  gm-button
                  variant="ghost"
                  type="button"
                  [attr.aria-label]="'Transferir propriedade para ' + member.attributes.displayName"
                  (click)="ask('transfer', member, $event)"
                >
                  Transferir propriedade
                </button>
                <button
                  gm-button
                  variant="secondary"
                  type="button"
                  [attr.aria-label]="'Revogar acesso de ' + member.attributes.displayName"
                  (click)="ask('revoke', member, $event)"
                >
                  Revogar
                </button>
              } @else {
                <span class="role-chip">{{ roleLabel(member.attributes.role) }}</span>
              }
            </div>
          </li>
        }
      </ul>

      @if (isOwner) {
        <h3 class="subsection-title">Convites pendentes</h3>
        @if (pendingInvites.length === 0) {
          <p class="muted">Nenhum convite pendente.</p>
        } @else {
          <ul class="item-list" aria-label="Convites pendentes">
            @for (invite of pendingInvites; track invite.id) {
              <li class="item">
                <div class="item-main">
                  <strong>{{ invite.attributes.email }}</strong>
                  <span class="muted"
                    >{{ roleLabel(invite.attributes.role) }} · vale até
                    {{ formatDate(invite.attributes.expiresUtc) }}</span
                  >
                </div>
                <div class="item-actions">
                  <button
                    gm-button
                    variant="ghost"
                    type="button"
                    [attr.aria-label]="'Gerar novo código para ' + invite.attributes.email"
                    (click)="reissue(invite)"
                  >
                    Novo código
                  </button>
                  <button
                    gm-button
                    variant="secondary"
                    type="button"
                    [attr.aria-label]="'Revogar convite de ' + invite.attributes.email"
                    (click)="askRevokeInvite(invite, $event)"
                  >
                    Revogar
                  </button>
                </div>
              </li>
            }
          </ul>
        }
      }

      <gm-confirm-dialog
        #revokeDialog
        title="Revogar acesso?"
        confirmLabel="Revogar"
        [danger]="true"
        [detail]="dialogDetail"
        (confirmed)="revoke()"
      />
      <gm-confirm-dialog
        #transferDialog
        title="Transferir propriedade?"
        confirmLabel="Transferir"
        [danger]="true"
        [detail]="dialogDetail"
        (confirmed)="transfer()"
      />
      <gm-confirm-dialog
        #revokeInviteDialog
        title="Revogar convite?"
        confirmLabel="Revogar convite"
        [detail]="dialogDetail"
        (confirmed)="revokeInvite()"
      />
    </section>
  `,
})
export class MemberSectionComponent implements OnInit {
  readonly garage = input.required<Garage>();
  readonly members = input.required<Member[]>();
  readonly role = input.required<GarageRole>();
  readonly selfId = input('');
  readonly notice = output<string>();
  readonly failure = output<unknown>();
  readonly changed = output<void>();

  protected readonly roleOptions = memberRoleOptions;
  private readonly api = inject(GarageApi);
  private readonly changeDetector = inject(ChangeDetectorRef);
  private readonly panel = viewChild<ElementRef<HTMLElement>>('panel');
  private readonly inviteButton = viewChild<string, ElementRef<HTMLElement>>('inviteButton', {
    read: ElementRef,
  });
  private readonly revokeDialog = viewChild.required<ConfirmDialog>('revokeDialog');
  private readonly transferDialog = viewChild.required<ConfirmDialog>('transferDialog');
  private readonly revokeInviteDialog = viewChild.required<ConfirmDialog>('revokeInviteDialog');

  invites: Invite[] = [];
  inviteOpen = false;
  inviteEmail = '';
  inviteRole: 'editor' | 'reader' = 'reader';
  emailError: string | null = null;
  busy = false;
  shareCode = '';
  shareExpires = '';
  dialogDetail: string | null = null;
  private target: Member | null = null;
  private targetInvite: Invite | null = null;
  private inviteKey = newUuid();

  get isOwner(): boolean {
    return this.role() === 'owner';
  }

  get pendingInvites(): Invite[] {
    return this.invites.filter((invite) => invite.attributes.state === 'pending');
  }

  async ngOnInit(): Promise<void> {
    await this.loadInvites();
  }

  roleLabel(role: GarageRole): string {
    return roleLabels[role];
  }

  formatDate(value: string): string {
    return formatDateTime(value);
  }

  openInvite(): void {
    this.inviteOpen = true;
    this.inviteEmail = '';
    this.inviteRole = 'reader';
    this.emailError = null;
    this.inviteKey = newUuid();
    this.changeDetector.detectChanges();
    focusFirstField(this.panel()?.nativeElement);
  }

  closeInvite(): void {
    this.inviteOpen = false;
    setTimeout(() => this.inviteButton()?.nativeElement.focus());
  }

  async createInvite(): Promise<void> {
    const email = this.inviteEmail.trim();
    this.emailError = /^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(email) ? null : 'Informe um e-mail válido.';
    if (this.emailError) return;
    this.busy = true;
    try {
      const invite = await this.api.createInvite(
        this.garage().id,
        { email, role: this.inviteRole },
        this.inviteKey,
      );
      const code = await this.api.issueInviteCode(this.garage().id, invite.id);
      this.inviteOpen = false;
      this.showCode(code);
      this.notice.emit('Convite criado');
      await this.loadInvites();
    } catch (error: unknown) {
      if (!isRecoverable(error)) this.inviteKey = newUuid();
      this.failure.emit(error);
    } finally {
      this.busy = false;
      this.changeDetector.markForCheck();
    }
  }

  async reissue(invite: Invite): Promise<void> {
    try {
      this.showCode(await this.api.issueInviteCode(this.garage().id, invite.id));
      this.notice.emit('Novo código gerado; o anterior deixou de valer');
    } catch (error: unknown) {
      this.failure.emit(error);
      await this.loadInvites();
    }
  }

  async copyCode(): Promise<void> {
    try {
      await navigator.clipboard.writeText(this.shareCode);
      this.notice.emit('Código copiado');
    } catch {
      this.notice.emit('Selecione o código e copie manualmente');
    }
  }

  closeCode(): void {
    this.shareCode = '';
    this.shareExpires = '';
    setTimeout(() => this.inviteButton()?.nativeElement.focus());
  }

  async changeRole(member: Member, role: string): Promise<void> {
    if (role !== 'editor' && role !== 'reader') return;
    try {
      await this.api.changeMemberRole(this.garage().id, member, role);
      this.notice.emit('Papel atualizado');
    } catch (error: unknown) {
      this.failure.emit(error);
    } finally {
      this.changed.emit();
    }
  }

  ask(action: 'revoke' | 'transfer', member: Member, event: Event): void {
    this.target = member;
    const name = member.attributes.displayName;
    this.dialogDetail =
      action === 'revoke'
        ? `${name} perde o acesso imediatamente a esta garagem. Os registros já feitos permanecem.`
        : `${name} passa a ser o único proprietário. Você continua na garagem como editor.`;
    this.changeDetector.detectChanges();
    (action === 'revoke' ? this.revokeDialog() : this.transferDialog()).open(event.currentTarget);
  }

  async revoke(): Promise<void> {
    const member = this.take();
    if (!member) return;
    try {
      await this.api.revokeMember(this.garage().id, member);
      this.notice.emit('Acesso revogado');
    } catch (error: unknown) {
      this.failure.emit(error);
    } finally {
      this.changed.emit();
    }
  }

  async transfer(): Promise<void> {
    const member = this.take();
    if (!member) return;
    try {
      await this.api.transferOwnership(this.garage(), member.id);
      this.notice.emit('Propriedade transferida');
    } catch (error: unknown) {
      this.failure.emit(error);
    } finally {
      this.changed.emit();
    }
  }

  askRevokeInvite(invite: Invite, event: Event): void {
    this.targetInvite = invite;
    this.dialogDetail = `O código enviado para ${invite.attributes.email} deixa de valer.`;
    this.changeDetector.detectChanges();
    this.revokeInviteDialog().open(event.currentTarget);
  }

  async revokeInvite(): Promise<void> {
    const invite = this.targetInvite;
    this.targetInvite = null;
    this.dialogDetail = null;
    if (!invite) return;
    try {
      await this.api.revokeInvite(this.garage().id, invite.id);
      this.notice.emit('Convite revogado');
    } catch (error: unknown) {
      this.failure.emit(error);
    } finally {
      await this.loadInvites();
    }
  }

  private showCode(code: InviteCode): void {
    this.shareCode = formatInviteShareCode(code);
    this.shareExpires = formatDateTime(code.expiresUtc);
    this.changeDetector.detectChanges();
  }

  private take(): Member | null {
    const member = this.target;
    this.target = null;
    this.dialogDetail = null;
    return member;
  }

  private async loadInvites(): Promise<void> {
    if (!this.isOwner) {
      this.invites = [];
      return;
    }
    try {
      this.invites = await this.api.listInvites(this.garage().id);
    } catch (error: unknown) {
      this.failure.emit(error);
    } finally {
      this.changeDetector.markForCheck();
    }
  }
}
