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
import { NgTemplateOutlet } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ApiError } from '../../core/api-contract';
import { GarageApi, Vehicle } from '../../core/garage-api';
import {
  Commitment,
  CommitmentKind,
  Maintenance,
  MaintenanceApi,
  MaintenanceInput,
  MaintenanceKind,
  Plan,
  Reminder,
  ScheduleLimits,
} from '../../core/maintenance-api';
import { newUuid } from '../../core/uuid';
import {
  GmButton,
  GmEmptyState,
  GmField,
  GmSelect,
  GmStatus,
  type SelectOption,
} from '../../design-system';
import {
  formatAmountInput,
  formatBrl,
  formatDate,
  maximumAmountMinor,
  parseAmount,
  parseDate,
  todayLocal,
} from '../expenses/money';
import { formatOdometer, formatOdometerInput, parseOdometer } from '../fuel/fuel-format';
import { AttachmentPanelComponent } from '../documents/attachment-panel.component';
import { ConfirmDialog } from '../garages/confirm-dialog.component';
import { focusFirstField } from '../garages/feedback';
import { ReminderListComponent, dueText } from '../reminders/reminder-list.component';

type Editor = 'maintenance' | 'plan' | 'commitment' | null;

interface MaintenanceForm {
  vehicleId: string;
  kind: string;
  description: string;
  date: string;
  odometer: string;
  amount: string;
  planId: string;
}

interface ScheduleForm {
  vehicleId: string;
  kind: string;
  title: string;
  dueOn: string;
  dueKm: string;
  months: string;
  km: string;
}

const maintenanceKinds: readonly SelectOption[] = [
  { value: 'preventive', label: 'Preventiva' },
  { value: 'corrective', label: 'Corretiva' },
];

const commitmentKinds: readonly SelectOption[] = [
  { value: 'insurance', label: 'Seguro' },
  { value: 'licensing', label: 'Licenciamento' },
  { value: 'inspection', label: 'Vistoria' },
  { value: 'other', label: 'Outro' },
];

const conflictMessage =
  'Este item foi alterado por outra pessoa. A lista foi atualizada; revise e tente novamente.';

/**
 * Manutenção e compromissos (US4): lembretes com critério explícito e a última leitura registrada, planos por data e/ou
 * quilometragem, compromissos com conclusão e próximo ciclo a partir dela, e manutenção realizada com custo único em
 * Despesas. Não apresenta previsão mecânica nem quilometragem estimada; não usa push.
 */
