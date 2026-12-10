import {
  ChangeDetectorRef,
  Component,
  DestroyRef,
  ElementRef,
  OnInit,
  inject,
  viewChild,
} from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { filter } from 'rxjs';
import { FormsModule } from '@angular/forms';
import { NavigationEnd, Router, RouterLink } from '@angular/router';
import { Garage, GarageApi, parseInviteShareCode } from '../../core/garage-api';
import { NoticeService } from '../../core/notice.service';
import { SessionService } from '../../core/session';
import { newUuid } from '../../core/uuid';
import { GmButton, GmEmptyState, GmField, GmSelect, GmStatus } from '../../design-system';
import { describeFailure, focusFirstField, isRecoverable, isSessionEnded } from './feedback';
import { timezoneOptions } from './labels';

type Mode = 'idle' | 'create' | 'accept';

@Component({
  selector: 'gm-garage-list',
  standalone: true,
  imports: [FormsModule, RouterLink, GmButton, GmEmptyState, GmField, GmSelect, GmStatus],
  template: `
    <section class="page" aria-labelledby="garages-title">
      <header class="page-header">
        <div>
          <p class="eyebrow">GARAGENS DA FAMÍLIA</p>
          <h1 id="garages-title">Suas garagens</h1>
        </div>
        <div class="page-actions">
          <button gm-button type="button" (click)="open('create')">Criar garagem</button>
          <button gm-button variant="secondary" type="button" (click)="open('accept')">
            Aceitar convite
          </button>
        </div>
      </header>

      <div class="page-notice" role="status">
        @if (notice) {
          <gm-status tone="success" [label]="notice" />
        }
      </div>
      @if (error) {
        <gm-status class="page-error" role="alert" tone="error" [label]="error" />
      }

      @if (mode === 'create') {
        <form
          #panel
          class="panel form-panel"
          aria-labelledby="create-title"
          (ngSubmit)="createGarage()"
          novalidate
        >
          <h2 id="create-title">Nova garagem</h2>
          <gm-field
            label="Nome da garagem"
            name="garageName"
            [(ngModel)]="garageName"
            required
            [maxlength]="100"
            [error]="nameError"
          />
          <gm-select
            label="Fuso horário"
            name="timezone"
            [(ngModel)]="timezone"
            [options]="timezones"
          />
          <div class="form-actions">
            <button gm-button type="submit" [loading]="busy" [disabled]="busy">
              Salvar garagem
            </button>
            <button gm-button variant="text" type="button" (click)="close()">Cancelar</button>
          </div>
        </form>
      }

      @if (mode === 'accept') {
        <form
          #panel
          class="panel form-panel"
          aria-labelledby="accept-title"
          (ngSubmit)="acceptInvite()"
          novalidate
        >
          <h2 id="accept-title">Aceitar convite</h2>
          <gm-field
            label="Código do convite"
            name="inviteCode"
            [(ngModel)]="inviteCode"
            required
            autocomplete="off"
            help="Use o código recebido de quem administra a garagem; ele vale uma única vez."
            [error]="codeError"
          />
          <div class="form-actions">
            <button gm-button type="submit" [loading]="busy" [disabled]="busy">
              Confirmar convite
            </button>
            <button gm-button variant="text" type="button" (click)="close()">Cancelar</button>
          </div>
        </form>
      }

      @if (loading) {
        <gm-empty-state kind="loading" title="Carregando garagens" />
      } @else if (garages.length === 0) {
        <gm-empty-state
          title="Nenhuma garagem ainda"
          detail="Crie a garagem da sua família ou aceite um convite recebido."
        />
      } @else {
        <ul class="item-list garage-list" aria-label="Garagens">
          @for (garage of garages; track garage.id) {
            <li class="item">
              <a class="item-link" [routerLink]="['/garagens', garage.id]">{{
                garage.attributes.name
              }}</a>
              <span class="muted">{{ garage.attributes.timezone }}</span>
            </li>
          }
        </ul>
      }
    </section>
  `,
})
export class GarageListComponent implements OnInit {
  protected readonly timezones = timezoneOptions;
  private readonly api = inject(GarageApi);
  private readonly notices = inject(NoticeService);
  private readonly session = inject(SessionService);
  private readonly router = inject(Router);
  private readonly changeDetector = inject(ChangeDetectorRef);
  private readonly panel = viewChild<ElementRef<HTMLElement>>('panel');
  private readonly destroyRef = inject(DestroyRef);
  private readonly createdByNavigation = inject(Router).currentNavigation()?.id ?? -1;

