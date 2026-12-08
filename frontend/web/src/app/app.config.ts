import { ApplicationConfig, inject, provideAppInitializer } from '@angular/core';
import { provideHttpClient, withFetch } from '@angular/common/http';
import { provideRouter, withRouterConfig } from '@angular/router';
import { routes } from './app.routes';
import { SessionService } from './core/session';

export const appConfig: ApplicationConfig = {
  providers: [
    provideHttpClient(withFetch()),
    // Clicar de novo no link da tela atual recarrega os dados (membership e listas revalidadas).
    provideRouter(routes, withRouterConfig({ onSameUrlNavigation: 'reload' })),
    // Restaura a sessão web pelo cookie HttpOnly antes da primeira navegação, sem armazenamento local.
    provideAppInitializer(() => inject(SessionService).restore()),
  ],
};