@Component({
  selector: 'gm-maintenance-section',
  standalone: true,
  imports: [
    FormsModule,
    NgTemplateOutlet,
    GmButton,
    GmEmptyState,
    GmField,
    GmSelect,
    GmStatus,
    ConfirmDialog,
    ReminderListComponent,
    AttachmentPanelComponent,
  ],
  template: `
    @if (loading) {
      <gm-empty-state kind="loading" title="Carregando manutenção" />
    }
    <section class="garage-section" aria-labelledby="maintenance-title" [hidden]="loading">
      <div class="section-header">
        <h2 id="maintenance-title">Manutenção</h2>
        @if (canWrite() && activeVehicles.length > 0) {
          <button gm-button #addButton type="button" (click)="openMaintenance(null)">
            Registrar manutenção
          </button>
        }
      </div>

      @if (!loading && activeVehicles.length === 0) {
        <gm-empty-state
          title="Cadastre um veículo para acompanhar a manutenção"
          [detail]="
            canWrite()
              ? 'Planos, compromissos e manutenções pertencem a um veículo ativo.'
              : 'Quem edita a garagem pode cadastrar veículos.'
          "
        />
      }

      @if (alert) {
        <gm-status class="page-error" role="alert" tone="error" [label]="alert" />
      }

      <gm-reminder-list [reminders]="reminders" />

      @if (editor === 'maintenance') {
        <form
          #panel
          class="panel form-panel"
          aria-labelledby="maintenance-form-title"
          (ngSubmit)="saveMaintenance()"
          novalidate
        >
          <h3 id="maintenance-form-title">
            {{ editingMaintenance ? 'Corrigir manutenção' : 'Nova manutenção' }}
          </h3>
          <div class="form-grid">
            <div class="expense-choice" data-field="vehicleId">
              <gm-select
                label="Veículo"
                name="vehicleId"
                [(ngModel)]="maintenanceForm.vehicleId"
                [options]="vehicleOptions"
              />
              @if (errors['vehicleId']) {
                <span class="gm-field-error">{{ errors['vehicleId'] }}</span>
              }
            </div>
            <div class="expense-choice" data-field="kind">
              <gm-select
                label="Tipo"
                name="kind"
                [(ngModel)]="maintenanceForm.kind"
                [options]="maintenanceKinds"
              />
              @if (errors['kind']) {
                <span class="gm-field-error">{{ errors['kind'] }}</span>
              }
            </div>
            <gm-field
              data-field="description"
              label="Descrição"
              name="description"
              [(ngModel)]="maintenanceForm.description"
              [maxlength]="500"
              [error]="errors['description'] ?? null"
            />
            <gm-field
              data-field="date"
              label="Data"
              name="date"
              [(ngModel)]="maintenanceForm.date"
              [maxlength]="10"
              placeholder="dd/mm/aaaa"
              [error]="errors['date'] ?? null"
            />
            <gm-field
              data-field="odometer"
              label="Odômetro (km)"
              name="odometer"
              [(ngModel)]="maintenanceForm.odometer"
              [maxlength]="9"
              [error]="errors['odometer'] ?? null"
            />
            <gm-field
              data-field="amount"
              label="Valor (R$)"
              name="amount"
              [(ngModel)]="maintenanceForm.amount"
              [maxlength]="17"
              placeholder="Opcional"
              [error]="errors['amount'] ?? null"
            />
            <div class="expense-choice">
              <gm-select
                label="Plano"
                name="planId"
                [(ngModel)]="maintenanceForm.planId"
                [options]="planOptions(maintenanceForm.vehicleId)"
              />
            </div>
          </div>
          <div class="form-actions">
            <button gm-button type="submit" [loading]="busy" [disabled]="busy">
              Salvar manutenção
            </button>
            <button gm-button variant="text" type="button" (click)="closeEditor()">Cancelar</button>
          </div>
        </form>
      }

      <section class="panel schedule-panel" aria-labelledby="plans-title">
        <div class="section-header">
          <h3 id="plans-title">Planos</h3>
          @if (canWrite() && activeVehicles.length > 0) {
            <button
              gm-button
              variant="secondary"
              type="button"
              (click)="openSchedule('plan', null)"
            >
              Novo plano
            </button>
          }
        </div>
        @if (editor === 'plan') {
          <ng-container *ngTemplateOutlet="scheduleTemplate" />
        }
        @if (plans.length === 0) {
          <p class="muted">Nenhum plano cadastrado.</p>
        } @else {
          <ul class="schedule-list" aria-label="Planos">
            @for (plan of plans; track plan.id) {
              <li class="schedule-item">
                <div>
                  <strong>{{ plan.attributes.title }}</strong>
                  <span class="muted"> · {{ vehicleLabel(plan.attributes.vehicleId) }}</span>
                  <p>{{ due(plan.attributes) }}</p>
                  @if (recurrence(plan.attributes); as text) {
                    <p class="muted">{{ text }}</p>
                  }
                </div>
                <div class="item-actions">
                  <gm-status
                    [tone]="plan.attributes.state === 'active' ? 'info' : 'neutral'"
                    [label]="planState(plan)"
                  />
                  @if (canWrite() && plan.attributes.state !== 'completed') {
                    <button
                      gm-button
                      variant="ghost"
                      type="button"
                      [attr.aria-label]="'Corrigir plano ' + plan.attributes.title"
                      (click)="openSchedule('plan', plan)"
                    >
                      Corrigir
                    </button>
                  }
                </div>
              </li>
            }
          </ul>
        }
      </section>

      <section class="panel schedule-panel" aria-labelledby="commitments-title">
        <div class="section-header">
          <h3 id="commitments-title">Compromissos</h3>
          @if (canWrite() && activeVehicles.length > 0) {
            <button
              gm-button
              variant="secondary"
              type="button"
              (click)="openSchedule('commitment', null)"
            >
              Novo compromisso
            </button>
          }
        </div>
        @if (editor === 'commitment') {
          <ng-container *ngTemplateOutlet="scheduleTemplate" />
        }
        @if (commitments.length === 0) {
          <p class="muted">Nenhum compromisso cadastrado.</p>
        } @else {
          <ul class="schedule-list" aria-label="Compromissos">
            @for (commitment of commitments; track commitment.id) {
              <li class="schedule-item">
                <div>
                  <strong>{{ commitment.attributes.title }}</strong>
                  <span class="muted">
                    · {{ commitmentKind(commitment) }} ·
                    {{ vehicleLabel(commitment.attributes.vehicleId) }}</span
                  >
                  <p>{{ due(commitment.attributes) }}</p>
                </div>
                <div class="item-actions">
                  <gm-status
                    [tone]="
                      commitment.attributes.state === 'completed'
                        ? 'success'
                        : commitment.attributes.state === 'active'
                          ? 'info'
                          : 'neutral'
                    "
                    [label]="commitmentState(commitment)"
                  />
                  @if (canWrite() && commitment.attributes.state === 'active') {
                    <button
                      gm-button
                      variant="secondary"
                      type="button"
                      [attr.aria-label]="'Concluir ' + commitment.attributes.title"
                      (click)="askCompletion(commitment, $event)"
                    >
                      Concluir
                    </button>
                  }
                </div>
              </li>
            }
          </ul>
        }
      </section>

      @if (records.length === 0) {
        <gm-empty-state title="Nenhuma manutenção registrada" />
      } @else {
        <div class="table-scroll" tabindex="0" role="region" aria-label="Tabela de manutenções">
          <table class="expense-table fuel-table">
            <caption class="gm-sr-only">
              Manutenções
            </caption>
            <thead>
              <tr>
                <th scope="col">Data</th>
                <th scope="col">Veículo</th>
                <th scope="col">Tipo</th>
                <th scope="col">Descrição</th>
                <th scope="col" class="numeric">Odômetro</th>
                <th scope="col" class="numeric">Valor</th>
                <th scope="col">Plano</th>
                <th scope="col">Ações</th>
              </tr>
            </thead>
            <tbody>
              @for (record of records; track record.id) {
                <tr>
                  <td>{{ date(record.attributes.completedOn) }}</td>
                  <td>{{ vehicleLabel(record.attributes.vehicleId) }}</td>
                  <td>
                    {{ record.attributes.kind === 'preventive' ? 'Preventiva' : 'Corretiva' }}
                  </td>
                  <td class="fuel-station">{{ record.attributes.description }}</td>
                  <td class="numeric">{{ odometer(record.attributes.odometerKm) }}</td>
                  <td class="numeric">
                    {{
                      record.attributes.amountMinor === null
                        ? '—'
                        : brl(record.attributes.amountMinor)
                    }}
                  </td>
                  <td>{{ planLabel(record.attributes.planId) }}</td>
                  <td>
                    <div class="item-actions">
                      @if (canWrite()) {
                        <button
                          gm-button
                          variant="ghost"
                          type="button"
                          [attr.aria-label]="
                            'Corrigir manutenção de ' + date(record.attributes.completedOn)
                          "
                          (click)="openMaintenance(record)"
                        >
                          Corrigir
                        </button>
                      }
                      <button
                        gm-button
                        variant="text"
                        type="button"
                        [attr.aria-label]="'Comprovantes de ' + record.attributes.description"
                        [attr.aria-expanded]="attachmentsFor?.id === record.id"
                        (click)="toggleAttachments(record)"
                      >
                        Comprovantes
                      </button>
                    </div>
                  </td>
                </tr>
              }
            </tbody>
          </table>
        </div>
      }

      @if (attachmentsFor; as parent) {
        <gm-attachment-panel
          [garageId]="garageId()"
          parentKind="maintenance"
          [parentId]="parent.id"
          [parentLabel]="parent.attributes.description"
          [canWrite]="canWrite()"
          (closed)="attachmentsFor = null"
          (notice)="notice.emit($event)"
          (failure)="failure.emit($event)"
        />
      }

      <gm-confirm-dialog
        #completionDialog
        title="Concluir compromisso"
        confirmLabel="Concluir"
        [closeOnConfirm]="false"
        [detail]="completionDetail"
        (confirmed)="complete()"
      >
        <div class="form-grid dialog-fields">
          <gm-field
            label="Data da conclusão"
            name="completedOn"
            [(ngModel)]="completionForm.date"
            [maxlength]="10"
            placeholder="dd/mm/aaaa"
            [error]="completionErrors['date'] ?? null"
          />
          <gm-field
            label="Odômetro (km)"
            name="completedKm"
            [(ngModel)]="completionForm.odometer"
            [maxlength]="9"
            [error]="completionErrors['odometer'] ?? null"
          />
        </div>
      </gm-confirm-dialog>

      <ng-template #scheduleTemplate>
        <form
          #panel
          class="form-panel"
          [attr.aria-labelledby]="'schedule-form-title'"
          (ngSubmit)="saveSchedule()"
          novalidate
        >
          <h4 id="schedule-form-title">{{ scheduleTitle() }}</h4>
          <div class="form-grid">
            <div class="expense-choice" data-field="vehicleId">
              <gm-select
                label="Veículo"
                name="scheduleVehicle"
                [(ngModel)]="scheduleForm.vehicleId"
                [options]="vehicleOptions"
              />
              @if (errors['vehicleId']) {
                <span class="gm-field-error">{{ errors['vehicleId'] }}</span>
              }
            </div>
            @if (editor === 'commitment') {
              <div class="expense-choice" data-field="kind">
                <gm-select
                  label="Tipo"
                  name="scheduleKind"
                  [(ngModel)]="scheduleForm.kind"
                  [options]="commitmentKinds"
                />
                @if (errors['kind']) {
                  <span class="gm-field-error">{{ errors['kind'] }}</span>
                }
              </div>
            }
            <gm-field
              data-field="title"
              label="Título"
              name="scheduleTitle"
              [(ngModel)]="scheduleForm.title"
              [maxlength]="200"
              [error]="errors['title'] ?? null"
            />
            <gm-field
              data-field="dueOn"
              label="Vence em"
              name="scheduleDueOn"
              [(ngModel)]="scheduleForm.dueOn"
              [maxlength]="10"
              placeholder="dd/mm/aaaa"
              [error]="errors['dueOn'] ?? null"
            />
            <gm-field
              data-field="dueKm"
              label="Vence aos (km)"
              name="scheduleDueKm"
              [(ngModel)]="scheduleForm.dueKm"
              [maxlength]="9"
              [error]="errors['dueKm'] ?? null"
            />
            <gm-field
              data-field="months"
              label="Repetir a cada (meses)"
              name="scheduleMonths"
              [(ngModel)]="scheduleForm.months"
              [maxlength]="3"
              [error]="errors['months'] ?? null"
            />
            <gm-field
              data-field="km"
              label="Repetir a cada (km)"
              name="scheduleKm"
              [(ngModel)]="scheduleForm.km"
              [maxlength]="9"
              [error]="errors['km'] ?? null"
            />
          </div>
          <div class="form-actions">
            <button gm-button type="submit" [loading]="busy" [disabled]="busy">
              {{ editor === 'plan' ? 'Salvar plano' : 'Salvar compromisso' }}
            </button>
            <button gm-button variant="text" type="button" (click)="closeEditor()">Cancelar</button>
          </div>
        </form>
      </ng-template>
    </section>
  `,
})
export class MaintenanceSectionComponent implements OnInit {
  readonly garageId = input.required<string>();
  readonly canWrite = input(false);
  readonly notice = output<string>();
  readonly failure = output<unknown>();

