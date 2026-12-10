# Verificação Final do Recorte Web/Self-hosted (T080, T082)

**Data**: 2026-12-09
**Commit verificado**: `29bd3f4`, branch `001-us1-us2-garagens-despesas`, sem push.
**Origem**: IA assistida. Revisão humana pendente.

Este registro está sanitizado. Ele não contém logs integrais, secrets, e-mails, tokens, códigos, endereços de rede nem o conteúdo do arquivo de ambiente. Os perfis imprimem só um resumo JSON e as contagens vêm de execuções com saída detalhada no mesmo código. Todo teste HTTP passou pelo nginx (gateway compartilhado ou borda TLS isolada), com a cadeia TLS validada e sem bypass.

## Perfis de `tools/scripts/validate-feature.ps1`

| Perfil | Resultado | Conteúdo |
|---|---|---|
| `quality` | passed | Prettier, restore NuGet travado, build .NET com analisadores, `dotnet format`, build Angular de produção, auditoria dos lockfiles |
| `unit` | passed | Testes `Category=Unit` |
| `integration` | passed | PostgreSQL compartilhado real (RLS, role runtime) e HTTP pelo gateway. Cobre contrato, autorização e índices de busca |
| `web-e2e` | passed | Suíte compartilhada em Firefox e auditoria de acessibilidade em Firefox, WebKit e Chromium (T078; Chromium reexecutado em 2026-12-10 no runner derivado) |
| `restore` | passed | Cluster PostgreSQL efêmero: backup, restauração, autoridade de exclusões, partições e retenção (T064, T076), 10/10 |
| `smoke` | passed | Imagens de produção numa instalação própria isolada, com upgrade e rollback expand-contract a partir de `main` (T077) |
| `load` | passed | SC-005 pelo gateway (T075). Executado no commit `8057e3d`; o código da aplicação é o mesmo do commit verificado |
| `android` | **blocked** (exit 2) | `test-android.ps1` e `frontend/web/android` não existem; dependem das tarefas Android e do aceite de termos |

## Resultados por gate

| Gate | Evidência | Resultado |
|---|---|---|
| Contrato | `contracts/openapi.spec.ts` e `api-client.spec.ts` na suíte compartilhada; todas as 28 referências externas resolvidas no pacote (T067) | passou |
| Autorização e isolamento | Sondagens cruzadas por história (404), papéis (403), RLS e privilégios ([revisão de segurança](../security-review.md)) | passou |
| Índices de busca | GIN de busca anexado e válido em toda partição filha e na default, após rollover e attach (T076); busca P95 de 23,7 ms em SC-005 | passou |
| SC-005 | 22.957 requisições, 0 erro e P95 por operação de 7,9 a 24,6 ms (limite 2 s) | passou **fora da matriz** (8 vCPU, 15 GiB, disco virtual) |
| SC-006 | Restauração 100% valor a valor e byte a byte; bloqueios antes de escrever | passou (promoção não exercitada) |
| SC-007 (web) | 6/6 telas reais em Firefox, WebKit e Chromium, 1280 e 390 px; suíte isolada com 60 passados | parcial: revisão WCAG humana pendente |
| Upgrade/rollback | baseline → expanded → upgraded → rollback → reupgraded sem perda de dados | passou |
| Smoke do runtime | API UID 1654 sem SDK; web UID 101; rootfs somente leitura; nenhuma porta além da borda TLS | passou |

## Cobertura de tarefas (T082)

| Situação | Tarefas |
|---|---|
| Concluídas nesta fase | T075, T076, T077 |
| Parciais | T078 (revisão humana), T079 (revisão humana), T080 (`android` bloqueado), T081 e T082 (dependem dos gates humanos abaixo) |
| Abertas por Android | T045, T060, T061, T065, T070 e T074; T066, T067 e T068 parciais |

Inventário e avisos: `LICENSE`, `NOTICE.md`, [dependências](../dependencies.md) e o lock de imagens não mudaram nesta fase. axe-core continua fora, conforme o plano. Em 2026-12-10, por decisão do owner, a auditoria passou a usar o runner derivado `playwright-nss-runner` (base travada + `libnss3-tools` com SHA-256 travado), uma ferramenta de teste local registrada no lock e em [dependências](../dependencies.md).

`/speckit-converge` não está disponível nesta sessão e não foi executado. Nenhuma tarefa nova foi criada ou executada automaticamente. Preços, publicação e iOS continuam fora do escopo.

## Gates humanos pendentes

1. Revisão de segurança das superfícies privilegiadas ([security-review.md](../security-review.md)).
2. Revisão WCAG 2.2 AA ([accessibility-review.md](../accessibility-review.md)).
3. Ensaio supervisionado de `restore.ps1 -Promote` e da rotação do certificado do Data Protection.
4. Regras da US6 em `api.md` e o teto de tentativas por origem.
5. Android: aceite de termos do toolchain e escolha do vault de assinatura (Azure Key Vault ou 1Password).
6. Repetir SC-005 na matriz 4 vCPU/8 GiB/SSD, se a qualificação formal exigir essa matriz.

Esta verificação não constitui aprovação para produção, publicação ou release.
