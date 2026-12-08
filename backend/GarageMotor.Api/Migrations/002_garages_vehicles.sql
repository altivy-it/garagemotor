-- US1 (FR-002–FR-005/FR-013): garagens, membros, convites e veículos.
-- Expand-only e idempotente: pode ser reaplicada; não remove nem reescreve dados existentes.
-- RLS limita cada transação à garagem do contexto (app.garage_id); a autorização por papel é revalidada pela API.
BEGIN;

SET ROLE garagemotor_migrations;

CREATE TABLE IF NOT EXISTS garagemotor.garages (
    garage_id uuid PRIMARY KEY,
    name varchar(100) NOT NULL CHECK (char_length(btrim(name)) BETWEEN 1 AND 100),
    timezone varchar(100) NOT NULL DEFAULT 'America/Sao_Paulo' CHECK (char_length(timezone) BETWEEN 1 AND 100),
    state text NOT NULL DEFAULT 'active' CHECK (state IN ('active', 'deleting')),
    owner_user_id uuid NOT NULL REFERENCES garagemotor.users (user_id),
    version bigint NOT NULL DEFAULT 1 CHECK (version > 0),
    created_utc timestamptz NOT NULL DEFAULT clock_timestamp(),
    changed_utc timestamptz NOT NULL DEFAULT clock_timestamp()
);

-- MemberResource.id e o parâmetro {id} são o próprio user_id: chave natural, sem surrogate id.
CREATE TABLE IF NOT EXISTS garagemotor.members (
    garage_id uuid NOT NULL REFERENCES garagemotor.garages (garage_id) ON DELETE CASCADE,
    user_id uuid NOT NULL REFERENCES garagemotor.users (user_id) ON DELETE CASCADE,
    role text NOT NULL CHECK (role IN ('owner', 'editor', 'reader')),
    state text NOT NULL DEFAULT 'active' CHECK (state IN ('active', 'revoked')),
    version bigint NOT NULL DEFAULT 1 CHECK (version > 0),
    created_utc timestamptz NOT NULL DEFAULT clock_timestamp(),
    changed_utc timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (garage_id, user_id),
    CONSTRAINT members_owner_is_active CHECK (role <> 'owner' OR state = 'active')
);

CREATE UNIQUE INDEX IF NOT EXISTS members_single_owner_idx
    ON garagemotor.members (garage_id)
    WHERE role = 'owner';

CREATE INDEX IF NOT EXISTS members_user_idx
    ON garagemotor.members (user_id)
    WHERE state = 'active';

CREATE TABLE IF NOT EXISTS garagemotor.invites (
    invite_id uuid PRIMARY KEY,
    garage_id uuid NOT NULL REFERENCES garagemotor.garages (garage_id) ON DELETE CASCADE,
    email_normalized varchar(254) NOT NULL CHECK (char_length(email_normalized) BETWEEN 3 AND 254),
    role text NOT NULL CHECK (role IN ('editor', 'reader')),
    token_hash bytea NOT NULL UNIQUE CHECK (octet_length(token_hash) = 32),
    state text NOT NULL DEFAULT 'pending' CHECK (state IN ('pending', 'accepted', 'revoked')),
    created_by_user_id uuid NOT NULL REFERENCES garagemotor.users (user_id) ON DELETE CASCADE,
    accepted_by_user_id uuid REFERENCES garagemotor.users (user_id) ON DELETE SET NULL,
    version bigint NOT NULL DEFAULT 1 CHECK (version > 0),
    created_utc timestamptz NOT NULL DEFAULT clock_timestamp(),
    expires_utc timestamptz NOT NULL,
    changed_utc timestamptz NOT NULL DEFAULT clock_timestamp(),
    -- "expired" é derivado de pending + expires_utc vencido; a validade nunca passa de 72 horas.
    CONSTRAINT invites_lifetime_max_72_hours CHECK (expires_utc <= created_utc + interval '72 hours'),
    -- Somente convite aceito aponta para quem aceitou (que pode ser anulado se a conta for removida).
    CONSTRAINT invites_accepted_by_only_when_accepted CHECK (state = 'accepted' OR accepted_by_user_id IS NULL)
);

CREATE INDEX IF NOT EXISTS invites_garage_idx
    ON garagemotor.invites (garage_id, created_utc DESC, invite_id);

