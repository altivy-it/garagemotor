# Verificação da US6 — Web, dados próprios e recuperação (recorte sem Android)

**Tarefa**: T068 ([tasks](../../specs/001-garagem-pessoal/tasks.md)), parcial: web, API, PostgreSQL, backup/restauração e pacote local. Android, assinatura e termos estão pendentes.
**Data**: 2026-12-09
**Origem**: IA assistida; revisão humana pendente.
**Base**: T059 (testes), T062, T063, T064, a parte web da T066 e a parte sem Android da T067.

Este registro está sanitizado. Ele não contém e-mails, nomes de contas reais, senhas, tokens, endereços de rede nem o conteúdo do arquivo de ambiente. As contas e garagens foram criadas pelos próprios testes com domínios `example.test` e `example.invalid` e dados fictícios. As senhas do cluster efêmero do perfil `restore` foram geradas pelo script, nunca impressas, e descartadas com o cluster. Os screenshots e o pacote não foram versionados.

## Ambiente

- Podman rootless e imagens fixadas por digest em `deploy/images.lock.json`.
- PostgreSQL 18 e gateway nginx HTTPS da plataforma compartilhada, localizados por labels. Nenhuma outra aplicação foi alterada e o gateway não mudou nesta história.
- Migrations aplicadas com `tools/scripts/initialize-local-garagemotor.ps1 -ApplyMigrations` (9 migrations, incluindo `007_exports_deletion.sql`).
- O perfil `restore` usa outro PostgreSQL 18, com a mesma imagem fixada: rede interna do Podman, dados em `tmpfs`, bancos de origem e de destino vazio, migrations do produto e roles sem superusuário. O cluster e a rede são removidos ao fim.
- API e web acessadas pelo gateway em `https://localhost:7443/garagemotor/`, com TLS validado contra a CA local e sem bypass.

## Perfis de `tools/scripts/validate-feature.ps1`

| Perfil | Resultado |
|---|---|
| `quality` | passed |
| `unit` | passed |
| `integration` | passed (stack iniciada e parada pelo próprio perfil) |
| `web-e2e` | passed (stack iniciada e parada pelo próprio perfil) |
| `restore` | passed (cluster efêmero isolado, removido ao fim) |

Com saída detalhada, contra o código final:

| Suíte | Resultado |
|---|---|
| Unitários .NET | 142/142 |
| Integração .NET (PostgreSQL real e HTTP pelo gateway) | 123/123 (7 de `RecoveryTests`) |
| Restauração .NET (`Category=Restore`, PostgreSQL efêmero e arquivos reais) | 6/6 |
| E2E web compartilhado (Playwright/Firefox pelo gateway, contas reais) | 65/65 (3 de dados da garagem, desktop e mobile) |
| Suíte isolada (design system e contrato) | 60 passaram e 35 foram pulados (exigem a stack compartilhada) |

Vermelho da T059 antes da implementação: 6 de 7 testes HTTP falharam (405/404 e pausa sem confirmação); só a renovação de códigos, já existente, passou.

## Critérios

