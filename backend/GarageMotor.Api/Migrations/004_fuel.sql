-- US3 (FR-010–FR-013): abastecimentos de combustível líquido, cada um ligado a uma única despesa de combustível (US2).
-- Expand-only e idempotente: pode ser reaplicada; não remove nem reescreve dados existentes.
-- Particionada mensalmente por occurred_on (partições mensais criadas pelo PartitionManager; default fora da janela).
-- O valor pago vive somente na despesa vinculada (fonte única dos totais); o abastecimento guarda a medição.
-- RLS limita cada transação à garagem do contexto (app.garage_id); papel, veículo e sequência são validados pela API.
BEGIN;

SET ROLE garagemotor_migrations;

CREATE TABLE IF NOT EXISTS garagemotor.fuel_records (
    fuel_record_id uuid NOT NULL,
    garage_id uuid NOT NULL REFERENCES garagemotor.garages (garage_id) ON DELETE CASCADE,
    vehicle_id uuid NOT NULL,
    occurred_on date NOT NULL,
    odometer_km integer NOT NULL CHECK (odometer_km BETWEEN 0 AND 9999999),
    -- Volume em mililitros inteiros; sem float.
    volume_ml integer NOT NULL CHECK (volume_ml BETWEEN 1 AND 1000000),
    fuel text NOT NULL CHECK (fuel IN ('gasoline', 'ethanol', 'diesel', 'other')),
    full_tank boolean NOT NULL,
    station varchar(200) CHECK (station IS NULL OR char_length(btrim(station)) BETWEEN 1 AND 200),
    -- Justificativa de leitura fora de sequência (FR-012); a exigência é verificada pela API sob bloqueio do veículo.
    historical_reason varchar(500) CHECK (historical_reason IS NULL OR char_length(btrim(historical_reason)) BETWEEN 1 AND 500),
    expense_id uuid NOT NULL,
    expense_date date NOT NULL,
    state text NOT NULL DEFAULT 'active' CHECK (state IN ('active', 'voided')),
    version bigint NOT NULL DEFAULT 1 CHECK (version > 0),
    created_by_user_id uuid REFERENCES garagemotor.users (user_id) ON DELETE SET NULL,
    changed_by_user_id uuid REFERENCES garagemotor.users (user_id) ON DELETE SET NULL,
    created_utc timestamptz NOT NULL DEFAULT clock_timestamp(),
    changed_utc timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (fuel_record_id, occurred_on, garage_id),
    -- A despesa tem a data do abastecimento; mudar só um dos lados é recusado.
    CONSTRAINT fuel_records_expense_date_matches CHECK (expense_date = occurred_on),
    CONSTRAINT fuel_records_vehicle_same_garage FOREIGN KEY (garage_id, vehicle_id)
        REFERENCES garagemotor.vehicles (garage_id, vehicle_id),
    -- Referência pela chave com data financeira e garagem: nunca atravessa garagens. DEFERRABLE (verificada
    -- imediatamente por padrão) para que a correção de data e a criação de partição mensal, que move linhas da
    -- default com DELETE/INSERT, adiem a verificação até a despesa estar de novo no lugar, na mesma transação.
    CONSTRAINT fuel_records_expense FOREIGN KEY (expense_id, expense_date, garage_id)
        REFERENCES garagemotor.expenses (expense_id, spent_on, garage_id)
        ON UPDATE CASCADE ON DELETE NO ACTION
        DEFERRABLE INITIALLY IMMEDIATE
) PARTITION BY RANGE (occurred_on);

CREATE TABLE IF NOT EXISTS garagemotor.fuel_records_default
    PARTITION OF garagemotor.fuel_records DEFAULT;

-- Leitura por id na garagem, histórico por data, sequência por veículo (data, odômetro) e vínculo com a despesa.
CREATE INDEX IF NOT EXISTS fuel_records_garage_id_idx
    ON garagemotor.fuel_records (garage_id, fuel_record_id);
CREATE INDEX IF NOT EXISTS fuel_records_garage_occurred_idx
    ON garagemotor.fuel_records (garage_id, occurred_on DESC, fuel_record_id DESC);
CREATE INDEX IF NOT EXISTS fuel_records_vehicle_sequence_idx
    ON garagemotor.fuel_records (garage_id, vehicle_id, occurred_on, odometer_km)
    WHERE state = 'active';
CREATE INDEX IF NOT EXISTS fuel_records_expense_idx
    ON garagemotor.fuel_records (garage_id, expense_id, expense_date);

ALTER TABLE garagemotor.fuel_records ENABLE ROW LEVEL SECURITY;
ALTER TABLE garagemotor.fuel_records FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS fuel_records_context ON garagemotor.fuel_records;
CREATE POLICY fuel_records_context ON garagemotor.fuel_records
    TO garagemotor_runtime
    USING (garage_id = NULLIF(current_setting('app.garage_id', true), '')::uuid)
    WITH CHECK (garage_id = NULLIF(current_setting('app.garage_id', true), '')::uuid);
DROP POLICY IF EXISTS fuel_records_migrations ON garagemotor.fuel_records;
CREATE POLICY fuel_records_migrations ON garagemotor.fuel_records
    TO garagemotor_migrations USING (true) WITH CHECK (true);

-- Runtime somente na tabela pai; anular é UPDATE de state, sem DELETE.
GRANT SELECT, INSERT, UPDATE ON garagemotor.fuel_records TO garagemotor_runtime;
REVOKE DELETE ON garagemotor.fuel_records FROM garagemotor_runtime;

-- Partições não herdam a RLS da tabela pai: retirar o acesso direto do runtime, como na 003.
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
