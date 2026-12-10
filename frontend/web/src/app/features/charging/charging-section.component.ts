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
import { ApiError } from '../../core/api-contract';
import {
  ChargeSource,
  ChargingApi,
  ElectricCharge,
  ElectricChargeInput,
  ElectricityTariff,
  isHomeTariffMissing,
} from '../../core/charging-api';
import { ExpenseApi, Summary } from '../../core/expense-api';
import { GarageApi, Vehicle } from '../../core/garage-api';
import { newUuid } from '../../core/uuid';
import {
  GmButton,
  GmCheckbox,
  GmEmptyState,
  GmField,
  GmSelect,
  GmStatus,
  type SelectOption,
} from '../../design-system';
import { SummaryPanelComponent } from '../dashboard/summary-panel.component';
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
import { ConfirmDialog } from '../garages/confirm-dialog.component';
import { focusFirstField } from '../garages/feedback';
import { formatEnergy, formatEnergyInput, maximumEnergyWh, parseEnergy } from './charging-format';

interface ChargeForm {
  vehicleId: string;
  date: string;
  odometer: string;
  energy: string;
  source: ChargeSource;
  amount: string;
  fullAtEnd: boolean;
  station: string;
}

type FieldErrors = Partial<Record<keyof ChargeForm, string>>;

const fieldOrder: readonly (keyof ChargeForm)[] = [
  'vehicleId',
  'date',
  'odometer',
  'energy',
  'amount',
  'station',
];

const sourceOptions: readonly SelectOption[] = [
  { value: 'home', label: 'Casa' },
  { value: 'public', label: 'Pública' },
];

const conflictMessage =
  'Esta recarga foi alterada por outra pessoa. A lista foi atualizada; revise e tente novamente.';
const tariffMessage =
  'Não há tarifa doméstica vigente nessa data. Cadastre a tarifa doméstica ou registre a recarga como pública.';
const connectionMessage =
  'Não foi possível confirmar o salvamento por falta de conexão. Verifique a conexão e salve de novo: a mesma recarga não será duplicada.';

/**
 * Recargas de veículos elétricos (US8): tarifa doméstica por vigência (owner/editor cadastram, reader consulta),
 * histórico de sessões, registro em casa (custo pela tarifa vigente, calculado pela API) ou público (total informado,
 * mínimo R$ 0,01), correção com versão e anulação confirmada; o painel de totais mostra a eficiência com cobertura
 * explícita. Sem integração com carregador, operadora ou serviço externo.
 */
