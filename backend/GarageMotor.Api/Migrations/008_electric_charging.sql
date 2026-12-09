-- US8 (FR-032): tarifa doméstica por vigência e recargas de veículos elétricos, cada recarga ligada a uma única despesa
-- de combustível (US2) com origem electric_charge. Expand-only e idempotente: pode ser reaplicada sem remover dados.
-- A validação de expenses.origin já aceita electric_charge desde a 003; nenhuma origem existente é removida.
-- O valor pago vive somente na despesa vinculada (fonte única dos totais); a recarga guarda energia, odômetro, tipo e o
-- snapshot da tarifa usada (somente em casa). Recargas são particionadas mensalmente por occurred_on.
BEGIN;

SET ROLE garagemotor_migrations;

-- Histórico imutável: uma vigência por data e garagem; nova tarifa não sobrescreve nem reprecifica nada.
CREATE TABLE IF NOT EXISTS garagemotor.electricity_tariffs (
    tariff_id uuid PRIMARY KEY,
    garage_id uuid NOT NULL REFERENCES garagemotor.garages (garage_id) ON DELETE CASCADE,
    effective_from date NOT NULL,
    rate_minor_per_kwh bigint NOT NULL CHECK (rate_minor_per_kwh BETWEEN 1 AND 999999999999),
    version bigint NOT NULL DEFAULT 1 CHECK (version > 0),
    created_by_user_id uuid REFERENCES garagemotor.users (user_id) ON DELETE SET NULL,
    created_utc timestamptz NOT NULL DEFAULT clock_timestamp(),
    CONSTRAINT electricity_tariffs_one_per_date UNIQUE (garage_id, effective_from)
);

ALTER TABLE garagemotor.electricity_tariffs ENABLE ROW LEVEL SECURITY;
ALTER TABLE garagemotor.electricity_tariffs FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS electricity_tariffs_context ON garagemotor.electricity_tariffs;
CREATE POLICY electricity_tariffs_context ON garagemotor.electricity_tariffs
    TO garagemotor_runtime
    USING (garage_id = NULLIF(current_setting('app.garage_id', true), '')::uuid)
    WITH CHECK (garage_id = NULLIF(current_setting('app.garage_id', true), '')::uuid);
DROP POLICY IF EXISTS electricity_tariffs_migrations ON garagemotor.electricity_tariffs;
CREATE POLICY electricity_tariffs_migrations ON garagemotor.electricity_tariffs
    TO garagemotor_migrations USING (true) WITH CHECK (true);

-- Sem UPDATE nem DELETE no runtime: a tarifa histórica não muda depois de gravada.
GRANT SELECT, INSERT ON garagemotor.electricity_tariffs TO garagemotor_runtime;
REVOKE UPDATE, DELETE ON garagemotor.electricity_tariffs FROM garagemotor_runtime;

