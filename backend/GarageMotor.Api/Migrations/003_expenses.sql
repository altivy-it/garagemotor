-- US2 (FR-006–FR-009/FR-013): despesas da garagem, com valor inteiro em centavos BRL e anulação como tombstone.
-- Expand-only e idempotente: pode ser reaplicada; não remove nem reescreve dados existentes.
-- Particionada mensalmente por spent_on (partições mensais criadas pelo PartitionManager; default para datas fora da janela).
-- RLS limita cada transação à garagem do contexto (app.garage_id); papel e estado do veículo são revalidados pela API.
BEGIN;

SET ROLE garagemotor_migrations;

CREATE TABLE IF NOT EXISTS garagemotor.expenses (
    expense_id uuid NOT NULL,
    garage_id uuid NOT NULL REFERENCES garagemotor.garages (garage_id) ON DELETE CASCADE,
    vehicle_id uuid NOT NULL,
    spent_on date NOT NULL,
    category text NOT NULL CHECK (category IN ('fuel', 'maintenance', 'insurance', 'tax', 'other')),
    description varchar(500) NOT NULL CHECK (char_length(btrim(description)) BETWEEN 1 AND 500),
    -- Centavos inteiros; sem float/numeric com fração. Zero não é permitido (recarga sem cobrança usa 1 centavo).
    amount_minor bigint NOT NULL CHECK (amount_minor BETWEEN 1 AND 999999999999),
    currency char(3) NOT NULL DEFAULT 'BRL' CHECK (currency = 'BRL'),
    -- Despesa manual não tem vínculo; as derivadas (abastecimento, recarga, manutenção) apontam o registro de origem,
    -- que por sua vez referencia (expense_id, spent_on, garage_id) com ON UPDATE CASCADE nas migrations seguintes.
    origin text NOT NULL DEFAULT 'manual' CHECK (origin IN ('manual', 'fuel', 'electric_charge', 'maintenance')),
    origin_id uuid,
    state text NOT NULL DEFAULT 'active' CHECK (state IN ('active', 'voided')),
    version bigint NOT NULL DEFAULT 1 CHECK (version > 0),
    -- Autoria mínima; a conta removida não apaga a evidência financeira da garagem.
    created_by_user_id uuid REFERENCES garagemotor.users (user_id) ON DELETE SET NULL,
    changed_by_user_id uuid REFERENCES garagemotor.users (user_id) ON DELETE SET NULL,
    created_utc timestamptz NOT NULL DEFAULT clock_timestamp(),
    changed_utc timestamptz NOT NULL DEFAULT clock_timestamp(),
    -- Chave de referência com a data financeira (exigência do particionamento) e a garagem (vínculos sem atravessar garagens).
    PRIMARY KEY (expense_id, spent_on, garage_id),
    CONSTRAINT expenses_origin_link CHECK ((origin = 'manual') = (origin_id IS NULL)),
    -- O veículo pertence à mesma garagem; veículos não são removidos fisicamente fora da exclusão da garagem.
    CONSTRAINT expenses_vehicle_same_garage FOREIGN KEY (garage_id, vehicle_id)
        REFERENCES garagemotor.vehicles (garage_id, vehicle_id)
) PARTITION BY RANGE (spent_on);

CREATE TABLE IF NOT EXISTS garagemotor.expenses_default
    PARTITION OF garagemotor.expenses DEFAULT;

-- Leitura por id dentro da garagem (sem a data no caminho), listagem por data e filtros por veículo.
CREATE INDEX IF NOT EXISTS expenses_garage_id_idx
    ON garagemotor.expenses (garage_id, expense_id);
CREATE INDEX IF NOT EXISTS expenses_garage_spent_idx
    ON garagemotor.expenses (garage_id, spent_on DESC, expense_id DESC);
CREATE INDEX IF NOT EXISTS expenses_garage_vehicle_spent_idx
    ON garagemotor.expenses (garage_id, vehicle_id, spent_on);
CREATE INDEX IF NOT EXISTS expenses_origin_idx
    ON garagemotor.expenses (garage_id, origin, origin_id)
    WHERE origin_id IS NOT NULL;

ALTER TABLE garagemotor.expenses ENABLE ROW LEVEL SECURITY;
ALTER TABLE garagemotor.expenses FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS expenses_context ON garagemotor.expenses;
CREATE POLICY expenses_context ON garagemotor.expenses
    TO garagemotor_runtime
    USING (garage_id = NULLIF(current_setting('app.garage_id', true), '')::uuid)
    WITH CHECK (garage_id = NULLIF(current_setting('app.garage_id', true), '')::uuid);
DROP POLICY IF EXISTS expenses_migrations ON garagemotor.expenses;
CREATE POLICY expenses_migrations ON garagemotor.expenses
    TO garagemotor_migrations USING (true) WITH CHECK (true);

-- O runtime acessa somente a tabela pai (onde a RLS se aplica). Anular é UPDATE de state; não há DELETE no runtime.
GRANT SELECT, INSERT, UPDATE ON garagemotor.expenses TO garagemotor_runtime;
REVOKE DELETE ON garagemotor.expenses FROM garagemotor_runtime;

-- Partições não herdam a RLS da tabela pai: o acesso direto a qualquer partição do schema é retirado do runtime,
-- inclusive das partições já criadas para auditoria, recibos e tentativas de recuperação. O PartitionManager
-- repete essa retirada em cada partição nova.
DO $$
DECLARE
    partition regclass;
BEGIN
    FOR partition IN
        SELECT inheritance.inhrelid::regclass
        FROM pg_inherits AS inheritance
        JOIN pg_class AS parent ON parent.oid = inheritance.inhparent
        JOIN pg_namespace AS namespace ON namespace.oid = parent.relnamespace
        WHERE namespace.nspname = 'garagemotor' AND parent.relkind = 'p'
    LOOP
        EXECUTE format('REVOKE ALL ON TABLE %s FROM garagemotor_runtime', partition);
    END LOOP;
END
$$;

RESET ROLE;
COMMIT;