CREATE TABLE IF NOT EXISTS garagemotor.vehicles (
    vehicle_id uuid PRIMARY KEY,
    garage_id uuid NOT NULL REFERENCES garagemotor.garages (garage_id) ON DELETE CASCADE,
    label varchar(100) NOT NULL CHECK (char_length(btrim(label)) BETWEEN 1 AND 100),
    kind text NOT NULL CHECK (kind IN ('car', 'motorcycle')),
    brand varchar(100) NOT NULL CHECK (char_length(btrim(brand)) BETWEEN 1 AND 100),
    model varchar(100) NOT NULL CHECK (char_length(btrim(model)) BETWEEN 1 AND 100),
    -- O limite superior (ano atual + 1) depende do relógio e é validado pela API.
    year smallint NOT NULL CHECK (year >= 1900),
    fuel text NOT NULL CHECK (fuel IN ('gasoline', 'ethanol', 'diesel', 'flex', 'electric', 'other')),
    plate varchar(10),
    renavam char(11) CHECK (renavam ~ '^[0-9]{11}$'),
    chassis varchar(17),
    state text NOT NULL DEFAULT 'active' CHECK (state IN ('active', 'archived')),
    version bigint NOT NULL DEFAULT 1 CHECK (version > 0),
    created_utc timestamptz NOT NULL DEFAULT clock_timestamp(),
    changed_utc timestamptz NOT NULL DEFAULT clock_timestamp(),
    -- Chave composta para vínculos futuros (despesas, abastecimentos) sem atravessar garagens.
    UNIQUE (garage_id, vehicle_id)
);

CREATE INDEX IF NOT EXISTS vehicles_garage_idx
    ON garagemotor.vehicles (garage_id, created_utc, vehicle_id);

-- Funções auxiliares SECURITY DEFINER com search_path fixo: respondem somente o necessário,
-- sem expor linhas de outras garagens para a role runtime.
CREATE OR REPLACE FUNCTION garagemotor.is_active_member(target_garage uuid, target_user uuid)
RETURNS boolean
LANGUAGE sql
STABLE
SECURITY DEFINER
SET search_path = pg_catalog, garagemotor
AS $$
    SELECT EXISTS (
        SELECT 1 FROM garagemotor.members
        WHERE garage_id = target_garage AND user_id = target_user AND state = 'active');
$$;

CREATE OR REPLACE FUNCTION garagemotor.invite_garage(target_invite uuid)
RETURNS uuid
LANGUAGE sql
STABLE
SECURITY DEFINER
SET search_path = pg_catalog, garagemotor
AS $$
    SELECT garage_id FROM garagemotor.invites WHERE invite_id = target_invite;
$$;

-- Propriedade única e coerente: garages.owner_user_id é sempre o único member owner ativo (verificado no commit).
CREATE OR REPLACE FUNCTION garagemotor.check_garage_owner()
RETURNS trigger
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog, garagemotor
AS $$
DECLARE
    target uuid := COALESCE(NEW.garage_id, OLD.garage_id);
    expected_owner uuid;
    owner_count integer;
BEGIN
    SELECT owner_user_id INTO expected_owner FROM garagemotor.garages WHERE garage_id = target;
    IF expected_owner IS NULL THEN
        RETURN NULL;
    END IF;
    SELECT count(*) INTO owner_count FROM garagemotor.members
    WHERE garage_id = target AND role = 'owner' AND state = 'active' AND user_id = expected_owner;
    IF owner_count <> 1 OR EXISTS (
        SELECT 1 FROM garagemotor.members
        WHERE garage_id = target AND role = 'owner' AND user_id <> expected_owner) THEN
        RAISE EXCEPTION 'garage % must have exactly one active owner matching owner_user_id', target
            USING ERRCODE = '23514';
    END IF;
    RETURN NULL;
END
$$;

DROP TRIGGER IF EXISTS garages_owner_consistency ON garagemotor.garages;
CREATE CONSTRAINT TRIGGER garages_owner_consistency
    AFTER INSERT OR UPDATE OF owner_user_id ON garagemotor.garages
    DEFERRABLE INITIALLY DEFERRED
    FOR EACH ROW EXECUTE FUNCTION garagemotor.check_garage_owner();

DROP TRIGGER IF EXISTS members_owner_consistency ON garagemotor.members;
CREATE CONSTRAINT TRIGGER members_owner_consistency
    AFTER INSERT OR UPDATE OR DELETE ON garagemotor.members
    DEFERRABLE INITIALLY DEFERRED
    FOR EACH ROW EXECUTE FUNCTION garagemotor.check_garage_owner();

