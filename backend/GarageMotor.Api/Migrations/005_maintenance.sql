-- US4 (FR-014–FR-017): manutenção realizada, planos e compromissos por data e/ou quilometragem.
-- Expand-only e idempotente: pode ser reaplicada sem remover dados. Lembretes são projeções calculadas pela API, não
-- tabela. Custo de manutenção é uma única despesa (US2) com origem maintenance; o valor vive só na despesa.
BEGIN;

SET ROLE garagemotor_migrations;

CREATE TABLE IF NOT EXISTS garagemotor.maintenance_plans (
    plan_id uuid PRIMARY KEY,
    garage_id uuid NOT NULL REFERENCES garagemotor.garages (garage_id) ON DELETE CASCADE,
    vehicle_id uuid NOT NULL,
    title varchar(200) NOT NULL CHECK (char_length(btrim(title)) BETWEEN 1 AND 200),
    due_on date,
    due_km integer CHECK (due_km BETWEEN 0 AND 9999999),
    interval_months integer CHECK (interval_months BETWEEN 1 AND 120),
    interval_km integer CHECK (interval_km BETWEEN 1 AND 1000000),
    state text NOT NULL DEFAULT 'active' CHECK (state IN ('active', 'paused', 'completed')),
    version bigint NOT NULL DEFAULT 1 CHECK (version > 0),
    created_by_user_id uuid REFERENCES garagemotor.users (user_id) ON DELETE SET NULL,
    changed_by_user_id uuid REFERENCES garagemotor.users (user_id) ON DELETE SET NULL,
    created_utc timestamptz NOT NULL DEFAULT clock_timestamp(),
    changed_utc timestamptz NOT NULL DEFAULT clock_timestamp(),
    -- Pelo menos um limite; recorrência só com o limite correspondente.
    CONSTRAINT maintenance_plans_has_limit CHECK (due_on IS NOT NULL OR due_km IS NOT NULL),
    CONSTRAINT maintenance_plans_months_need_date CHECK (interval_months IS NULL OR due_on IS NOT NULL),
    CONSTRAINT maintenance_plans_km_need_km CHECK (interval_km IS NULL OR due_km IS NOT NULL),
    CONSTRAINT maintenance_plans_garage_key UNIQUE (garage_id, plan_id),
    CONSTRAINT maintenance_plans_vehicle_same_garage FOREIGN KEY (garage_id, vehicle_id)
        REFERENCES garagemotor.vehicles (garage_id, vehicle_id)
);

CREATE INDEX IF NOT EXISTS maintenance_plans_garage_vehicle_idx
    ON garagemotor.maintenance_plans (garage_id, vehicle_id, state);

CREATE TABLE IF NOT EXISTS garagemotor.maintenance (
    maintenance_id uuid PRIMARY KEY,
    garage_id uuid NOT NULL REFERENCES garagemotor.garages (garage_id) ON DELETE CASCADE,
    vehicle_id uuid NOT NULL,
    kind text NOT NULL CHECK (kind IN ('preventive', 'corrective')),
    description varchar(500) NOT NULL CHECK (char_length(btrim(description)) BETWEEN 1 AND 500),
    completed_on date NOT NULL,
    odometer_km integer NOT NULL CHECK (odometer_km BETWEEN 0 AND 9999999),
    plan_id uuid,
    -- Despesa ativa do custo, quando houver; anulada a despesa, o vínculo é retirado.
    expense_id uuid,
    expense_date date,
    version bigint NOT NULL DEFAULT 1 CHECK (version > 0),
    created_by_user_id uuid REFERENCES garagemotor.users (user_id) ON DELETE SET NULL,
    changed_by_user_id uuid REFERENCES garagemotor.users (user_id) ON DELETE SET NULL,
    created_utc timestamptz NOT NULL DEFAULT clock_timestamp(),
    changed_utc timestamptz NOT NULL DEFAULT clock_timestamp(),
    CONSTRAINT maintenance_expense_pair CHECK ((expense_id IS NULL) = (expense_date IS NULL)),
    CONSTRAINT maintenance_expense_date_matches CHECK (expense_date IS NULL OR expense_date = completed_on),
    CONSTRAINT maintenance_vehicle_same_garage FOREIGN KEY (garage_id, vehicle_id)
        REFERENCES garagemotor.vehicles (garage_id, vehicle_id),
    CONSTRAINT maintenance_plan_same_garage FOREIGN KEY (garage_id, plan_id)
        REFERENCES garagemotor.maintenance_plans (garage_id, plan_id),
    -- Mesmo desenho de abastecimento e recarga: chave da despesa com data e garagem, adiável na transação de correção;
    -- o PartitionManager retira e recria esta FK quando move despesas da default.
    CONSTRAINT maintenance_expense FOREIGN KEY (expense_id, expense_date, garage_id)
        REFERENCES garagemotor.expenses (expense_id, spent_on, garage_id)
        ON UPDATE CASCADE ON DELETE NO ACTION
        DEFERRABLE INITIALLY IMMEDIATE
);