| Critério | Evidência executada |
|---|---|
| Exportação idempotente e só do owner (FR-013, FR-023) | `createExport` devolve 202 com `export` `pending`, expiração de 24 h e `sha256` nulo. O replay devolve o mesmo id, sem segunda linha. Sem chave, 400. Editor e reader recebem 403 na criação, na consulta e no download; não membro recebe 404. |
| Conteúdo da exportação sem credenciais | O ZIP pronto tem o SHA-256 do recurso e é servido como `application/zip`, `attachment`, `nosniff`, `no-store`. `manifest.json` lista cada arquivo com SHA-256 e tamanho conferidos. Os recursos públicos em `data/` incluem a placa do veículo, os 3 membros e a despesa; o comprovante sai byte a byte. Nenhum arquivo contém e-mail, `password`, `token`, `code_hash`, `storage`, `garagemotor_ops` ou `csrf`. |
| Reautorização e expiração | Depois da transferência de propriedade, o owner anterior recebe 403 na consulta, no download e no replay, sem criar nada; o novo owner recebe 404 para a exportação pedida por outra pessoa. Uma exportação em preparo dá 409 no download. Expirada, aparece como `expired` com `sha256` nulo, o download dá 410 e o worker coleta o arquivo. |
| `requestGarageDeletion` (FR-024) | Editor e reader recebem 403; sem If-Match, 400; If-Match divergente, 409, sem registro. Com a versão certa: 202 sem corpo, um único registro com `deadline = requested + 30 dias`, e a garagem some para owner, editor e reader (404 e fora da lista). Novas escritas e um segundo pedido dão 404; outra garagem do mesmo owner continua acessível. O pedido conclui sem mudar data nem prazo. |
| Remoção de dados e arquivos ativos | Ao concluir, todas as tabelas com `garage_id` (inclusive recibos, auditoria, exportações e comprovantes) ficam com zero linhas da garagem. A outra garagem mantém exatamente as mesmas contagens e o seu comprovante segue baixável, byte a byte. |
| Prazo das cópias gerenciadas | Uma cópia anterior ao pedido e outra criada durante o processamento, ambas com a garagem, recebem como prazo efetivo o prazo do pedido, que não reinicia. A cópia só de outra garagem mantém a própria expiração. |
| Pausa de escrita do backup | Com a pausa pedida, a API confirma só depois de drenar. Mutações recebem 503 `urn:garagemotor:problem:maintenance` com Retry-After; leituras continuam. Liberada a pausa, a escrita volta. No ensaio real, a pausa foi confirmada e liberada mesmo com o backup recusado. |
| Códigos de recuperação | Dez códigos por lote; a renovação revoga o lote anterior; um código usado não vale de novo. |
| Backup e restauração 100% (SC-006) | Uma fixture completa (2 garagens, membro, veículos a combustão e elétrico, despesa com aspas e vírgula, abastecimento, tarifa e recarga, manutenção com despesa derivada, plano, compromisso, comprovante, recibos e auditoria) é restaurada num destino vazio. Cada tabela de domínio fica idêntica, valor a valor, e os comprovantes byte a byte. Sessões, códigos e exportações não vêm junto. A autoridade e o catálogo vêm do artefato. |
| Exclusão posterior ao snapshot | A garagem excluída depois do snapshot é removida no destino antes de qualquer uso, com arquivos e recibos; a outra fica completa. Cópias criadas depois do pedido, ou durante o processamento, não contêm a garagem. |
| Recusas antes de tocar o destino | Byte alterado numa tabela, arquivo extra, comprovante ausente e manifesto alterado são recusados (`snapshot-integrity` ou `snapshot-incomplete`). Destino com dados, ou banco vazio com volume ocupado, dá `target-not-empty`. Autoridade ausente, adulterada ou protegida por outra chave dá `authority-missing` ou `authority-unauthenticated`. Outra origem dá `authority-provenance`. Captura anterior ao snapshot, ou cobertura que começa depois dele, dá `authority-coverage`. Artefato com 1 hora dá `authority-stale`; sequência inconsistente, `authority-incomplete`; origem que avançou depois da captura, `authority-advanced`. Em todos os casos o destino fica sem linhas e sem arquivos. Com nova captura, a restauração segue. |
| Reprocessamento e remoção de cópias | Uma cópia com duas garagens é refeita sem a excluída: mesmo ponto de recuperação, manifesto conferido, `derived_from` registrado e prazo efetivo da garagem restante. A original é removida com confirmação por garagem. Uma cópia vencida é removida com confirmação `expired`. Nenhuma cópia disponível fica fora do prazo, e a garagem restante é restaurada da derivada, completa. |
| Web: dados da garagem (T066) | Só o owner vê "Dados", em desktop e mobile e sem rolagem horizontal. A exportação é baixada como ZIP com manifesto. A exclusão abre um diálogo (Escape devolve o foco), recusa nome errado, aceita o nome exato, volta para "Suas garagens" com o aviso, e a garagem some para o editor ("Garagem não encontrada"). Editor e leitor não veem a seção nem pela URL. Uma queda de conexão na exportação vira alerta e a nova tentativa usa a mesma Idempotency-Key. |
| Pacote local (T067) | `package-local.ps1` gera as imagens de produção (OCI), a fonte do commit, `LICENSE`, `NOTICE.md`, o guia, o lock, o contrato e `SHA256SUMS`. Todas as 28 referências externas de `openapi.json` resolvem em `resources.schema.json` no mesmo diretório. A imagem da API tem os avisos, as migrations e nenhuma configuração privada, e a ferramenta operacional responde sem credenciais (`command-missing`). A imagem da web tem `index.html`, os avisos e `nginx -t` válido. Nada foi publicado. |

## Ensaio no ambiente compartilhado

`backup.ps1` contra o banco de desenvolvimento do GarageMotor foi **recusado corretamente** (`attachment-integrity`):

- Os testes de store da US5 deixaram nesse banco comprovantes `ready` cujos arquivos estão em diretórios temporários dos testes, fora do volume da API.
- A ferramenta falhou fechada: a pausa de escrita foi confirmada pela API e depois liberada, não sobrou cópia parcial e nada foi registrado no catálogo.
- Por isso o ciclo completo do script, de ponta a ponta, não foi exercitado nesse banco. O ciclo completo da biblioteca roda no perfil `restore`.
- A promoção (`restore.ps1 -Promote`: troca de banco e de arquivos preservando os anteriores) **não foi exercitada** e depende de um ensaio supervisionado.

## Verificação por mutação

Mutações detectadas e revertidas:

- garagem `deleting` ainda acessível;
- exportação servida a outro owner;
- catálogo sem o prazo de exclusão;
- restauração sem reaplicar exclusões;
- restauração sem conferir a atualidade da autoridade;
- restauração sem exigir destino vazio;
- snapshot com garagem em processamento de exclusão.

Esta última sobreviveu na primeira rodada: o teste só cobria uma garagem já removida. O teste passou a pedir a exclusão sem processá-la antes do snapshot e então detectou a mutação.

## Limites

- Android: T060, T061 e T065 e a matriz API 35/36 dependem do app nativo; por isso a T066 (seleção de instância e sessão Android) e a T067 (`Dockerfile.android` e assinatura) ficam parciais, e esta verificação também.
- A diretriz de assinatura da T067 (vault corporativo, Azure Key Vault ou 1Password) não foi implementada e exige decisão humana; nenhuma chave foi gerada, lida ou transferida.
- O artefato da autoridade é autenticado pelo Data Protection da instância. Restaurar sem a origem exige que o operador guarde à parte as chaves (volume e certificado externo).
- A pausa de manutenção assume uma única instância da API por banco.
- As regras da US6 em `api.md` são propostas desta história e dependem de revisão do owner.
- Esta verificação não constitui revisão humana de segurança nem aprovação para produção.