@Component({
  selector: 'gm-charging-section',
  standalone: true,
  imports: [
    FormsModule,
    GmButton,
    GmCheckbox,
    GmEmptyState,
    GmField,
    GmSelect,
    GmStatus,
    ConfirmDialog,
    SummaryPanelComponent,
  ],
  template: `
    @if (loading) {
      <gm-empty-state kind="loading" title="Carregando recargas" />
    }
    <section class="garage-section" aria-labelledby="charging-title" [hidden]="loading">
      <div class="section-header">
        <h2 id="charging-title">Recargas</h2>
        @if (canWrite() && !loading && evs.length > 0) {
          <button gm-button #addButton type="button" (click)="openForm(null)">
            Registrar recarga
          </button>
        }
      </div>

      @if (!loading && evs.length === 0) {
        <gm-empty-state
          title="Cadastre um veículo elétrico para registrar recargas"
          [detail]="
            canWrite()
              ? 'Recargas pertencem a um veículo elétrico ativo. Adicione um na seção Veículos.'
              : 'Quem edita a garagem pode cadastrar veículos.'
          "
        />
      }

      <section class="panel tariff-panel" aria-labelledby="tariff-title">
        <div class="section-header">
          <h3 id="tariff-title">Tarifa doméstica</h3>
          @if (canWrite() && !tariffFormOpen) {
            <button
              gm-button
              #tariffButton
              variant="secondary"
              type="button"
              (click)="openTariffForm()"
            >
              Nova tarifa
            </button>
          }
        </div>
        @if (currentTariff; as tariff) {
          <p class="tariff-current">
            <strong>{{ rate(tariff) }}/kWh</strong> desde {{ since(tariff) }}
          </p>
        } @else if (tariffs.length > 0) {
          <p class="tariff-current">Nenhuma tarifa doméstica vigente hoje.</p>
        } @else {
          <p class="tariff-current">Nenhuma tarifa doméstica cadastrada.</p>
        }
        @if (tariffFormOpen) {
          <form
            #tariffPanel
            class="form-panel"
            aria-labelledby="tariff-form-title"
            (ngSubmit)="saveTariff()"
            novalidate
          >
            <h4 id="tariff-form-title">Nova tarifa</h4>
            <div class="form-grid">
              <gm-field
                label="Vigência a partir de"
                name="effectiveFrom"
                [(ngModel)]="tariffForm.from"
                required
                [maxlength]="10"
                placeholder="dd/mm/aaaa"
                [error]="tariffErrors.from ?? null"
              />
              <gm-field
                label="Valor por kWh (R$)"
                name="rate"
                [(ngModel)]="tariffForm.rate"
                required
                [maxlength]="17"
                placeholder="0,89"
                [error]="tariffErrors.rate ?? null"
              />
            </div>
            <div class="form-actions">
              <button gm-button type="submit" [loading]="busy" [disabled]="busy">
                Salvar tarifa
              </button>
              <button gm-button variant="text" type="button" (click)="closeTariffForm()">
                Cancelar
              </button>
            </div>
          </form>
        }
        @if (tariffs.length > 0) {
          <ul class="tariff-history" aria-label="Histórico de tarifas">
            @for (tariff of tariffs; track tariff.id) {
              <li>{{ rate(tariff) }}/kWh a partir de {{ since(tariff) }}</li>
            }
          </ul>
        }
      </section>

      @if (alert) {
        <gm-status class="page-error" role="alert" tone="error" [label]="alert" />
      }

      @if (formOpen) {
        <form
          #panel
          class="panel form-panel"
          aria-labelledby="charge-form-title"
          (ngSubmit)="save()"
          novalidate
        >
          <h3 id="charge-form-title">{{ editing ? 'Corrigir recarga' : 'Nova recarga' }}</h3>
          <div class="form-grid">
            <div class="expense-choice" data-field="vehicleId">
              <gm-select
                label="Veículo"
                name="vehicleId"
                [(ngModel)]="form.vehicleId"
                [options]="formVehicles"
              />
              @if (errors.vehicleId) {
                <span class="gm-field-error">{{ errors.vehicleId }}</span>
              }
            </div>
            <gm-field
              data-field="date"
              label="Data"
              name="date"
              [(ngModel)]="form.date"
              required
              [maxlength]="10"
              placeholder="dd/mm/aaaa"
              [error]="errors.date ?? null"
            />
            <gm-field
              data-field="odometer"
              label="Odômetro (km)"
              name="odometer"
              [(ngModel)]="form.odometer"
              required
              [maxlength]="9"
              placeholder="20.000"
              [error]="errors.odometer ?? null"
            />
            <gm-field
              data-field="energy"
              label="Energia (kWh)"
              name="energy"
              [(ngModel)]="form.energy"
              required
              [maxlength]="9"
              placeholder="40,000"
              [error]="errors.energy ?? null"
            />
            <div class="expense-choice">
              <gm-select label="Tipo" name="source" [(ngModel)]="form.source" [options]="sources" />
              @if (form.source === 'home') {
                <span class="gm-help"
                  >Em casa, o valor é calculado pela tarifa vigente na data.</span
                >
              }
            </div>
            @if (form.source === 'public') {
              <gm-field
                data-field="amount"
                label="Valor (R$)"
                name="amount"
                [(ngModel)]="form.amount"
                required
                [maxlength]="17"
                placeholder="0,00"
                [error]="errors.amount ?? null"
              />
            }
            <gm-checkbox label="Bateria cheia" name="fullAtEnd" [(ngModel)]="form.fullAtEnd" />
            <gm-field
              data-field="station"
              label="Ponto"
              name="station"
              [(ngModel)]="form.station"
              [maxlength]="200"
              [error]="errors.station ?? null"
            />
          </div>
          <div class="form-actions">
            <button gm-button type="submit" [loading]="busy" [disabled]="busy">
              Salvar recarga
            </button>
            <button gm-button variant="text" type="button" (click)="closeForm()">Cancelar</button>
          </div>
        </form>
      }

      <gm-summary-panel [summary]="summary" />

      @if (charges.length === 0) {
        <gm-empty-state
          title="Nenhuma recarga registrada"
          [detail]="
            canWrite() && evs.length > 0
              ? 'Registre duas recargas com bateria cheia para ver a eficiência.'
              : null
          "
        />
      } @else {
        <div class="table-scroll" tabindex="0" role="region" aria-label="Tabela de recargas">
          <table class="expense-table fuel-table">
            <caption class="gm-sr-only">
              Recargas
            </caption>
            <thead>
              <tr>
                <th scope="col">Data</th>
                <th scope="col">Veículo</th>
                <th scope="col" class="numeric">Odômetro</th>
                <th scope="col" class="numeric">Energia</th>
                <th scope="col">Tipo</th>
                <th scope="col">Bateria</th>
                <th scope="col" class="numeric">Valor</th>
                <th scope="col">Ponto</th>
                <th scope="col">Situação</th>
                <th scope="col">Ações</th>
              </tr>
            </thead>
            <tbody>
              @for (charge of charges; track charge.id) {
                <tr [class.expense-row--voided]="charge.attributes.state === 'voided'">
                  <td>{{ date(charge) }}</td>
                  <td>{{ vehicleLabel(charge.attributes.vehicleId) }}</td>
                  <td class="numeric">{{ odometer(charge) }}</td>
                  <td class="numeric">{{ energy(charge) }}</td>
                  <td>{{ charge.attributes.source === 'home' ? 'Casa' : 'Pública' }}</td>
                  <td>{{ charge.attributes.fullAtEnd ? 'Cheia' : 'Parcial' }}</td>
                  <td class="numeric">{{ amount(charge) }}</td>
                  <td class="fuel-station">{{ charge.attributes.station ?? '—' }}</td>
                  <td>
                    @if (charge.attributes.state === 'voided') {
                      <gm-status tone="neutral" label="Anulada" />
                    } @else {
                      <gm-status tone="success" label="Ativa" />
                    }
                  </td>
                  <td>
                    @if (canEdit(charge)) {
                      <div class="item-actions">
                        <button
                          gm-button
                          variant="ghost"
                          type="button"
                          [attr.aria-label]="'Corrigir recarga de ' + date(charge)"
                          (click)="openForm(charge)"
                        >
                          Corrigir
                        </button>
                        <button
                          gm-button
                          variant="secondary"
                          type="button"
                          [attr.aria-label]="'Anular recarga de ' + date(charge)"
                          (click)="askVoid(charge, $event)"
                        >
                          Anular
                        </button>
                      </div>
                    }
                  </td>
                </tr>
              }
            </tbody>
          </table>
        </div>
      }

      <gm-confirm-dialog
        #voidDialog
        title="Anular recarga?"
        confirmLabel="Anular"
        [danger]="true"
        [detail]="voidDetail"
        (confirmed)="voidCharge()"
      />
    </section>
  `,
})
export class ChargingSectionComponent implements OnInit {
  readonly garageId = input.required<string>();
  readonly canWrite = input(false);
  readonly notice = output<string>();
  readonly failure = output<unknown>();

