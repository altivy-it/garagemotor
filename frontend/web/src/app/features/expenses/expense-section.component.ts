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
  Expense,
  ExpenseApi,
  ExpenseCategory,
  ExpenseFilter,
  ExpenseInput,
  Summary,
} from '../../core/expense-api';
import { GarageApi, Vehicle } from '../../core/garage-api';
import { newUuid } from '../../core/uuid';
import {
  GmButton,
  GmEmptyState,
  GmField,
  GmSelect,
  GmStatus,
  type SelectOption,
} from '../../design-system';
import { SummaryPanelComponent } from '../dashboard/summary-panel.component';
import { AttachmentPanelComponent } from '../documents/attachment-panel.component';
import { ConfirmDialog } from '../garages/confirm-dialog.component';
import { focusFirstField, isRecoverable } from '../garages/feedback';
import {
  categoryLabels,
  categoryOptions,
  formatAmountInput,
  formatBrl,
  formatDate,
  maximumAmountMinor,
  parseAmount,
  parseDate,
  todayLocal,
} from './money';

interface ExpenseForm {
  vehicleId: string;
  date: string;
  category: string;
  description: string;
  amount: string;
}

type FieldErrors = Partial<Record<keyof ExpenseForm, string>>;

const fieldOrder: readonly (keyof ExpenseForm)[] = [
  'vehicleId',
  'date',
  'category',
  'description',
  'amount',
];

const noFilter: ExpenseFilter = { from: null, to: null, vehicleId: null };

/**
 * Despesas da garagem (US2): tabela com filtros inclusivos, totais do mesmo período, registro, correção com
 * versão e anulação confirmada. Owner/editor escrevem; leitor apenas consulta. Valores em centavos inteiros,
 * digitados e exibidos em pt-BR.
 */
