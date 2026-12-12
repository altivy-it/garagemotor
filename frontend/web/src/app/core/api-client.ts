import { HttpClient, HttpErrorResponse, HttpHeaders } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { firstValueFrom, type Observable } from 'rxjs';
import {
  API_BASE_PATH,
  ApiError,
  assertCompatibleInstance,
  assertIdempotencyKey,
  ifMatchHeader,
  type Instance,
  parseInstance,
  toApiError,
} from './api-contract';
import { InstanceTarget } from './instance';

interface CsrfResponse {
  requestToken: string;
}

export interface RequestOptions {
  /** Sessão Android; na web a sessão é o cookie HttpOnly e o token nunca chega ao JavaScript. */
  bearerToken?: string;
}

export interface CreateOptions extends RequestOptions {
  /** UUID gerado uma vez por intenção de criação e reutilizado ao repetir após falha recuperável. */
  idempotencyKey?: string;
  /** Versão exigida por ações POST sobre recurso existente (ex.: transferência de propriedade). */
  version?: number;
}

export interface UpdateOptions extends RequestOptions {
  version: number;
}

type MutationMethod = 'POST' | 'PUT' | 'DELETE';

const publicMutations = ['/accounts', '/sessions', '/recovery-requests', '/recovery-confirmations'];

@Injectable({ providedIn: 'root' })
export class ApiClient {
  private readonly http = inject(HttpClient);
  private readonly instance = inject(InstanceTarget);
  private csrfRequest: Promise<string> | null = null;
  /** Na web a sessão é o cookie HttpOnly da própria origem; no app a credencial é só o bearer. */
  private readonly withCredentials = !this.instance.native;

  /**
   * Identidade pública e compatibilidade; incompatibilidade ou resposta inválida lança ApiError.
   * No app, `origin` (URL-base) permite conferir uma instância antes de selecioná-la.
   */
  async getInstance(origin?: string): Promise<Instance> {
    const body = await this.send(this.http.get<unknown>(this.url('/instance', origin)));
    return assertCompatibleInstance(parseInstance(body));
  }

  get<T>(path: string, options: RequestOptions = {}): Promise<T> {
    return this.send(
      this.http.get<T>(this.url(path), {
        headers: this.headers(options.bearerToken),
        withCredentials: this.withCredentials,
      }),
    );
  }

  async post<T>(path: string, body: unknown, options: CreateOptions = {}): Promise<T> {
    let headers = await this.headersForMutation('POST', path, options.bearerToken);
    if (options.idempotencyKey !== undefined) {
      headers = headers.set('Idempotency-Key', assertIdempotencyKey(options.idempotencyKey));
    }
    if (options.version !== undefined) {
      headers = headers.set('If-Match', ifMatchHeader(options.version));
    }
    return this.send(
      this.http.post<T>(this.url(path), body, { headers, withCredentials: this.withCredentials }),
    );
  }

  /** Envio multipart (comprovantes): o navegador define o boundary; CSRF e Idempotency-Key como nas demais criações. */
  async postForm<T>(path: string, body: FormData, options: CreateOptions = {}): Promise<T> {
    let headers = await this.headersForMutation('POST', path, options.bearerToken);
    if (options.idempotencyKey !== undefined) {
      headers = headers.set('Idempotency-Key', assertIdempotencyKey(options.idempotencyKey));
    }
    return this.send(
      this.http.post<T>(this.url(path), body, { headers, withCredentials: this.withCredentials }),
    );
  }

  /** Download autenticado como Blob, sem URL pública: a sessão (cookie ou bearer) vai em cada pedido. */
  async getBlob(path: string, options: RequestOptions = {}): Promise<Blob> {
    try {
      return await firstValueFrom(
        this.http.get(this.url(path), {
          headers: this.headers(options.bearerToken),
          withCredentials: this.withCredentials,
          responseType: 'blob',
        }),
      );
    } catch (error: unknown) {
      if (error instanceof HttpErrorResponse) {
        // O corpo de erro chega como Blob; o problem+json é lido para manter a mesma classificação.
        const body = error.error instanceof Blob ? await readJson(error.error) : error.error;
        throw toApiError(error.status, body, error.headers?.get('Retry-After'));
      }
      throw error;
    }
  }

  async put<T>(path: string, body: unknown, options: UpdateOptions): Promise<T> {
    const headers = (await this.headersForMutation('PUT', path, options.bearerToken)).set(
      'If-Match',
      ifMatchHeader(options.version),
    );
    return this.send(
      this.http.put<T>(this.url(path), body, { headers, withCredentials: this.withCredentials }),
    );
  }

  async delete<T>(path: string, options: RequestOptions & { version?: number } = {}): Promise<T> {
    let headers = await this.headersForMutation('DELETE', path, options.bearerToken);
    if (options.version !== undefined) {
      headers = headers.set('If-Match', ifMatchHeader(options.version));
    }
    return this.send(
      this.http.delete<T>(this.url(path), { headers, withCredentials: this.withCredentials }),
    );
  }

  /** O token antiforgery é vinculado à identidade: descartar ao entrar ou sair. */
  resetCsrf(): void {
    this.csrfRequest = null;
  }

  private async send<T>(request: Observable<T>): Promise<T> {
    try {
      return await firstValueFrom(request);
    } catch (error: unknown) {
      if (error instanceof HttpErrorResponse) {
        throw toApiError(error.status, error.error, error.headers?.get('Retry-After'));
      }
      throw error;
    }
  }

  private url(path: string, origin?: string): string {
    if (!path.startsWith('/') || path.includes('..') || path.includes('//') || path.includes('#')) {
      throw new TypeError('API path must be relative to /api/v1.');
    }
    if (this.instance.native) {
      // App Android: sempre a instância HTTPS escolhida (ou a que está sendo conferida), nunca a origem local.
      const base = origin ?? this.instance.origin();
      if (base === null) {
        throw new ApiError('network', 0);
      }
      // `base` é a URL-base normalizada (termina em `/`), com ou sem caminho-base.
      return new URL(`${API_BASE_PATH}${path}`, base).toString();
    }
    const url = new URL(`${API_BASE_PATH}${path}`, document.baseURI);
    return `${url.pathname}${url.search}`;
  }

  private headers(bearerToken?: string): HttpHeaders {
    let headers = new HttpHeaders();
    if (bearerToken) {
      headers = headers.set('Authorization', `Bearer ${bearerToken}`);
    }
    return headers;
  }

  private async headersForMutation(
    method: MutationMethod,
    path: string,
    bearerToken?: string,
  ): Promise<HttpHeaders> {
    let headers = this.headers(bearerToken);
    if (!bearerToken && !(method === 'POST' && publicMutations.includes(path))) {
      headers = headers.set('X-CSRF-Token', await this.getCsrfToken());
    }
    return headers;
  }

  private getCsrfToken(): Promise<string> {
    if (!this.csrfRequest) {
      this.csrfRequest = this.send(
        this.http.get<CsrfResponse>(this.url('/csrf'), { withCredentials: this.withCredentials }),
      )
        .then((response) => response.requestToken)
        .catch((error: unknown) => {
          this.csrfRequest = null;
          throw error;
        });
    }
    return this.csrfRequest;
  }
}

async function readJson(blob: Blob): Promise<unknown> {
  try {
    return JSON.parse(await blob.text()) as unknown;
  } catch {
    return undefined;
  }
}

export { ApiError };