  protected readonly maintenanceKinds = maintenanceKinds;
  protected readonly commitmentKinds = commitmentKinds;
  private readonly api = inject(MaintenanceApi);
  private readonly garageApi = inject(GarageApi);
  private readonly changeDetector = inject(ChangeDetectorRef);
  private readonly panel = viewChild<ElementRef<HTMLElement>>('panel');
  private readonly addButton = viewChild<string, ElementRef<HTMLElement>>('addButton', {
    read: ElementRef,
  });
  private readonly completionDialog = viewChild.required<ConfirmDialog>('completionDialog');

  vehicles: Vehicle[] = [];
  activeVehicles: Vehicle[] = [];
  vehicleOptions: SelectOption[] = [];
  records: Maintenance[] = [];
  /** Manutenção cujos comprovantes estão abertos. */
  attachmentsFor: Maintenance | null = null;
  plans: Plan[] = [];
  commitments: Commitment[] = [];
  reminders: Reminder[] = [];
  loading = true;
  busy = false;
  editor: Editor = null;
  editingMaintenance: Maintenance | null = null;
  editingPlan: Plan | null = null;
  maintenanceForm: MaintenanceForm = this.emptyMaintenance();
  scheduleForm: ScheduleForm = this.emptySchedule();
  completionForm = { date: '', odometer: '' };
  completionErrors: Record<string, string> = {};
  completionDetail: string | null = null;
  errors: Record<string, string> = {};
  alert = '';
  private completing: Commitment | null = null;
  private completionKey = newUuid();
  private createKey = newUuid();