@Component({
  selector: 'gm-expense-section',
  standalone: true,
  imports: [
    FormsModule,
    GmButton,
    GmEmptyState,
    GmField,
    GmSelect,
    GmStatus,
    ConfirmDialog,
    SummaryPanelComponent,
    AttachmentPanelComponent,
  ],
  template: `
    @if (loading) {
      <gm-empty-state kind="loading" title="Carregando despesas" />
    }
    <section class="garage-section" aria-labelledby="expenses-title" [hidden]="loading">
      <div class="section-header">
        <h2 id="expenses-title">Despesas</h2>
        @if (canWrite() && !loading && activeVehicles.length > 0) {
          <button gm-button #addButton type="button" (click)="openForm(null)">
            Registrar despesa
          </button>
        }
      </div>

      @if (!loading && activeVehicles.length === 0) {
        <gm-empty-state
          title="Cadastre um veículo para registrar despesas"
          [detail]="
            canWrite()
              ? 'As despesas pertencem a um veículo ativo da garagem. Adicione um na seção Veículos.'
              : 'Quem edita a garagem pode cadastrar veículos.'
          "
        />
      }

      @if (conflict) {
        <gm-status class="page-error" role="alert" tone="error" [label]="conflict" />
      }

      @if (formOpen) {
        <form
          #panel
          class="panel form-panel"
          aria-labelledby="expense-form-title"
          (ngSubmit)="save()"
          novalidate
        >
          <h3 id="expense-form-title">{{ editing ? 'Corrigir despesa' : 'Nova despesa' }}</h3>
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
              help="Data da despesa, no formato dd/mm/aaaa."
              [error]="errors.date ?? null"
            />
            <div class="expense-choice" data-field="category">
              <gm-select
                label="Categoria"
                name="category"
                [(ngModel)]="form.category"
                [options]="categories"
              />
              @if (errors.category) {
                <span class="gm-field-error">{{ errors.category }}</span>
              }
            </div>
            <gm-field
              data-field="description"
              label="Descrição"
              name="description"
              [(ngModel)]="form.description"
              required
              [maxlength]="500"
              [error]="errors.description ?? null"
            />
            <gm-field
              data-field="amount"
              label="Valor (R$)"
              name="amount"
              [(ngModel)]="form.amount"
              required
              [maxlength]="17"
              placeholder="0,00"
              help="Em reais, por exemplo 1.234,56."
              [error]="errors.amount ?? null"
            />
          </div>
          <div class="form-actions">
            <button gm-button type="submit" [loading]="busy" [disabled]="busy">
              Salvar despesa
            </button>
            <button gm-button variant="text" type="button" (click)="closeForm()">Cancelar</button>
          </div>
        </form>
      }

      <form
        class="expense-filters"
        role="search"
        aria-label="Filtros de despesas"
        (ngSubmit)="applyFilters()"
        novalidate
      >
        <gm-field
          label="De"
          name="filterFrom"
          [(ngModel)]="filterForm.from"
          [maxlength]="10"
          placeholder="dd/mm/aaaa"
        />
        <gm-field
          label="Até"
          name="filterTo"
          [(ngModel)]="filterForm.to"
          [maxlength]="10"
          placeholder="dd/mm/aaaa"
        />
        <div class="gm-select">
          <label class="gm-label" for="expense-filter-vehicle">Veículo</label>
          <select
            id="expense-filter-vehicle"
            name="filterVehicle"
            [(ngModel)]="filterForm.vehicleId"
          >
            <option value="">Todos os veículos</option>
            @for (vehicle of vehicles; track vehicle.id) {
              <option [value]="vehicle.id">{{ vehicle.attributes.label }}</option>
            }
          </select>
        </div>
        <div class="form-actions expense-filter-actions">
          <button gm-button variant="secondary" type="submit">Aplicar filtros</button>
          <button gm-button variant="text" type="button" (click)="clearFilters()">
            Limpar filtros
          </button>
        </div>
        @if (filterError) {
          <span class="gm-field-error expense-filter-error">{{ filterError }}</span>
        }
      </form>

      <gm-summary-panel [summary]="summary" />

      @if (expenses.length === 0) {
        <gm-empty-state
          [title]="filtered ? 'Nenhuma despesa no período' : 'Nenhuma despesa registrada'"
          [detail]="
            filtered
              ? 'Ajuste ou limpe os filtros para ver outras despesas.'
              : canWrite() && activeVehicles.length > 0
                ? 'Registre a primeira despesa da garagem.'
                : null
          "
        />
      } @else {
        <div class="table-scroll" tabindex="0" role="region" aria-label="Tabela de despesas">
          <table class="expense-table">
            <caption class="gm-sr-only">
              Despesas
            </caption>
            <thead>
              <tr>
                <th scope="col">Data</th>
                <th scope="col">Veículo</th>
                <th scope="col">Categoria</th>
                <th scope="col">Descrição</th>
                <th scope="col" class="numeric">Valor</th>
                <th scope="col">Situação</th>
                <th scope="col">Ações</th>
              </tr>
            </thead>
            <tbody>
              @for (expense of expenses; track expense.id) {
                <tr [class.expense-row--voided]="expense.attributes.state === 'voided'">
                  <td>{{ date(expense) }}</td>
                  <td>{{ vehicleLabel(expense.attributes.vehicleId) }}</td>
                  <td>{{ category(expense.attributes.category) }}</td>
                  <td class="expense-description">{{ expense.attributes.description }}</td>
                  <td class="numeric">{{ amount(expense) }}</td>
                  <td>
                    @if (expense.attributes.state === 'voided') {
                      <gm-status tone="neutral" label="Anulada" />
                    } @else {
                      <gm-status tone="success" label="Ativa" />
                    }
                  </td>
                  <td>
                    <div class="item-actions">
                      @if (canEdit(expense)) {
                        <button
                          gm-button
                          variant="ghost"
                          type="button"
                          [attr.aria-label]="'Corrigir ' + expense.attributes.description"
                          (click)="openForm(expense)"
                        >
                          Corrigir
                        </button>
                        <button
                          gm-button
                          variant="secondary"
                          type="button"
                          [attr.aria-label]="'Anular ' + expense.attributes.description"
                          (click)="askVoid(expense, $event)"
                        >
                          Anular
                        </button>
                      }
                      <button
                        gm-button
                        variant="text"
                        type="button"
                        [attr.aria-label]="'Comprovantes de ' + expense.attributes.description"
                        [attr.aria-expanded]="attachmentsFor?.id === expense.id"
                        (click)="toggleAttachments(expense)"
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
          parentKind="expense"
          [parentId]="parent.id"
          [parentLabel]="parent.attributes.description"
          [canWrite]="canWrite()"
          [writable]="parent.attributes.state === 'active'"
          (closed)="attachmentsFor = null"
          (notice)="notice.emit($event)"
          (failure)="failure.emit($event)"
        />
      }

      <gm-confirm-dialog
        #voidDialog
        title="Anular despesa?"
        confirmLabel="Anular"
        [danger]="true"
        [detail]="voidDetail"
        (confirmed)="voidExpense()"
      />
    </section>
  `,
})
export class ExpenseSectionComponent implements OnInit {
  readonly garageId = input.required<string>();
  readonly canWrite = input(false);
  readonly notice = output<string>();
  readonly failure = output<unknown>();