  protected readonly sources = sourceOptions;
  private readonly chargingApi = inject(ChargingApi);
  private readonly expenseApi = inject(ExpenseApi);
  private readonly garageApi = inject(GarageApi);
  private readonly changeDetector = inject(ChangeDetectorRef);
  private readonly panel = viewChild<ElementRef<HTMLElement>>('panel');
  private readonly tariffPanel = viewChild<ElementRef<HTMLElement>>('tariffPanel');
  private readonly addButton = viewChild<string, ElementRef<HTMLElement>>('addButton', {
    read: ElementRef,
  });
  private readonly tariffButton = viewChild<string, ElementRef<HTMLElement>>('tariffButton', {
    read: ElementRef,
  });
  private readonly voidDialog = viewChild.required<ConfirmDialog>('voidDialog');

  vehicles: Vehicle[] = [];
  evs: Vehicle[] = [];
  formVehicles: SelectOption[] = [];
  charges: ElectricCharge[] = [];
  tariffs: ElectricityTariff[] = [];
  currentTariff: ElectricityTariff | null = null;
  summary: Summary | null = null;
  loading = true;
  formOpen = false;
  tariffFormOpen = false;
  busy = false;
  editing: ElectricCharge | null = null;
  form: ChargeForm = this.emptyForm();
  errors: FieldErrors = {};
  tariffForm = { from: '', rate: '' };
  tariffErrors: { from?: string; rate?: string } = {};
  alert = '';
  voidDetail: string | null = null;
  private voiding: ElectricCharge | null = null;
  private createKey = newUuid();
  private tariffKey = newUuid();