  async ngOnInit(): Promise<void> {
    await this.load();
  }

  protected date(iso: string): string {
    return formatDate(iso);
  }

  protected odometer(km: number): string {
    return formatOdometer(km);
  }

  protected brl(amount: number): string {
    return formatBrl(amount);
  }

  protected due(limits: ScheduleLimits): string {
    return dueText(limits.dueOn, limits.dueKm);
  }

  protected recurrence(limits: ScheduleLimits): string | null {
    const parts: string[] = [];
    if (limits.intervalMonths)
      parts.push(`${limits.intervalMonths} ${limits.intervalMonths === 1 ? 'mês' : 'meses'}`);
    if (limits.intervalKm) parts.push(formatOdometer(limits.intervalKm));
    return parts.length > 0 ? `Repete a cada ${parts.join(' ou ')}, a partir da conclusão` : null;
  }

  protected planState(plan: Plan): string {
    return { active: 'Ativo', paused: 'Pausado', completed: 'Concluído' }[plan.attributes.state];
  }

  protected commitmentState(commitment: Commitment): string {
    const { state, completedOn } = commitment.attributes;
    if (state === 'completed' && completedOn) return `Concluído em ${formatDate(completedOn)}`;
    return state === 'cancelled' ? 'Cancelado' : 'Ativo';
  }

