import { Component, computed, input } from '@angular/core';
import type { Summary } from '../../core/expense-api';
import { categoryLabels, categoryOrder, formatBrl, formatDate } from '../expenses/money';

/**
 * Totais do período filtrado (getSummary). Indicadores sem intervalo válido aparecem como "Indisponível"
 * com o motivo, nunca como número; cobertura parcial é marcada como "Parcial" com o intervalo coberto,
 * para não ser lida como medição completa.
 */
@Component({
  selector: 'gm-summary-panel',
  standalone: true,
  template: `
    <section class="summary-panel" aria-label="Totais">
      <div class="summary-stats">
        <div class="stat" role="group" aria-label="Total no período">
          <span class="stat-label">Total no período</span>
          <strong class="stat-value">{{ total() }}</strong>
        </div>
        <div class="stat" role="group" aria-label="Custo por km">
          <span class="stat-label">Custo por km</span>
          @if (costPerKm(); as value) {
            <strong class="stat-value">{{ value }}</strong>
          } @else {
            <strong class="stat-value stat-value--muted">Indisponível</strong>
          }
          <span class="stat-note">{{ coverageNote() }}</span>
        </div>
        <div class="stat" role="group" aria-label="Consumo">
          <span class="stat-label">Consumo</span>
          @if (consumption(); as value) {
            <strong class="stat-value">{{ value }}</strong>
            <span class="stat-note">{{ coverageNote() }}</span>
          } @else {
            <strong class="stat-value stat-value--muted">Indisponível</strong>
            <span class="stat-note">{{ missingNote('combustível') }}</span>
          }
        </div>
        <div class="stat" role="group" aria-label="Eficiência">
          <span class="stat-label">Eficiência</span>
          @if (efficiency(); as value) {
            <strong class="stat-value">{{ value }}</strong>
            <span class="stat-note">{{ coverageNote() }}</span>
          } @else {
            <strong class="stat-value stat-value--muted">Indisponível</strong>
            <span class="stat-note">{{ missingNote('recarga') }}</span>
          }
        </div>
      </div>
      <h3 class="summary-subtitle" id="category-totals-title">Por categoria</h3>
      <ul class="category-totals" aria-label="Totais por categoria">
        @for (item of categories(); track item.label) {
          <li>
            <span>{{ item.label }}</span>
            <strong>{{ item.value }}</strong>
          </li>
        }
      </ul>
    </section>
  `,
})
export class SummaryPanelComponent {
  readonly summary = input<Summary | null>(null);

  protected readonly total = computed(() => formatBrl(this.summary()?.totalMinor ?? 0));

  protected readonly categories = computed(() => {
    const byCategory = this.summary()?.byCategory ?? {};
    // Todas as categorias, inclusive as zeradas: anular a última despesa de uma categoria a mostra em R$ 0,00.
    return categoryOrder.map((category) => ({
      label: categoryLabels[category],
      value: formatBrl(byCategory[category] ?? 0),
    }));
  });

  protected readonly costPerKm = computed(() => {
    const value = this.summary()?.costPerKm;
    return value ? `R$ ${value.replace('.', ',')}/km` : null;
  });

  protected readonly consumption = computed(() => {
    const value = this.summary()?.consumptionKmPerLiter;
    return value ? `${value.replace('.', ',')} km/l` : null;
  });

  protected readonly efficiency = computed(() => {
    const value = this.summary()?.efficiencyKmPerKwh;
    return value ? `${value.replace('.', ',')} km/kWh` : null;
  });

  /**
   * Motivo de um indicador sem número: sem nenhum intervalo válido, o motivo geral; com intervalos válidos de outra
   * fonte (ou combustíveis distintos), o próprio indicador não tem intervalo comparável.
   */
  protected missingNote(source: 'combustível' | 'recarga'): string {
    const summary = this.summary();
    if (!summary || summary.coverage === 'unavailable' || summary.distanceKm === null) {
      return this.coverageNote();
    }
    return source === 'combustível'
      ? 'Sem intervalo comparável de tanque cheio a tanque cheio.'
      : 'Sem intervalo de bateria cheia a bateria cheia.';
  }

  protected readonly coverageNote = computed(() => {
    const summary = this.summary();
    if (!summary || summary.coverage === 'unavailable' || summary.distanceKm === null) {
      return 'Sem distância registrada no período: é preciso um intervalo entre dois tanques ou baterias cheios.';
    }
    const range =
      summary.coveredFrom && summary.coveredTo
        ? `de ${formatDate(summary.coveredFrom)} a ${formatDate(summary.coveredTo)}`
        : '';
    return summary.coverage === 'partial'
      ? `Parcial: cobertura ${range}; há abastecimentos fora de um intervalo completo.`.replace(
          ' ;',
          ';',
        )
      : `Cobertura completa ${range}.`.replace(' .', '.');
  });
}
