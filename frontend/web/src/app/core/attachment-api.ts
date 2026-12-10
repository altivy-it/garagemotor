import { Injectable, inject } from '@angular/core';
import { ApiClient } from './api-client';
import { Resource } from './garage-api';
import { SessionService } from './session';

export type AttachmentParentKind = 'expense' | 'maintenance';
export type AttachmentMediaType = 'application/pdf' | 'image/jpeg' | 'image/png';

export type Attachment = Resource<
  'attachment',
  {
    parentKind: AttachmentParentKind;
    parentId: string;
    parentDate: string | null;
    originalName: string;
    mediaType: AttachmentMediaType;
    sizeBytes: number;
    sha256: string | null;
    state: 'pending' | 'ready' | 'deleting';
  }
>;

interface Collection<T> {
  items: T[];
  nextCursor: string | null;
}

export const maximumAttachments = 5;
export const maximumAttachmentBytes = 10 * 1024 * 1024;

const extensions: Record<AttachmentMediaType, readonly string[]> = {
  'application/pdf': ['.pdf'],
  'image/jpeg': ['.jpg', '.jpeg'],
  'image/png': ['.png'],
};

const uuidPattern = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/**
 * Tipo aceito pela extensão e, quando o navegador informa, pelo tipo declarado; null fora de PDF/JPEG/PNG.
 * É só uma triagem de interface: o servidor confere o conteúdo e decide.
 */
export function attachmentType(file: Pick<File, 'name' | 'type'>): AttachmentMediaType | null {
  const name = file.name.toLowerCase();
  const byExtension = (Object.keys(extensions) as AttachmentMediaType[]).find((type) =>
    extensions[type].some((extension) => name.endsWith(extension)),
  );
  if (!byExtension) return null;
  return file.type === '' || file.type === byExtension ? byExtension : null;
}

/** Comprovantes (contrato v1): listagem por pai, envio multipart idempotente, download autenticado e remoção. */
@Injectable({ providedIn: 'root' })
export class AttachmentApi {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);

  async list(
    garageId: string,
    parentKind: AttachmentParentKind,
    parentId: string,
  ): Promise<Attachment[]> {
    const query = new URLSearchParams({ parentKind, parentId: this.id(parentId) });
    const response = await this.api.get<Collection<Attachment>>(
      `/garages/${this.id(garageId)}/attachments?${query.toString()}`,
      this.auth(),
    );
    return response.items;
  }

  /** A mesma chave e o mesmo arquivo podem ser reenviados após falha recuperável sem duplicar o comprovante. */
  upload(
    garageId: string,
    parentKind: AttachmentParentKind,
    parentId: string,
    file: File,
    mediaType: AttachmentMediaType,
    key: string,
  ): Promise<Attachment> {
    const form = new FormData();
    form.append('parentKind', parentKind);
    form.append('parentId', this.id(parentId));
    form.append('file', new File([file], file.name, { type: mediaType }), file.name);
    return this.api.postForm<Attachment>(`/garages/${this.id(garageId)}/attachments`, form, {
      ...this.auth(),
      idempotencyKey: key,
    });
  }

  download(garageId: string, attachment: Attachment): Promise<Blob> {
    return this.api.getBlob(
      `/garages/${this.id(garageId)}/attachments/${this.id(attachment.id)}`,
      this.auth(),
    );
  }

  async remove(garageId: string, attachment: Attachment): Promise<void> {
    await this.api.delete<unknown>(
      `/garages/${this.id(garageId)}/attachments/${this.id(attachment.id)}`,
      { ...this.auth(), version: attachment.version },
    );
  }

  private auth(): { bearerToken?: string } {
    return { bearerToken: this.session.getBearerToken() };
  }

  private id(value: string): string {
    if (!uuidPattern.test(value)) throw new TypeError('Identificador inválido.');
    return value;
  }
}