  protected commitmentKind(commitment: Commitment): string {
    return commitmentKinds.find((kind) => kind.value === commitment.attributes.kind)?.label ?? '';
  }

  protected vehicleLabel(vehicleId: string): string {
    return this.vehicles.find((vehicle) => vehicle.id === vehicleId)?.attributes.label ?? '—';
  }

  protected planLabel(planId: string | null): string {
    return planId ? (this.plans.find((plan) => plan.id === planId)?.attributes.title ?? '—') : '—';
  }

  /** "Nenhum" e os planos ativos do veículo; na correção, só o plano já ligado (o plano não muda). */
  protected planOptions(vehicleId: string): SelectOption[] {
    if (this.editingMaintenance) {
      const current = this.editingMaintenance.attributes.planId;
      return current
        ? [{ value: current, label: this.planLabel(current) }]
        : [{ value: '', label: 'Nenhum' }];
    }
    return [
      { value: '', label: 'Nenhum' },
      ...this.plans
        .filter(
          (plan) => plan.attributes.state === 'active' && plan.attributes.vehicleId === vehicleId,
        )
        .map((plan) => ({ value: plan.id, label: plan.attributes.title })),
    ];
  }

  protected scheduleTitle(): string {
    if (this.editor === 'plan') return this.editingPlan ? 'Corrigir plano' : 'Novo plano';
    return 'Novo compromisso';
  }