CREATE TABLE IF NOT EXISTS garagemotor.electric_charges (
    charge_id uuid NOT NULL,
    garage_id uuid NOT NULL REFERENCES garagemotor.garages (garage_id) ON DELETE CASCADE,
    vehicle_id uuid NOT NULL,
    occurred_on date NOT NULL,
    -- Energia em Wh inteiros (exibida em kWh com três casas); sem float.
    energy_wh integer NOT NULL CHECK (energy_wh BETWEEN 1 AND 1000000),
    odometer_km integer NOT NULL CHECK (odometer_km BETWEEN 0 AND 9999999),
    full_at_end boolean NOT NULL,
    source text NOT NULL CHECK (source IN ('home', 'public')),
    station varchar(200) CHECK (station IS NULL OR char_length(btrim(station)) BETWEEN 1 AND 200),
    -- Snapshot da tarifa doméstica usada no custo; recarga pública não tem tarifa.
    tariff_rate_minor_per_kwh bigint CHECK (tariff_rate_minor_per_kwh BETWEEN 1 AND 999999999999),
    expense_id uuid NOT NULL,
    expense_date date NOT NULL,
    state text NOT NULL DEFAULT 'active' CHECK (state IN ('active', 'voided')),
    version bigint NOT NULL DEFAULT 1 CHECK (version > 0),
    created_by_user_id uuid REFERENCES garagemotor.users (user_id) ON DELETE SET NULL,
    changed_by_user_id uuid REFERENCES garagemotor.users (user_id) ON DELETE SET NULL,
    created_utc timestamptz NOT NULL DEFAULT clock_timestamp(),
    changed_utc timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (charge_id, occurred_on, garage_id),
    CONSTRAINT electric_charges_tariff_snapshot CHECK ((source = 'home') = (tariff_rate_minor_per_kwh IS NOT NULL)),
    CONSTRAINT electric_charges_expense_date_matches CHECK (expense_date = occurred_on),
    CONSTRAINT electric_charges_vehicle_same_garage FOREIGN KEY (garage_id, vehicle_id)
        REFERENCES garagemotor.vehicles (garage_id, vehicle_id),
    -- Mesmo desenho do abastecimento (004): referência pela chave com data e garagem, adiável dentro da transação
    -- de correção; o PartitionManager retira e recria esta FK quando move despesas da default.
    CONSTRAINT electric_charges_expense FOREIGN KEY (expense_id, expense_date, garage_id)
        REFERENCES garagemotor.expenses (expense_id, spent_on, garage_id)
        ON UPDATE CASCADE ON DELETE NO ACTION
        DEFERRABLE INITIALLY IMMEDIATE
) PARTITION BY RANGE (occurred_on);

CREATE TABLE IF NOT EXISTS garagemotor.electric_charges_default
    PARTITION OF garagemotor.electric_charges DEFAULT;

CREATE INDEX IF NOT EXISTS electric_charges_garage_id_idx
    ON garagemotor.electric_charges (garage_id, charge_id);
CREATE INDEX IF NOT EXISTS electric_charges_garage_occurred_idx
    ON garagemotor.electric_charges (garage_id, occurred_on DESC, charge_id DESC);
CREATE INDEX IF NOT EXISTS electric_charges_vehicle_sequence_idx
    ON garagemotor.electric_charges (garage_id, vehicle_id, occurred_on, odometer_km)
    WHERE state = 'active';
-- Marcos de bateria cheia por veículo e data, base dos intervalos de eficiência.
CREATE INDEX IF NOT EXISTS electric_charges_full_marks_idx
    ON garagemotor.electric_charges (garage_id, vehicle_id, occurred_on)
    WHERE full_at_end AND state = 'active';
CREATE INDEX IF NOT EXISTS electric_charges_expense_idx
    ON garagemotor.electric_charges (garage_id, expense_id, expense_date);

ALTER TABLE garagemotor.electric_charges ENABLE ROW LEVEL SECURITY;
ALTER TABLE garagemotor.electric_charges FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS electric_charges_context ON garagemotor.electric_charges;
CREATE POLICY electric_charges_context ON garagemotor.electric_charges
    TO garagemotor_runtime
    USING (garage_id = NULLIF(current_setting('app.garage_id', true), '')::uuid)
    WITH CHECK (garage_id = NULLIF(current_setting('app.garage_id', true), '')::uuid);
DROP POLICY IF EXISTS electric_charges_migrations ON garagemotor.electric_charges;
CREATE POLICY electric_charges_migrations ON garagemotor.electric_charges
    TO garagemotor_migrations USING (true) WITH CHECK (true);

GRANT SELECT, INSERT, UPDATE ON garagemotor.electric_charges TO garagemotor_runtime;
REVOKE DELETE ON garagemotor.electric_charges FROM garagemotor_runtime;

-- Partições não herdam a RLS da tabela pai: retirar o acesso direto do runtime, como na 003 e na 004.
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
