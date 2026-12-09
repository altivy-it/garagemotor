# Verificação da US8 — Recargas de carros elétricos

**Tarefa**: T045 ([tasks](../../specs/001-garagem-pessoal/tasks.md)) — **parcial: banco e web verificados; Android API 35/36 pendente**
**Data**: 2026-12-09
**Origem**: IA assistida; revisão humana pendente.
**Base**: T040–T044 (commits `5344bd4`, `b5d872a`, `1252c11`, `b7f8bfa` e `2bdb451`) mais o teste desta tarefa.

Este registro está sanitizado. Ele não contém e-mails, nomes de contas reais, senhas, tokens de sessão, endereços de rede nem o conteúdo do arquivo de ambiente. As contas foram criadas pelos próprios testes com domínios `example.test` e `example.invalid`. Os screenshots não foram versionados.

## Ambiente

- Podman rootless, imagens fixadas por digest em `deploy/images.lock.json`.
- PostgreSQL 18 e gateway nginx HTTPS da plataforma compartilhada, localizados por labels; nenhuma outra aplicação foi alterada.
- Migrations aplicadas com `tools/scripts/initialize-local-garagemotor.ps1 -ApplyMigrations` (5 migrations) antes de reiniciar a stack, para o `PartitionManager` criar as partições mensais de recargas.
- API e web pelo gateway em `https://localhost:7443/garagemotor/`, com TLS validado contra a CA local, sem bypass.
- A API usa a role runtime, sem superuser nem BYPASSRLS.

## Perfis de `tools/scripts/validate-feature.ps1`

| Perfil | Resultado |
|---|---|
| `quality` | passed |
| `unit` | passed |
| `integration` | passed (stack iniciada e parada pelo próprio perfil) |
| `web-e2e` | passed (stack iniciada e parada pelo próprio perfil) |
| `android` | **não executado**: o shell nativo é da US6 (T061/T068) |

Com saída detalhada, contra o código final:

| Suíte | Resultado |
|---|---|
| Unitários .NET | 104/104 (custo doméstico e arredondamento, validação, leitura estrita do corpo, eficiência e junção do resumo) |
| Integração .NET (PostgreSQL real e HTTP pelo gateway) | 86/86 (7 HTTP da T040, 4 da migration da T042 e 1 desta tarefa) |
| E2E web compartilhado (Playwright/Firefox pelo gateway, contas reais) | 51/51 (4 de recargas) |
| Suíte isolada (design system e contrato) | 60 passaram e 21 foram pulados (exigem a stack compartilhada) |

## Critérios (SC-010)

| Critério | Evidência executada |
|---|---|
| Energia em Wh | Wh inteiros de 1 a 1.000.000 na API e no banco; a web digita e exibe kWh com três casas ("45,5" → 45.500 Wh → "45,500 kWh") sem ponto flutuante. |
| Tarifa e snapshot | Casa usa a tarifa de maior vigência ≤ data e guarda `tariffRateMinorPerKwh`; pública tem snapshot null (CHECK no banco). Sem tarifa vigente: 422 tipado sem recibo; a web orienta o cadastro e a mesma chave funciona depois. |
| Arredondamento BRL | Uma vez, para longe do zero: 45,5 kWh × R$ 0,89 = R$ 40,495 → R$ 40,50 (API e web); 12,345 kWh × R$ 1,02 → R$ 12,59; custo abaixo de 1 centavo recusado (422). Mutação truncando o arredondamento foi detectada. |
| Sem reprecificação retroativa | Nova vigência anterior às sessões não altera nenhum valor gravado (API e web); corrigir mantendo data e tipo reaproveita o snapshot; mudar a data resolve a tarifa da nova data. Mutação reprecificando na correção foi detectada. |
| Pública sem cobrança | R$ 0,01 aceito, zero recusado (API 400 e formulário). |
| Despesa única | Uma despesa `fuel`/`origin=electric_charge` por sessão, criada, corrigida e anulada na mesma transação; não editável pelas rotas de despesas (422); na web, uma linha por recarga em Despesas, sem ações, e total sem duplicar. |
| Idempotência | 5 criações concorrentes de recarga e de tarifa com a mesma chave geram um registro; conteúdo ou operação diferente dá 409; replay após correção devolve a versão original; 404 após revogação. Na web, a gravação cuja resposta se perde é repetida com a mesma Idempotency-Key, sem duplicar. |
| Papéis | Owner/editor criam tarifa e sessões; reader consulta sessões, tarifas e resumo e recebe 403 em toda escrita; na web, reader não vê "Nova tarifa" nem ações. O banco recusa UPDATE/DELETE de tarifas e DELETE de recargas para a role runtime. |
| Partições mensais | `ChargingVerificationTests`: recarga e despesa caem na partição do mês e mudam juntas para a do mês anterior ao corrigir a data, com o mesmo id e um único vínculo. A virada de partição com recarga e despesa na default passa (as duas FKs que referenciam despesas são retiradas e recriadas). |
| Cheio a cheio | Marcos consecutivos com bateria cheia, somando as parciais intermediárias: 400 km com 40 kWh = 10,00 km/kWh e R$ 0,1293/km; cauda parcial como "Parcial"; distância zero e odômetro regressivo indisponíveis; correção e anulação recalculam. O motor de intervalos é o mesmo do consumo, que tem o teste de referência sobre dados gerados da T039. |
| Isolamento | 8 sondagens cruzadas com 404 sem vazar dados; RLS e partições negadas para a role runtime. |

## Pendente

- **Android API 35/36 via nginx**: não executado. O app Android só existe depois do shell nativo da US6; a jornada será qualificada em T061/T068. Por isso a T045 continua aberta.
- O campo `efficiencyKmPerKwh` no `Summary` e as regras de tarifa em `api.md` são uma expansão do contrato proposta nesta história e dependem de revisão do owner.
- Esta verificação não constitui revisão humana de segurança nem aprovação para produção.

## Screenshots revisados (não versionados)

`recargas-desktop`, `recargas-mobile`, `recargas-conflito-desktop` e `recargas-reconexao-desktop`: tarifa vigente e histórico, grupo "Eficiência" com cobertura, tabela cabendo no desktop e rolando no contêiner no mobile, sem rolagem horizontal da página.