  toggleAttachments(record: Maintenance): void {
    this.attachmentsFor = this.attachmentsFor?.id === record.id ? null : record;
  }

  openMaintenance(record: Maintenance | null): void {
    this.reset('maintenance');
    this.editingMaintenance = record;
    this.maintenanceForm = record
      ? {
          vehicleId: record.attributes.vehicleId,
          kind: record.attributes.kind,
          description: record.attributes.description,
          date: formatDate(record.attributes.completedOn),
          odometer: formatOdometerInput(record.attributes.odometerKm),
          amount:
            record.attributes.amountMinor === null
              ? ''
              : formatAmountInput(record.attributes.amountMinor),
          planId: record.attributes.planId ?? '',
        }
      : this.emptyMaintenance();
    this.focusPanel();
  }

  openSchedule(kind: 'plan' | 'commitment', plan: Plan | null): void {
    this.reset(kind);
    this.editingPlan = plan;
    this.scheduleForm = plan
      ? {
          vehicleId: plan.attributes.vehicleId,
          kind: '',
          title: plan.attributes.title,
          dueOn: plan.attributes.dueOn ? formatDate(plan.attributes.dueOn) : '',
          dueKm: plan.attributes.dueKm === null ? '' : formatOdometerInput(plan.attributes.dueKm),
          months: plan.attributes.intervalMonths?.toString() ?? '',
          km:
            plan.attributes.intervalKm === null
              ? ''
              : formatOdometerInput(plan.attributes.intervalKm),
        }
      : this.emptySchedule();
    this.focusPanel();
  }

  closeEditor(): void {
    this.editor = null;
    this.editingMaintenance = null;
    this.editingPlan = null;
    this.errors = {};
    this.alert = '';
    this.focusAddButton();
  }

  async saveMaintenance(): Promise<void> {
    const input = this.validateMaintenance();
    if (!input)
      return this.showErrors(['vehicleId', 'kind', 'description', 'date', 'odometer', 'amount']);
    const editing = this.editingMaintenance;
    await this.run(
      () =>
        editing
          ? this.api.updateMaintenance(this.garageId(), editing, input)
          : this.api.createMaintenance(this.garageId(), input, this.createKey),
      'Manutenção salva',
      !!editing,
    );
  }

  async saveSchedule(): Promise<void> {
    const limits = this.validateSchedule();
    if (!limits)
      return this.showErrors(['vehicleId', 'kind', 'title', 'dueOn', 'dueKm', 'months', 'km']);
    if (this.editor === 'plan') {
      const editing = this.editingPlan;
      const state = editing?.attributes.state ?? 'active';
      await this.run(
        () =>
          editing
            ? this.api.updatePlan(this.garageId(), editing, { ...limits, state })
            : this.api.createPlan(this.garageId(), { ...limits, state }, this.createKey),
        'Plano salvo',
        !!editing,
      );
    } else {
      const kind = this.scheduleForm.kind as CommitmentKind;
      await this.run(
        () =>
          this.api.createCommitment(
            this.garageId(),
            { ...limits, kind, state: 'active' },
            this.createKey,
          ),
        'Compromisso salvo',
        false,
      );
    }
  }

  askCompletion(commitment: Commitment, event: Event): void {
    this.completing = commitment;
    this.alert = '';
    this.completionErrors = {};
    this.completionKey = newUuid();
    this.completionForm = { date: todayLocal(), odometer: '' };
    this.completionDetail = `${commitment.attributes.title}: informe quando foi feito. Com repetição, o próximo vencimento parte desta conclusão.`;
    this.changeDetector.detectChanges();
    this.completionDialog().open(event.currentTarget);
  }

