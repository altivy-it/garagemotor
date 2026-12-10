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
import { ExpenseApi, Summary } from '../../core/expense-api';
import { FuelApi, FuelInput, FuelRecord, FuelType, isOutOfSequence } from '../../core/fuel-api';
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
import { ConfirmDialog } from '../garages/confirm-dialog.component';
import { focusFirstField } from '../garages/feedback';
import {
  formatLiters,
  formatLitersInput,
  formatOdometer,
  formatOdometerInput,
  fuelLabels,
  fuelOptions,
  maximumOdometerKm,
  maximumVolumeMl,
  parseLiters,
  parseOdometer,
} from './fuel-format';

interface FuelForm {
  vehicleId: string;
  date: string;
  odometer: string;
  liters: string;
  amount: string;
  fuel: string;
  fullTank: boolean;
  station: string;
  reason: string;
}

type FieldErrors = Partial<Record<keyof FuelForm, string>>;

const fieldOrder: readonly (keyof FuelForm)[] = [
  'vehicleId',
  'date',
  'odometer',
  'liters',
  'amount',
  'fuel',
  'station',
  'reason',
];

const conflictMessage =
  'Este abastecimento foi alterado por outra pessoa. A lista foi atualizada; revise e tente novamente.';
const sequenceMessage =
  'A leitura do odômetro está fora de sequência para este veículo. Corrija o odômetro ou informe uma justificativa.';
const connectionMessage =
  'Não foi possível confirmar o salvamento por falta de conexão. Verifique a conexão e salve de novo: o mesmo abastecimento não será duplicado.';

const fuelOfVehicle: Partial<Record<string, FuelType>> = {
  gasoline: 'gasoline',
  ethanol: 'ethanol',
  diesel: 'diesel',
  other: 'other',
};

/**
 * Abastecimentos da garagem (US3): histórico mais recente primeiro, registro com tanque cheio, combustível e
 * justificativa de leitura fora de sequência, correção com versão e anulação confirmada; o painel de totais mostra
 * consumo e custo por km com a cobertura informada pela API. A chave de operação é estável enquanto a gravação pode
 * ser repetida (queda de conexão), então salvar de novo não duplica valor nem medição.
 */
