# Verificação da US7 — Pesquisa de registros e atividade

**Tarefa**: T074 ([tasks](../../specs/001-garagem-pessoal/tasks.md)) — parcial: web e PostgreSQL; Android pendente da US6.
**Data**: 2026-12-09
**Origem**: IA assistida; revisão humana pendente.
**Base**: T069 (`4a579a9`), parte web da T070 (`8c8166f`), T071 (`dad8f11`), T072 (`43387b0`) e T073 (`b57c5d3`) mais esta verificação.

Este registro está sanitizado. Ele não contém e-mails, nomes de contas reais, senhas, tokens de sessão, endereços de rede nem o conteúdo do arquivo de ambiente. As contas foram criadas pelos próprios testes com domínios `example.test` e `example.invalid`, com dados fictícios (inclusive placa, Renavam e chassi de teste). Os screenshots não foram versionados.

## Ambiente

- Podman rootless, imagens fixadas por digest em `deploy/images.lock.json`.
- PostgreSQL 18 e gateway nginx HTTPS da plataforma compartilhada, localizados por labels; nenhuma outra aplicação foi alterada e o gateway não mudou nesta história.
- Migrations aplicadas com `tools/scripts/initialize-local-garagemotor.ps1 -ApplyMigrations` (8 migrations, incluindo `009_search_indexes.sql`); nenhuma extensão foi criada (`pg_extension` contém só `plpgsql`).
- API e web pelo gateway em `https://localhost:7443/garagemotor/`, com TLS validado contra a CA local, sem bypass; a API usa a role runtime.

## Perfis de `tools/scripts/validate-feature.ps1`

| Perfil | Resultado |
|---|---|
| `quality` | passed |
| `unit` | passed |
| `integration` | passed (stack iniciada e parada pelo próprio perfil) |
| `web-e2e` | passed na segunda execução (stack iniciada e parada pelo próprio perfil) |

A primeira execução de `web-e2e` e a suíte isolada falharam nos 3 testes de contrato de `contracts/openapi.spec.ts` que fixavam a decisão anterior (busca devolvendo a união de todos os recursos e 14 recursos públicos). A mudança para o resultado fechado `searchResult` foi intencional; os testes passaram a exigir só `searchResult`, a rejeitar recursos completos e atributos extras (como `plate`) na busca e a contar 15 recursos, mantendo as demais verificações. Depois disso `quality`, `web-e2e` e a suíte isolada passaram.

Com saída detalhada, contra o código final:

| Suíte | Resultado |
|---|---|
| Unitários .NET | 142/142 (sem testes unitários novos nesta história) |
| Integração .NET (PostgreSQL real e HTTP pelo gateway) | 116/116 (6 de busca) |
| E2E web compartilhado (Playwright/Firefox pelo gateway, contas reais) | 62/62 (3 de busca, desktop e mobile) |
| Suíte isolada (design system e contrato) | 60 passaram e 32 foram pulados (exigem a stack compartilhada) |

## Critérios

| Critério | Evidência executada |
|---|---|
| Campos permitidos de FR-031 | Cada campo localiza o seu registro com tipo, texto, data e veículo: nome da garagem, label, marca e modelo do veículo, descrição da despesa e da manutenção, posto do abastecimento, título de plano e de compromisso. Despesa derivada de abastecimento aparece pela própria descrição ("Abastecimento em {posto}"). |
| Campos excluídos (SC-009) | Placa, Renavam, chassi, valores (inteiro e com vírgula), nome de comprovante, categoria e tipos internos não localizam nada; uma busca que devolve os 8 registros não contém placa, Renavam, chassi, valor, nome de comprovante nem chave de armazenamento. Resultados são `searchResult` fechados, sem o recurso completo. Na web, buscar a placa não mostra resultado nem a placa. |
| Português, caixa e acentos | `ÓLEO` e `oleo` encontram "óleo", `revisao` encontra "Revisão", `estacionamentos` encontra "Estacionamento" (radical), sem extensão. |
| Sintaxe web | Frase entre aspas respeita a ordem; `OR` une; `-` exclui. |
| Entrada e segurança da consulta | `q` ausente, vazio, só espaços, com 201 caracteres, repetido, só stopword ou só sinais é 400; `limit` 0, 101 ou não numérico, cursor inválido e parâmetro desconhecido são 400. Consultas hostis (SQL, operadores de `tsquery`, HTML, barra invertida) são só texto: 200 ou 400, sem erro interno e sem alterar dados. |
| Paginação e ordem | 7 registros em páginas de 3: 3 páginas, sem repetição nem falta; os mais relevantes (termo repetido) primeiro; a mesma consulta devolve sempre a mesma ordem. Cursor em outra consulta ou outra garagem é 400. Na web, 20 por página e "Carregar mais resultados" até 22. |
| Isolamento e membership | Os mesmos termos de outra garagem não aparecem; consulta de garagem alheia é 404; membro revogado recebe 404 na consulta seguinte; reader e editor pesquisam registros. |
| Auditoria só do owner | Owner encontra eventos por ação, nomes de campos, alvo e ator pseudonimizado (64 hexadecimais), do mais recente para o mais antigo, com paginação; os valores (descrição, valor, placa, e-mail) não localizam nem aparecem; evento com mais de 90 dias não aparece. Editor e reader 403; não membro 404. Na web, a região "Auditoria" só existe para o owner. |
| Índices GIN nas partições | Cada relação pesquisável e cada partição filha de `expenses`, `fuel_records` e `audit_events` (mensais e default) tem um GIN sobre o documento de busca; índice criado no pai vale para partições futuras. Nenhuma definição referencia placa, Renavam, chassi, valores, comprovantes, trace, volume ou odômetro. Com `enable_seqscan` desligado, o planner usa `Bitmap Index Scan` nas consultas de despesas e auditoria (a expressão consultada é a indexada). |
| Privacidade na web | A consulta não entra na URL nem em `localStorage`/`sessionStorage`; falha de rede vira alerta e a nova tentativa funciona. |
| Sem regressão | Suítes completas verdes, incluindo virada de partição e comprovantes. |

## Verificação por mutação

Detectadas e revertidas: placa no documento do veículo, auditoria sem exigir owner, auditoria sem a retenção de 90 dias e cursor aceito para outra consulta.

## Limites

- A parte Android da T070 e a matriz API 35/36 da T074 dependem do app nativo da US6 (T061/T068); por isso T070 e T074 ficam parciais.
- O resultado fechado `searchResult`, a configuração `simple` na auditoria e as demais regras de busca em `api.md` são propostas desta história e dependem de revisão do owner.
- A normalização de acentos cobre as letras latinas usuais do português e espanhol, por tabela própria, sem `unaccent`.
- Esta verificação não constitui revisão humana de segurança nem aprovação para produção.
