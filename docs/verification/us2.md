# Verificação da US2 — Despesas e totais

**Tarefa**: T033 ([tasks](../../specs/001-garagem-pessoal/tasks.md))
**Data**: 2026-12-08
**Origem**: IA assistida; revisão humana pendente.
**Base**: T028–T032 (commits `27605f5`, `b979b19`, `ec52921`, `fbf61e9` e `79d7246`) mais os testes desta tarefa.

Este registro está sanitizado. Ele não contém e-mails, nomes de contas reais, senhas, tokens de sessão, endereços de rede nem o conteúdo do arquivo de ambiente. As contas foram criadas pelos próprios testes com domínios `example.test` e `example.invalid`. Os screenshots não foram versionados.

## Ambiente

- Podman rootless, imagens fixadas por digest em `deploy/images.lock.json`.
- PostgreSQL 18 e gateway nginx HTTPS da plataforma compartilhada, localizados por labels; nenhuma outra aplicação foi alterada.
- Migrations aplicadas com `tools/scripts/initialize-local-garagemotor.ps1 -ApplyMigrations` (3 migrations) antes de iniciar a stack, para que o `PartitionManager` encontre `expenses` e crie as partições mensais na partida.
- API e web pelo gateway em `https://localhost:7443/garagemotor/`, com TLS validado contra a CA local, sem bypass.
- A API usa a role runtime, sem superuser nem BYPASSRLS. A role de migrations foi usada só nas leituras de verificação e no teste de rollback.

## Perfis de `tools/scripts/validate-feature.ps1`

| Perfil | Resultado |
|---|---|
| `quality` | passed |
| `unit` | passed |
| `integration` | passed (stack iniciada e parada pelo próprio perfil) |
| `web-e2e` | passed (stack iniciada e parada pelo próprio perfil) |

Os perfis suprimem as contagens. As mesmas suítes foram repetidas com saída detalhada contra o código final:

| Suíte | Resultado |
|---|---|
| Unitários .NET | 68/68 (16 de validação, serialização e campos alterados de despesas) |
| Integração .NET (PostgreSQL real e HTTP pelo gateway) | 58/58 (8 HTTP da T028 e 6 da store de despesas) |
| E2E web compartilhado (Playwright/Firefox pelo gateway, contas reais) | 43/43 (4 de despesas e 1 da jornada SC-001) |
| Suíte isolada (design system e contrato, nginx em rede interna) | 60 passaram e 12 foram pulados (exigem a stack compartilhada e rodam no E2E acima) |

## Critérios

