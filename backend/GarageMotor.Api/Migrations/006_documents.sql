-- US5 (FR-018–FR-020): comprovantes ligados a despesa ou manutenção. Expand-only e idempotente.
-- O conteúdo fica no volume privado da API, fora do banco; a linha guarda metadados, integridade (sha256) e a chave
-- opaca gerada pelo servidor. O nome original é só metadado e nunca compõe o caminho físico.
BEGIN;

SET ROLE garagemotor_migrations;

-- Chave composta para o vínculo com a garagem (manutenção não tinha unicidade por garagem).
DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conrelid = 'garagemotor.maintenance'::regclass AND conname = 'maintenance_garage_key'
    ) THEN
        ALTER TABLE garagemotor.maintenance ADD CONSTRAINT maintenance_garage_key UNIQUE (garage_id, maintenance_id);
    END IF;
END
$$;

CREATE TABLE IF NOT EXISTS garagemotor.attachments (
    attachment_id uuid PRIMARY KEY,
    garage_id uuid NOT NULL REFERENCES garagemotor.garages (garage_id) ON DELETE CASCADE,
    parent_kind text NOT NULL CHECK (parent_kind IN ('expense', 'maintenance')),
    -- Despesa é particionada por data: o vínculo leva id, data e garagem e acompanha correções de data (cascade).
    expense_id uuid,
    expense_date date,
    maintenance_id uuid,
    original_name varchar(255) NOT NULL CHECK (char_length(original_name) BETWEEN 1 AND 255),
    media_type text NOT NULL CHECK (media_type IN ('application/pdf', 'image/jpeg', 'image/png')),
    size_bytes integer NOT NULL CHECK (size_bytes BETWEEN 1 AND 10485760),
    sha256 text CHECK (sha256 ~ '^[a-f0-9]{64}$'),
    storage_key text NOT NULL UNIQUE CHECK (storage_key ~ '^[a-f0-9]{32}$'),
    state text NOT NULL DEFAULT 'pending' CHECK (state IN ('pending', 'ready', 'deleting')),
    version bigint NOT NULL DEFAULT 1 CHECK (version > 0),
    created_by_user_id uuid REFERENCES garagemotor.users (user_id) ON DELETE SET NULL,
    changed_by_user_id uuid REFERENCES garagemotor.users (user_id) ON DELETE SET NULL,
    created_utc timestamptz NOT NULL DEFAULT clock_timestamp(),
    changed_utc timestamptz NOT NULL DEFAULT clock_timestamp(),
    CONSTRAINT attachments_parent_shape CHECK (
        (parent_kind = 'expense' AND expense_id IS NOT NULL AND expense_date IS NOT NULL AND maintenance_id IS NULL) OR
        (parent_kind = 'maintenance' AND maintenance_id IS NOT NULL AND expense_id IS NULL AND expense_date IS NULL)),
    -- Somente conteúdo conferido pode ser servido: ready exige hash.
    CONSTRAINT attachments_ready_has_hash CHECK (state <> 'ready' OR sha256 IS NOT NULL),
    -- Mesmo desenho dos registros derivados: adiável na transação; o PartitionManager retira e recria esta FK quando
    -- move despesas da default.
    CONSTRAINT attachments_expense FOREIGN KEY (expense_id, expense_date, garage_id)
        REFERENCES garagemotor.expenses (expense_id, spent_on, garage_id)
        ON UPDATE CASCADE ON DELETE NO ACTION
        DEFERRABLE INITIALLY IMMEDIATE,
    CONSTRAINT attachments_maintenance FOREIGN KEY (garage_id, maintenance_id)
        REFERENCES garagemotor.maintenance (garage_id, maintenance_id)
);

CREATE INDEX IF NOT EXISTS attachments_expense_idx
    ON garagemotor.attachments (garage_id, expense_id, created_utc)
    WHERE parent_kind = 'expense';
CREATE INDEX IF NOT EXISTS attachments_maintenance_idx
    ON garagemotor.attachments (garage_id, maintenance_id, created_utc)
    WHERE parent_kind = 'maintenance';
CREATE INDEX IF NOT EXISTS attachments_state_idx
    ON garagemotor.attachments (state, created_utc)
    WHERE state <> 'ready';

ALTER TABLE garagemotor.attachments ENABLE ROW LEVEL SECURITY;
ALTER TABLE garagemotor.attachments FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS attachments_context ON garagemotor.attachments;
CREATE POLICY attachments_context ON garagemotor.attachments TO garagemotor_runtime
    USING (garage_id = NULLIF(current_setting('app.garage_id', true), '')::uuid)
    WITH CHECK (garage_id = NULLIF(current_setting('app.garage_id', true), '')::uuid);
DROP POLICY IF EXISTS attachments_migrations ON garagemotor.attachments;
CREATE POLICY attachments_migrations ON garagemotor.attachments TO garagemotor_migrations USING (true) WITH CHECK (true);
-- Sem exclusão física pelo runtime: remover marca deleting e a coleta apaga só o arquivo.
GRANT SELECT, INSERT, UPDATE ON garagemotor.attachments TO garagemotor_runtime;
REVOKE DELETE ON garagemotor.attachments FROM garagemotor_runtime;

RESET ROLE;
COMMIT;