  async ngOnInit(): Promise<void> {
    await this.load();
  }

  date(charge: ElectricCharge): string {
    return formatDate(charge.attributes.occurredOn);
  }

  odometer(charge: ElectricCharge): string {
    return formatOdometer(charge.attributes.odometerKm);
  }

  energy(charge: ElectricCharge): string {
    return formatEnergy(charge.attributes.energyWh);
  }

  amount(charge: ElectricCharge): string {
    return formatBrl(charge.attributes.amountMinor);
  }

  rate(tariff: ElectricityTariff): string {
    return formatBrl(tariff.attributes.rateMinorPerKwh);
  }

  since(tariff: ElectricityTariff): string {
    return formatDate(tariff.attributes.effectiveFrom);
  }

  vehicleLabel(vehicleId: string): string {
    return this.vehicles.find((vehicle) => vehicle.id === vehicleId)?.attributes.label ?? '—';
  }

  canEdit(charge: ElectricCharge): boolean {
    return this.canWrite() && charge.attributes.state === 'active';
  }

  openTariffForm(): void {
    this.formOpen = false;
    this.editing = null;
    this.alert = '';
    this.tariffErrors = {};
    this.tariffForm = { from: todayLocal(), rate: '' };
    this.tariffKey = newUuid();
    this.tariffFormOpen = true;
    this.changeDetector.detectChanges();
    focusFirstField(this.tariffPanel()?.nativeElement);
  }

  closeTariffForm(): void {
    this.tariffFormOpen = false;
    this.tariffErrors = {};
    setTimeout(() => this.tariffButton()?.nativeElement.focus());
  }

  async saveTariff(): Promise<void> {
    const effectiveFrom = parseDate(this.tariffForm.from);
    const rate = parseAmount(this.tariffForm.rate);
    this.tariffErrors = {};
    if (!effectiveFrom)
      this.tariffErrors.from = 'Informe a data de vigência no formato dd/mm/aaaa.';
    if (rate === null || rate <= 0) {
      this.tariffErrors.rate = 'Informe o valor por kWh, por exemplo 0,89.';
    } else if (rate > maximumAmountMinor) {
      this.tariffErrors.rate = 'O valor máximo é R$ 9.999.999.999,99.';
    }
    if (!effectiveFrom || rate === null || this.tariffErrors.rate) {
      this.changeDetector.detectChanges();
      return;
    }
    this.busy = true;
    this.alert = '';
    try {
      await this.chargingApi.createTariff(
        this.garageId(),
        { effectiveFrom, rateMinorPerKwh: rate },
        this.tariffKey,
      );
      this.tariffFormOpen = false;
      this.notice.emit('Tarifa salva');
      await this.load();
      setTimeout(() => this.tariffButton()?.nativeElement.focus());
    } catch (error: unknown) {
      if (error instanceof ApiError && error.kind === 'conflict') {
        this.alert = 'Já existe uma tarifa com essa data de vigência. Escolha outra data.';
        this.tariffKey = newUuid();
      } else if (error instanceof ApiError && error.recoverable) {
        this.alert = connectionMessage.replace('a mesma recarga', 'a mesma tarifa');
      } else {
        this.tariffKey = newUuid();
        this.failure.emit(error);
      }
    } finally {
      this.busy = false;
      this.changeDetector.detectChanges();
    }
  }

