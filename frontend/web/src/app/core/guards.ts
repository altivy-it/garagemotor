import { inject } from '@angular/core';
import { CanActivateFn, Router } from '@angular/router';
import { InstanceTarget } from './instance';
import { SessionService } from './session';

/** Rotas da garagem exigem sessão; a autorização por garagem continua sendo da API em cada operação. */
export const authGuard: CanActivateFn = async () => {
  const session = inject(SessionService);
  const router = inject(Router);
  if (needsInstance()) return router.parseUrl('/instancia');
  await session.restore();
  return session.isAuthenticated() ? true : router.parseUrl('/');
};

/** A tela de acesso leva quem já tem sessão direto às suas garagens. */
export const guestGuard: CanActivateFn = async () => {
  const session = inject(SessionService);
  const router = inject(Router);
  if (needsInstance()) return router.parseUrl('/instancia');
  await session.restore();
  return session.isAuthenticated() ? router.parseUrl('/garagens') : true;
};

/** A escolha de instância só existe no app; na web a instância é a origem da página. */
export const instanceGuard: CanActivateFn = () => {
  return inject(InstanceTarget).native ? true : inject(Router).parseUrl('/');
};

/** No app, nenhuma tela de dados abre sem uma instância conferida. */
function needsInstance(): boolean {
  const instance = inject(InstanceTarget);
  return instance.native && instance.origin() === null;
}