  async complete(): Promise<void> {
    const commitment = this.completing;
    if (!commitment) return;
    const completedOn = parseDate(this.completionForm.date);
    const odometerKm = this.completionForm.odometer.trim()
      ? parseOdometer(this.completionForm.odometer)
      : null;
    this.completionErrors = {};
    if (!completedOn) this.completionErrors['date'] = 'Informe a data no formato dd/mm/aaaa.';
    if (odometerKm === null) this.completionErrors['odometer'] = 'Informe o odômetro.';
    if (!completedOn || odometerKm === null) {
      this.changeDetector.detectChanges();
      return;
    }
    try {
      await this.api.completeCommitment(
        this.garageId(),
        commitment,
        { completedOn, odometerKm },
        this.completionKey,
      );
      this.completionDialog().close();
      this.completing = null;
      this.notice.emit('Compromisso concluído');
    } catch (error: unknown) {
      this.completionDialog().close();
      if (error instanceof ApiError && error.kind === 'conflict') {
        this.alert = conflictMessage;
      } else if (!(error instanceof ApiError && error.recoverable)) {
        this.failure.emit(error);
      } else {
        this.alert =
          'Não foi possível confirmar a conclusão por falta de conexão. Tente de novo: ela não será duplicada.';
      }
    } finally {
      await this.load();
    }
  }

  private async run(
    save: () => Promise<unknown>,
    message: string,
    editing: boolean,
  ): Promise<void> {
    this.busy = true;
    this.alert = '';
    try {
      await save();
      this.editor = null;
      this.editingMaintenance = null;
      this.editingPlan = null;
      this.notice.emit(message);
      await this.load();
      this.focusAddButton();
    } catch (error: unknown) {
      if (error instanceof ApiError && error.kind === 'conflict' && editing) {
        this.editor = null;
        this.alert = conflictMessage;
        await this.load();
      } else if (error instanceof ApiError && error.recoverable) {
        this.alert =
          'Não foi possível confirmar o salvamento por falta de conexão. Salve de novo: nada será duplicado.';
      } else {
        this.createKey = newUuid();
        this.failure.emit(error);
      }
    } finally {
      this.busy = false;
      this.changeDetector.detectChanges();
    }
  }

  private validateMaintenance(): MaintenanceInput | null {
    const form = this.maintenanceForm;
    const errors: Record<string, string> = {};
    const completedOn = parseDate(form.date);
    const odometerKm = form.odometer.trim() ? parseOdometer(form.odometer) : null;
    const amount = form.amount.trim() ? parseAmount(form.amount) : null;
    if (!this.vehicleOptions.some((option) => option.value === form.vehicleId))
      errors['vehicleId'] = 'Escolha o veículo.';
    if (!maintenanceKinds.some((option) => option.value === form.kind))
      errors['kind'] = 'Escolha o tipo.';
    if (!form.description.trim()) errors['description'] = 'Informe a descrição.';
    if (!completedOn) errors['date'] = 'Informe uma data válida no formato dd/mm/aaaa.';
    if (odometerKm === null) errors['odometer'] = 'Informe o odômetro.';
    if (form.amount.trim() && (amount === null || amount <= 0 || amount > maximumAmountMinor)) {
      errors['amount'] = 'Informe o valor em reais, por exemplo 250,00, ou deixe em branco.';
    }
    this.errors = errors;
    if (Object.keys(errors).length > 0 || !completedOn || odometerKm === null) return null;
    const input: MaintenanceInput = {
      vehicleId: form.vehicleId,
      kind: form.kind as MaintenanceKind,
      description: form.description.trim(),
      completedOn,
      odometerKm,
      planId: form.planId || null,
    };
    return amount === null ? input : { ...input, amountMinor: amount };
  }