  openForm(charge: ElectricCharge | null): void {
    this.tariffFormOpen = false;
    this.editing = charge;
    this.errors = {};
    this.alert = '';
    this.createKey = newUuid();
    this.formVehicles = this.vehicleOptions(charge?.attributes.vehicleId ?? null);
    this.form = charge
      ? {
          vehicleId: charge.attributes.vehicleId,
          date: formatDate(charge.attributes.occurredOn),
          odometer: formatOdometerInput(charge.attributes.odometerKm),
          energy: formatEnergyInput(charge.attributes.energyWh),
          source: charge.attributes.source,
          amount:
            charge.attributes.source === 'public'
              ? formatAmountInput(charge.attributes.amountMinor)
              : '',
          fullAtEnd: charge.attributes.fullAtEnd,
          station: charge.attributes.station ?? '',
        }
      : this.emptyForm();
    this.formOpen = true;
    this.changeDetector.detectChanges();
    focusFirstField(this.panel()?.nativeElement);
  }

  closeForm(): void {
    this.formOpen = false;
    this.editing = null;
    this.errors = {};
    this.alert = '';
    this.focusAddButton();
  }

  async save(): Promise<void> {
    const input = this.validate();
    if (!input) {
      this.changeDetector.detectChanges();
      this.focusFirstInvalid();
      return;
    }
    this.busy = true;
    this.alert = '';
    const editing = this.editing;
    try {
      if (editing) {
        await this.chargingApi.updateCharge(this.garageId(), editing, input);
      } else {
        await this.chargingApi.createCharge(this.garageId(), input, this.createKey);
      }
      this.formOpen = false;
      this.editing = null;
      this.notice.emit('Recarga salva');
      await this.load();
      this.focusAddButton();
    } catch (error: unknown) {
      await this.handleSaveError(error, editing);
    } finally {
      this.busy = false;
      this.changeDetector.detectChanges();
    }
  }

  askVoid(charge: ElectricCharge, event: Event): void {
    this.voiding = charge;
    this.alert = '';
    this.voidDetail = `A recarga de ${this.date(charge)} (${this.amount(charge)}) continuará visível como anulada e deixará de contar nos totais e na eficiência.`;
    this.changeDetector.detectChanges();
    this.voidDialog().open(event.currentTarget);
  }

  async voidCharge(): Promise<void> {
    const charge = this.voiding;
    this.voiding = null;
    this.voidDetail = null;
    if (!charge) return;
    try {
      await this.chargingApi.voidCharge(this.garageId(), charge);
      this.notice.emit('Recarga anulada');
    } catch (error: unknown) {
      if (error instanceof ApiError && error.kind === 'conflict') {
        this.alert = conflictMessage;
      } else {
        this.failure.emit(error);
      }
    } finally {
      await this.load();
    }
  }

  private async handleSaveError(error: unknown, editing: ElectricCharge | null): Promise<void> {
    if (error instanceof ApiError && error.kind === 'conflict' && editing) {
      this.formOpen = false;
      this.editing = null;
      this.alert = conflictMessage;
      await this.load();
      return;
    }
    if (isHomeTariffMissing(error)) {
      // Nada foi gravado e não há recibo: a mesma chave serve depois de cadastrar a tarifa.
      this.alert = tariffMessage;
      return;
    }
    if (error instanceof ApiError && error.recoverable) {
      this.alert = connectionMessage;
      return;
    }
    this.createKey = newUuid();
    this.failure.emit(error);
  }