  protected readonly categories = categoryOptions;
  private readonly expenseApi = inject(ExpenseApi);
  private readonly garageApi = inject(GarageApi);
  private readonly changeDetector = inject(ChangeDetectorRef);
  private readonly panel = viewChild<ElementRef<HTMLElement>>('panel');
  private readonly addButton = viewChild<string, ElementRef<HTMLElement>>('addButton', {
    read: ElementRef,
  });
  private readonly voidDialog = viewChild.required<ConfirmDialog>('voidDialog');

  vehicles: Vehicle[] = [];
  activeVehicles: Vehicle[] = [];
  formVehicles: SelectOption[] = [];
  expenses: Expense[] = [];
  summary: Summary | null = null;
  loading = true;
  formOpen = false;
  busy = false;
  editing: Expense | null = null;
  form: ExpenseForm = this.emptyForm();
  errors: FieldErrors = {};
  filterForm = { from: '', to: '', vehicleId: '' };
  filter: ExpenseFilter = noFilter;
  filterError = '';
  conflict = '';
  voidDetail: string | null = null;
  /** Despesa cujos comprovantes estão abertos; segue a versão recarregada da lista. */
  attachmentsFor: Expense | null = null;
  private voiding: Expense | null = null;
  private createKey = newUuid();

  get filtered(): boolean {
    return this.filter.from !== null || this.filter.to !== null || this.filter.vehicleId !== null;
  }

  async ngOnInit(): Promise<void> {
    await this.load();
  }

  date(expense: Expense): string {
    return formatDate(expense.attributes.spentOn);
  }

  amount(expense: Expense): string {
    return formatBrl(expense.attributes.amountMinor);
  }

  category(value: ExpenseCategory): string {
    return categoryLabels[value];
  }

  vehicleLabel(vehicleId: string): string {
    return this.vehicles.find((vehicle) => vehicle.id === vehicleId)?.attributes.label ?? '—';
  }

  toggleAttachments(expense: Expense): void {
    this.attachmentsFor = this.attachmentsFor?.id === expense.id ? null : expense;
  }

  /** Só despesas manuais ativas são corrigidas aqui; as derivadas mudam com o registro de origem. */
  canEdit(expense: Expense): boolean {
    return (
      this.canWrite() &&
      expense.attributes.state === 'active' &&
      expense.attributes.origin === 'manual'
    );
  }

