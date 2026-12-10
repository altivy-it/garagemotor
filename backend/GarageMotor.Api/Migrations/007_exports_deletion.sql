-- US6 (FR-013, FR-023, FR-024): exportação familiar, exclusão de garagem, catálogo de backups e autoridade de exclusões.
-- Expand-only e idempotente.
--
-- `garagemotor.exports` é dado de domínio da garagem (RLS por garagem, removido com ela). O controle operacional fica no
-- schema separado `garagemotor_ops`, que o snapshot de backup nunca copia: a restauração não pode substituir a autoridade
-- de exclusões nem o catálogo de cópias por tabelas antigas de um dump (data-model, "DeletionAuthority").
BEGIN;

SET ROLE garagemotor_migrations;

CREATE TABLE IF NOT EXISTS garagemotor.exports (
    export_id uuid PRIMARY KEY,
    garage_id uuid NOT NULL REFERENCES garagemotor.garages (garage_id) ON DELETE CASCADE,
    requested_by_user_id uuid NOT NULL REFERENCES garagemotor.users (user_id) ON DELETE CASCADE,
    state text NOT NULL DEFAULT 'pending' CHECK (state IN ('pending', 'running', 'ready', 'failed', 'expired')),
    created_utc timestamptz NOT NULL DEFAULT clock_timestamp(),
    expires_utc timestamptz NOT NULL,
    started_utc timestamptz,
    completed_utc timestamptz,
    sha256 bytea CHECK (sha256 IS NULL OR octet_length(sha256) = 32),
    size_bytes bigint CHECK (size_bytes IS NULL OR size_bytes > 0),
    storage_key varchar(64) CHECK (storage_key IS NULL OR storage_key ~ '^[a-f0-9]{32}$'),
    version bigint NOT NULL DEFAULT 1 CHECK (version > 0),
    CONSTRAINT exports_expire_after_24_hours CHECK (expires_utc = created_utc + interval '24 hours'),
    CONSTRAINT exports_ready_has_file CHECK (
        state <> 'ready' OR (sha256 IS NOT NULL AND size_bytes IS NOT NULL AND storage_key IS NOT NULL AND completed_utc IS NOT NULL))
);

CREATE INDEX IF NOT EXISTS exports_pending_idx ON garagemotor.exports (state, created_utc) WHERE state IN ('pending', 'running', 'ready');
CREATE INDEX IF NOT EXISTS exports_garage_idx ON garagemotor.exports (garage_id, created_utc);

ALTER TABLE garagemotor.exports ENABLE ROW LEVEL SECURITY;
ALTER TABLE garagemotor.exports FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS exports_context ON garagemotor.exports;
CREATE POLICY exports_context ON garagemotor.exports TO garagemotor_runtime
    USING (garage_id = NULLIF(current_setting('app.garage_id', true), '')::uuid)
    WITH CHECK (garage_id = NULLIF(current_setting('app.garage_id', true), '')::uuid);
DROP POLICY IF EXISTS exports_migrations ON garagemotor.exports;
CREATE POLICY exports_migrations ON garagemotor.exports TO garagemotor_migrations USING (true) WITH CHECK (true);
-- O runtime cria e lê; estado e arquivo são do worker (role de migrations), que também expira e coleta.
GRANT SELECT, INSERT ON garagemotor.exports TO garagemotor_runtime;
REVOKE UPDATE, DELETE ON garagemotor.exports FROM garagemotor_runtime;

-- A exclusão remove recibos e auditoria da garagem (sem FK para garages) e a restauração os recarrega.
DROP POLICY IF EXISTS operation_receipts_migrations_delete ON garagemotor.operation_receipts;
CREATE POLICY operation_receipts_migrations_delete ON garagemotor.operation_receipts
    FOR DELETE TO garagemotor_migrations USING (true);
DROP POLICY IF EXISTS operation_receipts_migrations_insert ON garagemotor.operation_receipts;
CREATE POLICY operation_receipts_migrations_insert ON garagemotor.operation_receipts
    FOR INSERT TO garagemotor_migrations WITH CHECK (true);

CREATE SCHEMA IF NOT EXISTS garagemotor_ops AUTHORIZATION garagemotor_migrations;
REVOKE ALL ON SCHEMA garagemotor_ops FROM PUBLIC;
GRANT USAGE ON SCHEMA garagemotor_ops TO garagemotor_runtime;

-- Identidade da instância de origem: a autoridade exportada só vale para cópias desta origem.
CREATE TABLE IF NOT EXISTS garagemotor_ops.instance (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    source_instance_id uuid NOT NULL DEFAULT gen_random_uuid(),
    created_utc timestamptz NOT NULL DEFAULT clock_timestamp()
);
INSERT INTO garagemotor_ops.instance DEFAULT VALUES ON CONFLICT (singleton) DO NOTHING;

-- Registro de pedidos de exclusão: sequência monotônica, prazo absoluto de 30 dias, sem FK para a garagem (sobrevive a
-- ela). O runtime só insere o pedido; a conclusão é do worker.
CREATE TABLE IF NOT EXISTS garagemotor_ops.deletion_authority (
    sequence bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    garage_id uuid NOT NULL UNIQUE,
    requested_utc timestamptz NOT NULL,
    deadline_utc timestamptz NOT NULL,
    state text NOT NULL DEFAULT 'requested' CHECK (state IN ('requested', 'completed')),
    completed_utc timestamptz,
    CONSTRAINT deletion_authority_deadline_30_days CHECK (deadline_utc = requested_utc + interval '30 days'),
    CONSTRAINT deletion_authority_completion CHECK ((state = 'completed') = (completed_utc IS NOT NULL))
);

