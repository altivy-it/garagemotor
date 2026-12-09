import { Component, input } from '@angular/core';
import type { Reminder } from '../../core/maintenance-api';
import { GmStatus } from '../../design-system';
import type { Tone } from '../../design-system/tone';
import { formatDate } from '../expenses/money';
import { formatOdometer } from '../fuel/fuel-format';

const states: Record<Reminder['attributes']['state'], { label: string; tone: Tone }> = {
  due: { label: 'Vencido', tone: 'error' },
  upcoming: { label: 'Próximo', tone: 'warning' },
  unknown: { label: 'Sem leitura', tone: 'neutral' },
  completed: { label: 'Concluído', tone: 'success' },
};

/**
 * Lembretes in-app (FR-016/FR-017): situação em texto e ícone, o critério do vencimento e a última leitura de odômetro
 * usada, com a data; nunca uma quilometragem atual estimada. Sem push nem permissão de notificação.
 */
@Component({
  selector: 'gm-reminder-list',
  standalone: true,
  imports: [GmStatus],
  template: `
    <section class="panel reminder-panel" aria-labelledby="reminders-title">
      <h3 id="reminders-title">Lembretes</h3>
      @if (reminders().length === 0) {
        <p class="muted">Nenhum lembrete no momento.</p>
      } @else {
        <ul class="reminder-list" aria-label="Lembretes">
          @for (reminder of reminders(); track reminder.id) {
            <li class="reminder-item">
              <div class="reminder-head">
                <strong>{{ reminder.attributes.title }}</strong>
                <gm-status [tone]="tone(reminder)" [label]="label(reminder)" />
              </div>
              <p class="reminder-criteria">{{ criteria(reminder) }}</p>
              <p class="reminder-reading">{{ reading(reminder) }}</p>
            </li>
          }
        </ul>
      }
    </section>
  `,
})
export class ReminderListComponent {
  readonly reminders = input<Reminder[]>([]);

  protected label(reminder: Reminder): string {
    return states[reminder.attributes.state].label;
  }

  protected tone(reminder: Reminder): Tone {
    return states[reminder.attributes.state].tone;
  }

  protected criteria(reminder: Reminder): string {
    return dueText(reminder.attributes.dueOn, reminder.attributes.dueKm);
  }

  protected reading(reminder: Reminder): string {
    const { lastReadingOn, lastReadingKm } = reminder.attributes;
    return lastReadingOn && lastReadingKm !== null
      ? `Última leitura: ${formatOdometer(lastReadingKm)} em ${formatDate(lastReadingOn)}`
      : 'Sem leitura de odômetro registrada';
  }
}

/** "Vence em 15/01/2027 · Vence aos 10.100 km", com as datas da API exibidas sem conversão de fuso. */
export function dueText(dueOn: string | null, dueKm: number | null): string {
  const parts: string[] = [];
  if (dueOn) parts.push(`Vence em ${formatDate(dueOn)}`);
  if (dueKm !== null) parts.push(`Vence aos ${formatOdometer(dueKm)}`);
  return parts.join(' · ');
}
