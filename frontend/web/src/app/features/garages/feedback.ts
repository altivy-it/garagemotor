import { ApiError } from '../../core/api-contract';

/** Mensagem pt-BR para falhas da API, sem detalhes internos; conflitos pedem revisão, não sobrescrita. */
export function describeFailure(error: unknown): string {
  if (!(error instanceof ApiError)) return 'Não foi possível concluir a operação. Tente novamente.';
  switch (error.kind) {
    case 'network':
    case 'unavailable':
      return 'Serviço indisponível no momento. Tente novamente em instantes.';
    case 'rate-limited':
      return 'Muitas tentativas. Aguarde antes de tentar novamente.';
    case 'conflict':
      return 'Os dados mudaram enquanto você editava. A lista foi atualizada; revise e tente novamente.';
    case 'session':
      return 'Sua sessão terminou. Entre novamente para continuar.';
    default:
      if (error.status === 403) return 'Seu papel nesta garagem não permite esta ação.';
      if (error.status === 404) return 'Este item não está mais disponível nesta garagem.';
      if (error.status === 400) return 'Confira os dados informados.';
      return 'Não foi possível concluir a operação. Confira os dados e tente novamente.';
  }
}

export function isSessionEnded(error: unknown): boolean {
  return error instanceof ApiError && error.kind === 'session';
}

export function isRecoverable(error: unknown): boolean {
  return error instanceof ApiError && error.recoverable;
}

export function focusFirstField(container: HTMLElement | undefined): void {
  setTimeout(() =>
    container?.querySelector<HTMLElement>('input:not([readonly]), select, textarea')?.focus(),
  );
}
