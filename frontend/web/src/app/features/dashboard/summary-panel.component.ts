import { Component, computed, input } from '@angular/core';
import type { Summary } from '../../core/expense-api';
import { categoryLabels, categoryOrder, formatBrl, formatDate } from '../expenses/money';

/**
 * Totais do período filtrado (getSummary). Indicadores sem distância registrada aparecem como "Indisponível"
 * com o motivo, nunca como número; cobertura parcial mostra o intervalo coberto.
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
          } @else {
            <strong class="stat-value stat-value--muted">Indisponível</strong>
          }
          <span class="stat-note">{{ coverageNote() }}</span>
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
    return value ? `R$ ${value.replace('.', ',')} por km` : null;
  });

  protected readonly consumption = computed(() => {
    const value = this.summary()?.consumptionKmPerLiter;
    return value ? `${value.replace('.', ',')} km/l` : null;
  });

  protected readonly coverageNote = computed(() => {
    const summary = this.summary();
    if (!summary || summary.coverage === 'unavailable' || summary.distanceKm === null) {
      return 'Sem distância registrada no período.';
    }
    const range =
      summary.coveredFrom && summary.coveredTo
        ? `de ${formatDate(summary.coveredFrom)} a ${formatDate(summary.coveredTo)}`
        : '';
    return summary.coverage === 'partial'
      ? `Cobertura parcial ${range}.`.replace(' .', '.')
      : `Cobertura completa ${range}.`.replace(' .', '.');
  });
}