  private validateSchedule(): ScheduleLimits | null {
    const form = this.scheduleForm;
    const errors: Record<string, string> = {};
    const dueOn = form.dueOn.trim() ? parseDate(form.dueOn) : null;
    const dueKm = form.dueKm.trim() ? parseOdometer(form.dueKm) : null;
    const months = form.months.trim() ? Number(form.months.trim()) : null;
    const km = form.km.trim() ? parseOdometer(form.km) : null;
    if (!this.vehicleOptions.some((option) => option.value === form.vehicleId))
      errors['vehicleId'] = 'Escolha o veículo.';
    if (
      this.editor === 'commitment' &&
      !commitmentKinds.some((option) => option.value === form.kind)
    ) {
      errors['kind'] = 'Escolha o tipo.';
    }
    if (!form.title.trim()) errors['title'] = 'Informe o título.';
    if (form.dueOn.trim() && !dueOn) errors['dueOn'] = 'Informe a data no formato dd/mm/aaaa.';
    if (form.dueKm.trim() && dueKm === null)
      errors['dueKm'] = 'Informe a quilometragem em km inteiros.';
    if (!form.dueOn.trim() && !form.dueKm.trim())
      errors['dueOn'] = 'Informe a data, a quilometragem ou as duas.';
    if (months !== null && (!Number.isInteger(months) || months < 1 || months > 120)) {
      errors['months'] = 'Informe de 1 a 120 meses.';
    } else if (months !== null && !form.dueOn.trim()) {
      errors['months'] = 'Repetir por meses exige a data de vencimento.';
    }
    if (form.km.trim() && (km === null || km < 1 || km > 1_000_000)) {
      errors['km'] = 'Informe de 1 a 1.000.000 km.';
    } else if (km !== null && !form.dueKm.trim()) {
      errors['km'] = 'Repetir por km exige a quilometragem de vencimento.';
    }
    this.errors = errors;
    if (Object.keys(errors).length > 0) return null;
    return {
      vehicleId: form.vehicleId,
      title: form.title.trim(),
      dueOn,
      dueKm,
      intervalMonths: months,
      intervalKm: km,
    };
  }

  private showErrors(order: string[]): void {
    this.changeDetector.detectChanges();
    const first = order.find((name) => this.errors[name]);
    if (!first) return;
    setTimeout(() =>
      this.panel()
        ?.nativeElement.querySelector<HTMLElement>(`[data-field="${first}"]`)
        ?.querySelector<HTMLElement>('input, select')
        ?.focus(),
    );
  }

  private reset(editor: Editor): void {
    this.editor = editor;
    this.errors = {};
    this.alert = '';
    this.createKey = newUuid();
  }

  private focusPanel(): void {
    this.changeDetector.detectChanges();
    focusFirstField(this.panel()?.nativeElement);
  }

  private emptyMaintenance(): MaintenanceForm {
    const only = this.activeVehicles?.length === 1 ? this.activeVehicles[0].id : '';
    return {
      vehicleId: only,
      kind: '',
      description: '',
      date: todayLocal(),
      odometer: '',
      amount: '',
      planId: '',
    };
  }

  private emptySchedule(): ScheduleForm {
    const only = this.activeVehicles?.length === 1 ? this.activeVehicles[0].id : '';
    return { vehicleId: only, kind: '', title: '', dueOn: '', dueKm: '', months: '', km: '' };
  }

  private async load(): Promise<void> {
    const garageId = this.garageId();
    try {
      const [vehicles, records, plans, commitments, reminders] = await Promise.all([
        this.garageApi.listVehicles(garageId),
        this.api.listMaintenance(garageId),
        this.api.listPlans(garageId),
        this.api.listCommitments(garageId),
        this.api.listReminders(garageId),
      ]);
      this.vehicles = vehicles;
      this.activeVehicles = vehicles.filter((vehicle) => vehicle.attributes.state === 'active');
      this.vehicleOptions = this.activeVehicles.map((vehicle) => ({
        value: vehicle.id,
        label: vehicle.attributes.label,
      }));
      this.records = records;
      const open = this.attachmentsFor;
      this.attachmentsFor = open ? (records.find((item) => item.id === open.id) ?? null) : null;
      this.plans = plans;
      this.commitments = commitments;
      this.reminders = reminders;
    } catch (error: unknown) {
      this.failure.emit(error);
    } finally {
      this.loading = false;
      this.changeDetector.detectChanges();
    }
  }

  private focusAddButton(): void {
    setTimeout(() => this.addButton()?.nativeElement.focus());
  }
}