REVOKE ALL ON FUNCTION garagemotor.is_active_member(uuid, uuid) FROM PUBLIC;
REVOKE ALL ON FUNCTION garagemotor.invite_garage(uuid) FROM PUBLIC;
REVOKE ALL ON FUNCTION garagemotor.check_garage_owner() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION garagemotor.is_active_member(uuid, uuid) TO garagemotor_runtime;
GRANT EXECUTE ON FUNCTION garagemotor.invite_garage(uuid) TO garagemotor_runtime;

-- RLS: escrita sempre na garagem do contexto; leitura de garagens e memberships próprias para listar.
ALTER TABLE garagemotor.garages ENABLE ROW LEVEL SECURITY;
ALTER TABLE garagemotor.garages FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS garages_context ON garagemotor.garages;
CREATE POLICY garages_context ON garagemotor.garages
    TO garagemotor_runtime
    USING (
        garage_id = NULLIF(current_setting('app.garage_id', true), '')::uuid
        OR garagemotor.is_active_member(garage_id, NULLIF(current_setting('app.actor_id', true), '')::uuid))
    WITH CHECK (garage_id = NULLIF(current_setting('app.garage_id', true), '')::uuid);

ALTER TABLE garagemotor.members ENABLE ROW LEVEL SECURITY;
ALTER TABLE garagemotor.members FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS members_context ON garagemotor.members;
CREATE POLICY members_context ON garagemotor.members
    TO garagemotor_runtime
    USING (
        garage_id = NULLIF(current_setting('app.garage_id', true), '')::uuid
        OR user_id = NULLIF(current_setting('app.actor_id', true), '')::uuid)
    WITH CHECK (garage_id = NULLIF(current_setting('app.garage_id', true), '')::uuid);

ALTER TABLE garagemotor.invites ENABLE ROW LEVEL SECURITY;
ALTER TABLE garagemotor.invites FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS invites_context ON garagemotor.invites;
CREATE POLICY invites_context ON garagemotor.invites
    TO garagemotor_runtime
    USING (garage_id = NULLIF(current_setting('app.garage_id', true), '')::uuid)
    WITH CHECK (garage_id = NULLIF(current_setting('app.garage_id', true), '')::uuid);

ALTER TABLE garagemotor.vehicles ENABLE ROW LEVEL SECURITY;
ALTER TABLE garagemotor.vehicles FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS vehicles_context ON garagemotor.vehicles;
CREATE POLICY vehicles_context ON garagemotor.vehicles
    TO garagemotor_runtime
    USING (garage_id = NULLIF(current_setting('app.garage_id', true), '')::uuid)
    WITH CHECK (garage_id = NULLIF(current_setting('app.garage_id', true), '')::uuid);

-- A role de migrations (dona) mantém acesso operacional explícito, como em audit_events.
DROP POLICY IF EXISTS garages_migrations ON garagemotor.garages;
CREATE POLICY garages_migrations ON garagemotor.garages TO garagemotor_migrations USING (true) WITH CHECK (true);
DROP POLICY IF EXISTS members_migrations ON garagemotor.members;
CREATE POLICY members_migrations ON garagemotor.members TO garagemotor_migrations USING (true) WITH CHECK (true);
DROP POLICY IF EXISTS invites_migrations ON garagemotor.invites;
CREATE POLICY invites_migrations ON garagemotor.invites TO garagemotor_migrations USING (true) WITH CHECK (true);
DROP POLICY IF EXISTS vehicles_migrations ON garagemotor.vehicles;
CREATE POLICY vehicles_migrations ON garagemotor.vehicles TO garagemotor_migrations USING (true) WITH CHECK (true);
DROP POLICY IF EXISTS operation_receipts_migrations_read ON garagemotor.operation_receipts;
CREATE POLICY operation_receipts_migrations_read ON garagemotor.operation_receipts
    FOR SELECT TO garagemotor_migrations USING (true);

GRANT SELECT, INSERT, UPDATE ON garagemotor.garages, garagemotor.members, garagemotor.invites, garagemotor.vehicles
    TO garagemotor_runtime;
-- Exclusão física de garagem/veículo pertence ao fluxo de exclusão (US5), não ao runtime de US1.
REVOKE DELETE ON garagemotor.garages, garagemotor.members, garagemotor.invites, garagemotor.vehicles
    FROM garagemotor_runtime;

RESET ROLE;
COMMIT;
