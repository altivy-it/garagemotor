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
import { ActivatedRoute, NavigationEnd, Router, RouterLink } from '@angular/router';
import { ApiError } from '../../core/api-contract';
import { Garage, GarageApi, GarageRole, Member } from '../../core/garage-api';
import { NoticeService } from '../../core/notice.service';
import { SessionService } from '../../core/session';
import { GmEmptyState, GmStatus } from '../../design-system';
import { ExpenseSectionComponent } from '../expenses/expense-section.component';
import { ChargingSectionComponent } from '../charging/charging-section.component';
import { FuelSectionComponent } from '../fuel/fuel-section.component';
import { MaintenanceSectionComponent } from '../maintenance/maintenance-section.component';
import { OperationsSectionComponent } from '../operations/operations-section.component';
import { SearchSectionComponent } from '../search/search-section.component';
import { VehicleSectionComponent } from '../vehicles/vehicle-section.component';
import { describeFailure, isSessionEnded } from './feedback';
import { MemberSectionComponent } from './member-section.component';
import { roleNotices } from './labels';

/**
 * Garagem selecionada: o acesso é revalidado pela API a cada carregamento. Garagem inexistente, de outra família
 * ou com membership revogada aparece como "Garagem não encontrada", sem dados residuais.
 */
@Component({
  selector: 'gm-garage-detail',
  standalone: true,
  imports: [
    RouterLink,
    SearchSectionComponent,
    GmEmptyState,
    GmStatus,
    VehicleSectionComponent,
    ExpenseSectionComponent,
    FuelSectionComponent,
    ChargingSectionComponent,
    MaintenanceSectionComponent,
    MemberSectionComponent,
    OperationsSectionComponent,
  ],
  template: `
    @if (loading) {
      <section class="page">
        <gm-empty-state kind="loading" title="Carregando garagem" />
      </section>
    } @else if (notFound) {
      <section class="page" aria-labelledby="garage-title">
        <h1 id="garage-title" tabindex="-1" #title>Garagem não encontrada</h1>
        <p class="muted">A garagem não existe ou você não tem mais acesso a ela.</p>
        <a class="text-link" routerLink="/garagens">Voltar às suas garagens</a>
      </section>
    } @else if (garage && role) {
      <section class="page" aria-labelledby="garage-title">
        <header class="page-header">
          <div>
            <p class="eyebrow">GARAGEM</p>
            <h1 id="garage-title" tabindex="-1" #title>{{ garage.attributes.name }}</h1>
            <p class="role-note">{{ roleNotice }}</p>
          </div>
        </header>
        <nav class="section-nav" aria-label="Seções da garagem">
          <a
            [routerLink]="['/garagens', garage.id]"
            [class.active]="section === 'vehicles'"
            [attr.aria-current]="section === 'vehicles' ? 'page' : null"
            >Veículos</a
          >
          <a
            [routerLink]="['/garagens', garage.id, 'abastecimentos']"
            [class.active]="section === 'fuel'"
            [attr.aria-current]="section === 'fuel' ? 'page' : null"
            >Abastecimentos</a
          >
          <a
            [routerLink]="['/garagens', garage.id, 'recargas']"
            [class.active]="section === 'charging'"
            [attr.aria-current]="section === 'charging' ? 'page' : null"
            >Recargas</a
          >
          <a
            [routerLink]="['/garagens', garage.id, 'despesas']"
            [class.active]="section === 'expenses'"
            [attr.aria-current]="section === 'expenses' ? 'page' : null"
            >Despesas</a
          >
          <a
            [routerLink]="['/garagens', garage.id, 'manutencao']"
            [class.active]="section === 'maintenance'"
            [attr.aria-current]="section === 'maintenance' ? 'page' : null"
            >Manutenção</a
          >
          <a
            [routerLink]="['/garagens', garage.id, 'busca']"
            [class.active]="section === 'search'"
            [attr.aria-current]="section === 'search' ? 'page' : null"
            >Busca</a
          >
          <a
            [routerLink]="['/garagens', garage.id, 'membros']"
            [class.active]="section === 'members'"
            [attr.aria-current]="section === 'members' ? 'page' : null"
            >Membros</a
          >
          @if (role === 'owner') {
            <a
              [routerLink]="['/garagens', garage.id, 'dados']"
              [class.active]="section === 'operations'"
              [attr.aria-current]="section === 'operations' ? 'page' : null"
              >Dados</a
            >
          }
        </nav>

        <div class="page-notice" role="status">
          @if (notice) {
            <gm-status tone="success" [label]="notice" />
          }
        </div>
        @if (error) {
          <gm-status class="page-error" role="alert" tone="error" [label]="error" />
        }

        @for (current of [generation]; track current) {
          @if (section === 'vehicles') {
            <gm-vehicle-section
              [garageId]="garage.id"
              [canWrite]="role !== 'reader'"
              (notice)="showNotice($event)"
              (failure)="showFailure($event)"
            />
          } @else if (section === 'fuel') {
            <gm-fuel-section
              [garageId]="garage.id"
              [canWrite]="role !== 'reader'"
              (notice)="showNotice($event)"
              (failure)="showFailure($event)"
            />
          } @else if (section === 'charging') {
            <gm-charging-section
              [garageId]="garage.id"
              [canWrite]="role !== 'reader'"
              (notice)="showNotice($event)"
              (failure)="showFailure($event)"
            />
          } @else if (section === 'maintenance') {
            <gm-maintenance-section
              [garageId]="garage.id"
              [canWrite]="role !== 'reader'"
              (notice)="showNotice($event)"
              (failure)="showFailure($event)"
            />
          } @else if (section === 'expenses') {
            <gm-expense-section
              [garageId]="garage.id"
              [canWrite]="role !== 'reader'"
              (notice)="showNotice($event)"
              (failure)="showFailure($event)"
            />
          } @else if (section === 'operations' && role === 'owner') {
            <gm-operations-section
              [garage]="garage"
              (failure)="showFailure($event)"
              (changed)="reload()"
              (deleted)="deletionRequested()"
            />
          } @else if (section === 'search') {
            <gm-search-section
              [garageId]="garage.id"
              [isOwner]="role === 'owner'"
              (failure)="showFailure($event)"
            />
          } @else {
            <gm-member-section
              [garage]="garage"
              [members]="members"
              [role]="role"
              [selfId]="selfId"
              (notice)="showNotice($event)"
              (failure)="showFailure($event)"
              (changed)="reload()"
            />
          }
        }
      </section>
    }
  `,
})
export class GarageDetailComponent implements OnInit {
  private readonly api = inject(GarageApi);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private readonly session = inject(SessionService);
  private readonly notices = inject(NoticeService);
  private readonly changeDetector = inject(ChangeDetectorRef);
  private readonly title = viewChild<ElementRef<HTMLElement>>('title');
  private readonly destroyRef = inject(DestroyRef);
  private readonly createdByNavigation = inject(Router).currentNavigation()?.id ?? -1;