| Critério | Evidência executada |
|---|---|
| Valor inteiro em centavos BRL, limites e entrada inválida (FR-006/FR-007) | `ExpenseTests.CreateExpenseStoresIntegerCentsAsAClosedManualResourceAndRejectsInvalidInput`: aceita 1 e 999.999.999.999; 0, negativo, acima do teto, fração, número em texto, nulo, descrição vazia, só espaços ou com 501 caracteres, categoria inexistente, data inexistente ou local e veículo ausente ou malformado dão 400, sem criar linhas. O banco repete os limites (`ExpenseStoreTests.RuntimeRoleIsConfinedToTheContextGarageAndTheDatabaseEnforcesTheModel`). |
| Veículo ativo da mesma garagem | Veículo arquivado, de outra garagem ou inexistente dá 422, sem recibo: a mesma chave cria a despesa depois. A FK composta `(garage_id, vehicle_id)` recusa o vínculo cruzado também no banco. |
| Correção e anulação com versão; auditoria só com nomes de campos (FR-008) | `CorrectionAndVoidUseVersionsKeepTheEvidenceAndAuditOnlyFieldNames` e `SpentOnPicksThePartitionAndCorrectionMovesTheRowWithAuditOfFieldNames`: sem If-Match dá 400, leitor 403, versão divergente 409; a anulação preserva valor e dados; corrigir ou anular despesa anulada dá 409. A trilha exata é `createExpense`, `updateExpense` (somente os campos que mudaram) e `voidExpense:state`, com ator pseudonimizado; tentativas recusadas não geram evento. |
| Partição mensal por `spent_on` | A despesa fica em `expenses_AAAAMM` do mês; corrigir a data a move para o mês anterior e, fora da janela, para `expenses_default`, mantendo id e contagem. |
| Rollback de data financeira com referências | `MovingTheFinancialDateCascadesToReferencesAndRollsBackCompletely`: numa transação, uma tabela que referencia `(expense_id, spent_on, garage_id)` com `ON UPDATE CASCADE` acompanha a troca de partição; um vínculo com a data antiga é recusado pela FK; após o rollback, partição, data, versão, valor e trilha de auditoria voltam exatamente ao estado anterior, e o schema descartável não persiste. |
| Totais (SC-002) | `SummaryTotalsExcludeVoidedExpensesFollowFiltersAndCostPerKmIsUnavailableWithoutDistance`: totais geral, por período inclusivo, por veículo e combinados, e período vazio igual a zero; anuladas fora; correção sem duplicar; sem distância, `coverage` é `unavailable` e os indicadores são null. Mutação incluindo anuladas no resumo foi detectada (156.549 em vez de 156.049) e revertida. |
| Isolamento (SC-003) | `ExpensesOfAnotherGarageAreNotFoundAndReadersCannotWrite`: 9 sondagens cruzadas dão 404 sem vazar nome, valor ou id; o leitor da garagem compartilhada lê e recebe 403 em toda escrita. Na role runtime, a RLS esconde e recusa linhas de outra garagem, não há DELETE e a leitura direta de partições (despesas, auditoria e recibos) é negada. |
| Repetição e acesso revogado (SC-004, FR-013) | `RepeatedCreateExpenseReturnsTheOriginalAndARevokedMemberCannotRecoverIt`: 5 repetições concorrentes geram uma despesa e respostas idênticas; conteúdo diferente ou reuso em outra operação dá 409; a mesma chave em outra garagem é outra operação; o replay após correção devolve a versão original; depois da revogação, o replay dá 404 sem id, descrição ou valor. |
| Web: tabela, filtros, registro, correção, anulação, totais, papéis e teclado | `frontend/tests/expenses.spec.ts` (4/4) em desktop 1280 e mobile 390, com valores pt-BR, filtros inclusivos, estados vazios, leitor sem ações, conflito recuperável sem sobrescrever e fluxo somente por teclado. |

## SC-001 — jornada inicial

`frontend/tests/first-journey.spec.ts` cronometra, pela interface real e a partir da tela "Suas garagens" de uma conta recém-aberta (mobile 390), a criação da garagem, o primeiro veículo e a primeira despesa, até o total aparecer.

| Execução | Garagem | Veículo | Despesa (total da jornada) |
|---|---|---|---|
| Automatizada, código final | 0,4 s | 0,7 s | 1,1 s |

O limite de cinco minutos é verificado no teste. Esse tempo é o do sistema (limite inferior), com um robô digitando: **a medição com um usuário preparado no roteiro de aceite continua pendente** e não é substituída por esta execução, conforme o quickstart.

## Verificação por mutação

Durante T030–T031, três mutações foram detectadas e revertidas: filtro `to` exclusivo (falha na listagem), correção de despesa anulada liberada (falha na trilha) e resumo contando anuladas (falha nos totais).

## Screenshots revisados (não versionados)

`despesas-desktop`, `despesas-mobile`, `despesas-conflito-desktop`, `despesas-teclado-desktop` e `sc-001-mobile`. Na revisão: sem rolagem horizontal da página no mobile (a tabela rola no próprio contêiner), situação com texto e ícone, indicadores como "Indisponível" com o motivo e alerta de conflito visível.

## Limites

- Cobertura parcial e indicadores com distância dependem de abastecimentos (US3) e serão exercitados na T034/T035.
- Ao criar a partição de um mês novo, o `PartitionManager` move linhas da partição default com DELETE/INSERT. Isso conflitará com FKs de registros de origem apontando para despesas com data futura; tratar ao criar essas FKs na T036.
- Os campos de data da web são texto (dd/mm/aaaa ou aaaa-mm-dd), não seletores nativos de data.
- Esta verificação não constitui revisão humana de segurança nem aprovação para produção.