  private emptyForm(): ChargeForm {
    return {
      vehicleId: this.evs?.length === 1 ? this.evs[0].id : '',
      date: todayLocal(),
      odometer: '',
      energy: '',
      source: 'home',
      amount: '',
      fullAtEnd: false,
      station: '',
    };
  }

  private vehicleOptions(currentId: string | null): SelectOption[] {
    return this.vehicles
      .filter(
        (vehicle) =>
          (vehicle.attributes.state === 'active' && vehicle.attributes.fuel === 'electric') ||
          vehicle.id === currentId,
      )
      .map((vehicle) => ({
        value: vehicle.id,
        label:
          vehicle.attributes.state === 'archived'
            ? `${vehicle.attributes.label} (arquivado)`
            : vehicle.attributes.label,
      }));
  }

  private validate(): ElectricChargeInput | null {
    const errors: FieldErrors = {};
    const occurredOn = parseDate(this.form.date);
    const odometerKm = this.form.odometer.trim() ? parseOdometer(this.form.odometer) : null;
    const energyWh = parseEnergy(this.form.energy);
    const isPublic = this.form.source === 'public';
    const amountMinor = isPublic ? parseAmount(this.form.amount) : null;
    if (!this.formVehicles.some((option) => option.value === this.form.vehicleId)) {
      errors.vehicleId = 'Escolha o veículo.';
    }
    if (!occurredOn) errors.date = 'Informe uma data válida no formato dd/mm/aaaa.';
    if (!this.form.odometer.trim()) {
      errors.odometer = 'Informe o odômetro.';
    } else if (odometerKm === null) {
      errors.odometer = 'Informe o odômetro em km inteiros, até 9.999.999.';
    }
    if (energyWh === null || energyWh <= 0) {
      errors.energy = 'Informe uma energia maior que zero.';
    } else if (energyWh > maximumEnergyWh) {
      errors.energy = 'A energia máxima é 1.000 kWh.';
    }
    if (isPublic && (amountMinor === null || amountMinor <= 0)) {
      errors.amount = 'Informe o valor cobrado; sem cobrança, use 0,01.';
    } else if (isPublic && amountMinor !== null && amountMinor > maximumAmountMinor) {
      errors.amount = 'O valor máximo é R$ 9.999.999.999,99.';
    }
    this.errors = errors;
    if (Object.keys(errors).length > 0 || !occurredOn || odometerKm === null || energyWh === null) {
      return null;
    }
    const station = this.form.station.trim() || null;
    const base = {
      vehicleId: this.form.vehicleId,
      occurredOn,
      energyWh,
      odometerKm,
      fullAtEnd: this.form.fullAtEnd,
      source: this.form.source,
      station,
    };
    return isPublic && amountMinor !== null ? { ...base, amountMinor } : base;
  }

  private focusFirstInvalid(): void {
    const first = fieldOrder.find((name) => this.errors[name]);
    if (!first) return;
    setTimeout(() => {
      const host = this.panel()?.nativeElement.querySelector<HTMLElement>(
        `[data-field="${first}"]`,
      );
      host?.querySelector<HTMLElement>('input, select')?.focus();
    });
  }

  private async load(): Promise<void> {
    const garageId = this.garageId();
    try {
      const [vehicles, charges, tariffs, summary] = await Promise.all([
        this.garageApi.listVehicles(garageId),
        this.chargingApi.listCharges(garageId),
        this.chargingApi.listTariffs(garageId),
        this.expenseApi.getSummary(garageId, { from: null, to: null, vehicleId: null }),
      ]);
      this.vehicles = vehicles;
      this.evs = vehicles.filter(
        (vehicle) =>
          vehicle.attributes.state === 'active' && vehicle.attributes.fuel === 'electric',
      );
      this.charges = charges;
      this.tariffs = tariffs;
      // Vigente hoje: a de maior vigência até a data local de hoje (a lista vem da mais recente para a mais antiga).
      const today = parseDate(todayLocal()) ?? '';
      this.currentTariff =
        tariffs.find((tariff) => tariff.attributes.effectiveFrom <= today) ?? null;
      this.summary = summary;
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