  garage: Garage | null = null;
  members: Member[] = [];
  role: GarageRole | null = null;
  section:
    | 'vehicles'
    | 'fuel'
    | 'charging'
    | 'expenses'
    | 'maintenance'
    | 'search'
    | 'members'
    | 'operations' = 'vehicles';
  loading = true;
  notFound = false;
  notice = '';
  error = '';
  /** Incrementado ao reabrir a mesma tela: recria as seções e recarrega seus dados. */
  generation = 0;

  get selfId(): string {
    return this.session.session()?.userId ?? '';
  }

  get roleNotice(): string {
    return this.role ? roleNotices[this.role] : '';
  }

  async ngOnInit(): Promise<void> {
    const section: unknown = this.route.snapshot.data['section'];
    this.section =
      (
        ['members', 'expenses', 'fuel', 'charging', 'maintenance', 'search', 'operations'] as const
      ).find((candidate) => candidate === section) ?? 'vehicles';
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
      .subscribe(() => {
        this.generation += 1;
        void this.load(true);
      });
    await this.load(true);
  }

  async reload(): Promise<void> {
    await this.load(false);
  }

  showNotice(message: string): void {
    this.error = '';
    this.notice = message;
  }

  /** Pedido aceito (202): a garagem já não está disponível para ninguém; volta à lista com o aviso. */
  deletionRequested(): void {
    this.notices.set(
      `Exclusão de "${this.garage?.attributes.name ?? 'garagem'}" solicitada. Os dados serão eliminados em até 30 dias.`,
    );
    void this.router.navigateByUrl('/garagens');
  }

  showFailure(error: unknown): void {
    if (isSessionEnded(error)) {
      this.session.clear();
      void this.router.navigateByUrl('/');
      return;
    }
    if (error instanceof ApiError && error.status === 404) {
      // Acesso revogado durante a sessão: nada da garagem permanece na tela.
      void this.load(true);
      return;
    }
    this.notice = '';
    this.error = describeFailure(error);
  }

  private async load(focusTitle: boolean): Promise<void> {
    const garageId = this.route.snapshot.paramMap.get('garageId') ?? '';
    try {
      const [garage, members] = await Promise.all([
        this.api.getGarage(garageId),
        this.api.listMembers(garageId),
      ]);
      const self = members.find(
        (member) => member.id === this.selfId && member.attributes.state === 'active',
      );
      this.garage = garage;
      this.members = members.filter((member) => member.attributes.state === 'active');
      this.role = self?.attributes.role ?? null;
      this.notFound = this.role === null;
    } catch (error: unknown) {
      this.garage = null;
      this.members = [];
      this.role = null;
      if (isSessionEnded(error)) {
        this.showFailure(error);
        return;
      }
      this.notFound = error instanceof ApiError && error.status === 404;
      if (!this.notFound) this.error = describeFailure(error);
      if (error instanceof TypeError) this.notFound = true;
    } finally {
      this.loading = false;
      this.changeDetector.detectChanges();
      if (focusTitle) this.title()?.nativeElement.focus();
    }
  }
}
