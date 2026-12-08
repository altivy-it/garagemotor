# Verificação da US1 — Garagem familiar, membros e veículos

**Tarefa**: T027 ([tasks](../../specs/001-garagem-pessoal/tasks.md))
**Data**: 2026-12-08
**Origem**: IA assistida; revisão humana pendente.
**Base**: commit `ee71fc4` (T021–T026), sem alterações locais durante a execução.

Este registro está sanitizado. Ele não contém e-mails, nomes de contas reais, senhas, tokens de sessão, códigos de convite, códigos de recuperação, endereços de rede nem o conteúdo do arquivo de ambiente. As contas usadas foram criadas pelos próprios testes com domínio `example.test`. Os screenshots não foram versionados porque mostram um código de convite de teste.

## Ambiente

- Podman rootless, imagens fixadas por digest em `deploy/images.lock.json`.
- PostgreSQL 18 e gateway nginx HTTPS da plataforma compartilhada, localizados por labels; nenhuma outra aplicação foi alterada.
- API e web pelo gateway em `https://localhost:7443/garagemotor/`. O TLS foi validado contra a CA local montada nos containers de teste, sem bypass.
- A API acessa o banco com a role runtime, sem superuser nem BYPASSRLS. A role de migrations foi usada só nas leituras de verificação dos testes.

## Perfis de `tools/scripts/validate-feature.ps1`

| Perfil | Início (UTC) | Resultado |
|---|---|---|
| `quality` | 22:25 | passed (`npm ci`, Prettier, restore com lock, build sem warnings, `dotnet format`, build de produção do Angular) |
| `unit` | 22:26 | passed |
| `integration` | 22:26 | passed (stack iniciada e parada pelo próprio perfil) |
| `web-e2e` | 22:26 | passed (stack iniciada e parada pelo próprio perfil) |

Os perfis suprimem a saída detalhada por projeto. Para registrar contagens, as mesmas suítes foram repetidas com saída detalhada, contra a mesma stack e com os mesmos filtros e imagens:

| Suíte | Resultado |
|---|---|
| Integração .NET (`Category=Integration`, PostgreSQL real e HTTP pelo gateway) | 44/44 |
| E2E web compartilhado (Playwright pelo gateway, contas reais) | 38/38 |
| Suíte isolada do design system (nginx em rede interna, sem API) | 60 passaram, 8 pulados (exigem a stack compartilhada e rodam no E2E acima) |

## Critérios da T027

| Critério | Evidência executada |
|---|---|
| `MemberResource.id` e `attributes.userId` correspondem a `Member.user_id` | `GarageTests.MemberIdIsTheUserIdAndPathChangesOrRevokesOnlyThatMember`: para cada item de `listMembers`, `id == attributes.userId` e existe exatamente uma linha em `garagemotor.members` com esse `user_id` na garagem; o conjunto de ids é igual ao das contas convidadas e do owner. |
| `{id}` altera ou revoga somente esse membro | Mesmo teste: `changeMemberRole` muda só o papel do membro indicado (o outro membro mantém papel e versão, confirmado na API e no banco). `revokeMember` revoga só o indicado (o outro continua `active` e acessando). Membro de outra garagem pelo `{id}` dá 404, versão divergente dá 409, sem If-Match dá 400 e promoção a owner por essa rota dá 400. |
| Isolamento entre garagens | `ResourcesOfAnotherGarageAreNotFoundEvenForAMemberOfBoth`: 10 sondagens cruzadas de leitura e escrita (garagem, veículos, membros, convites e veículo de outra garagem por id) dão 404, sem nome nem id vazando no corpo, inclusive para quem é membro de outra garagem compartilhada. `GarageStoreTests.RuntimeRoleSeesAndWritesOnlyTheContextGarage` confirma a RLS na role runtime, incluindo a ausência de DELETE. |
| Reautorização de convite | `InvitesExpireIn72HoursAreSingleUseAndRequireTheMatchingAccount` e `GarageHttpConventionsTests`: validade de 72h, uso único, conta correspondente, rotação de código, editor 403, outra garagem 404 e recusa genérica 422. |
| Reautorização de replay | `RepeatedVehicleAndInviteCreationDoNotDuplicateAndRevokedMembershipHidesTheReplay`: criações concorrentes com a mesma chave geram um recurso; conteúdo diferente dá 409; o replay devolve a versão original mesmo após correção; depois da revogação, o mesmo replay dá 404 sem o id do recurso. `CreateGarageReplaysByActorBeforeGarageExistsAndRejectsChangedContent` cobre o escopo de ator da criação de garagem. |
| Membership por operação | `RolesAreCheckedOnEveryOperationInsideTheGarage`: reader lê veículos e membros, mas recebe 403 ao criar ou corrigir veículo; editor cria veículo, mas recebe 403 ao renomear a garagem, convidar, alterar papel ou revogar membro; o papel do membro-alvo permanece inalterado. |
| Fluxo web e teclado | `frontend/tests/garage.spec.ts` (3/3, incluído nos 38 do E2E): jornada familiar em desktop 1280 e mobile 390 (criação e seleção de duas garagens, carro e moto, convite e aceite, reader sem escrita, promoção a editor, arquivo com confirmação e revogação com perda imediata do acesso, inclusive por URL direta) e fluxo somente por teclado (foco visível, primeiro campo, ordem de Tab, retorno ao acionador e Escape). |

## Verificação por mutação

Para garantir que o critério "`{id}` altera somente esse membro" depende do código real, o `UPDATE` de membro em `GarageStore.cs` foi alterado para atingir também os outros membros não-owner da garagem. Com a stack reconstruída, `GarageTests` falhou em 2 de 8 testes: o teste de membros e o de transferência. A detecção veio da resposta 500 da API, antes da asserção que compara o outro membro. A alteração foi revertida, a stack reconstruída, e `GarageTests` voltou a passar 8/8. Nas tarefas anteriores, mutações em RLS de veículos (T023), replay (T024), escopo do cursor (T025) e escrita do reader na UI (T026) também foram detectadas.

## Screenshots revisados (não versionados)

`garagem-desktop`, `garagem-mobile`, `convite-desktop`, `convite-mobile` e `teclado-desktop`, gerados pelo E2E desta execução. Na revisão visual: sem rolagem horizontal no mobile, papel visível, ações de escrita só para owner e editor, e status com texto e ícone.

## Limites

- Nenhuma conclusão se baseia só em mocks ou screenshots: todos os critérios acima vieram de execução contra PostgreSQL real e HTTP pelo gateway.
- O SMTP de convite não está registrado no ambiente local; a entrega por código (`issueInviteCode`) foi a única exercitada.
- Renomear a garagem pela interface não faz parte da UI atual; `updateGarage` está coberto apenas pela API.
- Exclusão de garagem pertence a T059/T063.
- Esta verificação não constitui revisão humana de segurança nem aprovação para produção.
