import { inject } from '@angular/core';
import { CanActivateFn, Router } from '@angular/router';
import { SessionService } from './session';

/** Rotas da garagem exigem sessão; a autorização por garagem continua sendo da API em cada operação. */
export const authGuard: CanActivateFn = async () => {
  const session = inject(SessionService);
  await session.restore();
  return session.isAuthenticated() ? true : inject(Router).parseUrl('/');
};

/** A tela de acesso leva quem já tem sessão direto às suas garagens. */
export const guestGuard: CanActivateFn = async () => {
  const session = inject(SessionService);
  const router = inject(Router);
  await session.restore();
  return session.isAuthenticated() ? router.parseUrl('/garagens') : true;
};