-- Catálogo das cópias gerenciadas. `location_key` é o nome privado da cópia no destino do operador (nunca publicado).
CREATE TABLE IF NOT EXISTS garagemotor_ops.backup_catalog (
    backup_id uuid PRIMARY KEY,
    created_utc timestamptz NOT NULL,
    registered_utc timestamptz NOT NULL DEFAULT clock_timestamp(),
    expires_utc timestamptz NOT NULL,
    manifest_sha256 bytea NOT NULL CHECK (octet_length(manifest_sha256) = 32),
    location_key varchar(200) NOT NULL UNIQUE CHECK (location_key ~ '^[A-Za-z0-9][A-Za-z0-9._-]{0,199}$'),
    garage_ids uuid[] NOT NULL,
    state text NOT NULL CHECK (state IN ('creating', 'ready', 'expired', 'deleting', 'deleted')),
    effective_deadline_utc timestamptz NOT NULL,
    derived_from uuid REFERENCES garagemotor_ops.backup_catalog (backup_id),
    removed_utc timestamptz,
    CONSTRAINT backup_catalog_expiry_after_creation CHECK (expires_utc > created_utc),
    CONSTRAINT backup_catalog_removal CHECK ((state = 'deleted') = (removed_utc IS NOT NULL))
);

-- Confirmação de remoção por cópia (inteira ou de uma garagem por reprocessamento), sem localização.
CREATE TABLE IF NOT EXISTS garagemotor_ops.backup_removals (
    removal_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    backup_id uuid NOT NULL REFERENCES garagemotor_ops.backup_catalog (backup_id),
    garage_id uuid,
    reason text NOT NULL CHECK (reason IN ('expired', 'garage-deletion')),
    replacement_id uuid REFERENCES garagemotor_ops.backup_catalog (backup_id),
    confirmed_utc timestamptz NOT NULL DEFAULT clock_timestamp()
);

-- Pausa de escrita para snapshot consistente: a ferramenta pede, a API bloqueia novas escritas com 503, drena as que
-- estão em curso e confirma com o mesmo token.
CREATE TABLE IF NOT EXISTS garagemotor_ops.maintenance (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    requested_token uuid,
    requested_utc timestamptz,
    acknowledged_token uuid,
    acknowledged_utc timestamptz
);
INSERT INTO garagemotor_ops.maintenance DEFAULT VALUES ON CONFLICT (singleton) DO NOTHING;

-- Prazo efetivo: o mais restritivo entre a expiração da cópia e os prazos de exclusão das garagens que ela contém. Uma
-- cópia criada durante o processamento herda o prazo original; nunca é estendido.
CREATE OR REPLACE FUNCTION garagemotor_ops.apply_backup_deadline()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
DECLARE
    deletion_deadline timestamptz;
BEGIN
    SELECT min(d.deadline_utc) INTO deletion_deadline
    FROM garagemotor_ops.deletion_authority d
    WHERE d.garage_id = ANY (NEW.garage_ids);
    NEW.effective_deadline_utc := LEAST(NEW.expires_utc, deletion_deadline,
        CASE WHEN TG_OP = 'UPDATE' THEN OLD.effective_deadline_utc END,
        CASE WHEN TG_OP = 'INSERT' THEN NEW.effective_deadline_utc END);
    RETURN NEW;
END
$$;

DROP TRIGGER IF EXISTS backup_catalog_deadline ON garagemotor_ops.backup_catalog;
CREATE TRIGGER backup_catalog_deadline
    BEFORE INSERT OR UPDATE ON garagemotor_ops.backup_catalog
    FOR EACH ROW EXECUTE FUNCTION garagemotor_ops.apply_backup_deadline();

-- Novo pedido antecipa o prazo de todas as cópias que contêm a garagem, inclusive as anteriores ao pedido. Roda como
-- dono (o runtime só insere o pedido e não lê o catálogo).
CREATE OR REPLACE FUNCTION garagemotor_ops.propagate_deletion_deadline()
RETURNS trigger
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog
AS $$
BEGIN
    UPDATE garagemotor_ops.backup_catalog
    SET effective_deadline_utc = LEAST(effective_deadline_utc, NEW.deadline_utc)
    WHERE NEW.garage_id = ANY (garage_ids) AND state <> 'deleted';
    RETURN NEW;
END
$$;
REVOKE ALL ON FUNCTION garagemotor_ops.propagate_deletion_deadline() FROM PUBLIC;

DROP TRIGGER IF EXISTS deletion_authority_propagate ON garagemotor_ops.deletion_authority;
CREATE TRIGGER deletion_authority_propagate
    AFTER INSERT ON garagemotor_ops.deletion_authority
    FOR EACH ROW EXECUTE FUNCTION garagemotor_ops.propagate_deletion_deadline();

REVOKE ALL ON ALL TABLES IN SCHEMA garagemotor_ops FROM garagemotor_runtime;
GRANT SELECT ON garagemotor_ops.instance, garagemotor_ops.maintenance TO garagemotor_runtime;
GRANT UPDATE (acknowledged_token, acknowledged_utc) ON garagemotor_ops.maintenance TO garagemotor_runtime;
GRANT SELECT (garage_id, state) ON garagemotor_ops.deletion_authority TO garagemotor_runtime;
GRANT INSERT (garage_id, requested_utc, deadline_utc) ON garagemotor_ops.deletion_authority TO garagemotor_runtime;

RESET ROLE;
COMMIT;
