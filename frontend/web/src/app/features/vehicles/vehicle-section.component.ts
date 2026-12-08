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
import { Fuel, GarageApi, Vehicle, VehicleInput, VehicleKind } from '../../core/garage-api';
import { newUuid } from '../../core/uuid';
import { GmButton, GmEmptyState, GmField, GmSelect, GmStatus } from '../../design-system';
import { ConfirmDialog } from '../garages/confirm-dialog.component';
import { focusFirstField, isRecoverable } from '../garages/feedback';
import { fuelLabels, fuelOptions, kindLabels, kindOptions } from '../garages/labels';

interface VehicleForm {
  label: string;
  kind: VehicleKind;
  brand: string;
  model: string;
  year: string;
  fuel: Fuel;
  plate: string;
  renavam: string;
  chassis: string;
}

type FieldErrors = Partial<Record<keyof VehicleForm, string>>;

const emptyForm = (): VehicleForm => ({
  label: '',
  kind: 'car',
  brand: '',
  model: '',
  year: '',
  fuel: 'flex',
  plate: '',
  renavam: '',
  chassis: '',
});

/** Veículos da garagem: owner/editor cadastram, corrigem e arquivam; leitor apenas consulta. */
@Component({
  selector: 'gm-vehicle-section',
  standalone: true,
  imports: [FormsModule, GmButton, GmEmptyState, GmField, GmSelect, GmStatus, ConfirmDialog],
  template: `
    <section class="garage-section" aria-labelledby="vehicles-title">
      <div class="section-header">
        <h2 id="vehicles-title">Veículos</h2>
        @if (canWrite()) {
          <button gm-button #addButton type="button" (click)="openForm(null)">
            Adicionar veículo
          </button>
        }
      </div>

      @if (formOpen) {
        <form
          #panel
          class="panel form-panel"
          aria-labelledby="vehicle-form-title"
          (ngSubmit)="save()"
          novalidate
        >
          <h3 id="vehicle-form-title">{{ editing ? 'Corrigir veículo' : 'Novo veículo' }}</h3>
          <div class="form-grid">
            <gm-field
              label="Identificação"
              name="label"
              [(ngModel)]="form.label"
              required
              [maxlength]="100"
              help="Como a família reconhece o veículo, por exemplo “Carro do dia a dia”."
              [error]="errors.label ?? null"
            />
            <gm-select label="Tipo" name="kind" [(ngModel)]="form.kind" [options]="kinds" />
            <gm-field
              label="Marca"
              name="brand"
              [(ngModel)]="form.brand"
              required
              [maxlength]="100"
              [error]="errors.brand ?? null"
            />
            <gm-field
              label="Modelo"
              name="model"
              [(ngModel)]="form.model"
              required
              [maxlength]="100"
              [error]="errors.model ?? null"
            />
            <gm-field
              label="Ano"
              name="year"
              type="number"
              [(ngModel)]="form.year"
              required
              [error]="errors.year ?? null"
            />
            <gm-select label="Combustível" name="fuel" [(ngModel)]="form.fuel" [options]="fuels" />
            <gm-field
              label="Placa (opcional)"
              name="plate"
              [(ngModel)]="form.plate"
              [maxlength]="10"
              [error]="errors.plate ?? null"
            />
            <gm-field
              label="Renavam (opcional)"
              name="renavam"
              [(ngModel)]="form.renavam"
              [maxlength]="11"
              help="11 dígitos."
              [error]="errors.renavam ?? null"
            />
            <gm-field
              label="Chassi (opcional)"
              name="chassis"
              [(ngModel)]="form.chassis"
              [maxlength]="17"
              [error]="errors.chassis ?? null"
            />
          </div>
          <div class="form-actions">
            <button gm-button type="submit" [loading]="busy" [disabled]="busy">
              Salvar veículo
            </button>
            <button gm-button variant="text" type="button" (click)="closeForm()">Cancelar</button>
          </div>
        </form>
      }

      @if (loading) {
        <gm-empty-state kind="loading" title="Carregando veículos" />
      } @else if (vehicles.length === 0) {
        <gm-empty-state
          title="Nenhum veículo cadastrado"
          [detail]="
            canWrite()
              ? 'Adicione o primeiro carro ou moto da garagem.'
              : 'Quem edita a garagem pode adicionar veículos.'
          "
        />
      } @else {
        <ul class="item-list" aria-label="Veículos">
          @for (vehicle of vehicles; track vehicle.id) {
            <li class="item" [class.item--archived]="vehicle.attributes.state === 'archived'">
              <div class="item-main">
                <strong>{{ vehicle.attributes.label }}</strong>
                <span class="muted">{{ describe(vehicle) }}</span>
              </div>
              <div class="item-actions">
                @if (vehicle.attributes.state === 'archived') {
                  <gm-status tone="neutral" label="Arquivado" />
                } @else if (canWrite()) {
                  <button
                    gm-button
                    variant="ghost"
                    type="button"
                    [attr.aria-label]="'Corrigir ' + vehicle.attributes.label"
                    (click)="openForm(vehicle)"
                  >
                    Corrigir
                  </button>
                  <button
                    gm-button
                    variant="secondary"
                    type="button"
                    [attr.aria-label]="'Arquivar ' + vehicle.attributes.label"
                    (click)="askArchive(vehicle, $event)"
                  >
                    Arquivar
                  </button>
                }
              </div>
            </li>
          }
        </ul>
      }

      <gm-confirm-dialog
        #archiveDialog
        title="Arquivar veículo?"
        confirmLabel="Arquivar"
        [detail]="archiveDetail"
        (confirmed)="archive()"
      />
    </section>
  `,
})
export class VehicleSectionComponent implements OnInit {
  readonly garageId = input.required<string>();
  readonly canWrite = input(false);
  readonly notice = output<string>();
  readonly failure = output<unknown>();