@Component({
  selector: 'gm-fuel-section',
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
      <gm-empty-state kind="loading" title="Carregando abastecimentos" />
    }
    <section class="garage-section" aria-labelledby="fuel-title" [hidden]="loading">
      <div class="section-header">
        <h2 id="fuel-title">Abastecimentos</h2>
        @if (canWrite() && !loading && fuelVehicles.length > 0) {
          <button gm-button #addButton type="button" (click)="openForm(null)">
            Registrar abastecimento
          </button>
        }
      </div>

      @if (!loading && fuelVehicles.length === 0) {
        <gm-empty-state
          title="Cadastre um veículo a combustão para registrar abastecimentos"
          [detail]="
            canWrite()
              ? 'Abastecimentos pertencem a um veículo ativo que não seja elétrico. Adicione um na seção Veículos.'
              : 'Quem edita a garagem pode cadastrar veículos.'
          "
        />
      }

      @if (alert) {
        <gm-status class="page-error" role="alert" tone="error" [label]="alert" />
      }

      @if (formOpen) {
        <form
          #panel
          class="panel form-panel"
          aria-labelledby="fuel-form-title"
          (ngSubmit)="save()"
          novalidate
        >
          <h3 id="fuel-form-title">
            {{ editing ? 'Corrigir abastecimento' : 'Novo abastecimento' }}
          </h3>
          <div class="form-grid">
            <div class="expense-choice" data-field="vehicleId">
              <gm-select
                label="Veículo"
                name="vehicleId"
                [(ngModel)]="form.vehicleId"
                (ngModelChange)="suggestFuel()"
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
              placeholder="100.000"
              [error]="errors.odometer ?? null"
            />
            <gm-field
              data-field="liters"
              label="Litros"
              name="liters"
              [(ngModel)]="form.liters"
              required
              [maxlength]="9"
              placeholder="40,00"
              [error]="errors.liters ?? null"
            />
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
            <div class="expense-choice" data-field="fuel">
              <gm-select
                label="Combustível"
                name="fuel"
                [(ngModel)]="form.fuel"
                [options]="fuels"
              />
              @if (errors.fuel) {
                <span class="gm-field-error">{{ errors.fuel }}</span>
              }
            </div>
            <gm-checkbox label="Tanque cheio" name="fullTank" [(ngModel)]="form.fullTank" />
            <gm-field
              data-field="station"
              label="Posto"
              name="station"
              [(ngModel)]="form.station"
              [maxlength]="200"
              [error]="errors.station ?? null"
            />
            <gm-field
              data-field="reason"
              label="Justificativa"
              name="reason"
              [(ngModel)]="form.reason"
              [maxlength]="500"
              help="Só para leitura fora de sequência, por exemplo troca do painel."
              [error]="errors.reason ?? null"
            />
          </div>
          <div class="form-actions">
            <button gm-button type="submit" [loading]="busy" [disabled]="busy">
              Salvar abastecimento
            </button>
            <button gm-button variant="text" type="button" (click)="closeForm()">Cancelar</button>
          </div>
        </form>
      }

      <gm-summary-panel [summary]="summary" />

      @if (records.length === 0) {
        <gm-empty-state
          title="Nenhum abastecimento registrado"
          [detail]="
            canWrite() && fuelVehicles.length > 0
              ? 'Registre dois tanques cheios para ver o consumo.'
              : null
          "
        />
      } @else {
        <div class="table-scroll" tabindex="0" role="region" aria-label="Tabela de abastecimentos">
          <table class="expense-table fuel-table">
            <caption class="gm-sr-only">
              Abastecimentos
            </caption>
            <thead>
              <tr>
                <th scope="col">Data</th>
                <th scope="col">Veículo</th>
                <th scope="col" class="numeric">Odômetro</th>
                <th scope="col" class="numeric">Litros</th>
                <th scope="col">Combustível</th>
                <th scope="col">Tanque</th>
                <th scope="col" class="numeric">Valor</th>
                <th scope="col">Posto</th>
                <th scope="col">Situação</th>
                <th scope="col">Ações</th>
              </tr>
            </thead>
            <tbody>
              @for (record of records; track record.id) {
                <tr [class.expense-row--voided]="record.attributes.state === 'voided'">
                  <td>{{ date(record) }}</td>
                  <td>{{ vehicleLabel(record.attributes.vehicleId) }}</td>
                  <td class="numeric">{{ odometer(record) }}</td>
                  <td class="numeric">{{ liters(record) }}</td>
                  <td>{{ fuelLabel(record) }}</td>
                  <td>{{ record.attributes.fullTank ? 'Cheio' : 'Parcial' }}</td>
                  <td class="numeric">{{ amount(record) }}</td>
                  <td class="fuel-station">{{ record.attributes.station ?? '—' }}</td>
                  <td>
                    @if (record.attributes.state === 'voided') {
                      <gm-status tone="neutral" label="Anulado" />
                    } @else {
                      <gm-status tone="success" label="Ativo" />
                    }
                  </td>
                  <td>
                    @if (canEdit(record)) {
                      <div class="item-actions">
                        <button
                          gm-button
                          variant="ghost"
                          type="button"
                          [attr.aria-label]="'Corrigir abastecimento de ' + date(record)"
                          (click)="openForm(record)"
                        >
                          Corrigir
                        </button>
                        <button
                          gm-button
                          variant="secondary"
                          type="button"
                          [attr.aria-label]="'Anular abastecimento de ' + date(record)"
                          (click)="askVoid(record, $event)"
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
        title="Anular abastecimento?"
        confirmLabel="Anular"
        [danger]="true"
        [detail]="voidDetail"
        (confirmed)="voidRecord()"
      />
    </section>
  `,
})
export class FuelSectionComponent implements OnInit {
  readonly garageId = input.required<string>();
  readonly canWrite = input(false);
  readonly notice = output<string>();
  readonly failure = output<unknown>();

  protected readonly fuels = fuelOptions;
  private readonly fuelApi = inject(FuelApi);
  private readonly expenseApi = inject(ExpenseApi);
  private readonly garageApi = inject(GarageApi);
  private readonly changeDetector = inject(ChangeDetectorRef);
  private readonly panel = viewChild<ElementRef<HTMLElement>>('panel');
  private readonly addButton = viewChild<string, ElementRef<HTMLElement>>('addButton', {
    read: ElementRef,
  });
  private readonly voidDialog = viewChild.required<ConfirmDialog>('voidDialog');

  vehicles: Vehicle[] = [];
  fuelVehicles: Vehicle[] = [];
  formVehicles: SelectOption[] = [];
  records: FuelRecord[] = [];
  summary: Summary | null = null;
  loading = true;
  formOpen = false;
  busy = false;
  editing: FuelRecord | null = null;
  form: FuelForm = this.emptyForm();
  errors: FieldErrors = {};
  alert = '';
  voidDetail: string | null = null;
  private voiding: FuelRecord | null = null;
  private createKey = newUuid();

  async ngOnInit(): Promise<void> {
    await this.load();
  }

  date(record: FuelRecord): string {
    return formatDate(record.attributes.occurredOn);
  }

  odometer(record: FuelRecord): string {
    return formatOdometer(record.attributes.odometerKm);
  }

  liters(record: FuelRecord): string {
    return formatLiters(record.attributes.volumeMl);
  }

  amount(record: FuelRecord): string {
    return formatBrl(record.attributes.amountMinor);
  }

  fuelLabel(record: FuelRecord): string {
    return fuelLabels[record.attributes.fuel];
  }

  vehicleLabel(vehicleId: string): string {
    return this.vehicles.find((vehicle) => vehicle.id === vehicleId)?.attributes.label ?? '—';
  }

  canEdit(record: FuelRecord): boolean {
    return this.canWrite() && record.attributes.state === 'active';
  }

  openForm(record: FuelRecord | null): void {
    this.editing = record;
    this.errors = {};
    this.alert = '';
    // Nova chave por formulário aberto; ela só muda de novo quando a gravação não pode ser repetida.
    this.createKey = newUuid();
    this.formVehicles = this.vehicleOptions(record?.attributes.vehicleId ?? null);
    this.form = record
      ? {
          vehicleId: record.attributes.vehicleId,
          date: formatDate(record.attributes.occurredOn),
          odometer: formatOdometerInput(record.attributes.odometerKm),
          liters: formatLitersInput(record.attributes.volumeMl),
          amount: formatAmountInput(record.attributes.amountMinor),
          fuel: record.attributes.fuel,
          fullTank: record.attributes.fullTank,
          station: record.attributes.station ?? '',
          reason: record.attributes.historicalReason ?? '',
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

  /** Combustível sugerido pelo cadastro do veículo (flex e outros ficam para a pessoa escolher). */
  suggestFuel(): void {
    if (this.editing || this.form.fuel) return;
    const vehicle = this.vehicles.find((candidate) => candidate.id === this.form.vehicleId);
    this.form.fuel = (vehicle && fuelOfVehicle[vehicle.attributes.fuel]) ?? '';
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
        await this.fuelApi.updateFuelRecord(this.garageId(), editing, input);
      } else {
        await this.fuelApi.createFuelRecord(this.garageId(), input, this.createKey);
      }
      this.formOpen = false;
      this.editing = null;
      this.notice.emit('Abastecimento salvo');
      await this.load();
      this.focusAddButton();
    } catch (error: unknown) {
      await this.handleSaveError(error, editing);
    } finally {
      this.busy = false;
      this.changeDetector.detectChanges();
    }
  }

  askVoid(record: FuelRecord, event: Event): void {
    this.voiding = record;
    this.alert = '';
    this.voidDetail = `O abastecimento de ${this.date(record)} (${this.amount(record)}) continuará visível como anulado e deixará de contar nos totais e no consumo.`;
    this.changeDetector.detectChanges();
    this.voidDialog().open(event.currentTarget);
  }

  async voidRecord(): Promise<void> {
    const record = this.voiding;
    this.voiding = null;
    this.voidDetail = null;
    if (!record) return;
    try {
      await this.fuelApi.voidFuelRecord(this.garageId(), record);
      this.notice.emit('Abastecimento anulado');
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

  private async handleSaveError(error: unknown, editing: FuelRecord | null): Promise<void> {
    if (error instanceof ApiError && error.kind === 'conflict' && editing) {
      // Outra pessoa corrigiu antes: nada é sobrescrito; a lista mostra a versão atual.
      this.formOpen = false;
      this.editing = null;
      this.alert = conflictMessage;
      await this.load();
      return;
    }
    if (isOutOfSequence(error)) {
      // Um único alerta (o do formulário); o foco vai para a justificativa, que resolve a recusa.
      this.alert = sequenceMessage;
      this.changeDetector.detectChanges();
      this.focusField('reason');
      return;
    }
    if (error instanceof ApiError && error.recoverable) {
      // A gravação pode ter chegado ao servidor: o formulário fica como está e a mesma chave é reenviada.
      this.alert = connectionMessage;
      return;
    }
    this.createKey = newUuid();
    this.failure.emit(error);
  }

  private emptyForm(): FuelForm {
    const only = this.fuelVehicles?.length === 1 ? this.fuelVehicles[0] : null;
    return {
      vehicleId: only?.id ?? '',
      date: todayLocal(),
      odometer: '',
      liters: '',
      amount: '',
      fuel: (only && fuelOfVehicle[only.attributes.fuel]) ?? '',
      fullTank: true,
      station: '',
      reason: '',
    };
  }

  /** Veículos ativos e não elétricos; na correção, o veículo atual permanece disponível. */
  private vehicleOptions(currentId: string | null): SelectOption[] {
    return this.vehicles
      .filter(
        (vehicle) =>
          (vehicle.attributes.state === 'active' && vehicle.attributes.fuel !== 'electric') ||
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

  private validate(): FuelInput | null {
    const errors: FieldErrors = {};
    const occurredOn = parseDate(this.form.date);
    const odometerKm = this.form.odometer.trim() ? parseOdometer(this.form.odometer) : null;
    const volumeMl = parseLiters(this.form.liters);
    const amountMinor = parseAmount(this.form.amount);
    const station = this.form.station.trim();
    const reason = this.form.reason.trim();
    const fuel = fuelOptions.find((option) => option.value === this.form.fuel);
    if (!this.formVehicles.some((option) => option.value === this.form.vehicleId)) {
      errors.vehicleId = 'Escolha o veículo.';
    }
    if (!occurredOn) errors.date = 'Informe uma data válida no formato dd/mm/aaaa.';
    if (!this.form.odometer.trim()) {
      errors.odometer = 'Informe o odômetro.';
    } else if (odometerKm === null || odometerKm > maximumOdometerKm) {
      errors.odometer = 'Informe o odômetro em km inteiros, até 9.999.999.';
    }
    if (volumeMl === null) {
      errors.liters = 'Informe os litros, por exemplo 40,5.';
    } else if (volumeMl <= 0) {
      errors.liters = 'Informe um volume maior que zero.';
    } else if (volumeMl > maximumVolumeMl) {
      errors.liters = 'O volume máximo é 1.000 litros.';
    }
    if (amountMinor === null) {
      errors.amount = 'Informe o valor em reais, por exemplo 250,00.';
    } else if (amountMinor <= 0) {
      errors.amount = 'Informe um valor maior que zero.';
    } else if (amountMinor > maximumAmountMinor) {
      errors.amount = 'O valor máximo é R$ 9.999.999.999,99.';
    }
    if (!fuel) errors.fuel = 'Escolha o combustível.';
    this.errors = errors;
    if (
      Object.keys(errors).length > 0 ||
      !occurredOn ||
      odometerKm === null ||
      volumeMl === null ||
      amountMinor === null
    ) {
      return null;
    }
    return {
      vehicleId: this.form.vehicleId,
      occurredOn,
      odometerKm,
      volumeMl,
      amountMinor,
      fuel: this.form.fuel as FuelType,
      fullTank: this.form.fullTank,
      station: station || null,
      historicalReason: reason || null,
    };
  }

  private focusFirstInvalid(): void {
    const first = fieldOrder.find((name) => this.errors[name]);
    if (first) this.focusField(first);
  }

  private focusField(name: keyof FuelForm): void {
    setTimeout(() => {
      const host = this.panel()?.nativeElement.querySelector<HTMLElement>(`[data-field="${name}"]`);
      host?.querySelector<HTMLElement>('input, select')?.focus();
    });
  }

  private async load(): Promise<void> {
    const garageId = this.garageId();
    try {
      const [vehicles, records, summary] = await Promise.all([
        this.garageApi.listVehicles(garageId),
        this.fuelApi.listFuelRecords(garageId),
        this.expenseApi.getSummary(garageId, { from: null, to: null, vehicleId: null }),
      ]);
      this.vehicles = vehicles;
      this.fuelVehicles = vehicles.filter(
        (vehicle) =>
          vehicle.attributes.state === 'active' && vehicle.attributes.fuel !== 'electric',
      );
      this.records = records;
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