  openForm(expense: Expense | null): void {
    this.editing = expense;
    this.errors = {};
    this.conflict = '';
    this.createKey = newUuid();
    this.formVehicles = this.vehicleOptions(expense?.attributes.vehicleId ?? null);
    this.form = expense
      ? {
          vehicleId: expense.attributes.vehicleId,
          date: formatDate(expense.attributes.spentOn),
          category: expense.attributes.category,
          description: expense.attributes.description,
          amount: formatAmountInput(expense.attributes.amountMinor),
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
    const editing = this.editing;
    try {
      if (editing) {
        await this.expenseApi.updateExpense(this.garageId(), editing, input);
      } else {
        await this.expenseApi.createExpense(this.garageId(), input, this.createKey);
      }
      this.formOpen = false;
      this.editing = null;
      this.notice.emit('Despesa salva');
      await this.load();
      this.focusAddButton();
    } catch (error: unknown) {
      if (error instanceof ApiError && error.kind === 'conflict' && editing) {
        // Outra pessoa corrigiu antes: nada é sobrescrito; a lista mostra a versão atual.
        this.formOpen = false;
        this.editing = null;
        this.conflict =
          'Esta despesa foi alterada por outra pessoa. A lista foi atualizada; revise e tente novamente.';
        await this.load();
        return;
      }
      if (!isRecoverable(error)) this.createKey = newUuid();
      this.failure.emit(error);
    } finally {
      this.busy = false;
      this.changeDetector.detectChanges();
    }
  }

  askVoid(expense: Expense, event: Event): void {
    this.voiding = expense;
    this.conflict = '';
    this.voidDetail = `${expense.attributes.description} (${formatBrl(expense.attributes.amountMinor)}) continuará visível como anulada e deixará de contar nos totais.`;
    this.changeDetector.detectChanges();
    this.voidDialog().open(event.currentTarget);
  }

  async voidExpense(): Promise<void> {
    const expense = this.voiding;
    this.voiding = null;
    this.voidDetail = null;
    if (!expense) return;
    try {
      await this.expenseApi.voidExpense(this.garageId(), expense);
      this.notice.emit('Despesa anulada');
    } catch (error: unknown) {
      if (error instanceof ApiError && error.kind === 'conflict') {
        this.conflict =
          'Esta despesa foi alterada por outra pessoa. A lista foi atualizada; revise e tente novamente.';
      } else {
        this.failure.emit(error);
      }
    } finally {
      await this.load();
    }
  }

  async applyFilters(): Promise<void> {
    const from = this.filterForm.from.trim() ? parseDate(this.filterForm.from) : null;
    const to = this.filterForm.to.trim() ? parseDate(this.filterForm.to) : null;
    if ((this.filterForm.from.trim() && !from) || (this.filterForm.to.trim() && !to)) {
      this.filterError = 'Informe as datas do filtro no formato dd/mm/aaaa.';
      return;
    }
    if (from && to && from > to) {
      this.filterError = 'A data inicial deve ser anterior ou igual à final.';
      return;
    }
    this.filterError = '';
    this.filter = { from, to, vehicleId: this.filterForm.vehicleId || null };
    await this.load();
  }

  async clearFilters(): Promise<void> {
    this.filterForm = { from: '', to: '', vehicleId: '' };
    this.filterError = '';
    this.filter = noFilter;
    await this.load();
  }

  private emptyForm(): ExpenseForm {
    return {
      vehicleId: this.activeVehicles?.length === 1 ? this.activeVehicles[0].id : '',
      date: todayLocal(),
      category: '',
      description: '',
      amount: '',
    };
  }

  /** Veículos ativos; na correção, o veículo atual permanece disponível mesmo se arquivado depois. */
  private vehicleOptions(currentId: string | null): SelectOption[] {
    return this.vehicles
      .filter((vehicle) => vehicle.attributes.state === 'active' || vehicle.id === currentId)
      .map((vehicle) => ({
        value: vehicle.id,
        label:
          vehicle.attributes.state === 'archived'
            ? `${vehicle.attributes.label} (arquivado)`
            : vehicle.attributes.label,
      }));
  }

  private validate(): ExpenseInput | null {
    const errors: FieldErrors = {};
    const spentOn = parseDate(this.form.date);
    const description = this.form.description.trim();
    const amountMinor = parseAmount(this.form.amount);
    const vehicleAllowed = this.formVehicles.some((option) => option.value === this.form.vehicleId);
    const category = categoryOptions.find((option) => option.value === this.form.category);
    if (!vehicleAllowed) errors.vehicleId = 'Escolha o veículo.';
    if (!spentOn) errors.date = 'Informe uma data válida no formato dd/mm/aaaa.';
    if (!category) errors.category = 'Escolha a categoria.';
    if (!description) errors.description = 'Informe a descrição.';
    if (amountMinor === null) {
      errors.amount = 'Informe o valor em reais, por exemplo 1.234,56.';
    } else if (amountMinor <= 0) {
      errors.amount = 'Informe um valor maior que zero.';
    } else if (amountMinor > maximumAmountMinor) {
      errors.amount = 'O valor máximo é R$ 9.999.999.999,99.';
    }
    this.errors = errors;
    if (Object.keys(errors).length > 0 || !spentOn || amountMinor === null) return null;
    return {
      vehicleId: this.form.vehicleId,
      spentOn,
      category: this.form.category as ExpenseCategory,
      description,
      amountMinor,
    };
  }

  private focusFirstInvalid(): void {
    const first = fieldOrder.find((name) => this.errors[name]);
    if (!first) return;
    setTimeout(() => {
      const panel = this.panel()?.nativeElement;
      const host = panel?.querySelector<HTMLElement>(`[data-field="${first}"]`);
      host?.querySelector<HTMLElement>('input, select')?.focus();
    });
  }

  private async load(): Promise<void> {
    const garageId = this.garageId();
    const filter = this.filter;
    try {
      const [vehicles, expenses, summary] = await Promise.all([
        this.garageApi.listVehicles(garageId),
        this.expenseApi.listExpenses(garageId, filter),
        this.expenseApi.getSummary(garageId, filter),
      ]);
      this.vehicles = vehicles;
      this.activeVehicles = vehicles.filter((vehicle) => vehicle.attributes.state === 'active');
      this.expenses = expenses;
      const open = this.attachmentsFor;
      this.attachmentsFor = open ? (expenses.find((item) => item.id === open.id) ?? null) : null;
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