  protected readonly kinds = kindOptions;
  protected readonly fuels = fuelOptions;
  private readonly api = inject(GarageApi);
  private readonly changeDetector = inject(ChangeDetectorRef);
  private readonly panel = viewChild<ElementRef<HTMLElement>>('panel');
  private readonly addButton = viewChild<string, ElementRef<HTMLElement>>('addButton', {
    read: ElementRef,
  });
  private readonly archiveDialog = viewChild.required<ConfirmDialog>('archiveDialog');

  vehicles: Vehicle[] = [];
  loading = true;
  formOpen = false;
  busy = false;
  editing: Vehicle | null = null;
  form: VehicleForm = emptyForm();
  errors: FieldErrors = {};
  archiveDetail: string | null = null;
  private archiving: Vehicle | null = null;
  private createKey = newUuid();

  async ngOnInit(): Promise<void> {
    await this.load();
  }

  describe(vehicle: Vehicle): string {
    const attributes = vehicle.attributes;
    return [
      kindLabels[attributes.kind],
      `${attributes.brand} ${attributes.model}`,
      String(attributes.year),
      fuelLabels[attributes.fuel],
      attributes.plate ?? '',
    ]
      .filter((part) => part.length > 0)
      .join(' · ');
  }

  openForm(vehicle: Vehicle | null): void {
    this.editing = vehicle;
    this.errors = {};
    this.createKey = newUuid();
    this.form = vehicle
      ? {
          ...vehicle.attributes,
          year: String(vehicle.attributes.year),
          plate: vehicle.attributes.plate ?? '',
          renavam: vehicle.attributes.renavam ?? '',
          chassis: vehicle.attributes.chassis ?? '',
        }
      : emptyForm();
    this.formOpen = true;
    this.changeDetector.detectChanges();
    focusFirstField(this.panel()?.nativeElement);
  }

  closeForm(): void {
    this.formOpen = false;
    this.editing = null;
    this.focusAddButton();
  }

  async save(): Promise<void> {
    const input = this.validate();
    if (!input) {
      this.changeDetector.markForCheck();
      return;
    }
    this.busy = true;
    try {
      if (this.editing) {
        await this.api.updateVehicle(this.garageId(), this.editing, {
          ...input,
          state: this.editing.attributes.state,
        });
      } else {
        await this.api.createVehicle(this.garageId(), input, this.createKey);
      }
      this.formOpen = false;
      this.editing = null;
      this.notice.emit('Veículo salvo');
      await this.load();
      this.focusAddButton();
    } catch (error: unknown) {
      if (!isRecoverable(error)) this.createKey = newUuid();
      if (this.editing) await this.load();
      this.failure.emit(error);
    } finally {
      this.busy = false;
      this.changeDetector.markForCheck();
    }
  }

  askArchive(vehicle: Vehicle, event: Event): void {
    this.archiving = vehicle;
    this.archiveDetail = `${vehicle.attributes.label} continuará consultável com todo o histórico, mas não receberá novos registros.`;
    this.changeDetector.detectChanges();
    this.archiveDialog().open(event.currentTarget);
  }

  async archive(): Promise<void> {
    const vehicle = this.archiving;
    this.archiving = null;
    this.archiveDetail = null;
    if (!vehicle) return;
    try {
      await this.api.updateVehicle(this.garageId(), vehicle, {
        ...vehicle.attributes,
        state: 'archived',
      });
      this.notice.emit('Veículo arquivado');
    } catch (error: unknown) {
      this.failure.emit(error);
    } finally {
      await this.load();
    }
  }

  private validate(): VehicleInput | null {
    const errors: FieldErrors = {};
    const label = this.form.label.trim();
    const brand = this.form.brand.trim();
    const model = this.form.model.trim();
    const plate = this.form.plate.trim();
    const renavam = this.form.renavam.trim();
    const chassis = this.form.chassis.trim();
    const year = Number(this.form.year);
    const maxYear = new Date().getFullYear() + 1;
    if (!label) errors.label = 'Informe como identificar o veículo.';
    if (!brand) errors.brand = 'Informe a marca.';
    if (!model) errors.model = 'Informe o modelo.';
    if (!Number.isInteger(year) || year < 1900 || year > maxYear) {
      errors.year = `Informe um ano entre 1900 e ${maxYear}.`;
    }
    if (plate.length > 10) errors.plate = 'A placa tem no máximo 10 caracteres.';
    if (renavam && !/^\d{11}$/.test(renavam)) errors.renavam = 'O Renavam tem 11 dígitos.';
    if (chassis.length > 17) errors.chassis = 'O chassi tem no máximo 17 caracteres.';
    this.errors = errors;
    if (Object.keys(errors).length > 0) {
      setTimeout(() =>
        this.panel()?.nativeElement.querySelector<HTMLElement>('[aria-invalid="true"]')?.focus(),
      );
      return null;
    }
    return {
      label,
      kind: this.form.kind,
      brand,
      model,
      year,
      fuel: this.form.fuel,
      plate: plate || null,
      renavam: renavam || null,
      chassis: chassis || null,
      state: 'active',
    };
  }

  private async load(): Promise<void> {
    try {
      this.vehicles = await this.api.listVehicles(this.garageId());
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
