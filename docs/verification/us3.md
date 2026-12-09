# Verificação da US3 — Abastecimento e consumo

**Tarefa**: T039 ([tasks](../../specs/001-garagem-pessoal/tasks.md))
**Data**: 2026-12-09
**Origem**: IA assistida; revisão humana pendente.
**Base**: T034–T038 (commits `2e4a2f7`, `81e2ac2`, `dab5e50`, `72417fe` e `716c8c0`) mais os testes desta tarefa.

Este registro está sanitizado. Ele não contém e-mails, nomes de contas reais, senhas, tokens de sessão, endereços de rede nem o conteúdo do arquivo de ambiente. As contas foram criadas pelos próprios testes com domínios `example.test` e `example.invalid`. Os screenshots não foram versionados.

## Ambiente

- Podman rootless, imagens fixadas por digest em `deploy/images.lock.json`.
- PostgreSQL 18 e gateway nginx HTTPS da plataforma compartilhada, localizados por labels; nenhuma outra aplicação foi alterada.
- Migrations aplicadas com `tools/scripts/initialize-local-garagemotor.ps1 -ApplyMigrations` (4 migrations) antes de iniciar a stack.
- API e web pelo gateway em `https://localhost:7443/garagemotor/`, com TLS validado contra a CA local, sem bypass.
- A API usa a role runtime, sem superuser nem BYPASSRLS. A role de migrations foi usada só em leituras de verificação, na virada de partição e na limpeza dos dados dos próprios testes.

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
| Unitários .NET | 95/95 (validação e serialização de abastecimentos, cálculo de consumo e leitura estrita do corpo) |
| Integração .NET (PostgreSQL real e HTTP pelo gateway) | 74/74 (7 HTTP da T034, 7 da store da T036 e 2 desta tarefa) |
| E2E web compartilhado (Playwright/Firefox pelo gateway, contas reais) | 47/47 (4 de abastecimentos) |
| Suíte isolada (design system e contrato, nginx em rede interna) | 60 passaram e 17 foram pulados (exigem a stack compartilhada e rodam no E2E acima) |

## Critérios

