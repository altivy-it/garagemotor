import { ApplicationConfig, inject, provideAppInitializer } from '@angular/core';
import { provideHttpClient, withFetch } from '@angular/common/http';
import { provideRouter, withRouterConfig } from '@angular/router';
import { routes } from './app.routes';
import { InstanceTarget } from './core/instance';
import { SessionService } from './core/session';

export const appConfig: ApplicationConfig = {
  providers: [
    provideHttpClient(withFetch()),
    // Clicar de novo no link da tela atual recarrega os dados (membership e listas revalidadas).
    provideRouter(routes, withRouterConfig({ onSameUrlNavigation: 'reload' })),
    // Antes da primeira navegação: no app, a instância e a sessão guardadas pelo Keystore; na web, a
    // sessão pelo cookie HttpOnly, sem armazenamento local.
    provideAppInitializer(() => {
      const instance = inject(InstanceTarget);
      const session = inject(SessionService);
      return instance
        .load()
        .then(() =>
          instance.native && instance.origin() === null ? undefined : session.restore(),
        );
    }),
  ],
};
