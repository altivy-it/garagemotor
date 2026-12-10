import { Injectable, inject } from '@angular/core';
import { ApiClient } from './api-client';
import { SessionService } from './session';

export type GarageRole = 'owner' | 'editor' | 'reader';
export type VehicleKind = 'car' | 'motorcycle';
export type Fuel = 'gasoline' | 'ethanol' | 'diesel' | 'flex' | 'electric' | 'other';

export interface Resource<K extends string, A> {
  id: string;
  version: number;
  kind: K;
  attributes: A;
}

export type Garage = Resource<
  'garage',
  { name: string; timezone: string; state: 'active' | 'deleting'; ownerUserId: string }
>;
export type Member = Resource<
  'member',
  { userId: string; displayName: string; role: GarageRole; state: 'active' | 'revoked' }
>;
export type Invite = Resource<
  'invite',
  {
    email: string;
    role: Exclude<GarageRole, 'owner'>;
    state: 'pending' | 'accepted' | 'revoked' | 'expired';
    expiresUtc: string;
  }
>;

export interface VehicleInput {
  label: string;
  kind: VehicleKind;
  brand: string;
  model: string;
  year: number;
  fuel: Fuel;
  plate: string | null;
  renavam: string | null;
  chassis: string | null;
  state: 'active' | 'archived';
}

export type Vehicle = Resource<'vehicle', VehicleInput>;

export interface InviteCode {
  inviteId: string;
  code: string;
  expiresUtc: string;
}

interface Collection<T> {
  items: T[];
  nextCursor: string | null;
}

const maximumPages = 20;

/** Código compartilhável: id do convite + código de uso único, como um único texto opaco ao usuário. */
export function formatInviteShareCode(code: InviteCode): string {
  return `${code.inviteId}.${code.code}`;
}

export function parseInviteShareCode(value: string): { inviteId: string; token: string } | null {
  const match =
    /^([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})\.([A-Za-z0-9_-]{22})$/i.exec(
      value.trim(),
    );
  return match ? { inviteId: match[1].toLowerCase(), token: match[2] } : null;
}

/** Operações tipadas de garagens, membros, convites e veículos (contrato v1). */
@Injectable({ providedIn: 'root' })
export class GarageApi {
  private readonly api = inject(ApiClient);
  private readonly session = inject(SessionService);

  listGarages(): Promise<Garage[]> {
    return this.listAll<Garage>('/garages');
  }

  getGarage(garageId: string): Promise<Garage> {
    return this.api.get<Garage>(`/garages/${this.id(garageId)}`, this.auth());
  }

  createGarage(input: { name: string; timezone: string }, idempotencyKey: string): Promise<Garage> {
    return this.api.post<Garage>('/garages', input, { ...this.auth(), idempotencyKey });
  }

  listMembers(garageId: string): Promise<Member[]> {
    return this.listAll<Member>(`/garages/${this.id(garageId)}/members`);
  }

  changeMemberRole(garageId: string, member: Member, role: 'editor' | 'reader'): Promise<Member> {
    return this.api.put<Member>(
      `/garages/${this.id(garageId)}/members/${this.id(member.id)}`,
      { role },
      { ...this.auth(), version: member.version },
    );
  }

  revokeMember(garageId: string, member: Member): Promise<void> {
    return this.api.delete<void>(`/garages/${this.id(garageId)}/members/${this.id(member.id)}`, {
      ...this.auth(),
      version: member.version,
    });
  }

  transferOwnership(garage: Garage, memberId: string): Promise<Garage> {
    return this.api.post<Garage>(
      `/garages/${this.id(garage.id)}/ownership`,
      { memberId },
      { ...this.auth(), version: garage.version },
    );
  }

  listInvites(garageId: string): Promise<Invite[]> {
    return this.listAll<Invite>(`/garages/${this.id(garageId)}/invites`);
  }

  createInvite(
    garageId: string,
    input: { email: string; role: 'editor' | 'reader' },
    idempotencyKey: string,
  ): Promise<Invite> {
    return this.api.post<Invite>(`/garages/${this.id(garageId)}/invites`, input, {
      ...this.auth(),
      idempotencyKey,
    });
  }

  issueInviteCode(garageId: string, inviteId: string): Promise<InviteCode> {
    return this.api.post<InviteCode>(
      `/garages/${this.id(garageId)}/invites/${this.id(inviteId)}/code`,
      null,
      this.auth(),
    );
  }

  revokeInvite(garageId: string, inviteId: string): Promise<void> {
    return this.api.delete<void>(
      `/garages/${this.id(garageId)}/invites/${this.id(inviteId)}`,
      this.auth(),
    );
  }

  acceptInvite(inviteId: string, token: string): Promise<Invite> {
    return this.api.post<Invite>(`/invites/${this.id(inviteId)}/accept`, { token }, this.auth());
  }

  listVehicles(garageId: string): Promise<Vehicle[]> {
    return this.listAll<Vehicle>(`/garages/${this.id(garageId)}/vehicles`);
  }

  createVehicle(garageId: string, input: VehicleInput, idempotencyKey: string): Promise<Vehicle> {
    return this.api.post<Vehicle>(`/garages/${this.id(garageId)}/vehicles`, input, {
      ...this.auth(),
      idempotencyKey,
    });
  }

  updateVehicle(garageId: string, vehicle: Vehicle, input: VehicleInput): Promise<Vehicle> {
    return this.api.put<Vehicle>(
      `/garages/${this.id(garageId)}/vehicles/${this.id(vehicle.id)}`,
      input,
      { ...this.auth(), version: vehicle.version },
    );
  }

  private async listAll<T>(path: string): Promise<T[]> {
    const items: T[] = [];
    let cursor: string | null = null;
    for (let page = 0; page < maximumPages; page += 1) {
      const query: string = cursor
        ? `?limit=100&cursor=${encodeURIComponent(cursor)}`
        : '?limit=100';
      const response: Collection<T> = await this.api.get<Collection<T>>(
        `${path}${query}`,
        this.auth(),
      );
      items.push(...response.items);
      cursor = response.nextCursor;
      if (!cursor) break;
    }
    return items;
  }

  private auth(): { bearerToken?: string } {
    return { bearerToken: this.session.getBearerToken() };
  }

  /** Ids de rota vêm do usuário (URL): somente UUID entra no path. */
  private id(value: string): string {
    if (!/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(value)) {
      throw new TypeError('Identificador inválido.');
    }
    return value;
  }
}