| Critério | Evidência executada |
|---|---|
| Registro com data, litros, valor, odômetro, combustível, tanque cheio e posto (FR-010) | `FuelTests.CreateFuelRecordStoresTheMeasurementWithASingleLinkedFuelExpenseAndRejectsInvalidInput`: limites inclusivos (odômetro 0–9.999.999, 1–1.000.000 mL, centavos 1–999.999.999.999), 19 entradas inválidas com 400 sem registro nem despesa, veículo elétrico, arquivado, de outra garagem ou inexistente com 422 sem recibo. O banco repete os limites (`FuelStoreTests.RuntimeRoleIsConfinedToTheContextGarageAndTheDatabaseEnforcesTheLink`). |
| Consumo de tanque cheio a tanque cheio com parciais (FR-011) | Cenário da spec (100.000/100.550 km com 50 L = 11,00 km/l) na API e na UI; parciais somados (700 km com 60 L = 11,67 km/l); parciais sem fechamento como cobertura parcial, nunca completa; só parciais ou um só tanque cheio indisponível. |
| Combustíveis distintos, divisão por zero e leitura regressiva | Gasolina→etanol inválido; intervalos válidos de combustíveis distintos sem km/l somado (custo/km mantido); distância zero indisponível com 200; parcial de outro combustível invalida o intervalo. |
| Leitura fora de sequência e recálculo (FR-012) | Sem justificativa: 422 tipado (`urn:garagemotor:problem:odometer-out-of-sequence`) sem recibo; com justificativa: aceito, sem virar consumo. Inclusão retroativa coerente recalcula; correção e anulação recalculam. Disputa concorrente por veículo em 5 rodadas: só uma leitura incompatível é aceita (lock por veículo). |
| Consumo não validado só pela aritmética do exemplo | `FuelVerificationTests.SummaryMatchesAReferenceComputationOverAGeneratedSequenceReadBackFromTheDatabase`: 37 registros gerados com semente fixa em dois veículos flex (parciais, troca de combustível, distância zero, leitura regressiva justificada e duas anulações), lidos de volta do PostgreSQL e comparados com uma implementação de referência escrita a partir de `api.md` (sem reutilizar o `ConsumptionService`), em 5 filtros de veículo e período, incluindo cobertura parcial com número. |
| Despesa única e totais (SC-002) | Cada abastecimento cria uma única despesa `fuel`/`origin=fuel`; correção leva valor, veículo, data, descrição e partição da despesa junto, anulação aposenta os dois; a despesa derivada não é editável pelas rotas de despesas (422). Na UI, a seção Despesas mostra uma linha por abastecimento, sem ações, e o total não duplica. |
| Conflito e versão (SC-004) | If-Match ausente 400, leitor 403, versão divergente 409 sem sobrescrever; na UI, o editor recebe o alerta "alterado por outra pessoa" e a lista mostra a versão do proprietário. |
| Repetição sem duplicar (FR-013/SC-004) | 5 repetições concorrentes geram um registro e uma despesa; conteúdo diferente ou outra operação com a mesma chave dão 409; replay após correção devolve a versão original; após revogação, 404 sem vazar dados. Na UI, a gravação cuja resposta se perde é repetida com a mesma Idempotency-Key, sem duplicar registro, valor nem consumo. |
| Replay após virada de partição | `FuelVerificationTests.ReplayAfterAPartitionRolloverReturnsTheOriginalResultWithoutDuplicates`: recibo, despesa e abastecimento ficam na default (mês sem partição), a virada real e confirmada do `PartitionManager` os move para as partições novas, e o replay devolve o resultado original (id, versão 1 e corpo), com 409 para conteúdo diferente e sem duplicar. A limpeza remove os dados e as partições do mês e é verificada. |
| Isolamento (SC-003) | 7 sondagens cruzadas com 404 sem vazar dados; leitor sem escrita; RLS, ausência de DELETE e leitura direta de partições negada para a role runtime. |
| Web: histórico, registro, correção, anulação, papéis e teclado | `frontend/tests/fuel.spec.ts` (4/4) em desktop 1280 e mobile 390, com valores pt-BR, ordem de foco do formulário e Escape no diálogo. |

## Verificação por mutação

Durante T036–T039, oito mutações foram detectadas e revertidas: sem o lock por veículo, sem retirar as FKs na virada de partição, metade da regra de sequência, volume incluindo o tanque inicial, cauda aberta como cobertura completa, km/l somando combustíveis distintos, intervalo sem checar odômetro decrescente e intervalo contado só pela ponta final no período (esta pelo teste de referência).

## Screenshots revisados (não versionados)

`abastecimentos-desktop`, `abastecimentos-mobile`, `abastecimentos-conflito-desktop` e `abastecimentos-reconexao-desktop`. Na revisão: tabela de dez colunas cabendo na página no desktop e rolando no próprio contêiner no mobile, sem rolagem horizontal da página; navegação da garagem quebrando linha no mobile; cobertura "Parcial" com o período coberto; situação com texto e ícone.

## Limites

- A sequência gerada usa semente fixa; não é teste aleatório a cada execução.
- O perfil `web-e2e` falhou uma vez nesta tarefa: o runner compartilhado abria o navegador antes de a stack recém-iniciada responder, e o primeiro teste que carrega a página (tema) não encontrava a marca. A execução detalhada passou 47/47 duas vezes. Correção: `frontend/tests/integrated/run-shared-tests.cjs` passou a esperar (até 90 s) a página e `getInstance` responderem 200 pelo gateway, com TLS validado pela CA montada, antes de iniciar o Playwright; depois disso o perfil passou 2/2.
- Plano por quilometragem (US4) usará a última leitura válida desta sequência; não foi exercitado aqui.
- Esta verificação não constitui revisão humana de segurança nem aprovação para produção.
