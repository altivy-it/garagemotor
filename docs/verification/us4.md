# Verificação da US4 — Manutenção e compromissos

**Tarefa**: T051 ([tasks](../../specs/001-garagem-pessoal/tasks.md))
**Data**: 2026-12-09
**Origem**: IA assistida; revisão humana pendente.
**Base**: T046–T050 (commits `24beb70`, `d61c780`, `d091aed`, `77ebcee` e `0b651f6`) mais os testes desta tarefa.

Este registro está sanitizado. Ele não contém e-mails, nomes de contas reais, senhas, tokens de sessão, endereços de rede nem o conteúdo do arquivo de ambiente. As contas foram criadas pelos próprios testes com domínios `example.test` e `example.invalid`. Os screenshots não foram versionados.

## Ambiente

- Podman rootless, imagens fixadas por digest em `deploy/images.lock.json`.
- PostgreSQL 18 e gateway nginx HTTPS da plataforma compartilhada, localizados por labels; nenhuma outra aplicação foi alterada.
- Migrations aplicadas com `tools/scripts/initialize-local-garagemotor.ps1 -ApplyMigrations` (6 migrations) antes de reiniciar a stack.
- API e web pelo gateway em `https://localhost:7443/garagemotor/`, com TLS validado contra a CA local, sem bypass; a API usa a role runtime.

## Perfis de `tools/scripts/validate-feature.ps1`

| Perfil | Resultado |
|---|---|
| `quality` | passed |
| `unit` | passed |
| `integration` | passed (stack iniciada e parada pelo próprio perfil) |
| `web-e2e` | passed (stack iniciada e parada pelo próprio perfil) |

Com saída detalhada, contra o código final:

| Suíte | Resultado |
|---|---|
| Unitários .NET | 121/121 (próximo ciclo e fim de mês, limites e recorrência, classificação dos lembretes) |
| Integração .NET (PostgreSQL real e HTTP pelo gateway) | 96/96 (5 HTTP da T046, 3 da store da T048 e 2 desta tarefa) |
| E2E web compartilhado (Playwright/Firefox pelo gateway, contas reais) | 55/55 (4 de manutenção) |
| Suíte isolada (design system e contrato) | 60 passaram e 25 foram pulados (exigem a stack compartilhada) |

O E2E e a suíte isolada rodaram na T050 sobre o mesmo código de produto; a T051 só acrescentou testes de integração.

## Critérios

| Critério | Evidência executada |
|---|---|
| Manutenção com custo único (FR-014, SC-002) | Despesa `maintenance`/`origin=maintenance` única, corrigida, anulada ou criada conforme o valor na correção; não editável por despesas (422); 5 criações concorrentes e 3 repetições com a mesma chave geram uma manutenção e uma despesa; o total por categoria soma a despesa derivada e uma manual uma vez cada. Na web, uma linha em Despesas, sem ações. |
| Vencimento pelo primeiro limite (FR-015) | Plano com data em 90 dias e km já atingido é `due`; data ≤ hoje é `due`; leitura ≥ km é `due`. |
| Recorrência a partir da conclusão, mês limite | 31/01 + 1 mês → 28/02; 31/08 + 6 meses → 28/02; 31/01/2028 + 1 → 29/02 (bissexto); conclusão atrasada em 25/03 → próximo 25/03 do ano seguinte e odômetro + intervalo; manutenção contra plano avança o ciclo a partir da conclusão e a correção da mais recente recalcula. |
| Proximidade 30 dias ou 500 km e leitura defasada (FR-016) | Fronteiras exatas: 30 dias e 500 km aparecem como `upcoming`, 31 dias e 501 km não aparecem; limite só por km sem leitura é `unknown`; leitura de 200 dias atrás é mostrada com a data (API e web), sem estimar a quilometragem de hoje; leitura vinda de manutenção. |
| Mudança de fuso | `MaintenanceVerificationTests.TodayIsTheDateInTheGarageTimeZone`: o mesmo vencimento é `due` numa garagem em UTC+14 e `upcoming` numa em UTC−11. Na web, datas iguais em navegadores com fuso +14 e −11, inclusive o fim de mês da recorrência. |
| Cancelamento e pausa | Compromisso cancelado não aparece nos lembretes e não pode ser concluído (409); plano pausado não aparece. |
| Replay e concorrência | Conclusão repetida com a mesma chave devolve o mesmo resultado sem novo ciclo; conteúdo diferente dá 409; 6 conclusões concorrentes com chaves diferentes geram exatamente um próximo ciclo (garantido também por `UNIQUE (garage_id, previous_commitment_id)`); 404 ao repetir depois da revogação. |
| Sem push (FR-017) | Na web, nenhum pedido de permissão de notificação nem registro de service worker durante as jornadas; lembretes são projeções in-app, sem tabela de previsão. |
| Isolamento e papéis | 8 sondagens cruzadas com 404; leitor consulta e recebe 403 em toda escrita; runtime sem DELETE nas três tabelas. |
| Sem regressão de US1–US3 | Suítes completas verdes, incluindo despesas, abastecimentos, recargas e a virada de partição com as três FKs que referenciam despesas. |

## Verificação por mutação

Detectadas e revertidas: janela de 31 dias, km atingido exigindo ultrapassar e última leitura pela mais antiga.

## Limites

- As regras de manutenção, planos, compromissos e lembretes registradas em `api.md` são propostas desta história e dependem de revisão do owner.
- A parte Android é qualificada na US6.
- Esta verificação não constitui revisão humana de segurança nem aprovação para produção.
