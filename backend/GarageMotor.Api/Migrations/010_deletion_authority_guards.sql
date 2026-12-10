-- T076 (FR-024): o pedido de exclusão é imutável. A única transição permitida é requested -> completed; garagem,
-- sequência, data do pedido e prazo nunca mudam, a conclusão não é desfeita e o registro não é apagado (nem pela role
-- de migrations, dona do schema). Assim o prazo de 30 dias não é estendido nem reiniciado, inclusive por quem opera o
-- banco. Expand-only e idempotente. A carga da restauração usa INSERT num destino vazio e não é afetada.
BEGIN;

SET ROLE garagemotor_migrations;

CREATE OR REPLACE FUNCTION garagemotor_ops.guard_deletion_authority()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN
        RAISE EXCEPTION 'deletion authority entries are permanent' USING ERRCODE = 'integrity_constraint_violation';
    END IF;

    IF NEW.sequence IS DISTINCT FROM OLD.sequence OR NEW.garage_id IS DISTINCT FROM OLD.garage_id OR
       NEW.requested_utc IS DISTINCT FROM OLD.requested_utc OR NEW.deadline_utc IS DISTINCT FROM OLD.deadline_utc THEN
        RAISE EXCEPTION 'deletion request and deadline are immutable' USING ERRCODE = 'integrity_constraint_violation';
    END IF;

    IF OLD.state = 'completed' AND (NEW.state IS DISTINCT FROM OLD.state OR NEW.completed_utc IS DISTINCT FROM OLD.completed_utc) THEN
        RAISE EXCEPTION 'completed deletion cannot be reopened' USING ERRCODE = 'integrity_constraint_violation';
    END IF;

    RETURN NEW;
END
$$;

DROP TRIGGER IF EXISTS deletion_authority_guard ON garagemotor_ops.deletion_authority;
CREATE TRIGGER deletion_authority_guard
    BEFORE UPDATE OR DELETE ON garagemotor_ops.deletion_authority
    FOR EACH ROW EXECUTE FUNCTION garagemotor_ops.guard_deletion_authority();

RESET ROLE;
COMMIT;
