-- US7 (FR-031): busca textual nativa do PostgreSQL, sem CREATE EXTENSION. Expand-only e idempotente.
-- Somente campos descritivos entram nos documentos de busca: nome da garagem; label, marca e modelo do veículo;
-- descrição de despesa e de manutenção; posto do abastecimento; título de plano e de compromisso. Auditoria: ação, ator
-- pseudonimizado, alvo e nomes dos campos alterados. Placa, Renavam, chassi, valores, comprovantes, trace e credenciais
-- ficam fora. Índices em tabelas particionadas são criados no pai e valem para as partições mensais, a default e as
-- futuras.
BEGIN;

SET ROLE garagemotor_migrations;

-- Caixa e acentos sem extensão: maiúsculas acentuadas viram ASCII antes de lower(), que então só trata ASCII e não
-- depende do locale do banco.
CREATE OR REPLACE FUNCTION garagemotor.search_normalize(value text)
RETURNS text
LANGUAGE sql
IMMUTABLE STRICT PARALLEL SAFE
RETURN lower(translate(
    value,
    'ÁÀÂÃÄÅÉÈÊËÍÌÎÏÓÒÔÕÖÚÙÛÜÇÑÝáàâãäåéèêëíìîïóòôõöúùûüçñýÿ',
    'AAAAAAEEEEIIIIOOOOOUUUUCNYaaaaaaeeeeiiiiooooouuuucnyy'));

CREATE OR REPLACE FUNCTION garagemotor.search_document(value text)
RETURNS tsvector
LANGUAGE sql
IMMUTABLE PARALLEL SAFE
RETURN to_tsvector('pg_catalog.portuguese'::regconfig, garagemotor.search_normalize(coalesce(value, '')));

CREATE OR REPLACE FUNCTION garagemotor.search_query(config regconfig, value text)
RETURNS tsquery
LANGUAGE sql
IMMUTABLE STRICT PARALLEL SAFE
RETURN websearch_to_tsquery(config, garagemotor.search_normalize(value));

-- Auditoria com a configuração simple: identificadores e nomes de campos não passam por radical nem stopwords.
CREATE OR REPLACE FUNCTION garagemotor.audit_search_document(action text, actor text, target text, fields varchar[])
RETURNS tsvector
LANGUAGE sql
IMMUTABLE PARALLEL SAFE
RETURN to_tsvector('pg_catalog.simple'::regconfig, garagemotor.search_normalize(
    coalesce(action, '') || ' ' || coalesce(actor, '') || ' ' || coalesce(target, '') || ' ' ||
    coalesce(array_to_string(fields, ' '), '')));

CREATE INDEX IF NOT EXISTS garages_search_idx
    ON garagemotor.garages USING gin (garagemotor.search_document(name));
CREATE INDEX IF NOT EXISTS vehicles_search_idx
    ON garagemotor.vehicles USING gin (garagemotor.search_document(label || ' ' || brand || ' ' || model));
CREATE INDEX IF NOT EXISTS expenses_search_idx
    ON garagemotor.expenses USING gin (garagemotor.search_document(description));
CREATE INDEX IF NOT EXISTS fuel_records_search_idx
    ON garagemotor.fuel_records USING gin (garagemotor.search_document(station));
CREATE INDEX IF NOT EXISTS maintenance_search_idx
    ON garagemotor.maintenance USING gin (garagemotor.search_document(description));
CREATE INDEX IF NOT EXISTS maintenance_plans_search_idx
    ON garagemotor.maintenance_plans USING gin (garagemotor.search_document(title));
CREATE INDEX IF NOT EXISTS commitments_search_idx
    ON garagemotor.commitments USING gin (garagemotor.search_document(title));
CREATE INDEX IF NOT EXISTS audit_events_search_idx
    ON garagemotor.audit_events USING gin (garagemotor.audit_search_document(action, actor_id, target_id, changed_fields));

RESET ROLE;
COMMIT;
