import { Component, inject } from '@angular/core';
import { RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { SessionService } from './core/session';
import { ThemeService } from './core/theme.service';
import { ThemePicker } from './design-system/theme-picker.component';

@Component({
  selector: 'gm-root',
  standalone: true,
  imports: [RouterLink, RouterLinkActive, RouterOutlet, ThemePicker],
  template: `
    <header class="topbar">
      <a class="wordmark" routerLink="/" aria-label="GarageMotor, início">
        <img
          class="brand-mark"
          [src]="'assets/brand/symbol-blue-' + theme.effective() + '.svg'"
          width="36"
          height="36"
          alt=""
        />
        <span>GarageMotor</span>
      </a>
      <span class="topbar-note">Sua garagem, sob seu controle</span>
      <div class="topbar-actions">
        @if (session.isAuthenticated()) {
          <nav class="main-nav" aria-label="Principal">
            <a routerLink="/garagens" routerLinkActive="active" ariaCurrentWhenActive="page"
              >Garagens</a
            >
            <a routerLink="/conta" routerLinkActive="active" ariaCurrentWhenActive="page">Conta</a>
          </nav>
        }
        <gm-theme-picker />
      </div>
    </header>
    <main>
      <router-outlet />
    </main>
  `,
})
export class AppComponent {
  protected readonly theme = inject(ThemeService);
  protected readonly session = inject(SessionService);
}