  garages: Garage[] = [];
  loading = true;
  mode: Mode = 'idle';
  busy = false;
  notice = '';
  error = '';
  garageName = '';
  timezone = 'America/Sao_Paulo';
  inviteCode = '';
  nameError: string | null = null;
  codeError: string | null = null;
  private createKey = newUuid();

  async ngOnInit(): Promise<void> {
    this.notice = this.notices.take();
    this.router.events
      .pipe(
        // A navegação que criou o componente já carrega os dados no ngOnInit.
        filter(
          (event): event is NavigationEnd =>
            event instanceof NavigationEnd && event.id !== this.createdByNavigation,
        ),
        takeUntilDestroyed(this.destroyRef),
      )
      .subscribe(() => void this.load());
    await this.load();
  }

  open(mode: Exclude<Mode, 'idle'>): void {
    this.mode = mode;
    this.error = '';
    this.nameError = null;
    this.codeError = null;
    if (mode === 'create') {
      this.garageName = '';
      this.timezone = 'America/Sao_Paulo';
      this.createKey = newUuid();
    } else {
      this.inviteCode = '';
    }
    this.changeDetector.detectChanges();
    focusFirstField(this.panel()?.nativeElement);
  }

  close(): void {
    this.mode = 'idle';
  }

  async createGarage(): Promise<void> {
    const name = this.garageName.trim();
    this.nameError = name.length === 0 ? 'Informe o nome da garagem.' : null;
    if (this.nameError) {
      focusFirstField(this.panel()?.nativeElement);
      return;
    }
    this.busy = true;
    this.error = '';
    try {
      const garage = await this.api.createGarage({ name, timezone: this.timezone }, this.createKey);
      this.notices.set('Garagem criada');
      await this.router.navigate(['/garagens', garage.id]);
    } catch (error: unknown) {
      this.handleFailure(error);
      // Repetir após falha recuperável reutiliza a mesma chave; outras falhas iniciam nova intenção.
      if (!isRecoverable(error)) this.createKey = newUuid();
    } finally {
      this.busy = false;
      this.changeDetector.markForCheck();
    }
  }

  async acceptInvite(): Promise<void> {
    const parsed = parseInviteShareCode(this.inviteCode);
    this.codeError = parsed ? null : 'Confira o código do convite.';
    if (!parsed) return;
    this.busy = true;
    this.error = '';
    try {
      await this.api.acceptInvite(parsed.inviteId, parsed.token);
      this.inviteCode = '';
      this.mode = 'idle';
      this.notice = 'Convite aceito';
      await this.load();
    } catch (error: unknown) {
      this.inviteCode = '';
      this.handleFailure(error, 'Convite inválido, expirado ou destinado a outra conta.');
    } finally {
      this.busy = false;
      this.changeDetector.markForCheck();
    }
  }

  private async load(): Promise<void> {
    this.loading = true;
    try {
      this.garages = await this.api.listGarages();
    } catch (error: unknown) {
      this.handleFailure(error);
    } finally {
      this.loading = false;
      this.changeDetector.markForCheck();
    }
  }

  private handleFailure(error: unknown, rejected?: string): void {
    if (isSessionEnded(error)) {
      this.session.clear();
      void this.router.navigateByUrl('/');
      return;
    }
    this.error = rejected && !isRecoverable(error) ? rejected : describeFailure(error);
  }
}