CREATE INDEX IF NOT EXISTS maintenance_garage_completed_idx
    ON garagemotor.maintenance (garage_id, completed_on DESC, maintenance_id DESC);
CREATE INDEX IF NOT EXISTS maintenance_vehicle_reading_idx
    ON garagemotor.maintenance (garage_id, vehicle_id, completed_on DESC, odometer_km DESC);
CREATE INDEX IF NOT EXISTS maintenance_plan_idx
    ON garagemotor.maintenance (garage_id, plan_id, completed_on DESC)
    WHERE plan_id IS NOT NULL;

CREATE TABLE IF NOT EXISTS garagemotor.commitments (
    commitment_id uuid PRIMARY KEY,
    garage_id uuid NOT NULL REFERENCES garagemotor.garages (garage_id) ON DELETE CASCADE,
    vehicle_id uuid NOT NULL,
    kind text NOT NULL CHECK (kind IN ('insurance', 'licensing', 'inspection', 'other')),
    title varchar(200) NOT NULL CHECK (char_length(btrim(title)) BETWEEN 1 AND 200),
    due_on date,
    due_km integer CHECK (due_km BETWEEN 0 AND 9999999),
    interval_months integer CHECK (interval_months BETWEEN 1 AND 120),
    interval_km integer CHECK (interval_km BETWEEN 1 AND 1000000),
    completed_on date,
    completed_km integer CHECK (completed_km BETWEEN 0 AND 9999999),
    state text NOT NULL DEFAULT 'active' CHECK (state IN ('active', 'completed', 'cancelled')),
    -- Ciclo anterior que gerou este: um único próximo ciclo por conclusão, mesmo sob repetição.
    previous_commitment_id uuid,
    version bigint NOT NULL DEFAULT 1 CHECK (version > 0),
    created_by_user_id uuid REFERENCES garagemotor.users (user_id) ON DELETE SET NULL,
    changed_by_user_id uuid REFERENCES garagemotor.users (user_id) ON DELETE SET NULL,
    created_utc timestamptz NOT NULL DEFAULT clock_timestamp(),
    changed_utc timestamptz NOT NULL DEFAULT clock_timestamp(),
    CONSTRAINT commitments_has_limit CHECK (due_on IS NOT NULL OR due_km IS NOT NULL),
    CONSTRAINT commitments_months_need_date CHECK (interval_months IS NULL OR due_on IS NOT NULL),
    CONSTRAINT commitments_km_need_km CHECK (interval_km IS NULL OR due_km IS NOT NULL),
    CONSTRAINT commitments_completion CHECK ((state = 'completed') = (completed_on IS NOT NULL AND completed_km IS NOT NULL)),
    CONSTRAINT commitments_garage_key UNIQUE (garage_id, commitment_id),
    CONSTRAINT commitments_one_next_cycle UNIQUE (garage_id, previous_commitment_id),
    CONSTRAINT commitments_vehicle_same_garage FOREIGN KEY (garage_id, vehicle_id)
        REFERENCES garagemotor.vehicles (garage_id, vehicle_id),
    CONSTRAINT commitments_previous_same_garage FOREIGN KEY (garage_id, previous_commitment_id)
        REFERENCES garagemotor.commitments (garage_id, commitment_id)
);

CREATE INDEX IF NOT EXISTS commitments_garage_vehicle_idx
    ON garagemotor.commitments (garage_id, vehicle_id, state);

DO $$
DECLARE
    target text;
BEGIN
    FOREACH target IN ARRAY ARRAY['maintenance_plans', 'maintenance', 'commitments']
    LOOP
        EXECUTE format('ALTER TABLE garagemotor.%I ENABLE ROW LEVEL SECURITY', target);
        EXECUTE format('ALTER TABLE garagemotor.%I FORCE ROW LEVEL SECURITY', target);
        EXECUTE format('DROP POLICY IF EXISTS %I ON garagemotor.%I', target || '_context', target);
        EXECUTE format(
            'CREATE POLICY %I ON garagemotor.%I TO garagemotor_runtime ' ||
            'USING (garage_id = NULLIF(current_setting(''app.garage_id'', true), '''')::uuid) ' ||
            'WITH CHECK (garage_id = NULLIF(current_setting(''app.garage_id'', true), '''')::uuid)',
            target || '_context', target);
        EXECUTE format('DROP POLICY IF EXISTS %I ON garagemotor.%I', target || '_migrations', target);
        EXECUTE format('CREATE POLICY %I ON garagemotor.%I TO garagemotor_migrations USING (true) WITH CHECK (true)',
            target || '_migrations', target);
        -- Sem exclusão física pelo runtime: manutenção é histórico, plano pausa ou conclui e compromisso cancela.
        EXECUTE format('GRANT SELECT, INSERT, UPDATE ON garagemotor.%I TO garagemotor_runtime', target);
        EXECUTE format('REVOKE DELETE ON garagemotor.%I FROM garagemotor_runtime', target);
    END LOOP;
END
$$;

RESET ROLE;
COMMIT;
